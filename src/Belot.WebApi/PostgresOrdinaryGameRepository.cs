namespace Belot.WebApi;

using System.Security.Cryptography;
using System.Text.Json;

using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

using Npgsql;
using NpgsqlTypes;

internal enum OpeningBidResult
{
    Accepted,
    AlreadyAccepted,
    Conflict,
    Forbidden,
    Invalid,
}

/// <summary>
/// Isolated Phase 2B transaction boundary. No registration, endpoint, startup migration or
/// dispatcher. Only genesis and the opening human bid are supported. Admission, subsequent
/// decisions, bot continuation and serving a recovered game require later integration.
/// </summary>
internal sealed class PostgresOrdinaryGameRepository(NpgsqlDataSource source)
{
    // Owned by the start coordinator so that the roster, first deal and transition to
    // Started can commit together. The caller must roll back on failure.
    internal static async Task InsertGenesisAsync(
        NpgsqlTransaction transaction,
        string gameId,
        Guid? startAttempt,
        DurableCanonicalDealDto firstDeal,
        CancellationToken cancellationToken)
    {
        await using var room = new NpgsqlCommand(
            """
            SELECT room_version FROM public.multiplayer_rooms
            WHERE room_id = @game AND status = 'Starting'
              AND (room_version = 1 OR prestart_attempt_id IS NOT NULL)
              AND prestart_attempt_id IS NOT DISTINCT FROM @attempt
            FOR UPDATE
            """, transaction.Connection, transaction);
        room.Parameters.AddWithValue("game", gameId);
        room.Parameters.AddWithValue("attempt", NpgsqlDbType.Uuid, (object?)startAttempt ?? DBNull.Value);
        if (await room.ExecuteScalarAsync(cancellationToken) is not short version)
        {
            throw new InvalidOperationException("No matching start reservation.");
        }

        var seats = await ReadRosterAsync(transaction, gameId, version, cancellationToken);
        var deal = JsonSerializer.Serialize(firstDeal);
        var genesis = Genesis(seats, DecodeDeal(deal));
        var head = DurableReplayIntegrity.Capture(genesis);
        var evidence = Digest(new { gameId, version, seats, head });
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO belot_game.heads
                (game_id, room_version, engine_revision, api_revision, last_sequence, replay_head, evidence)
            VALUES (@game, @version, 0, 0, -1, @head, @evidence);
            INSERT INTO belot_game.deals (game_id, deal_number, canonical_deal)
            VALUES (@game, 1, @deal);
            """, transaction.Connection, transaction);
        insert.Parameters.AddWithValue("game", gameId);
        insert.Parameters.AddWithValue("version", version);
        insert.Parameters.AddWithValue("head", JsonSerializer.Serialize(head));
        insert.Parameters.AddWithValue("evidence", evidence);
        insert.Parameters.AddWithValue("deal", deal);
        await insert.ExecuteNonQueryAsync(cancellationToken);

        foreach (var binding in seats)
        {
            await using var seat = new NpgsqlCommand(
                """
                INSERT INTO belot_game.seats (game_id, seat, generation, owner_id, bot_profile)
                VALUES (@game, @seat, 1, @owner, @bot)
                """, transaction.Connection, transaction);
            seat.Parameters.AddWithValue("game", gameId);
            seat.Parameters.AddWithValue("seat", (short)binding.Seat);
            seat.Parameters.AddWithValue("owner", NpgsqlDbType.Text, (object?)binding.Owner ?? DBNull.Value);
            seat.Parameters.AddWithValue("bot", NpgsqlDbType.Text, (object?)binding.Bot ?? DBNull.Value);
            await seat.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // Only the server-resolved actor is accepted. A key is scoped to the entire game.
    // No stored response or private view crosses this boundary.
    internal async Task<OpeningBidResult> CommitOpeningBidAsync(
        string gameId,
        string authenticatedUser,
        long expectedRevision,
        string key,
        BidType bid,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(authenticatedUser))
        {
            return OpeningBidResult.Forbidden;
        }

        if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Contains('\0') || expectedRevision < 0)
        {
            return OpeningBidResult.Invalid;
        }

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT h.room_version, h.engine_revision, h.api_revision, h.last_sequence,
                   h.replay_head, h.evidence, d.canonical_deal
            FROM belot_game.heads h
            JOIN public.multiplayer_rooms r ON r.room_id = h.game_id AND r.status = 'Started'
            JOIN belot_game.deals d ON d.game_id = h.game_id AND d.deal_number = 1
            WHERE h.game_id = @game
            FOR UPDATE OF h
            """, connection, transaction);
        command.Parameters.AddWithValue("game", gameId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return OpeningBidResult.Forbidden;
        }

        var version = reader.GetInt16(0);
        var revision = reader.GetInt64(1);
        var apiRevision = reader.GetInt64(2);
        var sequence = reader.GetInt32(3);
        var storedHead = reader.GetString(4);
        var evidence = reader.GetFieldValue<byte[]>(5);
        var deal = reader.GetString(6);
        await reader.CloseAsync();

        var seats = await ReadRosterAsync(transaction, gameId, version, cancellationToken);
        if (seats[0].Owner != authenticatedUser)
        {
            return OpeningBidResult.Forbidden;
        }

        await VerifyBindingsAsync(transaction, gameId, seats, cancellationToken);
        await VerifyPrefixAsync(transaction, gameId, revision, cancellationToken);
        if (expectedRevision != 0)
        {
            return OpeningBidResult.Conflict;
        }

        // Recreate the independently bound genesis even on a retry. The stored command,
        // receipt and projected event must all agree before a retry can report success.
        var board = DecodeDeal(deal);
        var genesis = Genesis(seats, board);
        var head = DurableReplayIntegrity.Capture(genesis);
        var prior = Digest(new { gameId, version, seats, head });
        if (revision is not (0 or 1) || apiRevision != revision || sequence != revision - 1
            || (revision == 0 && (storedHead != JsonSerializer.Serialize(head) || !evidence.SequenceEqual(prior))))
        {
            throw InvalidState();
        }

        var fingerprint = Digest(new { expectedRevision, bid });
        if (revision == 1 && !await MatchesReceiptAsync(transaction, gameId, authenticatedUser, key, fingerprint, cancellationToken))
        {
            return OpeningBidResult.Conflict;
        }

        var match = DurableGameStateReplay.Replay(genesis);
        var before = match.GetView(PlayerPosition.South);
        var action = BelotAction.Bid(bid);
        if (match.Act(PlayerPosition.South, action) != BelotActResult.Ok)
        {
            return OpeningBidResult.Invalid;
        }

        var accepted = DurableGameStateReplay.CreateAction(1, 1, 1, PlayerPosition.South, action);
        var transcript = genesis with { Actions = new[] { accepted } };
        var next = DurableReplayIntegrity.Capture(transcript);
        if (DurableEngineCheckpoint.Export(match).Digest
            != DurableEngineCheckpoint.Export(DurableGameStateReplay.Replay(transcript)).Digest)
        {
            throw InvalidState();
        }

        var events = GameEventProjector.Project(before, match.GetView(PlayerPosition.South), PlayerPosition.South, action, 0);
        if (events.Count != 1 || events[0] is not
            {
                Type: "bid", Sequence: 0, Card: null, Cards: null, Announces: null,
            })
        {
            throw InvalidState();
        }

        // A single atomic step with no delivery side effects. Row lock plus a conditional
        // advance fences stale writers even when their processes share no memory.
        var payload = JsonSerializer.Serialize(events[0]);
        var commitment = Digest(new { prior, next, key, fingerprint, payload });
        if (revision == 1)
        {
            await using var verify = new NpgsqlCommand(
                """
                SELECT a.canonical_action, a.prior_digest, o.public_event
                FROM belot_game.actions a JOIN belot_game.outbox o USING (game_id, engine_revision)
                WHERE a.game_id = @game AND a.engine_revision = 1 AND a.api_revision = 1
                  AND a.deal_number = 1 AND a.seat = 1 AND a.generation = 1
                  AND o.api_revision = 1 AND o.sequence = 0
                """, connection, transaction);
            verify.Parameters.AddWithValue("game", gameId);
            await using var saved = await verify.ExecuteReaderAsync(cancellationToken);
            if (storedHead != JsonSerializer.Serialize(next) || !evidence.SequenceEqual(commitment)
                || !await saved.ReadAsync(cancellationToken)
                || saved.GetString(0) != JsonSerializer.Serialize(accepted)
                || !saved.GetFieldValue<byte[]>(1).SequenceEqual(prior)
                || saved.GetString(2) != payload)
            {
                throw InvalidState();
            }

            return OpeningBidResult.AlreadyAccepted;
        }

        await using var append = new NpgsqlCommand(
            """
            INSERT INTO belot_game.actions
                (game_id, engine_revision, api_revision, deal_number, seat, generation, owner_id,
                 canonical_action, prior_digest)
            VALUES (@game, 1, 1, 1, 1, 1, @owner, @action, @prior);
            INSERT INTO belot_game.receipts
                (game_id, command_key, fingerprint, expected_revision, engine_revision)
            VALUES (@game, @key, @fingerprint, 0, 1);
            INSERT INTO belot_game.outbox (game_id, api_revision, sequence, engine_revision, public_event)
            VALUES (@game, 1, 0, 1, @event);
            UPDATE belot_game.heads SET engine_revision = 1, api_revision = 1, last_sequence = 0,
                replay_head = @head, evidence = @evidence
            WHERE game_id = @game AND engine_revision = 0 AND api_revision = 0 AND evidence = @prior
            RETURNING engine_revision
            """, connection, transaction);
        append.Parameters.AddWithValue("game", gameId);
        append.Parameters.AddWithValue("owner", authenticatedUser);
        append.Parameters.AddWithValue("action", JsonSerializer.Serialize(accepted));
        append.Parameters.AddWithValue("prior", prior);
        append.Parameters.AddWithValue("key", key);
        append.Parameters.AddWithValue("fingerprint", fingerprint);
        append.Parameters.AddWithValue("event", payload);
        append.Parameters.AddWithValue("head", JsonSerializer.Serialize(next));
        append.Parameters.AddWithValue("evidence", commitment);
        if (await append.ExecuteScalarAsync(cancellationToken) is not 1L)
        {
            throw InvalidState();
        }

        await transaction.CommitAsync(cancellationToken);
        return OpeningBidResult.Accepted;
    }

    private static DurableCanonicalDealDto DecodeDeal(string json)
    {
        try
        {
            var board = JsonSerializer.Deserialize<DurableCanonicalDealDto>(json);
            return board != null && JsonSerializer.Serialize(board) == json ? board : throw InvalidState();
        }
        catch (JsonException)
        {
            throw InvalidState();
        }
    }

    private static DurableMultiplayerTranscriptDto Genesis(Binding[] seats, DurableCanonicalDealDto board) =>
        new(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            seats.Where(s => s.Owner != null).Aggregate(PlayerPosition.Unknown, (mask, s) => mask | s.Seat),
            false,
            new[] { board },
            Array.Empty<DurableGameActionDto>());

    private static async Task<Binding[]> ReadRosterAsync(
        NpgsqlTransaction transaction, string gameId, short version, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT seat, owner_user_id, bot_profile_id, is_ready FROM public.multiplayer_room_seats
            WHERE @version = 1 AND room_id = @game
            UNION ALL
            SELECT seat, user_id, NULL, is_ready FROM public.multiplayer_prestart_members
            WHERE @version = 2 AND room_id = @game
            UNION ALL
            SELECT seat, NULL, profile_id, false FROM public.multiplayer_prestart_bots
            WHERE @version = 2 AND room_id = @game
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("game", gameId);
        command.Parameters.AddWithValue("version", version);
        var seats = new List<Binding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0) || (!reader.IsDBNull(1) && !reader.GetBoolean(3)))
            {
                throw InvalidState();
            }

            seats.Add(new Binding(
                Enum.Parse<PlayerPosition>(reader.GetString(0)),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        var ordered = seats.OrderBy(s => s.Seat).ToArray();
        if (!ordered.Select(s => s.Seat).SequenceEqual(InMemoryMultiplayerRoomRepository.SeatsInEngineOrder)
            || ordered.Count(s => s.Owner != null) < 2
            || ordered.Any(s => (s.Owner == null) == (s.Bot == null) || (s.Bot != null && !BotProfiles.IsValid(s.Bot))))
        {
            throw InvalidState();
        }

        return ordered;
    }

    private static async Task VerifyBindingsAsync(
        NpgsqlTransaction transaction, string gameId, Binding[] seats, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT seat, owner_id, bot_profile FROM belot_game.seats
            WHERE game_id = @game AND generation = 1 ORDER BY seat
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("game", gameId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        foreach (var seat in seats)
        {
            if (!await reader.ReadAsync(cancellationToken)
                || reader.GetInt16(0) != (short)seat.Seat
                || (reader.IsDBNull(1) ? null : reader.GetString(1)) != seat.Owner
                || (reader.IsDBNull(2) ? null : reader.GetString(2)) != seat.Bot)
            {
                throw InvalidState();
            }
        }
    }

    // Execute after the lock is acquired. A SELECT that waited for another writer
    // can otherwise see that writer's new head and an older snapshot of child rows.
    private static async Task VerifyPrefixAsync(
        NpgsqlTransaction transaction, string gameId, long revision, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT (SELECT count(*) FROM belot_game.deals WHERE game_id = @game) = 1
              AND (SELECT count(*) FROM belot_game.actions WHERE game_id = @game) = @revision
              AND (SELECT count(*) FROM belot_game.receipts WHERE game_id = @game) = @revision
              AND (SELECT count(*) FROM belot_game.outbox WHERE game_id = @game) = @revision
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("game", gameId);
        command.Parameters.AddWithValue("revision", revision);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw InvalidState();
        }
    }

    private static async Task<bool> MatchesReceiptAsync(
        NpgsqlTransaction transaction,
        string gameId,
        string actor,
        string key,
        byte[] fingerprint,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT a.owner_id, r.fingerprint
            FROM belot_game.receipts r JOIN belot_game.actions a USING (game_id, engine_revision)
            WHERE r.game_id = @game AND r.command_key = @key AND r.engine_revision = 1 AND r.expected_revision = 0
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("game", gameId);
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            && reader.GetString(0) == actor
            && reader.GetFieldValue<byte[]>(1).SequenceEqual(fingerprint);
    }

    private static byte[] Digest<T>(T value) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value));

    private static InvalidOperationException InvalidState() => new("Inconsistent ordinary game evidence.");

    private sealed record Binding(PlayerPosition Seat, string? Owner, string? Bot)
    {
        public override string ToString() => nameof(Binding);
    }
}

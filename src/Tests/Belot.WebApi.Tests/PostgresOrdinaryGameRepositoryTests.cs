namespace Belot.WebApi.Tests;

using System.Security.Cryptography;
using System.Text.Json;

using Belot.Engine.Cards;
using Belot.Engine.Game;
using Belot.Engine.Players;

using Npgsql;

using Xunit;

using PostgresFact = Belot.WebApi.Tests.MultiplayerPrestartRepositoryTests.PostgresPrestartFactAttribute;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class PostgresOrdinaryGameRepositoryTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [PostgresFact]
    public Task UpgradeKeepsLobbyPrivateAndGenesisParticipatesInTheCallersTransaction() =>
        WithDatabaseAsync(async (source, other, roomId) =>
        {
            await using var check = source.CreateCommand(
                """
                SELECT count(*), bool_and(c.relrowsecurity AND
                    NOT has_schema_privilege(r.role, n.oid, 'USAGE,CREATE') AND
                    NOT has_table_privilege(r.role, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER'))
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                CROSS JOIN (VALUES ('anon'::name), ('authenticated'::name)) AS r(role)
                WHERE n.nspname = 'belot_game' AND c.relkind = 'r'
                """);
            await using var reader = await check.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(12, reader.GetInt64(0));
            Assert.True(reader.GetBoolean(1));
            await reader.CloseAsync();

            var rooms = new PostgresMultiplayerRoomRepository(other);
            Assert.Equal(MultiplayerRoomStatus.Starting, (await rooms.FindAsync(roomId, Cancellation))!.Status);
            await using var connection = await source.OpenConnectionAsync();
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    PostgresOrdinaryGameRepository.InsertGenesisAsync(
                        transaction, roomId, Guid.NewGuid(), Board(), Cancellation));
                await Assert.ThrowsAsync<DurableGameStateReplayException>(() =>
                    PostgresOrdinaryGameRepository.InsertGenesisAsync(
                        transaction, roomId, null, DurableGameStateReplay.CreateDeal(1, Card.AllCards.Take(31)), Cancellation));
                await PostgresOrdinaryGameRepository.InsertGenesisAsync(transaction, roomId, null, Board(), Cancellation);
                await AssertEmptyAsync(other);
                await transaction.RollbackAsync();
            }

            await AssertEmptyAsync(other);
            await StartAsync(source, roomId);
            await AssertStateAsync(other, roomId, null);
            Assert.Equal(MultiplayerRoomStatus.Started, (await rooms.FindAsync(roomId, Cancellation))!.Status);
            Assert.Equal(PlayerPosition.North, (await rooms.FindMembershipAsync(roomId, "partner", Cancellation))!.Seat);
        });

    [PostgresFact]
    public Task SeparateWritersSerializeSameKeyAndConflictingBids() =>
        WithDatabaseAsync(async (source, other, roomId) =>
        {
            await StartAsync(source, roomId);
            var first = new PostgresOrdinaryGameRepository(source);
            var second = new PostgresOrdinaryGameRepository(other);
            Assert.Equal(
                OpeningBidResult.Forbidden,
                await first.CommitOpeningBidAsync(roomId, "partner", 0, "key", BidType.Clubs, Cancellation));
            Assert.Equal(
                OpeningBidResult.Invalid,
                await first.CommitOpeningBidAsync(roomId, "host", 0, "key", BidType.Double, Cancellation));
            Assert.Equal(
                OpeningBidResult.Conflict,
                await first.CommitOpeningBidAsync(roomId, "host", 1, "key", BidType.Clubs, Cancellation));
            await AssertStateAsync(other, roomId, null);

            // Hold the row until two independent connections are both waiting.
            await using var blocker = await source.OpenConnectionAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using var locked = new NpgsqlCommand("SELECT game_id FROM belot_game.heads FOR UPDATE", blocker, transaction);
            await locked.ExecuteNonQueryAsync();
            var requests = new[]
            {
                first.CommitOpeningBidAsync(roomId, "host", 0, "key", BidType.Clubs, Cancellation),
                second.CommitOpeningBidAsync(roomId, "host", 0, "key", BidType.Clubs, Cancellation),
            };
            await WaitForWritersAsync(other);
            await transaction.CommitAsync();
            var results = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(results, x => x == OpeningBidResult.Accepted);
            Assert.Single(results, x => x == OpeningBidResult.AlreadyAccepted);

            Assert.Equal(
                OpeningBidResult.Conflict,
                await second.CommitOpeningBidAsync(roomId, "host", 0, "key", BidType.Pass, Cancellation));
            Assert.Equal(
                OpeningBidResult.Conflict,
                await second.CommitOpeningBidAsync(roomId, "host", 1, "key", BidType.Clubs, Cancellation));
            Assert.Equal(
                OpeningBidResult.Conflict,
                await first.CommitOpeningBidAsync(roomId, "host", 0, "other", BidType.Clubs, Cancellation));
            Assert.Equal(
                OpeningBidResult.Forbidden,
                await second.CommitOpeningBidAsync(roomId, "outsider", 0, "key", BidType.Clubs, Cancellation));
            await AssertStateAsync(other, roomId, BidType.Clubs);
        });

    [PostgresFact]
    public Task LateWriteFailureRollsBackEverythingAndOneCompetingCommandWins() =>
        WithDatabaseAsync(async (source, other, roomId) =>
        {
            await StartAsync(source, roomId);
            var first = new PostgresOrdinaryGameRepository(source);
            var second = new PostgresOrdinaryGameRepository(other);
            const string rejectAdvance = """
                CREATE FUNCTION belot_game.reject_advance() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'synthetic rollback'; END $$;
                CREATE TRIGGER reject_advance BEFORE UPDATE ON belot_game.heads
                FOR EACH ROW EXECUTE FUNCTION belot_game.reject_advance();
                """;
            await ExecuteAsync(source, rejectAdvance);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                first.CommitOpeningBidAsync(roomId, "host", 0, "one", BidType.Clubs, Cancellation));
            Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
            await AssertStateAsync(other, roomId, null);
            await ExecuteAsync(source, "DROP TRIGGER reject_advance ON belot_game.heads");

            var results = await Task.WhenAll(
                first.CommitOpeningBidAsync(roomId, "host", 0, "one", BidType.Clubs, Cancellation),
                second.CommitOpeningBidAsync(roomId, "host", 0, "two", BidType.Pass, Cancellation));
            Assert.Single(results, x => x == OpeningBidResult.Accepted);
            Assert.Single(results, x => x == OpeningBidResult.Conflict);
            var firstWon = results[0] == OpeningBidResult.Accepted;
            var bid = firstWon ? BidType.Clubs : BidType.Pass;
            var recreated = new PostgresOrdinaryGameRepository(other);
            Assert.Equal(
                OpeningBidResult.AlreadyAccepted,
                await recreated.CommitOpeningBidAsync(roomId, "host", 0, firstWon ? "one" : "two", bid, Cancellation));
            await AssertStateAsync(source, roomId, bid);
        });

    [PostgresFact]
    public Task V2GenesisRequiresTheCurrentStartAttempt() =>
        WithDatabaseAsync(async (source, other, _) =>
        {
            var clock = new CoordinatedMultiplayerStartTests.Clock();
            var rooms = new PostgresMultiplayerRoomRepository(source, clock);
            var registry = new PostgresLobbyInvitationRegistry(
                source, CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
            var created = await registry.CreateMultiplayerAsync("organizer", 4);
            var id = created.Room!.RoomId;
            await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, id, "organizer");
            var start = await registry.BeginAsync(id, "organizer", Cancellation);
            Assert.Equal(PrestartRoomStatus.Success, start.Status);
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PostgresOrdinaryGameRepository.InsertGenesisAsync(transaction, id, Guid.NewGuid(), Board(), Cancellation));
            await transaction.SaveAsync("ready");
            const string addUnseated = """
                INSERT INTO public.multiplayer_prestart_members (room_id, user_id, joined_at, is_ready)
                VALUES (@game, 'unseated', transaction_timestamp(), false)
                """;
            await using var mutation = new NpgsqlCommand(addUnseated, connection, transaction);
            mutation.Parameters.AddWithValue("game", id);
            await mutation.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PostgresOrdinaryGameRepository.InsertGenesisAsync(transaction, id, start.Lease!.AttemptId, Board(), Cancellation));
            await transaction.RollbackAsync("ready");
            await PostgresOrdinaryGameRepository.InsertGenesisAsync(transaction, id, start.Lease!.AttemptId, Board(), Cancellation);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM belot_game.seats", connection, transaction);
            Assert.Equal(4L, await count.ExecuteScalarAsync());
            await AssertEmptyAsync(other);
            await transaction.RollbackAsync();
            await AssertEmptyAsync(other);
        });

    [PostgresFact]
    public Task CorruptionBlocksACommitOrAnOtherwiseExactRetry() =>
        WithDatabaseAsync(async (source, other, roomId) =>
        {
            await StartAsync(source, roomId);
            var repository = new PostgresOrdinaryGameRepository(other);
            Task<OpeningBidResult> SubmitAsync() =>
                repository.CommitOpeningBidAsync(roomId, "host", 0, "fixed", BidType.Clubs, Cancellation);

            await ExecuteAsync(source, "UPDATE belot_game.seats SET generation = 2 WHERE seat = 1");
            await Assert.ThrowsAsync<InvalidOperationException>(SubmitAsync);
            await ExecuteAsync(source, "UPDATE belot_game.seats SET generation = 1 WHERE seat = 1");
            await AssertStateAsync(source, roomId, null);
            Assert.Equal(OpeningBidResult.Accepted, await SubmitAsync());
            await ExecuteAsync(source, "UPDATE belot_game.outbox SET public_event = '{}' WHERE sequence = 0");
            await Assert.ThrowsAsync<InvalidOperationException>(SubmitAsync);
        });

    [PostgresFact]
    public Task UnexpectedTailBlocksBothNewAndDuplicateCommands() =>
        WithDatabaseAsync(async (source, other, roomId) =>
        {
            await StartAsync(source, roomId);
            var repository = new PostgresOrdinaryGameRepository(other);
            Task<OpeningBidResult> SubmitAsync() =>
                repository.CommitOpeningBidAsync(roomId, "host", 0, "fixed", BidType.Pass, Cancellation);

            const string extraDeal = """
                INSERT INTO belot_game.deals (game_id, deal_number, canonical_deal)
                SELECT game_id, 2, canonical_deal FROM belot_game.deals WHERE deal_number = 1
                """;
            await ExecuteAsync(source, extraDeal);
            await Assert.ThrowsAsync<InvalidOperationException>(SubmitAsync);
            await ExecuteAsync(source, "DELETE FROM belot_game.deals WHERE deal_number = 2");
            await AssertStateAsync(other, roomId, null);
            Assert.Equal(OpeningBidResult.Accepted, await SubmitAsync());

            const string extraEvent = """
                INSERT INTO belot_game.outbox (game_id, api_revision, sequence, engine_revision, public_event)
                SELECT game_id, 1, 1, 1, public_event FROM belot_game.outbox WHERE sequence = 0
                """;
            await ExecuteAsync(source, extraEvent);
            await Assert.ThrowsAsync<InvalidOperationException>(SubmitAsync);
            await ExecuteAsync(source, "DELETE FROM belot_game.outbox WHERE sequence = 1");
            await AssertStateAsync(other, roomId, BidType.Pass);
        });

    private static DurableCanonicalDealDto Board() => DurableGameStateReplay.CreateDeal(1, Card.AllCards);

    private static async Task StartAsync(NpgsqlDataSource source, string roomId)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await PostgresOrdinaryGameRepository.InsertGenesisAsync(transaction, roomId, null, Board(), Cancellation);
        await using var complete = new NpgsqlCommand(
            "UPDATE public.multiplayer_rooms SET status = 'Started' WHERE room_id = @game AND status = 'Starting'",
            connection,
            transaction);
        complete.Parameters.AddWithValue("game", roomId);
        Assert.Equal(1, await complete.ExecuteNonQueryAsync());
        await transaction.CommitAsync();
    }

    private static async Task AssertEmptyAsync(NpgsqlDataSource source)
    {
        await using var command = source.CreateCommand(
            """
            SELECT (SELECT count(*) FROM belot_game.heads) +
                (SELECT count(*) FROM belot_game.deals) + (SELECT count(*) FROM belot_game.seats)
            """);
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }

    private static async Task AssertStateAsync(NpgsqlDataSource source, string roomId, BidType? bid)
    {
        await using var query = source.CreateCommand(
            """
            SELECT h.engine_revision, h.api_revision, h.last_sequence, h.replay_head, d.canonical_deal,
                (SELECT count(*) FROM belot_game.seats),
                (SELECT count(*) FROM belot_game.actions),
                (SELECT count(*) FROM belot_game.receipts),
                (SELECT count(*) FROM belot_game.outbox),
                (SELECT canonical_action FROM belot_game.actions),
                (SELECT public_event FROM belot_game.outbox)
            FROM belot_game.heads h JOIN belot_game.deals d USING(game_id) WHERE h.game_id = @game
            """);
        query.Parameters.AddWithValue("game", roomId);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var revision = bid.HasValue ? 1L : 0L;
        Assert.Equal(revision, reader.GetInt64(0));
        Assert.Equal(revision, reader.GetInt64(1));
        Assert.Equal(bid.HasValue ? 0 : -1, reader.GetInt32(2));
        Assert.Equal(4, reader.GetInt64(5));
        for (var index = 6; index <= 8; index++)
        {
            Assert.Equal(revision, reader.GetInt64(index));
        }

        Assert.True(reader.GetString(4) == JsonSerializer.Serialize(Board()), "Stored board order differs from genesis.");
        var head = JsonSerializer.Deserialize<DurableReplayHead>(reader.GetString(3))!;
        var actions = bid.HasValue
            ? new[] { JsonSerializer.Deserialize<DurableGameActionDto>(reader.GetString(9))! }
            : Array.Empty<DurableGameActionDto>();
        var transcript = new DurableMultiplayerTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            PlayerPosition.SouthNorthTeam,
            false,
            new[] { JsonSerializer.Deserialize<DurableCanonicalDealDto>(reader.GetString(4))! },
            actions);
        Assert.Equal(head, DurableReplayIntegrity.VerifyMultiplayer(DurableGameStateReplay.Serialize(transcript), head));
        if (bid.HasValue)
        {
            Assert.Equal((int)bid.Value, Assert.Single(transcript.Actions).Bid);
            var published = JsonSerializer.Deserialize<PublicGameEventDto>(reader.GetString(10))!;
            Assert.Equal("bid", published.Type);
            Assert.Equal(bid.Value.ToString(), published.Bid);
            Assert.Equal(0, published.Sequence);
            Assert.Null(published.Card);
            Assert.Null(published.Cards);
            Assert.Null(published.Announces);
        }

        Assert.False(await reader.ReadAsync());
    }

    private static async Task WaitForWritersAsync(NpgsqlDataSource source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var command = source.CreateCommand(
            """
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database()
                AND wait_event_type = 'Lock' AND query LIKE '%FOR UPDATE OF h%'
            """);
        while ((long)(await command.ExecuteScalarAsync(timeout.Token))! < 2)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task WithDatabaseAsync(Func<NpgsqlDataSource, NpgsqlDataSource, string, Task> test)
    {
        var builder = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(
            MultiplayerPrestartRepositoryTests.PostgresPrestartFactAttribute.ConnectionStringEnvironmentVariable)!);
        if (builder.Host is not ("localhost" or "127.0.0.1" or "::1")
            || builder.Database?.StartsWith("belot_test_", StringComparison.Ordinal) != true)
        {
            throw new InvalidOperationException("A disposable local belot_test_ cluster is required.");
        }

        // Separate database per case. Never reuse or drop the configured database.
        var name = "belot_test_ordinary_" + Guid.NewGuid().ToString("N");
        await using var admin = NpgsqlDataSource.Create(builder.ConnectionString);
        await ExecuteAsync(admin, "CREATE DATABASE " + name);
        try
        {
            builder.Database = name;
            await using var source = NpgsqlDataSource.Create(builder.ConnectionString);
            await using var other = NpgsqlDataSource.Create(builder.ConnectionString);
            const string roles = """
                DO $$ BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'anon') THEN CREATE ROLE anon NOLOGIN; END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'authenticated') THEN CREATE ROLE authenticated NOLOGIN; END IF;
                END $$;
                """;
            await ExecuteAsync(source, roles);
            var migrations = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Migrations"), "*.sql")
                .Order(StringComparer.Ordinal).ToArray();
            Assert.EndsWith("010_ordinary_game_foundation.sql", migrations[9]);
            foreach (var migration in migrations.Take(9))
            {
                await ExecuteAsync(source, await File.ReadAllTextAsync(migration));
            }

            var rooms = new PostgresMultiplayerRoomRepository(source);
            var hash = SHA256.HashData(new byte[] { 1, 2, 3 });
            var profiles = new Dictionary<string, string> { ["East"] = "random", ["North"] = "random", ["West"] = "random" };
            var room = await rooms.CreateAsync("host", 4, profiles, hash, Cancellation);
            Assert.Equal(
                MultiplayerRoomRepositoryStatus.Success,
                (await rooms.JoinAsync(room.RoomId, "partner", PlayerPosition.North, hash, Cancellation)).Status);
            foreach (var owner in new[] { "host", "partner" })
            {
                Assert.Equal(
                    MultiplayerRoomRepositoryStatus.Success,
                    (await rooms.SetReadyAsync(room.RoomId, owner, true, Cancellation)).Status);
            }

            Assert.Equal(
                MultiplayerRoomRepositoryStatus.Success,
                (await rooms.BeginStartAsync(room.RoomId, "host", Cancellation)).Status);

            // Exercise the revokes even on a cluster with permissive defaults. These
            // privileges exist solely in the per-case database discarded below.
            const string permissiveDefaults = """
                ALTER DEFAULT PRIVILEGES GRANT USAGE ON SCHEMAS TO PUBLIC, anon, authenticated;
                ALTER DEFAULT PRIVILEGES GRANT ALL ON TABLES TO PUBLIC, anon, authenticated;
                """;
            await ExecuteAsync(source, permissiveDefaults);
            await ExecuteAsync(source, await File.ReadAllTextAsync(migrations[9]));
            await test(source, other, room.RoomId);
        }
        finally
        {
            await ExecuteAsync(admin, "DROP DATABASE " + name);
        }
    }

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}

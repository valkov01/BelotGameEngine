namespace Belot.WebApi;

using Belot.Engine.Players;

using Npgsql;
using NpgsqlTypes;

internal sealed partial class PostgresMultiplayerRoomRepository
{
    public async ValueTask<PrestartMultiplayerRoom> CreatePrestartAsync(
        string hostUserId,
        int maximumHumanPlayers,
        CancellationToken cancellationToken)
    {
        MultiplayerPrestartRules.ValidateCreate(hostUserId, maximumHumanPlayers);
        var now = this.timeProvider.GetUtcNow();
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var room = await CreatePrestartInTransactionAsync(connection, transaction, hostUserId, maximumHumanPlayers, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return room;
    }

    internal static async Task<PrestartMultiplayerRoom> CreatePrestartInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string hostUserId,
        int maximumHumanPlayers,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var id = CreateRoomId();
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO multiplayer_rooms
                (room_id, host_user_id, created_at, status, maximum_human_players, bot_profiles, invitation_code_hash, room_version)
            VALUES (@room_id, @host, @created, 'WaitingForPlayers', @maximum, NULL, NULL, 2);
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("room_id", id);
            command.Parameters.AddWithValue("host", hostUserId);
            command.Parameters.AddWithValue("created", now);
            command.Parameters.AddWithValue("maximum", NpgsqlDbType.Smallint, (short)maximumHumanPlayers);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO multiplayer_prestart_members (room_id, user_id, seat, joined_at, is_ready)
            VALUES (@room_id, @user_id, 'South', @joined_at, FALSE);
            """,
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("room_id", id);
            command.Parameters.AddWithValue("user_id", hostUserId);
            command.Parameters.AddWithValue("joined_at", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var room = await ReadPrestartAsync(connection, transaction, id, cancellationToken)
            ?? throw new InvalidOperationException("The newly created prestart room could not be read.");
        return room;
    }

    public async ValueTask<PrestartMultiplayerRoom?> FindPrestartAsync(string roomId, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadPrestartAsync(connection, null, roomId, cancellationToken);
    }

    public ValueTask<PrestartRoomResult> AdmitVerifiedAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        this.MutatePrestartAsync(roomId, room => MultiplayerPrestartRules.Admit(room, userId), cancellationToken);

    public ValueTask<PrestartRoomResult> LeaveAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        this.MutatePrestartAsync(roomId, room => MultiplayerPrestartRules.Leave(room, userId), cancellationToken);

    public ValueTask<PrestartRoomResult> SelectSeatAsync(
        string roomId,
        string userId,
        PlayerPosition? seat,
        CancellationToken cancellationToken) =>
        this.MutatePrestartAsync(roomId, room => MultiplayerPrestartRules.SelectSeat(room, userId, seat), cancellationToken);

    public ValueTask<PrestartRoomResult> SetPrestartReadyAsync(
        string roomId,
        string userId,
        bool isReady,
        CancellationToken cancellationToken) =>
        this.MutatePrestartAsync(roomId, room => MultiplayerPrestartRules.SetReady(room, userId, isReady), cancellationToken);

    public ValueTask<PrestartRoomResult> SetBotAsync(string roomId, string userId, PlayerPosition seat, string? profile, CancellationToken cancellationToken) =>
        this.MutatePrestartAsync(roomId, room => MultiplayerPrestartRules.SetBot(room, userId, seat, profile), cancellationToken);

    public ValueTask<PrestartRoomResult> BeginPrestartAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        this.MutatePrestartAsync(roomId, room => MultiplayerPrestartRules.Begin(room, userId), cancellationToken);

    public async ValueTask<PrestartRoomResult> FinishPrestartAsync(string roomId, string userId, bool success, CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        await using (var command = new NpgsqlCommand(
            "SELECT host_user_id, status, prestart_attempt_id FROM multiplayer_rooms WHERE room_id = @room_id AND room_version = 2 FOR UPDATE;",
            connection, transaction))
        {
            command.Parameters.AddWithValue("room_id", roomId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotFound);
            }

            if (!string.Equals(reader.GetString(0), userId, StringComparison.Ordinal))
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotHost);
            }

            if (reader.GetString(1) != nameof(MultiplayerRoomStatus.Starting) || !reader.IsDBNull(2))
            {
                return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
            }
        }

        await using (var command = new NpgsqlCommand("UPDATE multiplayer_rooms SET status = @status WHERE room_id = @room_id;", connection, transaction))
        {
            command.Parameters.AddWithValue("room_id", roomId);
            command.Parameters.AddWithValue("status", success ? nameof(MultiplayerRoomStatus.Started) : nameof(MultiplayerRoomStatus.WaitingForPlayers));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var room = await ReadPrestartAsync(connection, transaction, roomId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new PrestartRoomResult(PrestartRoomStatus.Success, room);
    }

    private async ValueTask<PrestartRoomResult> MutatePrestartAsync(
        string roomId,
        Func<PrestartMultiplayerRoom, PrestartRoomResult> mutation,
        CancellationToken cancellationToken)
    {
        await using var connection = await this.dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var locked = await LockPrestartAsync(connection, transaction, roomId, cancellationToken);
        if (locked.Status != PrestartRoomStatus.Success)
        {
            return locked;
        }

        if (PrestartInvitationPolicy.IsWaitingDeadlineReached(locked.Room!, this.timeProvider.GetUtcNow()))
        {
            return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
        }

        var result = await ApplyPrestartMutationAsync(connection, transaction, locked.Room!, mutation, cancellationToken);
        if (result.Status == PrestartRoomStatus.Success
            && PrestartInvitationPolicy.IsWaitingDeadlineReached(locked.Room!, this.timeProvider.GetUtcNow()))
        {
            return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
        }

        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async ValueTask<PrestartRoomResult> LockPrestartAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string roomId,
        CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(
            "SELECT status FROM multiplayer_rooms WHERE room_id = @room_id AND room_version = 2 FOR UPDATE;",
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("room_id", roomId);
            var status = (string?)await command.ExecuteScalarAsync(cancellationToken);
            if (status is null)
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotFound);
            }

            if (status != nameof(MultiplayerRoomStatus.WaitingForPlayers))
            {
                return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
            }
        }

        var room = await ReadPrestartAsync(connection, transaction, roomId, cancellationToken)
            ?? throw new InvalidOperationException("The prestart room could not be read.");
        return new PrestartRoomResult(PrestartRoomStatus.Success, room);
    }

    // The caller must hold the version-2 room row lock on this transaction.
    internal static ValueTask<PrestartRoomResult> AdmitInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PrestartMultiplayerRoom room,
        string userId,
        CancellationToken cancellationToken) =>
        ApplyPrestartMutationAsync(connection, transaction, room, current => MultiplayerPrestartRules.Admit(current, userId), cancellationToken);

    internal static async ValueTask<PrestartRoomResult> ApplyPrestartMutationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PrestartMultiplayerRoom room,
        Func<PrestartMultiplayerRoom, PrestartRoomResult> mutation,
        CancellationToken cancellationToken)
    {
        var roomId = room.RoomId;
        var result = mutation(room);
        if (result.Status == PrestartRoomStatus.Success)
        {
            var removed = room.Members.SingleOrDefault(previous =>
                !result.Room!.Members.Any(current => string.Equals(current.UserId, previous.UserId, StringComparison.Ordinal)));
            if (removed is not null)
            {
                await using var delete = new NpgsqlCommand(
                    "DELETE FROM multiplayer_prestart_members WHERE room_id = @room_id AND user_id = @user_id;",
                    connection,
                    transaction);
                delete.Parameters.AddWithValue("room_id", roomId);
                delete.Parameters.AddWithValue("user_id", removed.UserId);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            var member = result.Room!.Members.SingleOrDefault(candidate => !room.Members.Contains(candidate));
            if (member is not null)
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO multiplayer_prestart_members (room_id, user_id, seat, joined_at, is_ready)
                    VALUES (@room_id, @user_id, @seat, @joined_at, @is_ready)
                    ON CONFLICT (room_id, user_id) DO UPDATE
                    SET seat = EXCLUDED.seat, is_ready = EXCLUDED.is_ready;
                    """,
                    connection,
                    transaction);
                insert.Parameters.AddWithValue("room_id", roomId);
                insert.Parameters.AddWithValue("user_id", member.UserId);
                insert.Parameters.AddWithValue("seat", NpgsqlDbType.Text, (object?)member.Seat?.ToString() ?? DBNull.Value);
                insert.Parameters.AddWithValue("joined_at", member.JoinedAt);
                insert.Parameters.AddWithValue("is_ready", member.IsReady);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var seat in room.Bots.Keys.Union(result.Room!.Bots.Keys))
            {
                room.Bots.TryGetValue(seat, out var previous);
                result.Room.Bots.TryGetValue(seat, out var next);
                if (previous == next)
                {
                    continue;
                }

                await using var botCommand = new NpgsqlCommand(
                    next is null
                        ? "DELETE FROM multiplayer_prestart_bots WHERE room_id = @room_id AND seat = @seat;"
                        : "INSERT INTO multiplayer_prestart_bots (room_id, seat, profile_id) VALUES (@room_id, @seat, @profile) ON CONFLICT (room_id, seat) DO UPDATE SET profile_id = EXCLUDED.profile_id;",
                    connection, transaction);
                botCommand.Parameters.AddWithValue("room_id", roomId);
                botCommand.Parameters.AddWithValue("seat", seat.ToString());
                if (next is not null)
                {
                    botCommand.Parameters.AddWithValue("profile", next);
                }

                await botCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            if (result.Room.Status != room.Status)
            {
                await using var update = new NpgsqlCommand("UPDATE multiplayer_rooms SET status = @status WHERE room_id = @room_id;", connection, transaction);
                update.Parameters.AddWithValue("room_id", roomId);
                update.Parameters.AddWithValue("status", result.Room.Status.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        return result;
    }

    internal static async ValueTask<PrestartMultiplayerRoom?> ReadPrestartAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string roomId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT room.host_user_id, room.created_at, room.maximum_human_players,
                member.user_id, member.seat, member.joined_at, member.is_ready, room.status,
                COALESCE((SELECT jsonb_object_agg(bot.seat, bot.profile_id)
                    FROM multiplayer_prestart_bots bot WHERE bot.room_id = room.room_id), '{}'::jsonb)::text
            FROM multiplayer_rooms AS room
            JOIN multiplayer_prestart_members AS member ON member.room_id = room.room_id
            WHERE room.room_id = @room_id AND room.room_version = 2
            ORDER BY member.joined_at, member.user_id;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("room_id", roomId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var host = reader.GetString(0);
        var created = reader.GetFieldValue<DateTimeOffset>(1);
        var maximum = reader.GetInt16(2);
        var status = Enum.Parse<MultiplayerRoomStatus>(reader.GetString(7));
        var botData = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(8))
            ?? throw new InvalidOperationException("Stored prestart bot configuration is invalid.");
        var bots = botData.ToDictionary(item => Enum.Parse<PlayerPosition>(item.Key), item => item.Value);
        var members = new List<PrestartRoomMember>();
        do
        {
            members.Add(new PrestartRoomMember(
                reader.GetString(3),
                reader.IsDBNull(4) ? null : Enum.Parse<PlayerPosition>(reader.GetString(4)),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetBoolean(6)));
        }
        while (await reader.ReadAsync(cancellationToken));

        return new PrestartMultiplayerRoom(
            roomId,
            host,
            created,
            maximum,
            members.AsReadOnly(),
            new System.Collections.ObjectModel.ReadOnlyDictionary<PlayerPosition, string>(bots),
            status);
    }
}

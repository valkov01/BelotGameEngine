namespace Belot.WebApi.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.Extensions.DependencyInjection;

using Npgsql;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class MultiplayerPrestartRepositoryTests
{
    private static readonly CancellationToken Cancellation = CancellationToken.None;

    [Fact]
    public async Task InMemoryMembershipSeatingReadinessAndConcurrency()
    {
        var repository = new InMemoryMultiplayerRoomRepository();
        await ExercisePrestartAsync(repository, repository, repository);
    }

    [PostgresPrestartFact]
    public async Task PostgresMigrationAndIndependentInstancesPreserveLegacyAndPrestartBehavior()
    {
        var raw = Environment.GetEnvironmentVariable(PostgresPrestartFactAttribute.ConnectionStringEnvironmentVariable)!;
        var builder = new NpgsqlConnectionStringBuilder(raw);
        if (builder.Host is not ("localhost" or "127.0.0.1" or "::1")
            || string.IsNullOrEmpty(builder.Database)
            || !builder.Database.StartsWith("belot_test_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Prestart tests require a disposable loopback belot_test_ database.");
        }

        await using var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            await using var roles = new NpgsqlCommand(
                """
                DO $roles$ BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'anon') THEN CREATE ROLE anon NOLOGIN; END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'authenticated') THEN CREATE ROLE authenticated NOLOGIN; END IF;
                END $roles$;
                """,
                connection);
            await roles.ExecuteNonQueryAsync();
        }

        await ApplyMigrationAsync(dataSource, "001_multiplayer_lobbies.sql");
        await ApplyMigrationAsync(dataSource, "002_multiplayer_starting.sql");
        await ApplyMigrationAsync(dataSource, "003_lobby_invitations.sql");
        var legacy = new PostgresMultiplayerRoomRepository(dataSource);
        var hash = SHA256.HashData(new byte[] { 1, 2, 3 });
        var profiles = new Dictionary<string, string> { ["East"] = "random", ["North"] = "random", ["West"] = "random" };
        var legacyRoom = await legacy.CreateAsync("legacy-host", 4, profiles, hash, Cancellation);
        Assert.Equal(
            MultiplayerRoomRepositoryStatus.Success,
            (await legacy.JoinAsync(legacyRoom.RoomId, "legacy-member", PlayerPosition.North, hash, Cancellation)).Status);

        await ApplyMigrationAsync(dataSource, "004_multiplayer_prestart_members.sql");
        var first = new PostgresMultiplayerRoomRepository(dataSource);
        var second = new PostgresMultiplayerRoomRepository(dataSource);
        var migrated = await first.FindAsync(legacyRoom.RoomId, Cancellation);
        Assert.NotNull(migrated);
        Assert.Equal(PlayerPosition.North, (await first.FindMembershipAsync(legacyRoom.RoomId, "legacy-member", Cancellation))!.Seat);
        Assert.Equal(
            MultiplayerRoomRepositoryStatus.Success,
            (await first.SetReadyAsync(legacyRoom.RoomId, "legacy-host", true, Cancellation)).Status);
        Assert.Equal(
            MultiplayerRoomRepositoryStatus.Success,
            (await first.SetReadyAsync(legacyRoom.RoomId, "legacy-member", true, Cancellation)).Status);
        Assert.Equal(
            MultiplayerRoomRepositoryStatus.Success,
            (await first.BeginStartAsync(legacyRoom.RoomId, "legacy-host", Cancellation)).Status);
        Assert.Equal(
            MultiplayerRoomRepositoryStatus.Success,
            (await first.CompleteStartAsync(legacyRoom.RoomId, "legacy-host", Cancellation)).Status);
        Assert.Null(await first.FindPrestartAsync(legacyRoom.RoomId, Cancellation));
        await ExercisePrestartAsync(first, second, first);

        await using var verifyConnection = await dataSource.OpenConnectionAsync();
        await using (var versionChecks = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM multiplayer_rooms AS room
            WHERE room_version = 2 AND (invitation_code_hash IS NOT NULL OR bot_profiles IS NOT NULL
                OR EXISTS (SELECT 1 FROM multiplayer_room_seats seat WHERE seat.room_id = room.room_id));
            """,
            verifyConnection))
        {
            Assert.Equal(0L, (long)(await versionChecks.ExecuteScalarAsync())!);
        }

        await using var permissions = new NpgsqlCommand(
            """
            SELECT relrowsecurity,
                has_table_privilege('anon', oid, 'SELECT'),
                has_table_privilege('authenticated', oid, 'SELECT'),
                EXISTS (SELECT 1 FROM aclexplode(COALESCE(relacl, acldefault('r', relowner))) a WHERE a.grantee = 0)
            FROM pg_class WHERE oid = 'public.multiplayer_prestart_members'::regclass;
            """,
            verifyConnection);
        await using var reader = await permissions.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.False(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.False(reader.GetBoolean(3));
    }

    [Fact]
    public void DependencyInjectionSharesTheExistingRepositoryInstance()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        Assert.Same(
            factory.Services.GetRequiredService<IMultiplayerRoomRepository>(),
            factory.Services.GetRequiredService<IMultiplayerPrestartRepository>());
    }

    [Fact]
    public async Task LegacyPublicJoinCannotAdmitIntoAPrestartRoom()
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IMultiplayerPrestartRepository>();
        var room = await repository.CreatePrestartAsync("host", 4, Cancellation);
        using var request = ApiFactory.CreateAuthenticatedRequest(
            HttpMethod.Post,
            $"/api/multiplayer/lobbies/{room.RoomId}/join",
            ApiFactory.CreateAccessToken("outsider"));
        request.Content = JsonContent.Create(new { invitationCode = "unverified", seat = "East" });

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Single((await repository.FindPrestartAsync(room.RoomId, Cancellation))!.Members);
    }

    private static async Task ExercisePrestartAsync(
        IMultiplayerPrestartRepository repository,
        IMultiplayerPrestartRepository otherInstance,
        IMultiplayerRoomRepository legacy)
    {
        var room = await repository.CreatePrestartAsync("host", 4, Cancellation);
        Assert.Equal(PlayerPosition.South, Assert.Single(room.Members).Seat);
        Assert.Equal("host", room.HostUserId);
        Assert.Null(await legacy.FindAsync(room.RoomId, Cancellation));
        Assert.Equal(
            MultiplayerRoomRepositoryStatus.NotFound,
            (await legacy.BeginStartAsync(room.RoomId, "host", Cancellation)).Status);

        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.AdmitVerifiedAsync(room.RoomId, "member-a", Cancellation)).Status);
        Assert.Null((await otherInstance.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Single(m => m.UserId == "member-a").Seat);
        Assert.Equal(
            PrestartRoomStatus.AlreadyMember,
            (await otherInstance.AdmitVerifiedAsync(room.RoomId, "member-a", Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.SeatRequired,
            (await repository.SetPrestartReadyAsync(room.RoomId, "member-a", true, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.NotMember,
            (await repository.SelectSeatAsync(room.RoomId, "outsider", PlayerPosition.East, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.NotMember,
            (await repository.SetPrestartReadyAsync(room.RoomId, "outsider", true, Cancellation)).Status);

        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SelectSeatAsync(room.RoomId, "host", PlayerPosition.West, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SelectSeatAsync(room.RoomId, "member-a", PlayerPosition.South, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.SeatOccupied,
            (await repository.SelectSeatAsync(room.RoomId, "host", PlayerPosition.South, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SetPrestartReadyAsync(room.RoomId, "member-a", true, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.MemberReady,
            (await repository.SelectSeatAsync(room.RoomId, "member-a", null, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.MemberReady,
            (await repository.SelectSeatAsync(room.RoomId, "member-a", PlayerPosition.North, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SetPrestartReadyAsync(room.RoomId, "member-a", false, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SelectSeatAsync(room.RoomId, "member-a", null, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SelectSeatAsync(room.RoomId, "host", PlayerPosition.North, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SelectSeatAsync(room.RoomId, "host", null, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.SelectSeatAsync(room.RoomId, "host", PlayerPosition.South, Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.AdmitVerifiedAsync(room.RoomId, "member-b", Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.Success,
            (await repository.AdmitVerifiedAsync(room.RoomId, "member-c", Cancellation)).Status);
        Assert.Equal(
            PrestartRoomStatus.RoomFull,
            (await repository.AdmitVerifiedAsync(room.RoomId, "member-d", Cancellation)).Status);

        var race = await Task.WhenAll(
            Task.Run(async () => await repository.SelectSeatAsync(room.RoomId, "member-a", PlayerPosition.East, Cancellation)),
            Task.Run(async () => await otherInstance.SelectSeatAsync(room.RoomId, "member-b", PlayerPosition.East, Cancellation)));
        Assert.Single(race, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(race, result => result.Status == PrestartRoomStatus.SeatOccupied);
        var current = (await otherInstance.FindPrestartAsync(room.RoomId, Cancellation))!;
        Assert.Equal("host", current.HostUserId);
        Assert.Equal(4, current.Members.Count);
        Assert.Single(current.Members, member => member.Seat == PlayerPosition.East);

        var capacityRoom = await repository.CreatePrestartAsync("capacity-host", 2, Cancellation);
        var admissions = await Task.WhenAll(
            Task.Run(async () => await repository.AdmitVerifiedAsync(capacityRoom.RoomId, "x", Cancellation)),
            Task.Run(async () => await otherInstance.AdmitVerifiedAsync(capacityRoom.RoomId, "y", Cancellation)));
        Assert.Single(admissions, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(admissions, result => result.Status == PrestartRoomStatus.RoomFull);

        var duplicateRoom = await repository.CreatePrestartAsync("duplicate-host", 4, Cancellation);
        var duplicate = await Task.WhenAll(
            Task.Run(async () => await repository.AdmitVerifiedAsync(duplicateRoom.RoomId, "same", Cancellation)),
            Task.Run(async () => await otherInstance.AdmitVerifiedAsync(duplicateRoom.RoomId, "same", Cancellation)));
        Assert.Single(duplicate, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(duplicate, result => result.Status == PrestartRoomStatus.AlreadyMember);
    }

    private static async Task ApplyMigrationAsync(NpgsqlDataSource dataSource, string name)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Migrations", name));
        await using var connection = await dataSource.OpenConnectionAsync();
        #pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
        #pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    public sealed class PostgresPrestartFactAttribute : FactAttribute
    {
        public const string ConnectionStringEnvironmentVariable = "BELOT_TEST_PRESTART_POSTGRES";

        public PostgresPrestartFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringEnvironmentVariable)))
            {
                this.Skip = $"Set {ConnectionStringEnvironmentVariable} to a disposable local belot_test_ PostgreSQL database.";
            }
        }
    }
}

namespace Belot.WebApi.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;

using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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
        var invitations = CreateRegistry();
        var coordinator = new InMemoryCoordinatedMultiplayerStart(invitations, repository);
        await ExercisePrestartAsync(repository, repository, repository);
        await ExerciseBotsAndStartAsync(
            repository,
            repository,
            repository,
            coordinator,
            (host, max) => invitations.CreateMultiplayerAsync(repository, host, max));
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
        await ApplyMigrationAsync(dataSource, "005_multiplayer_prestart_bots.sql");
        await ApplyMigrationAsync(dataSource, "006_invitation_quarantine.sql");
        await ApplyMigrationAsync(dataSource, "007_prestart_start_attempt.sql");
        await ApplyMigrationAsync(dataSource, "008_prestart_terminal_states.sql");
        await ApplyMigrationAsync(dataSource, "009_multiplayer_completion.sql");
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
        var completionClock = new CoordinatedMultiplayerStartTests.Clock();
        var completionRooms = new PostgresMultiplayerRoomRepository(dataSource, completionClock);
        var completionRegistry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerStartTests.Settings(), completionClock.Read, new SecureLobbyInvitationRandom());
        var legacyFinished = CoordinatedMultiplayerCompletionTests.FinishedGame((await first.FindAsync(legacyRoom.RoomId, Cancellation))!);
        Assert.Equal(PrestartRoomStatus.NotFound, await completionRegistry.CompleteAsync(legacyFinished, Cancellation));
        await CoordinatedMultiplayerCompletionTests.ExerciseAsync(
            completionRooms,
            first,
            completionRegistry,
            completionRegistry,
            completionRegistry,
            (host, max) => completionRegistry.CreateMultiplayerAsync(host, max));
        await ExerciseCompletionRollbackAsync(dataSource);
        var closureClock = new CoordinatedMultiplayerStartTests.Clock();
        var closureRooms = new PostgresMultiplayerRoomRepository(dataSource, closureClock);
        var closureRegistry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerStartTests.Settings(), closureClock.Read, new SecureLobbyInvitationRandom());
        Assert.Equal(PrestartRoomStatus.NotFound, (await closureRegistry.CancelAsync(legacyRoom.RoomId, "legacy-host", Cancellation)).Status);
        await CoordinatedMultiplayerClosureTests.ExerciseAsync(
            closureRooms,
            closureRegistry,
            closureRegistry,
            closureRegistry,
            (host, max) => closureRegistry.CreateMultiplayerAsync(host, max),
            (room, user) => closureRegistry.RotateMultiplayerAsync(room, user),
            (user, credential) => closureRegistry.RedeemMultiplayerAsync(user, credential, true),
            closureClock);
        await ExerciseClosureRollbackAndQuarantineAsync(dataSource, first);
        await ExerciseExpirationWaitingForStartAsync(dataSource, first);
        Assert.Equal(MultiplayerRoomStatus.Started, (await first.FindAsync(legacyRoom.RoomId, Cancellation))!.Status);
        await ExercisePrestartAsync(first, second, first);
        var startInvitations = new PostgresLobbyInvitationRegistry(dataSource, InvitationSettings(), () => DateTimeOffset.UtcNow, new SecureLobbyInvitationRandom());
        await ExerciseBotsAndStartAsync(
            first,
            second,
            first,
            startInvitations,
            (host, max) => startInvitations.CreateMultiplayerAsync(host, max));
        await ExerciseInvitationRedemptionAsync(dataSource, first);
        await ExerciseCoordinatedInvitationsAsync(dataSource, first);
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var coordinatedRooms = new PostgresMultiplayerRoomRepository(dataSource, clock);
        var coordinated = new PostgresLobbyInvitationRegistry(dataSource, CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
        await CoordinatedMultiplayerStartTests.ExerciseAsync(
            coordinatedRooms,
            first,
            coordinated,
            coordinated,
            (host, max) => coordinated.CreateMultiplayerAsync(host, max),
            (room, user) => coordinated.RotateMultiplayerAsync(room, user),
            (user, credential) => coordinated.RedeemMultiplayerAsync(user, credential, true),
            clock);
        await ExerciseStartRollbackAsync(dataSource, coordinatedRooms, coordinated);
        var departureClock = new CoordinatedMultiplayerStartTests.Clock();
        var departureRooms = new PostgresMultiplayerRoomRepository(dataSource, departureClock);
        var departureRegistry = new PostgresLobbyInvitationRegistry(dataSource, CoordinatedMultiplayerStartTests.Settings(), departureClock.Read, new SecureLobbyInvitationRandom());
        await PrestartDepartureTests.ExerciseAsync(
            departureRooms,
            new PostgresMultiplayerRoomRepository(dataSource, departureClock),
            departureRegistry,
            departureRegistry,
            departureRegistry,
            (host, max) => departureRegistry.CreateMultiplayerAsync(host, max),
            (user, credential) => departureRegistry.RedeemMultiplayerAsync(user, credential, true),
            departureClock);
        var maintenanceClock = new CoordinatedMultiplayerStartTests.Clock();
        var maintenanceRooms = new PostgresMultiplayerRoomRepository(dataSource, maintenanceClock);
        var maintenanceRegistry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerStartTests.Settings(), maintenanceClock.Read, new SecureLobbyInvitationRandom());
        maintenanceClock.Advance(TimeSpan.FromDays(365));
        await maintenanceRegistry.ExpireAsync(1000, Cancellation);
        var crossingRoom = await maintenanceRooms.CreatePrestartAsync("deadline-crossing", 4, Cancellation);
        maintenanceClock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(10));
        var reads = 0;
        maintenanceClock.OnRead = () =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                maintenanceClock.Advance(TimeSpan.FromTicks(10));
            }
        };
        try
        {
            Assert.Equal(
                PrestartRoomStatus.LobbyClosed,
                (await maintenanceRooms.SetPrestartReadyAsync(crossingRoom.RoomId, crossingRoom.HostUserId, true, Cancellation)).Status);
        }
        finally
        {
            maintenanceClock.OnRead = null;
        }

        Assert.False((await maintenanceRooms.FindPrestartAsync(crossingRoom.RoomId, Cancellation))!.Members.Single().IsReady);
        await maintenanceRegistry.ExpireAsync(1000, Cancellation);
        await MultiplayerMaintenanceTests.ExerciseAsync(
            maintenanceRooms,
            maintenanceRegistry,
            maintenanceRegistry,
            maintenanceRegistry,
            maintenanceRegistry,
            (host, max) => maintenanceRegistry.CreateMultiplayerAsync(host, max),
            maintenanceClock);
        var fixedRegistry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerClosureTests.Settings(), maintenanceClock.Read, new CoordinatedMultiplayerClosureTests.FixedCodeRandom(987654));
        await MultiplayerMaintenanceTests.ExerciseQuarantineAsync(
            maintenanceRooms, fixedRegistry, (host, max) => fixedRegistry.CreateMultiplayerAsync(host, max), maintenanceClock);
        Assert.Equal(PrestartRoomStatus.NotFound, (await first.LeaveAsync(legacyRoom.RoomId, "legacy-member", Cancellation)).Status);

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
            FROM pg_class WHERE oid IN ('public.multiplayer_prestart_members'::regclass, 'public.multiplayer_prestart_bots'::regclass);
            """,
            verifyConnection);
        await using var reader = await permissions.ExecuteReaderAsync();
        var permissionRows = 0;
        while (await reader.ReadAsync())
        {
            permissionRows++;
            Assert.True(reader.GetBoolean(0));
            Assert.False(reader.GetBoolean(1));
            Assert.False(reader.GetBoolean(2));
            Assert.False(reader.GetBoolean(3));
        }

        Assert.Equal(2, permissionRows);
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

    private static async Task ExerciseInvitationRedemptionAsync(
        NpgsqlDataSource dataSource,
        PostgresMultiplayerRoomRepository rooms)
    {
        var settings = LobbyInvitationSettings.Create(new LobbyInvitationOptions
        {
            CurrentKeyId = "test",
            Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
        });
        var now = DateTimeOffset.UtcNow;
        var registry = new PostgresLobbyInvitationRegistry(dataSource, settings, () => now, new SecureLobbyInvitationRandom());
        var otherRegistry = new PostgresLobbyInvitationRegistry(dataSource, settings, () => now, new SecureLobbyInvitationRandom());
        var room = await rooms.CreatePrestartAsync("host-invitation", 4, Cancellation);
        var request = new LobbyInvitationRequest(LobbyInvitationMode.Multiplayer, room.RoomId);
        var invitation = await registry.IssueAsync(request);
        Assert.True(invitation.IsIssued);

        Assert.Equal(PrestartRoomStatus.Success, (await registry.RedeemMultiplayerAsync("guest-a", invitation.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await otherRegistry.RedeemMultiplayerAsync("guest-b", invitation.LinkToken, false)).Status);
        Assert.Equal(PrestartRoomStatus.AlreadyMember, (await registry.RedeemMultiplayerAsync("guest-a", invitation.LinkToken, false)).Status);
        Assert.Equal(3, (await rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);

        foreach (var isCode in new[] { true, false })
        {
            var sharedRoom = await rooms.CreatePrestartAsync(isCode ? "pin-host" : "link-host", 4, Cancellation);
            var sharedInvitation = await registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.Multiplayer, sharedRoom.RoomId));
            var credential = isCode ? sharedInvitation.Code : sharedInvitation.LinkToken;
            var sharedResults = await Task.WhenAll(
                registry.RedeemMultiplayerAsync("shared-a", credential, isCode),
                otherRegistry.RedeemMultiplayerAsync("shared-b", credential, isCode),
                registry.RedeemMultiplayerAsync("shared-c", credential, isCode));
            Assert.All(sharedResults, result => Assert.Equal(PrestartRoomStatus.Success, result.Status));
            Assert.Equal(4, (await rooms.FindPrestartAsync(sharedRoom.RoomId, Cancellation))!.Members.Count);
        }

        var rotation = await otherRegistry.RotateAsync(request);
        Assert.True(rotation.IsIssued);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("stale", invitation.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("stale", invitation.LinkToken, false)).Status);
        Assert.Equal(3, (await rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);

        var teamRoom = await rooms.CreatePrestartAsync("team-room", 4, Cancellation);
        var wrongMode = await registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.TeamMatch, teamRoom.RoomId));
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("wrong-mode", wrongMode.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("wrong-mode", wrongMode.LinkToken, false)).Status);
        Assert.Single((await rooms.FindPrestartAsync(teamRoom.RoomId, Cancellation))!.Members);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE FUNCTION public.test_reject_redemption() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.user_id = 'rollback-user' THEN RAISE EXCEPTION 'rollback test'; END IF;
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER test_reject_redemption
            AFTER INSERT ON public.multiplayer_prestart_members DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION public.test_reject_redemption();
            """,
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<LobbyInvitationStorageException>(() =>
            registry.RedeemMultiplayerAsync("rollback-user", rotation.Code, true));
        Assert.Equal("The invitation storage operation failed.", error.Message);
        Assert.DoesNotContain((await rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members, member => member.UserId == "rollback-user");

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "DROP TRIGGER test_reject_redemption ON public.multiplayer_prestart_members; DROP FUNCTION public.test_reject_redemption();",
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        var raceRoom = await rooms.CreatePrestartAsync("race-invitation", 4, Cancellation);
        var raceRequest = new LobbyInvitationRequest(LobbyInvitationMode.Multiplayer, raceRoom.RoomId);
        var raceInvitation = await registry.IssueAsync(raceRequest);
        await using var blocker = await dataSource.OpenConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "SELECT room_id FROM multiplayer_rooms WHERE room_id = @room FOR UPDATE;", blocker, transaction))
        {
            command.Parameters.AddWithValue("room", raceRoom.RoomId);
            await command.ExecuteScalarAsync();
        }

        var redeem = registry.RedeemMultiplayerAsync("race-user", raceInvitation.Code, true);
        await WaitForBlockedQueryAsync(dataSource, "SELECT status FROM multiplayer_rooms%");
        var rotate = otherRegistry.RotateAsync(raceRequest);
        await WaitForBlockedQueryAsync(dataSource, "SELECT pg_advisory_xact_lock%");
        await transaction.CommitAsync();
        Assert.Equal(PrestartRoomStatus.Success, (await redeem).Status);
        Assert.True((await rotate).IsIssued);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("after-rotation", raceInvitation.Code, true)).Status);
        Assert.Contains((await rooms.FindPrestartAsync(raceRoom.RoomId, Cancellation))!.Members, member => member.UserId == "race-user");

        Assert.Equal(PrestartRoomStatus.Success, (await registry.RedeemMultiplayerAsync("last-guest", rotation.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.RoomFull, (await registry.RedeemMultiplayerAsync("over-capacity", rotation.Code, true)).Status);

        var expiryRoom = await rooms.CreatePrestartAsync("expiry-host", 4, Cancellation);
        var expiryInvitation = await registry.IssueAsync(new LobbyInvitationRequest(
            LobbyInvitationMode.Multiplayer,
            expiryRoom.RoomId,
            Lifetimes: new LobbyInvitationLifetimes(TimeSpan.FromMinutes(1), null)));
        await using var expiryBlocker = await dataSource.OpenConnectionAsync();
        await using var expiryTransaction = await expiryBlocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "SELECT room_id FROM multiplayer_rooms WHERE room_id = @room FOR UPDATE;", expiryBlocker, expiryTransaction))
        {
            command.Parameters.AddWithValue("room", expiryRoom.RoomId);
            await command.ExecuteScalarAsync();
        }

        var expiringRedemption = registry.RedeemMultiplayerAsync("late-user", expiryInvitation.LinkToken, false);
        await WaitForBlockedQueryAsync(dataSource, "SELECT status FROM multiplayer_rooms%");
        now = now.AddMinutes(1);
        await expiryTransaction.CommitAsync();
        Assert.Equal(PrestartRoomStatus.NotFound, (await expiringRedemption).Status);
        Assert.Single((await rooms.FindPrestartAsync(expiryRoom.RoomId, Cancellation))!.Members);

        var closedRoom = await rooms.CreatePrestartAsync("closed-host", 4, Cancellation);
        var closedInvitation = await registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.Multiplayer, closedRoom.RoomId));
        await registry.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, closedRoom.RoomId);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("late-user", closedInvitation.Code, true)).Status);
        Assert.Single((await rooms.FindPrestartAsync(closedRoom.RoomId, Cancellation))!.Members);

        var startingRoom = await rooms.CreatePrestartAsync("starting-host", 4, Cancellation);
        var startingInvitation = await registry.IssueAsync(new LobbyInvitationRequest(LobbyInvitationMode.Multiplayer, startingRoom.RoomId));
        await using var startingBlocker = await dataSource.OpenConnectionAsync();
        await using var startingTransaction = await startingBlocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "UPDATE multiplayer_rooms SET status = 'Starting' WHERE room_id = @room;", startingBlocker, startingTransaction))
        {
            command.Parameters.AddWithValue("room", startingRoom.RoomId);
            await command.ExecuteNonQueryAsync();
        }

        var lateRedemption = registry.RedeemMultiplayerAsync("late-user", startingInvitation.Code, true);
        await WaitForBlockedQueryAsync(dataSource, "SELECT status FROM multiplayer_rooms%");
        await startingTransaction.CommitAsync();
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await lateRedemption).Status);
        Assert.Single((await rooms.FindPrestartAsync(startingRoom.RoomId, Cancellation))!.Members);
    }

    private static async Task ExerciseCoordinatedInvitationsAsync(
        NpgsqlDataSource dataSource,
        PostgresMultiplayerRoomRepository rooms)
    {
        var settings = LobbyInvitationSettings.Create(new LobbyInvitationOptions
        {
            CurrentKeyId = "test",
            Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
            MaxAllocationAttempts = 1,
            CodeReuseQuarantine = TimeSpan.FromHours(2),
        });
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var random = new CoordinationRandom(900101, 900101, 900101, 900102, 900101, 900101, 900103, 900104, 900105, 900106, 900107, 900108, 900109, 900110, 900111, 900110, 900110);
        var registry = new PostgresLobbyInvitationRegistry(dataSource, settings, () => now, random);
        var created = await registry.CreateMultiplayerAsync("coordinated-host", 4);
        Assert.Equal(PrestartInvitationStatus.Success, created.Status);
        var room = created.Room!;
        var invitation = created.Invitation!;
        Assert.Equal(now, room.CreatedAt);
        Assert.Equal(now.AddHours(24), invitation.Invitation!.AdmissionExpiresAt);
        Assert.Null(invitation.Invitation.ReservationExpiresAt);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand("SELECT row_to_json(i)::text FROM public.lobby_invitations i WHERE invitation_id = @id;", connection))
        {
            command.Parameters.AddWithValue("id", invitation.Invitation.InvitationId);
            var stored = (string)(await command.ExecuteScalarAsync())!;
            Assert.DoesNotContain(invitation.Code!, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(invitation.LinkToken!, stored, StringComparison.Ordinal);
        }

        var failedCreate = await registry.CreateMultiplayerAsync("no-orphan", 4);
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, failedCreate.Status);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand("SELECT COUNT(*) FROM multiplayer_rooms WHERE host_user_id = 'no-orphan';", connection))
        {
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }

        Assert.Equal(PrestartRoomStatus.Success, (await registry.RedeemMultiplayerAsync("coordinated-guest", invitation.Code, true)).Status);
        Assert.Equal(PrestartInvitationStatus.NotHost, (await registry.RotateMultiplayerAsync(room.RoomId, "coordinated-guest")).Status);
        var failedRotation = await registry.RotateMultiplayerAsync(room.RoomId, "coordinated-host");
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, failedRotation.Status);
        Assert.Equal(LobbyInvitationResolveStatus.Resolved, (await registry.ResolveByLinkTokenAsync(invitation.LinkToken)).Status);
        now = now.AddHours(23);
        var rotated = await registry.RotateMultiplayerAsync(room.RoomId, "coordinated-host");
        Assert.Equal(PrestartInvitationStatus.Success, rotated.Status);
        Assert.Equal(invitation.Invitation.AdmissionExpiresAt, rotated.Invitation!.Invitation!.AdmissionExpiresAt);
        Assert.Null(rotated.Invitation.Invitation.ReservationExpiresAt);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("late", invitation.Code, true)).Status);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("late", invitation.LinkToken, false)).Status);
        Assert.Equal(2, (await rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);
        now = now.AddMinutes(10).AddTicks(-10);
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await registry.CreateMultiplayerAsync("quarantine", 4)).Status);
        now = now.AddTicks(10);
        var reused = await registry.CreateMultiplayerAsync("reused", 4);
        Assert.Equal(PrestartInvitationStatus.Success, reused.Status);
        Assert.Equal(invitation.Code, reused.Invitation!.Code);

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE FUNCTION public.test_reject_coordinated_invitation() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.target_id = (SELECT room_id FROM multiplayer_rooms WHERE host_user_id = 'rollback-host')
                    OR NEW.target_id = (SELECT room_id FROM multiplayer_rooms WHERE host_user_id = 'coordinated-host')
                THEN RAISE EXCEPTION 'rollback test'; END IF;
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER test_reject_coordinated_invitation
            AFTER INSERT ON public.lobby_invitations DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION public.test_reject_coordinated_invitation();
            """,
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => registry.CreateMultiplayerAsync("rollback-host", 4));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => registry.RotateMultiplayerAsync(room.RoomId, "coordinated-host"));
        Assert.Equal(LobbyInvitationResolveStatus.Resolved, (await registry.ResolveByCodeAsync(rotated.Invitation.Code)).Status);
        Assert.Equal(LobbyInvitationResolveStatus.Resolved, (await registry.ResolveByLinkTokenAsync(rotated.Invitation.LinkToken)).Status);
        Assert.Equal(2, (await rooms.FindPrestartAsync(room.RoomId, Cancellation))!.Members.Count);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM multiplayer_rooms WHERE host_user_id = 'rollback-host';
            DROP TRIGGER test_reject_coordinated_invitation ON public.lobby_invitations;
            DROP FUNCTION public.test_reject_coordinated_invitation();
            """,
            connection))
        {
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }

        var startRoom = await registry.CreateMultiplayerAsync("start-race-host", 4);
        await using var blocker = await dataSource.OpenConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("UPDATE multiplayer_rooms SET status = 'Starting' WHERE room_id = @room;", blocker, transaction))
        {
            command.Parameters.AddWithValue("room", startRoom.Room!.RoomId);
            await command.ExecuteNonQueryAsync();
        }

        var rotation = registry.RotateMultiplayerAsync(startRoom.Room!.RoomId, "start-race-host");
        await WaitForBlockedQueryAsync(dataSource, "SELECT status FROM multiplayer_rooms%");
        var redemption = registry.RedeemMultiplayerAsync("race-guest", startRoom.Invitation!.Code, true);
        await WaitForBlockedQueryAsync(dataSource, "SELECT pg_advisory_xact_lock%");
        await transaction.CommitAsync();
        Assert.Equal(PrestartInvitationStatus.LobbyClosed, (await rotation).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await redemption).Status);
        Assert.Equal(startRoom.Invitation.Invitation, await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, startRoom.Room.RoomId));

        var raceRoom = await registry.CreateMultiplayerAsync("rotate-race-host", 4);
        var concurrentRotation = registry.RotateMultiplayerAsync(raceRoom.Room!.RoomId, "rotate-race-host");
        var concurrentRedemption = registry.RedeemMultiplayerAsync("race-guest", raceRoom.Invitation!.Code, true);
        await Task.WhenAll(concurrentRotation, concurrentRedemption).WaitAsync(TimeSpan.FromSeconds(10));
        var raceRotationResult = await concurrentRotation;
        var raceRedemptionResult = await concurrentRedemption;
        Assert.Equal(PrestartInvitationStatus.Success, raceRotationResult.Status);
        Assert.Contains(raceRedemptionResult.Status, new[] { PrestartRoomStatus.Success, PrestartRoomStatus.NotFound });
        Assert.Equal(
            raceRedemptionResult.Status == PrestartRoomStatus.Success ? 2 : 1,
            (await rooms.FindPrestartAsync(raceRoom.Room.RoomId, Cancellation))!.Members.Count);
        Assert.Equal(PrestartRoomStatus.NotFound, (await registry.RedeemMultiplayerAsync("late", raceRoom.Invitation.LinkToken, false)).Status);

        await registry.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, reused.Room!.RoomId);
        Assert.Equal(PrestartInvitationStatus.AdmissionClosed, (await registry.RotateMultiplayerAsync(reused.Room.RoomId, "reused")).Status);
        now = now.AddMinutes(50);
        Assert.Equal(PrestartInvitationStatus.AdmissionClosed, (await registry.RotateMultiplayerAsync(room.RoomId, "coordinated-host")).Status);
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, room.RoomId));

        var deadlineRoom = await registry.CreateMultiplayerAsync("deadline-host", 4);
        random.OnNext = () => now = now.AddHours(24);
        Assert.Equal(PrestartInvitationStatus.AdmissionClosed, (await registry.RotateMultiplayerAsync(deadlineRoom.Room!.RoomId, "deadline-host")).Status);
        Assert.Equal(deadlineRoom.Invitation!.Invitation, await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, deadlineRoom.Room.RoomId));

        random.OnNext = null;
        var delayed = await registry.CreateMultiplayerAsync("delayed-host", 4);
        random.OnNext = () => now = now.AddMinutes(11);
        var delayedRotation = await registry.RotateMultiplayerAsync(delayed.Room!.RoomId, "delayed-host");
        random.OnNext = null;
        Assert.Equal(delayed.Invitation!.Invitation!.AdmissionExpiresAt, delayedRotation.Invitation!.Invitation!.AdmissionExpiresAt);
        now = now.AddMinutes(10).AddTicks(-10);
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await registry.CreateMultiplayerAsync("delayed-other", 4)).Status);
        now = now.AddTicks(10);
        Assert.Equal(PrestartInvitationStatus.Success, (await registry.CreateMultiplayerAsync("delayed-other", 4)).Status);
    }

    private static async Task ExerciseCompletionRollbackAsync(NpgsqlDataSource dataSource)
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var rooms = new PostgresMultiplayerRoomRepository(dataSource, clock);
        var registry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerClosureTests.Settings(), clock.Read, new CoordinatedMultiplayerClosureTests.FixedCodeRandom(654321));
        var created = await registry.CreateMultiplayerAsync("completion-rollback-host", 4);
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, created.Room!.RoomId, "completion-rollback-host");
        var lease = await registry.BeginAsync(created.Room.RoomId, "completion-rollback-host", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, (await registry.FinishAsync(lease.Lease!, true, Cancellation)).Status);
        var completed = CoordinatedMultiplayerCompletionTests.FinishedGame(
            MultiplayerPrestartRules.ToGameplayRoom((await rooms.FindPrestartAsync(created.Room.RoomId, Cancellation))!));
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE FUNCTION public.test_reject_completion() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.host_user_id = 'completion-rollback-host' AND NEW.completion_released_at IS NOT NULL
                THEN RAISE EXCEPTION 'rollback completion test'; END IF;
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER test_reject_completion
            AFTER UPDATE ON public.multiplayer_rooms DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION public.test_reject_completion();
            """,
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => registry.CompleteAsync(completed, Cancellation));
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, created.Room.RoomId));
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "DROP TRIGGER test_reject_completion ON public.multiplayer_rooms; DROP FUNCTION public.test_reject_completion();", connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(PrestartRoomStatus.Success, await registry.CompleteAsync(completed, Cancellation));
        clock.Advance(TimeSpan.FromMinutes(10));
        await CoordinatedMultiplayerCompletionTests.QuarantineAsync(
            rooms, registry, registry, registry, clock, (host, max) => registry.CreateMultiplayerAsync(host, max));
    }

    private static async Task ExerciseClosureRollbackAndQuarantineAsync(
        NpgsqlDataSource dataSource, PostgresMultiplayerRoomRepository rooms)
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        var registry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerClosureTests.Settings(), clock.Read, new CoordinatedMultiplayerClosureTests.FixedCodeRandom());
        var created = await registry.CreateMultiplayerAsync("rollback-closure-host", 4);
        var id = created.Room!.RoomId;
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE FUNCTION public.test_reject_closure() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.host_user_id = 'rollback-closure-host' AND NEW.status IN ('Cancelled', 'Expired')
                THEN RAISE EXCEPTION 'rollback closure test'; END IF;
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER test_reject_closure
            AFTER UPDATE ON public.multiplayer_rooms DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION public.test_reject_closure();
            """,
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => registry.CancelAsync(id, "rollback-closure-host", Cancellation));
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(id, Cancellation))!.Status);
        Assert.Equal(created.Invitation!.Invitation, await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, id));
        clock.Advance(TimeSpan.FromHours(24));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => registry.ExpireAsync(1000, Cancellation));
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(id, Cancellation))!.Status);
        Assert.Equal(created.Invitation.Invitation, await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, id));
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "DROP TRIGGER test_reject_closure ON public.multiplayer_rooms; DROP FUNCTION public.test_reject_closure();", connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(await registry.ExpireAsync(1000, Cancellation) >= 1);
        Assert.Equal(MultiplayerRoomStatus.Expired, (await rooms.FindPrestartAsync(id, Cancellation))!.Status);
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await registry.CreateMultiplayerAsync("quarantine-next", 4)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        var reused = await registry.CreateMultiplayerAsync("quarantine-next", 4);
        Assert.Equal(created.Invitation.Code, reused.Invitation!.Code);
        Assert.Equal(PrestartRoomStatus.Success, (await registry.CancelAsync(reused.Room!.RoomId, "quarantine-next", Cancellation)).Status);
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromTicks(10));
        Assert.Equal(PrestartInvitationStatus.AllocationFailed, (await registry.CreateMultiplayerAsync("quarantine-last", 4)).Status);
        clock.Advance(TimeSpan.FromTicks(10));
        Assert.Equal(created.Invitation.Code, (await registry.CreateMultiplayerAsync("quarantine-last", 4)).Invitation!.Code);
    }

    private static async Task ExerciseExpirationWaitingForStartAsync(
        NpgsqlDataSource dataSource, PostgresMultiplayerRoomRepository rooms)
    {
        var clock = new CoordinatedMultiplayerStartTests.Clock();
        clock.Advance(TimeSpan.FromDays(-1000));
        var registry = new PostgresLobbyInvitationRegistry(
            dataSource, CoordinatedMultiplayerStartTests.Settings(), clock.Read, new SecureLobbyInvitationRandom());
        var created = await registry.CreateMultiplayerAsync("locked-expiry-host", 4);
        clock.Advance(TimeSpan.FromHours(24));
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "UPDATE multiplayer_rooms SET status = 'Starting' WHERE room_id = @room;", connection, transaction))
        {
            command.Parameters.AddWithValue("room", created.Room!.RoomId);
            await command.ExecuteNonQueryAsync();
        }

        var cleanup = registry.ExpireAsync(10, Cancellation);
        await WaitForBlockedQueryAsync(dataSource, "SELECT room_id FROM multiplayer_rooms%");
        await transaction.CommitAsync();
        Assert.Equal(0, await cleanup.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(MultiplayerRoomStatus.Starting, (await rooms.FindPrestartAsync(created.Room!.RoomId, Cancellation))!.Status);
        Assert.NotNull(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, created.Room.RoomId));
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await registry.CancelAsync(created.Room.RoomId, "locked-expiry-host", Cancellation)).Status);
    }

    private static async Task ExerciseStartRollbackAsync(
        NpgsqlDataSource dataSource, PostgresMultiplayerRoomRepository rooms, PostgresLobbyInvitationRegistry registry)
    {
        var created = await registry.CreateMultiplayerAsync("rollback-start-host", 4);
        var roomId = created.Room!.RoomId;
        await CoordinatedMultiplayerStartTests.PrepareAsync(rooms, roomId, "rollback-start-host");
        var begin = await registry.BeginAsync(roomId, "rollback-start-host", Cancellation);
        Assert.Equal(PrestartRoomStatus.Success, begin.Status);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE FUNCTION public.test_reject_coordinated_start() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.status = 'Started' AND NEW.host_user_id = 'rollback-start-host'
                THEN RAISE EXCEPTION 'rollback start test'; END IF;
                RETURN NEW;
            END $$;
            CREATE CONSTRAINT TRIGGER test_reject_coordinated_start
            AFTER UPDATE ON public.multiplayer_rooms DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION public.test_reject_coordinated_start();
            """,
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() => registry.FinishAsync(begin.Lease!, true, Cancellation));
        Assert.Equal(MultiplayerRoomStatus.Starting, (await rooms.FindPrestartAsync(roomId, Cancellation))!.Status);
        Assert.Equal(created.Invitation!.Invitation, await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
        Assert.Equal(LobbyInvitationResolveStatus.Resolved, (await registry.ResolveByCodeAsync(created.Invitation.Code)).Status);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "DROP TRIGGER test_reject_coordinated_start ON public.multiplayer_rooms; DROP FUNCTION public.test_reject_coordinated_start();",
            connection))
        {
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(PrestartRoomStatus.Success, (await registry.FinishAsync(begin.Lease!, false, Cancellation)).Status);
        Assert.Equal(MultiplayerRoomStatus.WaitingForPlayers, (await rooms.FindPrestartAsync(roomId, Cancellation))!.Status);
        Assert.Equal(created.Invitation.Invitation, await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, roomId));
    }

    private static async Task WaitForBlockedQueryAsync(NpgsqlDataSource dataSource, string queryPattern)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var connection = await dataSource.OpenConnectionAsync(timeout.Token);
        while (true)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'
                    AND query LIKE @query);
                """,
                connection);
            command.Parameters.AddWithValue("query", queryPattern);
            if ((bool)(await command.ExecuteScalarAsync(timeout.Token))!)
            {
                return;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task ExerciseBotsAndStartAsync(
        IMultiplayerPrestartRepository repository,
        IMultiplayerPrestartRepository other,
        IMultiplayerRoomRepository legacy,
        ICoordinatedMultiplayerStart coordinator,
        Func<string, int, Task<PrestartInvitationResult>> create)
    {
        using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<MultiplayerGameStore>();
        var realtime = factory.Services.GetRequiredService<IMultiplayerRealtimePublisher>();
        var games = new MultiplayerGameService(legacy, repository, store, NullLogger<MultiplayerGameService>.Instance, realtime, () => coordinator, () => throw new InvalidOperationException());
        var otherStore = new MultiplayerGameStore(new ConfigurationBuilder().Build());
        var otherGames = new MultiplayerGameService(legacy, other, otherStore, NullLogger<MultiplayerGameService>.Instance, realtime, () => coordinator, () => throw new InvalidOperationException());

        var room = (await create("host", 4)).Room!;
        Assert.Equal(PrestartRoomStatus.NotEnoughPlayers, (await repository.BeginPrestartAsync(room.RoomId, "host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.AdmitVerifiedAsync(room.RoomId, "guest", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.NotHost, (await repository.SetBotAsync(room.RoomId, "guest", PlayerPosition.East, "random", Cancellation)).Status);
        Assert.Equal(MultiplayerGameServiceStatus.Forbidden, (await games.StartPrestartAsync(Caller("guest"), room.RoomId, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SelectSeatAsync(room.RoomId, "host", PlayerPosition.West, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SetBotAsync(room.RoomId, "host", PlayerPosition.South, "random", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.SeatOccupied, (await repository.SelectSeatAsync(room.RoomId, "guest", PlayerPosition.South, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.MembersNotReady, (await repository.BeginPrestartAsync(room.RoomId, "host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SelectSeatAsync(room.RoomId, "guest", PlayerPosition.North, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SetPrestartReadyAsync(room.RoomId, "host", true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SetPrestartReadyAsync(room.RoomId, "guest", true, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.SeatsIncomplete, (await repository.BeginPrestartAsync(room.RoomId, "host", Cancellation)).Status);
        foreach (var profile in new[] { "random", "beginner", "skilled", "expert", "master" })
        {
            Assert.Equal(PrestartRoomStatus.Success, (await repository.SetBotAsync(room.RoomId, "host", PlayerPosition.East, profile, Cancellation)).Status);
            Assert.Equal(profile, (await other.FindPrestartAsync(room.RoomId, Cancellation))!.Bots[PlayerPosition.East]);
        }

        Assert.Equal(PrestartRoomStatus.SeatOccupied, (await repository.SetBotAsync(room.RoomId, "host", PlayerPosition.West, "random", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.RoomFull, (await repository.AdmitVerifiedAsync(room.RoomId, "extra", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SetBotAsync(room.RoomId, "host", PlayerPosition.East, null, Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.SetBotAsync(room.RoomId, "host", PlayerPosition.East, "random", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.NotHost, (await repository.BeginPrestartAsync(room.RoomId, "guest", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.BeginPrestartAsync(room.RoomId, "host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await other.BeginPrestartAsync(room.RoomId, "host", Cancellation)).Status);
        Assert.Equal(PrestartRoomStatus.Success, (await repository.FinishPrestartAsync(room.RoomId, "host", false, Cancellation)).Status);
        var starts = await Task.WhenAll(
            Task.Run(() => games.StartPrestartAsync(Caller("host"), room.RoomId, Cancellation)),
            Task.Run(() => otherGames.StartPrestartAsync(Caller("host"), room.RoomId, Cancellation)));
        Assert.Single(starts, result => result.Status == MultiplayerGameServiceStatus.Success);
        Assert.Single(starts, result => result.Status is MultiplayerGameServiceStatus.Conflict or MultiplayerGameServiceStatus.Gone);
        var winningGames = starts[0].Status == MultiplayerGameServiceStatus.Success ? games : otherGames;
        var active = Assert.IsType<ActiveMultiplayerGame>(store.Find(room.RoomId) ?? otherStore.Find(room.RoomId));
        Assert.True(store.Find(room.RoomId) is null || otherStore.Find(room.RoomId) is null);
        Assert.Equal("random", active.Bots["South"]);
        Assert.Equal("random", active.Bots["East"]);
        Assert.NotNull(active.Players[PlayerPosition.South.Index()]);
        Assert.Null(active.Players[PlayerPosition.West.Index()]);
        Assert.Equal(PlayerPosition.West | PlayerPosition.North, active.Match.HumanSeats);
        Assert.Contains(active.Match.ToMove, new[] { PlayerPosition.West, PlayerPosition.North });
        var hostSnapshot = (await winningGames.GetSnapshotAsync(Caller("host"), room.RoomId, Cancellation)).Snapshot!;
        var guestSnapshot = (await winningGames.GetSnapshotAsync(Caller("guest"), room.RoomId, Cancellation)).Snapshot!;
        Assert.Equal(PlayerPosition.West, hostSnapshot.YourSeat);
        Assert.Equal(PlayerPosition.North, guestSnapshot.YourSeat);
        Assert.True(hostSnapshot.LastEventSequence >= 0);
        Assert.Equal(active.Match.GetView(PlayerPosition.West).Hand.Select(CardDto.From), hostSnapshot.State.Hand);
        Assert.Equal(active.Match.GetView(PlayerPosition.North).Hand.Select(CardDto.From), guestSnapshot.State.Hand);
        Assert.Equal(MultiplayerGameServiceStatus.Forbidden, (await winningGames.GetSnapshotAsync(Caller("outsider"), room.RoomId, Cancellation)).Status);
        var actor = active.Match.ToMove == PlayerPosition.West ? "host" : "guest";
        var move = await winningGames.SubmitActionAsync(
            Caller(actor),
            room.RoomId,
            new MultiplayerGameActionRequest { ExpectedRevision = 0, IdempotencyKey = "first-human-action", Bid = "Pass" },
            Cancellation);
        Assert.Equal(MultiplayerGameServiceStatus.Success, move.Status);
        Assert.Equal(PrestartRoomStatus.LobbyClosed, (await repository.SetBotAsync(room.RoomId, "host", PlayerPosition.South, null, Cancellation)).Status);

        var raceRoom = await repository.CreatePrestartAsync("race-host", 4, Cancellation);
        await repository.AdmitVerifiedAsync(raceRoom.RoomId, "race-guest", Cancellation);
        var race = await Task.WhenAll(
            Task.Run(async () => await repository.SelectSeatAsync(raceRoom.RoomId, "race-guest", PlayerPosition.East, Cancellation)),
            Task.Run(async () => await other.SetBotAsync(raceRoom.RoomId, "race-host", PlayerPosition.East, "random", Cancellation)));
        Assert.Single(race, result => result.Status == PrestartRoomStatus.Success);
        Assert.Single(race, result => result.Status == PrestartRoomStatus.SeatOccupied);

        var capacity = await repository.CreatePrestartAsync("capacity", 4, Cancellation);
        await repository.AdmitVerifiedAsync(capacity.RoomId, "a", Cancellation);
        await repository.AdmitVerifiedAsync(capacity.RoomId, "b", Cancellation);
        await repository.AdmitVerifiedAsync(capacity.RoomId, "c", Cancellation);
        Assert.Equal(PrestartRoomStatus.RoomFull, (await repository.SetBotAsync(capacity.RoomId, "capacity", PlayerPosition.East, "random", Cancellation)).Status);

        foreach (var profile in new[] { "random", "beginner", "skilled", "expert", "master" })
        {
            var group = (await create($"profile-{profile}", 4)).Room!;
            await repository.AdmitVerifiedAsync(group.RoomId, "guest", Cancellation);
            await repository.SelectSeatAsync(group.RoomId, "guest", PlayerPosition.North, Cancellation);
            await repository.SetPrestartReadyAsync(group.RoomId, $"profile-{profile}", true, Cancellation);
            await repository.SetPrestartReadyAsync(group.RoomId, "guest", true, Cancellation);
            await repository.SetBotAsync(group.RoomId, $"profile-{profile}", PlayerPosition.East, profile, Cancellation);
            await repository.SetBotAsync(group.RoomId, $"profile-{profile}", PlayerPosition.West, "random", Cancellation);
            Assert.Equal(MultiplayerGameServiceStatus.Success, (await games.StartPrestartAsync(Caller($"profile-{profile}"), group.RoomId, Cancellation)).Status);
            var game = store.Find(group.RoomId)!;
            Assert.Equal(BotProfiles.Create(profile).GetType(), game.Players[PlayerPosition.East.Index()]!.GetType());
        }

        foreach (var humanCount in new[] { 3, 4 })
        {
            var group = (await create($"host-{humanCount}", 4)).Room!;
            var seats = new[] { PlayerPosition.South, PlayerPosition.East, PlayerPosition.North, PlayerPosition.West };
            for (var index = 1; index < humanCount; index++)
            {
                var user = $"guest-{index}";
                Assert.Equal(PrestartRoomStatus.Success, (await repository.AdmitVerifiedAsync(group.RoomId, user, Cancellation)).Status);
                Assert.Equal(PrestartRoomStatus.Success, (await repository.SelectSeatAsync(group.RoomId, user, seats[index], Cancellation)).Status);
                Assert.Equal(PrestartRoomStatus.Success, (await repository.SetPrestartReadyAsync(group.RoomId, user, true, Cancellation)).Status);
            }

            Assert.Equal(PrestartRoomStatus.Success, (await repository.SetPrestartReadyAsync(group.RoomId, $"host-{humanCount}", true, Cancellation)).Status);
            for (var index = humanCount; index < 4; index++)
            {
                Assert.Equal(PrestartRoomStatus.Success, (await repository.SetBotAsync(group.RoomId, $"host-{humanCount}", seats[index], "beginner", Cancellation)).Status);
            }

            var started = await games.StartPrestartAsync(Caller($"host-{humanCount}"), group.RoomId, Cancellation);
            Assert.Equal(MultiplayerGameServiceStatus.Success, started.Status);
            Assert.Equal(humanCount, started.Room!.Members.Count);
            Assert.Equal(4 - humanCount, store.Find(group.RoomId)!.Bots.Count);
        }
    }

    private static LobbyInvitationSettings InvitationSettings() => LobbyInvitationSettings.Create(new LobbyInvitationOptions
    {
        CurrentKeyId = "test",
        Keys = new Dictionary<string, string> { ["test"] = Convert.ToBase64String(new byte[32]) },
    });

    private static InMemoryLobbyInvitationRegistry CreateRegistry() =>
        new(InvitationSettings(), () => DateTimeOffset.UtcNow, new SecureLobbyInvitationRandom());

    private static ClaimsPrincipal Caller(string userId) =>
        new(new ClaimsIdentity(new[] { new Claim("sub", userId) }, "test"));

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

    private sealed class CoordinationRandom(params int[] codes) : ILobbyInvitationRandom
    {
        private readonly Queue<int> codes = new(codes);
        private int sequence = 200000;

        public Action? OnNext { get; set; }

        public int NextInt32(int exclusiveMax)
        {
            this.OnNext?.Invoke();
            return this.codes.Dequeue();
        }

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(buffer, ++this.sequence);
        }
    }
}

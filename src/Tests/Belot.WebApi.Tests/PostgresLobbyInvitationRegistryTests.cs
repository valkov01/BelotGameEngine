namespace Belot.WebApi.Tests;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;

using Belot.Engine.Players;
using Belot.WebApi;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

using Npgsql;
using NpgsqlTypes;

using Xunit;

[Collection(PostgresLobbyInvitationCollection.Name)]
public sealed class PostgresLobbyInvitationRegistryTests
{
    private static readonly byte[] PrimaryKey = Enumerable.Range(0, LobbyInvitationKeyRing.MinimumKeyBytes)
        .Select(value => (byte)value)
        .ToArray();

    private static readonly byte[] NextKey = Enumerable.Range(32, LobbyInvitationKeyRing.MinimumKeyBytes)
        .Select(value => (byte)value)
        .ToArray();

    [PostgresInvitationFact]
    public async Task AdvisoryLockSharesCodesAcrossModesAndIndependentRegistryInstances()
    {
        await using var context = await TestDatabase.CreateAsync();
        var firstRandom = new DeterministicRandom(new[] { 42 });
        var first = await context.CreateRegistry(firstRandom).IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "room-a"));

        var collisionRandom = new DeterministicRandom(new[] { 42, 43 }, initialFillSequence: 10);
        var secondRegistry = context.CreateRegistry(collisionRandom);
        var second = await secondRegistry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "match-a"));

        Assert.Equal(LobbyInvitationIssueStatus.Issued, first.Status);
        Assert.Equal(LobbyInvitationIssueStatus.Issued, second.Status);
        Assert.Equal("000042", first.Code);
        Assert.Equal("000043", second.Code);

        const int count = 24;
        var random = new DeterministicRandom(Enumerable.Range(1000, count), initialFillSequence: 100);
        var registries = Enumerable.Range(0, count)
            .Select(_ => context.CreateRegistry(random))
            .ToArray();
        var results = await Task.WhenAll(registries.Select((registry, index) =>
            registry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, $"match-{index}"))));

        Assert.All(results, result => Assert.Equal(LobbyInvitationIssueStatus.Issued, result.Status));
        Assert.Equal(count, results.Select(result => result.Code).Distinct(StringComparer.Ordinal).Count());
    }

    private static async Task<string?> ReadReleaseReasonAsync(
        TestDatabase context,
        Guid invitationId)
    {
        await using var connection =
            await context.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT release_reason FROM public.lobby_invitations WHERE invitation_id = @id;",
            connection);
        command.Parameters.AddWithValue(
            "id",
            NpgsqlDbType.Uuid,
            invitationId);
        return (string?)await command.ExecuteScalarAsync();
    }

    [PostgresInvitationFact]
    public async Task IndependentRegistriesSerializeCompetingCandidatesForTheSamePin()
    {
        await using var context = await TestDatabase.CreateAsync(maxAllocationAttempts: 2);
        var firstRandom = new DeterministicRandom(new[] { 42, 43 }, initialFillSequence: 100);
        var secondRandom = new DeterministicRandom(new[] { 42, 44 }, initialFillSequence: 200);
        var firstRegistry = context.CreateRegistry(firstRandom);
        var secondRegistry = context.CreateRegistry(secondRandom);

        var results = await Task.WhenAll(
            firstRegistry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "room-a")),
            secondRegistry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "match-a")));

        Assert.All(results, result => Assert.Equal(LobbyInvitationIssueStatus.Issued, result.Status));
        Assert.Equal(2, results.Select(result => result.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("000042", results.Select(result => result.Code));
        Assert.Contains(2, new[] { firstRandom.CodesRequested, secondRandom.CodesRequested });
    }

    [PostgresInvitationFact]
    public async Task CredentialsPersistAcrossRegistryRecreationAndOnlyVerifiersAreStored()
    {
        await using var context = await TestDatabase.CreateAsync();
        var firstRegistry = context.CreateRegistry(new DeterministicRandom(new[] { 123456 }));
        var issued = await firstRegistry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "room"));
        var recreatedRegistry = context.CreateRegistry(new DeterministicRandom(Array.Empty<int>()));

        Assert.Equal(
            issued.Invitation,
            (await recreatedRegistry.ResolveByLinkTokenAsync(issued.LinkToken)).Invitation);
        Assert.Equal(
            issued.Invitation,
            (await recreatedRegistry.ResolveByCodeAsync(issued.Code)).Invitation);

        await using var connection = await context.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT code_key_id, octet_length(link_token_verifier), octet_length(code_verifier),
                row_to_json(invitation)::text
            FROM public.lobby_invitations AS invitation
            WHERE invitation_id = @invitation_id;
            """,
            connection);
        command.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, issued.Invitation!.InvitationId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("primary", reader.GetString(0));
        Assert.Equal(LobbyInvitationCredentials.VerifierLength, reader.GetInt32(1));
        Assert.Equal(LobbyInvitationCredentials.VerifierLength, reader.GetInt32(2));
        var persisted = reader.GetString(3);
        Assert.DoesNotContain(issued.Code!, persisted, StringComparison.Ordinal);
        Assert.DoesNotContain(issued.LinkToken!, persisted, StringComparison.Ordinal);
    }

    [PostgresInvitationFact]
    public async Task AdmissionClosureExpirationReleaseAndCodeQuarantineMatchLifecycleBoundaries()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        await using var context = await TestDatabase.CreateAsync(
            now,
            admissionLifetime: TimeSpan.FromMinutes(1),
            reservationLifetime: TimeSpan.FromMinutes(2),
            codeReuseQuarantine: TimeSpan.FromMinutes(3),
            maxAllocationAttempts: 1);
        var registry = context.CreateRegistry(new DeterministicRandom(new[] { 12, 12, 12, 13 }));
        var issued = await registry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "room"));

        context.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await registry.ResolveByCodeAsync(issued.Code)).Status);
        var closed = await registry.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, "room");
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await registry.ResolveByLinkTokenAsync(issued.LinkToken)).Status);
        Assert.True(closed!.IsReserved(context.Now));

        context.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await registry.ExpireDueAsync());
        Assert.Null(await registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "room"));
        var replacement = await registry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "match"));
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, replacement.Status);

        context.Advance(TimeSpan.FromMinutes(3));
        var available = await registry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "match"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, available.Status);
        Assert.Equal(issued.Code, available.Code);

        Assert.True(await registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            "match",
            LobbyInvitationReleaseReason.Completed));
        var released = await registry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "other"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, released.Status);
        Assert.Equal("000013", released.Code);
    }

    [PostgresInvitationFact]
    public async Task RotationIsAtomicChangesPinAndPreservesOriginalWhenAllocationFails()
    {
        await using var context = await TestDatabase.CreateAsync(maxAllocationAttempts: 2);
        var registry = context.CreateRegistry(new DeterministicRandom(new[] { 10, 10, 11 }));
        var original = await registry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "room"));
        var rotated = await registry.RotateAsync(context.Request(LobbyInvitationMode.Multiplayer, "room"));

        Assert.Equal(LobbyInvitationIssueStatus.Issued, rotated.Status);
        Assert.NotEqual(original.Code, rotated.Code);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await registry.ResolveByCodeAsync(original.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await registry.ResolveByLinkTokenAsync(original.LinkToken)).Status);
        Assert.Equal(
            rotated.Invitation,
            (await registry.ResolveByCodeAsync(rotated.Code)).Invitation);

        var failingContext = context.CreateRegistry(
            new DeterministicRandom(new[] { 20, 20 }, initialFillSequence: 20),
            maxAllocationAttempts: 1);
        var existing = await failingContext.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "match"));
        var failure = await failingContext.RotateAsync(context.Request(LobbyInvitationMode.TeamMatch, "match"));
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, failure.Status);
        Assert.Equal(existing.Invitation,
            await failingContext.FindActiveAsync(LobbyInvitationMode.TeamMatch, "match"));
        Assert.Equal(
            existing.Invitation,
            (await failingContext.ResolveByLinkTokenAsync(existing.LinkToken)).Invitation);

        var rollbackRegistry = context.CreateRegistry(
            new DeterministicRandom(new[] { 30, 31 }, initialFillSequence: 40));
        var rollbackOriginal = await rollbackRegistry.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "rollback"));
        await using (var connection = await context.DataSource.OpenConnectionAsync())
        await using (var constraint = new NpgsqlCommand(
            """
            ALTER TABLE public.lobby_invitations
            ADD CONSTRAINT test_reject_rotation
            CHECK (released_at IS NOT NULL OR target_id <> 'rollback') NOT VALID;
            """,
            connection))
        {
            await constraint.ExecuteNonQueryAsync();
        }

        var storageFailure = await Assert.ThrowsAsync<LobbyInvitationStorageException>(() =>
            rollbackRegistry.RotateAsync(context.Request(LobbyInvitationMode.Multiplayer, "rollback")));
        Assert.Equal("The invitation storage operation failed.", storageFailure.Message);
        Assert.Equal(
            rollbackOriginal.Invitation,
            await rollbackRegistry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "rollback"));
        Assert.Equal(
            rollbackOriginal.Invitation,
            (await rollbackRegistry.ResolveByLinkTokenAsync(rollbackOriginal.LinkToken)).Invitation);
    }

    [PostgresInvitationFact]
    public async Task ReusedPinNeverReactivatesOldTokenAndTokenVerifierUniquenessIsHistorical()
    {
        await using var context = await TestDatabase.CreateAsync(maxAllocationAttempts: 1);
        var registry = context.CreateRegistry(new DeterministicRandom(new[] { 0, 0 }));
        var original = await registry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "old"));
        Assert.True(await registry.ReleaseAsync(
            LobbyInvitationMode.Multiplayer,
            "old",
            LobbyInvitationReleaseReason.Revoked));

        var reused = await registry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "new"));
        Assert.Equal(original.Code, reused.Code);
        Assert.NotEqual(original.LinkToken, reused.LinkToken);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await registry.ResolveByLinkTokenAsync(original.LinkToken)).Status);
        Assert.Equal(
            reused.Invitation,
            (await registry.ResolveByCodeAsync(reused.Code)).Invitation);
    }

    [PostgresInvitationFact]
    public async Task HistoricalLinkTokenCollisionIsRejectedEvenAfterTheOriginalIsReleased()
    {
        await using var context = await TestDatabase.CreateAsync(maxAllocationAttempts: 1);
        var firstRegistry = context.CreateRegistry(
            new DeterministicRandom(new[] { 1 }, repeatLinkToken: true));
        var first = await firstRegistry.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "old"));
        Assert.True(await firstRegistry.ReleaseAsync(
            LobbyInvitationMode.Multiplayer,
            "old",
            LobbyInvitationReleaseReason.Cancelled));

        var secondRegistry = context.CreateRegistry(
            new DeterministicRandom(new[] { 2 }, repeatLinkToken: true));
        var collision = await secondRegistry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "new"));

        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, collision.Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await secondRegistry.ResolveByLinkTokenAsync(first.LinkToken)).Status);
    }

    [PostgresInvitationFact]
    public async Task PersistedKeyRotationAndMissingKeyFailClosed()
    {
        await using var context = await TestDatabase.CreateAsync();
        var initial = context.CreateRegistry(new DeterministicRandom(new[] { 777 }));
        var old = await initial.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "old"));

        var rotatedKeySettings = CreateSettings("next", ("primary", PrimaryKey), ("next", NextKey));
        var afterRotation = context.CreateRegistry(
            new DeterministicRandom(new[] { 777, 778 }, initialFillSequence: 10),
            rotatedKeySettings);
        var newer = await afterRotation.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "new"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, newer.Status);
        Assert.Equal("000778", newer.Code);
        Assert.Equal(
            old.Invitation,
            (await afterRotation.ResolveByCodeAsync(old.Code)).Invitation);
        Assert.Equal("next", await context.ReadCodeKeyIdAsync(newer.Invitation!.InvitationId));

        var missingOldKey = context.CreateRegistry(
            new DeterministicRandom(new[] { 779 }, initialFillSequence: 20),
            CreateSettings("next", ("next", NextKey)));
        Assert.Equal(
            LobbyInvitationIssueStatus.KeyRingIncomplete,
            (await missingOldKey.IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "another"))).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await missingOldKey.ResolveByCodeAsync(old.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await missingOldKey.ResolveByLinkTokenAsync(old.LinkToken)).Status);
    }

    [PostgresInvitationFact]
    public async Task ExplicitOrphanCleanupIsScopedAndMigrationDeniesPublicAndSupabaseRoles()
    {
        await using var context = await TestDatabase.CreateAsync();
        var registry = context.CreateRegistry(new DeterministicRandom(new[] { 1, 2, 3 }));
        var orphan = await registry.IssueAsync(
            context.Request(LobbyInvitationMode.TeamMatch, "old", "generation-a"));
        var current = await registry.IssueAsync(
            context.Request(LobbyInvitationMode.TeamMatch, "current", "generation-b"));
        var noGeneration = await registry.IssueAsync(context.Request(LobbyInvitationMode.TeamMatch, "legacy"));

        Assert.Equal(1, await registry.ReleaseOrphanedAsync(LobbyInvitationMode.TeamMatch, "generation-b"));
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await registry.ResolveByLinkTokenAsync(orphan.LinkToken)).Status);
        Assert.Equal(
            current.Invitation,
            await registry.FindActiveAsync(LobbyInvitationMode.TeamMatch, "current"));
        Assert.Equal(
            noGeneration.Invitation,
            await registry.FindActiveAsync(LobbyInvitationMode.TeamMatch, "legacy"));

        await using var connection = await context.DataSource.OpenConnectionAsync();
        await using (var permissions = new NpgsqlCommand(
            """
            SELECT relation.relrowsecurity,
                EXISTS
                (
                    SELECT 1
                    FROM aclexplode(COALESCE(relation.relacl, acldefault('r', relation.relowner))) AS grant_entry
                    WHERE grant_entry.grantee = 0
                ),
                has_table_privilege('anon', relation.oid, 'SELECT'),
                has_table_privilege('anon', relation.oid, 'INSERT'),
                has_table_privilege('authenticated', relation.oid, 'SELECT'),
                has_table_privilege('authenticated', relation.oid, 'UPDATE')
            FROM pg_class AS relation
            WHERE relation.oid = 'public.lobby_invitations'::regclass;
            """,
            connection))
        {
            await using var reader = await permissions.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.False(reader.GetBoolean(1));
            Assert.False(reader.GetBoolean(2));
            Assert.False(reader.GetBoolean(3));
            Assert.False(reader.GetBoolean(4));
            Assert.False(reader.GetBoolean(5));
        }

        await AssertRoleCannotReadAsync(connection, authenticated: false);
        await AssertRoleCannotReadAsync(connection, authenticated: true);
    }

    [PostgresInvitationFact]
    public async Task LifecycleMatchesInMemoryRegistryForDeterministicCredentials()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        await using var context = await TestDatabase.CreateAsync(
            now,
            admissionLifetime: TimeSpan.FromMinutes(2),
            reservationLifetime: TimeSpan.FromMinutes(3),
            codeReuseQuarantine: TimeSpan.FromMinutes(1));
        var settings = context.Settings;
        var postgresRandom = new DeterministicRandom(new[] { 123, 123, 124 });
        var memoryRandom = new DeterministicRandom(new[] { 123, 123, 124 });
        var postgres = context.CreateRegistry(postgresRandom);
        var memory = new InMemoryLobbyInvitationRegistry(settings, () => context.Now, memoryRandom);
        var request = context.Request(LobbyInvitationMode.TeamMatch, "match", "generation");

        var postgresIssued = await postgres.IssueAsync(request);
        var memoryIssued = await memory.IssueAsync(request);
        Assert.Equal(memoryIssued.Status, postgresIssued.Status);
        Assert.Equal(memoryIssued.LinkToken, postgresIssued.LinkToken);
        Assert.Equal(memoryIssued.Code, postgresIssued.Code);
        Assert.Equal(
            memoryIssued.Invitation,
            postgresIssued.Invitation! with { InvitationId = memoryIssued.Invitation!.InvitationId });

        context.Advance(TimeSpan.FromMinutes(2));
        var postgresResolution = await postgres.ResolveByCodeAsync(postgresIssued.Code);
        var memoryResolution = await memory.ResolveByCodeAsync(memoryIssued.Code);
        Assert.Equal(memoryResolution.Status, postgresResolution.Status);
        Assert.Equal(
            memoryResolution.Invitation,
            postgresResolution.Invitation! with { InvitationId = memoryResolution.Invitation!.InvitationId });

        var memoryClosed = await memory.CloseAdmissionAsync(request.Mode, request.TargetId);
        var postgresClosed = await postgres.CloseAdmissionAsync(request.Mode, request.TargetId);
        Assert.Equal(memoryClosed, postgresClosed! with { InvitationId = memoryClosed!.InvitationId });
        Assert.Equal(
            await memory.ReleaseAsync(request.Mode, request.TargetId, LobbyInvitationReleaseReason.Completed),
            await postgres.ReleaseAsync(request.Mode, request.TargetId, LobbyInvitationReleaseReason.Completed));
    }

    [PostgresInvitationFact]
    public async Task ExpirationQuarantineAndMissingKeyBehaviorMatchInMemoryProvider()
    {
        await using var context = await TestDatabase.CreateAsync(
            admissionLifetime: TimeSpan.FromMinutes(1),
            reservationLifetime: TimeSpan.FromMinutes(2),
            codeReuseQuarantine: TimeSpan.FromMinutes(3),
            maxAllocationAttempts: 1);
        var postgresRandom = new DeterministicRandom(new[] { 42, 42, 42 });
        var memoryRandom = new DeterministicRandom(new[] { 42, 42, 42 });
        var postgres = context.CreateRegistry(postgresRandom);
        var memory = new InMemoryLobbyInvitationRegistry(context.Settings, () => context.Now, memoryRandom);
        var request = context.Request(LobbyInvitationMode.TeamMatch, "match");

        var postgresIssued = await postgres.IssueAsync(request);
        var memoryIssued = await memory.IssueAsync(request);
        Assert.Equal(memoryIssued.Code, postgresIssued.Code);

        context.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(
            (await memory.ResolveByCodeAsync(memoryIssued.Code)).Status,
            (await postgres.ResolveByCodeAsync(postgresIssued.Code)).Status);
        context.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(await memory.ExpireDueAsync(), await postgres.ExpireDueAsync());

        var postgresQuarantined = await postgres.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "post-expiry"));
        var memoryQuarantined = await memory.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "post-expiry"));
        Assert.Equal(memoryQuarantined.Status, postgresQuarantined.Status);
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, postgresQuarantined.Status);

        context.Advance(TimeSpan.FromMinutes(3));
        var postgresReused = await postgres.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "post-quarantine"));
        var memoryReused = await memory.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "post-quarantine"));
        Assert.Equal(memoryReused.Status, postgresReused.Status);
        Assert.Equal(memoryReused.Code, postgresReused.Code);

        var keyMapField = typeof(LobbyInvitationKeyRing).GetField(
            "keys",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var configuredKeys = Assert.IsType<Dictionary<string, byte[]>>(
            keyMapField!.GetValue(context.Settings.KeyRing));
        configuredKeys.Remove("primary");

        var postgresMissingKey = await postgres.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "missing-key"));
        var memoryMissingKey = await memory.IssueAsync(
            context.Request(LobbyInvitationMode.Multiplayer, "missing-key"));
        Assert.Equal(memoryMissingKey.Status, postgresMissingKey.Status);
        Assert.Equal(LobbyInvitationIssueStatus.KeyRingIncomplete, postgresMissingKey.Status);
        Assert.Equal(
            (await memory.ResolveByCodeAsync(memoryReused.Code)).Status,
            (await postgres.ResolveByCodeAsync(postgresReused.Code)).Status);
        Assert.Equal(LobbyInvitationResolveStatus.NotFound, (await postgres.ResolveByCodeAsync(postgresReused.Code)).Status);
    }

    [PostgresInvitationFact]
    public async Task DatabaseErrorsAreSanitizedBeforeTheyEscapeTheRegistry()
    {
        await using var context = await TestDatabase.CreateAsync();
        await using (var connection = await context.DataSource.OpenConnectionAsync())
        await using (var drop = new NpgsqlCommand("DROP TABLE public.lobby_invitations;", connection))
        {
            await drop.ExecuteNonQueryAsync();
        }

        var exception = await Assert.ThrowsAsync<LobbyInvitationStorageException>(() =>
            context.CreateRegistry(new DeterministicRandom(new[] { 654321 })).IssueAsync(
                context.Request(LobbyInvitationMode.Multiplayer, "private-target")));

        Assert.Equal("The invitation storage operation failed.", exception.Message);
        Assert.DoesNotContain("private-target", exception.ToString(), StringComparison.Ordinal);
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamMatchCreationUsesSharedPinAndFixedDeadline()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using var context = await TestDatabase.CreateAsync(now);
        var multiplayer = await context
            .CreateRegistry(new DeterministicRandom(new[] { 234567 }))
            .IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "room"));
        Assert.Equal("234567", multiplayer.Code);

        var registry = context.CreateRegistry(
            new DeterministicRandom(new[] { 234567, 234568 }));
        var rooms = CreateTeamRooms(context);
        var creation = new TeamMatchCoordinatedCreationService(registry, rooms);
        var request = new CreateTeamMatchRequest
        {
            Name = "Postgres",
            ScheduledDeals = 10,
            BarometerEnabled = false,
            OrganizerTable = 2,
            OrganizerSeat = Belot.Engine.Players.PlayerPosition.North,
        };

        var created = await creation.CreateAsync("host", request);

        Assert.Equal(TeamMatchCreationStatus.Success, created.Status);
        Assert.Equal("234568", created.Invitation!.Code);
        Assert.NotEqual(created.Invitation.Code, created.Invitation.LinkToken);
        Assert.Equal("Postgres", created.Lobby!.Name);
        Assert.Equal(10, created.Lobby.ScheduledDeals);
        Assert.False(created.Lobby.BarometerEnabled);
        Assert.Equal(2, created.Lobby.YourSeat.Table);
        Assert.Equal(
            Belot.Engine.Players.PlayerPosition.North,
            created.Lobby.YourSeat.Seat);
        Assert.Equal(
            now.AddHours(24),
            created.Invitation.Invitation!.AdmissionExpiresAt);
        Assert.Null(created.Invitation.Invitation.ReservationExpiresAt);
        Assert.Equal(
            1,
            await context.CountActiveTeamInvitationsAsync());
        Assert.Equal(
            0,
            registry.PendingTeamMatchCompensationCountForAudit());
        Assert.Equal(
            new TeamMatchCompensationRetryResult(0, 0, 0),
            await registry.RetryPendingTeamMatchCompensationsAsync(8));
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
        var issuedIdentity = created.Invitation.Invitation!;
        var publishedCandidate = new TeamMatchCreationCandidate(
            issuedIdentity.TargetId,
            issuedIdentity.OwnerGeneration!,
            Guid.NewGuid(),
            "host",
            issuedIdentity.CreatedAt,
            issuedIdentity.AdmissionExpiresAt!.Value,
            "name",
            null,
            "one",
            "two",
            4,
            true,
            1,
            Belot.Engine.Players.PlayerPosition.South);
        Assert.False(await registry.CompensateTeamMatchAsync(
            publishedCandidate,
            issuedIdentity.InvitationId));
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            issuedIdentity.TargetId));

        context.Advance(TimeSpan.FromHours(24));
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await registry.ResolveByCodeAsync(created.Invitation.Code)).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Expired,
            rooms.GetLifecycleStateForAudit(created.Lobby.MatchId));
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamMatchAllocationFailureDoesNotPublish()
    {
        await using var context = await TestDatabase.CreateAsync(
            maxAllocationAttempts: 1);
        await context
            .CreateRegistry(new DeterministicRandom(new[] { 9 }))
            .IssueAsync(context.Request(LobbyInvitationMode.Multiplayer, "room"));
        var rooms = CreateTeamRooms(context);
        var creation = new TeamMatchCoordinatedCreationService(
            context.CreateRegistry(new DeterministicRandom(new[] { 9 })),
            rooms);

        var result = await creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());

        Assert.Equal(TeamMatchCreationStatus.AllocationFailed, result.Status);
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, result.Invitation!.Status);
        Assert.Equal(0, rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, rooms.CountStagedCreationsForAudit());
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamMatchDeadlineElapsedDuringAllocationDoesNotPublish()
    {
        await using var context = await TestDatabase.CreateAsync();
        var random = new DeterministicRandom(new[] { 55 })
        {
            OnNext = () => context.Advance(TimeSpan.FromHours(24)),
        };
        var registry = context.CreateRegistry(random);
        var rooms = CreateTeamRooms(context);

        var result = await new TeamMatchCoordinatedCreationService(registry, rooms)
            .CreateAsync("host", new CreateTeamMatchRequest());

        Assert.Equal(TeamMatchCreationStatus.AllocationFailed, result.Status);
        Assert.Equal(LobbyInvitationIssueStatus.AdmissionClosed, result.Invitation!.Status);
        Assert.Equal(0, rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, await context.CountActiveTeamInvitationsAsync());
    }

    [PostgresInvitationFact]
    public async Task RetryDuringBlockedCreationCommitLeavesInFlightInvitationAlone()
    {
        await using var context = await TestDatabase.CreateAsync();
        using var entered = new ManualResetEventSlim();
        var commitGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = context.CreateRegistry(
            new DeterministicRandom(new[] { 71 }),
            commit: async (transaction, cancellationToken) =>
            {
                entered.Set();
                await commitGate.Task.WaitAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
        var rooms = CreateTeamRooms(context);
        var creation = new TeamMatchCoordinatedCreationService(registry, rooms);

        var creating = creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(
            new TeamMatchCompensationRetryResult(0, 0, 1),
            await registry.RetryPendingTeamMatchCompensationsAsync(8));
        Assert.Equal(0, rooms.CountRegistryManagedRoomsForAudit());
        commitGate.SetResult();

        var created = await creating.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TeamMatchCreationStatus.Success, created.Status);
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby!.MatchId));
        Assert.Equal(0, registry.PendingTeamMatchCompensationCountForAudit());
    }

    [PostgresInvitationFact]
    public async Task RetryBeforeSuccessfulPublicationDoesNotCompensate()
    {
        await using var context = await TestDatabase.CreateAsync();
        var registry = context.CreateRegistry(
            new DeterministicRandom(new[] { 72 }));
        var rooms = CreateTeamRooms(context);
        var staged = rooms.StageRegistryManagedV2(
            "host",
            new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.Success, staged.Status);
        var candidate = staged.Candidate!;
        var issued = await registry.IssueTeamMatchAsync(candidate);
        Assert.True(issued.IsIssued);

        Assert.Equal(
            new TeamMatchCompensationRetryResult(0, 0, 1),
            await registry.RetryPendingTeamMatchCompensationsAsync(8));
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            candidate.MatchId));

        var lobby = registry.PublishTeamMatch(
            candidate,
            issued.Invitation!,
            rooms);
        Assert.Equal(candidate.MatchId, lobby.MatchId);
        Assert.Equal(0, registry.PendingTeamMatchCompensationCountForAudit());
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            candidate.MatchId));
    }

    [PostgresInvitationFact]
    public async Task DatabaseCommitFailureAndAmbiguousCommitDoNotPublishOrLeaveInvitation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var beforeCommitRooms = CreateTeamRooms(context);
        var beforeCommit = context.CreateRegistry(
            new DeterministicRandom(new[] { 81 }),
            commit: (_, _) => Task.FromException(
                new InvalidOperationException("Commit failed before acknowledgement.")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TeamMatchCoordinatedCreationService(beforeCommit, beforeCommitRooms)
                .CreateAsync("host", new CreateTeamMatchRequest()));
        Assert.Equal(0, beforeCommitRooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, beforeCommitRooms.CountStagedCreationsForAudit());
        Assert.Equal(0, await context.CountActiveTeamInvitationsAsync());

        var compensationFails = true;
        var ambiguous = context.CreateRegistry(
            new DeterministicRandom(new[] { 82 }, initialFillSequence: 10),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException("Commit acknowledgement lost.");
            },
            beforeCompensate: (_, _) => compensationFails
                ? Task.FromException(new InvalidOperationException(
                    "Compensation failed."))
                : Task.CompletedTask);
        var ambiguousRooms = CreateTeamRooms(context);
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(() =>
            new TeamMatchCoordinatedCreationService(ambiguous, ambiguousRooms)
                .CreateAsync("host", new CreateTeamMatchRequest()));
        Assert.Equal(0, ambiguousRooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, ambiguousRooms.CountStagedCreationsForAudit());
        Assert.Equal(1, ambiguous.PendingTeamMatchCompensationCountForAudit());
        Assert.Equal(1, await context.CountActiveTeamInvitationsAsync());

        compensationFails = false;
        Assert.Equal(
            new TeamMatchCompensationRetryResult(1, 1, 0),
            await ambiguous.RetryPendingTeamMatchCompensationsAsync(8));
        Assert.Equal(0, await context.CountActiveTeamInvitationsAsync());
        Assert.Equal(
            new TeamMatchCompensationRetryResult(0, 0, 0),
            await ambiguous.RetryPendingTeamMatchCompensationsAsync(8));
    }

    [PostgresInvitationFact]
    public async Task PublicationCompensationFailureIsRetriedWithoutPublishing()
    {
        await using var context = await TestDatabase.CreateAsync();
        var compensationFails = true;
        TeamMatchCreationCandidate? candidate = null;
        var rooms = CreateTeamRooms(
            context,
            staged =>
            {
                candidate = staged;
                throw new InvalidOperationException("Local publication failed.");
            });
        var registry = context.CreateRegistry(
            new DeterministicRandom(new[] { 91 }),
            beforeCompensate: (_, _) => compensationFails
                ? Task.FromException(new InvalidOperationException(
                    "Compensation failed."))
                : Task.CompletedTask);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TeamMatchCoordinatedCreationService(registry, rooms)
                .CreateAsync("host", new CreateTeamMatchRequest()));

        Assert.NotNull(candidate);
        Assert.Equal(0, rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, rooms.CountStagedCreationsForAudit());
        Assert.Equal(1, registry.PendingTeamMatchCompensationCountForAudit());
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            candidate!.MatchId));

        compensationFails = false;
        var retried = await registry.RetryPendingTeamMatchCompensationsAsync(1);
        Assert.Equal(new TeamMatchCompensationRetryResult(1, 1, 0), retried);
        Assert.Null(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            candidate.MatchId));
        Assert.Equal(
            new TeamMatchCompensationRetryResult(0, 0, 0),
            await registry.RetryPendingTeamMatchCompensationsAsync(1));
    }

    [PostgresInvitationFact]
    public async Task ConcurrentDuplicateRetriesOnlyOneClaimsCompensation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var compensationAttempt = 0;
        using var claimed = new ManualResetEventSlim();
        var proceed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rooms = CreateTeamRooms(
            context,
            _ => throw new InvalidOperationException("Publication failed."));
        var registry = context.CreateRegistry(
            new DeterministicRandom(new[] { 92 }),
            beforeCompensate: async (_, cancellationToken) =>
            {
                if (Interlocked.Increment(ref compensationAttempt) == 1)
                {
                    throw new InvalidOperationException("Initial compensation failed.");
                }

                claimed.Set();
                await proceed.Task.WaitAsync(cancellationToken);
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TeamMatchCoordinatedCreationService(registry, rooms)
                .CreateAsync("host", new CreateTeamMatchRequest()));
        Assert.Equal(1, registry.PendingTeamMatchCompensationCountForAudit());

        var first = registry.RetryPendingTeamMatchCompensationsAsync(8);
        Assert.True(claimed.Wait(TimeSpan.FromSeconds(10)));
        var second = await registry.RetryPendingTeamMatchCompensationsAsync(8);
        Assert.Equal(new TeamMatchCompensationRetryResult(0, 0, 1), second);
        proceed.SetResult();

        Assert.Equal(
            new TeamMatchCompensationRetryResult(1, 1, 0),
            await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, await context.CountActiveTeamInvitationsAsync());
    }

    [PostgresInvitationFact]
    public async Task PublicationFailureCompensatesOnlyTheExactOwnerAndInvitation()
    {
        await using var context = await TestDatabase.CreateAsync(
            maxAllocationAttempts: 1);
        TeamMatchCreationCandidate? candidate = null;
        var rooms = CreateTeamRooms(
            context,
            staged =>
            {
                candidate = staged;
                throw new InvalidOperationException("Local publication failed.");
            });
        var registry = context.CreateRegistry(
            new DeterministicRandom(new[] { 101 }));
        var creation = new TeamMatchCoordinatedCreationService(registry, rooms);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            creation.CreateAsync("host", new CreateTeamMatchRequest()));

        Assert.NotNull(candidate);
        Assert.Null(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            candidate!.MatchId));
        Assert.Equal(0, rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, rooms.CountStagedCreationsForAudit());
        var quarantineRooms = CreateTeamRooms(context);
        var quarantined = await new TeamMatchCoordinatedCreationService(
            context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 101 },
                    initialFillSequence: 5)),
            quarantineRooms).CreateAsync(
                "quarantined",
                new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.AllocationFailed, quarantined.Status);
        context.Advance(TimeSpan.FromMinutes(10));
        var reused = await new TeamMatchCoordinatedCreationService(
            context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 101 },
                    initialFillSequence: 10)),
            quarantineRooms).CreateAsync(
                "reused",
                new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.Success, reused.Status);
        Assert.Equal("000101", reused.Invitation!.Code);

        var other = context.CreateRegistry(
            new DeterministicRandom(new[] { 102 }, initialFillSequence: 20));
        var issued = await other.IssueAsync(
            context.Request(
                LobbyInvitationMode.TeamMatch,
                "exact-owner",
                "generation-current"));
        var exact = new TeamMatchCreationCandidate(
            "exact-owner",
            "generation-current",
            Guid.NewGuid(),
            "host",
            context.Now,
            context.Now.AddHours(24),
            "match",
            null,
            "one",
            "two",
            4,
            true,
            1,
            Belot.Engine.Players.PlayerPosition.South);
        Assert.False(await registry.CompensateTeamMatchAsync(
            exact with { OwnerGeneration = "generation-other" },
            issued.Invitation!.InvitationId));
        Assert.False(await registry.CompensateTeamMatchAsync(
            exact with { MatchId = "different-target" },
            issued.Invitation.InvitationId));
        Assert.False(await registry.CompensateTeamMatchAsync(
            exact,
            Guid.NewGuid()));
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            "exact-owner"));
        Assert.False(await registry.CompensateTeamMatchAsync(
            exact,
            issued.Invitation.InvitationId));
    }

    [PostgresInvitationFact]
    public async Task TeamAdmissionSharesCredentialsAndPreservesPrivacyAndReservations()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 301, 302, 303 },
                initialFillSequence: 100));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.Success, created.Status);
        var invitation = created.Invitation!;
        var active = await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby!.MatchId);
        var admission = new TeamMatchCoordinatedAdmissionService(
            registry,
            rooms);

        var firstPreview = await admission.PreviewAsync(
            "preview-user",
            invitation.Code,
            isCode: true);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            firstPreview.Status);
        var json = System.Text.Json.JsonSerializer.Serialize(
            firstPreview.Preview);
        Assert.DoesNotContain(
            "preview-user",
            json,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            invitation.Code!,
            json,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            invitation.LinkToken!,
            json,
            StringComparison.Ordinal);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            rooms.Get(created.Lobby.MatchId, "preview-user").Status);

        var reserved = rooms.Reserve(
            created.Lobby.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                2,
                PlayerPosition.West,
                "named-user"));
        Assert.Equal(TeamMatchLobbyStatus.Success, reserved.Status);
        var named = await admission.PreviewAsync(
            "named-user",
            invitation.LinkToken,
            isCode: false);
        Assert.Equal(
            new[] { new TeamMatchSeatAddress(2, PlayerPosition.West) },
            named.Preview!.SelectableSeats);
        var outsider = await admission.AdmitAsync(
            "outsider",
            invitation.Code,
            isCode: true,
            2,
            PlayerPosition.West);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Conflict,
            outsider.Status);
        var namedAdmission = await admission.AdmitAsync(
            "named-user",
            invitation.LinkToken,
            isCode: false,
            2,
            PlayerPosition.West);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            namedAdmission.Status);

        var competing = await Task.WhenAll(
            admission.AdmitAsync(
                "first",
                invitation.Code,
                isCode: true,
                1,
                PlayerPosition.East),
            admission.AdmitAsync(
                "second",
                invitation.LinkToken,
                isCode: false,
                1,
                PlayerPosition.East));
        Assert.Single(
            competing,
            result =>
                result.Status == TeamMatchInvitationAdmissionStatus.Success);
        Assert.Single(
            competing,
            result =>
                result.Status == TeamMatchInvitationAdmissionStatus.Conflict);
        var winner = competing.Single(
            result =>
                result.Status == TeamMatchInvitationAdmissionStatus.Success);
        var winnerUser = winner.Preview == competing[0].Preview
            ? "first"
            : "second";
        var repeated = await admission.AdmitAsync(
            winnerUser,
            invitation.Code,
            isCode: true,
            2,
            PlayerPosition.North);
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.East),
            repeated.Preview!.YourSeat);
        Assert.Empty(repeated.Preview.SelectableSeats);
        var activeAfterAdmission = await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId);
        Assert.Equal(
            active,
            activeAfterAdmission);
    }

    [PostgresInvitationFact]
    public async Task TeamAdmissionRejectsWrongModeForeignGenerationAndExpiredCredential()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 401, 402, 403, 404 },
                initialFillSequence: 200));
        var creation = new TeamMatchCoordinatedCreationService(
            registry,
            rooms);
        var created = await creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());
        var admission = new TeamMatchCoordinatedAdmissionService(
            registry,
            rooms);
        var wrongMode = await registry.IssueAsync(
            context.Request(
                LobbyInvitationMode.Multiplayer,
                "not-the-team-match"));
        var wrongModePreview = await admission.PreviewAsync(
            "guest",
            wrongMode.Code,
            isCode: true);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            wrongModePreview.Status);

        Assert.True(await registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby!.MatchId,
            LobbyInvitationReleaseReason.Revoked));
        var foreign = await registry.IssueAsync(
            context.Request(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId,
                "foreign-generation"));
        var foreignAdmission = await admission.AdmitAsync(
            "guest",
            foreign.LinkToken,
            isCode: false,
            1,
            PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            foreignAdmission.Status);

        var expired = await creation.CreateAsync(
            "other-host",
            new CreateTeamMatchRequest());
        context.Advance(TeamMatchLobbyService.WaitingLifetime);
        var expiredPreview = await admission.PreviewAsync(
            "late-guest",
            expired.Invitation!.Code,
            isCode: true);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            expiredPreview.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            rooms.Get(expired.Lobby!.MatchId, "late-guest").Status);
    }

    [PostgresInvitationFact]
    public async Task TeamAdmissionRechecksDeadlineWhileAdvisoryLockWaitsForMonitor()
    {
        await using var context = await TestDatabase.CreateAsync();
        using var admissionLockAttempted = new ManualResetEventSlim();
        var rooms = new TeamMatchLobbyService(
            null,
            (_, _) => new TeamMatchCoreCoordinator(4),
            timeProvider: new DatabaseClock(context),
            beforeRegistryAdmissionLock: admissionLockAttempted.Set);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 501 },
                initialFillSequence: 300));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var admission = new TeamMatchCoordinatedAdmissionService(
            registry,
            rooms);
        var roomMonitor = typeof(TeamMatchLobbyService)
            .GetField(
                "gate",
                BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rooms)!;
        using var monitorHeld = new ManualResetEventSlim();
        using var releaseMonitor = new ManualResetEventSlim();
        var blocker = Task.Run(() =>
        {
            lock (roomMonitor)
            {
                monitorHeld.Set();
                if (!releaseMonitor.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException(
                        "Team Match monitor was not released.");
                }
            }
        });

        Task<TeamMatchInvitationAdmissionResult>? admitting = null;
        try
        {
            Assert.True(monitorHeld.Wait(TimeSpan.FromSeconds(10)));
            admitting = admission.AdmitAsync(
                "guest",
                created.Invitation!.Code,
                isCode: true,
                1,
                PlayerPosition.East);
            Assert.True(admissionLockAttempted.Wait(
                TimeSpan.FromSeconds(10)));
            context.Advance(TeamMatchLobbyService.WaitingLifetime);
        }
        finally
        {
            releaseMonitor.Set();
        }

        await blocker;
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.NotFound,
            (await admitting!).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            rooms.Get(created.Lobby!.MatchId, "guest").Status);
    }

    [PostgresInvitationFact]
    public async Task TeamAdmissionSurvivesPostClaimCleanupFailure()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 601 },
                initialFillSequence: 400));
        var created = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var cleanupAttempts = 0;
        var admissionRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref cleanupAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "private cleanup diagnostic");
                }

                return Task.CompletedTask;
            });
        var admission = new TeamMatchCoordinatedAdmissionService(
            admissionRegistry,
            rooms);

        var admitted = await admission.AdmitAsync(
            "guest",
            created.Invitation!.Code,
            isCode: true,
            2,
            PlayerPosition.North);

        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            admitted.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.North),
            admitted.Preview!.YourSeat);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.North),
            rooms.Get(
                created.Lobby!.MatchId,
                "guest").Lobby!.YourSeat);
        var repeated = await admission.AdmitAsync(
            "guest",
            created.Invitation.LinkToken,
            isCode: false,
            1,
            PlayerPosition.West);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            repeated.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.North),
            repeated.Preview!.YourSeat);
        Assert.NotNull(await admissionRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
        Assert.Equal(3, cleanupAttempts);
    }

    [PostgresInvitationFact]
    public async Task TeamAdmissionCleanupFailureBeforeClaimLeavesSeatUnoccupied()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 602 },
                initialFillSequence: 500));
        var created = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var cleanupRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            afterTransactionDispose: (_, _) => throw new InvalidOperationException(
                "private cleanup diagnostic"));
        var admission = new TeamMatchCoordinatedAdmissionService(
            cleanupRegistry,
            rooms);

        var failure = await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => admission.AdmitAsync(
                "guest",
                "invalid",
                isCode: true,
                1,
                PlayerPosition.East));

        Assert.Equal(
            "The invitation storage cleanup failed.",
            failure.Message);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(
            "private cleanup diagnostic",
            failure.ToString(),
            StringComparison.Ordinal);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            rooms.Get(created.Lobby!.MatchId, "guest").Status);
        var host = rooms.Get(created.Lobby.MatchId, "host").Lobby!;
        Assert.False(host.Seats.Single(
            seat => seat.Table == 1
                && seat.Seat == PlayerPosition.East).IsOccupied);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationReplacesCredentialsAndPreservesRoomState()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 701 },
                initialFillSequence: 600));
        var created = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var admission = new TeamMatchCoordinatedAdmissionService(
            creationRegistry,
            rooms);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            (await admission.AdmitAsync(
                "guest",
                created.Invitation!.Code,
                isCode: true,
                1,
                PlayerPosition.North)).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby!.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.East,
                    "reserved")).Status);
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 702 },
                initialFillSequence: 610));
        var rotation = new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms);

        var result = await rotation.RotateAsync(
            created.Lobby.MatchId,
            "host");

        Assert.Equal(TeamMatchInvitationRotationStatus.Success, result.Status);
        Assert.NotEqual(created.Invitation.Code, result.Invitation!.Code);
        Assert.NotEqual(
            created.Invitation.LinkToken,
            result.Invitation.LinkToken);
        Assert.Equal(
            created.Invitation.Invitation!.AdmissionExpiresAt,
            result.Invitation.Invitation!.AdmissionExpiresAt);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await rotationRegistry.ResolveByCodeAsync(
                created.Invitation.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await rotationRegistry.ResolveByLinkTokenAsync(
                created.Invitation.LinkToken)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await rotationRegistry.ResolveByCodeAsync(
                result.Invitation.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await rotationRegistry.ResolveByLinkTokenAsync(
                result.Invitation.LinkToken)).Status);
        var lobby = rooms.Get(
            created.Lobby.MatchId,
            "host").Lobby!;
        Assert.True(lobby.Seats.Single(
            seat => seat.Table == 1
                && seat.Seat == PlayerPosition.North).IsOccupied);
        Assert.True(lobby.Seats.Single(
            seat => seat.Table == 2
                && seat.Seat == PlayerPosition.East).IsReserved);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationRejectsUnauthorizedExpiredCancelledAndAllocationFailure()
    {
        await using var context = await TestDatabase.CreateAsync();

        var unauthorizedRooms = CreateTeamRooms(context);
        var unauthorizedRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 711, 712 },
                initialFillSequence: 620));
        var unauthorized = await new TeamMatchCoordinatedCreationService(
            unauthorizedRegistry,
            unauthorizedRooms).CreateAsync(
                "host",
                new CreateTeamMatchRequest());
        var unauthorizedRotation = new TeamMatchCoordinatedRotationService(
            unauthorizedRegistry,
            unauthorizedRooms);
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Forbidden,
            (await unauthorizedRotation.RotateAsync(
                unauthorized.Lobby!.MatchId,
                "other")).Status);
        context.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            (await unauthorizedRotation.RotateAsync(
                unauthorized.Lobby.MatchId,
                "host")).Status);

        var allocationRooms = CreateTeamRooms(context);
        var allocationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 713, 713 },
                initialFillSequence: 630),
            maxAllocationAttempts: 1);
        var allocation = await new TeamMatchCoordinatedCreationService(
            allocationRegistry,
            allocationRooms).CreateAsync(
                "allocation-host",
                new CreateTeamMatchRequest());
        var allocationResult =
            await new TeamMatchCoordinatedRotationService(
                allocationRegistry,
                allocationRooms).RotateAsync(
                    allocation.Lobby!.MatchId,
                    "allocation-host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.AllocationFailed,
            allocationResult.Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await allocationRegistry.ResolveByCodeAsync(
                allocation.Invitation!.Code)).Status);
        var stillAdmitted = await new TeamMatchCoordinatedAdmissionService(
            allocationRegistry,
            allocationRooms).AdmitAsync(
                "still-admitted",
                allocation.Invitation.Code,
                isCode: true,
                1,
                PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            stillAdmitted.Status);

        var cancelledRooms = CreateTeamRooms(context);
        var cancelledRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 714 },
                initialFillSequence: 640));
        var cancelled = await new TeamMatchCoordinatedCreationService(
            cancelledRegistry,
            cancelledRooms).CreateAsync(
                "cancel-host",
                new CreateTeamMatchRequest());
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            (await new TeamMatchCoordinatedLifecycleService(
                cancelledRegistry,
                cancelledRooms).CancelAsync(
                cancelled.Lobby!.MatchId,
                "cancel-host")).Status);
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            (await new TeamMatchCoordinatedRotationService(
                cancelledRegistry,
                cancelledRooms).RotateAsync(
                    cancelled.Lobby.MatchId,
                    "cancel-host")).Status);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationSerializesConcurrentAdmission()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 721 },
                initialFillSequence: 650));
        var created = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 722 },
                initialFillSequence: 660));
        var rotation = new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms);
        var admission = new TeamMatchCoordinatedAdmissionService(
            rotationRegistry,
            rooms);

        var rotating = rotation.RotateAsync(
            created.Lobby!.MatchId,
            "host");
        var admitting = admission.AdmitAsync(
            "guest",
            created.Invitation!.Code,
            isCode: true,
            1,
            PlayerPosition.East);
        var result = await rotating;
        var admitted = await admitting;

        Assert.Equal(TeamMatchInvitationRotationStatus.Success, result.Status);
        if (admitted.Status == TeamMatchInvitationAdmissionStatus.NotFound)
        {
            admitted = await admission.AdmitAsync(
                "guest",
                result.Invitation!.LinkToken,
                isCode: false,
                1,
                PlayerPosition.East);
        }

        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            admitted.Status);
        Assert.Equal(
            result.Invitation!.Invitation,
            await rotationRegistry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId));
    }

    [PostgresInvitationFact]
    public async Task TeamRotationProtectsExactInvitationAndOwnerGeneration()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 731, 732, 733 },
                initialFillSequence: 670));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        Assert.True(await registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby!.MatchId,
            LobbyInvitationReleaseReason.Revoked));
        var foreign = await registry.IssueAsync(
            context.Request(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId,
                "foreign-generation"));

        var result = await new TeamMatchCoordinatedRotationService(
            registry,
            rooms).RotateAsync(
                created.Lobby.MatchId,
                "host");

        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            result.Status);
        Assert.Equal(
            foreign.Invitation,
            await registry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId));
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await registry.ResolveByCodeAsync(foreign.Code)).Status);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationRollbackAmbiguousCommitAndCleanupOutcomesAreSafe()
    {
        await using var context = await TestDatabase.CreateAsync();

        var rollbackRooms = CreateTeamRooms(context);
        var rollbackCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 741 },
                initialFillSequence: 680));
        var rollbackCreated = await new TeamMatchCoordinatedCreationService(
            rollbackCreation,
            rollbackRooms).CreateAsync(
                "rollback-host",
                new CreateTeamMatchRequest());
        var rollbackRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 742 },
                initialFillSequence: 690),
            commit: (_, _) => throw new InvalidOperationException(
                "commit failed before acknowledgement"));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => new TeamMatchCoordinatedRotationService(
                rollbackRegistry,
                rollbackRooms).RotateAsync(
                    rollbackCreated.Lobby!.MatchId,
                    "rollback-host"));
        Assert.Equal(
            rollbackCreated.Invitation!.Invitation,
            await rollbackRegistry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                rollbackCreated.Lobby.MatchId));
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await rollbackRegistry.ResolveByCodeAsync(
                rollbackCreated.Invitation.Code)).Status);

        var ambiguousRooms = CreateTeamRooms(context);
        var ambiguousCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 743 },
                initialFillSequence: 700));
        var ambiguousCreated = await new TeamMatchCoordinatedCreationService(
            ambiguousCreation,
            ambiguousRooms).CreateAsync(
                "ambiguous-host",
                new CreateTeamMatchRequest());
        var ambiguousCleanupAttempts = 0;
        var ambiguousRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 744 },
                initialFillSequence: 710),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException(
                    "commit acknowledgement was lost");
            },
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref ambiguousCleanupAttempts) <= 2)
                {
                    throw new InvalidOperationException(
                        "private ambiguous cleanup detail");
                }

                return Task.CompletedTask;
            });
        var ambiguousResult =
            await new TeamMatchCoordinatedRotationService(
                ambiguousRegistry,
                ambiguousRooms).RotateAsync(
                    ambiguousCreated.Lobby!.MatchId,
                    "ambiguous-host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            ambiguousResult.Status);
        Assert.Equal(
            ambiguousResult.Invitation!.Invitation,
            await ambiguousRegistry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                ambiguousCreated.Lobby.MatchId));

        var cleanupRooms = CreateTeamRooms(context);
        var cleanupCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 745 },
                initialFillSequence: 720));
        var cleanupCreated = await new TeamMatchCoordinatedCreationService(
            cleanupCreation,
            cleanupRooms).CreateAsync(
                "cleanup-host",
                new CreateTeamMatchRequest());
        var cleanupAttempts = 0;
        var cleanupRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 746 },
                initialFillSequence: 730),
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref cleanupAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "private post-commit cleanup detail");
                }

                return Task.CompletedTask;
            });
        var cleanupResult =
            await new TeamMatchCoordinatedRotationService(
                cleanupRegistry,
                cleanupRooms).RotateAsync(
                    cleanupCreated.Lobby!.MatchId,
                    "cleanup-host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            cleanupResult.Status);
        Assert.Equal(
            cleanupResult.Invitation!.Invitation,
            await cleanupRegistry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                cleanupCreated.Lobby.MatchId));
        Assert.NotNull(await new TeamMatchCoordinatedAdmissionService(
                cleanupRegistry,
                cleanupRooms).PreviewAsync(
                    "preview-user",
                    cleanupResult.Invitation.Code,
                    isCode: true));
    }

    [PostgresInvitationFact]
    public async Task TeamRotationPreCommitAndCleanupFailureRollsBackLeaseAndRetries()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 751 },
                initialFillSequence: 740));
        var created = await new TeamMatchCoordinatedCreationService(
            creation,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var cleanupAttempts = 0;
        var operationAttempts = 0;
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 752, 753 },
                initialFillSequence: 750),
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref cleanupAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "private cleanup detail");
                }

                return Task.CompletedTask;
            },
            beforeTeamMatchRotationOperation: (_, _) =>
            {
                if (Interlocked.Increment(ref operationAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "operation failed before commit");
                }

                return Task.CompletedTask;
            });
        var rotation = new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms);

        var failure = await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => rotation.RotateAsync(
                created.Lobby!.MatchId,
                "host"));
        Assert.DoesNotContain(
            "private cleanup detail",
            failure.ToString(),
            StringComparison.Ordinal);
        var oldAdmission = await new TeamMatchCoordinatedAdmissionService(
            rotationRegistry,
            rooms).AdmitAsync(
                "old-user",
                created.Invitation!.Code,
                isCode: true,
                1,
                PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            oldAdmission.Status);
        var rotated = await rotation.RotateAsync(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotated.Status);
        var newAdmission = await new TeamMatchCoordinatedAdmissionService(
            rotationRegistry,
            rooms).AdmitAsync(
                "new-user",
                rotated.Invitation!.LinkToken,
                isCode: false,
                2,
                PlayerPosition.West);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            newAdmission.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.East),
            rooms.Get(created.Lobby.MatchId, "old-user")
                .Lobby!.YourSeat);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.West),
            rooms.Get(created.Lobby.MatchId, "new-user")
                .Lobby!.YourSeat);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationRecoversCommittedOutcomeAfterUnavailableReconciliation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 761 },
                initialFillSequence: 760));
        var created = await new TeamMatchCoordinatedCreationService(
            creation,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var reconciliationAttempts = 0;
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 762, 763 },
                initialFillSequence: 770),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException(
                    "commit acknowledgement was lost");
            },
            beforeTeamMatchRotationReconcile: (_, _) =>
            {
                if (Interlocked.Increment(ref reconciliationAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "reconciliation temporarily unavailable");
                }

                return Task.CompletedTask;
            });
        var rotation = new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms);

        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => rotation.RotateAsync(
                created.Lobby!.MatchId,
                "host"));
        var recoveryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var continueRecovery = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 764 },
                initialFillSequence: 780),
            beforeTeamMatchRotationReconcile: async (_, cancellationToken) =>
            {
                if (recoveryStarted.TrySetResult())
                {
                    await continueRecovery.Task.WaitAsync(cancellationToken);
                }
            });
        rotation = new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms);
        var recovering = rotation.RotateAsync(
            created.Lobby.MatchId,
            "host");
        await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var competingRecovery = await rotation.RotateAsync(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            competingRecovery.Status);
        continueRecovery.TrySetResult();

        var recovered = await recovering;

        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            recovered.Status);
        var admission = await new TeamMatchCoordinatedAdmissionService(
            rotationRegistry,
            rooms).AdmitAsync(
                "recovered-user",
                recovered.Invitation!.Code,
                isCode: true,
                2,
                PlayerPosition.North);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            admission.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.North),
            rooms.Get(created.Lobby.MatchId, "recovered-user")
                .Lobby!.YourSeat);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationAllowsAdmissionAcrossCommitPublicationHandoff()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 771 },
                initialFillSequence: 790));
        var created = await new TeamMatchCoordinatedCreationService(
            creation,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var committed = new TaskCompletionSource<LobbyInvitationIssueResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 772, 773 },
                initialFillSequence: 800),
            afterTeamMatchRotationCommit: async (issued, cancellationToken) =>
            {
                committed.TrySetResult(issued);
                await publish.Task.WaitAsync(cancellationToken);
            });
        var rotation = new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms).RotateAsync(
                created.Lobby!.MatchId,
                "host");
        var issued = await committed.Task.WaitAsync(
            TimeSpan.FromSeconds(10));
        var outsider = await new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms).RotateAsync(
                created.Lobby.MatchId,
                "outsider");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Forbidden,
            outsider.Status);
        var competing = await new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms).RotateAsync(
                created.Lobby.MatchId,
                "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            competing.Status);

        var admission = await new TeamMatchCoordinatedAdmissionService(
            rotationRegistry,
            rooms).AdmitAsync(
                "handoff-user",
                issued.LinkToken,
                isCode: false,
                1,
                PlayerPosition.West);

        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            admission.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.West),
            admission.Preview!.YourSeat);
        publish.TrySetResult();
        var result = await rotation;
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            result.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.West),
            rooms.Get(created.Lobby.MatchId, "handoff-user")
                .Lobby!.YourSeat);
        var fresh = await new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms).RotateAsync(
                created.Lobby.MatchId,
                "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            fresh.Status);
    }

    [PostgresInvitationFact]
    public async Task TeamRotationStaleExecutionCannotModifyRecoveryOwner()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 781 },
                initialFillSequence: 810));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());

        var original = rooms.BeginRegistryManagedV2Rotation(
            created.Lobby!.MatchId,
            "host");
        var originalLease = original.Lease!;
        var candidateId = Guid.NewGuid();
        Assert.True(rooms.PublishRegistryManagedV2RotationCandidate(
            originalLease,
            candidateId));
        Assert.True(rooms.MarkRegistryManagedV2RotationUnresolved(
            originalLease));
        Assert.True(rooms.RelinquishRegistryManagedV2RotationExecution(
            originalLease));

        var recovery = rooms.BeginRegistryManagedV2Rotation(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            recovery.Status);
        var recoveryLease = recovery.Lease!;
        Assert.Equal(originalLease.AttemptId, recoveryLease.AttemptId);
        Assert.NotEqual(
            originalLease.ExecutionId,
            recoveryLease.ExecutionId);

        Assert.False(rooms.PublishRegistryManagedV2RotationCandidate(
            originalLease,
            Guid.NewGuid()));
        Assert.False(rooms.MarkRegistryManagedV2RotationUnresolved(
            originalLease));
        Assert.False(rooms.RollbackRegistryManagedV2Rotation(
            originalLease));
        Assert.False(rooms.CompleteRegistryManagedV2Rotation(
            originalLease,
            candidateId));
        Assert.False(rooms.RelinquishRegistryManagedV2RotationExecution(
            originalLease));

        Assert.True(rooms.RollbackRegistryManagedV2Rotation(
            recoveryLease));
        Assert.True(rooms.RelinquishRegistryManagedV2RotationExecution(
            recoveryLease));
    }

    [PostgresInvitationFact]
    public async Task NamedTeamInvitationIsPrivateExactAndCannotBeReused()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 791 },
                initialFillSequence: 820));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby!.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.East,
                    "invited")).Status);
        Assert.Empty(rooms.ListInvitations("outsider").Invitations!);
        var invite = Assert.Single(
            rooms.ListInvitations("invited").Invitations!);
        var named = new TeamMatchCoordinatedNamedInvitationService(
            registry,
            rooms);

        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await named.AcceptAsync(
                created.Lobby.MatchId,
                "outsider",
                invite.InvitationId)).Status);
        var accepted = await named.AcceptAsync(
            created.Lobby.MatchId,
            "invited",
            invite.InvitationId);
        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.East),
            accepted.Lobby!.YourSeat);
        Assert.Empty(rooms.ListInvitations("invited").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await named.AcceptAsync(
                created.Lobby.MatchId,
                "invited",
                invite.InvitationId)).Status);

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    1,
                    PlayerPosition.North,
                    "replaced")).Status);
        var replaced = Assert.Single(
            rooms.ListInvitations("replaced").Invitations!);
        rooms.Reserve(
            created.Lobby.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                1,
                PlayerPosition.North,
                "new-recipient"));
        Assert.Empty(rooms.ListInvitations("replaced").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await named.AcceptAsync(
                created.Lobby.MatchId,
                "replaced",
                replaced.InvitationId)).Status);

        rooms.Reserve(
            created.Lobby.MatchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                1,
                PlayerPosition.North,
                null));
        Assert.Empty(rooms.ListInvitations("new-recipient").Invitations!);

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.North,
                    "expired")).Status);
        var expired = Assert.Single(
            rooms.ListInvitations("expired").Invitations!);
        context.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Empty(rooms.ListInvitations("expired").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.NotFound,
            (await named.AcceptAsync(
                created.Lobby.MatchId,
                "expired",
                expired.InvitationId)).Status);
    }

    [PostgresInvitationFact]
    public async Task NamedAndOrdinaryTeamAdmissionSerializeAndConsumeInvitation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 801 },
                initialFillSequence: 830));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby!.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    1,
                    PlayerPosition.West,
                    "guest")).Status);
        var invite = Assert.Single(
            rooms.ListInvitations("guest").Invitations!);
        var ordinary = new TeamMatchCoordinatedAdmissionService(
            registry,
            rooms).AdmitAsync(
                "guest",
                created.Invitation!.Code,
                isCode: true,
                1,
                PlayerPosition.West);
        var named = new TeamMatchCoordinatedNamedInvitationService(
            registry,
            rooms).AcceptAsync(
                created.Lobby.MatchId,
                "guest",
                invite.InvitationId);
        await Task.WhenAll(ordinary, named);

        Assert.True(
            ordinary.Result.Status
                == TeamMatchInvitationAdmissionStatus.Success
            || named.Result.Status == TeamMatchLobbyStatus.Success);
        Assert.Empty(rooms.ListInvitations("guest").Invitations!);
        Assert.Equal(
            new TeamMatchSeatAddress(1, PlayerPosition.West),
            rooms.Get(created.Lobby.MatchId, "guest").Lobby!.YourSeat);
        Assert.Single(rooms.Get(
                created.Lobby.MatchId,
                "guest").Lobby!.Seats
            .Where(seat => seat.IsOccupied && seat.IsYou));
    }

    [PostgresInvitationFact]
    public async Task NamedTeamAdmissionSurvivesPostClaimCleanupFailure()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 806 },
                initialFillSequence: 835));
        var created = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby!.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.West,
                    "guest")).Status);
        var invite = Assert.Single(
            rooms.ListInvitations("guest").Invitations!);
        var cleanupAttempts = 0;
        var registry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref cleanupAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "private named admission cleanup detail");
                }

                return Task.CompletedTask;
            });

        var accepted = await new TeamMatchCoordinatedNamedInvitationService(
            registry,
            rooms).AcceptAsync(
                created.Lobby.MatchId,
                "guest",
                invite.InvitationId);

        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.West),
            accepted.Lobby!.YourSeat);
        Assert.Equal(
            new TeamMatchSeatAddress(2, PlayerPosition.West),
            rooms.Get(created.Lobby.MatchId, "guest").Lobby!.YourSeat);
        Assert.Empty(rooms.ListInvitations("guest").Invitations!);
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
    }

    [PostgresInvitationFact]
    public async Task NamedInvitationsSurviveRotationActiveAndUnresolvedStates()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 811, 812 },
                initialFillSequence: 840));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby!.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.West,
                    "active")).Status);
        var activeInvite = Assert.Single(
            rooms.ListInvitations("active").Invitations!);
        var lease = rooms.BeginRegistryManagedV2Rotation(
            created.Lobby.MatchId,
            "host").Lease!;

        var activeAcceptance =
            await new TeamMatchCoordinatedNamedInvitationService(
                registry,
                rooms).AcceptAsync(
                    created.Lobby.MatchId,
                    "active",
                    activeInvite.InvitationId);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            activeAcceptance.Status);
        Assert.True(rooms.RollbackRegistryManagedV2Rotation(lease));
        Assert.True(rooms.RelinquishRegistryManagedV2RotationExecution(
            lease));

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.East,
                    "unresolved")).Status);
        var unresolvedInvite = Assert.Single(
            rooms.ListInvitations("unresolved").Invitations!);
        var unresolvedLease = rooms.BeginRegistryManagedV2Rotation(
            created.Lobby.MatchId,
            "host").Lease!;
        Assert.True(rooms.PublishRegistryManagedV2RotationCandidate(
            unresolvedLease,
            Guid.NewGuid()));
        Assert.True(rooms.MarkRegistryManagedV2RotationUnresolved(
            unresolvedLease));
        Assert.True(rooms.RelinquishRegistryManagedV2RotationExecution(
            unresolvedLease));
        var unresolvedAcceptance =
            await new TeamMatchCoordinatedNamedInvitationService(
                registry,
                rooms).AcceptAsync(
                    created.Lobby.MatchId,
                    "unresolved",
                    unresolvedInvite.InvitationId);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            unresolvedAcceptance.Status);

        var recovered = rooms.BeginRegistryManagedV2Rotation(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            recovered.Status);
        Assert.True(rooms.RollbackRegistryManagedV2Rotation(
            recovered.Lease!));
        Assert.True(rooms.RelinquishRegistryManagedV2RotationExecution(
            recovered.Lease!));

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                created.Lobby.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    1,
                    PlayerPosition.East,
                    "preserved")).Status);
        var preserved = Assert.Single(
            rooms.ListInvitations("preserved").Invitations!);
        var rotated = await new TeamMatchCoordinatedRotationService(
            registry,
            rooms).RotateAsync(
                created.Lobby.MatchId,
                "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotated.Status);
        Assert.Contains(
            preserved.InvitationId,
            rooms.ListInvitations("preserved").Invitations!
                .Select(invite => invite.InvitationId));
    }

    [PostgresInvitationFact]
    public async Task RegistryManagedLiveReplacementWorksAfterOrdinaryClosure()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 821 },
                    initialFillSequence: 850));
        var created = await new TeamMatchCoordinatedCreationService(
                registry,
                rooms).CreateAsync("host", new CreateTeamMatchRequest());
        for (var table = 1; table <= 2; table++)
        {
                foreach (var seat in new[]
                         {
                             PlayerPosition.South,
                             PlayerPosition.East,
                             PlayerPosition.North,
                             PlayerPosition.West,
                         })
                {
                    if (table == 1 && seat == PlayerPosition.South)
                    {
                        continue;
                    }

                    Assert.Equal(
                        TeamMatchLobbyStatus.Success,
                        rooms.SetBot(
                            created.Lobby!.MatchId,
                            "host",
                            new SetTeamMatchBotRequest(
                                table,
                                seat,
                                "random")).Status);
                }
        }

        var begin = rooms.BeginStart(
                created.Lobby!.MatchId,
                "host");
        var lease = Assert.IsType<TeamMatchStartLease>(begin.Lease);
        var game = new TeamMatchCoreCoordinator(4, 12);
        Assert.True(rooms.CompleteStart(
                lease,
                game,
                new TeamMatchSeatActionBoundary(
                    game,
                    lease.HumanSeats)));
        await registry.CloseAdmissionAsync(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId);
        context.Advance(TeamMatchLobbyService.WaitingLifetime);

        var invite = rooms.InviteRegistryManagedLiveReplacement(
                created.Lobby.MatchId,
                "host",
                new InviteTeamMatchReplacementRequest(
                    2,
                    PlayerPosition.South,
                    "replacement"));
        Assert.Equal(TeamMatchLobbyStatus.Success, invite.Status);
        var accepted =
                await new TeamMatchCoordinatedNamedInvitationService(
                    registry,
                    rooms).AcceptAsync(
                        created.Lobby.MatchId,
                        "replacement",
                        invite.Invitation!.InvitationId);

        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        Assert.Equal(
                new TeamMatchSeatAddress(2, PlayerPosition.South),
                rooms.Get(
                    created.Lobby.MatchId,
                    "replacement").Lobby!.YourSeat);
        Assert.Equal(
                TeamMatchLobbyStatus.Success,
                rooms.GetPrivateGame(
                    created.Lobby.MatchId,
                    "replacement").Status);
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamStartClosesAdmissionAndPublishesOneGame()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 831 },
                    initialFillSequence: 860));
        var created = await CreateReadyRegistryManagedTeamAsync(
                registry,
                rooms,
                "host");
        var start = new TeamMatchCoordinatedStartService(
                registry,
                rooms);

        var results = await Task.WhenAll(
                start.StartAsync(
                    created.Lobby!.MatchId,
                    "host"),
                start.StartAsync(
                    created.Lobby.MatchId,
                    "host"));

        Assert.Single(
                results,
                result => result.Status == TeamMatchLobbyStatus.Success);
        Assert.Single(
                results,
                result => result.Status == TeamMatchLobbyStatus.Conflict);
        Assert.NotNull(rooms.GetCoordinatorForAudit(
                created.Lobby.MatchId));
        var active = await registry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId);
        Assert.NotNull(active?.AdmissionClosedAt);
        Assert.Null(active!.ReservationExpiresAt);
        var ordinary =
                await new TeamMatchCoordinatedAdmissionService(
                    registry,
                    rooms).AdmitAsync(
                        "late",
                        created.Invitation!.Code,
                        isCode: true,
                        2,
                        PlayerPosition.West);
        Assert.Equal(
                TeamMatchInvitationAdmissionStatus.NotFound,
                ordinary.Status);

        var invited = rooms.InviteRegistryManagedLiveReplacement(
                created.Lobby.MatchId,
                "host",
                new InviteTeamMatchReplacementRequest(
                    2,
                    PlayerPosition.South,
                    "replacement"));
        Assert.Equal(TeamMatchLobbyStatus.Success, invited.Status);
        Assert.Equal(
                TeamMatchLobbyStatus.Success,
                (await new TeamMatchCoordinatedNamedInvitationService(
                    registry,
                    rooms).AcceptAsync(
                        created.Lobby.MatchId,
                        "replacement",
                        invited.Invitation!.InvitationId)).Status);
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamStartRollbackAmbiguousCommitAndCleanupAreSafe()
    {
        await using var context = await TestDatabase.CreateAsync();

        var rollbackRooms = new TeamMatchLobbyService(
                null,
                (_, _) => throw new InvalidOperationException(
                    "private construction failure"),
                timeProvider: new DatabaseClock(context));
        var rollbackCreationRegistry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 841 },
                    initialFillSequence: 870));
        var rollbackCreated = await CreateReadyRegistryManagedTeamAsync(
                rollbackCreationRegistry,
                rollbackRooms,
                "rollback-host");
        var rollbackStart = new TeamMatchCoordinatedStartService(
                rollbackCreationRegistry,
                rollbackRooms);
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
                () => rollbackStart.StartAsync(
                    rollbackCreated.Lobby!.MatchId,
                    "rollback-host"));
        Assert.Equal(
                TeamMatchLobbyLifecycleState.Waiting,
                rollbackRooms.GetLifecycleStateForAudit(
                    rollbackCreated.Lobby.MatchId));
        Assert.Null(rollbackRooms.GetCoordinatorForAudit(
                rollbackCreated.Lobby.MatchId));

        var precommitRooms = CreateTeamRooms(context);
        var precommitCreationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 844 },
                initialFillSequence: 865));
        var precommitCreated = await CreateReadyRegistryManagedTeamAsync(
            precommitCreationRegistry,
            precommitRooms,
            "precommit-host");
        var commitAttempts = 0;
        var precommitRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: (transaction, cancellationToken) =>
                Interlocked.Increment(ref commitAttempts) == 1
                    ? Task.FromException(
                        new InvalidOperationException(
                            "failed before commit"))
                    : transaction.CommitAsync(cancellationToken));
        var precommitStart = new TeamMatchCoordinatedStartService(
            precommitRegistry,
            precommitRooms);
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => precommitStart.StartAsync(
                precommitCreated.Lobby!.MatchId,
                "precommit-host"));
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            precommitRooms.GetLifecycleStateForAudit(
                precommitCreated.Lobby.MatchId));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await precommitStart.StartAsync(
                precommitCreated.Lobby.MatchId,
                "precommit-host")).Status);
        Assert.NotNull(precommitRooms.GetCoordinatorForAudit(
            precommitCreated.Lobby.MatchId));

        var ambiguousRooms = CreateTeamRooms(context);
        var ambiguousCreationRegistry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 842 },
                    initialFillSequence: 880));
        var ambiguous = await CreateReadyRegistryManagedTeamAsync(
                ambiguousCreationRegistry,
                ambiguousRooms,
                "ambiguous-host");
        var committed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var allowAcknowledgement = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var ambiguousRegistry = context.CreateRegistry(
                new DeterministicRandom(Array.Empty<int>()),
                commit: async (transaction, cancellationToken) =>
                {
                    await transaction.CommitAsync(cancellationToken);
                    committed.TrySetResult();
                    await allowAcknowledgement.Task.WaitAsync(
                        cancellationToken);
                    throw new InvalidOperationException(
                        "commit acknowledgement lost");
                });
        var ambiguousStart = new TeamMatchCoordinatedStartService(
                ambiguousRegistry,
                ambiguousRooms).StartAsync(
                    ambiguous.Lobby!.MatchId,
                    "ambiguous-host");
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(
                TeamMatchLobbyStatus.Conflict,
                (await new TeamMatchCoordinatedStartService(
                    ambiguousRegistry,
                    ambiguousRooms).StartAsync(
                        ambiguous.Lobby.MatchId,
                        "ambiguous-host")).Status);
        allowAcknowledgement.TrySetResult();
        var ambiguousResult = await ambiguousStart;
        Assert.Equal(
                TeamMatchLobbyStatus.Success,
                ambiguousResult.Status);
        Assert.NotNull(ambiguousRooms.GetCoordinatorForAudit(
                ambiguous.Lobby.MatchId));

        var cleanupRooms = CreateTeamRooms(context);
        var cleanupAttempts = 0;
        var cleanupCreationRegistry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 843 },
                    initialFillSequence: 890));
        var cleanup = await CreateReadyRegistryManagedTeamAsync(
                cleanupCreationRegistry,
                cleanupRooms,
                "cleanup-host");
        var cleanupRegistry = context.CreateRegistry(
                new DeterministicRandom(Array.Empty<int>()),
                afterTransactionDispose: (_, _) =>
                {
                    if (Interlocked.Increment(ref cleanupAttempts) == 1)
                    {
                        throw new InvalidOperationException(
                            "private start cleanup detail");
                    }

                    return Task.CompletedTask;
                });
        var cleanupResult =
                await new TeamMatchCoordinatedStartService(
                    cleanupRegistry,
                    cleanupRooms).StartAsync(
                        cleanup.Lobby!.MatchId,
                        "cleanup-host");
        Assert.Equal(
                TeamMatchLobbyStatus.Success,
                cleanupResult.Status);
        Assert.NotNull(cleanupRooms.GetCoordinatorForAudit(
                cleanup.Lobby.MatchId));
        Assert.NotNull(await cleanupRegistry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                cleanup.Lobby.MatchId));
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamStartRepeatedReconciliationReusesOriginalCandidate()
    {
        await using var context = await TestDatabase.CreateAsync();
        var constructions = 0;
        var rooms = new TeamMatchLobbyService(
                null,
                (_, _) =>
                {
                    Interlocked.Increment(ref constructions);
                    return new TeamMatchCoreCoordinator(4, 41);
                },
                timeProvider: new DatabaseClock(context));
        var creation = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 849 },
                    initialFillSequence: 920));
        var created = await CreateReadyRegistryManagedTeamAsync(
                creation,
                rooms,
                "host");
        var reconcileCalls = 0;
        var first = context.CreateRegistry(
                new DeterministicRandom(Array.Empty<int>()),
                commit: async (transaction, cancellationToken) =>
                {
                    await transaction.CommitAsync(cancellationToken);
                    throw new InvalidOperationException(
                        "acknowledgement lost");
                },
                beforeTeamMatchStartReconcile: (_, _) =>
                {
                    Interlocked.Increment(ref reconcileCalls);
                    throw new InvalidOperationException(
                        "reconciliation unavailable");
                });

        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
                () => new TeamMatchCoordinatedStartService(
                    first,
                    rooms).StartAsync(
                        created.Lobby!.MatchId,
                        "host"));
        Assert.Equal(1, constructions);
        Assert.Null(rooms.GetCoordinatorForAudit(
                created.Lobby.MatchId));
        var unresolvedState = rooms.GetStartRecoveryStateForAudit(
            created.Lobby.MatchId)!;
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Starting,
            unresolvedState.LifecycleState);
        Assert.True(unresolvedState.Unresolved);
        Assert.NotNull(unresolvedState.PendingGame);
        Assert.Null(unresolvedState.ExecutionId);
        var originalAttemptId = unresolvedState.AttemptId;
        var originalPendingGame = unresolvedState.PendingGame;

        var second = context.CreateRegistry(
                new DeterministicRandom(Array.Empty<int>()),
                beforeTeamMatchStartReconcile: (_, _) =>
                    throw new InvalidOperationException(
                        "still unavailable"));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
                () => new TeamMatchCoordinatedStartService(
                    second,
                    rooms).StartAsync(
                        created.Lobby.MatchId,
                        "host"));
        Assert.Equal(1, constructions);
        var repeatedState = rooms.GetStartRecoveryStateForAudit(
            created.Lobby.MatchId)!;
        Assert.Equal(originalAttemptId, repeatedState.AttemptId);
        Assert.Same(originalPendingGame, repeatedState.PendingGame);
        Assert.Null(repeatedState.ExecutionId);
        var reclaim = rooms.BeginStart(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            reclaim.Status);
        Assert.Equal(originalAttemptId, reclaim.Lease!.AttemptId);
        Assert.NotNull(reclaim.Lease.ExecutionId);
        Assert.True(rooms.MarkStartUnresolved(reclaim.Lease));

        var recovery = context.CreateRegistry(
                new DeterministicRandom(Array.Empty<int>()));
        var result = await new TeamMatchCoordinatedStartService(
                recovery,
                rooms).StartAsync(
                    created.Lobby.MatchId,
                    "host");
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            result.Status);
        Assert.Equal(1, constructions);
        Assert.NotNull(rooms.GetCoordinatorForAudit(
                created.Lobby.MatchId));
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamStartFreshClosedAndUnexpectedIdentityAreRejected()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 850 },
                    initialFillSequence: 930));
        var created = await CreateReadyRegistryManagedTeamAsync(
                creation,
                rooms,
                "host");
        await creation.CloseAdmissionAsync(
                LobbyInvitationMode.TeamMatch,
                created.Lobby!.MatchId);

        var fresh = await new TeamMatchCoordinatedStartService(
                creation,
                rooms).StartAsync(
                    created.Lobby.MatchId,
                    "host");
        Assert.Equal(TeamMatchLobbyStatus.Conflict, fresh.Status);
        Assert.Null(rooms.GetCoordinatorForAudit(
                created.Lobby.MatchId));

        var unresolvedRooms = CreateTeamRooms(context);
        var unresolvedCreation = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 853 },
                    initialFillSequence: 940));
        var unresolved = await CreateReadyRegistryManagedTeamAsync(
                unresolvedCreation,
                unresolvedRooms,
                "host");
        var lost = context.CreateRegistry(
                new DeterministicRandom(Array.Empty<int>()),
                commit: async (transaction, cancellationToken) =>
                {
                    await transaction.CommitAsync(cancellationToken);
                    throw new InvalidOperationException(
                        "ack lost");
                },
                beforeTeamMatchStartReconcile: (_, _) =>
                    throw new InvalidOperationException(
                        "unavailable"));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
                () => new TeamMatchCoordinatedStartService(
                    lost,
                    unresolvedRooms).StartAsync(
                        unresolved.Lobby!.MatchId,
                        "host"));

        var unexpectedRegistry = context.CreateRegistry(
                new DeterministicRandom(new[] { 854 }));
        await unresolvedCreation.ReleaseAsync(
                LobbyInvitationMode.TeamMatch,
                unresolved.Lobby.MatchId,
                LobbyInvitationReleaseReason.Revoked);
        var foreign = await unexpectedRegistry.IssueAsync(
                new LobbyInvitationRequest(
                    LobbyInvitationMode.TeamMatch,
                    unresolved.Lobby.MatchId,
                    "unexpected-generation"));
        Assert.True(foreign.IsIssued);
        var unexpected =
                await new TeamMatchCoordinatedStartService(
                    unexpectedRegistry,
                    unresolvedRooms).StartAsync(
                        unresolved.Lobby.MatchId,
                        "host");
        Assert.Equal(
                TeamMatchLobbyStatus.Conflict,
                unexpected.Status);
        Assert.Null(unresolvedRooms.GetCoordinatorForAudit(
                unresolved.Lobby.MatchId));
        var unresolvedState = unresolvedRooms
            .GetStartRecoveryStateForAudit(
                unresolved.Lobby.MatchId)!;
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Starting,
            unresolvedState.LifecycleState);
        Assert.True(unresolvedState.Unresolved);
        Assert.NotNull(unresolvedState.PendingGame);
        Assert.Null(unresolvedState.ExecutionId);
    }

    [PostgresInvitationFact]
    public async Task CoordinatedTeamStartRejectsInvalidUnreadyExpiredAndCapacityStates()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 851, 852, 853, 854 },
                    initialFillSequence: 900));
        var start = new TeamMatchCoordinatedStartService(
                registry,
                rooms);

        var unauthorized = await CreateReadyRegistryManagedTeamAsync(
                registry,
                rooms,
                "unauthorized-host");
        Assert.Equal(
                TeamMatchLobbyStatus.Forbidden,
                (await start.StartAsync(
                    unauthorized.Lobby!.MatchId,
                    "other")).Status);
        var incomplete = await new TeamMatchCoordinatedCreationService(
                registry,
                rooms).CreateAsync(
                    "incomplete-host",
                    new CreateTeamMatchRequest());
        Assert.Equal(
                TeamMatchLobbyStatus.Conflict,
                (await start.StartAsync(
                    incomplete.Lobby!.MatchId,
                    "incomplete-host")).Status);
        var expired = await CreateReadyRegistryManagedTeamAsync(
                registry,
                rooms,
                "expired-host");
        context.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Equal(
                TeamMatchLobbyStatus.Conflict,
                (await start.StartAsync(
                    expired.Lobby!.MatchId,
                    "expired-host")).Status);

        var capacityContext = new TeamMatchLobbyService(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["TeamMatch:Automation:MaximumActiveMatches"] = "1",
                        })
                    .Build(),
                (_, _) => new TeamMatchCoreCoordinator(4, 31),
                timeProvider: new DatabaseClock(context));
        var capacityRegistry = context.CreateRegistry(
                new DeterministicRandom(
                    new[] { 861, 862 },
                    initialFillSequence: 910));
        var first = await CreateReadyRegistryManagedTeamAsync(
                capacityRegistry,
                capacityContext,
                "first-capacity-host");
        Assert.Equal(
                TeamMatchLobbyStatus.Success,
                (await new TeamMatchCoordinatedStartService(
                    capacityRegistry,
                    capacityContext).StartAsync(
                        first.Lobby!.MatchId,
                        "first-capacity-host")).Status);
        var second = await CreateReadyRegistryManagedTeamAsync(
                capacityRegistry,
                capacityContext,
                "second-capacity-host");
        Assert.Equal(
                TeamMatchLobbyStatus.Conflict,
                (await new TeamMatchCoordinatedStartService(
                    capacityRegistry,
                    capacityContext).StartAsync(
                        second.Lobby!.MatchId,
                        "second-capacity-host")).Status);
    }

    [PostgresInvitationFact]
    public async Task TeamTerminalLifecycleReleasesAndRetriesExactInvitation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                        new[] { 901, 902, 903 },
                        initialFillSequence: 950));
        var created = await new TeamMatchCoordinatedCreationService(
            registry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var terminal = new TeamMatchCoordinatedLifecycleService(
            registry,
            rooms);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Reserve(
                        created.Lobby!.MatchId,
                        "host",
                        new ReserveTeamMatchSeatRequest(
                            1,
                            PlayerPosition.East,
                            "named")).Status);

        Assert.Equal(
            TeamMatchTerminalStatus.Forbidden,
            (await terminal.CancelAsync(
                        created.Lobby.MatchId,
                        "other")).Status);
        var cancelled = await terminal.CancelAsync(
            created.Lobby.MatchId,
            "host");
        Assert.Equal(TeamMatchTerminalStatus.Success, cancelled.Status);
        Assert.Null(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
        Assert.Empty(rooms.ListInvitations("named").Invitations!);

        var failureRooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                        new[] { 904 },
                        initialFillSequence: 960));
        var failureCreated = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            failureRooms).CreateAsync(
                        "failure-host",
                        new CreateTeamMatchRequest());
        var failureRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: (transaction, cancellationToken) =>
                        Task.FromException(
                            new InvalidOperationException(
                                "release commit failed")));
        var failureTerminal =
            new TeamMatchCoordinatedLifecycleService(
                        failureRegistry,
                        failureRooms);
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => failureTerminal.CancelAsync(
                        failureCreated.Lobby!.MatchId,
                        "failure-host"));
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Cancelled,
            failureRooms.GetLifecycleStateForAudit(
                        failureCreated.Lobby.MatchId));
        Assert.NotNull(await failureRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            failureCreated.Lobby.MatchId));

        var retryRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()));
        var retried = await new TeamMatchCoordinatedLifecycleService(
            retryRegistry,
            failureRooms).RetryReleaseAsync(
                        failureCreated.Lobby.MatchId);
        Assert.Equal(TeamMatchTerminalStatus.Success, retried.Status);
        Assert.Null(await retryRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            failureCreated.Lobby.MatchId));
        var releasedAt = await ReadReleasedAtAsync(
            context,
            failureCreated.Invitation!.Invitation!.InvitationId);
        failureRooms.RestoreTerminalReleaseForAudit(
            retried.Release!);
        var duplicate = await new TeamMatchCoordinatedLifecycleService(
            retryRegistry,
            failureRooms).RetryReleaseAsync(
                failureCreated.Lobby.MatchId);
        Assert.Equal(TeamMatchTerminalStatus.Success, duplicate.Status);
        Assert.Equal(
            releasedAt,
            await ReadReleasedAtAsync(
                context,
                failureCreated.Invitation.Invitation.InvitationId));

        var cleanupAfterReconcileRooms = CreateTeamRooms(context);
        var cleanupAfterReconcileCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 906 },
                initialFillSequence: 966));
        var cleanupAfterReconcileCreated =
            await new TeamMatchCoordinatedCreationService(
                cleanupAfterReconcileCreation,
                cleanupAfterReconcileRooms).CreateAsync(
                    "cleanup-reconcile-host",
                    new CreateTeamMatchRequest());
        var transitioned = cleanupAfterReconcileRooms
            .BeginTerminalTransition(
                cleanupAfterReconcileCreated.Lobby!.MatchId,
                "cleanup-reconcile-host",
                TeamMatchLobbyLifecycleState.Cancelled);
        Assert.True(await cleanupAfterReconcileCreation.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            cleanupAfterReconcileCreated.Lobby.MatchId,
            LobbyInvitationReleaseReason.Cancelled));
        var terminalCleanupCalls = 0;
        var alreadyReleasedRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref terminalCleanupCalls) == 1)
                {
                    throw new InvalidOperationException(
                        "private already-released cleanup detail");
                }

                return Task.CompletedTask;
            });
        var alreadyReleased =
            await new TeamMatchCoordinatedLifecycleService(
                alreadyReleasedRegistry,
                cleanupAfterReconcileRooms).RetryReleaseAsync(
                    cleanupAfterReconcileCreated.Lobby.MatchId);
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            alreadyReleased.Status);
        Assert.Equal(1, terminalCleanupCalls);

        var cleanupRooms = CreateTeamRooms(context);
        var cleanupCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 905 },
                initialFillSequence: 965));
        var cleanupCreated =
            await new TeamMatchCoordinatedCreationService(
                cleanupCreation,
                cleanupRooms).CreateAsync(
                    "cleanup-host",
                    new CreateTeamMatchRequest());
        var cleanupCalls = 0;
        var cleanupRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            afterTransactionDispose: (_, _) =>
            {
                if (Interlocked.Increment(ref cleanupCalls) == 1)
                {
                    throw new InvalidOperationException(
                        "private terminal cleanup detail");
                }

                return Task.CompletedTask;
            });
        var cleanupResult =
            await new TeamMatchCoordinatedLifecycleService(
                cleanupRegistry,
                cleanupRooms).CancelAsync(
                    cleanupCreated.Lobby!.MatchId,
                    "cleanup-host");
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            cleanupResult.Status);
        Assert.Null(await cleanupRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            cleanupCreated.Lobby.MatchId));
    }

    [PostgresInvitationFact]
    public async Task TeamTerminalExactIdentityAndAmbiguousReleaseAreSafe()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                        new[] { 911 },
                        initialFillSequence: 970));
        var created = await new TeamMatchCoordinatedCreationService(
            creationRegistry,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var transitioned = rooms.BeginTerminalTransition(
            created.Lobby!.MatchId,
            "host",
            TeamMatchLobbyLifecycleState.Cancelled);
        Assert.Equal(TeamMatchTerminalStatus.Success, transitioned.Status);
        await creationRegistry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId,
            LobbyInvitationReleaseReason.Revoked);
        var foreignRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 913 },
                initialFillSequence: 985));
        var foreign = await foreignRegistry.IssueAsync(
            new LobbyInvitationRequest(
                        LobbyInvitationMode.TeamMatch,
                        created.Lobby.MatchId,
                        "foreign-generation"));
        Assert.True(foreign.IsIssued);
        var foreignResult =
            await new TeamMatchCoordinatedLifecycleService(
                        creationRegistry,
                        rooms).RetryReleaseAsync(created.Lobby.MatchId);
        Assert.Equal(
            TeamMatchTerminalStatus.Conflict,
            foreignResult.Status);
        Assert.Equal(
            foreign.Invitation,
            await creationRegistry.FindActiveAsync(
                        LobbyInvitationMode.TeamMatch,
                        created.Lobby.MatchId));

        var ambiguousRooms = CreateTeamRooms(context);
        var ambiguousCreation = context.CreateRegistry(
            new DeterministicRandom(
                        new[] { 912 },
                        initialFillSequence: 980));
        var ambiguous = await new TeamMatchCoordinatedCreationService(
            ambiguousCreation,
            ambiguousRooms).CreateAsync(
                        "ambiguous-host",
                        new CreateTeamMatchRequest());
        var ambiguousRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: async (transaction, cancellationToken) =>
            {
                        await transaction.CommitAsync(cancellationToken);
                        throw new InvalidOperationException(
                            "release acknowledgement lost");
            });
        var ambiguousTerminal =
            new TeamMatchCoordinatedLifecycleService(
                        ambiguousRegistry,
                        ambiguousRooms);
        var ambiguousResult = await ambiguousTerminal.CancelAsync(
            ambiguous.Lobby!.MatchId,
            "ambiguous-host");
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            ambiguousResult.Status);
        Assert.Null(await ambiguousRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            ambiguous.Lobby.MatchId));

        var lostRooms = CreateTeamRooms(context);
        var lostCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 914 },
                initialFillSequence: 975));
        var lost = await new TeamMatchCoordinatedCreationService(
            lostCreation,
            lostRooms).CreateAsync(
                "lost-host",
                new CreateTeamMatchRequest());
        var reconciliationCalls = 0;
        var lostRegistry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException(
                    "ack lost");
            },
            beforeTerminalReleaseReconcile: (_, _) =>
            {
                Interlocked.Increment(ref reconciliationCalls);
                throw new InvalidOperationException(
                    "reconciliation unavailable");
            });
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => new TeamMatchCoordinatedLifecycleService(
                lostRegistry,
                lostRooms).CancelAsync(
                    lost.Lobby!.MatchId,
                    "lost-host"));
        var retry = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()));
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            (await new TeamMatchCoordinatedLifecycleService(
                retry,
                lostRooms).RetryReleaseAsync(
                    lost.Lobby.MatchId)).Status);
        Assert.Equal(1, reconciliationCalls);
    }

    private static async Task<DateTimeOffset?> ReadReleasedAtAsync(
        TestDatabase context,
        Guid invitationId)
    {
        await using var connection =
            await context.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT released_at FROM public.lobby_invitations WHERE invitation_id = @id;",
            connection);
        command.Parameters.AddWithValue(
            "id",
            NpgsqlDbType.Uuid,
            invitationId);
        var value = await command.ExecuteScalarAsync();
        return value switch
        {
            null or DBNull => null,
            DateTimeOffset offset => offset,
            DateTime dateTime => new DateTimeOffset(dateTime),
            _ => throw new InvalidOperationException(),
        };
    }

    [PostgresInvitationFact]
    public async Task TeamTerminalCompletionReleasesReservationAfterAuthoritativeFinish()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 921 },
                initialFillSequence: 990));
        var created = await CreateReadyRegistryManagedTeamAsync(
            registry,
            rooms,
            "host");
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await new TeamMatchCoordinatedStartService(
                registry,
                rooms).StartAsync(
                    created.Lobby!.MatchId,
                    "host")).Status);
        context.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Equal(
            TeamMatchTerminalStatus.Conflict,
            (await new TeamMatchCoordinatedLifecycleService(
                registry,
                rooms).ExpireAsync(
                    created.Lobby.MatchId)).Status);

        await FinishTeamMatchAsync(
            rooms,
            created.Lobby.MatchId,
            "host");
        var completed =
            await new TeamMatchCoordinatedLifecycleService(
                registry,
                rooms).CompleteAsync(
                    created.Lobby.MatchId);
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            completed.Status);
        Assert.Null(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.GetMemberResults(
                created.Lobby.MatchId,
                "host").Status);
    }

    [PostgresInvitationFact]
    public async Task MaintenanceRetriesTerminalReleaseAndCreationCompensation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 951 },
                initialFillSequence: 1100));
        var created = await new TeamMatchCoordinatedCreationService(
            creation,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var pending = rooms.BeginTerminalTransition(
            created.Lobby!.MatchId,
            "host",
            TeamMatchLobbyLifecycleState.Cancelled);
        var first = true;
        var failingRelease = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: (transaction, cancellationToken) =>
                Interlocked.Exchange(ref first, false)
                    ? Task.FromException(
                        new InvalidOperationException(
                            "release unavailable"))
                    : transaction.CommitAsync(cancellationToken));
        var terminal = new TeamMatchCoordinatedLifecycleService(
            failingRelease,
            rooms);
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => failingRelease.ReleaseTeamMatchTerminalAsync(
                rooms,
                pending,
                CancellationToken.None));

        var maintenance = new TeamMatchMaintenanceService(
            Options.Create(
                new TeamMatchMaintenanceOptions
                {
                    Enabled = true,
                    BatchSize = 4,
                    Interval = TimeSpan.FromMinutes(1),
                }),
            new DatabaseClock(context),
            rooms,
            () => terminal,
            () => failingRelease,
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<TeamMatchMaintenanceService>.Instance);
        await maintenance.RunOnceAsync(CancellationToken.None);
        Assert.Null(await failingRelease.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));

        var compensationAttempts = 0;
        var compensationRooms = CreateTeamRooms(
            context,
            _ => throw new InvalidOperationException(
                "publication failed"));
        var compensationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 952 },
                initialFillSequence: 1110),
            beforeCompensate: (_, _) =>
            {
                if (Interlocked.Increment(ref compensationAttempts) == 1)
                {
                    throw new InvalidOperationException(
                        "compensation unavailable");
                }

                return Task.CompletedTask;
            });
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new TeamMatchCoordinatedCreationService(
                compensationRegistry,
                compensationRooms).CreateAsync(
                    "compensation-host",
                    new CreateTeamMatchRequest()));
        var compensationMaintenance =
            new TeamMatchMaintenanceService(
                Options.Create(
                    new TeamMatchMaintenanceOptions
                    {
                        Enabled = true,
                        BatchSize = 4,
                        Interval = TimeSpan.FromMinutes(1),
                    }),
                new DatabaseClock(context),
                compensationRooms,
                () => new TeamMatchCoordinatedLifecycleService(
                    compensationRegistry,
                    compensationRooms),
                () => compensationRegistry,
                Microsoft.Extensions.Logging.Abstractions
                    .NullLogger<TeamMatchMaintenanceService>.Instance);
        await compensationMaintenance.RunOnceAsync(
            CancellationToken.None);
        Assert.Equal(
            0,
            compensationRegistry
                .PendingTeamMatchCompensationCountForAudit());
    }

    [PostgresInvitationFact]
    public async Task MaintenanceReconcilesUnresolvedPostgresStartAndRotation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var startCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 961 },
                initialFillSequence: 1120));
        var startCreated = await CreateReadyRegistryManagedTeamAsync(
            startCreation,
            rooms,
            "start-host");
        var startMatchId = startCreated.Lobby!.MatchId;
        var startFailure = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException(
                    "start acknowledgement lost");
            },
            beforeTeamMatchStartReconcile: (_, _) =>
                throw new InvalidOperationException(
                    "start reconciliation unavailable"));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => new TeamMatchCoordinatedStartService(
                startFailure,
                rooms).StartAsync(
                    startMatchId,
                    "start-host"));

        var rotationCreation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 962 },
                initialFillSequence: 1130));
        var rotationCreated =
            await new TeamMatchCoordinatedCreationService(
                rotationCreation,
                rooms).CreateAsync(
                    "rotation-host",
                    new CreateTeamMatchRequest());
        var rotationMatchId = rotationCreated.Lobby!.MatchId;
        var rotationFailure = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 963 },
                initialFillSequence: 1140),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException(
                    "rotation acknowledgement lost");
            },
            beforeTeamMatchRotationReconcile: (_, _) =>
                throw new InvalidOperationException(
                    "rotation reconciliation unavailable"));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => new TeamMatchCoordinatedRotationService(
                rotationFailure,
                rooms).RotateAsync(
                    rotationMatchId,
                    "rotation-host"));

        var startReads = 0;
        var rotationReads = 0;
        var recovery = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            afterTransactionDispose: (_, _) =>
                Task.FromException(
                    new IOException(
                        "recovery cleanup unavailable")),
            beforeTeamMatchStartReconcile: (_, _) =>
                Interlocked.Increment(ref startReads) == 1
                    ? Task.FromException(
                        new NpgsqlException(
                            "start recovery read unavailable"))
                    : Task.CompletedTask,
            beforeTeamMatchRotationReconcile: (_, _) =>
                Interlocked.Increment(ref rotationReads) == 1
                    ? Task.FromException(
                        new NpgsqlException(
                            "rotation recovery read unavailable"))
                    : Task.CompletedTask);
        var maintenance = new TeamMatchMaintenanceService(
            Options.Create(
                new TeamMatchMaintenanceOptions
                {
                    Enabled = true,
                    BatchSize = 4,
                    Interval = TimeSpan.FromMinutes(1),
                }),
            new DatabaseClock(context),
            rooms,
            () => new TeamMatchCoordinatedLifecycleService(
                recovery,
                rooms),
            () => recovery,
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<TeamMatchMaintenanceService>.Instance);
        await maintenance.RunOnceAsync(CancellationToken.None);

        var pendingStart =
            rooms.GetStartRecoveryStateForAudit(
                startMatchId);
        Assert.NotNull(pendingStart);
        Assert.NotNull(pendingStart.AttemptId);
        Assert.Null(pendingStart.ExecutionId);
        Assert.True(pendingStart.Unresolved);
        Assert.NotNull(pendingStart.PendingGame);
        var pendingRotation =
            rooms.GetRotationRecoveryStateForAudit(
                rotationMatchId);
        Assert.NotNull(pendingRotation);
        Assert.NotNull(pendingRotation.AttemptId);
        Assert.Null(pendingRotation.ExecutionId);
        Assert.NotNull(pendingRotation.CandidateInvitationId);
        Assert.Equal(
            TeamMatchInvitationRotationAttemptState.Unresolved,
            pendingRotation.AttemptState);

        await maintenance.RunOnceAsync(CancellationToken.None);

        var recoveredStart =
            rooms.GetStartRecoveryStateForAudit(
                startMatchId);
        Assert.NotNull(recoveredStart);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Started,
            recoveredStart.LifecycleState);
        Assert.Null(recoveredStart.AttemptId);
        Assert.Null(recoveredStart.ExecutionId);
        Assert.False(recoveredStart.Unresolved);
        Assert.Null(recoveredStart.PendingGame);
        Assert.NotNull(rooms.GetCoordinatorForAudit(
            startMatchId));
        var observer = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()));
        Assert.NotNull(await observer.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            rotationMatchId));
        Assert.Equal(
            TeamMatchInvitationRotationAttemptState.None,
            rooms.GetRotationStateForAudit(
                rotationMatchId));
        var recoveredRotation =
            rooms.GetRotationRecoveryStateForAudit(
                rotationMatchId);
        Assert.NotNull(recoveredRotation);
        Assert.Null(recoveredRotation.AttemptId);
        Assert.Null(recoveredRotation.ExecutionId);
        Assert.Null(recoveredRotation.CandidateInvitationId);
        Assert.Equal(2, startReads);
        Assert.Equal(2, rotationReads);
    }

    [PostgresInvitationFact]
    public async Task MaintenanceCancellationReleasesClaimedStartRecovery()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 964 },
                initialFillSequence: 1150));
        var created = await CreateReadyRegistryManagedTeamAsync(
            creation,
            rooms,
            "cancel-host");
        var matchId = created.Lobby!.MatchId;
        var unresolved = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            commit: async (transaction, cancellationToken) =>
            {
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidOperationException(
                    "acknowledgement lost");
            },
            beforeTeamMatchStartReconcile: (_, _) =>
                throw new InvalidOperationException(
                    "reconciliation unavailable"));
        await Assert.ThrowsAsync<LobbyInvitationStorageException>(
            () => new TeamMatchCoordinatedStartService(
                unresolved,
                rooms).StartAsync(
                    matchId,
                    "cancel-host"));

        using var cancellation =
            new CancellationTokenSource();
        var recovery = context.CreateRegistry(
            new DeterministicRandom(Array.Empty<int>()),
            beforeTeamMatchStartReconcile: (_, _) =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            });
        var maintenance = new TeamMatchMaintenanceService(
            Options.Create(
                new TeamMatchMaintenanceOptions
                {
                    Enabled = true,
                    BatchSize = 4,
                    Interval = TimeSpan.FromMinutes(1),
                }),
            new DatabaseClock(context),
            rooms,
            () => new TeamMatchCoordinatedLifecycleService(
                recovery,
                rooms),
            () => recovery,
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<TeamMatchMaintenanceService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => maintenance.RunOnceAsync(cancellation.Token));

        var state =
            rooms.GetStartRecoveryStateForAudit(
                matchId);
        Assert.NotNull(state);
        Assert.NotNull(state.AttemptId);
        Assert.Null(state.ExecutionId);
        Assert.True(state.Unresolved);
        Assert.NotNull(state.PendingGame);
    }

    [PostgresInvitationFact]
    public async Task MaintenanceCompensationFailureDoesNotStarveLaterIdentity()
    {
        await using var context = await TestDatabase.CreateAsync();
        var initialCompensationAttempts = true;
        var identities = new List<TeamMatchCompensationIdentity>();
        Guid? permanentlyFailingInvitationId = null;
        var rooms = CreateTeamRooms(
            context,
            _ => throw new InvalidOperationException(
                "publication failed"));
        var attempts = new Dictionary<Guid, int>();
        var registry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 971, 972 },
                initialFillSequence: 1150),
            beforeCompensate: (identity, _) =>
            {
                attempts[identity.InvitationId] =
                    attempts.GetValueOrDefault(
                        identity.InvitationId) + 1;
                if (initialCompensationAttempts)
                {
                    identities.Add(identity);
                    return Task.FromException(
                        new IOException(
                            "initial compensation failed"));
                }

                return identity.InvitationId
                    == permanentlyFailingInvitationId
                    ? Task.FromException(
                        new IOException(
                            "persistent failure"))
                    : Task.CompletedTask;
            });
        var service = new TeamMatchCoordinatedCreationService(
            registry,
            rooms);
        await Assert.ThrowsAsync<IOException>(
            () => service.CreateAsync(
                "first",
                new CreateTeamMatchRequest()));
        await Assert.ThrowsAsync<IOException>(
            () => service.CreateAsync(
                "second",
                new CreateTeamMatchRequest()));
        Assert.Equal(
            2,
            registry.PendingTeamMatchCompensationCountForAudit());
        permanentlyFailingInvitationId = identities
            .OrderBy(identity => identity.InvitationId)
            .First()
            .InvitationId;
        var laterInvitationId = identities
            .Single(identity =>
                identity.InvitationId
                    != permanentlyFailingInvitationId)
            .InvitationId;
        initialCompensationAttempts = false;

        var maintenance = new TeamMatchMaintenanceService(
            Options.Create(
                new TeamMatchMaintenanceOptions
                {
                    Enabled = true,
                    BatchSize = 1,
                    Interval = TimeSpan.FromMinutes(1),
                }),
            new DatabaseClock(context),
            rooms,
            () => new TeamMatchCoordinatedLifecycleService(
                registry,
                rooms),
            () => registry,
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<TeamMatchMaintenanceService>.Instance);
        await maintenance.RunOnceAsync(CancellationToken.None);
        await maintenance.RunOnceAsync(CancellationToken.None);
        await maintenance.RunOnceAsync(CancellationToken.None);

        Assert.Equal(
            1,
            registry.PendingTeamMatchCompensationCountForAudit());
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts.Values, count => Assert.True(count > 0));
        Assert.NotNull(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            identities.Single(identity =>
                    identity.InvitationId
                        == permanentlyFailingInvitationId)
                .TargetId));
        Assert.Null(await registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            identities.Single(identity =>
                    identity.InvitationId
                        == laterInvitationId)
                .TargetId));
        Assert.True(
            attempts[permanentlyFailingInvitationId.Value] > 1);
        Assert.True(attempts[laterInvitationId] > 1);
    }

    [PostgresInvitationFact]
    public async Task RotationAcrossDeadlineExpiresOnlyThePublishedInvitation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 931 },
                initialFillSequence: 1010));
        var created = await new TeamMatchCoordinatedCreationService(
            creation,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var originalId = created.Invitation!.Invitation!.InvitationId;
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 932 },
                initialFillSequence: 1020),
            afterTeamMatchRotationCommit: (_, _) =>
            {
                context.Advance(
                    TeamMatchLobbyService.WaitingLifetime);
                return Task.CompletedTask;
            });

        var rotated = await new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms).RotateAsync(
                created.Lobby!.MatchId,
                "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotated.Status);
        var active = await rotationRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId);
        Assert.Equal(
            rotated.Invitation!.Invitation!.InvitationId,
            active!.InvitationId);

        var terminal =
            await new TeamMatchCoordinatedLifecycleService(
                rotationRegistry,
                rooms).ExpireAsync(
                    created.Lobby.MatchId);
        Assert.Equal(TeamMatchTerminalStatus.Success, terminal.Status);
        Assert.Null(await rotationRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
        var originalReason = await ReadReleaseReasonAsync(
            context,
            originalId);
        Assert.Equal(
            LobbyInvitationReleaseReason.Rotated.ToString(),
            originalReason);
    }

    [PostgresInvitationFact]
    public async Task LazyExpirationDuringRotationHandoffReleasesPublishedInvitation()
    {
        await using var context = await TestDatabase.CreateAsync();
        var rooms = CreateTeamRooms(context);
        var creation = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 941 },
                initialFillSequence: 1040));
        var created = await new TeamMatchCoordinatedCreationService(
            creation,
            rooms).CreateAsync("host", new CreateTeamMatchRequest());
        var rotationRegistry = context.CreateRegistry(
            new DeterministicRandom(
                new[] { 942 },
                initialFillSequence: 1050),
            afterTeamMatchRotationCommit: (_, _) =>
            {
                context.Advance(
                    TeamMatchLobbyService.WaitingLifetime);
                rooms.GetLifecycleStateForAudit(
                    created.Lobby!.MatchId);
                return Task.CompletedTask;
            });

        var rotated = await new TeamMatchCoordinatedRotationService(
            rotationRegistry,
            rooms).RotateAsync(
                created.Lobby!.MatchId,
                "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotated.Status);
        var terminal =
            await new TeamMatchCoordinatedLifecycleService(
                rotationRegistry,
                rooms).ExpireAsync(
                    created.Lobby.MatchId);
        Assert.Equal(TeamMatchTerminalStatus.Success, terminal.Status);
        Assert.Null(await rotationRegistry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId));
    }

    private static async Task FinishTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string host)
    {
        for (var step = 0; step < 20000; step++)
        {
            var game = rooms.GetCoordinatorForAudit(matchId);
            if (game?.IsFinished == true)
            {
                return;
            }

            var bot = rooms.TryAcquireBotDecision();
            if (bot is not null)
            {
                Assert.Equal(
                    TeamMatchBotCommitResult.Accepted,
                    rooms.TryCommitBotDecision(
                        bot,
                        bot.Player.Decide(bot.View)));
                await Task.Yield();
                continue;
            }

            var snapshot = rooms.GetPrivateGame(
                matchId,
                host).Game!;
            var action = snapshot.State.Decision switch
            {
                "Bid" => new GameActionRequest
                {
                    Bid = snapshot.State.AvailableBids[0],
                },
                "Announce" => new GameActionRequest
                {
                    Announces = Array.Empty<AnnounceRequest>(),
                },
                "PlayCard" => new GameActionRequest
                {
                    Card = snapshot.State.PlayableCards[0],
                },
                _ => throw new InvalidOperationException(),
            };
            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                rooms.SubmitHumanAction(
                    matchId,
                    host,
                    new TeamMatchHumanActionRequest(
                        snapshot.Revision,
                        Guid.NewGuid().ToString("N"),
                        action)).Status);
        }

        Assert.Fail("The Team Match did not finish.");
    }

    private static async Task<TeamMatchCreationResult>
        CreateReadyRegistryManagedTeamAsync(
                PostgresLobbyInvitationRegistry registry,
                TeamMatchLobbyService rooms,
                string host)
    {
        var created = await new TeamMatchCoordinatedCreationService(
                registry,
                rooms).CreateAsync(host, new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.Success, created.Status);
        for (var table = 1; table <= 2; table++)
        {
                foreach (var seat in new[]
                         {
                             PlayerPosition.South,
                             PlayerPosition.East,
                             PlayerPosition.North,
                             PlayerPosition.West,
                         })
                {
                    if (table == 1 && seat == PlayerPosition.South)
                    {
                        continue;
                    }

                    Assert.Equal(
                        TeamMatchLobbyStatus.Success,
                        rooms.SetBot(
                            created.Lobby!.MatchId,
                            host,
                            new SetTeamMatchBotRequest(
                                table,
                                seat,
                                "random")).Status);
                }
        }

        return created;
    }

    private static async Task AssertRoleCannotReadAsync(NpgsqlConnection connection, bool authenticated)
    {
        var setRoleSql = authenticated ? "SET ROLE authenticated;" : "SET ROLE anon;";
        await using (var setRole = new NpgsqlCommand(setRoleSql, connection))
        {
            await setRole.ExecuteNonQueryAsync();
        }

        try
        {
            await using var command = new NpgsqlCommand("SELECT * FROM public.lobby_invitations;", connection);
            await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteReaderAsync());
        }
        finally
        {
            await using var resetRole = new NpgsqlCommand("RESET ROLE;", connection);
            await resetRole.ExecuteNonQueryAsync();
        }
    }

    private static LobbyInvitationSettings CreateSettings(
        string currentKeyId,
        params (string KeyId, byte[] Key)[] keys) =>
        LobbyInvitationSettings.Create(new LobbyInvitationOptions
        {
            CurrentKeyId = currentKeyId,
            Keys = keys.ToDictionary(pair => pair.KeyId, pair => Convert.ToBase64String(pair.Key), StringComparer.Ordinal),
            MaxAllocationAttempts = 16,
        });

    private static TeamMatchLobbyService CreateTeamRooms(
        TestDatabase context,
        Action<TeamMatchCreationCandidate>? beforePublication = null) =>
        new(
            null,
            (_, _) => new TeamMatchCoreCoordinator(4),
            timeProvider: new DatabaseClock(context),
            beforeRegistryPublication: beforePublication);

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(NpgsqlDataSource dataSource, DateTimeOffset now, LobbyInvitationSettings settings)
        {
            this.DataSource = dataSource;
            this.Now = now;
            this.Settings = settings;
        }

        public NpgsqlDataSource DataSource { get; }

        public DateTimeOffset Now { get; private set; }

        public LobbyInvitationSettings Settings { get; }

        public static async Task<TestDatabase> CreateAsync(
            DateTimeOffset? now = null,
            TimeSpan? admissionLifetime = null,
            TimeSpan? reservationLifetime = null,
            TimeSpan? codeReuseQuarantine = null,
            int maxAllocationAttempts = 16)
        {
            var rawConnectionString = Environment.GetEnvironmentVariable(PostgresInvitationFactAttribute.ConnectionStringEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(rawConnectionString))
            {
                throw new InvalidOperationException("The local invitation test database is not configured.");
            }

            var builder = new NpgsqlConnectionStringBuilder(rawConnectionString);
            if (builder.Host is not ("localhost" or "127.0.0.1" or "::1")
                || string.IsNullOrEmpty(builder.Database)
                || !builder.Database.StartsWith("belot_test_", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Invitation integration tests require a loopback belot_test_ database.");
            }

            var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync();
                await using (var roles = new NpgsqlCommand(
                    """
                    DO $roles$
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'anon') THEN
                            CREATE ROLE anon NOLOGIN;
                        END IF;
                        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'authenticated') THEN
                            CREATE ROLE authenticated NOLOGIN;
                        END IF;
                    END;
                    $roles$;
                    """,
                    connection))
                {
                    await roles.ExecuteNonQueryAsync();
                }

                await using (var drop = new NpgsqlCommand(
                    "DROP TABLE IF EXISTS public.lobby_invitations CASCADE;",
                    connection))
                {
                    await drop.ExecuteNonQueryAsync();
                }

                var migrationPath = Path.Combine(AppContext.BaseDirectory, "Migrations", "003_lobby_invitations.sql");
                var migration = await File.ReadAllTextAsync(migrationPath);
                #pragma warning disable CA2100 // Executes the repository's migration copied to test output.
                await using (var migrationCommand = new NpgsqlCommand(migration, connection))
                {
                    await migrationCommand.ExecuteNonQueryAsync();
                }
                #pragma warning restore CA2100

                var quarantineMigration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Migrations", "006_invitation_quarantine.sql"));
                #pragma warning disable CA2100
                await using (var migrationCommand = new NpgsqlCommand(quarantineMigration, connection))
                {
                    await migrationCommand.ExecuteNonQueryAsync();
                }
                #pragma warning restore CA2100

                var settings = LobbyInvitationSettings.Create(new LobbyInvitationOptions
                {
                    CurrentKeyId = "primary",
                    Keys = new Dictionary<string, string>
                    {
                        ["primary"] = Convert.ToBase64String(PrimaryKey),
                    },
                    AdmissionLifetime = admissionLifetime,
                    ReservationLifetime = reservationLifetime,
                    CodeReuseQuarantine = codeReuseQuarantine ?? TimeSpan.Zero,
                    MaxAllocationAttempts = maxAllocationAttempts,
                });
                return new TestDatabase(dataSource, now ?? DateTimeOffset.UtcNow, settings);
            }
            catch
            {
                await dataSource.DisposeAsync();
                throw;
            }
        }

        public PostgresLobbyInvitationRegistry CreateRegistry(
            ILobbyInvitationRandom random,
            LobbyInvitationSettings? settings = null,
            int? maxAllocationAttempts = null,
            Func<NpgsqlTransaction, CancellationToken, Task>? commit = null,
            Func<TeamMatchCompensationIdentity, CancellationToken, Task>? beforeCompensate = null,
            Func<NpgsqlTransaction, CancellationToken, Task>? afterTransactionDispose = null,
            Func<LobbyInvitationIssueResult, CancellationToken, Task>? afterTeamMatchRotationCommit = null,
            Func<TeamMatchInvitationRotationLease, CancellationToken, Task>? beforeTeamMatchRotationReconcile = null,
            Func<TeamMatchInvitationRotationLease, CancellationToken, Task>? beforeTeamMatchRotationOperation = null,
            Func<TeamMatchStartLease, CancellationToken, Task>? beforeTeamMatchStartReconcile = null,
            Func<TeamMatchTerminalRelease, CancellationToken, Task>? beforeTerminalReleaseReconcile = null)
        {
            if (settings is null && maxAllocationAttempts is not null)
            {
                settings = LobbyInvitationSettings.Create(new LobbyInvitationOptions
                {
                    CurrentKeyId = "primary",
                    Keys = new Dictionary<string, string> { ["primary"] = Convert.ToBase64String(PrimaryKey) },
                    CodeReuseQuarantine = this.Settings.CodeReuseQuarantine,
                    AdmissionLifetime = this.Settings.DefaultLifetimes.Admission,
                    ReservationLifetime = this.Settings.DefaultLifetimes.Reservation,
                    MaxAllocationAttempts = maxAllocationAttempts.Value,
                });
            }

            return new PostgresLobbyInvitationRegistry(
                this.DataSource,
                settings ?? this.Settings,
                () => this.Now,
                random,
                commit,
                beforeCompensate,
                afterTransactionDispose,
                afterTeamMatchRotationCommit,
                beforeTeamMatchRotationReconcile,
                beforeTeamMatchRotationOperation,
                beforeTeamMatchStartReconcile,
                beforeTerminalReleaseReconcile);
        }

        public LobbyInvitationRequest Request(
            LobbyInvitationMode mode,
            string targetId,
            string? ownerGeneration = null) =>
            new(mode, targetId, ownerGeneration);

        public void Advance(TimeSpan duration) => this.Now = this.Now.Add(duration);

        public async Task<string?> ReadCodeKeyIdAsync(Guid invitationId)
        {
            await using var connection = await this.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                "SELECT code_key_id FROM public.lobby_invitations WHERE invitation_id = @invitation_id;",
                connection);
            command.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, invitationId);
            return (string?)await command.ExecuteScalarAsync();
        }

        public async Task<int> CountActiveTeamInvitationsAsync()
        {
            await using var connection = await this.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FROM public.lobby_invitations
                WHERE mode = 'TeamMatch' AND released_at IS NULL;
                """,
                connection);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public ValueTask DisposeAsync() => this.DataSource.DisposeAsync();
    }

    private sealed class DatabaseClock(TestDatabase database) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => database.Now;
    }

    private sealed class DeterministicRandom(
        IEnumerable<int> codes,
        int initialFillSequence = 0,
        bool repeatLinkToken = false) : ILobbyInvitationRandom
    {
        private readonly ConcurrentQueue<int> remainingCodes = new(codes);
        private int fillSequence = initialFillSequence;
        private int codesRequested;

        public Action? OnNext { get; set; }

        public int CodesRequested => Volatile.Read(ref this.codesRequested);

        public int NextInt32(int exclusiveMax)
        {
            this.OnNext?.Invoke();
            Interlocked.Increment(ref this.codesRequested);
            if (!this.remainingCodes.TryDequeue(out var value))
            {
                throw new InvalidOperationException("The deterministic test random source ran out of values.");
            }

            Assert.InRange(value, 0, exclusiveMax - 1);
            return value;
        }

        public void Fill(Span<byte> buffer)
        {
            var sequence = Interlocked.Increment(ref this.fillSequence);
            buffer.Clear();
            if (!repeatLinkToken)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer, sequence);
            }
        }
    }

    public sealed class PostgresInvitationFactAttribute : FactAttribute
    {
        public const string ConnectionStringEnvironmentVariable = "BELOT_TEST_POSTGRES";

        public PostgresInvitationFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringEnvironmentVariable)))
            {
                this.Skip = $"Set {ConnectionStringEnvironmentVariable} to a disposable local belot_test_ PostgreSQL database.";
            }
        }
    }
}

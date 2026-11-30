namespace Belot.WebApi.Tests;

using System.Buffers.Binary;
using System.Reflection;

using Belot.WebApi;

using Xunit;

public sealed class InMemoryLobbyInvitationRegistryTests
{
    private static readonly byte[] PrimaryKey = Enumerable.Range(0, LobbyInvitationKeyRing.MinimumKeyBytes)
        .Select(value => (byte)value)
        .ToArray();

    private static readonly byte[] PreviousKey = Enumerable.Range(32, LobbyInvitationKeyRing.MinimumKeyBytes)
        .Select(value => (byte)value)
        .ToArray();

    [Fact]
    public async Task IssueCloseAndReleaseKeepAdmissionSeparateFromReservation()
    {
        var fixture = new RegistryFixture(new[] { 123456 });
        var issued = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));

        Assert.Equal(LobbyInvitationIssueStatus.Issued, issued.Status);
        Assert.Equal("123456", issued.Code);
        Assert.NotNull(issued.Invitation);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await fixture.Registry.ResolveByCodeAsync(issued.Code)).Status);

        var closed = await fixture.Registry.CloseAdmissionAsync(LobbyInvitationMode.Multiplayer, "room");
        Assert.Equal(issued.Invitation with { AdmissionClosedAt = fixture.Now }, closed);
        Assert.True(closed!.IsReserved(fixture.Now));
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await fixture.Registry.ResolveByLinkTokenAsync(issued.LinkToken)).Status);
        Assert.Equal(
            LobbyInvitationIssueStatus.AdmissionClosed,
            (await fixture.Registry.RotateAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"))).Status);

        Assert.True(await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.Multiplayer,
            "room",
            LobbyInvitationReleaseReason.Revoked));
        Assert.False(await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.Multiplayer,
            "room",
            LobbyInvitationReleaseReason.Revoked));
        Assert.Null(await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "room"));
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(issued.LinkToken)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByCodeAsync(issued.Code)).Status);
    }

    [Fact]
    public async Task CodesAreSharedAcrossModesAndCollisionsRetryWithinTheConfiguredBound()
    {
        var fixture = new RegistryFixture(
            new[] { 42, 42, 42, 43 },
            maxAllocationAttempts: 2,
            includePreviousKey: true);
        var multiplayer = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.Multiplayer, "room-a"));
        var collidingTeamMatch = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.TeamMatch, "match-a"));

        Assert.Equal("000042", multiplayer.Code);
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, collidingTeamMatch.Status);
        Assert.Null(collidingTeamMatch.Code);
        Assert.Null(collidingTeamMatch.Invitation);

        var subsequentTeamMatch = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.TeamMatch, "match-b"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, subsequentTeamMatch.Status);
        Assert.Equal("000043", subsequentTeamMatch.Code);
        Assert.Equal(4, fixture.Random.CodesRequested);
    }

    [Fact]
    public async Task ReleasedCodeStaysQuarantinedAndHistoricalLinkTokenNeverResolvesAgain()
    {
        var fixture = new RegistryFixture(
            new[] { 7, 7, 7 },
            codeReuseQuarantine: TimeSpan.FromMinutes(5),
            maxAllocationAttempts: 1);
        var first = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room-a"));
        Assert.True(await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.Multiplayer,
            "room-a",
            LobbyInvitationReleaseReason.Completed));

        var duringQuarantine = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.TeamMatch, "match-a"));
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, duringQuarantine.Status);

        fixture.Advance(TimeSpan.FromMinutes(5));
        var reused = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.TeamMatch, "match-a"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, reused.Status);
        Assert.Equal(first.Code, reused.Code);
        Assert.NotEqual(first.LinkToken, reused.LinkToken);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(first.LinkToken)).Status);
        Assert.Equal(
            reused.Invitation,
            (await fixture.Registry.ResolveByCodeAsync(reused.Code)).Invitation);
    }

    [Fact]
    public async Task AdmissionAndReservationExpiryUseTheirOwnBoundaries()
    {
        var fixture = new RegistryFixture(
            new[] { 77, 77 },
            admissionLifetime: TimeSpan.FromMinutes(1),
            reservationLifetime: TimeSpan.FromMinutes(2),
            maxAllocationAttempts: 1);
        var issued = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));

        fixture.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await fixture.Registry.ResolveByCodeAsync(issued.Code)).Status);
        Assert.True((await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "room"))!.IsReserved(fixture.Now));

        fixture.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(issued.LinkToken)).Status);
        Assert.Null(await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "room"));
        Assert.Equal(1, await fixture.Registry.ExpireDueAsync());
        var replacement = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, replacement.Status);
        Assert.Equal(issued.Code, replacement.Code);
    }

    [Fact]
    public async Task RotationChangesPinWithNoQuarantineAndInvalidatesBothOldCredentials()
    {
        var fixture = new RegistryFixture(new[] { 10, 10, 11 }, maxAllocationAttempts: 2);
        var original = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));
        var rotated = await fixture.Registry.RotateAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));

        Assert.Equal(LobbyInvitationIssueStatus.Issued, rotated.Status);
        Assert.Equal("000011", rotated.Code);
        Assert.NotEqual(original.Code, rotated.Code);
        Assert.NotEqual(original.LinkToken, rotated.LinkToken);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(original.LinkToken)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByCodeAsync(original.Code)).Status);
        Assert.Equal(
            rotated.Invitation,
            (await fixture.Registry.ResolveByLinkTokenAsync(rotated.LinkToken)).Invitation);
    }

    [Fact]
    public async Task FailedRotationLeavesOriginalInvitationAndCredentialsIntact()
    {
        var fixture = new RegistryFixture(new[] { 10, 10 }, maxAllocationAttempts: 1);
        var original = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));
        var failed = await fixture.Registry.RotateAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));

        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, failed.Status);
        Assert.Equal(original.Invitation, failed.Invitation);
        Assert.Equal(
            original.Invitation,
            await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "room"));
        Assert.Equal(
            original.Invitation,
            (await fixture.Registry.ResolveByLinkTokenAsync(original.LinkToken)).Invitation);
        Assert.Equal(
            original.Invitation,
            (await fixture.Registry.ResolveByCodeAsync(original.Code)).Invitation);
    }

    [Fact]
    public async Task MissingRequiredKeyFailsClosedForAllocationAndCodeResolution()
    {
        var fixture = new RegistryFixture(new[] { 5, 6 }, includePreviousKey: true);
        var issued = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));
        var keyRingField = typeof(LobbyInvitationKeyRing).GetField("keys", BindingFlags.Instance | BindingFlags.NonPublic);
        var configuredKeys = Assert.IsType<Dictionary<string, byte[]>>(keyRingField!.GetValue(fixture.Settings.KeyRing));
        configuredKeys.Remove("primary");

        var allocation = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.TeamMatch, "match"));
        Assert.Equal(LobbyInvitationIssueStatus.KeyRingIncomplete, allocation.Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByCodeAsync(issued.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await fixture.Registry.ResolveByLinkTokenAsync(issued.LinkToken)).Status);
    }

    [Fact]
    public async Task StoresOnlyTheIssuingKeyVerifierLikeThePostgresProvider()
    {
        var fixture = new RegistryFixture(new[] { 456789 }, includePreviousKey: true);
        var issued = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room"));
        var invitationsField = typeof(InMemoryLobbyInvitationRegistry).GetField(
            "invitations",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var invitations = Assert.IsAssignableFrom<System.Collections.IDictionary>(
            invitationsField!.GetValue(fixture.Registry));
        var stored = invitations[issued.Invitation!.InvitationId]!;
        var storedType = stored.GetType();
        var verifier = Assert.IsType<byte[]>(storedType.GetProperty("CodeVerifier")!.GetValue(stored));

        Assert.Equal("primary", issued.Invitation.CodeKeyId);
        Assert.Equal(
            fixture.Settings.KeyRing.TryComputeCodeVerifier("primary", issued.Code!)!,
            verifier);
        Assert.Null(storedType.GetProperty("CodeVerifiersByKey"));
    }

    [Fact]
    public async Task OrphanCleanupIsExplicitAndScopedToModeAndOwnerGeneration()
    {
        var fixture = new RegistryFixture(new[] { 1, 2, 3, 4 });
        var oldOwner = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.TeamMatch, "old", "generation-a"));
        var currentOwner = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.TeamMatch, "current", "generation-b"));
        var noGeneration = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.TeamMatch, "legacy"));
        var otherMode = await fixture.Registry.IssueAsync(
            fixture.Request(LobbyInvitationMode.Multiplayer, "room", "generation-a"));

        Assert.Equal(1, await fixture.Registry.ReleaseOrphanedAsync(LobbyInvitationMode.TeamMatch, "generation-b"));
        Assert.True((await fixture.Registry.FindActiveAsync(LobbyInvitationMode.TeamMatch, "current"))!.IsReserved(fixture.Now));
        Assert.True((await fixture.Registry.FindActiveAsync(LobbyInvitationMode.TeamMatch, "legacy"))!.IsReserved(fixture.Now));
        Assert.True((await fixture.Registry.FindActiveAsync(LobbyInvitationMode.Multiplayer, "room"))!.IsReserved(fixture.Now));
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(oldOwner.LinkToken)).Status);
        Assert.Equal(0, await fixture.Registry.ReleaseOrphanedAsync(LobbyInvitationMode.TeamMatch, "generation-b"));
        Assert.NotNull(currentOwner.Invitation);
        Assert.NotNull(noGeneration.Invitation);
        Assert.NotNull(otherMode.Invitation);
    }

    [Fact]
    public async Task ConcurrentAllocationsRemainUniqueAndAtomic()
    {
        const int count = 32;
        var fixture = new RegistryFixture(Enumerable.Range(0, count).ToArray());
        var tasks = Enumerable.Range(0, count)
            .Select(index => Task.Run(() => fixture.Registry.IssueAsync(
                fixture.Request(LobbyInvitationMode.Multiplayer, $"room-{index}"))));

        var results = await Task.WhenAll(tasks);

        Assert.All(results, result => Assert.Equal(LobbyInvitationIssueStatus.Issued, result.Status));
        Assert.Equal(count, results.Select(result => result.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(count, results.Select(result => result.LinkToken).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task HistoricalTokenCollisionIsRetriedAndCannotBeReissued()
    {
        var fixture = new RegistryFixture(new[] { 1, 2 }, maxAllocationAttempts: 1, repeatLinkToken: true);
        var first = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room-a"));
        Assert.True(await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.Multiplayer,
            "room-a",
            LobbyInvitationReleaseReason.Cancelled));

        var second = await fixture.Registry.IssueAsync(fixture.Request(LobbyInvitationMode.Multiplayer, "room-b"));

        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, second.Status);
        Assert.Equal(2, fixture.Random.FillCount);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(first.LinkToken)).Status);
    }

    private sealed class RegistryFixture
    {
        public RegistryFixture(
            IEnumerable<int> codes,
            TimeSpan? admissionLifetime = null,
            TimeSpan? reservationLifetime = null,
            TimeSpan? codeReuseQuarantine = null,
            int maxAllocationAttempts = 16,
            bool includePreviousKey = false,
            bool repeatLinkToken = false)
        {
            var keys = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["primary"] = Convert.ToBase64String(PrimaryKey),
            };
            if (includePreviousKey)
            {
                keys.Add("previous", Convert.ToBase64String(PreviousKey));
            }

            var error = LobbyInvitationKeyRing.TryCreate("primary", keys, out var keyRing);
            Assert.Null(error);
            this.Settings = CreateSettings(
                keyRing!,
                admissionLifetime,
                reservationLifetime,
                codeReuseQuarantine ?? TimeSpan.Zero,
                maxAllocationAttempts);
            this.Random = new DeterministicInvitationRandom(codes, repeatLinkToken);
            this.Registry = new InMemoryLobbyInvitationRegistry(this.Settings, () => this.Now, this.Random);
        }

        public DateTimeOffset Now { get; private set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        public LobbyInvitationSettings Settings { get; }

        public DeterministicInvitationRandom Random { get; }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public void Advance(TimeSpan duration) => this.Now = this.Now.Add(duration);

        public LobbyInvitationRequest Request(
            LobbyInvitationMode mode,
            string targetId,
            string? ownerGeneration = null) =>
            new(mode, targetId, ownerGeneration);

        private static LobbyInvitationSettings CreateSettings(
            LobbyInvitationKeyRing keyRing,
            TimeSpan? admissionLifetime,
            TimeSpan? reservationLifetime,
            TimeSpan codeReuseQuarantine,
            int maxAllocationAttempts)
        {
            var options = new LobbyInvitationOptions
            {
                CurrentKeyId = keyRing.CurrentKeyId,
                Keys = keyRing.AcceptedKeyIds.ToDictionary(
                    keyId => keyId,
                    keyId => Convert.ToBase64String(keyId == "primary" ? PrimaryKey : PreviousKey),
                    StringComparer.Ordinal),
                AdmissionLifetime = admissionLifetime,
                ReservationLifetime = reservationLifetime,
                CodeReuseQuarantine = codeReuseQuarantine,
                MaxAllocationAttempts = maxAllocationAttempts,
            };
            return LobbyInvitationSettings.Create(options);
        }
    }

    private sealed class DeterministicInvitationRandom(IEnumerable<int> codes, bool repeatLinkToken)
        : ILobbyInvitationRandom
    {
        private readonly Queue<int> remainingCodes = new(codes);
        private int fillCount;

        public int CodesRequested { get; private set; }

        public int FillCount => this.fillCount;

        public int NextInt32(int exclusiveMax)
        {
            this.CodesRequested++;
            var code = this.remainingCodes.Dequeue();
            Assert.InRange(code, 0, exclusiveMax - 1);
            return code;
        }

        public void Fill(Span<byte> buffer)
        {
            var fill = Interlocked.Increment(ref this.fillCount);
            buffer.Clear();
            if (!repeatLinkToken)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer, fill);
            }
        }
    }
}

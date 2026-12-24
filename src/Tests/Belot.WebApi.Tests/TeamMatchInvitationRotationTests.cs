namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchInvitationRotationTests
{
    [Fact]
    public async Task RotationReplacesBothCredentialsAndPreservesSeatsAndReservations()
    {
        var fixture = new Fixture(101, 102);
        var created = await fixture.CreateAsync("host");
        var admission = new TeamMatchCoordinatedAdmissionService(
            fixture.Registry,
            fixture.Rooms);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            (await admission.AdmitAsync(
                "guest",
                created.Invitation!.Code,
                isCode: true,
                1,
                PlayerPosition.East)).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            fixture.Rooms.Reserve(
                created.Lobby!.MatchId,
                "host",
                new ReserveTeamMatchSeatRequest(
                    2,
                    PlayerPosition.West,
                    "reserved")).Status);

        var rotated = await fixture.Rotation.RotateAsync(
            created.Lobby.MatchId,
            "host");

        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotated.Status);
        Assert.NotEqual(created.Invitation.Code, rotated.Invitation!.Code);
        Assert.NotEqual(
            created.Invitation.LinkToken,
            rotated.Invitation.LinkToken);
        Assert.Equal(
            created.Invitation.Invitation!.AdmissionExpiresAt,
            rotated.Invitation.Invitation!.AdmissionExpiresAt);
        Assert.Equal(
            created.Lobby.MatchId,
            rotated.Invitation.Invitation.TargetId);
        Assert.Equal(
            created.Invitation.Invitation.OwnerGeneration,
            rotated.Invitation.Invitation.OwnerGeneration);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByCodeAsync(
                created.Invitation.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.NotFound,
            (await fixture.Registry.ResolveByLinkTokenAsync(
                created.Invitation.LinkToken)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await fixture.Registry.ResolveByCodeAsync(
                rotated.Invitation.Code)).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await fixture.Registry.ResolveByLinkTokenAsync(
                rotated.Invitation.LinkToken)).Status);

        var lobby = fixture.Rooms.Get(
            created.Lobby.MatchId,
            "host").Lobby!;
        Assert.True(lobby.Seats.Single(
            seat => seat.Table == 1
                && seat.Seat == PlayerPosition.East).IsOccupied);
        var reservation = lobby.Seats.Single(
            seat => seat.Table == 2
                && seat.Seat == PlayerPosition.West);
        Assert.True(reservation.IsReserved);
        Assert.False(reservation.IsOccupied);
        var admitted = await admission.AdmitAsync(
            "new-guest",
            rotated.Invitation.LinkToken,
            isCode: false,
            2,
            PlayerPosition.North);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            admitted.Status);
    }

    [Fact]
    public async Task NonHostExpiredCancelledAndAllocationFailureAreRejectedSafely()
    {
        var forbiddenFixture = new Fixture(201, 202);
        var forbiddenMatch = await forbiddenFixture.CreateAsync("host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Forbidden,
            (await forbiddenFixture.Rotation.RotateAsync(
                forbiddenMatch.Lobby!.MatchId,
                "other")).Status);

        var expiredFixture = new Fixture(203);
        var expiredMatch = await expiredFixture.CreateAsync("host");
        expiredFixture.Advance(TeamMatchLobbyService.WaitingLifetime);
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            (await expiredFixture.Rotation.RotateAsync(
                expiredMatch.Lobby!.MatchId,
                "host")).Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.AdmissionClosed,
            (await expiredFixture.Registry.ResolveByCodeAsync(
                expiredMatch.Invitation!.Code)).Status);

        var cancelledFixture = new Fixture(204);
        var cancelledMatch = await cancelledFixture.CreateAsync("host");
        Assert.Equal(
            TeamMatchTerminalStatus.Success,
            (await new TeamMatchCoordinatedLifecycleService(
                cancelledFixture.Registry,
                cancelledFixture.Rooms).CancelAsync(
                cancelledMatch.Lobby!.MatchId,
                "host")).Status);
        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            (await cancelledFixture.Rotation.RotateAsync(
                cancelledMatch.Lobby.MatchId,
                "host")).Status);

        var allocationFixture = new Fixture(205, 205);
        var allocationMatch = await allocationFixture.CreateAsync("host");
        var allocation = await allocationFixture.Rotation.RotateAsync(
            allocationMatch.Lobby!.MatchId,
            "host");
        Assert.Equal(
            TeamMatchInvitationRotationStatus.AllocationFailed,
            allocation.Status);
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await allocationFixture.Registry.ResolveByCodeAsync(
                allocationMatch.Invitation!.Code)).Status);
        Assert.NotNull(await allocationFixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            allocationMatch.Lobby.MatchId));
        var admitted = await new TeamMatchCoordinatedAdmissionService(
            allocationFixture.Registry,
            allocationFixture.Rooms).AdmitAsync(
                "still-admitted",
                allocationMatch.Invitation.Code,
                isCode: true,
                1,
                PlayerPosition.East);
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            admitted.Status);
    }

    [Fact]
    public async Task ConcurrentAdmissionAndRotationLeaveOneConsistentCurrentInvitation()
    {
        var fixture = new Fixture(301, 302);
        var created = await fixture.CreateAsync("host");
        var admission = new TeamMatchCoordinatedAdmissionService(
            fixture.Registry,
            fixture.Rooms);

        var rotating = fixture.Rotation.RotateAsync(
            created.Lobby!.MatchId,
            "host");
        var admitting = admission.AdmitAsync(
            "guest",
            created.Invitation!.Code,
            isCode: true,
            1,
            PlayerPosition.East);
        var rotated = await rotating;
        var admitted = await admitting;

        Assert.Equal(
            TeamMatchInvitationRotationStatus.Success,
            rotated.Status);
        var current = await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId);
        Assert.Equal(
            rotated.Invitation!.Invitation,
            current);
        if (admitted.Status == TeamMatchInvitationAdmissionStatus.Success)
        {
            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                fixture.Rooms.Get(
                    created.Lobby.MatchId,
                    "guest").Status);
        }
        else
        {
            Assert.Equal(
                TeamMatchInvitationAdmissionStatus.NotFound,
                admitted.Status);
            var retry = await admission.AdmitAsync(
                "guest",
                rotated.Invitation.LinkToken,
                isCode: false,
                1,
                PlayerPosition.East);
            Assert.Equal(
                TeamMatchInvitationAdmissionStatus.Success,
                retry.Status);
        }
    }

    [Fact]
    public async Task ExactInvitationAndOwnerGenerationAreRequiredAndForeignInvitationIsNotReleased()
    {
        var fixture = new Fixture(401, 402);
        var created = await fixture.CreateAsync("host");
        Assert.True(await fixture.Registry.ReleaseAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby!.MatchId,
            LobbyInvitationReleaseReason.Revoked));
        var foreign = await fixture.Registry.IssueAsync(
            new LobbyInvitationRequest(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId,
                "foreign-generation"));
        Assert.True(foreign.IsIssued);

        var rotated = await fixture.Rotation.RotateAsync(
            created.Lobby.MatchId,
            "host");

        Assert.Equal(
            TeamMatchInvitationRotationStatus.Conflict,
            rotated.Status);
        Assert.Equal(
            foreign.Invitation,
            await fixture.Registry.FindActiveAsync(
                LobbyInvitationMode.TeamMatch,
                created.Lobby.MatchId));
        Assert.Equal(
            LobbyInvitationResolveStatus.Resolved,
            (await fixture.Registry.ResolveByCodeAsync(
                foreign.Code)).Status);
    }

    private sealed class Fixture
    {
        private readonly Clock clock = new();

        public Fixture(params int[] codes)
        {
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(
                            Enumerable.Repeat((byte)7, 32).ToArray()),
                    },
                    MaxAllocationAttempts = 1,
                });
            this.Random = new SequenceRandom(codes);
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                this.Random);
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4),
                timeProvider: this.clock);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
            this.Rotation = new TeamMatchCoordinatedRotationService(
                this.Registry,
                this.Rooms);
        }

        public SequenceRandom Random { get; }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public TeamMatchCoordinatedRotationService Rotation { get; }

        public Task<TeamMatchCreationResult> CreateAsync(string host) =>
            this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);
    }

    private sealed class SequenceRandom(IEnumerable<int> codes)
        : ILobbyInvitationRandom
    {
        private readonly Queue<int> codes = new(codes);
        private int fill;

        public int NextInt32(int exclusiveMax)
        {
            var value = this.codes.Dequeue();
            Assert.InRange(value, 0, exclusiveMax - 1);
            return value;
        }

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(
                buffer,
                Interlocked.Increment(ref this.fill));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(
            2026,
            12,
            2,
            12,
            0,
            0,
            TimeSpan.Zero).Ticks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref this.ticks), TimeSpan.Zero);

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref this.ticks, duration.Ticks);
    }
}

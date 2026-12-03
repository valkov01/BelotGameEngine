namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchCoordinatedCreationTests
{
    [Fact]
    public async Task CreationPreservesConfigurationAndIssuesOneFixedDeadlineInvitation()
    {
        var fixture = new Fixture(412345);
        var request = new CreateTeamMatchRequest
        {
            Name = "Coordinated",
            Description = "Two tables",
            Team1Name = "Blue",
            Team2Name = "Red",
            ScheduledDeals = 12,
            BarometerEnabled = false,
            OrganizerTable = 2,
            OrganizerSeat = PlayerPosition.West,
        };

        var created = await fixture.Creation.CreateAsync("host", request);

        Assert.Equal(TeamMatchCreationStatus.Success, created.Status);
        Assert.NotNull(created.Lobby);
        Assert.NotNull(created.Invitation);
        Assert.True(created.Invitation!.IsIssued);
        Assert.Equal("412345", created.Invitation.Code);
        Assert.NotEqual(created.Invitation.Code, created.Invitation.LinkToken);
        Assert.Equal("Coordinated", created.Lobby!.Name);
        Assert.Equal("Two tables", created.Lobby.Description);
        Assert.Equal("Blue", created.Lobby.Team1Name);
        Assert.Equal("Red", created.Lobby.Team2Name);
        Assert.Equal(12, created.Lobby.ScheduledDeals);
        Assert.False(created.Lobby.BarometerEnabled);
        Assert.Equal(new TeamMatchSeatAddress(2, PlayerPosition.West), created.Lobby.YourSeat);
        var invitation = created.Invitation.Invitation!;
        Assert.Equal(LobbyInvitationMode.TeamMatch, invitation.Mode);
        Assert.Equal(created.Lobby.MatchId, invitation.TargetId);
        Assert.NotNull(invitation.OwnerGeneration);
        Assert.Equal(
            fixture.Now.AddHours(24),
            invitation.AdmissionExpiresAt);
        Assert.Null(invitation.ReservationExpiresAt);
        var active = await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            created.Lobby.MatchId);
        Assert.Equal(invitation, active);
    }

    [Fact]
    public async Task PinUniquenessIsSharedWithMultiplayerAndAllocationFailurePublishesNothing()
    {
        var fixture = new Fixture(17, 17);
        var multiplayer = await fixture.Registry.IssueAsync(
            new LobbyInvitationRequest(
                LobbyInvitationMode.Multiplayer,
                "room-a"));
        Assert.Equal(LobbyInvitationIssueStatus.Issued, multiplayer.Status);

        var failed = await fixture.Creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());

        Assert.Equal(TeamMatchCreationStatus.AllocationFailed, failed.Status);
        Assert.Equal(LobbyInvitationIssueStatus.Exhausted, failed.Invitation!.Status);
        Assert.Null(failed.Lobby);
        Assert.Equal(0, fixture.Rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, fixture.Rooms.CountStagedCreationsForAudit());
        var resolution = await fixture.Registry.ResolveByCodeAsync(multiplayer.Code);
        Assert.Equal(LobbyInvitationResolveStatus.Resolved, resolution.Status);
    }

    [Fact]
    public async Task PublicationFailureCompensatesExactInvitationAndHonorsQuarantine()
    {
        TeamMatchCreationCandidate? failedCandidate = null;
        var fixture = new Fixture(
            new[] { 91, 91, 91 },
            candidate =>
            {
                if (failedCandidate is null)
                {
                    failedCandidate = candidate;
                    throw new InvalidOperationException("Publication failed.");
                }
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Creation.CreateAsync(
                "host",
                new CreateTeamMatchRequest()));
        Assert.NotNull(failedCandidate);
        var failedInvitation = await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            failedCandidate!.MatchId);
        Assert.Null(failedInvitation);
        Assert.Equal(0, fixture.Rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, fixture.Rooms.CountStagedCreationsForAudit());

        var quarantined = await fixture.Creation.CreateAsync(
            "other-host",
            new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.AllocationFailed, quarantined.Status);
        fixture.Advance(TimeSpan.FromMinutes(10));
        var reusable = await fixture.Creation.CreateAsync(
            "third-host",
            new CreateTeamMatchRequest());
        Assert.Equal(TeamMatchCreationStatus.Success, reusable.Status);
        Assert.Equal("000091", reusable.Invitation!.Code);
    }

    [Fact]
    public async Task AdmissionDeadlineExpiresAtExactlyTwentyFourHoursWithoutReleasingReservation()
    {
        var fixture = new Fixture(55);
        var created = await fixture.Creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());
        var matchId = created.Lobby!.MatchId;
        fixture.Advance(TimeSpan.FromHours(24) - TimeSpan.FromTicks(1));
        var bot = fixture.Rooms.SetBot(
            matchId,
            "host",
            new SetTeamMatchBotRequest(
                1,
                PlayerPosition.East,
                "skilled"));
        Assert.Equal(TeamMatchLobbyStatus.Success, bot.Status);

        fixture.Advance(TimeSpan.FromTicks(1));

        var moved = fixture.Rooms.Move(
            matchId,
            "host",
            new MoveTeamMatchSeatRequest(1, PlayerPosition.North));
        Assert.Equal(TeamMatchLobbyStatus.Conflict, moved.Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Expired,
            fixture.Rooms.GetLifecycleStateForAudit(matchId));
        var active = await fixture.Registry.FindActiveAsync(
            LobbyInvitationMode.TeamMatch,
            matchId);
        Assert.NotNull(active);
        var resolution = await fixture.Registry.ResolveByCodeAsync(
            created.Invitation!.Code);
        Assert.Equal(LobbyInvitationResolveStatus.AdmissionClosed, resolution.Status);
    }

    [Fact]
    public async Task DeadlineElapsedDuringAllocationDoesNotPublish()
    {
        var fixture = new Fixture(66);
        fixture.Random.OnNext = () => fixture.Advance(TimeSpan.FromHours(24));

        var created = await fixture.Creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());

        Assert.Equal(TeamMatchCreationStatus.AllocationFailed, created.Status);
        Assert.Equal(
            LobbyInvitationIssueStatus.AdmissionClosed,
            created.Invitation!.Status);
        Assert.Equal(0, fixture.Rooms.CountRegistryManagedRoomsForAudit());
        Assert.Equal(0, fixture.Rooms.CountStagedCreationsForAudit());
    }

    [Fact]
    public async Task RegistryManagedRoomRejectsLegacyInvitationAndStartPaths()
    {
        var fixture = new Fixture(77);
        var created = await fixture.Creation.CreateAsync(
            "host",
            new CreateTeamMatchRequest());
        var matchId = created.Lobby!.MatchId;
        var pin = created.Invitation!.Code!;
        var token = created.Invitation.LinkToken!;

        var pinJoin = fixture.Rooms.Join(
            matchId,
            "guest",
            new JoinTeamMatchRequest(pin, 1, PlayerPosition.East));
        Assert.Equal(TeamMatchLobbyStatus.Conflict, pinJoin.Status);
        var tokenJoin = fixture.Rooms.Join(
            matchId,
            "guest",
            new JoinTeamMatchRequest(token, 1, PlayerPosition.East));
        Assert.Equal(TeamMatchLobbyStatus.Conflict, tokenJoin.Status);
        var rotated = fixture.Rooms.RotateInvite(matchId, "host");
        Assert.Equal(TeamMatchLobbyStatus.Conflict, rotated.Status);
        var started = fixture.Rooms.Start(matchId, "host");
        Assert.Equal(TeamMatchLobbyStatus.Conflict, started.Status);
        var reserved = fixture.Rooms.Reserve(
            matchId,
            "host",
            new ReserveTeamMatchSeatRequest(
                2,
                PlayerPosition.East,
                "reserved"));
        Assert.Equal(TeamMatchLobbyStatus.Success, reserved.Status);
        Assert.Single(
            fixture.Rooms.ListInvitations("reserved").Invitations!);
        var accepted = fixture.Rooms.AcceptReplacement(
            matchId,
            "reserved",
            "legacy-token");
        Assert.Equal(TeamMatchLobbyStatus.Conflict, accepted.Status);

        var legacy = fixture.Rooms.Create(
            "legacy-host",
            new CreateTeamMatchRequest());
        var legacyJoin = fixture.Rooms.Join(
            legacy.Lobby!.MatchId,
            "legacy-guest",
            new JoinTeamMatchRequest(
                legacy.InvitationCode,
                1,
                PlayerPosition.East));
        Assert.Equal(TeamMatchLobbyStatus.Success, legacyJoin.Status);
    }

    private sealed class Fixture
    {
        private readonly Clock clock = new();

        public Fixture(
            int[] codes,
            Action<TeamMatchCreationCandidate>? beforePublication = null)
        {
            var key = new byte[32];
            key.AsSpan().Fill(7);
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(key),
                    },
                    MaxAllocationAttempts = 1,
                });
            this.Random = new SequenceRandom(codes);
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                () => this.Now,
                this.Random);
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4),
                timeProvider: this.clock,
                beforeRegistryPublication: beforePublication);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
        }

        public Fixture(int code, Action<TeamMatchCreationCandidate>? beforePublication = null)
            : this(new[] { code }, beforePublication)
        {
        }

        public Fixture(
            int first,
            int second,
            Action<TeamMatchCreationCandidate>? beforePublication = null)
            : this(new[] { first, second }, beforePublication)
        {
        }

        public DateTimeOffset Now => this.clock.GetUtcNow();

        public SequenceRandom Random { get; }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public void Advance(TimeSpan duration) => this.clock.Advance(duration);
    }

    private sealed class SequenceRandom(IEnumerable<int> codes) : ILobbyInvitationRandom
    {
        private readonly Queue<int> codes = new(codes);
        private int sequence;

        public Action? OnNext { get; set; }

        public int NextInt32(int exclusiveMax)
        {
            this.OnNext?.Invoke();
            var value = this.codes.Dequeue();
            Assert.InRange(value, 0, exclusiveMax - 1);
            return value;
        }

        public void Fill(Span<byte> buffer)
        {
            buffer.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(
                buffer,
                Interlocked.Increment(ref this.sequence));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks = new DateTimeOffset(
            2026,
            12,
            1,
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

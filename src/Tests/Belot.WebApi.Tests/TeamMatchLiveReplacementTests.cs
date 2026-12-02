namespace Belot.WebApi.Tests;

using System.Buffers.Binary;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchLiveReplacementTests
{
    [Fact]
    public async Task VacantAndBotSeatsTransferFixedRemainingHandAtomically()
    {
        var fixture = new Fixture(101);
        var started = await fixture.StartAsync("host");
        var matchId = started.MatchId;
        Assert.Equal(
            TeamMatchInvitationAdmissionStatus.Success,
            (await fixture.Admission.AdmitAsync(
                "old-player",
                started.Code,
                isCode: true,
                1,
                PlayerPosition.East)).Status);
        fixture.StartBuiltLobby();

        var before = fixture.Rooms.GetPrivateGame(
            matchId,
            "old-player").Game!;
        var kicked = fixture.Rooms.KickRegistryManagedLive(
            matchId,
            "host",
            new KickTeamMatchPlayerRequest(
                1,
                PlayerPosition.East));
        Assert.Equal(TeamMatchLobbyStatus.Success, kicked.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            fixture.Rooms.GetPrivateGame(
                matchId,
                "old-player").Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            fixture.Rooms.SubmitHumanAction(
                matchId,
                "old-player",
                new TeamMatchHumanActionRequest(
                    before.Revision,
                    "former",
                    new GameActionRequest { Bid = "Pass" })).Status);

        var invite = fixture.Rooms.InviteRegistryManagedLiveReplacement(
            matchId,
            "host",
            new InviteTeamMatchReplacementRequest(
                1,
                PlayerPosition.East,
                "replacement"));
        Assert.Equal(TeamMatchLobbyStatus.Success, invite.Status);
        var accepted = await fixture.Named.AcceptAsync(
            matchId,
            "replacement",
            invite.Invitation!.InvitationId);
        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        var replacementView = fixture.Rooms.GetPrivateGame(
            matchId,
            "replacement").Game!;
        Assert.Equal(before.State.Hand, replacementView.State.Hand);
        Assert.Equal(
            before.State.CardCounts,
            replacementView.State.CardCounts);

        var botSeat = fixture.Rooms.Get(
                matchId,
                "host").Lobby!.Seats
            .Single(seat =>
                seat.Table == 2
                && seat.Seat == PlayerPosition.South);
        Assert.NotNull(botSeat.BotProfileId);
        var botBefore = fixture.Rooms.GetCoordinatorForAudit(matchId)!
            .GetSeatView(2, PlayerPosition.South);
        var botInvite = fixture.Rooms.InviteRegistryManagedLiveReplacement(
            matchId,
            "host",
            new InviteTeamMatchReplacementRequest(
                2,
                PlayerPosition.South,
                "bot-replacement"));
        Assert.Equal(TeamMatchLobbyStatus.Success, botInvite.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            fixture.Rooms.ResumeAssignedBots(
                matchId,
                "host",
                2).Status);
        var lease = Assert.IsType<TeamMatchBotDecisionLease>(
            fixture.Rooms.TryAcquireBotDecision());
        var botAccepted = await fixture.Named.AcceptAsync(
            matchId,
            "bot-replacement",
            botInvite.Invitation!.InvitationId);
        Assert.Equal(TeamMatchLobbyStatus.Success, botAccepted.Status);
        Assert.Equal(
            botBefore.Hand
                .Select(card => $"{card.Suit}{card.Type}")
                .ToArray(),
            fixture.Rooms.GetPrivateGame(
                matchId,
                "bot-replacement").Game!.State.Hand
                .Select(card => $"{card.Suit}{card.Type}")
                .ToArray());
        Assert.Equal(
            TeamMatchBotCommitResult.Stale,
            fixture.Rooms.TryCommitBotDecision(
                lease,
                lease.Player.Decide(lease.View)));
    }

    [Fact]
    public async Task WrongStaleRepeatedAndLifecycleInvitationsAreRejected()
    {
        var fixture = new Fixture(201);
        var started = await fixture.StartAsync("host");
        fixture.StartBuiltLobby();
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            fixture.Rooms.InviteReplacement(
                started.MatchId,
                "host",
                new InviteTeamMatchReplacementRequest(
                    2,
                    PlayerPosition.East,
                    "legacy-http")).Status);

        var invite = fixture.Rooms.InviteRegistryManagedLiveReplacement(
            started.MatchId,
            "host",
            new InviteTeamMatchReplacementRequest(
                2,
                PlayerPosition.East,
                "invited"));
        Assert.Equal(TeamMatchLobbyStatus.Success, invite.Status);
        Assert.Empty(fixture.Rooms.ListLegacyInvitations(
            "invited").Invitations!);
        Assert.Single(fixture.Rooms.ListInvitations(
            "invited").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await fixture.Named.AcceptAsync(
                started.MatchId,
                "outsider",
                invite.Invitation!.InvitationId)).Status);
        fixture.Rooms.InviteRegistryManagedLiveReplacement(
            started.MatchId,
            "host",
            new InviteTeamMatchReplacementRequest(
                2,
                PlayerPosition.East,
                "newer"));
        Assert.Equal(
            TeamMatchLobbyStatus.Forbidden,
            (await fixture.Named.AcceptAsync(
                started.MatchId,
                "invited",
                invite.Invitation.InvitationId)).Status);
        var newer = Assert.Single(
            fixture.Rooms.ListInvitations("newer").Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await fixture.Named.AcceptAsync(
                started.MatchId,
                "newer",
                newer.InvitationId)).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            (await fixture.Named.AcceptAsync(
                started.MatchId,
                "newer",
                newer.InvitationId)).Status);

        var waitingFixture = new Fixture(202);
        var waiting = await waitingFixture.CreateAsync("waiting-host");
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            waitingFixture.Rooms.InviteRegistryManagedLiveReplacement(
                waiting.Lobby!.MatchId,
                "waiting-host",
                new InviteTeamMatchReplacementRequest(
                    1,
                    PlayerPosition.North,
                    "too-early")).Status);
    }

    [Fact]
    public async Task LiveReplacementAfterInvitationClosureDoesNotUseOrdinaryDeadline()
    {
        var fixture = new Fixture(301);
        var started = await fixture.StartAsync("host");
        fixture.StartBuiltLobby();
        await fixture.Registry.CloseAdmissionAsync(
            LobbyInvitationMode.TeamMatch,
            started.MatchId);
        fixture.Advance(TeamMatchLobbyService.WaitingLifetime);

        var invite = fixture.Rooms.InviteRegistryManagedLiveReplacement(
            started.MatchId,
            "host",
            new InviteTeamMatchReplacementRequest(
                2,
                PlayerPosition.South,
                "after-close"));
        Assert.Equal(TeamMatchLobbyStatus.Success, invite.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await fixture.Named.AcceptAsync(
                started.MatchId,
                "after-close",
                invite.Invitation!.InvitationId)).Status);
    }

    [Fact]
    public async Task CompletedMatchRejectsLiveReplacement()
    {
        var fixture = new Fixture(302);
        var started = await fixture.StartAsync("host");
        fixture.StartBuiltLobby();

        fixture.FinishMatch();

        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            fixture.Rooms.InviteRegistryManagedLiveReplacement(
                started.MatchId,
                "host",
                new InviteTeamMatchReplacementRequest(
                    2,
                    PlayerPosition.South,
                    "after-complete")).Status);
    }

    private static GameActionRequest BuildAction(GameStateDto state) =>
        state.Decision switch
        {
            "Bid" => new GameActionRequest { Bid = state.AvailableBids[0] },
            "Announce" => new GameActionRequest
            {
                Announces = Array.Empty<AnnounceRequest>(),
            },
            "PlayCard" => new GameActionRequest
            {
                Card = state.PlayableCards[0],
            },
            _ => throw new InvalidOperationException(),
        };

    private sealed class Fixture
    {
        private readonly Clock clock = new();
        private string? matchId;
        private string? host;

        public Fixture(int code)
        {
            var settings = LobbyInvitationSettings.Create(
                new LobbyInvitationOptions
                {
                    CurrentKeyId = "test",
                    Keys = new Dictionary<string, string>
                    {
                        ["test"] = Convert.ToBase64String(
                            Enumerable.Repeat((byte)11, 32).ToArray()),
                    },
                    MaxAllocationAttempts = 1,
                });
            this.Registry = new InMemoryLobbyInvitationRegistry(
                settings,
                this.clock.GetUtcNow,
                new SequenceRandom(code));
            this.Rooms = new TeamMatchLobbyService(
                null,
                (_, _) => new TeamMatchCoreCoordinator(4, 10),
                timeProvider: this.clock);
            this.Creation = new TeamMatchCoordinatedCreationService(
                this.Registry,
                this.Rooms);
            this.Admission = new TeamMatchCoordinatedAdmissionService(
                this.Registry,
                this.Rooms);
            this.Named = new TeamMatchCoordinatedNamedInvitationService(
                this.Registry,
                this.Rooms);
        }

        public InMemoryLobbyInvitationRegistry Registry { get; }

        public TeamMatchLobbyService Rooms { get; }

        public TeamMatchCoordinatedCreationService Creation { get; }

        public TeamMatchCoordinatedAdmissionService Admission { get; }

        public TeamMatchCoordinatedNamedInvitationService Named { get; }

        public async Task<(string MatchId, string Code)> StartAsync(
            string host)
        {
            var created = await this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());
            var lobby = created.Lobby!;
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
                    if (table == 1
                        && seat is PlayerPosition.South or PlayerPosition.East)
                    {
                        continue;
                    }

                    Assert.Equal(
                        TeamMatchLobbyStatus.Success,
                        this.Rooms.SetBot(
                            lobby.MatchId,
                            host,
                            new SetTeamMatchBotRequest(
                                table,
                                seat,
                                "random")).Status);
                }
            }

            this.matchId = lobby.MatchId;
            this.host = host;
            return (lobby.MatchId, created.Invitation!.Code!);
        }

        public void StartBuiltLobby()
        {
            if (this.matchId is null || this.host is null)
            {
                throw new InvalidOperationException();
            }

            var lobby = this.Rooms.Get(
                this.matchId,
                this.host).Lobby!;
            var openEast = lobby.Seats.Single(seat =>
                seat.Table == 1 && seat.Seat == PlayerPosition.East);
            if (!openEast.IsOccupied)
            {
                Assert.Equal(
                    TeamMatchLobbyStatus.Success,
                    this.Rooms.SetBot(
                        this.matchId,
                        this.host,
                        new SetTeamMatchBotRequest(
                            1,
                            PlayerPosition.East,
                            "random")).Status);
            }

            var begin = this.Rooms.BeginStart(
                this.matchId,
                this.host);
            var lease = Assert.IsType<TeamMatchStartLease>(begin.Lease);
            var game = new TeamMatchCoreCoordinator(4, 10);
            var actions = new TeamMatchSeatActionBoundary(
                game,
                lease.HumanSeats);
            Assert.True(this.Rooms.CompleteStart(lease, game, actions));
        }

        public Task<TeamMatchCreationResult> CreateAsync(string host) =>
            this.Creation.CreateAsync(
                host,
                new CreateTeamMatchRequest());

        public void Advance(TimeSpan duration) =>
            this.clock.Advance(duration);

        public void FinishMatch()
        {
            for (var step = 0; step < 20000; step++)
            {
                var game = this.Rooms.GetCoordinatorForAudit(this.matchId!);
                if (game?.IsFinished == true)
                {
                    this.Rooms.GetLifecycleStateForAudit(this.matchId!);
                    return;
                }

                var bot = this.Rooms.TryAcquireBotDecision();
                if (bot is not null)
                {
                    Assert.Equal(
                        TeamMatchBotCommitResult.Accepted,
                        this.Rooms.TryCommitBotDecision(
                            bot,
                            bot.Player.Decide(bot.View)));
                    continue;
                }

                var snapshot = this.Rooms.GetPrivateGame(
                    this.matchId!,
                    this.host!).Game;
                if (snapshot is not null
                    && !snapshot.State.IsFinished)
                {
                    var submitted = this.Rooms.SubmitHumanAction(
                        this.matchId!,
                        this.host!,
                        new TeamMatchHumanActionRequest(
                            snapshot.Revision,
                            Guid.NewGuid().ToString("N"),
                            BuildAction(snapshot.State)));
                    Assert.Equal(TeamMatchLobbyStatus.Success, submitted.Status);
                    continue;
                }

                Assert.Fail("The match did not have a bot or human action.");
            }

            Assert.Fail("The match did not finish.");
        }
    }

    private sealed class SequenceRandom(int code) : ILobbyInvitationRandom
    {
        private int fill;

        public int NextInt32(int exclusiveMax)
        {
            Assert.InRange(code, 0, exclusiveMax - 1);
            return code;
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
            3,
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

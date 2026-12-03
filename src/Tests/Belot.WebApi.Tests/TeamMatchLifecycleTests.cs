namespace Belot.WebApi.Tests;

using Belot.Engine.Game;
using Belot.Engine.Players;

using Xunit;

public sealed class TeamMatchLifecycleTests
{
    private static readonly (int Table, PlayerPosition Seat)[] AllSeats =
        (from table in new[] { 1, 2 }
         from seat in new[]
         {
             PlayerPosition.South,
             PlayerPosition.East,
             PlayerPosition.North,
             PlayerPosition.West,
         }
         select (table, seat)).ToArray();

    [Fact]
    public void WaitingMutationsExpireAtTheExactDeadline()
    {
        var clock = new Clock();
        var rooms = CreateRooms(clock);
        var host = "host";
        var invited = "invited";
        var created = rooms.CreateV2(host, new CreateTeamMatchRequest());
        var matchId = created.Lobby!.MatchId;
        var reserve = rooms.Reserve(
            matchId,
            host,
            new ReserveTeamMatchSeatRequest(2, PlayerPosition.East, invited));
        Assert.Equal(TeamMatchLobbyStatus.Success, reserve.Status);
        var invitation = Assert.Single(rooms.ListInvitations(invited).Invitations!);

        clock.Advance(TeamMatchLobbyService.WaitingLifetime - TimeSpan.FromTicks(1));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.SetBot(
                matchId,
                host,
                new SetTeamMatchBotRequest(1, PlayerPosition.East, "skilled")).Status);

        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            rooms.Move(
                matchId,
                host,
                new MoveTeamMatchSeatRequest(1, PlayerPosition.North)).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Expired,
            rooms.GetLifecycleStateForAudit(matchId));
        Assert.Empty(rooms.ListInvitations(invited).Invitations!);
        AssertExpired(
            rooms.Join(
                matchId,
                "joiner",
                new JoinTeamMatchRequest(
                    created.InvitationCode, 2, PlayerPosition.North)));
        AssertExpired(
            rooms.SetBot(
                matchId,
                host,
                new SetTeamMatchBotRequest(2, PlayerPosition.North, "skilled")));
        AssertExpired(
            rooms.Reserve(
                matchId,
                host,
                new ReserveTeamMatchSeatRequest(
                    2, PlayerPosition.West, "other")));
        AssertExpired(rooms.RotateInvite(matchId, host));
        AssertExpired(rooms.Start(matchId, host));
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            rooms.AcceptReplacement(matchId, invited, invitation.InvitationId).Status);
    }

    [Fact]
    public async Task ConcurrentStartIsExclusiveAndPublishesNothingDuringInitialization()
    {
        var entered = new ManualResetEventSlim();
        var proceed = new ManualResetEventSlim();
        var creations = 0;
        var rooms = CreateRooms(
            new Clock(),
            (_, _) =>
            {
                Interlocked.Increment(ref creations);
                entered.Set();
                Assert.True(proceed.Wait(TimeSpan.FromSeconds(10)));
                return new TeamMatchCoreCoordinator(4);
            });
        var (matchId, host) = CreateReadyLobby(rooms);
        var automationSignals = 0;
        rooms.AutomationRequested += () => Interlocked.Increment(ref automationSignals);

        var starting = Task.Run(() => rooms.Start(matchId, host));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(
                TeamMatchLobbyLifecycleState.Starting,
                rooms.GetLifecycleStateForAudit(matchId));
            Assert.Null(rooms.GetCoordinatorForAudit(matchId));
            Assert.Null(rooms.TryAcquireBotDecision());
            Assert.Equal(0, Volatile.Read(ref automationSignals));

            var concurrent = rooms.Start(matchId, host);
            Assert.Equal(TeamMatchLobbyStatus.Conflict, concurrent.Status);
            Assert.Equal(
                TeamMatchLobbyStatus.Conflict,
                rooms.SetBot(
                    matchId,
                    host,
                    new SetTeamMatchBotRequest(
                        1, PlayerPosition.East, "expert")).Status);
            Assert.Equal(1, Volatile.Read(ref creations));
        }
        finally
        {
            proceed.Set();
        }

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            (await starting.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Started,
            rooms.GetLifecycleStateForAudit(matchId));
        Assert.NotNull(rooms.GetCoordinatorForAudit(matchId));
        Assert.True(automationSignals > 0);
    }

    [Fact]
    public void FailedInitializationRollsBackToWaitingWithoutAutomation()
    {
        var automationSignals = 0;
        var rooms = CreateRooms(
            new Clock(),
            (_, _) => throw new InvalidOperationException("Initialization failed."));
        rooms.AutomationRequested += () => Interlocked.Increment(ref automationSignals);
        var (matchId, host) = CreateReadyLobby(rooms);

        Assert.Throws<InvalidOperationException>(() => rooms.Start(matchId, host));

        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            rooms.GetLifecycleStateForAudit(matchId));
        Assert.Null(rooms.GetCoordinatorForAudit(matchId));
        Assert.Null(rooms.TryAcquireBotDecision());
        Assert.Equal(0, automationSignals);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.SetBot(
                matchId,
                host,
                new SetTeamMatchBotRequest(
                    1, PlayerPosition.East, "expert")).Status);
    }

    [Fact]
    public void StartCompletionAndRollbackRequireTheOwningAttempt()
    {
        var rooms = CreateRooms(new Clock());
        var (matchId, host) = CreateReadyLobby(rooms);
        var first = Assert.IsType<TeamMatchStartLease>(
            rooms.BeginStart(matchId, host).Lease);
        Assert.True(rooms.RollbackStart(first));
        var second = Assert.IsType<TeamMatchStartLease>(
            rooms.BeginStart(matchId, host).Lease);
        Assert.False(rooms.RollbackStart(first));
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Starting,
            rooms.GetLifecycleStateForAudit(matchId));

        var game = new TeamMatchCoreCoordinator(4);
        var actions = new TeamMatchSeatActionBoundary(
            game,
            second.HumanSeats);
        Assert.False(rooms.CompleteStart(first with
        {
            AttemptId = Guid.NewGuid(),
        }, game, actions));
        Assert.Null(rooms.GetCoordinatorForAudit(matchId));
        Assert.True(rooms.RollbackStart(second));
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            rooms.GetLifecycleStateForAudit(matchId));
    }

    [Fact]
    public void CancellationClosesWaitingAndNamedInvitationAcceptance()
    {
        var rooms = CreateRooms(new Clock());
        var host = "host";
        var invited = "invited";
        var created = rooms.CreateV2(host, new CreateTeamMatchRequest());
        var matchId = created.Lobby!.MatchId;
        rooms.Reserve(
            matchId,
            host,
            new ReserveTeamMatchSeatRequest(1, PlayerPosition.North, invited));
        var invitation = Assert.Single(rooms.ListInvitations(invited).Invitations!);

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.CancelForLifecycle(matchId, host).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Cancelled,
            rooms.GetLifecycleStateForAudit(matchId));
        Assert.Empty(rooms.ListInvitations(invited).Invitations!);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            rooms.AcceptReplacement(
                matchId,
                invited,
                invitation.InvitationId).Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            rooms.Start(matchId, host).Status);
    }

    [Fact]
    public void CompletedGamePublishesTheCompletedLifecycleState()
    {
        var rooms = CreateRooms(new Clock());
        var (matchId, host) = CreateReadyLobby(rooms);
        Assert.Equal(TeamMatchLobbyStatus.Success, rooms.Start(matchId, host).Status);

        for (var step = 0; step < 10_000; step++)
        {
            TeamMatchBotDecisionLease? lease;
            while ((lease = rooms.TryAcquireBotDecision()) != null)
            {
                Assert.Equal(
                    TeamMatchBotCommitResult.Accepted,
                    rooms.TryCommitBotDecision(
                        lease,
                        lease.Player.Decide(lease.View)));
            }

            var snapshot = rooms.GetPrivateGame(matchId, host).Game!;
            if (snapshot.State.IsFinished)
            {
                break;
            }

            var state = snapshot.State;
            var action = state.Decision switch
            {
                "Bid" => new GameActionRequest
                {
                    Bid = state.AvailableBids[0],
                },
                "Announce" => new GameActionRequest
                {
                    Announces = state.AvailableAnnounces
                        .Select(announce => new AnnounceRequest
                        {
                            Type = announce.Type,
                            Card = announce.Card,
                        })
                        .ToArray(),
                },
                "PlayCard" => new GameActionRequest
                {
                    Card = state.PlayableCards[0],
                    Belote = state.BeloteCards.Contains(state.PlayableCards[0]),
                },
                _ => throw new InvalidOperationException(
                    "Unexpected decision: " + state.Decision),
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

        Assert.Equal(
            TeamMatchLobbyLifecycleState.Completed,
            rooms.GetLifecycleStateForAudit(matchId));
    }

    [Fact]
    public void LegacyLobbyKeepsItsNoDeadlineBehavior()
    {
        var clock = new Clock();
        var rooms = CreateRooms(clock);
        var host = "host";
        var invited = "invited";
        var created = rooms.Create(host, new CreateTeamMatchRequest());
        var matchId = created.Lobby!.MatchId;
        rooms.Reserve(
            matchId,
            host,
            new ReserveTeamMatchSeatRequest(2, PlayerPosition.East, invited));
        var invitation = Assert.Single(rooms.ListInvitations(invited).Invitations!);

        clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.AcceptReplacement(
                matchId,
                invited,
                invitation.InvitationId).Status);
        foreach (var (table, seat) in AllSeats)
        {
            if ((table == 1 && seat == PlayerPosition.South)
                || (table == 2 && seat == PlayerPosition.East))
            {
                continue;
            }

            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                rooms.SetBot(
                    matchId,
                    host,
                    new SetTeamMatchBotRequest(table, seat, "skilled")).Status);
        }

        Assert.Equal(TeamMatchLobbyStatus.Success, rooms.Start(matchId, host).Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            rooms.GetLifecycleStateForAudit(matchId));
        Assert.NotNull(rooms.GetCoordinatorForAudit(matchId));
    }

    [Fact]
    public void LegacyAndV2LobbiesCoexistWithIndependentDeadlines()
    {
        var clock = new Clock();
        var rooms = CreateRooms(clock);
        var legacy = rooms.Create("legacy-host", new CreateTeamMatchRequest());
        var v2 = rooms.CreateV2("v2-host", new CreateTeamMatchRequest());
        var legacyId = legacy.Lobby!.MatchId;
        var v2Id = v2.Lobby!.MatchId;

        clock.Advance(TeamMatchLobbyService.WaitingLifetime);

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.RotateInvite(legacyId, "legacy-host").Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Conflict,
            rooms.RotateInvite(v2Id, "v2-host").Status);
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Waiting,
            rooms.GetLifecycleStateForAudit(legacyId));
        Assert.Equal(
            TeamMatchLobbyLifecycleState.Expired,
            rooms.GetLifecycleStateForAudit(v2Id));
    }

    [Fact]
    public void BotSchedulingFailureCannotRollbackPublishedV2Start()
    {
        var rooms = CreateRooms(new Clock());
        var (matchId, host) = CreateReadyLobby(rooms);
        rooms.AutomationRequested += () =>
            throw new InvalidOperationException("Scheduling failed.");

        Assert.Throws<InvalidOperationException>(() => rooms.Start(matchId, host));

        Assert.Equal(
            TeamMatchLobbyLifecycleState.Started,
            rooms.GetLifecycleStateForAudit(matchId));
        Assert.NotNull(rooms.GetCoordinatorForAudit(matchId));
        Assert.False(rooms.RollbackStart(new TeamMatchStartLease(
            matchId,
            host,
            Guid.NewGuid(),
            4,
            true,
            Array.Empty<TeamMatchHumanSeat>())));
    }

    private static TeamMatchLobbyService CreateRooms(
        Clock clock,
        Func<int, bool, TeamMatchCoreCoordinator>? createGame = null) =>
        new(
            null,
            createGame
                ?? ((deals, barometer) =>
                    new TeamMatchCoreCoordinator(
                        deals,
                        10_620,
                        barometerEnabled: barometer)),
            timeProvider: clock);

    private static (string MatchId, string Host) CreateReadyLobby(
        TeamMatchLobbyService rooms)
    {
        var host = "host-" + Guid.NewGuid().ToString("N");
        var created = rooms.CreateV2(
            host,
            new CreateTeamMatchRequest { ScheduledDeals = 4 });
        var matchId = created.Lobby!.MatchId;
        foreach (var (table, seat) in AllSeats.Except(
                     new[] { (1, PlayerPosition.South) }))
        {
            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                rooms.SetBot(
                    matchId,
                    host,
                    new SetTeamMatchBotRequest(table, seat, "skilled")).Status);
        }

        return (matchId, host);
    }

    private static void AssertExpired(TeamMatchLobbyResult result)
    {
        Assert.Equal(TeamMatchLobbyStatus.Conflict, result.Status);
        Assert.Contains("expired", result.Error, StringComparison.OrdinalIgnoreCase);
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

namespace Belot.WebApi.Tests;

using Belot.Engine;
using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

public sealed class TeamMatchBotAutomationTests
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
    public async Task IdleWakeWaitsAreCanceledObservedAndResponsive()
    {
        var service = new TeamMatchBotAutomationService(
            CreateRooms(),
            Options.Create(new TeamMatchAutomationOptions
            {
                IdleScanMilliseconds = 10,
            }),
            NullLogger<TeamMatchBotAutomationService>.Instance);

        for (var scan = 0; scan < 25; scan++)
        {
            await service.WaitForWakeupAsync(CancellationToken.None);
            Assert.Equal(0, service.PendingWakeupWaits);
        }

        var wakeWait = service.WaitForWakeupAsync(CancellationToken.None);
        service.Signal();
        await wakeWait.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, service.PendingWakeupWaits);

        using var shutdown = new CancellationTokenSource();
        var shutdownWait = service.WaitForWakeupAsync(shutdown.Token);
        shutdown.Cancel();
        await shutdownWait.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, service.PendingWakeupWaits);
    }

    [Fact]
    public void CancelledAndStaleBotLeasesDoNotCommitAnAction()
    {
        var rooms = CreateRooms();
        var (matchId, host) = StartOneHumanMatch(rooms);
        var lease = Assert.IsType<TeamMatchBotDecisionLease>(
            rooms.TryAcquireBotDecision());
        var game = rooms.GetCoordinatorForAudit(matchId)!;
        var action = lease.Player.Decide(lease.View);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal(
            TeamMatchBotCommitResult.Cancelled,
            rooms.TryCommitBotDecision(lease, action, cancellation.Token));
        Assert.Empty(game.GetSeatView(2, PlayerPosition.South).Bids);

        var retry = Assert.IsType<TeamMatchBotDecisionLease>(
            rooms.TryAcquireBotDecision());
        Assert.Equal(
            TeamMatchBotCommitResult.Accepted,
            rooms.TryCommitBotDecision(retry, retry.Player.Decide(retry.View)));
        Assert.Equal(
            TeamMatchBotCommitResult.Stale,
            rooms.TryCommitBotDecision(lease, action));
        Assert.Single(game.GetSeatView(2, PlayerPosition.South).Bids);

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.ResumeAssignedBots(matchId, host, 2).Status);
    }

    [Fact]
    public void ConcurrentCaptureProducesOnlyOneInFlightDecisionPerTable()
    {
        var rooms = CreateRooms();
        StartOneHumanMatch(rooms);

        var leases = Enumerable.Range(0, 16)
            .AsParallel()
            .Select(_ => rooms.TryAcquireBotDecision())
            .ToArray();

        Assert.Single(leases.Where(lease => lease != null));
    }

    [Fact]
    public void HumanReplacementInvalidatesTheCapturedBotDecision()
    {
        var rooms = CreateRooms();
        var (matchId, host) = StartOneHumanMatch(rooms);
        var lease = Assert.IsType<TeamMatchBotDecisionLease>(
            rooms.TryAcquireBotDecision());
        var action = lease.Player.Decide(lease.View);
        var replacement = Guid.NewGuid().ToString();

        var invited = rooms.InviteReplacement(
            matchId,
            host,
            new InviteTeamMatchReplacementRequest(2, PlayerPosition.South, replacement));
        Assert.Equal(TeamMatchLobbyStatus.Success, invited.Status);
        var accepted = rooms.AcceptReplacement(
            matchId,
            replacement,
            invited.Invitation!.InvitationId);
        Assert.Equal(TeamMatchLobbyStatus.Success, accepted.Status);
        Assert.Equal(
            TeamMatchBotCommitResult.Stale,
            rooms.TryCommitBotDecision(lease, action));
        Assert.Empty(
            rooms.GetCoordinatorForAudit(matchId)!
                .GetSeatView(2, PlayerPosition.South)
                .Bids);
        Assert.NotNull(
            rooms.GetPrivateGame(matchId, replacement).Game);
    }

    [Fact]
    public void FailingLeaseFromReplacedBotCannotPoisonReplacement()
    {
        var failing = new FailingPlayer();
        var rooms = CreateRooms(profile =>
            profile == "skilled"
                ? failing
                : BotProfiles.Create(profile));
        var (matchId, host) = StartOneHumanMatch(rooms);
        var oldLease = Assert.IsType<TeamMatchBotDecisionLease>(
            rooms.TryAcquireBotDecision());
        Assert.Throws<InvalidOperationException>(
            () => oldLease.Player.Decide(oldLease.View));

        var replacement = rooms.AssignReplacementBot(
            matchId,
            host,
            new AssignTeamMatchReplacementBotRequest(
                oldLease.Table,
                oldLease.Seat,
                "random"));
        Assert.Equal(TeamMatchLobbyStatus.Success, replacement.Status);

        rooms.FailBotDecision(
            oldLease,
            maximumRetries: 0,
            retryDelayMilliseconds: 10);

        var newLease = Assert.IsType<TeamMatchBotDecisionLease>(
            rooms.TryAcquireBotDecision());
        Assert.NotEqual(oldLease.LeaseId, newLease.LeaseId);
        Assert.Equal(oldLease.SeatVersion + 1, newLease.SeatVersion);
        Assert.Equal("random", newLease.BotProfileId);
        Assert.Equal(
            TeamMatchBotCommitResult.Accepted,
            rooms.TryCommitBotDecision(
                newLease,
                newLease.Player.Decide(newLease.View)));
        Assert.Single(
            rooms.GetCoordinatorForAudit(matchId)!
                .GetSeatView(newLease.Table, PlayerPosition.South)
                .Bids);
    }

    [Fact]
    public async Task RepeatedBotFailuresBackOffThenRequireExplicitResume()
    {
        var rooms = CreateRooms(_ => new FailingPlayer());
        var (matchId, host) = StartOneHumanMatch(rooms);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var lease = Assert.IsType<TeamMatchBotDecisionLease>(
                rooms.TryAcquireBotDecision());
            Assert.Throws<InvalidOperationException>(
                () => lease.Player.Decide(lease.View));
            rooms.FailBotDecision(lease, maximumRetries: 2, retryDelayMilliseconds: 10);
            if (attempt < 2)
            {
                await Task.Delay(50);
            }
        }

        Assert.Null(rooms.TryAcquireBotDecision());
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.ResumeAssignedBots(matchId, host, 2).Status);
        Assert.NotNull(rooms.TryAcquireBotDecision());
    }

    [Fact]
    public void ActiveMatchCapacityRejectsAnotherAutonomousStart()
    {
        var rooms = CreateRooms(maximumActiveMatches: 1);
        var first = StartOneHumanMatch(rooms);
        var secondHost = Guid.NewGuid().ToString();
        var second = rooms.Create(
            secondHost,
            new CreateTeamMatchRequest { ScheduledDeals = 4 });
        Assert.Equal(TeamMatchLobbyStatus.Success, second.Status);
        foreach (var seat in AllSeats.Except(
                     new[] { (1, PlayerPosition.South) }))
        {
            var assigned = rooms.SetBot(
                second.Lobby!.MatchId,
                secondHost,
                new SetTeamMatchBotRequest(
                    seat.Item1,
                    seat.Item2,
                    "skilled"));
            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                assigned.Status);
        }

        var started = rooms.Start(second.Lobby!.MatchId, secondHost);
        Assert.Equal(TeamMatchLobbyStatus.Conflict, started.Status);
        Assert.Contains(
            "capacity",
            started.Error,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(rooms.GetCoordinatorForAudit(first.MatchId));
    }

    [Fact]
    public void KickPauseAssignmentAndResumeCannotUseTheRevokedLease()
    {
        var rooms = CreateRooms();
        var (matchId, host) = StartOneHumanMatch(rooms);
        var invitee = Guid.NewGuid().ToString();
        var lease = Assert.IsType<TeamMatchBotDecisionLease>(
            rooms.TryAcquireBotDecision());
        var action = lease.Player.Decide(lease.View);

        var invitation = rooms.InviteReplacement(
            matchId,
            host,
            new InviteTeamMatchReplacementRequest(2, PlayerPosition.South, invitee));
        rooms.AcceptReplacement(
            matchId,
            invitee,
            invitation.Invitation!.InvitationId);
        var kicked = rooms.Kick(
            matchId,
            host,
            new KickTeamMatchPlayerRequest(2, PlayerPosition.South));
        Assert.Equal(TeamMatchLobbyStatus.Success, kicked.Status);
        Assert.Equal(
            TeamMatchBotCommitResult.Stale,
            rooms.TryCommitBotDecision(lease, action));
        var assigned = rooms.AssignReplacementBot(
            matchId,
            host,
            new AssignTeamMatchReplacementBotRequest(
                2,
                PlayerPosition.South,
                "skilled"));
        Assert.Equal(TeamMatchLobbyStatus.Success, assigned.Status);
        Assert.NotNull(rooms.TryAcquireBotDecision());
    }

    [Fact]
    public void HumanIsAskedForForcedCardsUntilTheFinalCardWhileBotsKeepPlaying()
    {
        var rooms = CreateRooms();
        var (matchId, host) = StartOneHumanMatch(rooms);
        var forcedStops = 0;
        var humanCardDecisions = 0;
        TeamMatchGameSnapshotDto game;
        for (var step = 0; ; step++)
        {
            Assert.True(step < 4000, "The match did not finish.");
            DriveBots(rooms);
            game = rooms.GetPrivateGame(matchId, host).Game!;
            if (game.State.IsFinished)
            {
                break;
            }

            Assert.Equal("South", game.State.ToMove);
            if (game.State.Decision == "PlayCard")
            {
                humanCardDecisions++;
                Assert.True(game.State.Hand.Count > 1, "A human's last card must be played automatically.");
                forcedStops += game.State.PlayableCards.Count == 1 ? 1 : 0;
            }

            SubmitFirstAvailableAction(rooms, matchId, host, game);
        }

        Assert.True(forcedStops > 0, "No forced-card human decision was observed.");
        Assert.Equal(4 * 7, humanCardDecisions);
    }

    [Fact]
    public void ReplacementHumanWaitsOnAForcedCardAndALaterBotPlaysIt()
    {
        var rooms = CreateRooms();
        var (matchId, host) = StartOneHumanMatch(rooms);
        var replacement = Guid.NewGuid().ToString();
        var invited = rooms.InviteReplacement(
            matchId,
            host,
            new InviteTeamMatchReplacementRequest(2, PlayerPosition.South, replacement));
        Assert.Equal(TeamMatchLobbyStatus.Success, invited.Status);
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.AcceptReplacement(matchId, replacement, invited.Invitation!.InvitationId).Status);

        var found = false;
        for (var step = 0; step < 4000 && !found; step++)
        {
            DriveBots(rooms);
            var acted = false;
            var hostGame = rooms.GetPrivateGame(matchId, host).Game!;
            if (!hostGame.State.IsFinished && hostGame.State.ToMove == "South")
            {
                SubmitFirstAvailableAction(rooms, matchId, host, hostGame);
                acted = true;
            }

            var replacementGame = rooms.GetPrivateGame(matchId, replacement).Game!;
            if (replacementGame.State.IsFinished || replacementGame.State.ToMove != "South")
            {
                Assert.True(acted, "Neither human is to move.");
                continue;
            }

            if (replacementGame.State.Decision == "PlayCard"
                && replacementGame.State.PlayableCards.Count == 1)
            {
                Assert.True(replacementGame.State.Hand.Count > 1);
                found = true;
            }
            else
            {
                SubmitFirstAvailableAction(rooms, matchId, replacement, replacementGame);
            }
        }

        Assert.True(found, "The replacement human never faced a forced card.");
        Assert.Null(DriveBots(rooms, lease => lease.Table == 2));

        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.Kick(matchId, host, new KickTeamMatchPlayerRequest(2, PlayerPosition.South)).Status);
        Assert.Null(DriveBots(rooms, lease => lease.Table == 2));
        Assert.Equal(
            TeamMatchLobbyStatus.Success,
            rooms.AssignReplacementBot(
                matchId,
                host,
                new AssignTeamMatchReplacementBotRequest(2, PlayerPosition.South, "skilled")).Status);

        var botLease = DriveBots(
            rooms,
            lease => lease.Table == 2 && lease.Seat == PlayerPosition.South);
        Assert.NotNull(botLease);
        Assert.Equal(BelotDecision.PlayCard, botLease!.Decision);
        Assert.Single(botLease.View.PlayableCards);
        Assert.Equal(
            TeamMatchBotCommitResult.Accepted,
            rooms.TryCommitBotDecision(botLease, botLease.Player.Decide(botLease.View)));
    }

    // Commits every pending bot decision; returns the first lease that satisfies stop, uncommitted.
    private static TeamMatchBotDecisionLease? DriveBots(
        TeamMatchLobbyService rooms,
        Func<TeamMatchBotDecisionLease, bool>? stop = null)
    {
        for (var step = 0; step < 20_000; step++)
        {
            var lease = rooms.TryAcquireBotDecision();
            if (lease == null)
            {
                return null;
            }

            if (stop != null && stop(lease))
            {
                return lease;
            }

            Assert.Equal(
                TeamMatchBotCommitResult.Accepted,
                rooms.TryCommitBotDecision(lease, lease.Player.Decide(lease.View)));
        }

        throw new InvalidOperationException("Bots did not settle.");
    }

    private static void SubmitFirstAvailableAction(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        TeamMatchGameSnapshotDto game)
    {
        var state = game.State;
        var action = state.Decision switch
        {
            "Bid" => new GameActionRequest { Bid = state.AvailableBids[0] },
            "Announce" => new GameActionRequest
            {
                Announces = state.AvailableAnnounces
                    .Select(announce => new AnnounceRequest { Type = announce.Type, Card = announce.Card })
                    .ToArray(),
            },
            "PlayCard" => new GameActionRequest
            {
                Card = state.PlayableCards[0],
                Belote = state.BeloteCards.Contains(state.PlayableCards[0]),
            },
            _ => throw new InvalidOperationException($"Unexpected decision: {state.Decision}."),
        };
        var submitted = rooms.SubmitHumanAction(
            matchId,
            userId,
            new TeamMatchHumanActionRequest(game.Revision, Guid.NewGuid().ToString("N"), action));
        Assert.Equal(TeamMatchLobbyStatus.Success, submitted.Status);
    }

    private static TeamMatchLobbyService CreateRooms(
        Func<string, IPlayer>? createBot = null,
        int maximumActiveMatches = 20)
    {
        var settings = new Dictionary<string, string?>
        {
            ["TeamMatch:Automation:MaximumActiveMatches"] =
                maximumActiveMatches.ToString(),
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        return new TeamMatchLobbyService(
            configuration,
            (scheduledDeals, barometerEnabled) =>
                new TeamMatchCoreCoordinator(
                    scheduledDeals,
                    10_620,
                    barometerEnabled: barometerEnabled),
            createBot);
    }

    private static (string MatchId, string Host) StartOneHumanMatch(
        TeamMatchLobbyService rooms)
    {
        var host = Guid.NewGuid().ToString();
        var created = rooms.Create(
            host,
            new CreateTeamMatchRequest { ScheduledDeals = 4 });
        Assert.Equal(TeamMatchLobbyStatus.Success, created.Status);
        foreach (var (table, seat) in AllSeats.Except(
                     new[] { (1, PlayerPosition.South) }))
        {
            var assigned = rooms.SetBot(
                created.Lobby!.MatchId,
                host,
                new SetTeamMatchBotRequest(table, seat, "skilled"));
            Assert.Equal(
                TeamMatchLobbyStatus.Success,
                assigned.Status);
        }

        var started = rooms.Start(created.Lobby!.MatchId, host);
        Assert.Equal(TeamMatchLobbyStatus.Success, started.Status);
        return (created.Lobby.MatchId, host);
    }

    private sealed class FailingPlayer : IPlayer
    {
        public BidType GetBid(PlayerGetBidContext context) =>
            throw new InvalidOperationException("Simulated bot failure.");

        public IList<Announce> GetAnnounces(PlayerGetAnnouncesContext context) =>
            throw new InvalidOperationException("Simulated bot failure.");

        public PlayCardAction PlayCard(PlayerPlayCardContext context) =>
            throw new InvalidOperationException("Simulated bot failure.");

        public void EndOfTrick(IEnumerable<PlayCardAction> trickActions)
        {
        }

        public void EndOfRound(RoundResult roundResult)
        {
        }

        public void EndOfGame(GameResult gameResult)
        {
        }
    }
}

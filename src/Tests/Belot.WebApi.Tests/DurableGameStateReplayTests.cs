namespace Belot.WebApi.Tests;

using System.Text.Json;

using Belot.Engine.Cards;
using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

using Xunit;

public sealed class DurableGameStateReplayTests
{
    private static readonly PlayerPosition AllSeats =
        PlayerPosition.South | PlayerPosition.East | PlayerPosition.North | PlayerPosition.West;

    [Fact]
    public void OrdinaryTranscriptRoundTripsExactHandsActionsScoresAndCompletedDeals()
    {
        var boards = new[]
        {
            DeclarationBoard(),
            Card.AllCards.Reverse().ToArray(),
        };
        var original = new BelotMatch(new BelotMatchOptions
        {
            FirstToPlay = PlayerPosition.South,
            HumanSeats = AllSeats,
            DealOrderProvider = deal => boards[deal - 1],
        });
        original.Start();
        var actions = new List<DurableGameActionDto>();
        var decisionsInNextDeal = 0;
        while (original.RoundsPlayed == 0 || decisionsInNextDeal < 7)
        {
            var action = NextAction(original);
            actions.Add(DurableGameStateReplay.CreateAction(
                actions.Count + 1,
                1,
                actions.Count + 1,
                original.ToMove,
                action));
            Assert.Equal(BelotActResult.Ok, original.Act(original.ToMove, action));
            if (original.RoundsPlayed > 0)
            {
                decisionsInNextDeal++;
            }
        }

        Assert.Contains(actions, action =>
            action.Kind == DurableGameActionKind.Announce
            && action.Announcements is { Count: > 0 });

        var transcript = new DurableMultiplayerTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            AllSeats,
            false,
            boards.Select((board, index) =>
                DurableGameStateReplay.CreateDeal(index + 1, board)).ToArray(),
            actions);
        var json = DurableGameStateReplay.Serialize(transcript);
        var decoded = DurableGameStateReplay.DeserializeMultiplayer(json);
        Assert.Equal(json, DurableGameStateReplay.Serialize(decoded));

        var replayed = DurableGameStateReplay.Replay(decoded);
        AssertEquivalent(original, replayed);
        Assert.Single(replayed.GetView(PlayerPosition.South).PreviousRounds);
        Assert.Equal(
            original.SouthNorthPoints,
            replayed.SouthNorthPoints);
        Assert.Equal(
            original.EastWestPoints,
            replayed.EastWestPoints);

        original.Stop();
        replayed.Stop();
        var originalRecord = original.GetRecord();
        var replayedRecord = replayed.GetRecord();
        Assert.Equal(boards[0], originalRecord.Rounds[0].Deal);
        Assert.Equal(originalRecord.Rounds[0].Deal, replayedRecord.Rounds[0].Deal);
        Assert.Equal(originalRecord.Rounds[0].Contract.Type, replayedRecord.Rounds[0].Contract.Type);
        Assert.Equal(
            JsonSerializer.Serialize(originalRecord.Rounds[0].Result),
            JsonSerializer.Serialize(replayedRecord.Rounds[0].Result));
        Assert.Equal(
            JsonSerializer.Serialize(originalRecord.Rounds[0].Announces),
            JsonSerializer.Serialize(replayedRecord.Rounds[0].Announces));
    }

    [Fact]
    public void TeamMatchTranscriptPreservesIndependentProgressAndSharedCompletion()
    {
        var boards = CreateExplicitBoards(4);
        var original = new TeamMatchCoreCoordinator(
            4,
            boards,
            PlayerPosition.West,
            barometerEnabled: true);
        var actions = new List<DurableGameActionDto>();
        long[] revisions = { 0, 0 };

        for (var deal = 1; deal <= 4; deal++)
        {
            RecordPassedDeal(original, 1, actions, revisions);
        }

        Assert.Equal(4, original.GetRoundsPlayed(1));
        Assert.Equal(0, original.GetRoundsPlayed(2));
        Assert.True(original.IsAwaitingSharedBoundary(1));
        Assert.False(original.IsFinished);

        var partial = CreateTeamTranscript(boards, actions);
        var partialReplay = DurableGameStateReplay.Replay(partial);
        AssertEquivalent(original, partialReplay);
        Assert.Equal(4, partialReplay.GetRoundsPlayed(1));
        Assert.Equal(0, partialReplay.GetRoundsPlayed(2));

        for (var deal = 1; deal <= 4; deal++)
        {
            RecordPassedDeal(original, 2, actions, revisions);
        }

        Assert.True(original.IsFinished);
        Assert.False(original.IsAwaitingSharedBoundary(1));
        Assert.False(original.IsAwaitingSharedBoundary(2));
        var complete = CreateTeamTranscript(boards, actions);
        var json = DurableGameStateReplay.Serialize(complete);
        var replayed = DurableGameStateReplay.Replay(
            DurableGameStateReplay.DeserializeTeamMatch(json));
        AssertEquivalent(original, replayed);
        Assert.Equal(
            JsonSerializer.Serialize(original.GetComparedResults()),
            JsonSerializer.Serialize(replayed.GetComparedResults()));
        Assert.Equal(
            JsonSerializer.Serialize(original.GetRoundsForAudit(1)),
            JsonSerializer.Serialize(replayed.GetRoundsForAudit(1)));
        Assert.Equal(
            JsonSerializer.Serialize(original.GetRoundsForAudit(2)),
            JsonSerializer.Serialize(replayed.GetRoundsForAudit(2)));
        Assert.Equal(4, replayed.GetSeatView(2, PlayerPosition.South).PreviousRounds
            .Count(summary => summary.Contract.Type == BidType.Pass));
        Assert.All(replayed.GetRoundsForAudit(1), round =>
        {
            Assert.Equal(4, round.Bids.Count);
            Assert.Empty(round.Tricks);
            Assert.Equal(BidType.Pass, round.Contract.Type);
        });
    }

    [Fact]
    public void TeamMatchTranscriptReplaysSharedHangingExtensionInActionOrder()
    {
        TeamMatchCoreCoordinator? original = null;
        List<DurableGameActionDto>? actions = null;
        long[]? revisions = null;
        for (var seed = 0; seed < 1200; seed++)
        {
            var candidate = new TeamMatchCoreCoordinator(4, seed);
            var candidateActions = new List<DurableGameActionDto>();
            var candidateRevisions = new long[2];
            for (var deal = 1; deal <= 3; deal++)
            {
                RecordPassedDeal(candidate, 1, candidateActions, candidateRevisions);
                RecordPassedDeal(candidate, 2, candidateActions, candidateRevisions);
            }

            RecordPlayedDeal(candidate, 1, BidType.NoTrumps, candidateActions, candidateRevisions);
            if (candidate.GetHangingPoints(1) == 0)
            {
                continue;
            }

            original = candidate;
            actions = candidateActions;
            revisions = candidateRevisions;
            break;
        }

        Assert.NotNull(original);
        Assert.NotNull(actions);
        Assert.NotNull(revisions);
        Assert.Equal(4, original.AllowedDeals);
        Assert.Equal(4, original.GetRoundsPlayed(1));
        Assert.Equal(3, original.GetRoundsPlayed(2));

        RecordPassedDeal(original, 2, actions, revisions);
        Assert.Equal(5, original.AllowedDeals);
        Assert.Equal(5, original.GetSeatView(1, PlayerPosition.South).RoundNumber);
        Assert.Equal(5, original.GetSeatView(2, PlayerPosition.South).RoundNumber);
        Assert.False(original.IsFinished);

        var boards = Enumerable.Range(1, 5)
            .Select(original.GetBoardForAudit)
            .Cast<IReadOnlyList<Card>>()
            .ToArray();
        var transcript = new DurableTeamMatchTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            4,
            PlayerPosition.South,
            true,
            boards.Select((board, index) =>
                DurableGameStateReplay.CreateDeal(index + 1, board)).ToArray(),
            actions);
        var replayed = DurableGameStateReplay.Replay(
            DurableGameStateReplay.DeserializeTeamMatch(
                DurableGameStateReplay.Serialize(transcript)));
        AssertEquivalent(original, replayed);
        Assert.Equal(original.AllowedDeals, replayed.AllowedDeals);
        Assert.Equal(original.GetBoardForAudit(5), replayed.GetBoardForAudit(5));
        Assert.NotEqual(
            PlayerPosition.Unknown,
            replayed.GetSeatView(1, PlayerPosition.South).ToMove);
    }

    [Fact]
    public void SerializedTeamMatchReplayPreservesMixedHumanBotForcedCards()
    {
        var boards = CreateExplicitBoards(4);
        var original = new TeamMatchCoreCoordinator(4, boards, PlayerPosition.West);
        original.SetHumanSeats(1, PlayerPosition.South);
        var boundary = new TeamMatchSeatActionBoundary(
            original,
            new[] { new TeamMatchHumanSeat(1, PlayerPosition.South, "human") });
        var actions = new List<DurableGameActionDto>();

        while (original.GetRoundsPlayed(1) == 0)
        {
            RecordBoundaryAction(original, boundary, 1, actions, BidType.NoTrumps);
        }

        Assert.Contains(actions, action => action.Seat == (int)PlayerPosition.South);
        Assert.Contains(actions, action => action.Seat != (int)PlayerPosition.South);
        var transcript = new DurableTeamMatchTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            4,
            PlayerPosition.West,
            true,
            boards.Select((board, index) =>
                DurableGameStateReplay.CreateDeal(index + 1, board)).ToArray(),
            actions,
            PlayerPosition.South);
        var json = DurableGameStateReplay.Serialize(transcript);
        var replayed = DurableGameStateReplay.Replay(
            DurableGameStateReplay.DeserializeTeamMatch(json));

        Assert.Equal(json, DurableGameStateReplay.Serialize(
            DurableGameStateReplay.DeserializeTeamMatch(json)));
        AssertEquivalent(original, replayed);
    }

    [Fact]
    public void SerializedTeamMatchReplayPreservesOrderedLiveSeatReplacementRevisions()
    {
        var boards = CreateExplicitBoards(4);
        var original = new TeamMatchCoreCoordinator(4, boards, PlayerPosition.South);
        original.SetHumanSeats(1, PlayerPosition.South);
        var boundary = new TeamMatchSeatActionBoundary(
            original,
            new[] { new TeamMatchHumanSeat(1, PlayerPosition.South, "first-owner") });
        var actions = new List<DurableGameActionDto>();

        RecordBoundaryAction(
            original, boundary, 1, actions, humanUserId: "first-owner");
        RecordBoundaryAction(
            original, boundary, 1, actions, humanUserId: "first-owner");

        boundary.RevokeForTrustedCoordinator(1, PlayerPosition.South);
        var changes = new List<DurableTeamMatchSeatOwnershipChangeDto>
        {
            new(
                DurableGameStateReplay.SchemaVersion,
                actions.Count,
                1,
                3,
                PlayerPosition.South,
                DurableTeamMatchSeatControllerKind.Unassigned,
                1),
        };
        original.SetHumanSeats(1, PlayerPosition.Unknown);
        changes.Add(new(
            DurableGameStateReplay.SchemaVersion,
            actions.Count,
            1,
            3,
            PlayerPosition.South,
            DurableTeamMatchSeatControllerKind.Bot,
            0));

        RecordBoundaryAction(original, boundary, 1, actions);

        boundary.AssignForTrustedCoordinator(1, PlayerPosition.South, "replacement-owner");
        original.SetHumanSeats(1, PlayerPosition.South);
        changes.Add(new(
            DurableGameStateReplay.SchemaVersion,
            actions.Count,
            1,
            5,
            PlayerPosition.South,
            DurableTeamMatchSeatControllerKind.Human,
            1));
        RecordBoundaryAction(original, boundary, 1, actions);

        var transcript = new DurableTeamMatchTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            4,
            PlayerPosition.South,
            true,
            boards.Select((board, index) =>
                DurableGameStateReplay.CreateDeal(index + 1, board)).ToArray(),
            actions,
            PlayerPosition.South,
            PlayerPosition.Unknown,
            changes);
        var json = DurableGameStateReplay.Serialize(transcript);
        var replayed = DurableGameStateReplay.Replay(
            DurableGameStateReplay.DeserializeTeamMatch(json));

        Assert.Equal(6, boundary.GetTableRevision("replacement-owner", 1, PlayerPosition.South));
        Assert.Equal(new long[] { 6 }, actions.TakeLast(1).Select(action => action.TableRevision));
        AssertEquivalent(original, replayed);
    }

    [Fact]
    public void SerializedReplayKeepsEngineDeclarationAndBeloteNormalization()
    {
        var board = DeclarationBoard();
        var original = new BelotMatch(new BelotMatchOptions
        {
            FirstToPlay = PlayerPosition.South,
            HumanSeats = AllSeats,
            DealOrderProvider = _ => board,
        });
        original.Start();
        var actions = new List<DurableGameActionDto>();
        var declaredDuplicates = false;
        var normalizedBelote = false;

        while (!declaredDuplicates || !normalizedBelote)
        {
            var seat = original.ToMove;
            var view = original.GetView(seat);
            BelotAction action;
            if (view.Decision == BelotDecision.Bid)
            {
                action = BelotAction.Bid(view.Bids.Count == 0 ? BidType.Clubs : BidType.Pass);
            }
            else if (view.Decision == BelotDecision.Announce)
            {
                var offered = view.AvailableAnnounces[0];
                action = BelotAction.Declare(new Announce[]
                {
                    new(offered.Type, offered.Card),
                    new Announce(offered.Type, offered.Card),
                    new Announce((AnnounceType)99, offered.Card),
                });
                declaredDuplicates = true;
            }
            else
            {
                var card = view.PlayableCards.FirstOrDefault(
                    candidate => !view.BeloteCards.Contains(candidate));
                if (card == null)
                {
                    action = BelotAction.PlayCard(view.PlayableCards[0], false);
                }
                else
                {
                    action = BelotAction.PlayCard(card, true);
                }
            }

            actions.Add(DurableGameStateReplay.CreateAction(
                actions.Count + 1,
                1,
                actions.Count + 1,
                seat,
                action));
            Assert.Equal(BelotActResult.Ok, original.Act(seat, action));
            if (action.Type == BelotActionType.PlayCard
                && action.Belote
                && !BeloteWasRecorded(original, action.Card))
            {
                normalizedBelote = true;
            }
        }

        var transcript = new DurableMultiplayerTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            AllSeats,
            false,
            new[] { DurableGameStateReplay.CreateDeal(1, board) },
            actions);
        var json = DurableGameStateReplay.Serialize(transcript);
        var replayed = DurableGameStateReplay.Replay(
            DurableGameStateReplay.DeserializeMultiplayer(json));

        AssertEquivalent(original, replayed);
        Assert.Contains(actions, action =>
            action.Kind == DurableGameActionKind.PlayCard && action.Belote);
        Assert.Contains(actions, action =>
            action.Kind == DurableGameActionKind.Announce
            && action.Announcements is { Count: > 2 });
    }

    [Fact]
    public void StrictCodecRejectsUnsupportedAndMalformedTranscripts()
    {
        var action = DurableGameStateReplay.CreateAction(
            1,
            1,
            1,
            PlayerPosition.South,
            BelotAction.Bid(BidType.Pass));
        var transcript = new DurableMultiplayerTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            AllSeats,
            false,
            new[]
            {
                DurableGameStateReplay.CreateDeal(1, Card.AllCards),
            },
            new[] { action });

        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Validate(
                transcript with { SchemaVersion = DurableGameStateReplay.SchemaVersion + 1 }));
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Validate(
                transcript with
                {
                    Deals = new[]
                    {
                        DurableGameStateReplay.CreateDeal(
                            1,
                            Card.AllCards.Skip(1).Concat(new[] { Card.AllCards[1] })),
                    },
                }));
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Validate(
                transcript with { Actions = new[] { action with { Sequence = 2 } } }));
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Validate(
                transcript with { Actions = new[] { action with { Kind = (DurableGameActionKind)99 } } }));
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Validate(
                transcript with
                {
                    Actions = new[]
                    {
                        action with
                        {
                            Card = new DurableGameCardDto(0, 0),
                        },
                    },
                }));

        var json = DurableGameStateReplay.Serialize(transcript);
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.DeserializeMultiplayer(
                $"{json[..^1]},\"unsupported\":true}}"));
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.DeserializeMultiplayer(
                json.Replace(
                    "\"schemaVersion\":1",
                    "\"schemaVersion\":1,\"schemaVersion\":1",
                    StringComparison.Ordinal)));
        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Validate(
                transcript with { ManualRoundProgression = true }));
    }

    [Fact]
    public void ReplayRejectsIllegalTurnsAndRevisionGaps()
    {
        var actions = new[]
        {
            DurableGameStateReplay.CreateAction(
                1,
                1,
                2,
                PlayerPosition.East,
                BelotAction.Bid(BidType.Pass)),
        };
        var transcript = new DurableMultiplayerTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            AllSeats,
            false,
            new[] { DurableGameStateReplay.CreateDeal(1, Card.AllCards) },
            actions);

        Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Replay(transcript));

        var correctRevision = transcript with
        {
            Actions = new[] { actions[0] with { TableRevision = 1 } },
        };
        var exception = Assert.Throws<DurableGameStateReplayException>(
            () => DurableGameStateReplay.Replay(correctRevision));
        Assert.Contains("belongs to South", exception.Message);
    }

    private static Card[] DeclarationBoard()
    {
        var preferred = new[]
        {
            Card.GetCard(CardSuit.Club, CardType.Seven),
            Card.GetCard(CardSuit.Club, CardType.Eight),
            Card.GetCard(CardSuit.Club, CardType.Nine),
            Card.GetCard(CardSuit.Club, CardType.Queen),
            Card.GetCard(CardSuit.Club, CardType.King),
        };
        var remaining = Card.AllCards.Except(preferred).ToArray();
        var board = new Card[32];
        var next = 0;
        for (var index = 0; index < 32; index++)
        {
            board[index] = index switch
            {
                0 => preferred[0],
                4 => preferred[1],
                8 => preferred[2],
                12 => preferred[3],
                16 => preferred[4],
                _ => remaining[next++],
            };
        }

        return board;
    }

    private static Card[][] CreateExplicitBoards(int count) =>
        Enumerable.Range(0, count)
            .Select(rotation => Card.AllCards
                .Skip(rotation * 5)
                .Concat(Card.AllCards.Take(rotation * 5))
                .ToArray())
            .ToArray();

    private static BelotAction NextAction(BelotMatch match)
    {
        var seat = match.ToMove;
        var view = match.GetView(seat);
        return view.Decision switch
        {
            BelotDecision.Bid => BelotAction.Bid(
                view.Bids.Count == 0 ? BidType.Clubs : BidType.Pass),
            BelotDecision.Announce => BelotAction.Declare(
                view.AvailableAnnounces.Select(announcement =>
                    new Announce(announcement.Type, announcement.Card))),
            BelotDecision.PlayCard => BelotAction.PlayCard(
                view.PlayableCards.First(),
                view.BeloteCards.Contains(view.PlayableCards.First())),
            _ => throw new InvalidOperationException("No action is available."),
        };
    }

    private static void RecordBoundaryAction(
        TeamMatchCoreCoordinator coordinator,
        TeamMatchSeatActionBoundary boundary,
        int table,
        List<DurableGameActionDto> actions,
        BidType openingBid = BidType.Pass,
        string humanUserId = "human")
    {
        var seat = coordinator.GetSeatView(table, PlayerPosition.South).ToMove;
        var view = coordinator.GetSeatView(table, seat);
        var action = view.Decision switch
        {
            BelotDecision.Bid => BelotAction.Bid(
                view.Bids.Count == 0 ? openingBid : BidType.Pass),
            BelotDecision.Announce => BelotAction.Declare(null),
            BelotDecision.PlayCard => BelotAction.PlayCard(
                view.PlayableCards[0],
                view.BeloteCards.Contains(view.PlayableCards[0])),
            _ => throw new InvalidOperationException("No action is available."),
        };
        var humanRevision = boundary.GetTableRevision(humanUserId, table, seat);
        var accepted = humanRevision.HasValue
            ? boundary.Submit(
                humanUserId,
                table,
                seat,
                humanRevision.Value,
                $"human-{actions.Count + 1}",
                action)
            : boundary.SubmitBotForTrustedCoordinator(
                table,
                seat,
                boundary.GetTableRevisionForTrustedCoordinator(table),
                action);
        Assert.Equal(TeamMatchSeatActionStatus.Accepted, accepted.Status);
        actions.Add(DurableGameStateReplay.CreateAction(
            actions.Count + 1,
            table,
            accepted.TableRevision,
            seat,
            action));
    }

    private static bool BeloteWasRecorded(BelotMatch match, Card card)
    {
        var view = match.GetView(PlayerPosition.South);
        return view.Tricks.SelectMany(trick => trick.Cards)
            .Concat(view.CurrentTrick)
            .Any(played => played.Card == card && played.Belote);
    }

    private static void RecordPassedDeal(
        TeamMatchCoreCoordinator coordinator,
        int table,
        List<DurableGameActionDto> actions,
        long[] revisions)
    {
        var rounds = coordinator.GetRoundsPlayed(table);
        while (coordinator.GetRoundsPlayed(table) == rounds)
        {
            var seat = coordinator.GetSeatView(table, PlayerPosition.South).ToMove;
            var action = BelotAction.Bid(BidType.Pass);
            var other = 3 - table;
            var beforeOther = coordinator.GetSeatView(other, PlayerPosition.South);
            Assert.Equal(BelotActResult.Ok, coordinator.Act(table, seat, action));
            revisions[table - 1]++;
            actions.Add(DurableGameStateReplay.CreateAction(
                actions.Count + 1,
                table,
                revisions[table - 1],
                seat,
                action));
            var afterOther = coordinator.GetSeatView(other, PlayerPosition.South);
            if (beforeOther.RoundNumber != afterOther.RoundNumber
                || beforeOther.IsMatchFinished != afterOther.IsMatchFinished)
            {
                revisions[other - 1]++;
            }
        }
    }

    private static void RecordPlayedDeal(
        TeamMatchCoreCoordinator coordinator,
        int table,
        BidType openingBid,
        List<DurableGameActionDto> actions,
        long[] revisions)
    {
        var rounds = coordinator.GetRoundsPlayed(table);
        while (coordinator.GetRoundsPlayed(table) == rounds)
        {
            var seat = coordinator.GetSeatView(table, PlayerPosition.South).ToMove;
            var view = coordinator.GetSeatView(table, seat);
            BelotAction action = view.Decision switch
            {
                BelotDecision.Bid => BelotAction.Bid(
                    view.Bids.Count == 0 ? openingBid : BidType.Pass),
                BelotDecision.Announce => BelotAction.Declare(null),
                BelotDecision.PlayCard => BelotAction.PlayCard(
                    view.PlayableCards[0],
                    view.BeloteCards.Contains(view.PlayableCards[0])),
                _ => throw new InvalidOperationException("No action is available."),
            };
            var other = 3 - table;
            var beforeOther = coordinator.GetSeatView(other, PlayerPosition.South);
            Assert.Equal(BelotActResult.Ok, coordinator.Act(table, seat, action));
            revisions[table - 1]++;
            actions.Add(DurableGameStateReplay.CreateAction(
                actions.Count + 1,
                table,
                revisions[table - 1],
                seat,
                action));
            var afterOther = coordinator.GetSeatView(other, PlayerPosition.South);
            if (beforeOther.RoundNumber != afterOther.RoundNumber
                || beforeOther.IsMatchFinished != afterOther.IsMatchFinished)
            {
                revisions[other - 1]++;
            }
        }
    }

    private static DurableTeamMatchTranscriptDto CreateTeamTranscript(
        IReadOnlyList<IReadOnlyList<Card>> boards,
        IReadOnlyList<DurableGameActionDto> actions) =>
        new(
            DurableGameStateReplay.SchemaVersion,
            4,
            PlayerPosition.West,
            true,
            boards.Select((board, index) =>
                DurableGameStateReplay.CreateDeal(index + 1, board)).ToArray(),
            actions);

    private static void AssertEquivalent(BelotMatch expected, BelotMatch actual)
    {
        Assert.Equal(expected.ToMove, actual.ToMove);
        Assert.Equal(expected.Decision, actual.Decision);
        Assert.Equal(expected.RoundsPlayed, actual.RoundsPlayed);
        Assert.Equal(expected.SouthNorthPoints, actual.SouthNorthPoints);
        Assert.Equal(expected.EastWestPoints, actual.EastWestPoints);
        Assert.Equal(expected.HangingPoints, actual.HangingPoints);
        Assert.Equal(expected.IsFinished, actual.IsFinished);
        foreach (var seat in new[]
        {
            PlayerPosition.South,
            PlayerPosition.East,
            PlayerPosition.North,
            PlayerPosition.West,
        })
        {
            Assert.Equal(
                JsonSerializer.Serialize(expected.GetView(seat)),
                JsonSerializer.Serialize(actual.GetView(seat)));
        }
    }

    private static void AssertEquivalent(
        TeamMatchCoreCoordinator expected,
        TeamMatchCoreCoordinator actual)
    {
        Assert.Equal(expected.ScheduledDeals, actual.ScheduledDeals);
        Assert.Equal(expected.AllowedDeals, actual.AllowedDeals);
        Assert.Equal(expected.IsFinished, actual.IsFinished);
        for (var table = 1; table <= 2; table++)
        {
            Assert.Equal(expected.GetRoundsPlayed(table), actual.GetRoundsPlayed(table));
            Assert.Equal(expected.GetHangingPoints(table), actual.GetHangingPoints(table));
            Assert.Equal(
                expected.IsAwaitingSharedBoundary(table),
                actual.IsAwaitingSharedBoundary(table));
            foreach (var seat in new[]
            {
                PlayerPosition.South,
                PlayerPosition.East,
                PlayerPosition.North,
                PlayerPosition.West,
            })
            {
                Assert.Equal(
                    JsonSerializer.Serialize(expected.GetSeatView(table, seat)),
                    JsonSerializer.Serialize(actual.GetSeatView(table, seat)));
            }
        }
    }
}

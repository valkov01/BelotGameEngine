namespace Belot.WebApi.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Belot.Engine.Cards;
using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

using Xunit;

public sealed partial class DurableGameStateReplayTests
{
    [Fact]
    public void CheckpointV1HasAStableCanonicalEncoding()
    {
        // Fixed synthetic board, first decision, all four human seats. Changes to
        // the representation or the hashed views require a compatibility decision.
        const string digest = "F76AA41B6D2AC88C8CF4712EEF595D3D0FA076754AC57871EF48CA01BD9C6FB0";
        var live = StartCheckpointMatch(Card.AllCards);
        var checkpoint = DurableEngineCheckpoint.Export(live);
        Assert.Equal(digest, checkpoint.Digest);
        AssertEquivalent(live, DurableEngineCheckpoint.Restore(checkpoint.Payload, digest, _ => DeclarationBoard()));

        const string midTrick = "012BF73F39E3DA7D50380030B859966AF179E18CBC78028440E2FD9226B7E9D2";
        var declared = StartCheckpointMatch(DeclarationBoard());
        PlayDeclaredOpening(declared);
        Assert.Equal(midTrick, DurableEngineCheckpoint.Export(declared).Digest);
    }

    [Fact]
    public void CheckpointAtEveryDecisionContinuesExactlyThroughNaturalCompletionAndMatchesJournal()
    {
        var board = DeclarationBoard();
        var live = StartCheckpointMatch(board);
        var actions = new List<DurableGameActionDto>();
        var decisions = new HashSet<BelotDecision>();
        var midTrick = false;
        while (!live.IsFinished && actions.Count < 2000)
        {
            var restored = RoundTrip(live, _ => board);
            decisions.Add(live.Decision);
            midTrick |= live.GetView(live.ToMove).CurrentTrick.Count is > 0 and < 4;
            var next = NextAction(live);
            actions.Add(DurableGameStateReplay.CreateAction(
                actions.Count + 1, 1, actions.Count + 1, live.ToMove, next));
            StepBoth(live, restored, next);
        }

        Assert.True(live.IsFinished);
        Assert.True(midTrick);
        Assert.Contains(BelotDecision.Bid, decisions);
        Assert.Contains(BelotDecision.Announce, decisions);
        Assert.Contains(BelotDecision.PlayCard, decisions);
        var completed = RoundTrip(live);
        var transcript = new DurableMultiplayerTranscriptDto(
            DurableGameStateReplay.SchemaVersion,
            PlayerPosition.South,
            AllSeats,
            false,
            Enumerable.Range(1, live.RoundsPlayed).Select(n => DurableGameStateReplay.CreateDeal(n, board)).ToArray(),
            actions);
        var replay = DurableGameStateReplay.Replay(transcript);
        Assert.Equal(DurableEngineCheckpoint.Export(replay).Digest, DurableEngineCheckpoint.Export(completed).Digest);
        Assert.Contains(
            completed.GetRecord().Rounds.SelectMany(round => round.Announces),
            announcement => announcement.Type == AnnounceType.Belot);
    }

    [Fact]
    public void CheckpointPreservesDeclineStoppedCursorAndSeatTransferWithAForcedCardPending()
    {
        var live = StartCheckpointMatch(DeclarationBoard(), manual: true);
        while (live.Decision == BelotDecision.Bid)
        {
            Step(live, NextAction(live));
        }

        Assert.Equal(BelotDecision.Announce, live.Decision);
        var stopped = RoundTrip(live);
        stopped.Stop();
        RoundTrip(stopped);
        Step(live, BelotAction.Declare(null));
        Assert.Equal(BelotDecision.PlayCard, live.Decision);
        stopped = RoundTrip(live);
        stopped.Stop();
        RoundTrip(stopped);

        while (!live.IsAwaitingRoundAdvance && (live.Decision != BelotDecision.PlayCard
            || live.GetView(live.ToMove).PlayableCards.Count != 1))
        {
            Step(live, NextAction(live));
        }

        Assert.False(live.IsAwaitingRoundAdvance);
        live.SetHumanSeats(AllSeats & ~live.ToMove);
        var continued = RoundTrip(live);
        while (!live.IsAwaitingRoundAdvance)
        {
            StepBoth(live, continued, NextAction(live));
        }

        RoundTrip(continued);
    }

    [Fact]
    public void CheckpointRestoresPassedManualBoundaryStopTieAndAbsoluteFutureDealNumber()
    {
        var live = StartCheckpointMatch(Card.AllCards, manual: true, first: PlayerPosition.West);
        while (!live.IsAwaitingRoundAdvance)
        {
            Step(live, BelotAction.Bid(BidType.Pass));
        }

        var calls = new List<int>();
        var restored = RoundTrip(live, number =>
        {
            calls.Add(number);
            return DeclarationBoard();
        });
        Assert.Empty(calls);
        var stopped = RoundTrip(live);
        stopped.Stop();
        RoundTrip(stopped);
        var tied = RoundTrip(live);
        tied.CompleteAfterRound();
        Assert.Equal(PlayerPosition.Unknown, RoundTrip(tied).Winner);
        restored.AdvanceToNextRound();
        Assert.Equal(new[] { 2 }, calls);
        Assert.Equal(PlayerPosition.South, restored.ToMove);
        Assert.Equal(2, restored.GetView(PlayerPosition.South).RoundNumber);
        RoundTrip(restored);

        var missing = RoundTrip(live, _ => null!);
        Assert.Throws<InvalidOperationException>(missing.AdvanceToNextRound);
        Assert.Throws<InvalidOperationException>(() => DurableEngineCheckpoint.Export(missing));
    }

    [Fact]
    public void CheckpointCarriesHangingPointsIntoNextDealAndResolvesThemAtManualCompletion()
    {
        var deck = new Deck(new Random(155));
        deck.Shuffle();
        var live = new BelotMatch(new BelotMatchOptions
        {
            ManualRoundProgression = true,
            DealOrderProvider = number => number == 1 ? deck.CopyOrder() : DeclarationBoard(),
        });
        live.Start();
        Step(live, BelotAction.Bid(BidType.NoTrumps));
        while (!live.IsAwaitingRoundAdvance)
        {
            Step(live, NextAction(live));
        }

        Assert.True(live.HangingPoints > 0);
        var restored = RoundTrip(live, _ => DeclarationBoard());
        live.AdvanceToNextRound();
        restored.AdvanceToNextRound();
        AssertEquivalent(live, restored);
        restored = RoundTrip(restored);
        while (!live.IsAwaitingRoundAdvance)
        {
            StepBoth(live, restored, NextAction(live));
        }

        Assert.Equal(0, restored.HangingPoints);
        live.CompleteAfterRound();
        restored.CompleteAfterRound();
        AssertEquivalent(live, RoundTrip(restored));
    }

    [Fact]
    public void CheckpointHandlesAutomaticPassesAndNeverReusesMutableInput()
    {
        var board = DeclarationBoard();
        var live = StartCheckpointMatch(board);
        Step(live, BelotAction.Bid(BidType.AllTrumps));
        Step(live, BelotAction.Bid(BidType.Double));
        Step(live, BelotAction.Bid(BidType.ReDouble));
        Assert.True(live.GetView(PlayerPosition.South).Bids.Count > 3);
        var captured = DurableEngineCheckpoint.Export(live);
        Array.Reverse(board);
        var restored = DurableEngineCheckpoint.Restore(captured.Payload, captured.Digest, _ => board);
        AssertEquivalent(live, restored);
        Step(restored, NextAction(restored));
        Assert.Equal(captured.Digest, DurableEngineCheckpoint.Export(live).Digest);
        Assert.NotEqual(captured.Digest, DurableEngineCheckpoint.Export(restored).Digest);
        Assert.Throws<InvalidOperationException>(() => live.GetRecord());
        Assert.Equal("{}", JsonSerializer.Serialize(captured));
        Assert.False(typeof(DurableEngineCheckpoint).IsPublic);
    }

    [Fact]
    public void CheckpointRejectsUnsupportedModesAndMalformedEvenWhenRehashedWithoutLeakingData()
    {
        Assert.Throws<InvalidOperationException>(() => DurableEngineCheckpoint.Export(new BelotMatch()));
        var noHistory = new BelotMatch(new BelotMatchOptions { RecordHistory = false });
        noHistory.Start();
        Assert.Throws<InvalidOperationException>(() => DurableEngineCheckpoint.Export(noHistory));

        var live = StartCheckpointMatch(DeclarationBoard());
        var previous = DurableEngineCheckpoint.Export(live);
        PlayDeclaredOpening(live);
        var captured = DurableEngineCheckpoint.Export(live);
        Reject(captured.Payload, previous.Digest);
        Reject(previous.Payload, captured.Digest);
        Reject(captured.Payload, string.Empty);
        Reject(captured.Payload[..^1]);
        Reject("null");
        Reject(captured.Payload.Insert(1, "\"private-marker\":true,"));
        Reject(captured.Payload.Insert(1, "\"SchemaVersion\":1,"));
        Reject(captured.Payload.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":0"));
        Reject(captured.Payload.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":2"));
        Reject(captured.Payload.Replace(DurableReplayIntegrity.RulesVersion, "private-marker"));
        Change(root => root["StateDigest"] = "private-marker");
        Change(root => root["State"] = null);
        Change(root => root["State"]!["Rounds"] = new JsonArray());
        Change(root => root["State"]!["Rounds"]![0] = null);
        Change(root => root["State"]!["HumanSeats"] = 16);
        Change(root => root["State"]!["RoundsPlayed"] = 1);
        Change(root => root["State"]!["Stopped"] = true);
        Change(root => root["State"]!["ToMove"] = 0);
        Change(root => root["State"]!.AsObject().Remove("Finished"));
        Change(root => Round(root)["Deal"]![0] = Round(root)["Deal"]![1]!.GetValue<int>());
        Change(root => Round(root)["Deal"]![0] = -1);
        Change(root => Round(root)["Deal"]!.AsArray().RemoveAt(0));
        Change(root => Round(root)["Bids"]![0] = (int)BidType.Double);
        Change(root => Round(root)["Declarations"]![0] = null);
        Change(root => Round(root)["Plays"]![0] = null);
        Change(root => Round(root)["Plays"]![0]!["Seat"] = (int)PlayerPosition.East);
        Change(root => Round(root)["Plays"]![0]!["Card"] = Round(root)["Deal"]![1]!.GetValue<int>());

        // The engine normalizes these requests away. A stored history must already
        // be canonical, even when the derived views would still be identical.
        Change(root => Round(root)["Plays"]![0]!["Belote"] = true);
        Change(root => Round(root)["Declarations"]!.AsArray().Add(Round(root)["Declarations"]![0]!.DeepClone()));
        Assert.Equal(captured.Digest, DurableEngineCheckpoint.Export(live).Digest);

        static JsonNode Round(JsonNode root) => root["State"]!["Rounds"]![0]!;

        void Change(Action<JsonNode> edit)
        {
            var root = JsonNode.Parse(captured.Payload)!;
            edit(root);
            Reject(root.ToJsonString());
        }

        static void Reject(string payload, string? digest = null)
        {
            digest ??= Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
            var error = Assert.Throws<DurableGameStateReplayException>(() => DurableEngineCheckpoint.Restore(
                payload, digest, _ => throw new Xunit.Sdk.XunitException("Unexpected future deal request.")));
            Assert.Equal("Invalid or incompatible engine checkpoint.", error.Message);
            Assert.Null(error.InnerException);
        }
    }

    private static BelotMatch StartCheckpointMatch(
        Card[] board, bool manual = false, PlayerPosition first = PlayerPosition.South)
    {
        var match = new BelotMatch(new BelotMatchOptions
        {
            FirstToPlay = first,
            ManualRoundProgression = manual,
            HumanSeats = AllSeats,
            DealOrderProvider = _ => board,
        });
        match.Start();
        return match;
    }

    private static void PlayDeclaredOpening(BelotMatch match)
    {
        while (match.Decision == BelotDecision.Bid)
        {
            Step(match, NextAction(match));
        }

        Assert.Equal(BelotDecision.Announce, match.Decision);
        Step(match, NextAction(match));
        Step(match, BelotAction.PlayCard(Card.GetCard(CardSuit.Club, CardType.Seven), false));
    }

    private static BelotMatch RoundTrip(BelotMatch live, Func<int, IReadOnlyList<Card>>? future = null)
    {
        var checkpoint = DurableEngineCheckpoint.Export(live);
        var restored = DurableEngineCheckpoint.Restore(
            checkpoint.Payload, checkpoint.Digest, future ?? (_ => throw new Xunit.Sdk.XunitException("Unexpected deal.")));
        AssertEquivalent(live, restored);
        Assert.Equal(live.HumanSeats, restored.HumanSeats);
        Assert.Equal(live.IsStopped, restored.IsStopped);
        Assert.Equal(live.IsAwaitingRoundAdvance, restored.IsAwaitingRoundAdvance);
        if (live.IsFinished)
        {
            Assert.Equal(JsonSerializer.Serialize(live.GetRecord()), JsonSerializer.Serialize(restored.GetRecord()));
        }

        Assert.Equal(checkpoint.Digest, DurableEngineCheckpoint.Export(restored).Digest);
        return restored;
    }

    private static void StepBoth(BelotMatch live, BelotMatch restored, BelotAction action)
    {
        Step(live, action);
        Step(restored, action);
        AssertEquivalent(live, restored);
    }

    private static void Step(BelotMatch match, BelotAction action) =>
        Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, action));
}

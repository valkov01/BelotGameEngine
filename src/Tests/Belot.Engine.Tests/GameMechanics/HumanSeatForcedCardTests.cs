namespace Belot.Engine.Tests.GameMechanics
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;

    using Belot.Engine.Cards;
    using Belot.Engine.Game;
    using Belot.Engine.GameMechanics;
    using Belot.Engine.Players;

    using Xunit;

    public class HumanSeatForcedCardTests
    {
        private static readonly BidType[] Contracts = { BidType.Clubs, BidType.NoTrumps, BidType.AllTrumps };

        [Theory]
        [InlineData(PlayerPosition.South)]
        [InlineData(PlayerPosition.East)]
        [InlineData(PlayerPosition.North)]
        [InlineData(PlayerPosition.West)]
        public void HumanWaitsForAForcedCardUntilItIsTheLastOneAndTheGameIsUnchanged(PlayerPosition human)
        {
            var forcedInLaterDeals = 0;
            foreach (var contract in Contracts)
            {
                for (var seed = 0; seed < 6; seed++)
                {
                    var baseline = Play(seed, contract, human, PlayerPosition.Unknown);
                    var played = Play(seed, contract, human, human);

                    Assert.Equal(JsonSerializer.Serialize(baseline.Record), JsonSerializer.Serialize(played.Record));
                    Assert.NotEmpty(played.Forced);
                    Assert.All(played.Forced, stop => Assert.True(stop.HandSize > 1));

                    // Seven explicit cards a deal: the eighth, the last one, is played automatically.
                    Assert.Equal(played.Record.Rounds.Count * 7, played.DecisionsBySeat[human]);
                    Assert.Equal(0, played.LastCardDecisions);
                    forcedInLaterDeals += played.Forced.Count(stop => stop.RoundNumber > 1);

                    foreach (var seat in new[] { PlayerPosition.South, PlayerPosition.East, PlayerPosition.North, PlayerPosition.West })
                    {
                        if (seat != human)
                        {
                            Assert.Equal(baseline.DecisionsBySeat[seat], played.DecisionsBySeat[seat]);
                        }
                    }
                }
            }

            Assert.True(forcedInLaterDeals > 0);
        }

        [Fact]
        public void BotsAndNormalChoicesAreUnaffected()
        {
            foreach (var contract in Contracts)
            {
                var baseline = Play(3, contract, PlayerPosition.South, PlayerPosition.Unknown);
                Assert.Empty(baseline.Forced);
                Assert.Equal(0, baseline.LastCardDecisions);

                // Only the human seat ever stops on a single legal card.
                var played = Play(3, contract, PlayerPosition.South, PlayerPosition.South);
                Assert.All(played.Forced, stop => Assert.Equal(PlayerPosition.South, stop.Seat));
                Assert.True(played.ChoiceDecisions > 0);
                Assert.Equal(baseline.ChoiceDecisions, played.ChoiceDecisions);
            }
        }

        [Fact]
        public void ForcedCardOfAHumanCanBePlayedAsTheTimerWould()
        {
            var match = new BelotMatch(new BelotMatchOptions
            {
                Random = new Random(1),
                HumanSeats = PlayerPosition.South | PlayerPosition.East | PlayerPosition.North | PlayerPosition.West,
            });
            match.Start();

            var played = 0;
            while (!match.IsFinished)
            {
                var view = match.GetView(match.ToMove);
                if (match.Decision == BelotDecision.PlayCard && view.PlayableCards.Count == 1)
                {
                    Assert.True(view.Hand.Count > 1);
                    Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, BelotAction.PlayCard(view.PlayableCards[0], false)));
                    played++;
                    continue;
                }

                Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, FirstAction(match, view, BidType.Clubs)));
            }

            Assert.True(played > 0);
        }

        [Fact]
        public void HumanReplacedByABotMidDecisionIsAskedOnceThenPlaysAutomatically()
        {
            var changed = 0;
            for (var seed = 0; seed < 6; seed++)
            {
                var baseline = Play(seed, BidType.Clubs, PlayerPosition.South, PlayerPosition.Unknown);
                var match = new BelotMatch(new BelotMatchOptions
                {
                    FirstToPlay = PlayerPosition.South,
                    Random = new Random(seed),
                    HumanSeats = PlayerPosition.South,
                });
                match.Start();
                var replaced = false;
                var forcedAfterReplacement = 0;
                while (!match.IsFinished)
                {
                    var view = match.GetView(match.ToMove);
                    if (match.Decision == BelotDecision.PlayCard && view.PlayableCards.Count == 1)
                    {
                        if (!replaced)
                        {
                            // The bot takes over the seat while it waits on its forced card.
                            match.SetHumanSeats(PlayerPosition.Unknown);
                            replaced = true;
                            changed++;
                            Assert.Equal(PlayerPosition.South, match.ToMove);
                            Assert.Equal(BelotDecision.PlayCard, match.Decision);
                            Assert.Equal(view.Hand, match.GetView(PlayerPosition.South).Hand);
                        }
                        else
                        {
                            forcedAfterReplacement++;
                        }
                    }

                    Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, FirstAction(match, view, BidType.Clubs)));
                }

                Assert.True(replaced);
                Assert.Equal(0, forcedAfterReplacement);
                Assert.Equal(JsonSerializer.Serialize(baseline.Record), JsonSerializer.Serialize(match.GetRecord()));
            }

            Assert.Equal(6, changed);
        }

        [Fact]
        public void BotReplacedByAHumanWaitsOnForcedCardsFromThenOn()
        {
            var forcedAfterReplacement = 0;
            for (var seed = 0; seed < 6; seed++)
            {
                var baseline = Play(seed, BidType.AllTrumps, PlayerPosition.South, PlayerPosition.Unknown);
                var match = new BelotMatch(new BelotMatchOptions
                {
                    FirstToPlay = PlayerPosition.South,
                    Random = new Random(seed),
                });
                match.Start();
                var replaced = false;
                while (!match.IsFinished)
                {
                    var view = match.GetView(match.ToMove);
                    if (match.Decision == BelotDecision.PlayCard)
                    {
                        if (!replaced && view.Tricks.Count == 1)
                        {
                            match.SetHumanSeats(PlayerPosition.East);
                            Assert.Equal(PlayerPosition.East, match.HumanSeats);
                            replaced = true;
                        }

                        if (replaced && view.PlayableCards.Count == 1)
                        {
                            Assert.Equal(PlayerPosition.East, match.ToMove);
                            Assert.True(view.Hand.Count > 1);
                            forcedAfterReplacement++;
                        }
                    }

                    Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, FirstAction(match, view, BidType.AllTrumps)));
                }

                Assert.Equal(JsonSerializer.Serialize(baseline.Record), JsonSerializer.Serialize(match.GetRecord()));
            }

            Assert.True(forcedAfterReplacement > 0);
        }

        [Fact]
        public void ManualSeatsKeepPlayingEveryCardIncludingTheLastOne()
        {
            var match = new BelotMatch(new BelotMatchOptions
            {
                FirstToPlay = PlayerPosition.East,
                Random = new Random(2),
                ManualCardPlaySeats = PlayerPosition.East,
                HumanSeats = PlayerPosition.East,
            });
            match.Start();
            var lastCards = 0;
            while (!match.IsFinished)
            {
                var view = match.GetView(match.ToMove);
                if (match.Decision == BelotDecision.PlayCard && match.ToMove == PlayerPosition.East && view.Hand.Count == 1)
                {
                    lastCards++;
                }

                Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, FirstAction(match, view, BidType.Clubs)));
            }

            Assert.True(lastCards > 0);
        }

        private static BelotAction FirstAction(BelotMatch match, BelotSeatView view, BidType contract)
        {
            switch (match.Decision)
            {
                case BelotDecision.Bid:
                    return BelotAction.Bid(view.Contract.Type == BidType.Pass ? contract : BidType.Pass);
                case BelotDecision.Announce:
                    return BelotAction.Declare(match.CreateAnnouncesContext().AvailableAnnounces);
                default:
                    return BelotAction.PlayCard(view.PlayableCards[0], view.PlayableCards.Count > 1);
            }
        }

        private static PlayedMatch Play(int seed, BidType contract, PlayerPosition first, PlayerPosition humanSeats)
        {
            var match = new BelotMatch(new BelotMatchOptions
            {
                FirstToPlay = first,
                Random = new Random(seed),
                HumanSeats = humanSeats,
            });
            var forced = new List<ForcedStop>();
            var decisions = new Dictionary<PlayerPosition, int>
            {
                [PlayerPosition.South] = 0,
                [PlayerPosition.East] = 0,
                [PlayerPosition.North] = 0,
                [PlayerPosition.West] = 0,
            };
            var choices = 0;
            var lastCards = 0;
            match.Start();
            while (!match.IsFinished)
            {
                var view = match.GetView(match.ToMove);
                if (match.Decision == BelotDecision.PlayCard)
                {
                    decisions[match.ToMove]++;
                    if (view.Hand.Count == 1)
                    {
                        lastCards++;
                    }

                    if (view.PlayableCards.Count == 1)
                    {
                        forced.Add(new ForcedStop(match.ToMove, view.RoundNumber, view.Hand.Count));
                    }
                    else
                    {
                        choices++;
                    }
                }

                Assert.Equal(BelotActResult.Ok, match.Act(match.ToMove, FirstAction(match, view, contract)));
            }

            return new PlayedMatch(match.GetRecord(), forced, decisions, choices, lastCards);
        }

        private sealed record ForcedStop(PlayerPosition Seat, int RoundNumber, int HandSize);

        private sealed record PlayedMatch(
            BelotMatchRecord Record,
            List<ForcedStop> Forced,
            Dictionary<PlayerPosition, int> DecisionsBySeat,
            int ChoiceDecisions,
            int LastCardDecisions);
    }
}

namespace Belot.Engine.Tests.GameMechanics
{
    using System;
    using System.Linq;

    using Belot.Engine.Cards;
    using Belot.Engine.Game;
    using Belot.Engine.GameMechanics;
    using Belot.Engine.Players;
    using Belot.Engine.Tests.FakeObjects;

    using Xunit;

    public class BelotMatchCheckpointTests
    {
        [Fact]
        public void ObserverCallbacksCannotBeSilentlyLost()
        {
            var match = new BelotMatch(new SeededRandomPlayer(1), null, null, null);
            match.Start();
            Assert.Throws<InvalidOperationException>(() => match.ExportCheckpoint());
        }

        [Fact]
        public void ManualSeatStillChoosesItsLastCardAndExportHasNoMutableAliases()
        {
            var live = new BelotMatch(new BelotMatchOptions
            {
                ManualCardPlaySeats = PlayerPosition.South,
                ManualRoundProgression = true,
                DealOrderProvider = _ => Card.AllCards,
            });
            live.Start();
            var initial = live.ExportCheckpoint();
            initial.Rounds[0].Deal[0] = -1;
            Assert.Equal(0, live.ExportCheckpoint().Rounds[0].Deal[0]);
            Assert.Equal(BelotActResult.Ok, live.Act(live.ToMove, BelotAction.Bid(BidType.NoTrumps)));
            while (live.ToMove != PlayerPosition.South || live.GetView(live.ToMove).Hand.Count > 1)
            {
                var view = live.GetView(live.ToMove);
                var action = live.Decision == BelotDecision.Bid
                    ? BelotAction.Bid(BidType.Pass)
                    : BelotAction.PlayCard(view.PlayableCards.First(), false);
                Assert.Equal(BelotActResult.Ok, live.Act(live.ToMove, action));
            }

            var checkpoint = live.ExportCheckpoint();
            var restored = BelotMatch.RestoreCheckpoint(checkpoint, _ => throw new InvalidOperationException());
            Assert.Equal(PlayerPosition.South, restored.ExportCheckpoint().ManualCardPlaySeats);
            var card = Assert.Single(restored.GetView(PlayerPosition.South).PlayableCards);
            Assert.Equal(BelotActResult.Ok, restored.Act(PlayerPosition.South, BelotAction.PlayCard(card, false)));
            Assert.True(restored.IsAwaitingRoundAdvance);
            Assert.False(live.IsAwaitingRoundAdvance);
            checkpoint.ManualCardPlaySeats = PlayerPosition.Unknown;
            Assert.Throws<InvalidOperationException>(() => BelotMatch.RestoreCheckpoint(checkpoint, _ => Card.AllCards));
        }
    }
}

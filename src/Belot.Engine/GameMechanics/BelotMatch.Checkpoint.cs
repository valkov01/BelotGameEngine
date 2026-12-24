namespace Belot.Engine.GameMechanics
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    using Belot.Engine.Cards;
    using Belot.Engine.Game;
    using Belot.Engine.Players;

    public sealed partial class BelotMatch
    {
        private const PlayerPosition AllSeats = PlayerPosition.SouthNorthTeam | PlayerPosition.EastWestTeam;

        /// <summary>
        /// Build an isolated candidate using only captured boards. The caller must compare
        /// its canonical re-export and derived state against independent evidence before use.
        /// Future boards must be supplied by absolute round number, never by a fresh shuffle.
        /// </summary>
        internal static BelotMatch RestoreCheckpoint(
            BelotMatchCheckpoint state,
            Func<int, IReadOnlyList<Card>> futureDeal)
        {
            RequireCheckpoint(state?.Rounds != null && state.Rounds.Length > 0 && futureDeal != null
                && ((state.HumanSeats | state.ManualCardPlaySeats) & ~AllSeats) == PlayerPosition.Unknown);
            var history = state.Rounds;
            var match = new BelotMatch(new BelotMatchOptions
            {
                FirstToPlay = state.FirstToPlay,
                ManualRoundProgression = state.ManualRoundProgression,

                // History includes forced plays, even the final card. Consume each exactly
                // once, regardless of earlier seat transfers or the current human mask.
                ManualCardPlaySeats = AllSeats,
                DealOrderProvider = number => history == null
                    ? futureDeal(number) ?? throw new InvalidOperationException("Missing canonical deal.")
                    : DecodeDeal(history, number),
            });

            match.Start();
            for (var index = 0; index < history.Length; index++)
            {
                if (match.IsAwaitingRoundAdvance)
                {
                    match.AdvanceToNextRound();
                }

                RequireCheckpoint(match.roundNumber == index + 1);
                match.RestoreRound(history[index], index == history.Length - 1 && state.Decision == BelotDecision.PlayCard);
            }

            if (state.Stopped)
            {
                match.Stop();
            }
            else if (state.Finished && match.manualRoundProgression)
            {
                match.CompleteAfterRound();
            }

            RequireCheckpoint(match.round.Decision == state.Decision && match.round.ToMove == state.ToMove
                && match.RoundsPlayed == state.RoundsPlayed && match.IsAwaitingRoundAdvance == state.AwaitingRoundAdvance
                && match.IsStopped == state.Stopped && match.IsFinished == state.Finished);

            // A transfer can leave a pending forced card. Only a manual seat can ever
            // be waiting to play its last card, even before a transfer.
            if (state.Decision == BelotDecision.PlayCard && (state.ManualCardPlaySeats & state.ToMove) == 0)
            {
                RequireCheckpoint(match.hands[state.ToMove.Index()].Count > 1);
            }

            match.cardPlaySeats.Manual = state.ManualCardPlaySeats;
            match.SetHumanSeats(state.HumanSeats);
            history = null;
            return match;
        }

        /// <summary>Capture between decisions under the caller's exclusive ownership.</summary>
        internal BelotMatchCheckpoint ExportCheckpoint()
        {
            this.EnsureHistory();
            RequireCheckpoint(this.scriptedRounds == null && this.observers.All(observer => observer == null)
                && this.roundNumber == this.round.RoundNumber
                && ((this.HumanSeats | this.cardPlaySeats.Manual) & ~AllSeats) == PlayerPosition.Unknown);

            var rounds = this.finishedRounds.Select(EncodeRound).ToList();
            if (!this.round.IsFinished)
            {
                rounds.Add(EncodeRound(BuildRoundRecord(this.round, null)));
            }

            return new BelotMatchCheckpoint
            {
                FirstToPlay = this.finishedRounds.Count == 0 ? this.round.FirstToPlay : this.finishedRounds[0].FirstToPlay,
                HumanSeats = this.HumanSeats,
                ManualCardPlaySeats = this.cardPlaySeats.Manual,
                ManualRoundProgression = this.manualRoundProgression,
                Rounds = rounds.ToArray(),
                Decision = this.round.Decision,
                ToMove = this.round.ToMove,
                RoundsPlayed = this.RoundsPlayed,
                AwaitingRoundAdvance = this.IsAwaitingRoundAdvance,
                Finished = this.IsFinished,
                Stopped = this.IsStopped,
            };
        }

        private static BelotMatchCheckpoint.RoundData EncodeRound(BelotRoundRecord record) =>
            new BelotMatchCheckpoint.RoundData
            {
                Deal = record.Deal.Select(EncodeCard).ToArray(),
                Bids = record.Bids.Select(bid => bid.Type).ToArray(),
                Declarations = record.Announces.Where(a => a.Type != AnnounceType.Belot)
                    .Select(a => new BelotMatchCheckpoint.Declaration
                    {
                        Seat = a.Player,
                        Type = a.Type,
                        Card = EncodeCard(a.Card),
                    }).ToArray(),
                Plays = record.Tricks.SelectMany(trick => trick.Cards)
                    .Select(p => new BelotMatchCheckpoint.Play
                    {
                        Seat = p.Player,
                        Card = EncodeCard(p.Card),
                        Belote = p.Belote,
                    }).ToArray(),
            };

        private static int EncodeCard(Card card) => ((int)card.Suit * 8) + (int)card.Type;

        private static Card DecodeCard(int id)
        {
            RequireCheckpoint(id >= 0 && id < 32);
            return Card.GetCard((CardSuit)(id / 8), (CardType)(id % 8));
        }

        private static Card[] DecodeDeal(BelotMatchCheckpoint.RoundData[] history, int number)
        {
            RequireCheckpoint(number > 0 && number <= history.Length && history[number - 1]?.Deal?.Length == 32);
            return history[number - 1].Deal.Select(DecodeCard).ToArray();
        }

        private static void RequireCheckpoint(bool valid)
        {
            if (!valid)
            {
                throw new InvalidOperationException("Unsupported or inconsistent engine checkpoint.");
            }
        }

        private void RestoreRound(BelotMatchCheckpoint.RoundData data, bool waitingForCard)
        {
            RequireCheckpoint(data.Bids != null && data.Plays != null && data.Declarations != null
                && data.Declarations.All(item => item != null));

            // Keep the original round reference. The last bid or card can start a new one.
            var current = this.round;
            var bids = current.Auction.Bids;
            while (bids.Count < data.Bids.Length)
            {
                // The auction inserts forced passes on its own.
                RequireCheckpoint(current.Decision == BelotDecision.Bid
                    && this.Act(current.ToMove, BelotAction.Bid(data.Bids[bids.Count])) == BelotActResult.Ok);
            }

            RequireCheckpoint(bids.Select(b => b.Type).SequenceEqual(data.Bids));
            foreach (var play in data.Plays)
            {
                if (current.Decision == BelotDecision.Announce)
                {
                    this.RestoreDeclaration(data);
                }

                RequireCheckpoint(play != null && current.Decision == BelotDecision.PlayCard
                    && this.Act(play.Seat, BelotAction.PlayCard(DecodeCard(play.Card), play.Belote)) == BelotActResult.Ok);
            }

            // An empty declaration is still a decision, even before the first card.
            if (waitingForCard && current.Decision == BelotDecision.Announce)
            {
                this.RestoreDeclaration(data);
            }
        }

        private void RestoreDeclaration(BelotMatchCheckpoint.RoundData data)
        {
            var choices = data.Declarations.Where(item => item.Seat == this.ToMove)
                .Select(item => new Announce(item.Type, DecodeCard(item.Card)));
            RequireCheckpoint(this.Act(this.ToMove, BelotAction.Declare(choices)) == BelotActResult.Ok);
        }
    }
}

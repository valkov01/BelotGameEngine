namespace Belot.Engine.GameMechanics
{
    using Belot.Engine.Game;
    using Belot.Engine.Players;

    /// <summary>
    /// Detached, private engine inputs. Rounds are numbered from one in array order. A card
    /// is 8 * suit + rank (0..31). Hands, trick winners and scores are derived by the engine,
    /// never injected from storage. This is normalized history, not a journal of requests.
    /// </summary>
    internal sealed class BelotMatchCheckpoint
    {
        public PlayerPosition FirstToPlay { get; set; }

        public PlayerPosition HumanSeats { get; set; }

        public PlayerPosition ManualCardPlaySeats { get; set; }

        public bool ManualRoundProgression { get; set; }

        public RoundData[] Rounds { get; set; }

        // Preserve the underlying decision even when Stop has hidden the public cursor.
        public BelotDecision Decision { get; set; }

        public PlayerPosition ToMove { get; set; }

        public int RoundsPlayed { get; set; }

        public bool AwaitingRoundAdvance { get; set; }

        public bool Finished { get; set; }

        public bool Stopped { get; set; }

        internal sealed class RoundData
        {
            public int[] Deal { get; set; }

            public BidType[] Bids { get; set; }

            public Declaration[] Declarations { get; set; }

            public Play[] Plays { get; set; }
        }

        internal sealed class Declaration
        {
            public PlayerPosition Seat { get; set; }

            public AnnounceType Type { get; set; }

            public int Card { get; set; }
        }

        internal sealed class Play
        {
            public PlayerPosition Seat { get; set; }

            public int Card { get; set; }

            public bool Belote { get; set; }
        }
    }
}

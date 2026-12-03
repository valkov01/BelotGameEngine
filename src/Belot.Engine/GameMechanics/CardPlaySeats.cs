namespace Belot.Engine.GameMechanics
{
    using Belot.Engine.Players;

    /// <summary>
    /// Which seats wait for an explicit card even when only one is legal. Shared by reference
    /// between a match and its deals, so a seat's control can change between decisions.
    /// </summary>
    internal sealed class CardPlaySeats
    {
        /// <summary>Gets or sets the UI seats that play every card, the last one included.</summary>
        public PlayerPosition Manual { get; set; }

        /// <summary>
        /// Gets or sets the seats controlled by people: a single legal card waits for them while
        /// they still hold more than one card; with one card left it is played automatically.
        /// </summary>
        public PlayerPosition Human { get; set; }

        public bool MustChoose(PlayerPosition seat, int cardsInHand) =>
            (this.Manual & seat) != PlayerPosition.Unknown
            || ((this.Human & seat) != PlayerPosition.Unknown && cardsInHand > 1);
    }
}

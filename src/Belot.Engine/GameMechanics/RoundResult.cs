namespace Belot.Engine.GameMechanics
{
    using System;
    using System.Collections.Generic;

    using Belot.Engine.Game;

    public enum RoundContractOutcome
    {
        PassedOut,
        Successful,
        Unsuccessful,
        Hanging,
    }

    public class RoundResult
    {
        public RoundResult(Bid contract)
        {
            this.Contract = contract;
            this.ContractOutcome = contract.Type == BidType.Pass
                ? RoundContractOutcome.PassedOut
                : RoundContractOutcome.Unsuccessful;
        }

        public Bid Contract { get; set; }

        public RoundContractOutcome ContractOutcome { get; set; }

        public IReadOnlyList<int> AnnouncePoints { get; set; } = Array.Empty<int>();

        public int SouthNorthAnnouncePoints { get; set; }

        public int EastWestAnnouncePoints { get; set; }

        public int SouthNorthTrickPoints { get; set; }

        public int EastWestTrickPoints { get; set; }

        public int SouthNorthCapotPoints { get; set; }

        public int EastWestCapotPoints { get; set; }

        public int SouthNorthPoints { get; set; }

        public int SouthNorthTotalInRoundPoints { get; set; }

        public int EastWestPoints { get; set; }

        public int EastWestTotalInRoundPoints { get; set; }

        public bool NoTricksForOneOfTheTeams { get; set; }

        public int HangingPoints { get; set; }
    }
}

namespace Belot.WebApi;

using System.Security.Cryptography;
using System.Text.Json;

using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

internal enum DurableReplayLifecycle
{
    Active = 1,
    Completed = 2,
}

/// <summary>Absolute seats only. Vacant seats are protected from bots but cannot submit actions.</summary>
internal sealed record DurableTableHead(
    long Revision,
    PlayerPosition HumanSeats,
    PlayerPosition VacantSeats,
    int RoundsPlayed,
    bool AwaitingBoundary,
    int SouthNorthPoints,
    int EastWestPoints,
    int HangingPoints);

/// <summary>Backend-private evidence. No hands, actions, user identities or replay objects.</summary>
internal sealed record DurableReplayHead(
    int SchemaVersion,
    string RulesVersion,
    long LastActionSequence,
    int OwnershipChangeCount,
    DurableReplayLifecycle Lifecycle,
    int? AllowedDeals,
    DurableTableHead TableOne,
    DurableTableHead? TableTwo,
    string TranscriptDigest,
    string StateDigest);

/// <summary>
/// Capture the head from a trusted journal at acceptance time. Recovery must supply that head
/// independently. Digests detect disagreement, they cannot authenticate a rewritten journal
/// and head or establish a caller's permission. Never expose the private hash inputs.
/// </summary>
internal static class DurableReplayIntegrity
{
    // Bump when rules or the canonical state projection change incompatibly.
    internal const string RulesVersion = "sportbelot-v1";

    internal static DurableReplayHead VerifyMultiplayer(string json, DurableReplayHead expected) =>
        Verify(expected, () => Capture(DurableGameStateReplay.DeserializeMultiplayer(json)));

    internal static DurableReplayHead VerifyTeamMatch(string json, DurableReplayHead expected) =>
        Verify(expected, () => Capture(DurableGameStateReplay.DeserializeTeamMatch(json)));

    internal static DurableReplayHead Capture(DurableMultiplayerTranscriptDto transcript)
    {
        var match = DurableGameStateReplay.Replay(transcript);
        var views = Views(match.GetView);
        var table = Describe(
            views[0], transcript.Actions.Count, match.HumanSeats, PlayerPosition.Unknown,
            match.RoundsPlayed, match.IsAwaitingRoundAdvance);
        var lifecycle = Lifecycle(match.IsFinished);
        return new DurableReplayHead(
            transcript.SchemaVersion,
            RulesVersion,
            transcript.Actions.Count,
            0,
            lifecycle,
            null,
            table,
            null,
            Digest("multiplayer/transcript", transcript),
            Digest("multiplayer/state", new { lifecycle, table, views }));
    }

    internal static DurableReplayHead Capture(DurableTeamMatchTranscriptDto transcript)
    {
        var game = DurableGameStateReplay.Replay(transcript, out var revisions, out var masks, out var vacancies);
        var first = Views(seat => game.GetSeatView(1, seat));
        var second = Views(seat => game.GetSeatView(2, seat));
        var one = Table(1, first[0]);
        var two = Table(2, second[0]);
        var lifecycle = Lifecycle(game.IsFinished);
        return new DurableReplayHead(
            transcript.SchemaVersion,
            RulesVersion,
            transcript.Actions.Count,
            transcript.SeatOwnershipChanges?.Count ?? 0,
            lifecycle,
            game.AllowedDeals,
            one,
            two,
            Digest("team/transcript", transcript),
            Digest("team/state", new
            {
                lifecycle,
                game.ScheduledDeals,
                game.AllowedDeals,
                transcript.BarometerEnabled,
                one,
                two,
                first,
                second,
                Results = game.GetComparedResults(),
            }));

        DurableTableHead Table(int number, BelotSeatView view) =>
            Describe(
                view, revisions[number - 1], masks[number - 1], vacancies[number - 1],
                game.GetRoundsPlayed(number), game.IsAwaitingSharedBoundary(number));
    }

    private static DurableReplayLifecycle Lifecycle(bool finished) =>
        finished ? DurableReplayLifecycle.Completed : DurableReplayLifecycle.Active;

    private static DurableTableHead Describe(
        BelotSeatView view,
        long revision,
        PlayerPosition protectedSeats,
        PlayerPosition vacancies,
        int rounds,
        bool awaiting) =>
        new(
            revision,
            protectedSeats & ~vacancies,
            vacancies,
            rounds,
            awaiting,
            view.SouthNorthPoints,
            view.EastWestPoints,
            view.HangingPoints);

    private static BelotSeatView[] Views(Func<PlayerPosition, BelotSeatView> getView) =>
        new[]
        {
            getView(PlayerPosition.South),
            getView(PlayerPosition.East),
            getView(PlayerPosition.North),
            getView(PlayerPosition.West),
        };

    // Hash typed data in declaration order, never raw input JSON. Lists retain their
    // authoritative order, including all 32 cards of each board and same-sequence changes.
    private static string Digest<T>(string domain, T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { domain, DurableGameStateReplay.SchemaVersion, RulesVersion, value })));

    private static DurableReplayHead Verify(DurableReplayHead expected, Func<DurableReplayHead> reconstruct)
    {
        if (expected is null
            || expected.SchemaVersion != DurableGameStateReplay.SchemaVersion
            || expected.RulesVersion != RulesVersion
            || expected.Lifecycle is not (DurableReplayLifecycle.Active or DurableReplayLifecycle.Completed))
        {
            throw new DurableGameStateReplayException("Missing or unsupported trusted replay head.");
        }

        DurableReplayHead actual;
        try
        {
            actual = reconstruct();
        }
        catch (Exception exception) when (exception is DurableGameStateReplayException
                                          or InvalidOperationException or ArgumentException)
        {
            // Parser and engine errors may contain private input. Fail without echoing it.
            throw new DurableGameStateReplayException("Invalid or incomplete replay transcript.");
        }

        // All fields, including nested table records, have structural value equality.
        if (actual != expected)
        {
            throw new DurableGameStateReplayException("Reconstructed state does not match the trusted replay head.");
        }

        return actual;
    }
}

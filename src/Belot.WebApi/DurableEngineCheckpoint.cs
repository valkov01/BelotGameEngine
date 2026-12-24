namespace Belot.WebApi;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Belot.Engine.Cards;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

/// <summary>
/// Backend-private v1 checkpoint for one match. Keep the digest independently of the payload.
/// It detects disagreement, not a simultaneous rewrite of both. It does not replace the
/// accepted-action journal, a table revision, or the coordinator's ownership and schedule.
/// Capture and restore under exclusive ownership. No storage, transport or logging here.
/// </summary>
internal sealed class DurableEngineCheckpoint
{
    private const int SchemaVersion = 1;

    private DurableEngineCheckpoint(string payload)
    {
        this.Payload = payload;
        this.Digest = Hash(payload);
    }

    internal string Payload { get; }

    internal string Digest { get; }

    internal static DurableEngineCheckpoint Export(BelotMatch match)
    {
        var state = match.ExportCheckpoint();
        var views = new[]
        {
            match.GetView(PlayerPosition.South),
            match.GetView(PlayerPosition.East),
            match.GetView(PlayerPosition.North),
            match.GetView(PlayerPosition.West),
        };
        var stateDigest = Hash(JsonSerializer.Serialize(new { views, match.Result }));
        return new DurableEngineCheckpoint(JsonSerializer.Serialize(
            new Envelope(SchemaVersion, DurableReplayIntegrity.RulesVersion, state, stateDigest)));
    }

    internal static BelotMatch Restore(
        string payload,
        string expectedDigest,
        Func<int, IReadOnlyList<Card>> futureDeal)
    {
        try
        {
            if (string.IsNullOrEmpty(payload) || expectedDigest != Hash(payload))
            {
                throw InvalidCheckpoint();
            }

            var envelope = JsonSerializer.Deserialize<Envelope>(payload);
            if (envelope is not { SchemaVersion: SchemaVersion, RulesVersion: DurableReplayIntegrity.RulesVersion })
            {
                throw InvalidCheckpoint();
            }

            var candidate = BelotMatch.RestoreCheckpoint(envelope.State, futureDeal);

            // Require exactly the canonical writer's output, including the derived seat
            // views. Also rejects missing, duplicate, ignored or normalized-away fields.
            if (Export(candidate).Payload != payload)
            {
                throw InvalidCheckpoint();
            }

            return candidate;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            // Do not retain parser or engine exceptions containing private input.
            throw InvalidCheckpoint();
        }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static DurableGameStateReplayException InvalidCheckpoint() =>
        new("Invalid or incompatible engine checkpoint.");

    private sealed record Envelope(
        int SchemaVersion,
        string RulesVersion,
        BelotMatchCheckpoint State,
        string StateDigest);
}

namespace Belot.WebApi;

using System.Text.Json;
using System.Text.Json.Serialization;

using Belot.Engine.Cards;
using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

/// <summary>Stable action discriminator for a backend-private replay journal.</summary>
internal enum DurableGameActionKind
{
    Bid = 1,
    Announce = 2,
    PlayCard = 3,
}

/// <summary>A card encoded independently of the mutable engine object graph.</summary>
internal sealed record DurableGameCardDto(int Suit, int Type);

/// <summary>One declaration selected from the current announcement choices.</summary>
internal sealed record DurableGameAnnouncementDto(int Type, DurableGameCardDto Card);

/// <summary>One complete, canonical 32-card deal order.</summary>
internal sealed record DurableCanonicalDealDto(
    int SchemaVersion,
    int DealNumber,
    IReadOnlyList<DurableGameCardDto> Cards);

/// <summary>A backend-private canonical accepted engine action.</summary>
internal sealed record DurableGameActionDto(
    int SchemaVersion,
    long Sequence,
    int Table,
    long TableRevision,
    int Seat,
    DurableGameActionKind Kind,
    int? Bid,
    IReadOnlyList<DurableGameAnnouncementDto>? Announcements,
    DurableGameCardDto? Card,
    bool Belote);

/// <summary>Replay input for one ordinary multiplayer table.</summary>
internal sealed record DurableMultiplayerTranscriptDto(
    int SchemaVersion,
    PlayerPosition FirstToPlay,
    PlayerPosition HumanSeats,
    bool ManualRoundProgression,
    IReadOnlyList<DurableCanonicalDealDto> Deals,
    IReadOnlyList<DurableGameActionDto> Actions);

/// <summary>Replay input for two independently progressing Team Match tables.</summary>
internal sealed record DurableTeamMatchTranscriptDto(
    int SchemaVersion,
    int ScheduledDeals,
    PlayerPosition FirstToPlay,
    bool BarometerEnabled,
    IReadOnlyList<DurableCanonicalDealDto> Deals,
    IReadOnlyList<DurableGameActionDto> Actions);

/// <summary>A malformed, unsupported, or non-replayable durable transcript.</summary>
internal sealed class DurableGameStateReplayException : Exception
{
    public DurableGameStateReplayException(string message)
        : base(message)
    {
    }

    public DurableGameStateReplayException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Backend-only transcript codec and deterministic engine replay oracle.
/// This does not persist, expose, or restore checkpoints.
/// </summary>
internal static class DurableGameStateReplay
{
    internal const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        WriteIndented = false,
    };

    internal static DurableGameCardDto ToDto(this Card card) =>
        new((int)card.Suit, (int)card.Type);

    internal static DurableCanonicalDealDto CreateDeal(
        int dealNumber,
        IEnumerable<Card> cards) =>
        new(
            SchemaVersion,
            dealNumber,
            cards.Select(ToDto).ToArray());

    internal static DurableGameActionDto CreateAction(
        long sequence,
        int table,
        long tableRevision,
        PlayerPosition seat,
        BelotAction action) =>
        action.Type switch
        {
            BelotActionType.Bid => new DurableGameActionDto(
                SchemaVersion,
                sequence,
                table,
                tableRevision,
                (int)seat,
                DurableGameActionKind.Bid,
                (int)action.BidType,
                null,
                null,
                false),
            BelotActionType.Announce => new DurableGameActionDto(
                SchemaVersion,
                sequence,
                table,
                tableRevision,
                (int)seat,
                DurableGameActionKind.Announce,
                null,
                action.Announces
                    .Select(announcement =>
                        new DurableGameAnnouncementDto(
                            (int)announcement.Type,
                            ToDto(announcement.Card)))
                    .ToArray(),
                null,
                false),
            _ => new DurableGameActionDto(
                SchemaVersion,
                sequence,
                table,
                tableRevision,
                (int)seat,
                DurableGameActionKind.PlayCard,
                null,
                null,
                ToDto(action.Card),
                action.Belote),
        };

    internal static string Serialize(DurableMultiplayerTranscriptDto transcript)
    {
        Validate(transcript);
        return JsonSerializer.Serialize(transcript, JsonOptions);
    }

    internal static string Serialize(DurableTeamMatchTranscriptDto transcript)
    {
        Validate(transcript);
        return JsonSerializer.Serialize(transcript, JsonOptions);
    }

    internal static DurableMultiplayerTranscriptDto DeserializeMultiplayer(string json)
    {
        var transcript = Deserialize<DurableMultiplayerTranscriptDto>(json);
        Validate(transcript);
        return transcript;
    }

    internal static DurableTeamMatchTranscriptDto DeserializeTeamMatch(string json)
    {
        var transcript = Deserialize<DurableTeamMatchTranscriptDto>(json);
        Validate(transcript);
        return transcript;
    }

    internal static BelotMatch Replay(DurableMultiplayerTranscriptDto transcript)
    {
        Validate(transcript);
        var deals = DecodeDeals(transcript.Deals);
        var match = new BelotMatch(new BelotMatchOptions
        {
            FirstToPlay = transcript.FirstToPlay,
            HumanSeats = transcript.HumanSeats,
            ManualRoundProgression = transcript.ManualRoundProgression,
            RecordHistory = true,
            DealOrderProvider = dealNumber =>
                deals.TryGetValue(dealNumber, out var deal)
                    ? deal
                    : throw new DurableGameStateReplayException(
                        $"Canonical deal {dealNumber} is missing from the transcript."),
        });
        Start(match);

        long tableRevision = 0;
        foreach (var encoded in transcript.Actions)
        {
            tableRevision++;
            if (encoded.TableRevision != tableRevision)
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {encoded.Sequence} has table revision {encoded.TableRevision}; expected {tableRevision}.");
            }

            Apply(match, encoded);
        }

        return match;
    }

    internal static TeamMatchCoreCoordinator Replay(DurableTeamMatchTranscriptDto transcript)
    {
        Validate(transcript);
        var deals = DecodeDeals(transcript.Deals);
        var coordinator = new TeamMatchCoreCoordinator(
            transcript.ScheduledDeals,
            deals.OrderBy(pair => pair.Key).Select(pair => (IReadOnlyList<Card>)pair.Value).ToArray(),
            transcript.FirstToPlay,
            transcript.BarometerEnabled);
        long[] tableRevisions = { 0, 0 };

        foreach (var encoded in transcript.Actions)
        {
            var tableIndex = encoded.Table - 1;
            var beforeRound = new[]
            {
                coordinator.GetSeatView(1, PlayerPosition.South),
                coordinator.GetSeatView(2, PlayerPosition.South),
            };
            Apply(
                encoded,
                () => coordinator.GetSeatView(encoded.Table, (PlayerPosition)encoded.Seat),
                action =>
                {
                    var result = coordinator.Act(encoded.Table, (PlayerPosition)encoded.Seat, action);
                    if (result != BelotActResult.Ok)
                    {
                        throw new DurableGameStateReplayException(
                            $"Action sequence {encoded.Sequence} was rejected: {result}.");
                    }
                });

            tableRevisions[tableIndex]++;
            if (encoded.TableRevision != tableRevisions[tableIndex])
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {encoded.Sequence} has table revision {encoded.TableRevision}; expected {tableRevisions[tableIndex]}.");
            }

            var otherTableIndex = 1 - tableIndex;
            var beforeOther = beforeRound[otherTableIndex];
            var afterOther = coordinator.GetSeatView(otherTableIndex + 1, PlayerPosition.South);
            if (beforeOther.RoundNumber != afterOther.RoundNumber
                || beforeOther.IsMatchFinished != afterOther.IsMatchFinished)
            {
                tableRevisions[otherTableIndex]++;
            }
        }

        return coordinator;
    }

    internal static void Validate(DurableMultiplayerTranscriptDto transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ValidateSchema(transcript.SchemaVersion, "multiplayer transcript");
        ValidateFirstToPlay(transcript.FirstToPlay);
        ValidateHumanSeats(transcript.HumanSeats);
        ValidateDeals(transcript.Deals);
        ValidateActions(transcript.Actions, teamMatch: false);
    }

    internal static void Validate(DurableTeamMatchTranscriptDto transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ValidateSchema(transcript.SchemaVersion, "Team Match transcript");
        ValidateFirstToPlay(transcript.FirstToPlay);
        if (transcript.ScheduledDeals is < 4 or > 20)
        {
            throw new DurableGameStateReplayException("Team Match scheduledDeals must be from 4 to 20.");
        }

        ValidateDeals(transcript.Deals);
        ValidateActions(transcript.Actions, teamMatch: true);
    }

    private static void Apply(BelotMatch match, DurableGameActionDto encoded)
    {
        if (encoded.Table != 1)
        {
            throw new DurableGameStateReplayException("Ordinary multiplayer actions must target table 1.");
        }

        Apply(
            encoded,
            () => match.GetView((PlayerPosition)encoded.Seat),
            action =>
            {
                var result = match.Act((PlayerPosition)encoded.Seat, action);
                if (result != BelotActResult.Ok)
                {
                    throw new DurableGameStateReplayException(
                        $"Action sequence {encoded.Sequence} was rejected: {result}.");
                }
            });
    }

    private static void Apply(
        DurableGameActionDto encoded,
        Func<BelotSeatView> getView,
        Action<BelotAction> apply)
    {
        var view = getView();
        if (view.ToMove != (PlayerPosition)encoded.Seat)
        {
            throw new DurableGameStateReplayException(
                $"Action sequence {encoded.Sequence} belongs to {view.ToMove}; transcript says {(PlayerPosition)encoded.Seat}.");
        }

        var action = DecodeAction(encoded, view);
        apply(action);
    }

    private static BelotAction DecodeAction(DurableGameActionDto action, BelotSeatView view) =>
        action.Kind switch
        {
            DurableGameActionKind.Bid => view.Decision == BelotDecision.Bid
                ? BelotAction.Bid((BidType)action.Bid!.Value)
                : throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} is not a bid decision."),
            DurableGameActionKind.Announce => view.Decision == BelotDecision.Announce
                ? DecodeAnnouncements(action, view)
                : throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} is not an announcement decision."),
            DurableGameActionKind.PlayCard => view.Decision == BelotDecision.PlayCard
                ? DecodePlayCard(action, view)
                : throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} is not a card-play decision."),
            _ => throw new DurableGameStateReplayException(
                $"Action sequence {action.Sequence} has unsupported kind {action.Kind}."),
        };

    private static BelotAction DecodeAnnouncements(DurableGameActionDto action, BelotSeatView view)
    {
        var available = view.AvailableAnnounces.ToList();
        var announcements = new List<Announce>(action.Announcements!.Count);
        foreach (var encoded in action.Announcements)
        {
            var card = DecodeCard(encoded.Card);
            var type = (AnnounceType)encoded.Type;
            var offered = available.FindIndex(
                announcement => announcement.Type == type && announcement.Card == card);
            if (offered < 0)
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} contains an unoffered or duplicate declaration.");
            }

            available.RemoveAt(offered);
            announcements.Add(new Announce(type, card));
        }

        return BelotAction.Declare(announcements);
    }

    private static BelotAction DecodePlayCard(DurableGameActionDto action, BelotSeatView view)
    {
        var card = DecodeCard(action.Card!);
        if (!view.PlayableCards.Contains(card)
            || (action.Belote && !view.BeloteCards.Contains(card)))
        {
            throw new DurableGameStateReplayException(
                $"Action sequence {action.Sequence} contains an illegal card or belote claim.");
        }

        return BelotAction.PlayCard(card, action.Belote);
    }

    private static Card DecodeCard(DurableGameCardDto card)
    {
        if (card is null
            || card.Suit is < byte.MinValue or > byte.MaxValue
            || card.Type is < byte.MinValue or > byte.MaxValue
            || !Enum.IsDefined((CardSuit)card.Suit)
            || !Enum.IsDefined((CardType)card.Type))
        {
            throw new DurableGameStateReplayException("A replay card has an unsupported suit or type.");
        }

        return Card.GetCard((CardSuit)card.Suit, (CardType)card.Type);
    }

    private static Dictionary<int, Card[]> DecodeDeals(IReadOnlyList<DurableCanonicalDealDto> deals)
    {
        var decoded = new Dictionary<int, Card[]>(deals.Count);
        foreach (var deal in deals)
        {
            decoded.Add(deal.DealNumber, deal.Cards.Select(DecodeCard).ToArray());
        }

        return decoded;
    }

    private static T Deserialize<T>(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            ValidateUniqueProperties(document.RootElement);
            return JsonSerializer.Deserialize<T>(json, JsonOptions)
                ?? throw new DurableGameStateReplayException("The transcript JSON cannot be null.");
        }
        catch (JsonException exception)
        {
            throw new DurableGameStateReplayException("The transcript JSON is malformed or unsupported.", exception);
        }
    }

    private static void ValidateUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ValidateUniqueProperties(item);
            }

            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                throw new DurableGameStateReplayException(
                    $"The transcript JSON repeats property '{property.Name}'.");
            }

            ValidateUniqueProperties(property.Value);
        }
    }

    private static void Start(BelotMatch match)
    {
        try
        {
            match.Start();
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or ArgumentOutOfRangeException
                                          or InvalidOperationException)
        {
            throw new DurableGameStateReplayException("The transcript cannot initialize its first deal.", exception);
        }
    }

    private static void ValidateSchema(int schemaVersion, string record)
    {
        if (schemaVersion != SchemaVersion)
        {
            throw new DurableGameStateReplayException(
                $"{record} schema version {schemaVersion} is unsupported; expected {SchemaVersion}.");
        }
    }

    private static void ValidateFirstToPlay(PlayerPosition firstToPlay)
    {
        if (firstToPlay is not (PlayerPosition.South or PlayerPosition.East
                                or PlayerPosition.North or PlayerPosition.West))
        {
            throw new DurableGameStateReplayException("The first-to-play value must be one absolute seat.");
        }
    }

    private static void ValidateHumanSeats(PlayerPosition humanSeats)
    {
        const PlayerPosition seats =
            PlayerPosition.South | PlayerPosition.East | PlayerPosition.North | PlayerPosition.West;
        if ((humanSeats & ~seats) != 0)
        {
            throw new DurableGameStateReplayException("Human seats contain an unsupported seat.");
        }
    }

    private static void ValidateDeals(IReadOnlyList<DurableCanonicalDealDto>? deals)
    {
        if (deals is null || deals.Count == 0)
        {
            throw new DurableGameStateReplayException("At least one canonical deal is required.");
        }

        for (var index = 0; index < deals.Count; index++)
        {
            var deal = deals[index]
                ?? throw new DurableGameStateReplayException($"Canonical deal {index + 1} is null.");
            ValidateSchema(deal.SchemaVersion, $"canonical deal {index + 1}");
            if (deal.DealNumber != index + 1)
            {
                throw new DurableGameStateReplayException(
                    "Canonical deals must be unique and ordered contiguously from deal 1.");
            }

            if (deal.Cards is null || deal.Cards.Count != 32)
            {
                throw new DurableGameStateReplayException(
                    $"Canonical deal {deal.DealNumber} must contain exactly 32 cards.");
            }

            var decoded = new HashSet<Card>();
            foreach (var card in deal.Cards)
            {
                if (!decoded.Add(DecodeCard(card)))
                {
                    throw new DurableGameStateReplayException(
                        $"Canonical deal {deal.DealNumber} contains a duplicate card.");
                }
            }
        }
    }

    private static void ValidateActions(
        IReadOnlyList<DurableGameActionDto>? actions,
        bool teamMatch)
    {
        if (actions is null)
        {
            throw new DurableGameStateReplayException("The action journal cannot be null.");
        }

        long expectedSequence = 1;
        long[] tableRevisions = { 0, 0 };
        foreach (var action in actions)
        {
            if (action is null || action.SchemaVersion != SchemaVersion)
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {expectedSequence} is null or has an unsupported schema version.");
            }

            if (action.Sequence != expectedSequence++)
            {
                throw new DurableGameStateReplayException(
                    "Action sequences must be unique and ordered contiguously from 1.");
            }

            if (action.Table is < 1 or > 2 || (!teamMatch && action.Table != 1))
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} has an invalid table.");
            }

            if (!IsSingleSeat(action.Seat))
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} must name one absolute seat.");
            }

            if (action.TableRevision < 1)
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} has an invalid table revision.");
            }

            tableRevisions[action.Table - 1]++;
            if (action.TableRevision < tableRevisions[action.Table - 1])
            {
                throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} is not in table revision order.");
            }

            ValidateActionShape(action);
        }
    }

    private static void ValidateActionShape(DurableGameActionDto action)
    {
        switch (action.Kind)
        {
            case DurableGameActionKind.Bid:
                if (!action.Bid.HasValue
                    || action.Bid.Value is < byte.MinValue or > byte.MaxValue
                    || !Enum.IsDefined((BidType)action.Bid.Value)
                    || action.Announcements is not null
                    || action.Card is not null
                    || action.Belote)
                {
                    throw new DurableGameStateReplayException(
                        $"Action sequence {action.Sequence} has a malformed bid.");
                }

                break;
            case DurableGameActionKind.Announce:
                if (action.Bid.HasValue
                    || action.Announcements is null
                    || action.Card is not null
                    || action.Belote
                    || action.Announcements.Any(announcement =>
                        announcement is null
                        || announcement.Type is < byte.MinValue or > byte.MaxValue
                        || !Enum.IsDefined((AnnounceType)announcement.Type)))
                {
                    throw new DurableGameStateReplayException(
                        $"Action sequence {action.Sequence} has malformed announcements.");
                }

                foreach (var announcement in action.Announcements)
                {
                    DecodeCard(announcement.Card);
                }

                break;
            case DurableGameActionKind.PlayCard:
                if (action.Bid.HasValue
                    || action.Announcements is not null
                    || action.Card is null)
                {
                    throw new DurableGameStateReplayException(
                        $"Action sequence {action.Sequence} has a malformed card play.");
                }

                DecodeCard(action.Card);
                break;
            default:
                throw new DurableGameStateReplayException(
                    $"Action sequence {action.Sequence} has unsupported action kind {action.Kind}.");
        }
    }

    private static bool IsSingleSeat(int seat) =>
        seat is (int)PlayerPosition.South
            or (int)PlayerPosition.East
            or (int)PlayerPosition.North
            or (int)PlayerPosition.West;
}

namespace Belot.WebApi;

using System.Security.Claims;

using Belot.Engine.Players;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

/// <summary>One human member's public lobby information.</summary>
public sealed record MultiplayerV2MemberResponse(string? DisplayName, bool IsYou, bool IsHost, PlayerPosition? Seat, bool IsReady);

/// <summary>One bot assignment in an absolute seat.</summary>
public sealed record MultiplayerV2BotResponse(PlayerPosition Seat, string ProfileId);

/// <summary>Lobby information visible to an authenticated member.</summary>
public sealed record MultiplayerV2LobbyResponse(
    string RoomId,
    MultiplayerRoomStatus Status,
    bool IsHost,
    int MaximumHumanPlayers,
    DateTimeOffset ExpiresAt,
    bool IsGameAvailable,
    IReadOnlyList<MultiplayerV2MemberResponse> Players,
    IReadOnlyList<MultiplayerV2BotResponse> Bots);

/// <summary>Newly created lobby and its one-time invitation credentials.</summary>
public sealed record CreateMultiplayerV2LobbyResponse(MultiplayerV2LobbyResponse Lobby, string Pin, string LinkToken)
{
    public override string ToString() => nameof(CreateMultiplayerV2LobbyResponse);
}

/// <summary>Exactly one invitation credential, supplied in the body and never in a URL.</summary>
public sealed record RedeemMultiplayerV2InvitationRequest(string? Pin, string? LinkToken)
{
    public override string ToString() => nameof(RedeemMultiplayerV2InvitationRequest);
}

/// <summary>Choose an absolute seat, or null to vacate it.</summary>
public sealed record MultiplayerV2SeatRequest
{
    /// <summary>The absolute seat, or null to vacate it.</summary>
    public required PlayerPosition? Seat { get; init; }
}

/// <summary>Set the authenticated member's readiness.</summary>
public sealed record MultiplayerV2ReadyRequest(bool? IsReady);

/// <summary>Assign a bot profile to a seat, or null to remove it.</summary>
public sealed record MultiplayerV2BotRequest
{
    /// <summary>The absolute seat.</summary>
    public required PlayerPosition? Seat { get; init; }

    /// <summary>The bot profile, or null to remove it.</summary>
    public required string? ProfileId { get; init; }
}

/// <summary>New invitation credentials returned only to the host after rotation.</summary>
public sealed record MultiplayerV2InvitationResponse(string Pin, string LinkToken)
{
    public override string ToString() => nameof(MultiplayerV2InvitationResponse);
}

/// <summary>Started lobby and whether initial bot automation needs recovery.</summary>
public sealed record MultiplayerV2StartResponse(MultiplayerV2LobbyResponse Lobby, bool AutomationPending);

/// <summary>One safe Team Match seat address.</summary>
public sealed record TeamMatchV2SeatAddressResponse(int Table, PlayerPosition Seat);

/// <summary>Minimal seat information available before Team Match admission.</summary>
public sealed record TeamMatchV2InvitationPreviewResponse(
    string MatchId,
    IReadOnlyList<TeamMatchV2SeatAddressResponse> SelectableSeats,
    TeamMatchV2SeatAddressResponse? YourReservation,
    TeamMatchV2SeatAddressResponse? YourSeat);

/// <summary>One safe Team Match seat projection.</summary>
public sealed record TeamMatchV2SeatResponse(
    int Table,
    PlayerPosition Seat,
    int TeamNumber,
    bool IsOccupied,
    bool IsHost,
    bool IsYou,
    bool IsReserved,
    bool ReservedForYou,
    string? BotProfileId,
    string? DisplayName);

/// <summary>Authoritative Team Match lobby lifecycle state.</summary>
public enum TeamMatchV2LifecycleState
{
    Waiting,
    Starting,
    Started,
    Completed,
    Cancelled,
    Expired,
}

/// <summary>Team Match lobby information visible to an admitted member.</summary>
public sealed record TeamMatchV2LobbyResponse(
    string MatchId,
    string Name,
    string? Description,
    string Team1Name,
    string Team2Name,
    int ScheduledDeals,
    bool BarometerEnabled,
    bool IsStarted,
    TeamMatchV2LifecycleState LifecycleState,
    DateTimeOffset WaitingDeadlineAt,
    TeamMatchV2SeatAddressResponse YourSeat,
    IReadOnlyList<TeamMatchV2SeatResponse> Seats);

/// <summary>Newly created Team Match and its one-time invitation credentials.</summary>
public sealed record CreateTeamMatchV2Response(
    TeamMatchV2LobbyResponse Lobby,
    string Pin,
    string LinkToken)
{
    public override string ToString() => nameof(CreateTeamMatchV2Response);
}

/// <summary>Result of resuming Team Match bot automation.</summary>
public sealed record TeamMatchV2BotResumeResponse(bool Resumed);

/// <summary>Exactly one Team Match invitation credential, sent only in a request body.</summary>
public sealed record TeamMatchV2InvitationRequest(string? Pin, string? LinkToken)
{
    public override string ToString() => nameof(TeamMatchV2InvitationRequest);
}

/// <summary>Credential and selected Team Match table/seat for admission.</summary>
public sealed class TeamMatchV2AdmissionRequest
{
    public string? Pin { get; init; }

    public string? LinkToken { get; init; }

    public int? Table { get; init; }

    public PlayerPosition? Seat { get; init; }

    public override string ToString() => nameof(TeamMatchV2AdmissionRequest);
}

internal sealed class MultiplayerV2Options
{
    public const string SectionName = "Multiplayer:V2";

    public bool Enabled { get; set; }

    public int RedemptionUserPerMinute { get; set; } = 5;

    public int RedemptionUserPerHour { get; set; } = 30;

    public int RedemptionIpPerMinute { get; set; } = 30;

    public int RedemptionIpPerHour { get; set; } = 120;

    public int CreationUserPerMinute { get; set; } = 5;

    public int CreationUserPerHour { get; set; } = 30;

    public int CreationIpPerMinute { get; set; } = 30;

    public int CreationIpPerHour { get; set; } = 120;

    public int MutationUserPerMinute { get; set; } = 60;

    public int MutationUserPerHour { get; set; } = 600;

    public int MutationIpPerMinute { get; set; } = 120;

    public int MutationIpPerHour { get; set; } = 1200;

    public int MaximumPartitions { get; set; } = 10000;

    public bool ValidLimits() =>
        new[] { this.RedemptionUserPerMinute, this.RedemptionUserPerHour, this.RedemptionIpPerMinute, this.RedemptionIpPerHour,
            this.CreationUserPerMinute, this.CreationUserPerHour, this.CreationIpPerMinute, this.CreationIpPerHour,
            this.MutationUserPerMinute, this.MutationUserPerHour, this.MutationIpPerMinute, this.MutationIpPerHour }
            .All(limit => limit is >= 1 and <= 10000)
        && this.MaximumPartitions is >= 2 and <= 100000;
}

internal sealed class TeamMatchV2Options
{
    public const string SectionName = "TeamMatch:V2";

    public bool Enabled { get; set; }

    public int IngressIpPerMinute { get; set; } = 600;

    public int IngressIpPerHour { get; set; } = 30000;

    public int IngressConcurrencyLimit { get; set; } = 32;

    public int GameplayReadUserPerMinute { get; set; } = 60;

    public int GameplayReadUserPerHour { get; set; } = 3600;

    public int GameplayActionUserPerMinute { get; set; } = 120;

    public int GameplayActionUserPerHour { get; set; } = 7200;

    public int MaximumPartitions { get; set; } = 10000;

    public bool ValidLimits() =>
        new[]
        {
            this.IngressIpPerMinute,
            this.IngressConcurrencyLimit,
            this.GameplayReadUserPerMinute,
            this.GameplayActionUserPerMinute,
        }.All(limit => limit is >= 1 and <= 10000)
        && new[]
        {
            this.IngressIpPerHour,
            this.GameplayReadUserPerHour,
            this.GameplayActionUserPerHour,
        }.All(limit => limit is >= 1 and <= 100000)
        && this.MaximumPartitions is >= 2 and <= 100000;
}

internal enum MultiplayerV2RateKind
{
    Create,
    Redeem,
    Mutate,
}

internal sealed record MultiplayerV2RateMetadata(MultiplayerV2RateKind Kind);

internal enum TeamMatchV2RateKind
{
    Read,
    Action,
}

internal sealed record TeamMatchV2RateMetadata(TeamMatchV2RateKind Kind);

internal static class TeamMatchV2LobbyEndpoints
{
    public static void MapTeamMatchV2LobbyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Map(endpoints.MapGroup("/api/team-matches/v2")
            .RequireAuthorization("Multiplayer"));
    }

    private static void Map(RouteGroupBuilder group)
    {
        group.MapPost("", CreateAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Create))
            .WithSummary("Create a registry-managed Team Match lobby")
            .Produces<CreateTeamMatchV2Response>(201)
            .Produces(400).Produces(401).Produces(429).Produces(503);
        group.MapPost("/invitations/preview", PreviewAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Redeem))
            .WithSummary("Preview selectable seats with a PIN or link token")
            .Produces<TeamMatchV2InvitationPreviewResponse>()
            .Produces(400).Produces(401).Produces(404).Produces(429);
        group.MapPost("/invitations/redeem", RedeemAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Redeem))
            .WithSummary("Admit to a selected Team Match table and seat")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(400).Produces(401).Produces(404).Produces(409).Produces(429);
        group.MapGet("/{matchId}", GetAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Read))
            .WithSummary("Get a member-scoped Team Match lobby")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(401).Produces(404);
        group.MapPost("/{matchId}/seat", MoveAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Move to another waiting Team Match seat")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost("/{matchId}/bots", SetBotAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Assign, change or remove a Team Match bot (host only)")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost("/{matchId}/reservations", ReserveAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Reserve or release a named Team Match seat (host only)")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost("/{matchId}/invitations/rotate", RotateAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Regenerate the Team Match invitation (host only)")
            .Produces<MultiplayerV2InvitationResponse>()
            .Produces(401).Produces(403).Produces(404).Produces(409)
            .Produces(429).Produces(503);
        group.MapPost("/{matchId}/start", StartAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Start the registry-managed Team Match (host only)")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(401).Produces(403).Produces(404).Produces(409)
            .Produces(429);
        group.MapPost("/{matchId}/cancel", CancelAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Cancel the waiting Team Match (host only)")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(401).Produces(403).Produces(404).Produces(409)
            .Produces(429);
        group.MapGet("/invitations", ListInvitationsAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Read))
            .WithSummary("List private Team Match V2 invitations for the caller")
            .Produces<IReadOnlyList<TeamMatchReplacementInvitationDto>>()
            .Produces(401).Produces(403);
        group.MapPost(
                "/{matchId}/invitations/{invitationId}/accept",
                AcceptInvitationAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Accept an exact-recipient Team Match V2 invitation")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(401).Produces(403).Produces(404).Produces(409)
            .Produces(429);
        group.MapGet("/{matchId}/notices", GetNoticesAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Read))
            .WithSummary("Get private Team Match removal notices")
            .Produces<IReadOnlyList<TeamMatchRemovalNoticeDto>>()
            .Produces(401).Produces(403).Produces(404);
        group.MapGet("/{matchId}/organizer", GetOrganizerAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Read))
            .WithSummary("Get the organizer's public Team Match overview")
            .Produces<TeamMatchOrganizerOverviewDto>()
            .Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapGet("/{matchId}/results", GetResultsAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Read))
            .WithSummary("Get server-approved Team Match results for a member")
            .Produces<TeamMatchResultsView>()
            .Produces(401).Produces(403).Produces(404).Produces(409);
        group.MapPost("/{matchId}/reports", ReportInactiveAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Report an inactive Team Match participant")
            .Produces<TeamMatchReportDto>(202)
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost("/{matchId}/organizer/kick", KickAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Remove a live Team Match participant (host only)")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost(
                "/{matchId}/organizer/invite-replacement",
                InviteReplacementAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Invite a named live replacement (host only)")
            .Produces<TeamMatchReplacementInvitationDto>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost(
                "/{matchId}/organizer/assign-replacement-bot",
                AssignReplacementBotAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Assign a bot to a vacant live seat (host only)")
            .Produces<TeamMatchV2LobbyResponse>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapGet("/{matchId}/game", GetGameAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Read))
            .WithSummary("Get a private Team Match V2 seat snapshot")
            .Produces<TeamMatchGameSnapshotDto>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409);
        group.MapPost("/{matchId}/game/actions", SubmitActionAsync)
            .WithMetadata(new TeamMatchV2RateMetadata(
                TeamMatchV2RateKind.Action))
            .WithSummary("Submit a revision-checked Team Match V2 action")
            .Produces<TeamMatchGameSnapshotDto>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
        group.MapPost("/{matchId}/game/bots/resume", ResumeBotsAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(
                MultiplayerV2RateKind.Mutate))
            .WithSummary("Resume Team Match V2 bot automation")
            .Produces<TeamMatchV2BotResumeResponse>()
            .Produces(400).Produces(401).Produces(403).Produces(404)
            .Produces(409).Produces(429);
    }

    private static async Task<IResult> CreateAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateTeamMatchRequest? request,
        ClaimsPrincipal caller,
        TeamMatchCoordinatedCreationService creation,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var result = await creation.CreateAsync(
            UserId(caller),
            request ?? new CreateTeamMatchRequest(),
            cancellationToken);
        return result.Status switch
        {
            TeamMatchCreationStatus.Success when
                result.Invitation is { IsIssued: true } issued =>
                    Results.Created(
                        $"/api/team-matches/v2/{result.Lobby!.MatchId}",
                        new CreateTeamMatchV2Response(
                            await ProjectAsync(
                                GetSnapshot(
                                    result.Lobby.MatchId,
                                    caller,
                                    rooms)
                                ?? throw new InvalidOperationException(
                                    "A created Team Match could not be read."),
                                caller,
                                rooms,
                                names,
                                cancellationToken),
                            issued.Code!,
                            issued.LinkToken!)),
            TeamMatchCreationStatus.Invalid =>
                Results.BadRequest(new ApiError(
                    result.Error ?? "Invalid Team Match request.")),
            TeamMatchCreationStatus.AllocationFailed =>
                Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            _ => throw new InvalidOperationException(
                "Unexpected coordinated Team Match creation result."),
        };
    }

    private static async Task<IResult> PreviewAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]
        TeamMatchV2InvitationRequest? request,
        ClaimsPrincipal caller,
        TeamMatchCoordinatedAdmissionService admission,
        CancellationToken cancellationToken)
    {
        var credential = ValidateCredential(request);
        if (credential.Error is not null)
        {
            return credential.Error;
        }

        var result = await admission.PreviewAsync(
            UserId(caller),
            credential.Value,
            credential.IsCode,
            cancellationToken);
        return AdmissionPreviewResult(result);
    }

    private static async Task<IResult> RedeemAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]
        TeamMatchV2AdmissionRequest? request,
        ClaimsPrincipal caller,
        TeamMatchCoordinatedAdmissionService admission,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var credential = request is null
            ? (Value: null, IsCode: false, Error: Results.BadRequest(
                new ApiError("Provide exactly one invitation credential.")))
            : ValidateCredential(
                new TeamMatchV2InvitationRequest(request.Pin, request.LinkToken));
        if (credential.Error is not null)
        {
            return credential.Error;
        }

        if (request!.Table is null
            || request.Seat is null
            || !TeamMatchLobbyService.IsValidSeat(
                request.Table.Value,
                request.Seat.Value))
        {
            return Results.BadRequest(new ApiError(
                "Choose a valid table and compass seat."));
        }

        var result = await admission.AdmitAsync(
            UserId(caller),
            credential.Value,
            credential.IsCode,
            request.Table.Value,
            request.Seat.Value,
            cancellationToken);
        if (result.Status != TeamMatchInvitationAdmissionStatus.Success)
        {
            return AdmissionResult(result);
        }

        var snapshot = GetSnapshot(
            result.Preview!.MatchId,
            caller,
            rooms)
            ?? throw new InvalidOperationException(
                "An admitted Team Match member could not read the lobby.");

        return Results.Ok(await ProjectAsync(
            snapshot,
            caller,
            rooms,
            names,
            cancellationToken));
    }

    private static async Task<IResult> GetAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var result = GetSnapshot(
            matchId,
            caller,
            rooms);
        return result is not null
            ? Results.Ok(await ProjectAsync(
                result,
                caller,
                rooms,
                names,
                cancellationToken))
            : Results.NotFound(new ApiError("Team Match not found."));
    }

    private static IResult AdmissionPreviewResult(
        TeamMatchInvitationAdmissionResult result) =>
        result.Status == TeamMatchInvitationAdmissionStatus.Success
            ? Results.Ok(Project(result.Preview!))
            : AdmissionResult(result);

    private static IResult AdmissionResult(
        TeamMatchInvitationAdmissionResult result) =>
        result.Status switch
        {
            TeamMatchInvitationAdmissionStatus.Invalid =>
                Results.BadRequest(new ApiError(
                    "Choose a valid table and compass seat.")),
            TeamMatchInvitationAdmissionStatus.NotFound =>
                Results.NotFound(new ApiError(
                    "Team Match invitation unavailable.")),
            TeamMatchInvitationAdmissionStatus.Conflict =>
                Results.Conflict(new ApiError(
                    "The selected Team Match seat is unavailable.")),
            _ => throw new InvalidOperationException(
                "Unexpected Team Match invitation admission result."),
        };

    private static async Task<IResult> MoveAsync(
        string matchId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]
        MoveTeamMatchSeatRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var snapshot = GetSnapshot(matchId, caller, rooms);
        if (snapshot is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        return await MutationAsync(
            matchId,
            rooms.Move(matchId, UserId(caller), request),
            caller,
            rooms,
            names,
            cancellationToken);
    }

    private static async Task<IResult> SetBotAsync(
        string matchId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]
        SetTeamMatchBotRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var snapshot = GetSnapshot(matchId, caller, rooms);
        if (snapshot is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        if (!IsHost(snapshot))
        {
            return Results.Forbid();
        }

        return await MutationAsync(
            matchId,
            rooms.SetBot(matchId, UserId(caller), request),
            caller,
            rooms,
            names,
            cancellationToken);
    }

    private static async Task<IResult> ReserveAsync(
        string matchId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]
        ReserveTeamMatchSeatRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var snapshot = GetSnapshot(matchId, caller, rooms);
        if (snapshot is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        if (!IsHost(snapshot))
        {
            return Results.Forbid();
        }

        return await MutationAsync(
            matchId,
            rooms.Reserve(matchId, UserId(caller), request),
            caller,
            rooms,
            names,
            cancellationToken);
    }

    private static async Task<IResult> RotateAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        TeamMatchCoordinatedRotationService rotation,
        CancellationToken cancellationToken)
    {
        if (GetSnapshot(matchId, caller, rooms) is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        var result = await rotation.RotateAsync(
            matchId,
            UserId(caller),
            cancellationToken);
        return result.Status switch
        {
            TeamMatchInvitationRotationStatus.Success when
                result.Invitation is { IsIssued: true } issued =>
                    Results.Ok(new MultiplayerV2InvitationResponse(
                        issued.Code!,
                        issued.LinkToken!)),
            TeamMatchInvitationRotationStatus.Invalid =>
                Results.BadRequest(new ApiError(
                    result.Error ?? "Invalid Team Match invitation request.")),
            TeamMatchInvitationRotationStatus.Forbidden =>
                Results.Forbid(),
            TeamMatchInvitationRotationStatus.NotFound =>
                Results.NotFound(new ApiError("Team Match not found.")),
            TeamMatchInvitationRotationStatus.Conflict =>
                Results.Conflict(new ApiError(
                    result.Error ?? "The Team Match state has changed.")),
            TeamMatchInvitationRotationStatus.AllocationFailed =>
                Results.StatusCode(
                    StatusCodes.Status503ServiceUnavailable),
            _ => throw new InvalidOperationException(
                "Unexpected Team Match invitation rotation result."),
        };
    }

    private static async Task<IResult> StartAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        TeamMatchCoordinatedStartService start,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        if (GetSnapshot(matchId, caller, rooms) is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        return await MutationAsync(
            matchId,
            await start.StartAsync(
                matchId,
                UserId(caller),
                cancellationToken),
            caller,
            rooms,
            names,
            cancellationToken);
    }

    private static async Task<IResult> CancelAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        TeamMatchCoordinatedLifecycleService lifecycle,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        if (GetSnapshot(matchId, caller, rooms) is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        var result = await lifecycle.CancelAsync(
            matchId,
            UserId(caller),
            cancellationToken);
        if (result.Status == TeamMatchTerminalStatus.Success)
        {
            return await ProjectResultAsync(
                matchId,
                caller,
                rooms,
                names,
                cancellationToken);
        }

        return result.Status switch
        {
            TeamMatchTerminalStatus.Forbidden => Results.Forbid(),
            TeamMatchTerminalStatus.NotFound =>
                Results.NotFound(new ApiError("Team Match not found.")),
            TeamMatchTerminalStatus.Conflict =>
                Results.Conflict(new ApiError(
                    result.Error ?? "The Team Match state has changed.")),
            _ => throw new InvalidOperationException(
                "Unexpected Team Match cancellation result."),
        };
    }

    private static IResult ListInvitationsAsync(
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms) =>
        HostResult(
            rooms.ListRegistryManagedV2Invitations(UserId(caller)),
            result => Results.Ok(result.Invitations));

    private static async Task<IResult> AcceptInvitationAsync(
        string matchId,
        string invitationId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        TeamMatchCoordinatedNamedInvitationService invitations,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var target = RequireRegistryManagedV2(matchId, rooms);
        if (target is not null)
        {
            return target;
        }

        var result = await invitations.AcceptAsync(
            matchId,
            UserId(caller),
            invitationId,
            cancellationToken);
        if (result.Status != TeamMatchLobbyStatus.Success)
        {
            return HostError(result);
        }

        return await ProjectHostLobbyAsync(
            matchId,
            caller,
            rooms,
            names,
            cancellationToken);
    }

    private static IResult GetNoticesAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedV2(matchId, rooms);
        return target ?? HostResult(
            rooms.GetRemovalNotices(matchId, UserId(caller)),
            result => Results.Ok(result.Notices));
    }

    private static async Task<IResult> GetOrganizerAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        if (target is not null)
        {
            return target;
        }

        var result = rooms.GetOrganizerOverview(
            matchId,
            UserId(caller));
        if (result.Status != TeamMatchLobbyStatus.Success)
        {
            return HostError(result);
        }

        var owners = rooms.GetMemberOwnerIds(
            matchId,
            UserId(caller));
        var displayNames = owners is { Count: > 0 }
            ? await names.ResolveAsync(
                owners.Values.Distinct(StringComparer.Ordinal).ToArray(),
                cancellationToken)
            : new Dictionary<string, string?>(
                StringComparer.Ordinal);
        var overview = result.Overview!;
        return Results.Ok(overview with
        {
            Tables = overview.Tables.Select(table =>
                table with
                {
                    Seats = table.Seats.Select(seat =>
                        owners is not null
                        && owners.TryGetValue(
                            (seat.Table, seat.Seat),
                            out var ownerId)
                        && displayNames.TryGetValue(
                            ownerId,
                            out var displayName)
                            ? seat with
                            {
                                DisplayName = displayName,
                            }
                            : seat).ToArray(),
                }).ToArray(),
        });
    }

    private static IResult GetResultsAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        return target ?? HostResult(
            rooms.GetMemberResults(matchId, UserId(caller)),
            result => Results.Ok(result.Results));
    }

    private static IResult ReportInactiveAsync(
        string matchId,
        TeamMatchInactivityReportRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        return target ?? HostResult(
            rooms.ReportInactive(
                matchId,
                UserId(caller),
                request),
            result => Results.Accepted(
                $"/api/team-matches/v2/{matchId}/organizer",
                result.Report));
    }

    private static async Task<IResult> KickAsync(
        string matchId,
        KickTeamMatchPlayerRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        if (target is not null)
        {
            return target;
        }

        var result = rooms.KickRegistryManagedLive(
            matchId,
            UserId(caller),
            request);
        return result.Status == TeamMatchLobbyStatus.Success
            ? await ProjectHostLobbyAsync(
                matchId,
                caller,
                rooms,
                names,
                cancellationToken)
            : HostError(result);
    }

    private static IResult InviteReplacementAsync(
        string matchId,
        InviteTeamMatchReplacementRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        return target ?? HostResult(
            rooms.InviteRegistryManagedLiveReplacement(
                matchId,
                UserId(caller),
                request),
            result => Results.Ok(result.Invitation));
    }

    private static async Task<IResult> AssignReplacementBotAsync(
        string matchId,
        AssignTeamMatchReplacementBotRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        if (target is not null)
        {
            return target;
        }

        var result = rooms.AssignRegistryManagedLiveReplacementBot(
            matchId,
            UserId(caller),
            request);
        return result.Status == TeamMatchLobbyStatus.Success
            ? await ProjectHostLobbyAsync(
                matchId,
                caller,
                rooms,
                names,
                cancellationToken)
            : HostError(result);
    }

    private static IResult GetGameAsync(
        string matchId,
        int? afterSequence,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        return target ?? HostResult(
            rooms.GetPrivateGame(
                matchId,
                UserId(caller),
                afterSequence),
            result => Results.Ok(result.Game));
    }

    private static IResult SubmitActionAsync(
        string matchId,
        TeamMatchHumanActionRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        return target ?? HostResult(
            rooms.SubmitHumanAction(
                matchId,
                UserId(caller),
                request),
            result => Results.Ok(result.Game));
    }

    private static IResult ResumeBotsAsync(
        string matchId,
        ResumeTeamMatchBotsRequest? request,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms)
    {
        var target = RequireRegistryManagedMember(
            matchId,
            caller,
            rooms);
        return target ?? HostResult(
            rooms.ResumeAssignedBots(
                matchId,
                UserId(caller),
                request?.Table ?? 0),
            _ => Results.Ok(
                new TeamMatchV2BotResumeResponse(true)));
    }

    private static IResult HostResult(
        TeamMatchHostResult result,
        Func<TeamMatchHostResult, IResult> success) =>
        result.Status == TeamMatchLobbyStatus.Success
            ? success(result)
            : HostError(result);

    private static IResult HostError(
        TeamMatchHostResult result) =>
        result.Status switch
        {
            TeamMatchLobbyStatus.Invalid =>
                Results.BadRequest(new ApiError(
                    result.Error ?? "Invalid Team Match request.")),
            TeamMatchLobbyStatus.Forbidden => Results.Forbid(),
            TeamMatchLobbyStatus.NotFound =>
                Results.NotFound(new ApiError(
                    "Team Match not found.")),
            TeamMatchLobbyStatus.Conflict =>
                Results.Conflict(new ApiError(
                    result.Error ?? "The Team Match state changed.")),
            _ => throw new InvalidOperationException(
                "Unexpected Team Match host result."),
        };

    private static async Task<IResult> ProjectHostLobbyAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var snapshot = GetSnapshot(matchId, caller, rooms);
        return snapshot is null
            ? Results.NotFound(new ApiError("Team Match not found."))
            : Results.Ok(await ProjectAsync(
                snapshot,
                caller,
                rooms,
                names,
                cancellationToken));
    }

    private static IResult? RequireRegistryManagedV2(
        string matchId,
        TeamMatchLobbyService rooms) =>
        rooms.IsRegistryManaged(matchId)
            ? null
            : Results.NotFound(new ApiError(
                "Team Match not found."));

    private static IResult? RequireRegistryManagedMember(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms) =>
        RequireRegistryManagedV2(matchId, rooms)
        ?? (GetSnapshot(matchId, caller, rooms) is null
            ? Results.NotFound(new ApiError("Team Match not found."))
            : null);

    private static async Task<IResult> MutationAsync(
        string matchId,
        TeamMatchLobbyResult result,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken) =>
        result.Status == TeamMatchLobbyStatus.Success
            ? await ProjectResultAsync(
                matchId,
                caller,
                rooms,
                names,
                cancellationToken)
            : result.Status switch
            {
                TeamMatchLobbyStatus.Invalid =>
                    Results.BadRequest(new ApiError(
                        result.Error ?? "Invalid Team Match request.")),
                TeamMatchLobbyStatus.Forbidden => Results.Forbid(),
                TeamMatchLobbyStatus.NotFound =>
                    Results.NotFound(new ApiError("Team Match not found.")),
                TeamMatchLobbyStatus.Conflict =>
                    Results.Conflict(new ApiError(
                        result.Error ?? "The Team Match state has changed.")),
                _ => throw new InvalidOperationException(
                    "Unexpected Team Match lobby mutation result."),
            };

    private static async Task<IResult> ProjectResultAsync(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider names,
        CancellationToken cancellationToken)
    {
        var snapshot = GetSnapshot(
            matchId,
            caller,
            rooms);
        if (snapshot is null)
        {
            return Results.NotFound(new ApiError("Team Match not found."));
        }

        return Results.Ok(await ProjectAsync(
            snapshot,
            caller,
            rooms,
            names,
            cancellationToken));
    }

    private static TeamMatchV2InvitationPreviewResponse Project(
        TeamMatchSeatPreview preview) =>
        new(
            preview.MatchId,
            preview.SelectableSeats.Select(Project).ToArray(),
            preview.YourReservation is null
                ? null
                : Project(preview.YourReservation),
            preview.YourSeat is null ? null : Project(preview.YourSeat));

    private static TeamMatchV2SeatAddressResponse Project(
        TeamMatchSeatAddress address) =>
        new(address.Table, address.Seat);

    private static async Task<TeamMatchV2LobbyResponse> ProjectAsync(
        TeamMatchV2LobbySnapshot snapshot,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms,
        IProfileDisplayNameProvider profiles,
        CancellationToken cancellationToken)
    {
        var lobby = snapshot.Lobby;
        var owners = rooms.GetMemberOwnerIds(lobby.MatchId, UserId(caller));
        var resolved = owners is { Count: > 0 }
            ? await profiles.ResolveAsync(
                owners.Values.Distinct(StringComparer.Ordinal).ToArray(),
                cancellationToken)
            : new Dictionary<string, string?>(StringComparer.Ordinal);
        var seats = lobby.Seats.Select(seat =>
        {
            string? ownerId = null;
            var ownerFound = owners?.TryGetValue(
                (seat.Table, seat.Seat),
                out ownerId) == true;
            return new TeamMatchV2SeatResponse(
                seat.Table,
                seat.Seat,
                seat.TeamNumber,
                seat.IsOccupied,
                seat.IsHost,
                seat.IsYou,
                seat.IsReserved,
                seat.ReservedForYou,
                seat.BotProfileId,
                ownerFound && resolved.TryGetValue(ownerId!, out var displayName)
                    ? displayName
                    : seat.DisplayName);
        }).ToArray();
        return new TeamMatchV2LobbyResponse(
            lobby.MatchId,
            lobby.Name,
            lobby.Description,
            lobby.Team1Name,
            lobby.Team2Name,
            lobby.ScheduledDeals,
            lobby.BarometerEnabled,
            lobby.IsStarted,
            Project(snapshot.LifecycleState),
            snapshot.WaitingDeadlineAt,
            Project(lobby.YourSeat),
            seats);
    }

    private static TeamMatchV2LifecycleState Project(
        TeamMatchLobbyLifecycleState state) =>
        state switch
        {
            TeamMatchLobbyLifecycleState.Waiting =>
                TeamMatchV2LifecycleState.Waiting,
            TeamMatchLobbyLifecycleState.Starting =>
                TeamMatchV2LifecycleState.Starting,
            TeamMatchLobbyLifecycleState.Started =>
                TeamMatchV2LifecycleState.Started,
            TeamMatchLobbyLifecycleState.Completed =>
                TeamMatchV2LifecycleState.Completed,
            TeamMatchLobbyLifecycleState.Cancelled =>
                TeamMatchV2LifecycleState.Cancelled,
            TeamMatchLobbyLifecycleState.Expired =>
                TeamMatchV2LifecycleState.Expired,
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };

    private static TeamMatchV2LobbySnapshot? GetSnapshot(
        string matchId,
        ClaimsPrincipal caller,
        TeamMatchLobbyService rooms) =>
        rooms.GetRegistryManagedV2Snapshot(
            matchId,
            UserId(caller));

    private static bool IsHost(TeamMatchV2LobbySnapshot snapshot) =>
        snapshot.Lobby.Seats.Any(
            seat => seat.IsHost && seat.IsYou);

    private static (
        string? Value,
        bool IsCode,
        IResult? Error)
        ValidateCredential(TeamMatchV2InvitationRequest? request)
    {
        if (request is null
            || (request.Pin is null) == (request.LinkToken is null))
        {
            return (null, false, Results.BadRequest(new ApiError(
                "Provide exactly one invitation credential.")));
        }

        return request.Pin is not null
            ? (request.Pin, true, null)
            : (request.LinkToken, false, null);
    }

    private static string UserId(ClaimsPrincipal caller) =>
        caller.FindFirst("sub")!.Value;
}

internal static class MultiplayerV2LobbyEndpoints
{
    public static void MapMultiplayerV2LobbyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/multiplayer/v2/lobbies").RequireAuthorization("Multiplayer");
        group.MapPost("/", CreateAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Create))
            .WithSummary("Create a four-human multiplayer lobby")
            .Produces<CreateMultiplayerV2LobbyResponse>(201).Produces(401).Produces(429).Produces(503);
        group.MapPost("/redeem", RedeemAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Redeem))
            .WithSummary("Redeem a PIN or link token")
            .Produces<MultiplayerV2LobbyResponse>().Produces(400).Produces(401).Produces(404).Produces(409).Produces(429);
        group.MapGet("/{roomId}", GetAsync)
            .WithSummary("Get a member-scoped lobby")
            .Produces<MultiplayerV2LobbyResponse>().Produces(401).Produces(404);
        group.MapPost("/{roomId}/seat", SeatAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Select or vacate your seat")
            .Produces<MultiplayerV2LobbyResponse>().Produces(400).Produces(401).Produces(404).Produces(409).Produces(429);
        group.MapPost("/{roomId}/ready", ReadyAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Set your readiness")
            .Produces<MultiplayerV2LobbyResponse>().Produces(400).Produces(401).Produces(404).Produces(409).Produces(429);
        group.MapPost("/{roomId}/bot", BotAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Assign, change or remove a bot (host only)")
            .Produces<MultiplayerV2LobbyResponse>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(429);
        group.MapPost("/{roomId}/leave", LeaveAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Leave a waiting lobby (guest only)")
            .Produces(204).Produces(401).Produces(404).Produces(409).Produces(429);
        group.MapPost("/{roomId}/cancel", CancelAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Cancel a waiting lobby (host only)")
            .Produces<MultiplayerV2LobbyResponse>().Produces(401).Produces(403).Produces(404).Produces(409).Produces(429);
        group.MapPost("/{roomId}/rotate", RotateAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Regenerate the invitation (host only)")
            .Produces<MultiplayerV2InvitationResponse>().Produces(401).Produces(403).Produces(404).Produces(409).Produces(429).Produces(503);
        group.MapPost("/{roomId}/start", StartAsync)
            .WithMetadata(new MultiplayerV2RateMetadata(MultiplayerV2RateKind.Mutate))
            .WithSummary("Start the game (host only)")
            .Produces<MultiplayerV2StartResponse>().Produces(401).Produces(403).Produces(404).Produces(409).Produces(410).Produces(429).Produces(503);
    }

    private static async Task<IResult> CreateAsync(
        ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        var userId = caller.FindFirst("sub")!.Value;
        var result = await service.CreateAsync(userId, cancellationToken);
        if (result.Status == PrestartInvitationStatus.AllocationFailed)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (result.Status != PrestartInvitationStatus.Success || result.Room is null || result.Invitation is not { IsIssued: true } issued)
        {
            throw new InvalidOperationException("Unexpected coordinated lobby creation result.");
        }

        var lobby = await service.ProjectAsync(result.Room, userId, cancellationToken);
        return Results.Created($"/api/multiplayer/v2/lobbies/{result.Room.RoomId}",
            new CreateMultiplayerV2LobbyResponse(lobby, issued.Code!, issued.LinkToken!));
    }

    private static async Task<IResult> RedeemAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RedeemMultiplayerV2InvitationRequest? request,
        ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        if (request is null || ((request.Pin is null) == (request.LinkToken is null)))
        {
            return Results.BadRequest(new ApiError("Provide exactly one invitation credential."));
        }

        var userId = caller.FindFirst("sub")!.Value;
        var result = await service.RedeemAsync(userId, request.Pin ?? request.LinkToken, request.Pin is not null, cancellationToken);
        return result.Status switch
        {
            PrestartRoomStatus.Success or PrestartRoomStatus.AlreadyMember =>
                Results.Ok(await service.ProjectAsync(result.Room!, userId, cancellationToken)),
            PrestartRoomStatus.RoomFull => Results.Conflict(new ApiError("Lobby is full.")),
            PrestartRoomStatus.NotFound or PrestartRoomStatus.LobbyClosed or PrestartRoomStatus.InvitationUnavailable =>
                Results.NotFound(new ApiError("Invitation not found.")),
            _ => throw new InvalidOperationException("Unexpected coordinated invitation redemption result."),
        };
    }

    private static async Task<IResult> GetAsync(
        string roomId, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        var userId = caller.FindFirst("sub")!.Value;
        var room = await service.FindAsync(roomId, userId, cancellationToken);
        return room is null
            ? Results.NotFound(new ApiError("Lobby not found."))
            : Results.Ok(await service.ProjectAsync(room, userId, cancellationToken));
    }

    private static async Task<IResult> SeatAsync(string roomId, MultiplayerV2SeatRequest? request, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        if (request is null || (request.Seat is not null && !ValidSeat(request.Seat.Value)))
        {
            return Results.BadRequest(new ApiError("Provide a valid seat or null."));
        }

        var userId = caller.FindFirst("sub")!.Value;
        return await MutationAsync(roomId, userId, service, () => service.SelectSeatAsync(roomId, userId, request.Seat, cancellationToken), cancellationToken);
    }

    private static async Task<IResult> ReadyAsync(string roomId, MultiplayerV2ReadyRequest? request, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        if (request?.IsReady is null)
        {
            return Results.BadRequest(new ApiError("Provide the desired ready state."));
        }

        var userId = caller.FindFirst("sub")!.Value;
        return await MutationAsync(roomId, userId, service, () => service.SetReadyAsync(roomId, userId, request.IsReady.Value, cancellationToken), cancellationToken);
    }

    private static async Task<IResult> BotAsync(string roomId, MultiplayerV2BotRequest? request, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        if (request?.Seat is null || !ValidSeat(request.Seat.Value) || (request.ProfileId is not null && !BotProfiles.IsValid(request.ProfileId)))
        {
            return Results.BadRequest(new ApiError("Provide a valid seat and bot profile, or null to remove the bot."));
        }

        var userId = caller.FindFirst("sub")!.Value;
        return await MutationAsync(roomId, userId, service, () => service.SetBotAsync(roomId, userId, request.Seat.Value, request.ProfileId, cancellationToken), cancellationToken);
    }

    private static async Task<IResult> LeaveAsync(string roomId, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        var userId = caller.FindFirst("sub")!.Value;
        if (await service.FindAsync(roomId, userId, cancellationToken) is null)
        {
            return Results.NotFound(new ApiError("Lobby not found."));
        }

        var result = await service.LeaveAsync(roomId, userId, cancellationToken);
        return result.Status == PrestartRoomStatus.Success ? Results.NoContent() : RoomError(result.Status);
    }

    private static async Task<IResult> CancelAsync(string roomId, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        var userId = caller.FindFirst("sub")!.Value;
        return await MutationAsync(roomId, userId, service, () => service.CancelAsync(roomId, userId, cancellationToken), cancellationToken);
    }

    private static async Task<IResult> RotateAsync(string roomId, ClaimsPrincipal caller, MultiplayerV2LobbyService service, CancellationToken cancellationToken)
    {
        var userId = caller.FindFirst("sub")!.Value;
        if (await service.FindAsync(roomId, userId, cancellationToken) is null)
        {
            return Results.NotFound(new ApiError("Lobby not found."));
        }

        var result = await service.RotateAsync(roomId, userId, cancellationToken);
        return result.Status switch
        {
            PrestartInvitationStatus.Success when result.Invitation is { IsIssued: true } issued =>
                Results.Ok(new MultiplayerV2InvitationResponse(issued.Code!, issued.LinkToken!)),
            PrestartInvitationStatus.NotFound => Results.NotFound(new ApiError("Lobby not found.")),
            PrestartInvitationStatus.NotHost => Results.Forbid(),
            PrestartInvitationStatus.LobbyClosed or PrestartInvitationStatus.AdmissionClosed => Results.Conflict(new ApiError("Lobby is closed.")),
            PrestartInvitationStatus.AllocationFailed => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            _ => throw new InvalidOperationException("Unexpected coordinated invitation rotation result."),
        };
    }

    private static async Task<IResult> StartAsync(string roomId, ClaimsPrincipal caller, MultiplayerV2LobbyService service, IMultiplayerGameService games, CancellationToken cancellationToken)
    {
        var userId = caller.FindFirst("sub")!.Value;
        if (await service.FindAsync(roomId, userId, cancellationToken) is null)
        {
            return Results.NotFound(new ApiError("Lobby not found."));
        }

        var result = await games.StartPrestartAsync(caller, roomId, cancellationToken);
        if (result.Status == MultiplayerGameServiceStatus.Success)
        {
            var room = await service.FindAsync(roomId, userId, cancellationToken)
                ?? throw new InvalidOperationException("Started lobby could not be read.");
            return Results.Ok(new MultiplayerV2StartResponse(
                await service.ProjectAsync(room, userId, cancellationToken), result.AutomationPending));
        }

        return result.Status switch
        {
            MultiplayerGameServiceStatus.Forbidden => Results.Forbid(),
            MultiplayerGameServiceStatus.NotFound => Results.NotFound(new ApiError("Lobby not found.")),
            MultiplayerGameServiceStatus.Conflict => Results.Conflict(new ApiError(result.Error!)),
            MultiplayerGameServiceStatus.Gone => Results.Json(new ApiError(result.Error!), statusCode: 410),
            MultiplayerGameServiceStatus.Unavailable => Results.Json(new ApiError(result.Error!), statusCode: 503),
            _ => throw new InvalidOperationException("Unexpected multiplayer start result."),
        };
    }

    private static async Task<IResult> MutationAsync(
        string roomId, string userId, MultiplayerV2LobbyService service,
        Func<Task<PrestartRoomResult>> mutate, CancellationToken cancellationToken)
    {
        if (await service.FindAsync(roomId, userId, cancellationToken) is null)
        {
            return Results.NotFound(new ApiError("Lobby not found."));
        }

        var result = await mutate();
        return result.Status == PrestartRoomStatus.Success
            ? Results.Ok(await service.ProjectAsync(result.Room!, userId, cancellationToken))
            : RoomError(result.Status);
    }

    private static IResult RoomError(PrestartRoomStatus status) => status switch
    {
        PrestartRoomStatus.NotFound or PrestartRoomStatus.NotMember => Results.NotFound(new ApiError("Lobby not found.")),
        PrestartRoomStatus.NotHost => Results.Forbid(),
        PrestartRoomStatus.SeatOccupied or PrestartRoomStatus.MemberReady or PrestartRoomStatus.SeatRequired
            or PrestartRoomStatus.LobbyClosed or PrestartRoomStatus.RoomFull or PrestartRoomStatus.HostCannotLeave =>
            Results.Conflict(new ApiError($"Lobby operation failed: {status}.")),
        _ => throw new InvalidOperationException("Unexpected lobby mutation result."),
    };

    private static bool ValidSeat(PlayerPosition seat) =>
        seat is PlayerPosition.South or PlayerPosition.East or PlayerPosition.North or PlayerPosition.West;
}

internal sealed class MultiplayerV2LobbyService(
    ILobbyInvitationRegistry invitations,
    IMultiplayerPrestartRepository rooms,
    IServiceProvider services,
    IProfileDisplayNameProvider names,
    IMultiplayerGameService games,
    Func<ICoordinatedMultiplayerClosure> closure)
{
    public Task<PrestartInvitationResult> CreateAsync(string userId, CancellationToken cancellationToken) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.CreateMultiplayerAsync(
                services.GetRequiredService<InMemoryMultiplayerRoomRepository>(), userId, 4, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.CreateMultiplayerAsync(userId, 4, cancellationToken),
            _ => throw new InvalidOperationException("The invitation provider does not support coordinated creation."),
        };

    public Task<PrestartInvitationResult> RotateAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.RotateMultiplayerAsync(
                services.GetRequiredService<InMemoryMultiplayerRoomRepository>(), roomId, userId, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.RotateMultiplayerAsync(roomId, userId, cancellationToken),
            _ => throw new InvalidOperationException("The invitation provider does not support coordinated rotation."),
        };

    public async Task<PrestartRoomResult> SelectSeatAsync(string roomId, string userId, PlayerPosition? seat, CancellationToken cancellationToken) =>
        await rooms.SelectSeatAsync(roomId, userId, seat, cancellationToken);

    public async Task<PrestartRoomResult> SetReadyAsync(string roomId, string userId, bool ready, CancellationToken cancellationToken) =>
        await rooms.SetPrestartReadyAsync(roomId, userId, ready, cancellationToken);

    public async Task<PrestartRoomResult> SetBotAsync(string roomId, string userId, PlayerPosition seat, string? profile, CancellationToken cancellationToken) =>
        await rooms.SetBotAsync(roomId, userId, seat, profile, cancellationToken);

    public async Task<PrestartRoomResult> LeaveAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        await rooms.LeaveAsync(roomId, userId, cancellationToken);

    public Task<PrestartRoomResult> CancelAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        closure().CancelAsync(roomId, userId, cancellationToken);

    public Task<PrestartRoomResult> RedeemAsync(string userId, string? credential, bool isCode, CancellationToken cancellationToken) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.RedeemMultiplayerAsync(
                services.GetRequiredService<InMemoryMultiplayerRoomRepository>(), userId, credential, isCode, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.RedeemMultiplayerAsync(userId, credential, isCode, cancellationToken),
            _ => throw new InvalidOperationException("The invitation provider does not support coordinated redemption."),
        };

    public async Task<PrestartMultiplayerRoom?> FindAsync(string roomId, string userId, CancellationToken cancellationToken)
    {
        if (!LobbyInvitationRules.IsValidIdentifier(roomId))
        {
            return null;
        }

        var room = await rooms.FindPrestartAsync(roomId, cancellationToken);
        return room?.Members.Any(member => string.Equals(member.UserId, userId, StringComparison.Ordinal)) == true ? room : null;
    }

    public async Task<MultiplayerV2LobbyResponse> ProjectAsync(
        PrestartMultiplayerRoom room, string userId, CancellationToken cancellationToken)
    {
        var displayNames = await names.ResolveAsync(room.Members.Select(member => member.UserId).ToArray(), cancellationToken);
        return new MultiplayerV2LobbyResponse(
            room.RoomId,
            room.Status,
            string.Equals(room.HostUserId, userId, StringComparison.Ordinal),
            room.MaximumHumanPlayers,
            room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime,
            room.Status == MultiplayerRoomStatus.Started && games.IsGameAvailable(room.RoomId),
            room.Members.Select(member => new MultiplayerV2MemberResponse(
                displayNames.GetValueOrDefault(member.UserId),
                string.Equals(member.UserId, userId, StringComparison.Ordinal),
                string.Equals(member.UserId, room.HostUserId, StringComparison.Ordinal),
                member.Seat,
                member.IsReady)).ToArray(),
            room.Bots.Select(bot => new MultiplayerV2BotResponse(bot.Key, bot.Value)).ToArray());
    }
}

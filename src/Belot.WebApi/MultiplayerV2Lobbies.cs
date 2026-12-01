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

internal enum MultiplayerV2RateKind
{
    Create,
    Redeem,
    Mutate,
}

internal sealed record MultiplayerV2RateMetadata(MultiplayerV2RateKind Kind);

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

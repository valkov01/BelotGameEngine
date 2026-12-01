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

    public int MaximumPartitions { get; set; } = 10000;

    public bool ValidLimits() =>
        new[] { this.RedemptionUserPerMinute, this.RedemptionUserPerHour, this.RedemptionIpPerMinute, this.RedemptionIpPerHour,
            this.CreationUserPerMinute, this.CreationUserPerHour, this.CreationIpPerMinute, this.CreationIpPerHour }
            .All(limit => limit is >= 1 and <= 10000)
        && this.MaximumPartitions is >= 2 and <= 100000;
}

internal enum MultiplayerV2RateKind
{
    Create,
    Redeem,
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
}

internal sealed class MultiplayerV2LobbyService(
    ILobbyInvitationRegistry invitations,
    IMultiplayerPrestartRepository rooms,
    IServiceProvider services,
    IProfileDisplayNameProvider names)
{
    public Task<PrestartInvitationResult> CreateAsync(string userId, CancellationToken cancellationToken) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.CreateMultiplayerAsync(
                services.GetRequiredService<InMemoryMultiplayerRoomRepository>(), userId, 4, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.CreateMultiplayerAsync(userId, 4, cancellationToken),
            _ => throw new InvalidOperationException("The invitation provider does not support coordinated creation."),
        };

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
            room.Members.Select(member => new MultiplayerV2MemberResponse(
                displayNames.GetValueOrDefault(member.UserId),
                string.Equals(member.UserId, userId, StringComparison.Ordinal),
                string.Equals(member.UserId, room.HostUserId, StringComparison.Ordinal),
                member.Seat,
                member.IsReady)).ToArray(),
            room.Bots.Select(bot => new MultiplayerV2BotResponse(bot.Key, bot.Value)).ToArray());
    }
}

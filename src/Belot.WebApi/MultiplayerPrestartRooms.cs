namespace Belot.WebApi;

using Belot.Engine.Players;

internal sealed record PrestartRoomMember(
    string UserId,
    PlayerPosition? Seat,
    DateTimeOffset JoinedAt,
    bool IsReady);

internal sealed record PrestartMultiplayerRoom(
    string RoomId,
    string HostUserId,
    DateTimeOffset CreatedAt,
    int MaximumHumanPlayers,
    IReadOnlyList<PrestartRoomMember> Members,
    IReadOnlyDictionary<PlayerPosition, string> Bots,
    MultiplayerRoomStatus Status);

internal enum PrestartRoomStatus
{
    Success,
    NotFound,
    NotMember,
    AlreadyMember,
    RoomFull,
    SeatOccupied,
    MemberReady,
    SeatRequired,
    LobbyClosed,
    NotHost,
    NotEnoughPlayers,
    MembersNotReady,
    SeatsIncomplete,
    InvitationUnavailable,
    HostCannotLeave,
}

internal sealed record PrestartRoomResult(PrestartRoomStatus Status, PrestartMultiplayerRoom? Room = null);

internal sealed record PrestartStartLease(string RoomId, string HostUserId, Guid AttemptId, Guid InvitationId)
{
    public override string ToString() => nameof(PrestartStartLease);
}

internal sealed record PrestartStartResult(PrestartRoomStatus Status, PrestartMultiplayerRoom? Room = null, PrestartStartLease? Lease = null);

internal interface ICoordinatedMultiplayerStart
{
    Task<PrestartStartResult> BeginAsync(string roomId, string userId, CancellationToken cancellationToken);

    Task<PrestartRoomResult> FinishAsync(PrestartStartLease lease, bool success, CancellationToken cancellationToken);
}

internal interface ICoordinatedMultiplayerClosure
{
    Task<PrestartRoomResult> CancelAsync(string roomId, string userId, CancellationToken cancellationToken);

    Task<int> ExpireAsync(int maximumRooms, CancellationToken cancellationToken);
}

internal interface ICoordinatedMultiplayerCompletion
{
    Task<PrestartRoomStatus> CompleteAsync(ActiveMultiplayerGame game, CancellationToken cancellationToken);
}

internal static class PrestartClosurePolicy
{
    public const int MaximumBatchSize = 1000;

    public static void ValidateBatchSize(int maximumRooms)
    {
        if (maximumRooms is < 1 or > MaximumBatchSize)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumRooms));
        }
    }
}

internal enum PrestartInvitationStatus
{
    Success,
    NotFound,
    NotHost,
    LobbyClosed,
    AdmissionClosed,
    AllocationFailed,
}

internal sealed record PrestartInvitationResult(
    PrestartInvitationStatus Status,
    PrestartMultiplayerRoom? Room = null,
    LobbyInvitationIssueResult? Invitation = null);

internal static class PrestartInvitationPolicy
{
    public static readonly TimeSpan AdmissionLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan CodeReuseQuarantine = TimeSpan.FromMinutes(10);

    public static bool IsWaitingDeadlineReached(PrestartMultiplayerRoom room, DateTimeOffset now) =>
        now >= room.CreatedAt + AdmissionLifetime;

    public static LobbyInvitationRequest Request(PrestartMultiplayerRoom room, DateTimeOffset now) =>
        new(
            LobbyInvitationMode.Multiplayer,
            room.RoomId,
            Lifetimes: new LobbyInvitationLifetimes(room.CreatedAt + AdmissionLifetime - now, null),
            CodeReuseQuarantine: CodeReuseQuarantine);

    public static PrestartInvitationResult ResultFor(PrestartMultiplayerRoom room, LobbyInvitationIssueResult result) =>
        new(result.Status switch
        {
            LobbyInvitationIssueStatus.Issued => PrestartInvitationStatus.Success,
            LobbyInvitationIssueStatus.NotFound => PrestartInvitationStatus.NotFound,
            LobbyInvitationIssueStatus.AdmissionClosed => PrestartInvitationStatus.AdmissionClosed,
            _ => PrestartInvitationStatus.AllocationFailed,
        }, result.IsIssued ? room : null, result);
}

/// <summary>Trusted server-only operations. Callers must validate identity and authorize admission before calling AdmitVerifiedAsync.</summary>
internal interface IMultiplayerPrestartRepository
{
    ValueTask<PrestartMultiplayerRoom> CreatePrestartAsync(
        string hostUserId,
        int maximumHumanPlayers,
        CancellationToken cancellationToken);

    ValueTask<PrestartMultiplayerRoom?> FindPrestartAsync(string roomId, CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> AdmitVerifiedAsync(string roomId, string userId, CancellationToken cancellationToken);

    /// <summary>Removes the verified caller's own guest membership; userId must not be a client-selected target.</summary>
    ValueTask<PrestartRoomResult> LeaveAsync(string roomId, string userId, CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> SelectSeatAsync(
        string roomId,
        string userId,
        PlayerPosition? seat,
        CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> SetPrestartReadyAsync(
        string roomId,
        string userId,
        bool isReady,
        CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> SetBotAsync(string roomId, string userId, PlayerPosition seat, string? profile, CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> BeginPrestartAsync(string roomId, string userId, CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> FinishPrestartAsync(string roomId, string userId, bool success, CancellationToken cancellationToken);
}

internal static class MultiplayerPrestartRules
{
    public static void ValidateUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A verified user ID is required.", nameof(userId));
        }
    }

    public static void ValidateCreate(string hostUserId, int maximumHumanPlayers)
    {
        ValidateUserId(hostUserId);
        if (maximumHumanPlayers is < 2 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumHumanPlayers));
        }
    }

    public static PrestartRoomResult Admit(PrestartMultiplayerRoom room, string userId)
    {
        ValidateUserId(userId);
        if (room.Members.Any(member => string.Equals(member.UserId, userId, StringComparison.Ordinal)))
        {
            return new PrestartRoomResult(PrestartRoomStatus.AlreadyMember, room);
        }

        if (room.Members.Count >= room.MaximumHumanPlayers || room.Members.Count + room.Bots.Count >= 4)
        {
            return new PrestartRoomResult(PrestartRoomStatus.RoomFull, room);
        }

        return Success(room, room.Members.Append(new PrestartRoomMember(userId, null, DateTimeOffset.UtcNow, false)));
    }

    public static PrestartRoomResult Leave(PrestartMultiplayerRoom room, string userId)
    {
        ValidateUserId(userId);
        if (string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
        {
            return new PrestartRoomResult(PrestartRoomStatus.HostCannotLeave, room);
        }

        if (!room.Members.Any(member => string.Equals(member.UserId, userId, StringComparison.Ordinal)))
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotMember, room);
        }

        return Success(room, room.Members.Where(member => !string.Equals(member.UserId, userId, StringComparison.Ordinal)));
    }

    public static PrestartRoomResult SelectSeat(PrestartMultiplayerRoom room, string userId, PlayerPosition? seat)
    {
        ValidateUserId(userId);
        if (seat is not null and not (PlayerPosition.South or PlayerPosition.East or PlayerPosition.North or PlayerPosition.West))
        {
            throw new ArgumentOutOfRangeException(nameof(seat));
        }

        var member = room.Members.FirstOrDefault(member => string.Equals(member.UserId, userId, StringComparison.Ordinal));
        if (member is null)
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotMember, room);
        }

        if (member.Seat == seat)
        {
            return new PrestartRoomResult(PrestartRoomStatus.Success, room);
        }

        if (member.IsReady)
        {
            return new PrestartRoomResult(PrestartRoomStatus.MemberReady, room);
        }

        if (seat is not null && (room.Members.Any(other => other.Seat == seat) || room.Bots.ContainsKey(seat.Value)))
        {
            return new PrestartRoomResult(PrestartRoomStatus.SeatOccupied, room);
        }

        return Replace(room, member with { Seat = seat });
    }

    public static PrestartRoomResult SetReady(PrestartMultiplayerRoom room, string userId, bool isReady)
    {
        ValidateUserId(userId);
        var member = room.Members.FirstOrDefault(member => string.Equals(member.UserId, userId, StringComparison.Ordinal));
        if (member is null)
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotMember, room);
        }

        if (isReady && member.Seat is null)
        {
            return new PrestartRoomResult(PrestartRoomStatus.SeatRequired, room);
        }

        return Replace(room, member with { IsReady = isReady });
    }

    public static PrestartRoomResult SetBot(PrestartMultiplayerRoom room, string userId, PlayerPosition seat, string? profile)
    {
        ValidateUserId(userId);
        if (seat is not (PlayerPosition.South or PlayerPosition.East or PlayerPosition.North or PlayerPosition.West))
        {
            throw new ArgumentOutOfRangeException(nameof(seat));
        }

        if (profile is not null && !BotProfiles.IsValid(profile))
        {
            throw new ArgumentException("Invalid bot profile.", nameof(profile));
        }

        if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotHost, room);
        }

        if (profile is not null && room.Members.Any(member => member.Seat == seat))
        {
            return new PrestartRoomResult(PrestartRoomStatus.SeatOccupied, room);
        }

        if (profile is not null && !room.Bots.ContainsKey(seat) && room.Members.Count + room.Bots.Count >= 4)
        {
            return new PrestartRoomResult(PrestartRoomStatus.RoomFull, room);
        }

        var bots = new Dictionary<PlayerPosition, string>(room.Bots);
        if (profile is null)
        {
            bots.Remove(seat);
        }
        else
        {
            bots[seat] = profile.ToLowerInvariant();
        }

        return new PrestartRoomResult(PrestartRoomStatus.Success, room with
        {
            Bots = new System.Collections.ObjectModel.ReadOnlyDictionary<PlayerPosition, string>(bots),
        });
    }

    public static PrestartRoomResult Begin(PrestartMultiplayerRoom room, string userId)
    {
        ValidateUserId(userId);
        if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotHost, room);
        }

        if (room.Members.Count < 2)
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotEnoughPlayers, room);
        }

        if (room.Members.Any(member => member.Seat is null || !member.IsReady))
        {
            return new PrestartRoomResult(PrestartRoomStatus.MembersNotReady, room);
        }

        var occupied = room.Members.Select(member => member.Seat!.Value).Concat(room.Bots.Keys).ToArray();
        if (occupied.Length != 4
            || occupied.Distinct().Count() != 4
            || occupied.Any(seat => seat is not (PlayerPosition.South or PlayerPosition.East or PlayerPosition.North or PlayerPosition.West)))
        {
            return new PrestartRoomResult(PrestartRoomStatus.SeatsIncomplete, room);
        }

        return new PrestartRoomResult(PrestartRoomStatus.Success, room with { Status = MultiplayerRoomStatus.Starting });
    }

    public static MultiplayerRoom ToGameplayRoom(PrestartMultiplayerRoom room)
    {
        if (room.Members.Any(member => member.Seat is null))
        {
            throw new InvalidOperationException("Unseated members cannot participate in a game.");
        }

        var members = room.Members.Select(member => new RoomMembership(
            room.RoomId, member.UserId, member.Seat!.Value, member.UserId == room.HostUserId, member.JoinedAt, member.IsReady)).ToArray();
        var seats = InMemoryMultiplayerRoomRepository.SeatsInEngineOrder.Select(position =>
        {
            var member = members.FirstOrDefault(candidate => candidate.Seat == position);
            return new MultiplayerSeat(position, member?.UserId, member?.IsHost ?? false, member?.IsReady ?? false, room.Bots.GetValueOrDefault(position));
        }).ToArray();
        var bots = room.Bots.ToDictionary(bot => bot.Key.ToString(), bot => bot.Value, StringComparer.Ordinal);
        return new MultiplayerRoom(room.RoomId, room.HostUserId, room.CreatedAt, room.Status, room.MaximumHumanPlayers,
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(bots), Array.AsReadOnly(seats), Array.AsReadOnly(members));
    }

    private static PrestartRoomResult Replace(PrestartMultiplayerRoom room, PrestartRoomMember replacement) =>
        Success(room, room.Members.Select(member => member.UserId == replacement.UserId ? replacement : member));

    private static PrestartRoomResult Success(PrestartMultiplayerRoom room, IEnumerable<PrestartRoomMember> members) =>
        new(PrestartRoomStatus.Success, room with { Members = Array.AsReadOnly(members.ToArray()) });
}

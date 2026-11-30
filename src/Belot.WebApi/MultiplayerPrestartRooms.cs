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
    IReadOnlyList<PrestartRoomMember> Members);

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
}

internal sealed record PrestartRoomResult(PrestartRoomStatus Status, PrestartMultiplayerRoom? Room = null);

/// <summary>Trusted server-only operations. Admission must be authorized before calling AdmitVerifiedAsync.</summary>
internal interface IMultiplayerPrestartRepository
{
    ValueTask<PrestartMultiplayerRoom> CreatePrestartAsync(
        string hostUserId,
        int maximumHumanPlayers,
        CancellationToken cancellationToken);

    ValueTask<PrestartMultiplayerRoom?> FindPrestartAsync(string roomId, CancellationToken cancellationToken);

    ValueTask<PrestartRoomResult> AdmitVerifiedAsync(string roomId, string userId, CancellationToken cancellationToken);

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

        if (room.Members.Count >= room.MaximumHumanPlayers)
        {
            return new PrestartRoomResult(PrestartRoomStatus.RoomFull, room);
        }

        return Success(room, room.Members.Append(new PrestartRoomMember(userId, null, DateTimeOffset.UtcNow, false)));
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

        if (seat is not null && room.Members.Any(other => other.Seat == seat))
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

    private static PrestartRoomResult Replace(PrestartMultiplayerRoom room, PrestartRoomMember replacement) =>
        Success(room, room.Members.Select(member => member.UserId == replacement.UserId ? replacement : member));

    private static PrestartRoomResult Success(PrestartMultiplayerRoom room, IEnumerable<PrestartRoomMember> members) =>
        new(PrestartRoomStatus.Success, room with { Members = Array.AsReadOnly(members.ToArray()) });
}

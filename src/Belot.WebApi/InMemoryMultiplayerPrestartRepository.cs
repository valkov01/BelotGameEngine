namespace Belot.WebApi;

using Belot.Engine.Players;

internal sealed partial class InMemoryMultiplayerRoomRepository
{
    private readonly TimeProvider timeProvider;
    private readonly Dictionary<string, PrestartMultiplayerRoom> prestartRooms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> startAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> completedRooms = new(StringComparer.Ordinal);

    public InMemoryMultiplayerRoomRepository(TimeProvider? timeProvider = null) =>
        this.timeProvider = timeProvider ?? TimeProvider.System;

    public ValueTask<PrestartMultiplayerRoom> CreatePrestartAsync(
        string hostUserId,
        int maximumHumanPlayers,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MultiplayerPrestartRules.ValidateCreate(hostUserId, maximumHumanPlayers);
        lock (this.sync)
        {
            var room = this.CreatePrestartLocked(hostUserId, maximumHumanPlayers, this.timeProvider.GetUtcNow());
            return ValueTask.FromResult(room);
        }
    }

    internal PrestartInvitationResult CreateWithInvitation(
        string hostUserId, int maximumHumanPlayers, Func<DateTimeOffset> utcNow, Func<PrestartMultiplayerRoom, LobbyInvitationIssueResult> issue)
    {
        lock (this.sync)
        {
            var room = this.CreatePrestartLocked(hostUserId, maximumHumanPlayers, utcNow());
            var published = false;
            try
            {
                var result = issue(room);
                published = result.IsIssued;
                return PrestartInvitationPolicy.ResultFor(room, result);
            }
            finally
            {
                if (!published)
                {
                    this.prestartRooms.Remove(room.RoomId);
                }
            }
        }
    }

    internal PrestartInvitationResult RotateInvitation(
        string roomId, string userId, Func<PrestartMultiplayerRoom, PrestartInvitationResult> rotate)
    {
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(roomId, out var room))
            {
                return new PrestartInvitationResult(PrestartInvitationStatus.NotFound);
            }

            if (room.Status != MultiplayerRoomStatus.WaitingForPlayers)
            {
                return new PrestartInvitationResult(PrestartInvitationStatus.LobbyClosed);
            }

            if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
            {
                return new PrestartInvitationResult(PrestartInvitationStatus.NotHost);
            }

            return rotate(room);
        }
    }

    internal PrestartRoomResult CancelCoordinated(string roomId, string userId, Action<PrestartMultiplayerRoom> release)
    {
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(roomId, out var room))
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotFound);
            }

            if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotHost);
            }

            if (room.Status == MultiplayerRoomStatus.Cancelled)
            {
                return new PrestartRoomResult(PrestartRoomStatus.Success, room);
            }

                if (room.Status != MultiplayerRoomStatus.WaitingForPlayers)
            {
                return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
            }

            release(room);
            room = room with { Status = MultiplayerRoomStatus.Cancelled };
            this.prestartRooms[roomId] = room;
            return new PrestartRoomResult(PrestartRoomStatus.Success, room);
        }
    }

    internal int ExpireCoordinated(int maximumRooms, Func<DateTimeOffset> utcNow, Action<PrestartMultiplayerRoom, DateTimeOffset> release)
    {
        lock (this.sync)
        {
            var now = utcNow();
            var due = this.prestartRooms.Values
                .Where(room => room.Status == MultiplayerRoomStatus.WaitingForPlayers
                    && room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime <= now)
                .OrderBy(room => room.CreatedAt)
                .ThenBy(room => room.RoomId, StringComparer.Ordinal)
                .Take(maximumRooms)
                .ToArray();
            foreach (var room in due)
            {
                release(room, now);
                this.prestartRooms[room.RoomId] = room with { Status = MultiplayerRoomStatus.Expired };
            }

            return due.Length;
        }
    }

    internal PrestartRoomStatus CompleteCoordinated(string roomId, Func<bool> release)
    {
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(roomId, out var room))
            {
                return PrestartRoomStatus.NotFound;
            }

            if (room.Status != MultiplayerRoomStatus.Started)
            {
                return PrestartRoomStatus.LobbyClosed;
            }

            if (this.completedRooms.Contains(roomId))
            {
                return PrestartRoomStatus.Success;
            }

            if (!release())
            {
                return PrestartRoomStatus.InvitationUnavailable;
            }

            this.completedRooms.Add(roomId);
            return PrestartRoomStatus.Success;
        }
    }

    private PrestartMultiplayerRoom CreatePrestartLocked(string hostUserId, int maximumHumanPlayers, DateTimeOffset now)
    {
        var id = CreateRoomId();
        var room = new PrestartMultiplayerRoom(
            id,
            hostUserId,
            now,
            maximumHumanPlayers,
            Array.AsReadOnly(new[] { new PrestartRoomMember(hostUserId, PlayerPosition.South, now, false) }),
            new System.Collections.ObjectModel.ReadOnlyDictionary<PlayerPosition, string>(new Dictionary<PlayerPosition, string>()),
            MultiplayerRoomStatus.WaitingForPlayers);
        this.prestartRooms.Add(id, room);
        return room;
    }

    public ValueTask<PrestartMultiplayerRoom?> FindPrestartAsync(string roomId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.sync)
        {
            this.prestartRooms.TryGetValue(roomId, out var room);
            return ValueTask.FromResult(room);
        }
    }

    public ValueTask<PrestartRoomResult> AdmitVerifiedAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        this.MutatePrestart(roomId, room => MultiplayerPrestartRules.Admit(room, userId), cancellationToken);

    public ValueTask<PrestartRoomResult> LeaveAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        this.MutatePrestart(roomId, room => MultiplayerPrestartRules.Leave(room, userId), cancellationToken);

    internal PrestartRoomResult AdmitWithRevalidation(string roomId, string userId, Func<bool> revalidate)
    {
        lock (this.sync)
        {
            return this.MutatePrestartLocked(roomId, room => revalidate()
                ? MultiplayerPrestartRules.Admit(room, userId)
                : new PrestartRoomResult(PrestartRoomStatus.NotFound));
        }
    }

    internal PrestartStartResult BeginCoordinated(
        string roomId, string userId, Func<PrestartMultiplayerRoom, Guid?> validateInvitation)
    {
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(roomId, out var room))
            {
                return new PrestartStartResult(PrestartRoomStatus.NotFound);
            }

            if (room.Status != MultiplayerRoomStatus.WaitingForPlayers)
            {
                return new PrestartStartResult(PrestartRoomStatus.LobbyClosed);
            }

            var result = MultiplayerPrestartRules.Begin(room, userId);
            if (result.Status != PrestartRoomStatus.Success)
            {
                return new PrestartStartResult(result.Status);
            }

            var invitationId = validateInvitation(room);
            if (invitationId is null)
            {
                return new PrestartStartResult(PrestartRoomStatus.InvitationUnavailable);
            }

            var lease = new PrestartStartLease(roomId, userId, Guid.NewGuid(), invitationId.Value);
            if (validateInvitation(room) != invitationId)
            {
                return new PrestartStartResult(PrestartRoomStatus.InvitationUnavailable);
            }

            this.startAttempts.Add(roomId, lease.AttemptId);
            this.prestartRooms[roomId] = result.Room!;
            return new PrestartStartResult(PrestartRoomStatus.Success, result.Room, lease);
        }
    }

    internal PrestartRoomResult FinishCoordinated(PrestartStartLease lease, bool success, Func<bool> closeInvitation)
    {
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(lease.RoomId, out var room))
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotFound);
            }

            if (room.Status != MultiplayerRoomStatus.Starting
                || !string.Equals(room.HostUserId, lease.HostUserId, StringComparison.Ordinal)
                || !this.startAttempts.TryGetValue(lease.RoomId, out var attempt)
                || attempt != lease.AttemptId)
            {
                return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
            }

            if (success && !closeInvitation())
            {
                return new PrestartRoomResult(PrestartRoomStatus.InvitationUnavailable);
            }

            room = room with { Status = success ? MultiplayerRoomStatus.Started : MultiplayerRoomStatus.WaitingForPlayers };
            this.prestartRooms[lease.RoomId] = room;
            this.startAttempts.Remove(lease.RoomId);
            return new PrestartRoomResult(PrestartRoomStatus.Success, room);
        }
    }

    public ValueTask<PrestartRoomResult> SelectSeatAsync(
        string roomId,
        string userId,
        PlayerPosition? seat,
        CancellationToken cancellationToken) =>
        this.MutatePrestart(roomId, room => MultiplayerPrestartRules.SelectSeat(room, userId, seat), cancellationToken);

    public ValueTask<PrestartRoomResult> SetPrestartReadyAsync(
        string roomId,
        string userId,
        bool isReady,
        CancellationToken cancellationToken) =>
        this.MutatePrestart(roomId, room => MultiplayerPrestartRules.SetReady(room, userId, isReady), cancellationToken);

    public ValueTask<PrestartRoomResult> SetBotAsync(string roomId, string userId, PlayerPosition seat, string? profile, CancellationToken cancellationToken) =>
        this.MutatePrestart(roomId, room => MultiplayerPrestartRules.SetBot(room, userId, seat, profile), cancellationToken);

    public ValueTask<PrestartRoomResult> BeginPrestartAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        this.MutatePrestart(roomId, room => MultiplayerPrestartRules.Begin(room, userId), cancellationToken);

    public ValueTask<PrestartRoomResult> FinishPrestartAsync(string roomId, string userId, bool success, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(roomId, out var room))
            {
                return ValueTask.FromResult(new PrestartRoomResult(PrestartRoomStatus.NotFound));
            }

            if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
            {
                return ValueTask.FromResult(new PrestartRoomResult(PrestartRoomStatus.NotHost));
            }

            if (room.Status != MultiplayerRoomStatus.Starting || this.startAttempts.ContainsKey(roomId))
            {
                return ValueTask.FromResult(new PrestartRoomResult(PrestartRoomStatus.LobbyClosed));
            }

            room = room with { Status = success ? MultiplayerRoomStatus.Started : MultiplayerRoomStatus.WaitingForPlayers };
            this.prestartRooms[roomId] = room;
            return ValueTask.FromResult(new PrestartRoomResult(PrestartRoomStatus.Success, room));
        }
    }

    private ValueTask<PrestartRoomResult> MutatePrestart(
        string roomId,
        Func<PrestartMultiplayerRoom, PrestartRoomResult> mutation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.sync)
        {
            return ValueTask.FromResult(this.MutatePrestartLocked(roomId, mutation));
        }
    }

    private PrestartRoomResult MutatePrestartLocked(
        string roomId,
        Func<PrestartMultiplayerRoom, PrestartRoomResult> mutation)
    {
        if (!this.prestartRooms.TryGetValue(roomId, out var room))
        {
            return new PrestartRoomResult(PrestartRoomStatus.NotFound);
        }

        if (room.Status != MultiplayerRoomStatus.WaitingForPlayers
            || PrestartInvitationPolicy.IsWaitingDeadlineReached(room, this.timeProvider.GetUtcNow()))
        {
            return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
        }

        var result = mutation(room);
        if (result.Status == PrestartRoomStatus.Success)
        {
            this.prestartRooms[roomId] = result.Room!;
        }

        return result;
    }
}

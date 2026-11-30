namespace Belot.WebApi;

using Belot.Engine.Players;

internal sealed partial class InMemoryMultiplayerRoomRepository
{
    private readonly Dictionary<string, PrestartMultiplayerRoom> prestartRooms = new(StringComparer.Ordinal);

    public ValueTask<PrestartMultiplayerRoom> CreatePrestartAsync(
        string hostUserId,
        int maximumHumanPlayers,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MultiplayerPrestartRules.ValidateCreate(hostUserId, maximumHumanPlayers);
        lock (this.sync)
        {
            var id = CreateRoomId();
            var now = DateTimeOffset.UtcNow;
            var room = new PrestartMultiplayerRoom(
                id,
                hostUserId,
                now,
                maximumHumanPlayers,
                Array.AsReadOnly(new[] { new PrestartRoomMember(hostUserId, PlayerPosition.South, now, false) }));
            this.prestartRooms.Add(id, room);
            return ValueTask.FromResult(room);
        }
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

    private ValueTask<PrestartRoomResult> MutatePrestart(
        string roomId,
        Func<PrestartMultiplayerRoom, PrestartRoomResult> mutation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.sync)
        {
            if (!this.prestartRooms.TryGetValue(roomId, out var room))
            {
                return ValueTask.FromResult(new PrestartRoomResult(PrestartRoomStatus.NotFound));
            }

            var result = mutation(room);
            if (result.Status == PrestartRoomStatus.Success)
            {
                this.prestartRooms[roomId] = result.Room!;
            }

            return ValueTask.FromResult(result);
        }
    }
}

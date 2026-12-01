namespace Belot.WebApi;

internal sealed class InMemoryCoordinatedMultiplayerStart(
    InMemoryLobbyInvitationRegistry invitations,
    InMemoryMultiplayerRoomRepository rooms) : ICoordinatedMultiplayerStart
{
    public Task<PrestartStartResult> BeginAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        invitations.BeginMultiplayerStartAsync(rooms, roomId, userId, cancellationToken);

    public Task<PrestartRoomResult> FinishAsync(PrestartStartLease lease, bool success, CancellationToken cancellationToken) =>
        invitations.FinishMultiplayerStartAsync(rooms, lease, success, cancellationToken);
}

internal sealed class InMemoryCoordinatedMultiplayerClosure(
    InMemoryLobbyInvitationRegistry invitations,
    InMemoryMultiplayerRoomRepository rooms) : ICoordinatedMultiplayerClosure
{
    public Task<PrestartRoomResult> CancelAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        invitations.CancelMultiplayerAsync(rooms, roomId, userId, cancellationToken);

    public Task<int> ExpireAsync(int maximumRooms, CancellationToken cancellationToken) =>
        invitations.ExpireMultiplayerAsync(rooms, maximumRooms, cancellationToken);
}

internal sealed class InMemoryCoordinatedMultiplayerCompletion(
    InMemoryLobbyInvitationRegistry invitations,
    InMemoryMultiplayerRoomRepository rooms) : ICoordinatedMultiplayerCompletion
{
    public Task<PrestartRoomStatus> CompleteAsync(ActiveMultiplayerGame game, CancellationToken cancellationToken) =>
        invitations.CompleteMultiplayerAsync(rooms, game, cancellationToken);
}

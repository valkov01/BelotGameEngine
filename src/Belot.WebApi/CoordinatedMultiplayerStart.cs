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

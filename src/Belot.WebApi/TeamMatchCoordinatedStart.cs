namespace Belot.WebApi;

internal sealed class TeamMatchCoordinatedStartService(
    ILobbyInvitationRegistry invitations,
    TeamMatchLobbyService rooms)
{
    public Task<TeamMatchLobbyResult> StartAsync(
        string matchId,
        string userId,
        CancellationToken cancellationToken = default) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory =>
                memory.StartTeamMatchAsync(
                    rooms,
                    matchId,
                    userId,
                    cancellationToken),
            PostgresLobbyInvitationRegistry postgres =>
                postgres.StartTeamMatchAsync(
                    rooms,
                    matchId,
                    userId,
                    cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated Team Match start."),
        };
}

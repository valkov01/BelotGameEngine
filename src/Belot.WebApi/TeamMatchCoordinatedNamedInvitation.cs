namespace Belot.WebApi;

internal sealed class TeamMatchCoordinatedNamedInvitationService
{
    private readonly Func<ILobbyInvitationRegistry> invitations;
    private readonly TeamMatchLobbyService rooms;

    public TeamMatchCoordinatedNamedInvitationService(
        ILobbyInvitationRegistry invitations,
        TeamMatchLobbyService rooms)
        : this(rooms, () => invitations)
    {
    }

    public TeamMatchCoordinatedNamedInvitationService(
        TeamMatchLobbyService rooms,
        IServiceProvider services)
        : this(
            rooms,
            () => services.GetRequiredService<ILobbyInvitationRegistry>())
    {
    }

    private TeamMatchCoordinatedNamedInvitationService(
        TeamMatchLobbyService rooms,
        Func<ILobbyInvitationRegistry> invitations)
    {
        this.rooms = rooms ?? throw new ArgumentNullException(nameof(rooms));
        this.invitations = invitations
            ?? throw new ArgumentNullException(nameof(invitations));
    }

    public Task<TeamMatchHostResult> AcceptAsync(
        string matchId,
        string userId,
        string invitationId,
        CancellationToken cancellationToken = default)
    {
        if (!this.rooms.IsRegistryManaged(matchId))
        {
            return Task.FromResult(
                this.rooms.AcceptReplacement(matchId, userId, invitationId));
        }

        if (this.rooms.IsRegistryManagedLive(matchId))
        {
            return Task.FromResult(
                this.rooms.AcceptRegistryManagedLiveReplacement(
                    matchId,
                    userId,
                    invitationId));
        }

        return this.invitations() switch
        {
            InMemoryLobbyInvitationRegistry memory =>
                memory.AcceptNamedTeamMatchInvitationAsync(
                    this.rooms,
                    matchId,
                    userId,
                    invitationId,
                    cancellationToken),
            PostgresLobbyInvitationRegistry postgres =>
                postgres.AcceptNamedTeamMatchInvitationAsync(
                    this.rooms,
                    matchId,
                    userId,
                    invitationId,
                    cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated named Team Match invitations."),
        };
    }
}

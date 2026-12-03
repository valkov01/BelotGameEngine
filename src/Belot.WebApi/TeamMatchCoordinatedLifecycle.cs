namespace Belot.WebApi;

internal enum TeamMatchTerminalStatus
{
    Success,
    Forbidden,
    NotFound,
    Conflict,
}

internal sealed record TeamMatchTerminalRelease(
    string MatchId,
    Guid InvitationId,
    string OwnerGeneration,
    LobbyInvitationReleaseReason Reason);

internal sealed record TeamMatchTerminalResult(
    TeamMatchTerminalStatus Status,
    TeamMatchLobbyDto? Lobby = null,
    TeamMatchTerminalRelease? Release = null,
    string? Error = null);

internal sealed class TeamMatchCoordinatedLifecycleService(
    ILobbyInvitationRegistry invitations,
    TeamMatchLobbyService rooms)
{
    public Task<TeamMatchTerminalResult> CancelAsync(
        string matchId,
        string userId,
        CancellationToken cancellationToken = default) =>
        this.TransitionAsync(
            matchId,
            userId,
            TeamMatchLobbyLifecycleState.Cancelled,
            cancellationToken);

    public Task<TeamMatchTerminalResult> ExpireAsync(
        string matchId,
        CancellationToken cancellationToken = default) =>
        this.TransitionAsync(
            matchId,
            null,
            TeamMatchLobbyLifecycleState.Expired,
            cancellationToken);

    public Task<TeamMatchTerminalResult> CompleteAsync(
        string matchId,
        CancellationToken cancellationToken = default) =>
        this.TransitionAsync(
            matchId,
            null,
            TeamMatchLobbyLifecycleState.Completed,
            cancellationToken);

    public Task<TeamMatchTerminalResult> RetryReleaseAsync(
        string matchId,
        CancellationToken cancellationToken = default) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory =>
                memory.ReleaseTeamMatchTerminalAsync(
                    rooms,
                    matchId,
                    cancellationToken),
            PostgresLobbyInvitationRegistry postgres =>
                postgres.ReleaseTeamMatchTerminalAsync(
                    rooms,
                    matchId,
                    cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated Team Match lifecycle."),
        };

    public Task<TeamMatchLobbyResult> ReconcileStartAsync(
        string matchId,
        CancellationToken cancellationToken = default) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory =>
                memory.ReconcileTeamMatchStartAsync(
                    rooms,
                    matchId,
                    cancellationToken),
            PostgresLobbyInvitationRegistry postgres =>
                postgres.ReconcileTeamMatchStartAsync(
                    rooms,
                    matchId,
                    cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support Team Match start recovery."),
        };

    public Task<TeamMatchInvitationRotationResult> ReconcileRotationAsync(
        string matchId,
        CancellationToken cancellationToken = default) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory =>
                memory.ReconcileTeamMatchRotationAsync(
                    rooms,
                    matchId,
                    cancellationToken),
            PostgresLobbyInvitationRegistry postgres =>
                postgres.ReconcileTeamMatchRotationAsync(
                    rooms,
                    matchId,
                    cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support Team Match rotation recovery."),
        };

    private async Task<TeamMatchTerminalResult> TransitionAsync(
        string matchId,
        string? userId,
        TeamMatchLobbyLifecycleState terminal,
        CancellationToken cancellationToken)
    {
        var transitioned = rooms.BeginTerminalTransition(
            matchId,
            userId,
            terminal);
        if (transitioned.Release is null
            || transitioned.Status != TeamMatchTerminalStatus.Success)
        {
            return transitioned;
        }

        return await this.ReleaseAsync(
            transitioned,
            cancellationToken);
    }

    private Task<TeamMatchTerminalResult> ReleaseAsync(
        TeamMatchTerminalResult transitioned,
        CancellationToken cancellationToken) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory =>
                memory.ReleaseTeamMatchTerminalAsync(
                    rooms,
                    transitioned,
                    cancellationToken),
            PostgresLobbyInvitationRegistry postgres =>
                postgres.ReleaseTeamMatchTerminalAsync(
                    rooms,
                    transitioned,
                    cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated Team Match lifecycle."),
        };
}

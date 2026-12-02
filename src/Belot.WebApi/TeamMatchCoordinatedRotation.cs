namespace Belot.WebApi;

internal enum TeamMatchInvitationRotationStatus
{
    Success,
    Invalid,
    Forbidden,
    NotFound,
    Conflict,
    AllocationFailed,
}

internal sealed record TeamMatchInvitationRotationLease(
    string MatchId,
    string HostUserId,
    string OwnerGeneration,
    Guid InvitationId,
    Guid AttemptId,
    Guid ExecutionId,
    DateTimeOffset WaitingDeadlineAt,
    Guid? CandidateInvitationId = null)
{
    public override string ToString() => nameof(TeamMatchInvitationRotationLease);
}

internal sealed record TeamMatchInvitationRotationResult(
    TeamMatchInvitationRotationStatus Status,
    LobbyInvitationIssueResult? Invitation = null,
    TeamMatchInvitationRotationLease? Lease = null,
    string? Error = null);

internal sealed class TeamMatchCoordinatedRotationService(
    ILobbyInvitationRegistry invitations,
    TeamMatchLobbyService rooms)
{
    public Task<TeamMatchInvitationRotationResult> RotateAsync(
        string matchId,
        string userId,
        CancellationToken cancellationToken = default) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.RotateTeamMatchAsync(
                rooms, matchId, userId, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.RotateTeamMatchAsync(
                rooms, matchId, userId, cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated Team Match rotation."),
        };
}

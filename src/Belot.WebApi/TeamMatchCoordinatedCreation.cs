namespace Belot.WebApi;

using Belot.Engine.Game;
using Belot.Engine.Players;

internal enum TeamMatchCreationStatus
{
    Success,
    Invalid,
    AllocationFailed,
}

internal sealed record TeamMatchCreationResult(
    TeamMatchCreationStatus Status,
    TeamMatchLobbyDto? Lobby = null,
    LobbyInvitationIssueResult? Invitation = null,
    string? Error = null);

internal sealed record TeamMatchCreationCandidate(
    string MatchId,
    string OwnerGeneration,
    Guid AttemptId,
    string HostUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset WaitingDeadlineAt,
    string Name,
    string? Description,
    string Team1Name,
    string Team2Name,
    int ScheduledDeals,
    bool BarometerEnabled,
    int OrganizerTable,
    PlayerPosition OrganizerSeat)
{
    public override string ToString() => nameof(TeamMatchCreationCandidate);
}

internal sealed record TeamMatchCreationStageResult(
    TeamMatchCreationStatus Status,
    TeamMatchCreationCandidate? Candidate = null,
    string? Error = null);

internal sealed record TeamMatchCompensationIdentity(
    Guid InvitationId,
    LobbyInvitationMode Mode,
    string TargetId,
    string OwnerGeneration,
    Guid AttemptId)
{
    public override string ToString() => nameof(TeamMatchCompensationIdentity);
}

internal enum TeamMatchCompensationState
{
    InFlight,
    FailedRetryable,
    Compensating,
}

internal sealed record TeamMatchCompensationEntry(
    TeamMatchCompensationIdentity Identity,
    TeamMatchCompensationState State);

internal sealed record TeamMatchCompensationRetryResult(
    int Processed,
    int Released,
    int Remaining);

internal static class TeamMatchInvitationPolicy
{
    public static readonly TimeSpan AdmissionLifetime = TimeSpan.FromHours(24);

    public static readonly TimeSpan CodeReuseQuarantine = TimeSpan.FromMinutes(10);

    public static LobbyInvitationRequest? Request(
        TeamMatchCreationCandidate candidate,
        DateTimeOffset now)
    {
        if (now >= candidate.WaitingDeadlineAt)
        {
            return null;
        }

        return new LobbyInvitationRequest(
            LobbyInvitationMode.TeamMatch,
            candidate.MatchId,
            candidate.OwnerGeneration,
            new LobbyInvitationLifetimes(
                candidate.WaitingDeadlineAt - now,
                null),
            CodeReuseQuarantine);
    }

    public static LobbyInvitationRequest? RotationRequest(
        TeamMatchInvitationRotationLease lease,
        DateTimeOffset now)
    {
        if (now >= lease.WaitingDeadlineAt)
        {
            return null;
        }

        return new LobbyInvitationRequest(
            LobbyInvitationMode.TeamMatch,
            lease.MatchId,
            lease.OwnerGeneration,
            new LobbyInvitationLifetimes(
                lease.WaitingDeadlineAt - now,
                null),
            CodeReuseQuarantine);
    }
}

internal sealed class TeamMatchCoordinatedCreationService(
    ILobbyInvitationRegistry invitations,
    TeamMatchLobbyService rooms)
{
    public async Task<TeamMatchCreationResult> CreateAsync(
        string hostUserId,
        CreateTeamMatchRequest? request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var staged = rooms.StageRegistryManagedV2(hostUserId, request);
        if (staged.Status != TeamMatchCreationStatus.Success)
        {
            return new TeamMatchCreationResult(staged.Status, Error: staged.Error);
        }

        var candidate = staged.Candidate!;
        var published = false;
        try
        {
            TeamMatchCreationResult result;
            switch (invitations)
            {
                case InMemoryLobbyInvitationRegistry memory:
                    result = memory.CreateTeamMatch(rooms, candidate, cancellationToken);
                    break;
                case PostgresLobbyInvitationRegistry postgres:
                    var issued = await postgres.IssueTeamMatchAsync(
                        candidate,
                        cancellationToken);
                    if (!issued.IsIssued)
                    {
                        return new TeamMatchCreationResult(
                            TeamMatchCreationStatus.AllocationFailed,
                            Invitation: issued);
                    }

                    try
                    {
                        var lobby = postgres.PublishTeamMatch(
                            candidate,
                            issued.Invitation!,
                            rooms);
                        result = new TeamMatchCreationResult(
                            TeamMatchCreationStatus.Success,
                            lobby,
                            issued);
                    }
                    catch
                    {
                        postgres.FailTeamMatchPublication(
                            candidate,
                            issued.Invitation!.InvitationId);
                        await postgres.CompensateTeamMatchAsync(
                            candidate,
                            issued.Invitation.InvitationId,
                            CancellationToken.None);
                        throw;
                    }

                    break;
                default:
                    throw new InvalidOperationException(
                        "The invitation provider does not support coordinated Team Match creation.");
            }

            published = result.Status == TeamMatchCreationStatus.Success;
            return result;
        }
        finally
        {
            if (!published)
            {
                rooms.DiscardRegistryManagedV2(candidate);
            }
        }
    }
}

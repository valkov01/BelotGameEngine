namespace Belot.WebApi;

using Belot.Engine.Players;

internal enum TeamMatchInvitationAdmissionStatus
{
    Success,
    Invalid,
    NotFound,
    Conflict,
}

internal sealed record TeamMatchSeatPreview(
    string MatchId,
    IReadOnlyList<TeamMatchSeatAddress> SelectableSeats,
    TeamMatchSeatAddress? YourReservation,
    TeamMatchSeatAddress? YourSeat);

internal sealed record TeamMatchInvitationAdmissionResult(
    TeamMatchInvitationAdmissionStatus Status,
    TeamMatchSeatPreview? Preview = null,
    string? Error = null);

/// <summary>Provider-coordinated Team Match invitation preview and ordinary admission.</summary>
internal sealed class TeamMatchCoordinatedAdmissionService(
    ILobbyInvitationRegistry invitations,
    TeamMatchLobbyService rooms)
{
    public Task<TeamMatchInvitationAdmissionResult> PreviewAsync(
        string userId,
        string? credential,
        bool isCode,
        CancellationToken cancellationToken = default) =>
        invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.PreviewTeamMatchAsync(
                rooms, userId, credential, isCode, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.PreviewTeamMatchAsync(
                rooms, userId, credential, isCode, cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated Team Match admission."),
        };

    public Task<TeamMatchInvitationAdmissionResult> AdmitAsync(
        string userId,
        string? credential,
        bool isCode,
        int table,
        PlayerPosition seat,
        CancellationToken cancellationToken = default)
    {
        if (!TeamMatchLobbyService.IsValidSeat(table, seat))
        {
            return Task.FromResult(new TeamMatchInvitationAdmissionResult(
                TeamMatchInvitationAdmissionStatus.Invalid,
                Error: "Choose a valid table and compass seat."));
        }

        return invitations switch
        {
            InMemoryLobbyInvitationRegistry memory => memory.AdmitTeamMatchAsync(
                rooms, userId, credential, isCode, table, seat, cancellationToken),
            PostgresLobbyInvitationRegistry postgres => postgres.AdmitTeamMatchAsync(
                rooms, userId, credential, isCode, table, seat, cancellationToken),
            _ => throw new InvalidOperationException(
                "The invitation provider does not support coordinated Team Match admission."),
        };
    }
}

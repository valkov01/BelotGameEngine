namespace Belot.WebApi;

using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Configuration;

using Belot.Engine.Game;
using Belot.Engine.GameMechanics;
using Belot.Engine.Players;

/// <summary>Only a private, unlisted two-table match is supported in A10.3.</summary>
public sealed class CreateTeamMatchRequest
{
    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? Team1Name { get; init; }

    public string? Team2Name { get; init; }

    public int ScheduledDeals { get; init; } = 4;

    public bool BarometerEnabled { get; init; } = true;

    /// <summary>The organizer must be seated, but can choose ANY absolute seat.</summary>
    public int OrganizerTable { get; init; } = 1;

    public PlayerPosition OrganizerSeat { get; init; } = PlayerPosition.South;
}

public sealed record TeamMatchSeatAddress(int Table, PlayerPosition Seat);

public sealed record JoinTeamMatchRequest(string? InvitationCode, int Table, PlayerPosition Seat);

public sealed record MoveTeamMatchSeatRequest(int Table, PlayerPosition Seat);

public sealed record SetTeamMatchBotRequest(int Table, PlayerPosition Seat, string? BotProfileId);

public sealed record ReserveTeamMatchSeatRequest(int Table, PlayerPosition Seat, string? ReservedUserId);

/// <summary>No stable user IDs, invitation secrets or hands in lobby responses.</summary>
public sealed record TeamMatchSeatDto(
    int Table,
    PlayerPosition Seat,
    int TeamNumber,
    bool IsOccupied,
    bool IsHost,
    bool IsYou,
    bool IsReserved,
    bool ReservedForYou,
    string? BotProfileId)
{
    public string? DisplayName { get; init; }
}

public sealed record TeamMatchLobbyDto(
    string MatchId,
    string Name,
    string? Description,
    string Team1Name,
    string Team2Name,
    int ScheduledDeals,
    bool BarometerEnabled,
    bool IsStarted,
    TeamMatchSeatAddress YourSeat,
    IReadOnlyList<TeamMatchSeatDto> Seats);

public sealed record CreateTeamMatchResponse(TeamMatchLobbyDto Lobby, string InvitationCode);

public sealed record RotateTeamMatchInviteResponse(string InvitationCode);

internal enum TeamMatchBotCommitResult
{
    Accepted,
    Stale,
    Cancelled,
    Failed,
}

internal sealed record TeamMatchBotDecisionLease(
    string MatchId,
    int Table,
    PlayerPosition Seat,
    BelotDecision Decision,
    string BotProfileId,
    int SeatVersion,
    long ExpectedRevision,
    long LeaseId,
    IPlayer Player,
    BelotSeatView View);

internal enum TeamMatchLobbyStatus
{
    Success,
    Invalid,
    Forbidden,
    NotFound,
    Conflict,
}

internal enum TeamMatchLobbyLifecycleVersion
{
    Legacy = 1,
    V2 = 2,
}

internal enum TeamMatchLobbyLifecycleState
{
    Waiting,
    Starting,
    Started,
    Completed,
    Cancelled,
    Expired,
}

internal enum TeamMatchInvitationRotationAttemptState
{
    None,
    Active,
    Unresolved,
    RecoveryInProgress,
}

internal sealed record TeamMatchLobbyResult(
    TeamMatchLobbyStatus Status,
    TeamMatchLobbyDto? Lobby = null,
    string? InvitationCode = null,
    string? Error = null);

internal sealed record TeamMatchV2LobbySnapshot(
    TeamMatchLobbyDto Lobby,
    TeamMatchLobbyLifecycleState LifecycleState,
    DateTimeOffset WaitingDeadlineAt);

internal sealed record TeamMatchStartLease(
    string MatchId,
    string HostUserId,
    Guid AttemptId,
    int ScheduledDeals,
    bool BarometerEnabled,
    IReadOnlyList<TeamMatchHumanSeat> HumanSeats,
    Guid? InvitationId = null,
    string? OwnerGeneration = null,
    DateTimeOffset? WaitingDeadlineAt = null,
    Guid? ExecutionId = null,
    bool IsRecovery = false)
{
    public override string ToString() => nameof(TeamMatchStartLease);
}

internal sealed record TeamMatchStartBeginResult(
    TeamMatchLobbyStatus Status,
    TeamMatchStartLease? Lease = null,
    string? Error = null);

internal sealed record TeamMatchStartCandidate(
    TeamMatchCoreCoordinator Game,
    TeamMatchSeatActionBoundary Actions);

internal sealed record TeamMatchStartRecoveryState(
    Guid? AttemptId,
    Guid? ExecutionId,
    bool Unresolved,
    TeamMatchLobbyLifecycleState LifecycleState,
    TeamMatchCoreCoordinator? PendingGame);

internal sealed record TeamMatchRotationRecoveryState(
    Guid? AttemptId,
    Guid? ExecutionId,
    Guid? CandidateInvitationId,
    Guid? InvitationId,
    TeamMatchInvitationRotationAttemptState AttemptState);

internal sealed record TeamMatchMaintenanceStart(
    TeamMatchStartLease Lease);

internal sealed record TeamMatchMaintenanceRotation(
    TeamMatchInvitationRotationLease Lease);

/// <summary>
/// A10.3 private lobby state. Process-local pending #12 durable persistence.
/// All admission, host, seat, reserve and start mutations are serialized together.
/// The private code is stored only as a hash; it never appears in a GET/seat DTO.
/// </summary>
internal sealed partial class TeamMatchLobbyService
{
    private static readonly PlayerPosition[] CompassSeats =
    {
        PlayerPosition.South, PlayerPosition.East,
        PlayerPosition.North, PlayerPosition.West,
    };

    internal static readonly TimeSpan WaitingLifetime =
        TeamMatchInvitationPolicy.AdmissionLifetime;

    private readonly object gate = new();

    private readonly Dictionary<string, RoomState> rooms = new(StringComparer.Ordinal);

    private readonly Dictionary<Guid, TeamMatchCreationCandidate> stagedCreations = new();

    private readonly string ownerGeneration = NewSecret(16);

    private readonly int publicEventCapacity;

    private readonly Func<int, bool, TeamMatchCoreCoordinator> createGame;

    private readonly Func<string, IPlayer> createBot;

    private readonly int maximumActiveMatches;

    private readonly TimeProvider timeProvider;

    private readonly Action<TeamMatchCreationCandidate>? beforeRegistryPublication;

    private readonly Action? beforeRegistryAdmissionLock;

    private int automationScanCursor;

    private long nextAutomationLease;

    internal event Action? AutomationRequested;

    public TeamMatchLobbyService(
        IConfiguration? configuration = null,
        TimeProvider? timeProvider = null)
        : this(
            configuration,
            (scheduledDeals, barometerEnabled) =>
                new TeamMatchCoreCoordinator(
                    scheduledDeals,
                    barometerEnabled: barometerEnabled),
            BotProfiles.Create,
            timeProvider)
    {
    }

    internal TeamMatchLobbyService(
        IConfiguration? configuration,
        Func<int, bool, TeamMatchCoreCoordinator> createGame,
        Func<string, IPlayer>? createBot = null,
        TimeProvider? timeProvider = null,
        Action<TeamMatchCreationCandidate>? beforeRegistryPublication = null,
        Action? beforeRegistryAdmissionLock = null)
    {
        this.publicEventCapacity = Math.Clamp(
            configuration?.GetValue("TeamMatch:PublicEventsPerTable", 512) ?? 512,
            1,
            4096);
        this.maximumActiveMatches = Math.Clamp(
            configuration?.GetValue(
                "TeamMatch:Automation:MaximumActiveMatches",
                20) ?? 20,
            1,
            1000);
        this.createGame = createGame ?? throw new ArgumentNullException(nameof(createGame));
        this.createBot = createBot ?? BotProfiles.Create;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.beforeRegistryPublication = beforeRegistryPublication;
        this.beforeRegistryAdmissionLock = beforeRegistryAdmissionLock;
    }

    private sealed class SeatState
    {
        public required int Table { get; init; }

        public required PlayerPosition Position { get; init; }

        public string? UserId { get; set; }

        public string? ReservedUserId { get; set; }

        public string? BotProfileId { get; set; }
    }

    private sealed partial class RoomState
    {
        public required string Id { get; init; }

        public required TeamMatchLobbyLifecycleVersion LifecycleVersion { get; init; }

        public required DateTimeOffset CreatedAt { get; init; }

        public required DateTimeOffset WaitingDeadlineAt { get; init; }

        public TeamMatchLobbyLifecycleState LifecycleState { get; set; }

        public Guid? StartAttemptId { get; set; }

        public Guid? StartExecutionId { get; set; }

        public bool StartUnresolved { get; set; }

        public TeamMatchCoreCoordinator? PendingGame { get; set; }

        public TeamMatchSeatActionBoundary? PendingActions { get; set; }

        public TeamMatchTerminalRelease? TerminalRelease { get; set; }

        public required bool RegistryManaged { get; init; }

        public string? InvitationOwnerGeneration { get; init; }

        public Guid? InvitationId { get; set; }

        public Guid? CreationAttemptId { get; init; }

        public Guid? InvitationRotationAttemptId { get; set; }

        public Guid? InvitationRotationExecutionId { get; set; }

        public Guid? InvitationRotationCandidateId { get; set; }

        public TeamMatchInvitationRotationAttemptState InvitationRotationAttemptState { get; set; }

        public required string HostId { get; init; }

        public required string Name { get; init; }

        public string? Description { get; init; }

        public required string Team1Name { get; init; }

        public required string Team2Name { get; init; }

        public required int ScheduledDeals { get; init; }

        public required bool BarometerEnabled { get; init; }

        public required byte[] InviteCodeHash { get; set; }

        public required SeatState[] Seats { get; init; }

        public TeamMatchCoreCoordinator? Game { get; set; }

        public TeamMatchSeatActionBoundary? Actions { get; set; }
    }

    public TeamMatchLobbyResult Create(
        string callerUserId,
        CreateTeamMatchRequest? request) =>
        this.Create(
            callerUserId,
            request,
            TeamMatchLobbyLifecycleVersion.Legacy);

    internal TeamMatchLobbyResult CreateV2(
        string callerUserId,
        CreateTeamMatchRequest? request) =>
        this.Create(
            callerUserId,
            request,
            TeamMatchLobbyLifecycleVersion.V2);

    internal TeamMatchCreationStageResult StageRegistryManagedV2(
        string callerUserId,
        CreateTeamMatchRequest? request)
    {
        var validationError = ValidateCreate(callerUserId, request);
        if (validationError != null)
        {
            return new TeamMatchCreationStageResult(
                TeamMatchCreationStatus.Invalid,
                Error: validationError);
        }

        var validRequest = request!;
        lock (this.gate)
        {
            string matchId;
            do
            {
                matchId = NewSecret(16);
            }
            while (this.rooms.ContainsKey(matchId)
                || this.stagedCreations.Values.Any(candidate =>
                    string.Equals(candidate.MatchId, matchId, StringComparison.Ordinal)));

            var createdAt = LobbyInvitationRules.TruncateToMicroseconds(
                this.timeProvider.GetUtcNow());
            var candidate = new TeamMatchCreationCandidate(
                matchId,
                this.ownerGeneration,
                Guid.NewGuid(),
                callerUserId,
                createdAt,
                createdAt + WaitingLifetime,
                TextOrDefault(validRequest.Name, $"Отборен мач #{matchId[..8]}"),
                string.IsNullOrWhiteSpace(validRequest.Description) ? null : validRequest.Description.Trim(),
                TextOrDefault(validRequest.Team1Name, "Отбор 1"),
                TextOrDefault(validRequest.Team2Name, "Отбор 2"),
                validRequest.ScheduledDeals,
                validRequest.BarometerEnabled,
                validRequest.OrganizerTable,
                validRequest.OrganizerSeat);
            this.stagedCreations.Add(candidate.AttemptId, candidate);
            return new TeamMatchCreationStageResult(
                TeamMatchCreationStatus.Success,
                candidate);
        }
    }

    internal TeamMatchLobbyDto PublishRegistryManagedV2(
        TeamMatchCreationCandidate candidate,
        LobbyInvitationRecord invitation)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(invitation);
        lock (this.gate)
        {
            if (!this.stagedCreations.TryGetValue(candidate.AttemptId, out var owned)
                || !ReferenceEquals(owned, candidate)
                || invitation.Mode != LobbyInvitationMode.TeamMatch
                || invitation.TargetId != candidate.MatchId
                || invitation.OwnerGeneration != candidate.OwnerGeneration
                || this.rooms.ContainsKey(candidate.MatchId))
            {
                throw new InvalidOperationException(
                    "The Team Match creation attempt is no longer owned.");
            }

            if (this.timeProvider.GetUtcNow() >= candidate.WaitingDeadlineAt)
            {
                throw new InvalidOperationException(
                    "The Team Match admission deadline elapsed before publication.");
            }

            this.beforeRegistryPublication?.Invoke(candidate);
            var room = CreateRoomState(
                candidate.MatchId,
                candidate.HostUserId,
                candidate,
                TeamMatchLobbyLifecycleVersion.V2,
                registryManaged: true,
                invitationId: invitation.InvitationId);
            this.rooms.Add(candidate.MatchId, room);
            this.stagedCreations.Remove(candidate.AttemptId);
            return View(room, candidate.HostUserId);
        }
    }

    internal bool DiscardRegistryManagedV2(TeamMatchCreationCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (this.gate)
        {
            return this.stagedCreations.TryGetValue(candidate.AttemptId, out var owned)
                && ReferenceEquals(owned, candidate)
                && this.stagedCreations.Remove(candidate.AttemptId);
        }
    }

    internal TeamMatchInvitationAdmissionResult PreviewRegistryManagedV2(
        LobbyInvitationRecord invitation,
        string userId,
        Func<bool>? revalidateInvitation = null)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            var room = this.Find(invitation.TargetId);
            return this.ValidateRegistryManagedAdmission(
                room,
                invitation,
                revalidateInvitation,
                room?.InvitationRotationCandidateId)
                ? new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.Success,
                    BuildSeatPreview(room!, userId))
                : new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.NotFound);
        }
    }

    internal TeamMatchInvitationAdmissionResult AdmitRegistryManagedV2(
        LobbyInvitationRecord invitation,
        string userId,
        int table,
        PlayerPosition seat,
        Func<bool>? revalidateInvitation = null)
    {
        ArgumentNullException.ThrowIfNull(invitation);
        MultiplayerPrestartRules.ValidateUserId(userId);
        if (!IsValidSeat(table, seat))
        {
            return new TeamMatchInvitationAdmissionResult(
                TeamMatchInvitationAdmissionStatus.Invalid,
                Error: "Choose a valid table and compass seat.");
        }

        this.beforeRegistryAdmissionLock?.Invoke();
        lock (this.gate)
        {
            var room = this.Find(invitation.TargetId);
            if (!this.ValidateRegistryManagedAdmission(
                    room,
                    invitation,
                    revalidateInvitation,
                    room?.InvitationRotationCandidateId))
            {
                return new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.NotFound);
            }

            var existing = room!.Seats.FirstOrDefault(candidate =>
                string.Equals(candidate.UserId, userId, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.Success,
                    BuildSeatPreview(room, userId));
            }

            var target = FindSeat(room, table, seat)!;
            var ownReservation = room.Seats.FirstOrDefault(candidate =>
                string.Equals(candidate.ReservedUserId, userId, StringComparison.Ordinal));
            if (target.UserId != null
                || target.BotProfileId != null
                || (target.ReservedUserId != null
                    && !string.Equals(
                        target.ReservedUserId,
                        userId,
                        StringComparison.Ordinal))
                || (ownReservation != null && !ReferenceEquals(ownReservation, target)))
            {
                return new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.Conflict,
                    Error: "That seat is unavailable or reserved for a different account.");
            }

            target.UserId = userId;
            target.ReservedUserId = null;
            ConsumeNamedPrestartInvitation(room, userId);
            return new TeamMatchInvitationAdmissionResult(
                TeamMatchInvitationAdmissionStatus.Success,
                BuildSeatPreview(room, userId));
        }
    }

    internal TeamMatchInvitationRotationResult BeginRegistryManagedV2Rotation(
        string matchId,
        string userId)
    {
        MultiplayerPrestartRules.ValidateUserId(userId);
        LobbyInvitationRules.EnsureValidTarget(
            LobbyInvitationMode.TeamMatch,
            matchId);
        lock (this.gate)
        {
            var room = this.Find(matchId);
            if (room is null)
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.NotFound);
            }

            if (!IsMember(room, userId))
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Forbidden);
            }

            if (!string.Equals(
                    room.HostId,
                    userId,
                    StringComparison.Ordinal))
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Forbidden);
            }

            if (room.InvitationRotationAttemptState
                    == TeamMatchInvitationRotationAttemptState.Unresolved
                && room.InvitationRotationAttemptId is not null
                && room.InvitationRotationExecutionId is null
                && room.InvitationRotationCandidateId is not null
                && room.InvitationId is not null
                && room.InvitationOwnerGeneration is not null)
            {
                room.InvitationRotationAttemptState =
                    TeamMatchInvitationRotationAttemptState.RecoveryInProgress;
                var recoveryExecutionId = Guid.NewGuid();
                room.InvitationRotationExecutionId = recoveryExecutionId;
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Success,
                    Lease: new TeamMatchInvitationRotationLease(
                        room.Id,
                        room.HostId,
                        room.InvitationOwnerGeneration,
                        room.InvitationId.Value,
                        room.InvitationRotationAttemptId.Value,
                        recoveryExecutionId,
                        room.WaitingDeadlineAt,
                        room.InvitationRotationCandidateId.Value));
            }

            if (!room.RegistryManaged
                || room.LifecycleVersion != TeamMatchLobbyLifecycleVersion.V2
                || room.InvitationId is null
                || room.InvitationOwnerGeneration is null
                || room.Game != null
                || room.LifecycleState != TeamMatchLobbyLifecycleState.Waiting
                || this.timeProvider.GetUtcNow() >= room.WaitingDeadlineAt
                || room.InvitationRotationAttemptId is not null)
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Conflict,
                    Error: "The Team Match invitation cannot be regenerated in its current state.");
            }

            var attemptId = Guid.NewGuid();
            var executionId = Guid.NewGuid();
            room.InvitationRotationAttemptId = attemptId;
            room.InvitationRotationExecutionId = executionId;
            room.InvitationRotationAttemptState =
                TeamMatchInvitationRotationAttemptState.Active;
            var lease = new TeamMatchInvitationRotationLease(
                room.Id,
                room.HostId,
                room.InvitationOwnerGeneration,
                room.InvitationId.Value,
                attemptId,
                executionId,
                room.WaitingDeadlineAt);
            return new TeamMatchInvitationRotationResult(
                TeamMatchInvitationRotationStatus.Success,
                Lease: lease);
        }
    }

    internal TeamMatchInvitationRotationResult? PreflightRegistryManagedV2Rotation(
        string matchId,
        string userId)
    {
        MultiplayerPrestartRules.ValidateUserId(userId);
        LobbyInvitationRules.EnsureValidTarget(
            LobbyInvitationMode.TeamMatch,
            matchId);
        lock (this.gate)
        {
            var room = this.Find(matchId);
            if (room is null)
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.NotFound);
            }

            if (!IsMember(room, userId)
                || !string.Equals(
                    room.HostId,
                    userId,
                    StringComparison.Ordinal))
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Forbidden);
            }

            return room.InvitationRotationAttemptState
                    is TeamMatchInvitationRotationAttemptState.Active
                    or TeamMatchInvitationRotationAttemptState.RecoveryInProgress
                || (room.InvitationRotationAttemptState
                        == TeamMatchInvitationRotationAttemptState.Unresolved
                    && room.InvitationRotationExecutionId is not null)
                ? new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Conflict,
                    Error: "A Team Match invitation rotation is already in progress.")
                : null;
        }
    }

    internal TeamMatchInvitationRotationResult RotateRegistryManagedV2(
        string matchId,
        string userId,
        Func<TeamMatchInvitationRotationLease, LobbyInvitationIssueResult> rotate)
    {
        ArgumentNullException.ThrowIfNull(rotate);
        var begin = this.BeginRegistryManagedV2Rotation(matchId, userId);
        if (begin.Status != TeamMatchInvitationRotationStatus.Success)
        {
            return begin;
        }

        var lease = begin.Lease!;
        try
        {
            var issued = rotate(lease);
            if (!issued.IsIssued)
            {
                this.RollbackRegistryManagedV2Rotation(lease);
                return new TeamMatchInvitationRotationResult(
                    issued.Status == LobbyInvitationIssueStatus.Exhausted
                        ? TeamMatchInvitationRotationStatus.AllocationFailed
                        : TeamMatchInvitationRotationStatus.Conflict,
                    issued);
            }

            if (!this.CompleteRegistryManagedV2Rotation(
                    lease,
                    issued.Invitation!.InvitationId))
            {
                throw new InvalidOperationException(
                    "The Team Match rotation attempt is no longer owned.");
            }

            return new TeamMatchInvitationRotationResult(
                TeamMatchInvitationRotationStatus.Success,
                issued);
        }
        catch
        {
            this.RollbackRegistryManagedV2Rotation(lease);
            throw;
        }
        finally
        {
            this.RelinquishRegistryManagedV2RotationExecution(lease);
        }
    }

    internal bool CompleteRegistryManagedV2Rotation(
        TeamMatchInvitationRotationLease lease,
        Guid invitationId)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var room = this.Find(lease.MatchId);
            if (room is null
                || room.InvitationRotationAttemptId != lease.AttemptId
                || room.InvitationRotationExecutionId != lease.ExecutionId
                || room.InvitationRotationAttemptState
                    is not TeamMatchInvitationRotationAttemptState.Active
                    and not TeamMatchInvitationRotationAttemptState.RecoveryInProgress
                || room.InvitationId != lease.InvitationId
                || room.InvitationRotationCandidateId is not null
                    && room.InvitationRotationCandidateId != invitationId
                || room.InvitationOwnerGeneration != lease.OwnerGeneration
                || room.WaitingDeadlineAt != lease.WaitingDeadlineAt
                || room.HostId != lease.HostUserId
                || room.LifecycleVersion != TeamMatchLobbyLifecycleVersion.V2
                || !room.RegistryManaged)
            {
                return false;
            }

            room.InvitationId = invitationId;
            room.InvitationRotationAttemptId = null;
            room.InvitationRotationCandidateId = null;
            room.InvitationRotationAttemptState =
                TeamMatchInvitationRotationAttemptState.None;
            // The execution owner is cleared after cleanup by Relinquish.
            return true;
        }
    }

    internal bool PublishRegistryManagedV2RotationCandidate(
        TeamMatchInvitationRotationLease lease,
        Guid candidateInvitationId)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var room = this.Find(lease.MatchId);
            if (room is null
                || room.InvitationRotationAttemptId != lease.AttemptId
                || room.InvitationRotationExecutionId != lease.ExecutionId
                || room.InvitationRotationAttemptState
                    != TeamMatchInvitationRotationAttemptState.Active
                || room.InvitationId != lease.InvitationId
                || room.InvitationOwnerGeneration != lease.OwnerGeneration
                || room.WaitingDeadlineAt != lease.WaitingDeadlineAt
                || room.HostId != lease.HostUserId)
            {
                return false;
            }

            room.InvitationRotationCandidateId = candidateInvitationId;
            return true;
        }
    }

    internal bool MarkRegistryManagedV2RotationUnresolved(
        TeamMatchInvitationRotationLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var room = this.Find(lease.MatchId);
            if (room is null
                || room.InvitationRotationAttemptId != lease.AttemptId
                || room.InvitationRotationExecutionId != lease.ExecutionId
                || room.InvitationRotationAttemptState
                    is not TeamMatchInvitationRotationAttemptState.Active
                    and not TeamMatchInvitationRotationAttemptState.RecoveryInProgress
                || room.InvitationId != lease.InvitationId
                || room.InvitationOwnerGeneration != lease.OwnerGeneration
                || room.WaitingDeadlineAt != lease.WaitingDeadlineAt
                || room.HostId != lease.HostUserId)
            {
                return false;
            }

            room.InvitationRotationAttemptState =
                TeamMatchInvitationRotationAttemptState.Unresolved;
            return true;
        }
    }

    internal bool RelinquishStartExecution(TeamMatchStartLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var room = this.Find(lease.MatchId);
            if (room is null
                || room.StartAttemptId != lease.AttemptId
                || room.StartExecutionId != lease.ExecutionId
                || !string.Equals(
                    room.HostId,
                    lease.HostUserId,
                    StringComparison.Ordinal))
            {
                return false;
            }

            room.StartExecutionId = null;
            return true;
        }
    }

    internal bool RollbackRegistryManagedV2Rotation(
        TeamMatchInvitationRotationLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var room = this.Find(lease.MatchId);
            if (room is null
                || room.InvitationRotationAttemptId != lease.AttemptId
                || room.InvitationRotationExecutionId != lease.ExecutionId
                || room.InvitationId != lease.InvitationId
                || room.InvitationOwnerGeneration != lease.OwnerGeneration
                || room.WaitingDeadlineAt != lease.WaitingDeadlineAt
                || room.HostId != lease.HostUserId)
            {
                return false;
            }

            room.InvitationRotationAttemptId = null;
            room.InvitationRotationCandidateId = null;
            room.InvitationRotationAttemptState =
                TeamMatchInvitationRotationAttemptState.None;
            return true;
        }
    }

    internal bool RelinquishRegistryManagedV2RotationExecution(
        TeamMatchInvitationRotationLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var room = this.Find(lease.MatchId);
            if (room is null
                || (room.InvitationRotationAttemptId is { } attempt
                    && attempt != lease.AttemptId)
                || room.InvitationRotationExecutionId != lease.ExecutionId
                || room.InvitationOwnerGeneration != lease.OwnerGeneration
                || room.WaitingDeadlineAt != lease.WaitingDeadlineAt
                || room.HostId != lease.HostUserId)
            {
                return false;
            }

            room.InvitationRotationExecutionId = null;
            return true;
        }
    }

    private TeamMatchLobbyResult Create(
        string callerUserId,
        CreateTeamMatchRequest? request,
        TeamMatchLobbyLifecycleVersion lifecycleVersion)
    {
        var validationError = ValidateCreate(callerUserId, request);
        if (validationError != null)
        {
            return Invalid(validationError);
        }

        var validRequest = request!;
        lock (this.gate)
        {
            var id = NewSecret(16);
            var invitationCode = NewSecret(32);
            var createdAt = this.timeProvider.GetUtcNow();
            var seats = (from table in new[] { 1, 2 }
                         from seat in CompassSeats
                         select new SeatState { Table = table, Position = seat }).ToArray();
            var hostSeat = seats.Single(seat =>
                seat.Table == validRequest.OrganizerTable && seat.Position == validRequest.OrganizerSeat);
            hostSeat.UserId = callerUserId;
            var match = new RoomState
            {
                Id = id,
                LifecycleVersion = lifecycleVersion,
                CreatedAt = createdAt,
                WaitingDeadlineAt = createdAt + WaitingLifetime,
                LifecycleState = TeamMatchLobbyLifecycleState.Waiting,
                RegistryManaged = false,
                HostId = callerUserId,
                Name = TextOrDefault(validRequest.Name, $"Отборен мач #{id[..8]}"),
                Description = string.IsNullOrWhiteSpace(validRequest.Description) ? null : validRequest.Description.Trim(),
                Team1Name = TextOrDefault(validRequest.Team1Name, "Отбор 1"),
                Team2Name = TextOrDefault(validRequest.Team2Name, "Отбор 2"),
                ScheduledDeals = validRequest.ScheduledDeals,
                BarometerEnabled = validRequest.BarometerEnabled,
                InviteCodeHash = HashCode(invitationCode),
                Seats = seats,
            };
            this.rooms.Add(id, match);
            return new TeamMatchLobbyResult(
                TeamMatchLobbyStatus.Success, View(match, callerUserId), invitationCode);
        }
    }

    public TeamMatchLobbyResult Get(string matchId, string callerUserId)
    {
        lock (this.gate)
        {
            var match = this.Find(matchId);
            if (match == null)
            {
                return new TeamMatchLobbyResult(TeamMatchLobbyStatus.NotFound);
            }

            this.ExpireWaiting(match);
            return IsMember(match, callerUserId)
                ? new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId))
                : new TeamMatchLobbyResult(TeamMatchLobbyStatus.Forbidden);
        }
    }

    internal TeamMatchLobbyResult GetRegistryManagedV2(
        string matchId,
        string callerUserId)
    {
        var snapshot = this.GetRegistryManagedV2Snapshot(
            matchId,
            callerUserId);
        return snapshot is null
            ? new TeamMatchLobbyResult(TeamMatchLobbyStatus.NotFound)
            : new TeamMatchLobbyResult(
                TeamMatchLobbyStatus.Success,
                snapshot.Lobby);
    }

    internal TeamMatchV2LobbySnapshot? GetRegistryManagedV2Snapshot(
        string matchId,
        string callerUserId)
    {
        lock (this.gate)
        {
            var match = this.Find(matchId);
            if (match is null
                || !match.RegistryManaged
                || match.LifecycleVersion
                    != TeamMatchLobbyLifecycleVersion.V2
                || !IsMember(match, callerUserId))
            {
                return null;
            }

            this.ExpireWaiting(match);
            RefreshLifecycleCompletion(match);
            return new TeamMatchV2LobbySnapshot(
                View(match, callerUserId),
                match.LifecycleState,
                match.WaitingDeadlineAt);
        }
    }

    public TeamMatchLobbyResult Join(string matchId, string callerUserId, JoinTeamMatchRequest? request)
    {
        if (request == null || !ValidSeat(request.Table, request.Seat)
            || string.IsNullOrWhiteSpace(request.InvitationCode)
            || request.InvitationCode.Length > 128)
        {
            return Invalid("A valid invitation and a table/seat are required.");
        }

        lock (this.gate)
        {
            var match = this.Find(matchId);
            if (match == null)
            {
                return new TeamMatchLobbyResult(TeamMatchLobbyStatus.NotFound);
            }

            if (match.RegistryManaged)
            {
                return Conflict("Use the coordinated invitation path for this Team Match.");
            }

            if (!CodeMatches(match.InviteCodeHash, request.InvitationCode))
            {
                return new TeamMatchLobbyResult(TeamMatchLobbyStatus.Forbidden);
            }

            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return Conflict(lifecycleError);
            }

            if (match.Game != null)
            {
                return Conflict("The lobby has already started.");
            }

            if (IsMember(match, callerUserId))
            {
                return Conflict("This user already occupies a match seat.");
            }

            var target = FindSeat(match, request.Table, request.Seat)!;
            if (target.UserId != null || target.BotProfileId != null
                || (target.ReservedUserId != null
                    && !string.Equals(target.ReservedUserId, callerUserId, StringComparison.Ordinal))
                || match.Seats.Any(seat =>
                    string.Equals(seat.ReservedUserId, callerUserId, StringComparison.Ordinal)
                    && !ReferenceEquals(seat, target)))
            {
                return Conflict("That seat is unavailable or reserved for a different account.");
            }

            target.UserId = callerUserId;
            target.ReservedUserId = null;
            match.PreStartInvitations.Remove((request.Table, request.Seat));
            return new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId));
        }
    }

    public TeamMatchLobbyResult Move(string matchId, string callerUserId, MoveTeamMatchSeatRequest? request)
    {
        if (request == null || !ValidSeat(request.Table, request.Seat))
        {
            return Invalid("Choose a valid table and compass seat.");
        }

        lock (this.gate)
        {
            var result = this.LookupMember(matchId, callerUserId);
            if (result.Status != TeamMatchLobbyStatus.Success)
            {
                return result;
            }

            var match = this.rooms[matchId];
            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return Conflict(lifecycleError);
            }

            if (match.Game != null)
            {
                return Conflict("Seats are fixed after match start.");
            }

            var source = match.Seats.Single(seat => seat.UserId == callerUserId);
            var target = FindSeat(match, request.Table, request.Seat)!;
            if (ReferenceEquals(source, target))
            {
                return new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId));
            }

            if (target.UserId != null || target.BotProfileId != null
                || (target.ReservedUserId != null && target.ReservedUserId != callerUserId))
            {
                return Conflict("The selected seat is occupied or reserved.");
            }

            source.UserId = null;
            target.UserId = callerUserId;
            target.ReservedUserId = null;
            return new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId));
        }
    }

    public TeamMatchLobbyResult SetBot(string matchId, string callerUserId, SetTeamMatchBotRequest? request)
    {
        if (request == null || !ValidSeat(request.Table, request.Seat)
            || (request.BotProfileId != null && !BotProfiles.IsValid(request.BotProfileId)))
        {
            return Invalid("Choose a valid seat and supported AI difficulty.");
        }

        lock (this.gate)
        {
            var result = this.LookupHost(matchId, callerUserId);
            if (result.Status != TeamMatchLobbyStatus.Success)
            {
                return result;
            }

            var match = this.rooms[matchId];
            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return Conflict(lifecycleError);
            }

            if (match.Game != null)
            {
                return Conflict("Bot assignment is only allowed before match start.");
            }

            var seat = FindSeat(match, request.Table, request.Seat)!;
            if (seat.UserId != null || seat.ReservedUserId != null)
            {
                return Conflict("Occupied or reserved seats cannot be assigned bots.");
            }

            seat.BotProfileId = request.BotProfileId?.ToLowerInvariant();
            return new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId));
        }
    }

    public TeamMatchLobbyResult Reserve(string matchId, string callerUserId, ReserveTeamMatchSeatRequest? request)
    {
        if (request == null || !ValidSeat(request.Table, request.Seat)
            || (request.ReservedUserId != null
                && (string.IsNullOrWhiteSpace(request.ReservedUserId) || request.ReservedUserId.Length > 128)))
        {
            return Invalid("Provide a valid seat and account ID, or null to remove a reservation.");
        }

        lock (this.gate)
        {
            var result = this.LookupHost(matchId, callerUserId);
            if (result.Status != TeamMatchLobbyStatus.Success)
            {
                return result;
            }

            var match = this.rooms[matchId];
            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return Conflict(lifecycleError);
            }

            if (match.Game != null)
            {
                return Conflict("Reservations are fixed when the match starts.");
            }

            var target = FindSeat(match, request.Table, request.Seat)!;
            if (target.UserId != null || target.BotProfileId != null)
            {
                return Conflict("An occupied seat cannot be reserved.");
            }

            if (request.ReservedUserId != null
                && (IsMember(match, request.ReservedUserId)
                    || match.Seats.Any(seat =>
                        !ReferenceEquals(seat, target)
                        && string.Equals(seat.ReservedUserId, request.ReservedUserId, StringComparison.Ordinal))))
            {
                return Conflict("That account already occupies or is reserved for another seat.");
            }

            match.PreStartInvitations.Remove((request.Table, request.Seat));
            target.ReservedUserId = request.ReservedUserId;
            if (request.ReservedUserId != null)
            {
                match.PreStartInvitations.Add(
                    (request.Table, request.Seat),
                    new TeamMatchReplacementInvitationInternal(
                        NewSecret(24), request.ReservedUserId,
                        request.Table, request.Seat, this.timeProvider.GetUtcNow()));
            }

            return new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId));
        }
    }

    public TeamMatchLobbyResult RotateInvite(string matchId, string callerUserId)
    {
        lock (this.gate)
        {
            var result = this.LookupHost(matchId, callerUserId);
            if (result.Status != TeamMatchLobbyStatus.Success)
            {
                return result;
            }

            var match = this.rooms[matchId];
            if (match.RegistryManaged)
            {
                return Conflict("Use the coordinated rotation path for this Team Match.");
            }

            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return Conflict(lifecycleError);
            }

            if (match.Game != null)
            {
                return Conflict("Invitations cannot rotate after the match starts.");
            }

            var code = NewSecret(32);
            match.InviteCodeHash = HashCode(code);
            return new TeamMatchLobbyResult(
                TeamMatchLobbyStatus.Success, View(match, callerUserId), code);
        }
    }

    public TeamMatchLobbyResult Start(string matchId, string callerUserId)
    {
        lock (this.gate)
        {
            var managed = this.Find(matchId);
            if (managed?.RegistryManaged == true)
            {
                return Conflict("Use the coordinated start path for this Team Match.");
            }

            if (this.Find(matchId)?.LifecycleVersion == TeamMatchLobbyLifecycleVersion.Legacy)
            {
                return this.StartLegacy(matchId, callerUserId);
            }
        }

        var begin = this.BeginStart(matchId, callerUserId);
        if (begin.Status != TeamMatchLobbyStatus.Success)
        {
            return new TeamMatchLobbyResult(begin.Status, Error: begin.Error);
        }

        var lease = begin.Lease!;
        TeamMatchCoreCoordinator game;
        TeamMatchSeatActionBoundary actions;
        try
        {
            game = this.createGame(lease.ScheduledDeals, lease.BarometerEnabled);
            ConfigureHumanSeats(game, lease.HumanSeats);
            actions = new TeamMatchSeatActionBoundary(
                game,
                lease.HumanSeats,
                this.publicEventCapacity);
        }
        catch
        {
            this.RollbackStart(lease);
            throw;
        }

        if (!this.CompleteStart(lease, game, actions))
        {
            throw new InvalidOperationException("The Team Match start attempt is no longer owned.");
        }

        lock (this.gate)
        {
            var match = this.rooms[matchId];
            this.ScheduleAssignedBots(match, 1);
            this.ScheduleAssignedBots(match, 2);
            return new TeamMatchLobbyResult(
                TeamMatchLobbyStatus.Success,
                View(match, callerUserId));
        }
    }

    private TeamMatchLobbyResult StartLegacy(string matchId, string callerUserId)
    {
        var result = this.LookupHost(matchId, callerUserId);
        if (result.Status != TeamMatchLobbyStatus.Success)
        {
            return result;
        }

        var match = this.rooms[matchId];
        if (match.Game != null)
        {
            return Conflict("The match has already started.");
        }

        if (match.Seats.Any(seat => seat.UserId == null && seat.BotProfileId == null))
        {
            return Conflict("All eight seats need a human or a bot before starting.");
        }

        if (this.rooms.Values.Count(room =>
                (room.Game != null && !room.Game.IsFinished)
                || room.LifecycleVersion == TeamMatchLobbyLifecycleVersion.V2
                    && room.LifecycleState == TeamMatchLobbyLifecycleState.Starting)
            >= this.maximumActiveMatches)
        {
            return Conflict("The server's active Team Match capacity is full. Try again after a match completes.");
        }

        var game = this.createGame(match.ScheduledDeals, match.BarometerEnabled);
        var humanSeats = match.Seats
            .Where(seat => seat.UserId != null)
            .Select(seat => new TeamMatchHumanSeat(
                seat.Table, seat.Position, seat.UserId!))
            .ToArray();
        match.Actions = new TeamMatchSeatActionBoundary(
            game,
            humanSeats,
            this.publicEventCapacity);
        match.Game = game;
        this.ScheduleAssignedBots(match, 1);
        this.ScheduleAssignedBots(match, 2);
        return new TeamMatchLobbyResult(
            TeamMatchLobbyStatus.Success,
            View(match, callerUserId));
    }

    internal TeamMatchStartBeginResult BeginStart(string matchId, string callerUserId)
    {
        lock (this.gate)
        {
            var result = this.LookupHost(matchId, callerUserId);
            if (result.Status != TeamMatchLobbyStatus.Success)
            {
                return new TeamMatchStartBeginResult(result.Status, Error: result.Error);
            }

            var match = this.rooms[matchId];
            if (match.StartUnresolved && match.StartAttemptId is not null)
            {
                if (match.StartExecutionId is not null)
                {
                    return new TeamMatchStartBeginResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "A Team Match start recovery is already in progress.");
                }

                var executionId = Guid.NewGuid();
                match.StartExecutionId = executionId;
                return new TeamMatchStartBeginResult(
                    TeamMatchLobbyStatus.Success,
                    ExistingStartLease(
                        match,
                        match.StartAttemptId.Value,
                        executionId,
                        isRecovery: true));
            }

            if (match.LifecycleVersion == TeamMatchLobbyLifecycleVersion.Legacy)
            {
                return new TeamMatchStartBeginResult(
                    TeamMatchLobbyStatus.Conflict,
                    Error: "Legacy Team Match lobbies must use the legacy start path.");
            }

            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return new TeamMatchStartBeginResult(
                    TeamMatchLobbyStatus.Conflict,
                    Error: lifecycleError);
            }

            if (match.Seats.Any(seat => seat.UserId == null && seat.BotProfileId == null))
            {
                return new TeamMatchStartBeginResult(
                    TeamMatchLobbyStatus.Conflict,
                    Error: "All eight seats need a human or a bot before starting.");
            }

            if (this.rooms.Values.Count(room =>
                    (room.Game != null && !room.Game.IsFinished)
                    || room.LifecycleVersion == TeamMatchLobbyLifecycleVersion.V2
                        && room.LifecycleState == TeamMatchLobbyLifecycleState.Starting)
                >= this.maximumActiveMatches)
            {
                return new TeamMatchStartBeginResult(
                    TeamMatchLobbyStatus.Conflict,
                    Error: "The server's active Team Match capacity is full. Try again after a match completes.");
            }

            var attempt = new TeamMatchStartLease(
                match.Id,
                callerUserId,
                Guid.NewGuid(),
                match.ScheduledDeals,
                match.BarometerEnabled,
                match.Seats
                .Where(seat => seat.UserId != null)
                .Select(seat => new TeamMatchHumanSeat(
                    seat.Table, seat.Position, seat.UserId!))
                .ToArray(),
                match.InvitationId,
                match.InvitationOwnerGeneration,
                match.WaitingDeadlineAt,
                Guid.NewGuid());
            match.StartAttemptId = attempt.AttemptId;
            match.StartExecutionId = attempt.ExecutionId;
            match.LifecycleState = TeamMatchLobbyLifecycleState.Starting;
            return new TeamMatchStartBeginResult(TeamMatchLobbyStatus.Success, attempt);
        }
    }

    internal bool CompleteStart(
        TeamMatchStartLease lease,
        TeamMatchCoreCoordinator game,
        TeamMatchSeatActionBoundary actions)
    {
        lock (this.gate)
        {
            var match = this.Find(lease.MatchId);
            if (match == null || !OwnsStartAttempt(match, lease))
            {
                return false;
            }

            match.Game = game;
            match.Actions = actions;
            match.StartAttemptId = null;
            match.StartExecutionId = null;
            match.StartUnresolved = false;
            match.PendingGame = null;
            match.PendingActions = null;
            match.LifecycleState = TeamMatchLobbyLifecycleState.Started;
            return true;
        }
    }

    internal bool RollbackStart(TeamMatchStartLease lease)
    {
        lock (this.gate)
        {
            var match = this.Find(lease.MatchId);
            if (match == null || !OwnsStartAttempt(match, lease))
            {
                return false;
            }

            match.Game = null;
            match.Actions = null;
            match.StartAttemptId = null;
            match.StartExecutionId = null;
            match.StartUnresolved = false;
            match.PendingGame = null;
            match.PendingActions = null;
            match.LifecycleState = TeamMatchLobbyLifecycleState.Waiting;
            match.BotAutomationPending[1] = false;
            match.BotAutomationPending[2] = false;
            this.ExpireWaiting(match);
            return true;
        }
    }

    internal TeamMatchStartCandidate? ConstructStart(TeamMatchStartLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var match = this.Find(lease.MatchId);
            if (match is null || !OwnsStartAttempt(match, lease))
            {
                return null;
            }

            if (match.PendingGame is not null
                && match.PendingActions is not null)
            {
                return new TeamMatchStartCandidate(
                    match.PendingGame,
                    match.PendingActions);
            }

            var game = this.createGame(
                lease.ScheduledDeals,
                lease.BarometerEnabled);
            ConfigureHumanSeats(game, lease.HumanSeats);
            var actions = new TeamMatchSeatActionBoundary(
                game,
                lease.HumanSeats,
                this.publicEventCapacity);
            match.PendingGame = game;
            match.PendingActions = actions;
            return new TeamMatchStartCandidate(game, actions);
        }
    }

    internal bool MarkStartUnresolved(TeamMatchStartLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var match = this.Find(lease.MatchId);
            if (match is null
                || match.StartAttemptId != lease.AttemptId
                || match.StartExecutionId != lease.ExecutionId
                || match.HostId != lease.HostUserId
                || match.PendingGame is null
                || match.PendingActions is null)
            {
                return false;
            }

            match.StartExecutionId = null;
            match.StartUnresolved = true;
            return true;
        }
    }

    internal TeamMatchStartRecoveryState? GetStartRecoveryStateForAudit(
        string matchId)
    {
        lock (this.gate)
        {
            var room = this.Find(matchId);
            return room is null
                ? null
                : new TeamMatchStartRecoveryState(
                    room.StartAttemptId,
                    room.StartExecutionId,
                    room.StartUnresolved,
                    room.LifecycleState,
                    room.PendingGame);
        }
    }

    internal TeamMatchInvitationRotationAttemptState?
        GetRotationStateForAudit(string matchId)
    {
        lock (this.gate)
        {
            return this.Find(matchId)?
                .InvitationRotationAttemptState;
        }
    }

    internal TeamMatchRotationRecoveryState?
        GetRotationRecoveryStateForAudit(string matchId)
    {
        lock (this.gate)
        {
            var room = this.Find(matchId);
            return room is null
                ? null
                : new TeamMatchRotationRecoveryState(
                    room.InvitationRotationAttemptId,
                    room.InvitationRotationExecutionId,
                    room.InvitationRotationCandidateId,
                    room.InvitationId,
                    room.InvitationRotationAttemptState);
        }
    }

    internal IReadOnlyList<string> ExpiringWaitingBatch(
        string? afterMatchId,
        int maximum)
    {
        lock (this.gate)
        {
            var now = this.timeProvider.GetUtcNow();
            return this.rooms.Values
                .Where(room =>
                    room.RegistryManaged
                    && room.LifecycleState == TeamMatchLobbyLifecycleState.Waiting
                    && room.StartAttemptId is null
                    && room.InvitationRotationAttemptId is null
                    && room.WaitingDeadlineAt <= now)
                .Select(room => room.Id)
                .Where(id => afterMatchId is null
                    || string.CompareOrdinal(id, afterMatchId) > 0)
                .OrderBy(id => id, StringComparer.Ordinal)
                .Take(maximum)
                .ToArray();
        }
    }

    internal IReadOnlyList<string> TerminalReleaseBatch(
        string? afterMatchId,
        int maximum)
    {
        lock (this.gate)
        {
            return this.rooms.Values
                .Where(room => room.TerminalRelease is not null)
                .Select(room => room.Id)
                .Where(id => afterMatchId is null
                    || string.CompareOrdinal(id, afterMatchId) > 0)
                .OrderBy(id => id, StringComparer.Ordinal)
                .Take(maximum)
                .ToArray();
        }
    }

    internal IReadOnlyList<string> CompletedTeamMatchBatch(
        string? afterMatchId,
        int maximum)
    {
        lock (this.gate)
        {
            foreach (var room in this.rooms.Values)
            {
                RefreshLifecycleCompletion(room);
            }

            return this.rooms.Values
                .Where(room =>
                    room.LifecycleState == TeamMatchLobbyLifecycleState.Completed
                    && room.TerminalRelease is not null)
                .Select(room => room.Id)
                .Where(id => afterMatchId is null
                    || string.CompareOrdinal(id, afterMatchId) > 0)
                .OrderBy(id => id, StringComparer.Ordinal)
                .Take(maximum)
                .ToArray();
        }
    }

    internal IReadOnlyList<string> UnresolvedStartBatch(
        string? afterMatchId,
        int maximum)
    {
        lock (this.gate)
        {
            return this.rooms.Values
                .Where(room =>
                    room.StartUnresolved
                    && room.StartAttemptId is not null
                    && room.StartExecutionId is null
                    && room.PendingGame is not null)
                .Select(room => room.Id)
                .Where(id => afterMatchId is null
                    || string.CompareOrdinal(id, afterMatchId) > 0)
                .OrderBy(id => id, StringComparer.Ordinal)
                .Take(maximum)
                .ToArray();
        }
    }

    internal IReadOnlyList<string> UnresolvedRotationBatch(
        string? afterMatchId,
        int maximum)
    {
        lock (this.gate)
        {
            return this.rooms.Values
                .Where(room =>
                    room.InvitationRotationAttemptState
                        == TeamMatchInvitationRotationAttemptState.Unresolved
                    && room.InvitationRotationExecutionId is null)
                .Select(room => room.Id)
                .Where(id => afterMatchId is null
                    || string.CompareOrdinal(id, afterMatchId) > 0)
                .OrderBy(id => id, StringComparer.Ordinal)
                .Take(maximum)
                .ToArray();
        }
    }

    internal TeamMatchStartBeginResult ClaimUnresolvedStart(
        string matchId)
    {
        lock (this.gate)
        {
            var room = this.Find(matchId);
            if (room is null
                || !room.StartUnresolved
                || room.StartAttemptId is null
                || room.StartExecutionId is not null
                || room.StartAttemptId is not { } attemptId)
            {
                return new TeamMatchStartBeginResult(
                    TeamMatchLobbyStatus.Conflict,
                    Error: "The Team Match start is not available for recovery.");
            }

            var executionId = Guid.NewGuid();
            room.StartExecutionId = executionId;
            return new TeamMatchStartBeginResult(
                TeamMatchLobbyStatus.Success,
                ExistingStartLease(
                    room,
                    attemptId,
                    executionId,
                    isRecovery: true));
        }
    }

    internal TeamMatchInvitationRotationResult ClaimUnresolvedRotation(
        string matchId)
    {
        lock (this.gate)
        {
            var room = this.Find(matchId);
            if (room is null
                || room.InvitationRotationAttemptState
                    != TeamMatchInvitationRotationAttemptState.Unresolved
                || room.InvitationRotationAttemptId is null
                || room.InvitationRotationExecutionId is not null)
            {
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Conflict,
                    Error: "The Team Match rotation is not available for recovery.");
            }

            var executionId = Guid.NewGuid();
            room.InvitationRotationExecutionId = executionId;
            room.InvitationRotationAttemptState =
                TeamMatchInvitationRotationAttemptState.RecoveryInProgress;
            return new TeamMatchInvitationRotationResult(
                TeamMatchInvitationRotationStatus.Success,
                Lease: new TeamMatchInvitationRotationLease(
                    room.Id,
                    room.HostId,
                    room.InvitationOwnerGeneration!,
                    room.InvitationId!.Value,
                    room.InvitationRotationAttemptId.Value,
                    executionId,
                    room.WaitingDeadlineAt,
                    room.InvitationRotationCandidateId));
        }
    }

    internal TeamMatchLobbyResult PublishStarted(
        TeamMatchStartLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            var match = this.Find(lease.MatchId);
            if (match is null
                || !OwnsStartAttempt(match, lease)
                || match.PendingGame is null
                || match.PendingActions is null)
            {
                return Conflict(
                    "The Team Match start attempt is no longer owned.");
            }

            var game = match.PendingGame;
            var actions = match.PendingActions;
            if (!this.CompleteStartUnlocked(
                    match,
                    lease,
                    game,
                    actions))
            {
                return Conflict(
                    "The Team Match start attempt is no longer owned.");
            }

            this.ScheduleAssignedBots(match, 1);
            this.ScheduleAssignedBots(match, 2);
            return new TeamMatchLobbyResult(
                TeamMatchLobbyStatus.Success,
                View(match, lease.HostUserId));
        }
    }

    private bool CompleteStartUnlocked(
        RoomState match,
        TeamMatchStartLease lease,
        TeamMatchCoreCoordinator game,
        TeamMatchSeatActionBoundary actions)
    {
        if (!OwnsStartAttempt(match, lease))
        {
            return false;
        }

        match.Game = game;
        match.Actions = actions;
        match.StartAttemptId = null;
        match.StartExecutionId = null;
        match.StartUnresolved = false;
        match.PendingGame = null;
        match.PendingActions = null;
        match.LifecycleState = TeamMatchLobbyLifecycleState.Started;
        return true;
    }

    /// <summary>Returns human seat IDs only to current authorized lobby members.</summary>
    internal IReadOnlyDictionary<(int Table, PlayerPosition Seat), string>? GetMemberOwnerIds(
        string matchId,
        string callerUserId)
    {
        lock (this.gate)
        {
            var match = this.Find(matchId);
            return match == null || !IsMember(match, callerUserId)
                ? null
                : match.Seats
                    .Where(seat => seat.UserId != null)
                    .ToDictionary(seat => (seat.Table, seat.Position), seat => seat.UserId!);
        }
    }

    internal TeamMatchCoreCoordinator? GetCoordinatorForAudit(string matchId)
    {
        lock (this.gate)
        {
            var match = this.Find(matchId);
            if (match != null)
            {
                RefreshLifecycleCompletion(match);
            }

            return match?.Game;
        }
    }

    internal TeamMatchLobbyLifecycleState? GetLifecycleStateForAudit(string matchId)
    {
        lock (this.gate)
        {
            var match = this.Find(matchId);
            if (match == null)
            {
                return null;
            }

            this.ExpireWaiting(match);
            RefreshLifecycleCompletion(match);
            return match.LifecycleState;
        }
    }

    internal TeamMatchLobbyLifecycleState?
        GetLifecycleStateSnapshotForAudit(string matchId)
    {
        lock (this.gate)
        {
            return this.Find(matchId)?.LifecycleState;
        }
    }

    internal int CountRegistryManagedRoomsForAudit()
    {
        lock (this.gate)
        {
            return this.rooms.Values.Count(room => room.RegistryManaged);
        }
    }

    internal int CountStagedCreationsForAudit()
    {
        lock (this.gate)
        {
            return this.stagedCreations.Count;
        }
    }

    internal TeamMatchLobbyResult CancelForLifecycle(string matchId, string callerUserId)
    {
        lock (this.gate)
        {
            var host = this.LookupHost(matchId, callerUserId);
            if (host.Status != TeamMatchLobbyStatus.Success)
            {
                return host;
            }

            var managed = this.Find(matchId);
            if (managed?.RegistryManaged == true)
            {
                return Conflict(
                    "Use the coordinated cancellation path for this Team Match.");
            }

            var match = this.rooms[matchId];
            if (match.LifecycleVersion == TeamMatchLobbyLifecycleVersion.Legacy)
            {
                return Conflict("Lifecycle cancellation is not available for legacy lobbies.");
            }

            var lifecycleError = this.PrestartMutationError(match);
            if (lifecycleError != null)
            {
                return Conflict(lifecycleError);
            }

            match.LifecycleState = TeamMatchLobbyLifecycleState.Cancelled;
            match.StartAttemptId = null;
            return new TeamMatchLobbyResult(
                TeamMatchLobbyStatus.Success,
                View(match, callerUserId));
        }
    }

    internal TeamMatchTerminalResult BeginTerminalTransition(
        string matchId,
        string? userId,
        TeamMatchLobbyLifecycleState terminal)
    {
        LobbyInvitationRules.EnsureValidTarget(
            LobbyInvitationMode.TeamMatch,
            matchId);
        lock (this.gate)
        {
            var room = this.Find(matchId);
            if (room is null)
            {
                return new TeamMatchTerminalResult(
                    TeamMatchTerminalStatus.NotFound);
            }

            if (terminal == TeamMatchLobbyLifecycleState.Cancelled
                && (string.IsNullOrWhiteSpace(userId)
                    || !string.Equals(
                        room.HostId,
                        userId,
                        StringComparison.Ordinal)))
            {
                return new TeamMatchTerminalResult(
                    TeamMatchTerminalStatus.Forbidden);
            }

            if (!room.RegistryManaged
                || room.InvitationId is null
                || room.InvitationOwnerGeneration is null)
            {
                return new TeamMatchTerminalResult(
                    TeamMatchTerminalStatus.Conflict,
                    Error: "The Team Match is not registry-managed V2.");
            }

            if (room.StartAttemptId is not null
                || room.InvitationRotationAttemptId is not null)
            {
                return new TeamMatchTerminalResult(
                    TeamMatchTerminalStatus.Conflict,
                    Error: "A coordinated transition is still in progress.");
            }

            if (room.LifecycleState is TeamMatchLobbyLifecycleState.Completed
                or TeamMatchLobbyLifecycleState.Cancelled
                or TeamMatchLobbyLifecycleState.Expired)
            {
                return room.LifecycleState == terminal
                    ? new TeamMatchTerminalResult(
                        TeamMatchTerminalStatus.Success,
                        ViewTerminal(room, userId),
                        room.TerminalRelease)
                    : new TeamMatchTerminalResult(
                        TeamMatchTerminalStatus.Conflict,
                        Error: $"The Team Match is already {room.LifecycleState.ToString().ToLowerInvariant()}.");
            }

            if (room.StartAttemptId is not null
                || room.InvitationRotationAttemptId is not null)
            {
                return new TeamMatchTerminalResult(
                    TeamMatchTerminalStatus.Conflict,
                    Error: "A coordinated transition is still in progress.");
            }

            if (terminal == TeamMatchLobbyLifecycleState.Cancelled)
            {
                if (room.LifecycleState
                    != TeamMatchLobbyLifecycleState.Waiting)
                {
                    return new TeamMatchTerminalResult(
                        TeamMatchTerminalStatus.Conflict,
                        Error: "Only a waiting match can be cancelled.");
                }
            }
            else if (terminal == TeamMatchLobbyLifecycleState.Expired)
            {
                if (room.LifecycleState
                    != TeamMatchLobbyLifecycleState.Waiting
                    || this.timeProvider.GetUtcNow()
                        < room.WaitingDeadlineAt)
                {
                    return new TeamMatchTerminalResult(
                        TeamMatchTerminalStatus.Conflict,
                        Error: "The waiting match has not expired.");
                }
            }
            else if (terminal == TeamMatchLobbyLifecycleState.Completed)
            {
                if (room.LifecycleState
                        != TeamMatchLobbyLifecycleState.Started
                    || room.Game?.IsFinished != true)
                {
                    return new TeamMatchTerminalResult(
                        TeamMatchTerminalStatus.Conflict,
                        Error: "The authoritative game is not completed.");
                }
            }
            else
            {
                throw new ArgumentOutOfRangeException(
                    nameof(terminal));
            }

            var releaseReason = terminal switch
            {
                TeamMatchLobbyLifecycleState.Completed =>
                    LobbyInvitationReleaseReason.Completed,
                TeamMatchLobbyLifecycleState.Cancelled =>
                    LobbyInvitationReleaseReason.Cancelled,
                TeamMatchLobbyLifecycleState.Expired =>
                    LobbyInvitationReleaseReason.Expired,
                _ => throw new InvalidOperationException(),
            };
            room.LifecycleState = terminal;
            room.PreStartInvitations.Clear();
            room.ReplacementInvitations.Clear();
            room.TerminalRelease = new TeamMatchTerminalRelease(
                room.Id,
                room.InvitationId.Value,
                room.InvitationOwnerGeneration,
                releaseReason);
            return new TeamMatchTerminalResult(
                TeamMatchTerminalStatus.Success,
                ViewTerminal(room, userId),
                room.TerminalRelease);
        }
    }

    internal TeamMatchTerminalResult GetTerminalRelease(
        string matchId)
    {
        lock (this.gate)
        {
            var room = this.Find(matchId);
            if (room?.TerminalRelease is null)
            {
                return new TeamMatchTerminalResult(
                    TeamMatchTerminalStatus.NotFound);
            }

            return new TeamMatchTerminalResult(
                TeamMatchTerminalStatus.Success,
                ViewTerminal(room, null),
                room.TerminalRelease);
        }
    }

    internal bool AcknowledgeTerminalRelease(
        TeamMatchTerminalRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        lock (this.gate)
        {
            var room = this.Find(release.MatchId);
            if (room?.TerminalRelease != release)
            {
                return false;
            }

            room.TerminalRelease = null;
            return true;
        }
    }

    internal void RestoreTerminalReleaseForAudit(
        TeamMatchTerminalRelease release)
    {
        lock (this.gate)
        {
            var room = this.Find(release.MatchId);
            if (room is not null
                && room.TerminalRelease is null)
            {
                room.TerminalRelease = release;
            }
        }
    }

    private static TeamMatchLobbyDto? ViewTerminal(
        RoomState room,
        string? userId)
    {
        if (userId is not null && IsMember(room, userId))
        {
            return View(room, userId);
        }

        return null;
    }

    private TeamMatchLobbyResult LookupHost(string matchId, string callerUserId)
    {
        var member = this.LookupMember(matchId, callerUserId);
        if (member.Status != TeamMatchLobbyStatus.Success)
        {
            return member;
        }

        return string.Equals(this.rooms[matchId].HostId, callerUserId, StringComparison.Ordinal)
            ? member
            : new TeamMatchLobbyResult(TeamMatchLobbyStatus.Forbidden);
    }

    private TeamMatchLobbyResult LookupMember(string matchId, string callerUserId)
    {
        var match = this.Find(matchId);
        if (match == null)
        {
            return new TeamMatchLobbyResult(TeamMatchLobbyStatus.NotFound);
        }

        return IsMember(match, callerUserId)
            ? new TeamMatchLobbyResult(TeamMatchLobbyStatus.Success, View(match, callerUserId))
            : new TeamMatchLobbyResult(TeamMatchLobbyStatus.Forbidden);
    }

    private RoomState? Find(string matchId) =>
        !string.IsNullOrWhiteSpace(matchId) && this.rooms.TryGetValue(matchId, out var match)
            ? match
            : null;

    private static bool IsMember(RoomState room, string userId) =>
        !string.IsNullOrWhiteSpace(userId)
        && room.Seats.Any(seat => string.Equals(seat.UserId, userId, StringComparison.Ordinal));

    private static SeatState? FindSeat(RoomState room, int table, PlayerPosition compass) =>
        room.Seats.FirstOrDefault(seat => seat.Table == table && seat.Position == compass);

    private static void ConsumeNamedPrestartInvitation(
        RoomState room,
        string userId)
    {
        var invitations = room.PreStartInvitations
            .Where(pair =>
                string.Equals(
                    pair.Value.UserId,
                    userId,
                    StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var invitation in invitations)
        {
            room.PreStartInvitations.Remove(invitation);
        }
    }

    private static TeamMatchLobbyDto View(RoomState room, string viewerId)
    {
        var yours = room.Seats.Single(seat => seat.UserId == viewerId);
        var seats = room.Seats.Select(seat =>
            new TeamMatchSeatDto(
                seat.Table,
                seat.Position,
                seat.Table == 1
                    ? (seat.Position is PlayerPosition.South or PlayerPosition.North ? 1 : 2)
                    : (seat.Position is PlayerPosition.South or PlayerPosition.North ? 2 : 1),
                seat.UserId != null || seat.BotProfileId != null,
                seat.UserId == room.HostId,
                seat.UserId == viewerId,
                seat.ReservedUserId != null,
                seat.ReservedUserId == viewerId,
                seat.BotProfileId)).ToArray();
        return new TeamMatchLobbyDto(
            room.Id,
            room.Name,
            room.Description,
            room.Team1Name,
            room.Team2Name,
            room.ScheduledDeals,
            room.BarometerEnabled,
            room.Game != null,
            new TeamMatchSeatAddress(yours.Table, yours.Position),
            seats);
    }

    private bool ValidateRegistryManagedAdmission(
        RoomState? room,
        LobbyInvitationRecord invitation,
        Func<bool>? revalidateInvitation,
        Guid? alternateInvitationId = null)
    {
        if (room is null
            || invitation.Mode != LobbyInvitationMode.TeamMatch
            || !string.Equals(
                invitation.TargetId,
                room.Id,
                StringComparison.Ordinal)
            || invitation.OwnerGeneration is null
            || !string.Equals(
                invitation.OwnerGeneration,
                room.InvitationOwnerGeneration,
                StringComparison.Ordinal)
            || !room.RegistryManaged
            || room.LifecycleVersion != TeamMatchLobbyLifecycleVersion.V2
            || room.LifecycleState != TeamMatchLobbyLifecycleState.Waiting
            || room.Game != null
            || (room.InvitationId != invitation.InvitationId
                && alternateInvitationId != invitation.InvitationId)
            || room.WaitingDeadlineAt != invitation.AdmissionExpiresAt
            || invitation.ReservationExpiresAt is not null)
        {
            return false;
        }

        // This clock read is deliberately after the Team Match monitor is acquired.
        var now = this.timeProvider.GetUtcNow();
        return now < room.WaitingDeadlineAt
            && invitation.IsAdmissionOpen(now)
            && (revalidateInvitation?.Invoke() ?? true);
    }

    private static TeamMatchSeatPreview BuildSeatPreview(
        RoomState room,
        string userId)
    {
        var occupied = room.Seats.FirstOrDefault(seat =>
            string.Equals(seat.UserId, userId, StringComparison.Ordinal));
        if (occupied is not null)
        {
            return new TeamMatchSeatPreview(
                room.Id,
                Array.Empty<TeamMatchSeatAddress>(),
                null,
                new TeamMatchSeatAddress(occupied.Table, occupied.Position));
        }

        var reservation = room.Seats.FirstOrDefault(seat =>
            string.Equals(
                seat.ReservedUserId,
                userId,
                StringComparison.Ordinal));
        var selectable = reservation is not null
            ? IsEmpty(reservation)
                ? new[]
                {
                    new TeamMatchSeatAddress(
                        reservation.Table,
                        reservation.Position),
                }
                : Array.Empty<TeamMatchSeatAddress>()
            : room.Seats
                .Where(IsEmpty)
                .Where(seat => seat.ReservedUserId is null)
                .Select(seat =>
                    new TeamMatchSeatAddress(seat.Table, seat.Position))
                .ToArray();
        return new TeamMatchSeatPreview(
            room.Id,
            selectable,
            reservation is null
                ? null
                : new TeamMatchSeatAddress(
                    reservation.Table,
                    reservation.Position),
            null);
    }

    private static bool IsEmpty(SeatState seat) =>
        seat.UserId is null && seat.BotProfileId is null;

    private string? PrestartMutationError(RoomState room)
    {
        if (room.LifecycleVersion == TeamMatchLobbyLifecycleVersion.Legacy)
        {
            return null;
        }

        this.ExpireWaiting(room);
        if (room.InvitationRotationAttemptId is not null)
        {
            return "The Team Match invitation is being regenerated.";
        }

        return room.LifecycleState == TeamMatchLobbyLifecycleState.Waiting
            ? null
            : room.LifecycleState switch
            {
                TeamMatchLobbyLifecycleState.Starting =>
                    "A start is already in progress for this lobby.",
                TeamMatchLobbyLifecycleState.Expired =>
                    "This lobby's waiting period has expired.",
                TeamMatchLobbyLifecycleState.Cancelled =>
                    "This lobby has been cancelled.",
                _ => "The lobby has already started.",
            };
    }

    private bool ExpireWaiting(RoomState room)
    {
        if (room.LifecycleVersion != TeamMatchLobbyLifecycleVersion.V2
            || room.LifecycleState != TeamMatchLobbyLifecycleState.Waiting
            || this.timeProvider.GetUtcNow() < room.WaitingDeadlineAt)
        {
            return false;
        }

        if (room.RegistryManaged
            && (room.InvitationRotationAttemptId is not null
                || room.StartAttemptId is not null
                || room.InvitationRotationCandidateId is not null
                || room.StartUnresolved))
        {
            return false;
        }

        room.LifecycleState = TeamMatchLobbyLifecycleState.Expired;
        if (room.RegistryManaged
            && room.InvitationId is { } invitationId
            && room.InvitationOwnerGeneration is { } ownerGeneration)
        {
            room.PreStartInvitations.Clear();
            room.ReplacementInvitations.Clear();
            room.TerminalRelease ??= new TeamMatchTerminalRelease(
                room.Id,
                invitationId,
                ownerGeneration,
                LobbyInvitationReleaseReason.Expired);
        }

        return true;
    }

    private static void RefreshLifecycleCompletion(RoomState room)
    {
        if (room.LifecycleVersion == TeamMatchLobbyLifecycleVersion.V2
            && room.LifecycleState == TeamMatchLobbyLifecycleState.Started
            && room.Game?.IsFinished == true)
        {
            room.LifecycleState = TeamMatchLobbyLifecycleState.Completed;
            if (room.RegistryManaged
                && room.InvitationId is { } invitationId
                && room.InvitationOwnerGeneration is { } ownerGeneration)
            {
                room.PreStartInvitations.Clear();
                room.ReplacementInvitations.Clear();
                room.TerminalRelease ??= new TeamMatchTerminalRelease(
                    room.Id,
                    invitationId,
                    ownerGeneration,
                    LobbyInvitationReleaseReason.Completed);
            }
        }
    }

    private static bool OwnsStartAttempt(RoomState room, TeamMatchStartLease lease) =>
        room.LifecycleVersion == TeamMatchLobbyLifecycleVersion.V2
        && room.LifecycleState == TeamMatchLobbyLifecycleState.Starting
        && room.StartAttemptId == lease.AttemptId
        && room.StartExecutionId == lease.ExecutionId
        && string.Equals(room.HostId, lease.HostUserId, StringComparison.Ordinal);

    private static TeamMatchStartLease ExistingStartLease(
        RoomState room,
        Guid attemptId,
        Guid executionId,
        bool isRecovery) =>
        new(
            room.Id,
            room.HostId,
            attemptId,
            room.ScheduledDeals,
            room.BarometerEnabled,
            room.Seats
                .Where(seat => seat.UserId is not null)
                .Select(seat => new TeamMatchHumanSeat(
                    seat.Table,
                    seat.Position,
                    seat.UserId!))
                .ToArray(),
            room.InvitationId,
            room.InvitationOwnerGeneration,
            room.WaitingDeadlineAt,
            executionId,
            isRecovery);

    private static void ConfigureHumanSeats(
        TeamMatchCoreCoordinator game,
        IReadOnlyList<TeamMatchHumanSeat> humanSeats)
    {
        var tableOne = PlayerPosition.Unknown;
        var tableTwo = PlayerPosition.Unknown;
        foreach (var seat in humanSeats)
        {
            if (seat.Table == 1)
            {
                tableOne |= seat.Seat;
            }
            else
            {
                tableTwo |= seat.Seat;
            }
        }

        game.SetHumanSeats(1, tableOne);
        game.SetHumanSeats(2, tableTwo);
    }

    internal static bool IsValidSeat(int table, PlayerPosition compass) =>
        (table == 1 || table == 2)
        && compass is PlayerPosition.South or PlayerPosition.East or PlayerPosition.North or PlayerPosition.West;

    private static bool ValidSeat(int table, PlayerPosition compass) =>
        IsValidSeat(table, compass);

    private static bool ValidOptionalText(string? value, int maxLength) =>
        value == null || value.Length <= maxLength;

    private static string TextOrDefault(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string NewSecret(int count)
    {
        var data = RandomNumberGenerator.GetBytes(count);
        return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[] HashCode(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    private static bool CodeMatches(byte[] storedHash, string code) =>
        CryptographicOperations.FixedTimeEquals(storedHash, HashCode(code));

    private static TeamMatchLobbyResult Invalid(string error) =>
        new(TeamMatchLobbyStatus.Invalid, Error: error);

    private static TeamMatchLobbyResult Conflict(string error) =>
        new(TeamMatchLobbyStatus.Conflict, Error: error);

    private static string? ValidateCreate(
        string callerUserId,
        CreateTeamMatchRequest? request) =>
        string.IsNullOrWhiteSpace(callerUserId)
        || request == null || request.ScheduledDeals is < 4 or > 20
        || !ValidSeat(request.OrganizerTable, request.OrganizerSeat)
        || !ValidOptionalText(request.Name, 80)
        || !ValidOptionalText(request.Description, 300)
        || !ValidOptionalText(request.Team1Name, 40)
        || !ValidOptionalText(request.Team2Name, 40)
            ? "Invalid match configuration (4–20 deals, valid initial seat and bounded names)."
            : null;

    private static RoomState CreateRoomState(
        string id,
        string hostUserId,
        TeamMatchCreationCandidate candidate,
        TeamMatchLobbyLifecycleVersion lifecycleVersion,
        bool registryManaged,
        Guid? invitationId)
    {
        var seats = (from table in new[] { 1, 2 }
                     from seat in CompassSeats
                     select new SeatState { Table = table, Position = seat }).ToArray();
        seats.Single(seat =>
            seat.Table == candidate.OrganizerTable
            && seat.Position == candidate.OrganizerSeat).UserId = hostUserId;
        return new RoomState
        {
            Id = id,
            LifecycleVersion = lifecycleVersion,
            CreatedAt = candidate.CreatedAt,
            WaitingDeadlineAt = candidate.WaitingDeadlineAt,
            LifecycleState = TeamMatchLobbyLifecycleState.Waiting,
            RegistryManaged = registryManaged,
            InvitationOwnerGeneration = registryManaged ? candidate.OwnerGeneration : null,
            InvitationId = invitationId,
            CreationAttemptId = registryManaged ? candidate.AttemptId : null,
            HostId = hostUserId,
            Name = candidate.Name,
            Description = candidate.Description,
            Team1Name = candidate.Team1Name,
            Team2Name = candidate.Team2Name,
            ScheduledDeals = candidate.ScheduledDeals,
            BarometerEnabled = candidate.BarometerEnabled,
            InviteCodeHash = Array.Empty<byte>(),
            Seats = seats,
        };
    }
}

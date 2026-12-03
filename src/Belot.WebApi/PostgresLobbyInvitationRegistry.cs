namespace Belot.WebApi;

using System.Data;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

using Belot.Engine.Players;

using Microsoft.Extensions.Logging;

using Npgsql;
using NpgsqlTypes;

/// <summary>PostgreSQL-backed invitation registry; all lifecycle writes serialize on one transaction-scoped lock.</summary>
internal sealed class PostgresLobbyInvitationRegistry : ILobbyInvitationRegistry, ICoordinatedMultiplayerStart, ICoordinatedMultiplayerClosure, ICoordinatedMultiplayerCompletion
{
    private const long AdvisoryLockKey = 0x4C495652;
    private const int MaximumPendingCompensations = 256;

    private readonly NpgsqlDataSource dataSource;
    private readonly LobbyInvitationSettings settings;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly ILobbyInvitationRandom random;
    private readonly Func<NpgsqlTransaction, CancellationToken, Task>? commit;
    private readonly Func<TeamMatchCompensationIdentity, CancellationToken, Task>? beforeCompensate;
    private readonly Func<NpgsqlTransaction, CancellationToken, Task>? afterTransactionDispose;
    private readonly Func<LobbyInvitationIssueResult, CancellationToken, Task>? afterTeamMatchRotationCommit;
    private readonly Func<TeamMatchInvitationRotationLease, CancellationToken, Task>? beforeTeamMatchRotationReconcile;
    private readonly Func<TeamMatchInvitationRotationLease, CancellationToken, Task>? beforeTeamMatchRotationOperation;
    private readonly Func<TeamMatchStartLease, CancellationToken, Task>? beforeTeamMatchStartReconcile;
    private readonly Func<TeamMatchTerminalRelease, CancellationToken, Task>? beforeTerminalReleaseReconcile;
    private readonly ILogger<PostgresLobbyInvitationRegistry>? logger;
    private readonly object compensationGate = new();
    private readonly Dictionary<Guid, TeamMatchCompensationEntry> pendingCompensations = new();

    public PostgresLobbyInvitationRegistry(
        NpgsqlDataSource dataSource,
        LobbyInvitationSettings settings,
        Func<DateTimeOffset> utcNow,
        ILobbyInvitationRandom random,
        Func<NpgsqlTransaction, CancellationToken, Task>? commit = null,
        Func<TeamMatchCompensationIdentity, CancellationToken, Task>? beforeCompensate = null,
        Func<NpgsqlTransaction, CancellationToken, Task>? afterTransactionDispose = null,
        Func<LobbyInvitationIssueResult, CancellationToken, Task>? afterTeamMatchRotationCommit = null,
        Func<TeamMatchInvitationRotationLease, CancellationToken, Task>? beforeTeamMatchRotationReconcile = null,
        Func<TeamMatchInvitationRotationLease, CancellationToken, Task>? beforeTeamMatchRotationOperation = null,
        Func<TeamMatchStartLease, CancellationToken, Task>? beforeTeamMatchStartReconcile = null,
        Func<TeamMatchTerminalRelease, CancellationToken, Task>? beforeTerminalReleaseReconcile = null,
        ILogger<PostgresLobbyInvitationRegistry>? logger = null)
    {
        this.dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        this.random = random ?? throw new ArgumentNullException(nameof(random));
        this.commit = commit;
        this.beforeCompensate = beforeCompensate;
        this.afterTransactionDispose = afterTransactionDispose;
        this.afterTeamMatchRotationCommit = afterTeamMatchRotationCommit;
        this.beforeTeamMatchRotationReconcile = beforeTeamMatchRotationReconcile;
        this.beforeTeamMatchRotationOperation = beforeTeamMatchRotationOperation;
        this.beforeTeamMatchStartReconcile = beforeTeamMatchStartReconcile;
        this.beforeTerminalReleaseReconcile = beforeTerminalReleaseReconcile;
        this.logger = logger;
    }

    public Task<LobbyInvitationIssueResult> IssueAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.IssueCoreAsync(request, cancellationToken));

    private async Task<LobbyInvitationIssueResult> IssueCoreAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default)
    {
        LobbyInvitationRules.EnsureValidRequest(request);
        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var result = await this.IssueInTransactionAsync(session.Connection, session.Transaction, request, this.GetCurrentTime(), cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<LobbyInvitationIssueResult> IssueInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LobbyInvitationRequest request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await ExpireDueAsync(connection, transaction, now, cancellationToken);

        var active = await this.FindActiveAsync(
            connection,
            transaction,
            request.Mode,
            request.TargetId,
            now,
            cancellationToken);
        if (active is not null)
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AlreadyActive, active);
        }

        var codeRows = await ReadRelevantCodeRowsAsync(
            connection,
            transaction,
            now,
            this.settings.CodeReuseQuarantine,
            cancellationToken);
        if (!this.HasCompleteKeyRing(codeRows))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.KeyRingIncomplete);
        }

        var result = await this.TryIssueAsync(
            connection,
            transaction,
            request,
            now,
            codeRows,
            cancellationToken);
        return result;
    }

    public Task<LobbyInvitationIssueResult> RotateAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.RotateCoreAsync(request, cancellationToken));

    private async Task<LobbyInvitationIssueResult> RotateCoreAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default)
    {
        LobbyInvitationRules.EnsureValidRequest(request);
        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var result = await this.RotateInTransactionAsync(session.Connection, session.Transaction, request, this.GetCurrentTime(), cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<LobbyInvitationIssueResult> RotateInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LobbyInvitationRequest request, DateTimeOffset now, CancellationToken cancellationToken,
        DateTimeOffset? admissionDeadline = null,
        TeamMatchInvitationRotationLease? exactTeamMatch = null)
    {
        await ExpireDueAsync(connection, transaction, now, cancellationToken);

        var existing = await this.FindActiveAsync(
            connection,
            transaction,
            request.Mode,
            request.TargetId,
            now,
            cancellationToken);
        if (existing is null)
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.NotFound);
        }

        if (!existing.IsAdmissionOpen(now))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AdmissionClosed, existing);
        }

        if (exactTeamMatch is not null
            && (existing.InvitationId != exactTeamMatch.InvitationId
                || existing.Mode != LobbyInvitationMode.TeamMatch
                || !string.Equals(
                    existing.TargetId,
                    exactTeamMatch.MatchId,
                    StringComparison.Ordinal)
                || !string.Equals(
                    existing.OwnerGeneration,
                    exactTeamMatch.OwnerGeneration,
                    StringComparison.Ordinal)
                || existing.AdmissionExpiresAt != exactTeamMatch.WaitingDeadlineAt))
        {
            return LobbyInvitationIssueResult.Failure(
                LobbyInvitationIssueStatus.AdmissionClosed,
                existing);
        }

        var codeRows = await ReadRelevantCodeRowsAsync(
            connection,
            transaction,
            now,
            this.settings.CodeReuseQuarantine,
            cancellationToken);
        if (!this.HasCompleteKeyRing(codeRows))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.KeyRingIncomplete, existing);
        }

        var candidate = await this.TryCreateCandidateAsync(
            connection,
            transaction,
            codeRows,
            existing.InvitationId,
            existing.CodeKeyId,
            cancellationToken);
        if (candidate is null)
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.Exhausted, existing);
        }

        if (admissionDeadline is { } deadline)
        {
            now = this.GetCurrentTime();
            if (now >= deadline || !existing.IsAdmissionOpen(now))
            {
                return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AdmissionClosed, existing);
            }

            request = request with { Lifetimes = new LobbyInvitationLifetimes(deadline - now, null) };
        }

        await ReleaseAsync(
            connection,
            transaction,
            existing.InvitationId,
            now,
            LobbyInvitationReleaseReason.Rotated,
            cancellationToken);
        var issued = await InsertAsync(
            connection,
            transaction,
            request,
            candidate,
            now,
            request.Lifetimes ?? this.settings.DefaultLifetimes,
            cancellationToken);
        if (admissionDeadline is { } finalDeadline)
        {
            var completedAt = this.GetCurrentTime();
            if (completedAt >= finalDeadline || !existing.IsAdmissionOpen(completedAt))
            {
                return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AdmissionClosed, existing);
            }

            await using var releaseTime = new NpgsqlCommand(
                "UPDATE public.lobby_invitations SET released_at = @released_at WHERE invitation_id = @invitation_id;",
                connection,
                transaction);
            releaseTime.Parameters.AddWithValue("released_at", NpgsqlDbType.TimestampTz, completedAt);
            releaseTime.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, existing.InvitationId);
            await releaseTime.ExecuteNonQueryAsync(cancellationToken);
        }

        return issued;
    }

    internal Task<PrestartInvitationResult> CreateMultiplayerAsync(
        string hostUserId, int maximumHumanPlayers, CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            MultiplayerPrestartRules.ValidateCreate(hostUserId, maximumHumanPlayers);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var now = this.GetCurrentTime();
            var room = await PostgresMultiplayerRoomRepository.CreatePrestartInTransactionAsync(
                session.Connection, session.Transaction, hostUserId, maximumHumanPlayers, now, cancellationToken);
            var issued = await this.IssueInTransactionAsync(
                session.Connection, session.Transaction, PrestartInvitationPolicy.Request(room, now), now, cancellationToken);
            if (!issued.IsIssued)
            {
                return PrestartInvitationPolicy.ResultFor(room, issued);
            }

            await session.Transaction.CommitAsync(cancellationToken);
            return PrestartInvitationPolicy.ResultFor(room, issued);
        });

    internal Task<LobbyInvitationIssueResult> IssueTeamMatchAsync(
        TeamMatchCreationCandidate candidate,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(candidate);
            LobbyInvitationRules.EnsureValidTarget(
                LobbyInvitationMode.TeamMatch,
                candidate.MatchId,
                candidate.OwnerGeneration);
            LockedSession? session = await this.OpenLockedSessionAsync(cancellationToken);
            LobbyInvitationIssueResult? issued = null;
            try
            {
                var now = this.GetCurrentTime();
                var request = TeamMatchInvitationPolicy.Request(candidate, now);
                if (request is null)
                {
                    await session.DisposeAsync();
                    session = null;
                    return LobbyInvitationIssueResult.Failure(
                        LobbyInvitationIssueStatus.AdmissionClosed);
                }

                issued = await this.IssueInTransactionAsync(
                    session.Connection,
                    session.Transaction,
                    request,
                    now,
                    cancellationToken);
                if (!issued.IsIssued)
                {
                    await session.DisposeAsync();
                    session = null;
                    return issued;
                }

                if (this.GetCurrentTime() >= candidate.WaitingDeadlineAt)
                {
                    await session.DisposeAsync();
                    session = null;
                    return LobbyInvitationIssueResult.Failure(
                        LobbyInvitationIssueStatus.AdmissionClosed);
                }

                var pending = CreateCompensationIdentity(
                    candidate,
                    issued.Invitation!.InvitationId);
                if (!this.RememberCompensation(pending))
                {
                    throw new LobbyInvitationStorageException(
                        "The Team Match compensation recovery capacity is full.");
                }

                try
                {
                    await (this.commit is null
                        ? session.Transaction.CommitAsync(cancellationToken)
                        : this.commit(session.Transaction, cancellationToken));
                }
                catch (Exception commitFailure)
                {
                    var identity = CreateCompensationIdentity(
                        candidate,
                        issued.Invitation!.InvitationId);
                    this.MarkCompensationFailed(identity);
                    Exception? disposalFailure = null;
                    try
                    {
                        await session.DisposeAsync();
                    }
                    catch (Exception failure)
                    {
                        disposalFailure = failure;
                    }

                    session = null;
                    try
                    {
                        await this.CompensateTeamMatchAsync(
                            candidate,
                            identity.InvitationId,
                            CancellationToken.None);
                    }
                    catch (Exception compensationFailure)
                    {
                        throw new LobbyInvitationStorageException(
                            "The Team Match invitation commit outcome could not be safely compensated.",
                            disposalFailure is null
                                ? compensationFailure
                                : new AggregateException(
                                    disposalFailure,
                                    compensationFailure));
                    }

                    ExceptionDispatchInfo.Capture(commitFailure).Throw();
                    throw new InvalidOperationException();
                }

                if (this.GetCurrentTime() >= candidate.WaitingDeadlineAt)
                {
                    var identity = CreateCompensationIdentity(
                        candidate,
                        issued.Invitation!.InvitationId);
                    this.MarkCompensationFailed(identity);
                    await session.DisposeAsync();
                    session = null;
                    await this.CompensateTeamMatchAsync(
                        candidate,
                        identity.InvitationId,
                        CancellationToken.None);
                    return LobbyInvitationIssueResult.Failure(
                        LobbyInvitationIssueStatus.AdmissionClosed);
                }

                await session.DisposeAsync();
                session = null;
                return issued;
            }
            catch
            {
                if (session is not null)
                {
                    if (issued?.IsIssued == true)
                    {
                        this.MarkCompensationFailed(
                            CreateCompensationIdentity(
                                candidate,
                                issued.Invitation!.InvitationId));
                    }

                    await session.DisposeAsync();
                }

                throw;
            }
        });

    internal Task<bool> CompensateTeamMatchAsync(
        TeamMatchCreationCandidate candidate,
        Guid invitationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return this.CompensateTeamMatchAsync(
            CreateCompensationIdentity(candidate, invitationId),
            cancellationToken);
    }

    internal bool FailTeamMatchPublication(
        TeamMatchCreationCandidate candidate,
        Guid invitationId)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return this.MarkCompensationFailed(
            CreateCompensationIdentity(candidate, invitationId));
    }

    internal TeamMatchLobbyDto PublishTeamMatch(
        TeamMatchCreationCandidate candidate,
        LobbyInvitationRecord invitation,
        TeamMatchLobbyService rooms)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(invitation);
        ArgumentNullException.ThrowIfNull(rooms);
        var identity = CreateCompensationIdentity(
            candidate,
            invitation.InvitationId);
        lock (this.compensationGate)
        {
            if (!this.pendingCompensations.TryGetValue(
                    identity.InvitationId,
                    out var pending)
                || pending.Identity != identity
                || pending.State != TeamMatchCompensationState.InFlight)
            {
                throw new InvalidOperationException(
                    "The Team Match invitation is not available for publication.");
            }

            var lobby = rooms.PublishRegistryManagedV2(
                candidate,
                invitation);
            this.pendingCompensations.Remove(identity.InvitationId);
            return lobby;
        }
    }

    internal async Task<TeamMatchCompensationRetryResult> RetryPendingTeamMatchCompensationsAsync(
        int maximum,
        CancellationToken cancellationToken = default)
    {
        if (maximum is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        TeamMatchCompensationEntry[] pending;
        lock (this.compensationGate)
        {
            pending = this.pendingCompensations.Values
                .Where(entry =>
                    entry.State == TeamMatchCompensationState.FailedRetryable)
                .Take(maximum)
                .ToArray();
        }

        var released = 0;
        var failures = new List<Exception>();
        foreach (var entry in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await this.CompensateTeamMatchAsync(
                    entry.Identity,
                    cancellationToken))
                {
                    released++;
                }
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        int remaining;
        lock (this.compensationGate)
        {
            remaining = this.pendingCompensations.Count;
        }

        if (failures.Count > 0)
        {
            throw new LobbyInvitationStorageException(
                "One or more Team Match compensation retries failed.",
                new AggregateException(failures));
        }

        return new TeamMatchCompensationRetryResult(
            pending.Length,
            released,
            remaining);
    }

    internal async Task<Guid?> RetryPendingTeamMatchCompensationsAfterAsync(
        Guid? afterInvitationId,
        int maximum,
        CancellationToken cancellationToken)
    {
        TeamMatchCompensationEntry[] candidates;
        lock (this.compensationGate)
        {
            candidates = this.pendingCompensations.Values
                .Where(entry =>
                    entry.State
                        == TeamMatchCompensationState.FailedRetryable
                    && (afterInvitationId is null
                        || entry.Identity.InvitationId
                            .CompareTo(afterInvitationId.Value) > 0))
                .OrderBy(entry => entry.Identity.InvitationId)
                .Take(maximum)
                .ToArray();
        }

        Guid? last = afterInvitationId;
        foreach (var entry in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            last = entry.Identity.InvitationId;
            try
            {
                await this.CompensateTeamMatchAsync(
                    entry.Identity,
                    cancellationToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException)
            {
                // One failed identity must not starve later candidates.
            }
        }

        if (candidates.Length < maximum
            && this.HasPendingCompensationBefore(
                afterInvitationId))
        {
            return null;
        }

        return last;
    }

    private bool HasPendingCompensationBefore(Guid? cursor)
    {
        lock (this.compensationGate)
        {
            return cursor is not null
                && this.pendingCompensations.Values.Any(entry =>
                    entry.State
                        == TeamMatchCompensationState.FailedRetryable
                    && entry.Identity.InvitationId <= cursor.Value);
        }
    }

    internal int PendingTeamMatchCompensationCountForAudit()
    {
        lock (this.compensationGate)
        {
            return this.pendingCompensations.Count;
        }
    }

    private async Task<bool> CompensateTeamMatchAsync(
        TeamMatchCompensationIdentity identity,
        CancellationToken cancellationToken)
    {
        if (!this.BeginCompensation(identity))
        {
            return false;
        }

        try
        {
            if (this.beforeCompensate is not null)
            {
                await this.beforeCompensate(identity, cancellationToken);
            }

            var released = await this.CompensateExactTeamMatchAsync(
                identity,
                cancellationToken);
            this.FinishCompensation(
                identity,
                remove: true,
                ownsPending: true);
            return released;
        }
        catch
        {
            this.FinishCompensation(
                identity,
                remove: false,
                ownsPending: true);
            throw;
        }
    }

    private Task<bool> CompensateExactTeamMatchAsync(
        TeamMatchCompensationIdentity identity,
        CancellationToken cancellationToken) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            LobbyInvitationRules.EnsureValidTarget(
                identity.Mode,
                identity.TargetId,
                identity.OwnerGeneration);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var now = this.GetCurrentTime();
            await using var command = new NpgsqlCommand(
                """
                UPDATE public.lobby_invitations
                SET released_at = @released_at, release_reason = @reason
                WHERE invitation_id = @invitation_id
                    AND mode = @mode
                    AND target_id = @target_id
                    AND owner_generation = @owner_generation
                    AND released_at IS NULL
                    AND (reservation_expires_at IS NULL OR reservation_expires_at > @now);
                """,
                session.Connection,
                session.Transaction);
            command.Parameters.AddWithValue("released_at", NpgsqlDbType.TimestampTz, now);
            command.Parameters.AddWithValue(
                "reason",
                NpgsqlDbType.Text,
                LobbyInvitationReleaseReason.Cancelled.ToString());
            command.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, identity.InvitationId);
            command.Parameters.AddWithValue("mode", NpgsqlDbType.Text, identity.Mode.ToString());
            command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, identity.TargetId);
            command.Parameters.AddWithValue("owner_generation", NpgsqlDbType.Text, identity.OwnerGeneration);
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
            var released = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
            await session.Transaction.CommitAsync(cancellationToken);
            return released;
        });

    private static TeamMatchCompensationIdentity CreateCompensationIdentity(
        TeamMatchCreationCandidate candidate,
        Guid invitationId) =>
        new(
            invitationId,
            LobbyInvitationMode.TeamMatch,
            candidate.MatchId,
            candidate.OwnerGeneration,
            candidate.AttemptId);

    private bool RememberCompensation(TeamMatchCompensationIdentity identity)
    {
        lock (this.compensationGate)
        {
            if (this.pendingCompensations.TryGetValue(
                identity.InvitationId,
                out var pending))
            {
                return pending.Identity == identity;
            }

            if (this.pendingCompensations.Count >= MaximumPendingCompensations)
            {
                return false;
            }

            this.pendingCompensations.Add(
                identity.InvitationId,
                new TeamMatchCompensationEntry(
                    identity,
                    TeamMatchCompensationState.InFlight));
            return true;
        }
    }

    private bool BeginCompensation(
        TeamMatchCompensationIdentity identity)
    {
        lock (this.compensationGate)
        {
            if (!this.pendingCompensations.TryGetValue(
                    identity.InvitationId,
                    out var pending)
                || pending.Identity != identity
                || pending.State != TeamMatchCompensationState.FailedRetryable)
            {
                return false;
            }

            this.pendingCompensations[identity.InvitationId] =
                pending with { State = TeamMatchCompensationState.Compensating };
            return true;
        }
    }

    private void FinishCompensation(
        TeamMatchCompensationIdentity identity,
        bool remove,
        bool ownsPending)
    {
        if (!ownsPending)
        {
            return;
        }

        lock (this.compensationGate)
        {
            if (remove
                && this.pendingCompensations.TryGetValue(
                    identity.InvitationId,
                    out var pending)
                && pending.Identity == identity
                && pending.State == TeamMatchCompensationState.Compensating)
            {
                this.pendingCompensations.Remove(identity.InvitationId);
            }
            else if (this.pendingCompensations.TryGetValue(
                    identity.InvitationId,
                    out var retryable)
                && retryable.Identity == identity
                && retryable.State == TeamMatchCompensationState.Compensating)
            {
                this.pendingCompensations[identity.InvitationId] =
                    retryable with
                    {
                        State = TeamMatchCompensationState.FailedRetryable,
                    };
            }
        }
    }

    private bool MarkCompensationFailed(
        TeamMatchCompensationIdentity identity)
    {
        lock (this.compensationGate)
        {
            if (!this.pendingCompensations.TryGetValue(
                    identity.InvitationId,
                    out var pending)
                || pending.Identity != identity
                || pending.State != TeamMatchCompensationState.InFlight)
            {
                return false;
            }

            this.pendingCompensations[identity.InvitationId] =
                pending with
                {
                    State = TeamMatchCompensationState.FailedRetryable,
                };
            return true;
        }
    }

    internal Task<PrestartInvitationResult> RotateMultiplayerAsync(
        string roomId, string userId, CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
            MultiplayerPrestartRules.ValidateUserId(userId);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var locked = await PostgresMultiplayerRoomRepository.LockPrestartAsync(session.Connection, session.Transaction, roomId, cancellationToken);
            if (locked.Status != PrestartRoomStatus.Success)
            {
                return new PrestartInvitationResult(locked.Status == PrestartRoomStatus.NotFound
                    ? PrestartInvitationStatus.NotFound : PrestartInvitationStatus.LobbyClosed);
            }

            var room = locked.Room!;
            if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
            {
                return new PrestartInvitationResult(PrestartInvitationStatus.NotHost);
            }

            var now = this.GetCurrentTime();
            if (now >= room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime)
            {
                return new PrestartInvitationResult(PrestartInvitationStatus.AdmissionClosed);
            }

            var issued = await this.RotateInTransactionAsync(
                session.Connection, session.Transaction, PrestartInvitationPolicy.Request(room, now), now, cancellationToken,
                room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime);
            if (issued.IsIssued)
            {
                if (this.GetCurrentTime() >= room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime)
                {
                    return new PrestartInvitationResult(PrestartInvitationStatus.AdmissionClosed);
                }

                await session.Transaction.CommitAsync(cancellationToken);
            }

            return PrestartInvitationPolicy.ResultFor(room, issued);
        });

    public Task<PrestartStartResult> BeginAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
            MultiplayerPrestartRules.ValidateUserId(userId);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var locked = await PostgresMultiplayerRoomRepository.LockPrestartAsync(session.Connection, session.Transaction, roomId, cancellationToken);
            if (locked.Status != PrestartRoomStatus.Success)
            {
                return new PrestartStartResult(locked.Status);
            }

            var room = locked.Room!;
            var begin = MultiplayerPrestartRules.Begin(room, userId);
            if (begin.Status != PrestartRoomStatus.Success)
            {
                return new PrestartStartResult(begin.Status);
            }

            var now = this.GetCurrentTime();
            var invitation = await this.FindActiveAsync(session.Connection, session.Transaction, LobbyInvitationMode.Multiplayer, roomId, now, cancellationToken);
            if (now >= room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime
                || invitation is null || !invitation.IsAdmissionOpen(now) || invitation.ReservationExpiresAt is not null
                || invitation.AdmissionExpiresAt != room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime)
            {
                return new PrestartStartResult(PrestartRoomStatus.InvitationUnavailable);
            }

            var lease = new PrestartStartLease(roomId, userId, Guid.NewGuid(), invitation.InvitationId);
            await PostgresMultiplayerRoomRepository.ApplyPrestartMutationAsync(
                session.Connection, session.Transaction, room, current => MultiplayerPrestartRules.Begin(current, userId), cancellationToken);
            await using var command = new NpgsqlCommand(
                "UPDATE multiplayer_rooms SET prestart_attempt_id = @attempt WHERE room_id = @room_id;",
                session.Connection, session.Transaction);
            command.Parameters.AddWithValue("attempt", NpgsqlDbType.Uuid, lease.AttemptId);
            command.Parameters.AddWithValue("room_id", roomId);
            await command.ExecuteNonQueryAsync(cancellationToken);
            if (this.GetCurrentTime() >= room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime)
            {
                return new PrestartStartResult(PrestartRoomStatus.InvitationUnavailable);
            }

            await session.Transaction.CommitAsync(cancellationToken);
            return new PrestartStartResult(PrestartRoomStatus.Success, begin.Room, lease);
        });

    public Task<PrestartRoomResult> CancelAsync(string roomId, string userId, CancellationToken cancellationToken) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
            MultiplayerPrestartRules.ValidateUserId(userId);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(
                "SELECT room_id FROM multiplayer_rooms WHERE room_id = @room_id AND room_version = 2 FOR UPDATE;",
                session.Connection, session.Transaction))
            {
                command.Parameters.AddWithValue("room_id", roomId);
                if (await command.ExecuteScalarAsync(cancellationToken) is null)
                {
                    return new PrestartRoomResult(PrestartRoomStatus.NotFound);
                }
            }

            var room = await PostgresMultiplayerRoomRepository.ReadPrestartAsync(session.Connection, session.Transaction, roomId, cancellationToken)
                ?? throw new InvalidOperationException("The prestart room could not be read.");
            if (!string.Equals(room.HostUserId, userId, StringComparison.Ordinal))
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotHost);
            }

            if (room.Status == MultiplayerRoomStatus.Cancelled)
            {
                return new PrestartRoomResult(PrestartRoomStatus.Success, room);
            }

            if (room.Status != MultiplayerRoomStatus.WaitingForPlayers)
            {
                return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
            }

            await CloseWaitingRoomAsync(session.Connection, session.Transaction, roomId, this.GetCurrentTime(),
                MultiplayerRoomStatus.Cancelled, LobbyInvitationReleaseReason.Cancelled, cancellationToken);
            await session.Transaction.CommitAsync(cancellationToken);
            return new PrestartRoomResult(PrestartRoomStatus.Success, room with { Status = MultiplayerRoomStatus.Cancelled });
        });

    public Task<int> ExpireAsync(int maximumRooms, CancellationToken cancellationToken) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            PrestartClosurePolicy.ValidateBatchSize(maximumRooms);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var candidates = new List<string>();
            await using (var command = new NpgsqlCommand(
                """
                SELECT room_id FROM multiplayer_rooms
                WHERE room_version = 2 AND status = 'WaitingForPlayers' AND created_at <= @cutoff
                ORDER BY created_at, room_id LIMIT @maximum FOR UPDATE;
                """, session.Connection, session.Transaction))
            {
                command.Parameters.AddWithValue("cutoff", NpgsqlDbType.TimestampTz, this.GetCurrentTime() - PrestartInvitationPolicy.AdmissionLifetime);
                command.Parameters.AddWithValue("maximum", maximumRooms);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    candidates.Add(reader.GetString(0));
                }
            }

            var count = 0;
            foreach (var roomId in candidates)
            {
                var room = await PostgresMultiplayerRoomRepository.ReadPrestartAsync(session.Connection, session.Transaction, roomId, cancellationToken)
                    ?? throw new InvalidOperationException("The prestart room could not be read.");
                var now = this.GetCurrentTime();
                if (room.Status != MultiplayerRoomStatus.WaitingForPlayers
                    || now < room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime)
                {
                    continue;
                }

                await CloseWaitingRoomAsync(session.Connection, session.Transaction, roomId, now,
                    MultiplayerRoomStatus.Expired, LobbyInvitationReleaseReason.Expired, cancellationToken);
                count++;
            }

            await session.Transaction.CommitAsync(cancellationToken);
            return count;
        });

    private static async Task CloseWaitingRoomAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string roomId, DateTimeOffset now,
        MultiplayerRoomStatus status, LobbyInvitationReleaseReason reason, CancellationToken cancellationToken)
    {
        await ReleaseTargetAsync(connection, transaction, LobbyInvitationMode.Multiplayer, roomId, now, reason, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE multiplayer_rooms SET status = @status WHERE room_id = @room_id AND room_version = 2 AND status = 'WaitingForPlayers';",
            connection, transaction);
        command.Parameters.AddWithValue("status", status.ToString());
        command.Parameters.AddWithValue("room_id", roomId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The locked waiting lobby could not be closed.");
        }
    }

    public Task<PrestartRoomStatus> CompleteAsync(ActiveMultiplayerGame game, CancellationToken cancellationToken) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(game);
            if (!game.RequiresCompletionRelease || !game.Match.IsFinished || game.Match.IsStopped)
            {
                return PrestartRoomStatus.LobbyClosed;
            }

            var roomId = game.GameId;
            LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(
                "SELECT status, completion_released_at FROM multiplayer_rooms WHERE room_id = @room_id AND room_version = 2 FOR UPDATE;",
                session.Connection, session.Transaction))
            {
                command.Parameters.AddWithValue("room_id", roomId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return PrestartRoomStatus.NotFound;
                }

                if (reader.GetString(0) != nameof(MultiplayerRoomStatus.Started))
                {
                    return PrestartRoomStatus.LobbyClosed;
                }

                if (!reader.IsDBNull(1))
                {
                    return PrestartRoomStatus.Success;
                }
            }

            var now = this.GetCurrentTime();
            await using (var release = new NpgsqlCommand(
                """
                UPDATE public.lobby_invitations SET released_at = @now, release_reason = 'Completed'
                WHERE mode = 'Multiplayer' AND target_id = @room_id AND released_at IS NULL
                    AND reservation_expires_at IS NULL AND admission_closed_at IS NOT NULL;
                """, session.Connection, session.Transaction))
            {
                release.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
                release.Parameters.AddWithValue("room_id", roomId);
                if (await release.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    return PrestartRoomStatus.InvitationUnavailable;
                }
            }

            await using (var marker = new NpgsqlCommand(
                "UPDATE multiplayer_rooms SET completion_released_at = @now WHERE room_id = @room_id;",
                session.Connection, session.Transaction))
            {
                marker.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
                marker.Parameters.AddWithValue("room_id", roomId);
                await marker.ExecuteNonQueryAsync(cancellationToken);
            }

            await session.Transaction.CommitAsync(cancellationToken);
            return PrestartRoomStatus.Success;
        });

    public Task<PrestartRoomResult> FinishAsync(PrestartStartLease lease, bool success, CancellationToken cancellationToken) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(lease);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(
                "SELECT host_user_id, status, prestart_attempt_id FROM multiplayer_rooms WHERE room_id = @room_id AND room_version = 2 FOR UPDATE;",
                session.Connection, session.Transaction))
            {
                command.Parameters.AddWithValue("room_id", lease.RoomId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return new PrestartRoomResult(PrestartRoomStatus.NotFound);
                }

                if (reader.GetString(0) != lease.HostUserId || reader.GetString(1) != nameof(MultiplayerRoomStatus.Starting)
                    || reader.IsDBNull(2) || reader.GetGuid(2) != lease.AttemptId)
                {
                    return new PrestartRoomResult(PrestartRoomStatus.LobbyClosed);
                }
            }

            if (success)
            {
                var now = this.GetCurrentTime();
                await using var close = new NpgsqlCommand(
                    """
                    UPDATE public.lobby_invitations SET admission_closed_at = @now
                    WHERE invitation_id = @invitation_id AND mode = 'Multiplayer' AND target_id = @room_id
                        AND released_at IS NULL AND reservation_expires_at IS NULL AND admission_closed_at IS NULL;
                    """, session.Connection, session.Transaction);
                close.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
                close.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, lease.InvitationId);
                close.Parameters.AddWithValue("room_id", lease.RoomId);
                if (await close.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    return new PrestartRoomResult(PrestartRoomStatus.InvitationUnavailable);
                }
            }

            await using (var update = new NpgsqlCommand(
                "UPDATE multiplayer_rooms SET status = @status, prestart_attempt_id = NULL WHERE room_id = @room_id;",
                session.Connection, session.Transaction))
            {
                update.Parameters.AddWithValue("status", success ? nameof(MultiplayerRoomStatus.Started) : nameof(MultiplayerRoomStatus.WaitingForPlayers));
                update.Parameters.AddWithValue("room_id", lease.RoomId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            var room = await PostgresMultiplayerRoomRepository.ReadPrestartAsync(session.Connection, session.Transaction, lease.RoomId, cancellationToken)
                ?? throw new InvalidOperationException("The prestart room could not be read.");
            await session.Transaction.CommitAsync(cancellationToken);
            return new PrestartRoomResult(PrestartRoomStatus.Success, room);
        });

    public Task<LobbyInvitationResolution> ResolveByLinkTokenAsync(
        string? linkToken,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.ResolveByLinkTokenCoreAsync(linkToken, cancellationToken));

    private async Task<LobbyInvitationResolution> ResolveByLinkTokenCoreAsync(
        string? linkToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LobbyInvitationCredentials.IsWellFormedLinkToken(linkToken))
        {
            return LobbyInvitationResolution.NotFound;
        }

        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var result = await this.ResolveInTransactionAsync(session.Connection, session.Transaction, linkToken, isCode: false, cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return result;
    }

    public Task<LobbyInvitationResolution> ResolveByCodeAsync(
        string? code,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.ResolveByCodeCoreAsync(code, cancellationToken));

    private async Task<LobbyInvitationResolution> ResolveByCodeCoreAsync(
        string? code,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LobbyInvitationCredentials.IsWellFormedCode(code))
        {
            return LobbyInvitationResolution.NotFound;
        }

        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var result = await this.ResolveInTransactionAsync(session.Connection, session.Transaction, code, isCode: true, cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return result;
    }

    // The caller must hold the invitation advisory lock on this transaction.
    internal async Task<LobbyInvitationResolution> ResolveInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string? credential,
        bool isCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (isCode ? !LobbyInvitationCredentials.IsWellFormedCode(credential) : !LobbyInvitationCredentials.IsWellFormedLinkToken(credential))
        {
            return LobbyInvitationResolution.NotFound;
        }

        var now = this.GetCurrentTime();
        if (!isCode)
        {
            var record = await FindByLinkVerifierAsync(
                connection, transaction, LobbyInvitationCredentials.ComputeLinkTokenVerifier(credential!), now, cancellationToken);
            return record is null
                ? LobbyInvitationResolution.NotFound
                : record.IsAdmissionOpen(now)
                    ? new LobbyInvitationResolution(LobbyInvitationResolveStatus.Resolved, record)
                    : new LobbyInvitationResolution(LobbyInvitationResolveStatus.AdmissionClosed, record);
        }

        var relevantRows = await ReadRelevantCodeRowsAsync(
            connection,
            transaction,
            now,
            this.settings.CodeReuseQuarantine,
            cancellationToken);
        if (!this.HasCompleteKeyRing(relevantRows))
        {
            return LobbyInvitationResolution.NotFound;
        }

        LobbyInvitationRecord? found = null;
        foreach (var row in relevantRows)
        {
            if (!row.Record.IsReserved(now))
            {
                continue;
            }

            var verifier = this.settings.KeyRing.TryComputeCodeVerifier(row.Record.CodeKeyId, credential!);
            if (verifier is null || !LobbyInvitationCredentials.VerifiersEqual(verifier, row.CodeVerifier))
            {
                continue;
            }

            if (found is not null)
            {
                return LobbyInvitationResolution.NotFound;
            }

            found = row.Record;
        }

        return found is null
            ? LobbyInvitationResolution.NotFound
            : found.IsAdmissionOpen(now)
                ? new LobbyInvitationResolution(LobbyInvitationResolveStatus.Resolved, found)
                : new LobbyInvitationResolution(LobbyInvitationResolveStatus.AdmissionClosed, found);
    }

    /// <summary>Redeems a credential for a user whose identity has already been authenticated by trusted server code.</summary>
    internal Task<PrestartRoomResult> RedeemMultiplayerAsync(
        string userId,
        string? credential,
        bool isCode,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            MultiplayerPrestartRules.ValidateUserId(userId);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var resolution = await this.ResolveInTransactionAsync(session.Connection, session.Transaction, credential, isCode, cancellationToken);
            if (resolution.Status != LobbyInvitationResolveStatus.Resolved || resolution.Invitation?.Mode != LobbyInvitationMode.Multiplayer)
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotFound);
            }

            var room = await PostgresMultiplayerRoomRepository.LockPrestartAsync(
                session.Connection, session.Transaction, resolution.Invitation.TargetId, cancellationToken);
            if (room.Status != PrestartRoomStatus.Success)
            {
                return room;
            }

            // The room lock may have waited beyond the admission deadline.
            var current = await this.ResolveInTransactionAsync(session.Connection, session.Transaction, credential, isCode, cancellationToken);
            if (current.Status != LobbyInvitationResolveStatus.Resolved
                || current.Invitation?.InvitationId != resolution.Invitation.InvitationId
                || current.Invitation.Mode != LobbyInvitationMode.Multiplayer)
            {
                return new PrestartRoomResult(PrestartRoomStatus.NotFound);
            }

            var result = await PostgresMultiplayerRoomRepository.AdmitInTransactionAsync(
                session.Connection, session.Transaction, room.Room!, userId, cancellationToken);
            await session.Transaction.CommitAsync(cancellationToken);
            return result;
        });

    internal Task<TeamMatchInvitationAdmissionResult> PreviewTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string userId,
        string? credential,
        bool isCode,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(rooms);
            MultiplayerPrestartRules.ValidateUserId(userId);
            await using var session = await this.OpenLockedSessionAsync(cancellationToken);
            var resolution = await this.ResolveInTransactionAsync(
                session.Connection,
                session.Transaction,
                credential,
                isCode,
                cancellationToken);
            if (resolution.Status != LobbyInvitationResolveStatus.Resolved
                || resolution.Invitation?.Mode != LobbyInvitationMode.TeamMatch)
            {
                return new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.NotFound);
            }

            // The read-only transaction retains the registry advisory lock until
            // this synchronous room operation releases the Team Match monitor.
            return rooms.PreviewRegistryManagedV2(
                resolution.Invitation,
                userId);
        });

    internal Task<TeamMatchInvitationAdmissionResult> AdmitTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string userId,
        string? credential,
        bool isCode,
        int table,
        PlayerPosition seat,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(rooms);
            MultiplayerPrestartRules.ValidateUserId(userId);
            if (!TeamMatchLobbyService.IsValidSeat(table, seat))
            {
                return new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.Invalid,
                    Error: "Choose a valid table and compass seat.");
            }

            var session = await this.OpenLockedSessionAsync(cancellationToken);
            TeamMatchInvitationAdmissionResult? admission = null;
            Exception? operationFailure = null;
            try
            {
                var resolution = await this.ResolveInTransactionAsync(
                    session.Connection,
                    session.Transaction,
                    credential,
                    isCode,
                    cancellationToken);
                if (resolution.Status != LobbyInvitationResolveStatus.Resolved
                    || resolution.Invitation?.Mode != LobbyInvitationMode.TeamMatch)
                {
                    admission = new TeamMatchInvitationAdmissionResult(
                        TeamMatchInvitationAdmissionStatus.NotFound);
                    return admission;
                }

                // No registry row is mutated. The local Team Match monitor is
                // the commit point for ordinary admission.
                admission = rooms.AdmitRegistryManagedV2(
                    resolution.Invitation,
                    userId,
                    table,
                    seat);
                return admission;
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                throw;
            }
            finally
            {
                try
                {
                    await session.DisposeAsync();
                }
                catch (LobbyInvitationStorageException)
                    when (operationFailure is null
                        && admission?.Status
                            == TeamMatchInvitationAdmissionStatus.Success)
                {
                    // The seat assignment is already committed and cannot be
                    // repeated or undone. Cleanup has disposed both resources
                    // and emitted only a sanitized diagnostic.
                }
                catch (LobbyInvitationStorageException)
                    when (operationFailure is not null)
                {
                    // Preserve the original failure that occurred before a
                    // local admission decision.
                }
            }
        });

    internal Task<TeamMatchInvitationRotationResult> RotateTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(rooms);
            LobbyInvitationRules.EnsureValidTarget(
                LobbyInvitationMode.TeamMatch,
                matchId);
            MultiplayerPrestartRules.ValidateUserId(userId);
            if (rooms.PreflightRegistryManagedV2Rotation(
                    matchId,
                    userId) is { } preflight)
            {
                return preflight;
            }

            var session = await this.OpenLockedSessionAsync(cancellationToken);
            TeamMatchInvitationRotationLease? lease = null;
            LobbyInvitationIssueResult? issued = null;
            var completed = false;
            var retainedAmbiguity = false;
            Exception? operationFailure = null;
            try
            {
                var begin = rooms.BeginRegistryManagedV2Rotation(
                    matchId,
                    userId);
                if (begin.Status != TeamMatchInvitationRotationStatus.Success)
                {
                    return begin;
                }

                lease = begin.Lease!;
                if (lease.CandidateInvitationId is { } candidateId)
                {
                    retainedAmbiguity = true;
                    if (this.beforeTeamMatchRotationReconcile is not null)
                    {
                        await this.beforeTeamMatchRotationReconcile(
                            lease,
                            cancellationToken);
                    }

                    var active = await this.FindExactActiveTeamMatchAsync(
                        lease,
                        session.Connection,
                        session.Transaction,
                        cancellationToken);
                    if (MatchesTeamMatchRotation(
                            active,
                            lease,
                            candidateId))
                    {
                        if (!rooms.CompleteRegistryManagedV2Rotation(
                                lease,
                                candidateId))
                        {
                            throw new LobbyInvitationStorageException(
                                "The Team Match rotation recovery could not be published locally.");
                        }
                    }
                    else if (MatchesTeamMatchRotation(
                            active,
                            lease,
                            lease.InvitationId))
                    {
                        rooms.RollbackRegistryManagedV2Rotation(lease);
                    }
                    else
                    {
                        retainedAmbiguity = true;
                        throw new LobbyInvitationStorageException(
                            "The Team Match rotation outcome could not be reconciled.");
                    }

                    begin = rooms.BeginRegistryManagedV2Rotation(
                        matchId,
                        userId);
                    if (begin.Status != TeamMatchInvitationRotationStatus.Success)
                    {
                        return begin;
                    }

                    lease = begin.Lease!;
                    retainedAmbiguity = false;
                }

                var now = this.GetCurrentTime();
                if (this.beforeTeamMatchRotationOperation is not null)
                {
                    await this.beforeTeamMatchRotationOperation(
                        lease,
                        cancellationToken);
                }

                var request = TeamMatchInvitationPolicy.RotationRequest(
                    lease,
                    now);
                if (request is null)
                {
                    rooms.RollbackRegistryManagedV2Rotation(lease);
                    return new TeamMatchInvitationRotationResult(
                        TeamMatchInvitationRotationStatus.Conflict,
                        Error: "The Team Match invitation admission deadline has elapsed.");
                }

                issued = await this.RotateInTransactionAsync(
                    session.Connection,
                    session.Transaction,
                    request,
                    now,
                    cancellationToken,
                    lease.WaitingDeadlineAt,
                    lease);
                if (!issued.IsIssued)
                {
                    rooms.RollbackRegistryManagedV2Rotation(lease);
                    return new TeamMatchInvitationRotationResult(
                        issued.Status == LobbyInvitationIssueStatus.Exhausted
                            ? TeamMatchInvitationRotationStatus.AllocationFailed
                            : TeamMatchInvitationRotationStatus.Conflict,
                        issued);
                }

                if (this.GetCurrentTime() >= lease.WaitingDeadlineAt)
                {
                    rooms.RollbackRegistryManagedV2Rotation(lease);
                    return new TeamMatchInvitationRotationResult(
                        TeamMatchInvitationRotationStatus.Conflict,
                        Error: "The Team Match invitation admission deadline has elapsed.");
                }

                if (!rooms.PublishRegistryManagedV2RotationCandidate(
                        lease,
                        issued.Invitation!.InvitationId))
                {
                    throw new LobbyInvitationStorageException(
                        "The Team Match rotation candidate could not be published locally.");
                }

                try
                {
                    await (this.commit is null
                        ? session.Transaction.CommitAsync(cancellationToken)
                        : this.commit(session.Transaction, cancellationToken));

                    if (this.afterTeamMatchRotationCommit is not null)
                    {
                        await this.afterTeamMatchRotationCommit(
                            issued,
                            cancellationToken);
                    }
                }
                catch
                {
                    await DisposeRotationSessionAsync(session);
                    session = null!;
                    if (this.beforeTeamMatchRotationReconcile is not null)
                    {
                        try
                        {
                            await this.beforeTeamMatchRotationReconcile(
                                lease,
                                CancellationToken.None);
                        }
                        catch
                        {
                            retainedAmbiguity = true;
                            throw new LobbyInvitationStorageException(
                                "The Team Match rotation commit outcome is unresolved.");
                        }
                    }

                    LobbyInvitationRecord? current;
                    try
                    {
                        current = await this.FindActiveTeamMatchAfterCommitAsync(
                            lease,
                            CancellationToken.None);
                    }
                    catch
                    {
                        retainedAmbiguity = true;
                        throw new LobbyInvitationStorageException(
                            "The Team Match rotation commit outcome is unresolved.");
                    }

                    if (MatchesTeamMatchRotation(
                            current,
                            lease,
                            issued.Invitation!.InvitationId))
                    {
                        if (!rooms.CompleteRegistryManagedV2Rotation(
                                lease,
                                current!.InvitationId))
                        {
                            throw new LobbyInvitationStorageException(
                                "The Team Match rotation could not be published locally.");
                        }

                        completed = true;
                        return new TeamMatchInvitationRotationResult(
                            TeamMatchInvitationRotationStatus.Success,
                            issued);
                    }

                    if (MatchesTeamMatchRotation(
                            current,
                            lease,
                            lease.InvitationId))
                    {
                        rooms.RollbackRegistryManagedV2Rotation(lease);
                        throw new LobbyInvitationStorageException(
                            "The Team Match invitation rotation commit failed.");
                    }

                    retainedAmbiguity = true;
                    throw new LobbyInvitationStorageException(
                        "The Team Match rotation commit outcome is unresolved.");
                }

                if (!rooms.CompleteRegistryManagedV2Rotation(
                        lease,
                        issued.Invitation!.InvitationId))
                {
                    retainedAmbiguity = true;
                    throw new LobbyInvitationStorageException(
                        "The Team Match rotation could not be published locally.");
                }

                completed = true;
                return new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Success,
                    issued);
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                if (failure is LobbyInvitationStorageException)
                {
                    throw;
                }

                throw new LobbyInvitationStorageException(
                    "The Team Match invitation rotation operation failed.");
            }
            finally
            {
                LobbyInvitationStorageException? cleanupFailure = null;
                if (session is not null)
                {
                    try
                    {
                        await session.DisposeAsync();
                    }
                    catch (LobbyInvitationStorageException failure)
                    {
                        cleanupFailure = failure;
                    }
                }

                if (!completed
                    && !retainedAmbiguity
                    && lease is not null)
                {
                    rooms.RollbackRegistryManagedV2Rotation(lease);
                }
                else if (!completed
                    && retainedAmbiguity
                    && lease is not null)
                {
                    rooms.MarkRegistryManagedV2RotationUnresolved(lease);
                }

                if (lease is not null)
                {
                    rooms.RelinquishRegistryManagedV2RotationExecution(lease);
                }

                if (cleanupFailure is not null
                    && !completed
                    && operationFailure is null)
                {
                    throw cleanupFailure;
                }
            }
        });

    internal Task<TeamMatchHostResult> AcceptNamedTeamMatchInvitationAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        string invitationId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(rooms);
            LobbyInvitationRules.EnsureValidTarget(
                LobbyInvitationMode.TeamMatch,
                matchId);
            MultiplayerPrestartRules.ValidateUserId(userId);
            var session = await this.OpenLockedSessionAsync(
                cancellationToken);
            TeamMatchHostResult? accepted = null;
            Exception? operationFailure = null;
            try
            {
                var active = await this.FindActiveAsync(
                    session.Connection,
                    session.Transaction,
                    LobbyInvitationMode.TeamMatch,
                    matchId,
                    this.GetCurrentTime(),
                    cancellationToken);
                if (active is null
                    || !active.IsAdmissionOpen(this.GetCurrentTime()))
                {
                    accepted = new TeamMatchHostResult(
                        TeamMatchLobbyStatus.NotFound);
                    return accepted;
                }

                accepted = rooms.AcceptRegistryManagedPrestartInvitation(
                    active,
                    userId,
                    invitationId);
                return accepted;
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                throw;
            }
            finally
            {
                try
                {
                    await session.DisposeAsync();
                }
                catch (LobbyInvitationStorageException)
                    when (accepted?.Status == TeamMatchLobbyStatus.Success
                        && operationFailure is null)
                {
                }
                catch (LobbyInvitationStorageException)
                    when (operationFailure is not null)
                {
                }
            }
        });

    internal Task<TeamMatchTerminalResult> ReleaseTeamMatchTerminalAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        CancellationToken cancellationToken = default) =>
        this.ReleaseTeamMatchTerminalAsync(
            rooms,
            rooms.GetTerminalRelease(matchId),
            cancellationToken);

    internal Task<TeamMatchTerminalResult> ReleaseTeamMatchTerminalAsync(
        TeamMatchLobbyService rooms,
        TeamMatchTerminalResult terminal,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(rooms);
            ArgumentNullException.ThrowIfNull(terminal);
            if (terminal.Release is null)
            {
                return terminal;
            }

            var release = terminal.Release;
            var session = await this.OpenLockedSessionAsync(
                cancellationToken);
            var confirmed = false;
            var disposed = false;
            try
            {
                var result = await ReleaseExactTerminalAsync(
                    session.Connection,
                    session.Transaction,
                    release,
                    this.GetCurrentTime(),
                    cancellationToken);
                if (!result)
                {
                    var exact = await FindReleasedTerminalAsync(
                        release,
                        session.Connection,
                        session.Transaction,
                        cancellationToken);
                    if (!MatchesReleasedTerminal(exact, release))
                    {
                        return terminal with
                        {
                            Status = TeamMatchTerminalStatus.Conflict,
                            Error = "The Team Match invitation identity or release reason is unexpected.",
                        };
                    }

                    confirmed = true;
                    rooms.AcknowledgeTerminalRelease(release);
                    return terminal;
                }

                try
                {
                    await (this.commit is null
                        ? session.Transaction.CommitAsync(cancellationToken)
                        : this.commit(
                            session.Transaction,
                            cancellationToken));
                    confirmed = true;
                }
                catch
                {
                    LobbyInvitationRecord? exact = null;
                    disposed = true;
                    try
                    {
                        await session.DisposeAsync();
                    }
                    catch
                    {
                        // Reconciliation still runs after both cleanup paths.
                    }

                    try
                    {
                        if (this.beforeTerminalReleaseReconcile is not null)
                        {
                            await this.beforeTerminalReleaseReconcile(
                                release,
                                CancellationToken.None);
                        }

                        exact = await this.FindTeamMatchInvitationByIdAsync(
                            release,
                            CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        throw new LobbyInvitationStorageException(
                            "The Team Match terminal release outcome is unresolved.");
                    }

                    if (!MatchesReleasedTerminal(exact, release))
                    {
                        throw new LobbyInvitationStorageException(
                            "The Team Match terminal release outcome is unresolved.");
                    }

                    confirmed = true;
                }

                rooms.AcknowledgeTerminalRelease(release);
                return terminal;
            }
            finally
            {
                if (!disposed)
                {
                    try
                    {
                        await session.DisposeAsync();
                    }
                    catch (LobbyInvitationStorageException)
                        when (confirmed)
                    {
                        // The exact registry release is authoritative.
                    }
                }
            }
        });

    private async Task<LobbyInvitationRecord?> FindTeamMatchInvitationByIdAsync(
        TeamMatchTerminalRelease release,
        CancellationToken cancellationToken)
    {
        await using var connection =
            await this.dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT invitation_id, mode, target_id, owner_generation, code_key_id,
                created_at, admission_expires_at, reservation_expires_at,
                admission_closed_at, released_at, release_reason
            FROM public.lobby_invitations
            WHERE invitation_id = @invitation_id;
            """,
            connection);
        command.Parameters.AddWithValue(
            "invitation_id",
            NpgsqlDbType.Uuid,
            release.InvitationId);
        return await ReadSingleRecordAsync(command, cancellationToken);
    }

    private static async Task<LobbyInvitationRecord?> FindReleasedTerminalAsync(
        TeamMatchTerminalRelease release,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT invitation_id, mode, target_id, owner_generation, code_key_id,
                created_at, admission_expires_at, reservation_expires_at,
                admission_closed_at, released_at, release_reason
            FROM public.lobby_invitations
            WHERE invitation_id = @invitation_id;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue(
            "invitation_id",
            NpgsqlDbType.Uuid,
            release.InvitationId);
        return await ReadSingleRecordAsync(command, cancellationToken);
    }

    private static bool MatchesReleasedTerminal(
        LobbyInvitationRecord? invitation,
        TeamMatchTerminalRelease release) =>
        invitation is not null
        && invitation.InvitationId == release.InvitationId
        && invitation.Mode == LobbyInvitationMode.TeamMatch
        && invitation.TargetId == release.MatchId
        && invitation.OwnerGeneration == release.OwnerGeneration
        && invitation.ReleasedAt is not null
        && invitation.ReleaseReason == release.Reason;

    internal Task<TeamMatchLobbyResult> StartTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(rooms);
            LobbyInvitationRules.EnsureValidTarget(
                LobbyInvitationMode.TeamMatch,
                matchId);
            MultiplayerPrestartRules.ValidateUserId(userId);
            var session = await this.OpenLockedSessionAsync(
                cancellationToken);
            TeamMatchStartLease? lease = null;
            var registryConfirmed = false;
            var published = false;
            var unresolved = false;
            var recoveryAdmitted = false;
            var commitAttempted = false;
            Exception? operationFailure = null;
            try
            {
                var begin = rooms.BeginStart(matchId, userId);
                if (begin.Status != TeamMatchLobbyStatus.Success)
                {
                    return new TeamMatchLobbyResult(
                        begin.Status,
                        Error: begin.Error);
                }

                lease = begin.Lease!;
                recoveryAdmitted = lease.IsRecovery;
                if (recoveryAdmitted
                    && this.beforeTeamMatchStartReconcile is not null)
                {
                    await this.beforeTeamMatchStartReconcile(
                        lease,
                        cancellationToken);
                }

                TeamMatchStartCandidate? candidate;
                try
                {
                    candidate = rooms.ConstructStart(lease);
                }
                catch
                {
                    throw new LobbyInvitationStorageException(
                        "The Team Match game could not be constructed.");
                }
                if (candidate is null)
                {
                    return new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "The Team Match start attempt is no longer owned.");
                }

                var now = this.GetCurrentTime();
                var invitation = await this.FindActiveAsync(
                    session.Connection,
                    session.Transaction,
                    LobbyInvitationMode.TeamMatch,
                    matchId,
                    now,
                    cancellationToken);
                var identity = ClassifyTeamMatchStartInvitation(
                    invitation,
                    lease);
                if (identity is not TeamMatchStartInvitationIdentity.Open
                        and not TeamMatchStartInvitationIdentity.Closed)
                {
                    unresolved = recoveryAdmitted;
                    if (!recoveryAdmitted)
                    {
                        rooms.RollbackStart(lease);
                    }

                    return new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "The Team Match invitation identity is unavailable.");
                }

                if (identity == TeamMatchStartInvitationIdentity.Closed)
                {
                    if (recoveryAdmitted
                        && MatchesClosedTeamMatchStart(
                            invitation,
                            lease))
                    {
                        registryConfirmed = true;
                        var publication = rooms.PublishStarted(lease);
                        if (publication.Status
                            != TeamMatchLobbyStatus.Success)
                        {
                            unresolved = true;
                            throw new LobbyInvitationStorageException(
                                "The Team Match start recovery could not be published.");
                        }

                        published = true;
                        return publication;
                    }

                    if (!recoveryAdmitted)
                    {
                        rooms.RollbackStart(lease);
                    }

                    return new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "The Team Match invitation admission is already closed.");
                }

                now = this.GetCurrentTime();
                if (now >= lease.WaitingDeadlineAt)
                {
                    rooms.RollbackStart(lease);
                    return new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "The Team Match admission deadline has elapsed.");
                }

                await CloseTeamMatchAdmissionAsync(
                    session.Connection,
                    session.Transaction,
                    lease,
                    now,
                    cancellationToken);
                if (this.GetCurrentTime() >= lease.WaitingDeadlineAt)
                {
                    return new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "The Team Match admission deadline has elapsed.");
                }

                try
                {
                    commitAttempted = true;
                    await (this.commit is null
                        ? session.Transaction.CommitAsync(
                            cancellationToken)
                        : this.commit(
                            session.Transaction,
                            cancellationToken));
                }
                catch
                {
                    await DisposeRotationSessionAsync(session);
                    session = null!;
                    if (this.beforeTeamMatchStartReconcile is not null)
                    {
                        try
                        {
                            await this.beforeTeamMatchStartReconcile(
                                lease,
                                CancellationToken.None);
                        }
                        catch
                        {
                            unresolved = true;
                            throw new LobbyInvitationStorageException(
                                "The Team Match start outcome is unresolved.");
                        }
                    }

                    LobbyInvitationRecord? current;
                    try
                    {
                        current = await FindActiveTeamMatchStartAfterCommitAsync(
                            lease,
                            CancellationToken.None);
                    }
                    catch
                    {
                        unresolved = true;
                        throw new LobbyInvitationStorageException(
                            "The Team Match start outcome is unresolved.");
                    }

                    if (MatchesClosedTeamMatchStart(
                            current,
                            lease)
                        && (commitAttempted || recoveryAdmitted))
                    {
                        registryConfirmed = true;
                        var publication = rooms.PublishStarted(lease);
                        if (publication.Status
                            != TeamMatchLobbyStatus.Success)
                        {
                            unresolved = true;
                            throw new LobbyInvitationStorageException(
                                "The Team Match start could not be published.");
                        }

                        published = true;
                        return publication;
                    }

                    if (ClassifyTeamMatchStartInvitation(
                            current,
                            lease)
                        == TeamMatchStartInvitationIdentity.Open)
                    {
                        rooms.RollbackStart(lease);
                        throw new LobbyInvitationStorageException(
                            "The Team Match start commit failed.");
                    }

                    unresolved =
                        true;
                    throw new LobbyInvitationStorageException(
                        "The Team Match start outcome is unresolved.");
                }

                registryConfirmed = true;
                var result = rooms.PublishStarted(lease);
                if (result.Status != TeamMatchLobbyStatus.Success)
                {
                    unresolved = true;
                    throw new LobbyInvitationStorageException(
                        "The Team Match start could not be published.");
                }

                published = true;
                return result;
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                if (recoveryAdmitted)
                {
                    unresolved = true;
                    if (failure is not LobbyInvitationStorageException)
                    {
                        throw new LobbyInvitationStorageException(
                            "The Team Match start recovery could not be reconciled.");
                    }
                }

                throw;
            }
            finally
            {
                LobbyInvitationStorageException? cleanupFailure = null;
                if (session is not null)
                {
                    try
                    {
                        await session.DisposeAsync();
                    }
                    catch (LobbyInvitationStorageException failure)
                    {
                        cleanupFailure = failure;
                    }
                }

                if (lease is not null
                    && !registryConfirmed
                    && !unresolved)
                {
                    rooms.RollbackStart(lease);
                }
                else if (lease is not null
                    && unresolved
                    && !published)
                {
                    rooms.MarkStartUnresolved(lease);
                }

                if (cleanupFailure is not null
                    && published
                    && operationFailure is null)
                {
                    // The published start is already committed.
                }
                else if (cleanupFailure is not null
                    && operationFailure is null)
                {
                    throw cleanupFailure;
                }
            }
        });

    internal Task<TeamMatchLobbyResult> ReconcileTeamMatchStartAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            var session = await this.OpenLockedSessionAsync(
                cancellationToken);
            TeamMatchStartLease? lease = null;
            TeamMatchLobbyResult? result = null;
            Exception? operationFailure = null;
            try
            {
                var claimed = rooms.ClaimUnresolvedStart(matchId);
                if (claimed.Lease is null)
                {
                    result = new TeamMatchLobbyResult(
                        claimed.Status,
                        Error: claimed.Error);
                    return result;
                }

                lease = claimed.Lease;
                if (this.beforeTeamMatchStartReconcile is not null)
                {
                    await this.beforeTeamMatchStartReconcile(
                        lease,
                        cancellationToken);
                }

                var current = await this.FindActiveAsync(
                    session.Connection,
                    session.Transaction,
                    LobbyInvitationMode.TeamMatch,
                    matchId,
                    this.GetCurrentTime(),
                    cancellationToken);
                if (!MatchesClosedTeamMatchStart(current, lease)
                    && ClassifyTeamMatchStartInvitation(
                        current,
                        lease)
                        != TeamMatchStartInvitationIdentity.Open)
                {
                    rooms.MarkStartUnresolved(lease);
                    result = new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Conflict,
                        Error: "The Team Match start identity is unresolved.");
                    return result;
                }

                if (MatchesClosedTeamMatchStart(current, lease))
                {
                    result = rooms.PublishStarted(lease);
                    return result;
                }

                rooms.RollbackStart(lease);
                result = new TeamMatchLobbyResult(
                    TeamMatchLobbyStatus.Success);
                return result;
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                throw;
            }
            finally
            {
                if (lease is not null)
                {
                    rooms.MarkStartUnresolved(lease);
                    rooms.RelinquishStartExecution(lease);
                }

                try
                {
                    await session.DisposeAsync();
                }
                catch (LobbyInvitationStorageException cleanupFailure)
                    when (result is not null || operationFailure is not null)
                {
                    logger?.LogWarning(
                        cleanupFailure,
                        "Team Match start recovery cleanup failed after local finalization for {MatchId}.",
                        matchId);
                }
            }
        });

    internal Task<TeamMatchInvitationRotationResult>
        ReconcileTeamMatchRotationAsync(
            TeamMatchLobbyService rooms,
            string matchId,
            CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(async () =>
        {
            var session = await this.OpenLockedSessionAsync(
                cancellationToken);
            TeamMatchInvitationRotationLease? lease = null;
            TeamMatchInvitationRotationResult? result = null;
            Exception? operationFailure = null;
            try
            {
                var claimed = rooms.ClaimUnresolvedRotation(matchId);
                lease = claimed.Lease;
                if (lease is null)
                {
                    result = claimed;
                    return result;
                }

                if (this.beforeTeamMatchRotationReconcile is not null)
                {
                    await this.beforeTeamMatchRotationReconcile(
                        lease,
                        cancellationToken);
                }

                var current = await this.FindActiveAsync(
                    session.Connection,
                    session.Transaction,
                    LobbyInvitationMode.TeamMatch,
                    matchId,
                    this.GetCurrentTime(),
                    cancellationToken);
                if (current is null
                    || !MatchesTeamMatchRotation(
                        current,
                        lease,
                        current.InvitationId)
                    || current.InvitationId != lease.InvitationId
                        && current.InvitationId
                            != lease.CandidateInvitationId)
                {
                    rooms.MarkRegistryManagedV2RotationUnresolved(
                        lease);
                    result = new TeamMatchInvitationRotationResult(
                        TeamMatchInvitationRotationStatus.Conflict,
                        Error: "The Team Match rotation identity is unresolved.");
                    return result;
                }

                if (current.InvitationId == lease.CandidateInvitationId)
                {
                    result = rooms.CompleteRegistryManagedV2Rotation(
                            lease,
                            current.InvitationId)
                        ? new TeamMatchInvitationRotationResult(
                            TeamMatchInvitationRotationStatus.Success)
                        : new TeamMatchInvitationRotationResult(
                            TeamMatchInvitationRotationStatus.Conflict);
                    return result;
                }

                rooms.RollbackRegistryManagedV2Rotation(lease);
                result = new TeamMatchInvitationRotationResult(
                    TeamMatchInvitationRotationStatus.Success);
                return result;
            }
            catch (Exception failure)
            {
                operationFailure = failure;
                throw;
            }
            finally
            {
                if (lease is not null)
                {
                    rooms.MarkRegistryManagedV2RotationUnresolved(lease);
                    rooms.RelinquishRegistryManagedV2RotationExecution(
                        lease);
                }

                try
                {
                    await session.DisposeAsync();
                }
                catch (LobbyInvitationStorageException cleanupFailure)
                    when (result is not null || operationFailure is not null)
                {
                    logger?.LogWarning(
                        cleanupFailure,
                        "Team Match rotation recovery cleanup failed after local finalization for {MatchId}.",
                        matchId);
                }
            }
        });

    private async Task<LobbyInvitationRecord?> FindActiveTeamMatchAfterCommitAsync(
        TeamMatchInvitationRotationLease lease,
        CancellationToken cancellationToken)
    {
        var session = await this.OpenLockedSessionAsync(cancellationToken);
        LobbyInvitationRecord? current = null;
        try
        {
            current = await this.FindActiveAsync(
                session.Connection,
                session.Transaction,
                LobbyInvitationMode.TeamMatch,
                lease.MatchId,
                this.GetCurrentTime(),
                cancellationToken);
            return current;
        }
        finally
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (LobbyInvitationStorageException)
                when (current is not null)
            {
            }
        }
    }

    private async Task<LobbyInvitationRecord?> FindActiveTeamMatchStartAfterCommitAsync(
        TeamMatchStartLease lease,
        CancellationToken cancellationToken)
    {
        var session = await this.OpenLockedSessionAsync(cancellationToken);
        LobbyInvitationRecord? current = null;
        try
        {
            current = await this.FindActiveAsync(
                session.Connection,
                session.Transaction,
                LobbyInvitationMode.TeamMatch,
                lease.MatchId,
                this.GetCurrentTime(),
                cancellationToken);
            return current;
        }
        finally
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (LobbyInvitationStorageException)
                when (current is not null)
            {
            }
        }
    }

    private static async Task CloseTeamMatchAdmissionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TeamMatchStartLease lease,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET admission_closed_at = @now
            WHERE invitation_id = @invitation_id
                AND mode = 'TeamMatch'
                AND target_id = @target_id
                AND owner_generation = @owner_generation
                AND admission_expires_at = @deadline
                AND reservation_expires_at IS NULL
                AND released_at IS NULL
                AND admission_closed_at IS NULL;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue(
            "now",
            NpgsqlDbType.TimestampTz,
            now);
        command.Parameters.AddWithValue(
            "invitation_id",
            NpgsqlDbType.Uuid,
            lease.InvitationId!.Value);
        command.Parameters.AddWithValue(
            "target_id",
            NpgsqlDbType.Text,
            lease.MatchId);
        command.Parameters.AddWithValue(
            "owner_generation",
            NpgsqlDbType.Text,
            lease.OwnerGeneration!);
        command.Parameters.AddWithValue(
            "deadline",
            NpgsqlDbType.TimestampTz,
            lease.WaitingDeadlineAt!.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new LobbyInvitationStorageException(
                "The Team Match invitation could not be closed atomically.");
        }
    }

    private static async Task<bool> ReleaseExactTerminalAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TeamMatchTerminalRelease release,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET released_at = @released_at, release_reason = @reason
            WHERE invitation_id = @invitation_id
                AND mode = 'TeamMatch'
                AND target_id = @target_id
                AND owner_generation = @owner_generation
                AND released_at IS NULL;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue(
            "released_at",
            NpgsqlDbType.TimestampTz,
            now);
        command.Parameters.AddWithValue(
            "reason",
            NpgsqlDbType.Text,
            release.Reason.ToString());
        command.Parameters.AddWithValue(
            "invitation_id",
            NpgsqlDbType.Uuid,
            release.InvitationId);
        command.Parameters.AddWithValue(
            "target_id",
            NpgsqlDbType.Text,
            release.MatchId);
        command.Parameters.AddWithValue(
            "owner_generation",
            NpgsqlDbType.Text,
            release.OwnerGeneration);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static bool MatchesTeamMatchStart(
        LobbyInvitationRecord? invitation,
        TeamMatchStartLease lease,
        DateTimeOffset now) =>
        invitation is not null
        && invitation.InvitationId == lease.InvitationId
        && invitation.Mode == LobbyInvitationMode.TeamMatch
        && invitation.TargetId == lease.MatchId
        && invitation.OwnerGeneration == lease.OwnerGeneration
        && invitation.AdmissionExpiresAt == lease.WaitingDeadlineAt
        && invitation.ReservationExpiresAt is null
        && invitation.AdmissionClosedAt is null
        && invitation.IsReserved(now)
        && now < lease.WaitingDeadlineAt;

    private enum TeamMatchStartInvitationIdentity
    {
        MissingOrUnexpected,
        Open,
        Closed,
    }

    private static TeamMatchStartInvitationIdentity
        ClassifyTeamMatchStartInvitation(
            LobbyInvitationRecord? invitation,
            TeamMatchStartLease lease)
    {
        if (invitation is null
            || invitation.InvitationId != lease.InvitationId
            || invitation.Mode != LobbyInvitationMode.TeamMatch
            || invitation.TargetId != lease.MatchId
            || invitation.OwnerGeneration != lease.OwnerGeneration
            || invitation.AdmissionExpiresAt != lease.WaitingDeadlineAt
            || invitation.ReservationExpiresAt is not null)
        {
            return TeamMatchStartInvitationIdentity
                .MissingOrUnexpected;
        }

        return invitation.AdmissionClosedAt is null
            ? TeamMatchStartInvitationIdentity.Open
            : TeamMatchStartInvitationIdentity.Closed;
    }

    private static bool MatchesClosedTeamMatchStart(
        LobbyInvitationRecord? invitation,
        TeamMatchStartLease lease) =>
        invitation is not null
        && invitation.InvitationId == lease.InvitationId
        && invitation.Mode == LobbyInvitationMode.TeamMatch
        && invitation.TargetId == lease.MatchId
        && invitation.OwnerGeneration == lease.OwnerGeneration
        && invitation.AdmissionExpiresAt == lease.WaitingDeadlineAt
        && invitation.ReservationExpiresAt is null
        && invitation.AdmissionClosedAt is not null;

    private async Task<LobbyInvitationRecord?> FindExactActiveTeamMatchAsync(
        TeamMatchInvitationRotationLease lease,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var active = await this.FindActiveAsync(
            connection,
            transaction,
            LobbyInvitationMode.TeamMatch,
            lease.MatchId,
            this.GetCurrentTime(),
            cancellationToken);
        return active is not null
            && string.Equals(
                active.TargetId,
                lease.MatchId,
                StringComparison.Ordinal)
            && string.Equals(
                active.OwnerGeneration,
                lease.OwnerGeneration,
                StringComparison.Ordinal)
            && active.Mode == LobbyInvitationMode.TeamMatch
            && active.AdmissionExpiresAt == lease.WaitingDeadlineAt
            ? active
            : null;
    }

    private static bool MatchesTeamMatchRotation(
        LobbyInvitationRecord? record,
        TeamMatchInvitationRotationLease lease,
        Guid invitationId) =>
        record is not null
        && record.InvitationId == invitationId
        && record.Mode == LobbyInvitationMode.TeamMatch
        && string.Equals(
            record.TargetId,
            lease.MatchId,
            StringComparison.Ordinal)
        && string.Equals(
            record.OwnerGeneration,
            lease.OwnerGeneration,
            StringComparison.Ordinal)
        && record.AdmissionExpiresAt == lease.WaitingDeadlineAt
        && record.ReservationExpiresAt is null;

    private static async Task DisposeRotationSessionAsync(
        LockedSession session)
    {
        try
        {
            await session.DisposeAsync();
        }
        catch (LobbyInvitationStorageException)
        {
        }
    }

    public Task<LobbyInvitationRecord?> FindActiveAsync(
        LobbyInvitationMode mode,
        string targetId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.FindActiveCoreAsync(mode, targetId, cancellationToken));

    private async Task<LobbyInvitationRecord?> FindActiveCoreAsync(
        LobbyInvitationMode mode,
        string targetId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(mode, targetId);
        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var record = await this.FindActiveAsync(
            session.Connection,
            session.Transaction,
            mode,
            targetId,
            this.GetCurrentTime(),
            cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return record;
    }

    public Task<LobbyInvitationRecord?> CloseAdmissionAsync(
        LobbyInvitationMode mode,
        string targetId,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.CloseAdmissionCoreAsync(mode, targetId, cancellationToken));

    private async Task<LobbyInvitationRecord?> CloseAdmissionCoreAsync(
        LobbyInvitationMode mode,
        string targetId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(mode, targetId);
        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var now = this.GetCurrentTime();
        await ExpireDueAsync(session.Connection, session.Transaction, now, cancellationToken);

        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET admission_closed_at = @now
            WHERE mode = @mode AND target_id = @target_id
                AND released_at IS NULL
                AND (reservation_expires_at IS NULL OR reservation_expires_at > @now)
                AND admission_closed_at IS NULL
            RETURNING invitation_id, mode, target_id, owner_generation, code_key_id, created_at,
                admission_expires_at, reservation_expires_at, admission_closed_at, released_at, release_reason;
            """,
            session.Connection,
            session.Transaction);
        AddTarget(command, mode, targetId);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        var record = await ReadSingleRecordAsync(command, cancellationToken);
        if (record is null)
        {
            record = await this.FindActiveAsync(
                session.Connection,
                session.Transaction,
                mode,
                targetId,
                now,
                cancellationToken);
        }

        await session.Transaction.CommitAsync(cancellationToken);
        return record;
    }

    public Task<bool> ReleaseAsync(
        LobbyInvitationMode mode,
        string targetId,
        LobbyInvitationReleaseReason reason,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.ReleaseCoreAsync(mode, targetId, reason, cancellationToken));

    private async Task<bool> ReleaseCoreAsync(
        LobbyInvitationMode mode,
        string targetId,
        LobbyInvitationReleaseReason reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(mode, targetId);
        if (!LobbyInvitationRules.IsCallerReleaseReason(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "The release reason is not valid for a caller.");
        }

        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var now = this.GetCurrentTime();
        await ExpireDueAsync(session.Connection, session.Transaction, now, cancellationToken);
        var released = await ReleaseTargetAsync(
            session.Connection,
            session.Transaction,
            mode,
            targetId,
            now,
            reason,
            cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return released;
    }

    public Task<int> ExpireDueAsync(CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() => this.ExpireDueCoreAsync(cancellationToken));

    private async Task<int> ExpireDueCoreAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var expired = await ExpireDueAsync(
            session.Connection,
            session.Transaction,
            this.GetCurrentTime(),
            cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return expired;
    }

    public Task<int> ReleaseOrphanedAsync(
        LobbyInvitationMode mode,
        string keepOwnerGeneration,
        CancellationToken cancellationToken = default) =>
        ExecuteWithoutDatabaseDetailsAsync(() =>
            this.ReleaseOrphanedCoreAsync(mode, keepOwnerGeneration, cancellationToken));

    private async Task<int> ReleaseOrphanedCoreAsync(
        LobbyInvitationMode mode,
        string keepOwnerGeneration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (!LobbyInvitationRules.IsValidIdentifier(keepOwnerGeneration))
        {
            throw new ArgumentException("The invitation owner generation is not valid.", nameof(keepOwnerGeneration));
        }

        await using var session = await this.OpenLockedSessionAsync(cancellationToken);
        var now = this.GetCurrentTime();
        await ExpireDueAsync(session.Connection, session.Transaction, now, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET released_at = @now, release_reason = @reason
            WHERE mode = @mode
                AND owner_generation IS NOT NULL
                AND owner_generation <> @keep_owner_generation
                AND released_at IS NULL
                AND (reservation_expires_at IS NULL OR reservation_expires_at > @now);
            """,
            session.Connection,
            session.Transaction);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, LobbyInvitationReleaseReason.Orphaned.ToString());
        command.Parameters.AddWithValue("mode", NpgsqlDbType.Text, mode.ToString());
        command.Parameters.AddWithValue("keep_owner_generation", NpgsqlDbType.Text, keepOwnerGeneration);
        var released = await command.ExecuteNonQueryAsync(cancellationToken);
        await session.Transaction.CommitAsync(cancellationToken);
        return released;
    }

    private async Task<LockedSession> OpenLockedSessionAsync(CancellationToken cancellationToken)
    {
        var connection = await this.dataSource.OpenConnectionAsync(cancellationToken);
        NpgsqlTransaction? transaction = null;
        try
        {
            transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await using var lockCommand = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(@lock_key);",
                connection,
                transaction);
            lockCommand.Parameters.AddWithValue("lock_key", NpgsqlDbType.Bigint, AdvisoryLockKey);
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
            return new LockedSession(
                connection,
                transaction,
                this.afterTransactionDispose,
                this.logger);
        }
        catch
        {
            if (transaction is not null)
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                catch
                {
                    // Still attempt connection cleanup below. The original
                    // acquisition failure remains the operation diagnostic.
                }
            }

            try
            {
                await connection.DisposeAsync();
            }
            catch
            {
                // Preserve the original acquisition failure.
            }

            throw;
        }
    }

    private async Task<LobbyInvitationIssueResult> TryIssueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LobbyInvitationRequest request,
        DateTimeOffset now,
        IReadOnlyList<CodeRow> codeRows,
        CancellationToken cancellationToken)
    {
        var candidate = await this.TryCreateCandidateAsync(
            connection,
            transaction,
            codeRows,
            excludedInvitationId: null,
            excludedCodeKeyId: null,
            cancellationToken);
        if (candidate is null)
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.Exhausted);
        }

        return await InsertAsync(
            connection,
            transaction,
            request,
            candidate,
            now,
            request.Lifetimes ?? this.settings.DefaultLifetimes,
            cancellationToken);
    }

    private async Task<LobbyInvitationCandidate?> TryCreateCandidateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<CodeRow> codeRows,
        Guid? excludedInvitationId,
        string? excludedCodeKeyId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < this.settings.MaxAllocationAttempts; attempt++)
        {
            var candidate = LobbyInvitationCredentials.CreateCandidate(this.settings.KeyRing, this.random);
            if (await LinkVerifierExistsAsync(
                connection,
                transaction,
                candidate.LinkTokenVerifier,
                cancellationToken))
            {
                continue;
            }

            if (excludedInvitationId is not null
                && excludedCodeKeyId is not null
                && this.settings.KeyRing.TryComputeCodeVerifier(excludedCodeKeyId, candidate.Code) is { } excludedVerifier
                && codeRows.Any(row =>
                    row.Record.InvitationId == excludedInvitationId
                    && LobbyInvitationCredentials.VerifiersEqual(excludedVerifier, row.CodeVerifier)))
            {
                continue;
            }

            var collides = false;
            foreach (var row in codeRows)
            {
                if (row.Record.InvitationId == excludedInvitationId && excludedCodeKeyId is not null)
                {
                    continue;
                }

                // Persistent rows keep only their issuing-key verifier, so compare under that same accepted key.
                var verifier = this.settings.KeyRing.TryComputeCodeVerifier(row.Record.CodeKeyId, candidate.Code);
                if (verifier is null)
                {
                    return null;
                }

                if (LobbyInvitationCredentials.VerifiersEqual(verifier, row.CodeVerifier))
                {
                    collides = true;
                    break;
                }
            }

            if (!collides)
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<LobbyInvitationIssueResult> InsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LobbyInvitationRequest request,
        LobbyInvitationCandidate candidate,
        DateTimeOffset now,
        LobbyInvitationLifetimes lifetimes,
        CancellationToken cancellationToken)
    {
        var record = new LobbyInvitationRecord(
            Guid.NewGuid(),
            request.Mode,
            request.TargetId,
            request.OwnerGeneration,
            candidate.CodeKeyId,
            now,
            LobbyInvitationRules.ExpiresAt(now, lifetimes.Admission),
            LobbyInvitationRules.ExpiresAt(now, lifetimes.Reservation),
            null,
            null,
            null);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO public.lobby_invitations
                (invitation_id, mode, target_id, owner_generation, link_token_verifier, code_verifier,
                    code_key_id, created_at, admission_expires_at, reservation_expires_at, code_quarantine_seconds)
            VALUES
                (@invitation_id, @mode, @target_id, @owner_generation, @link_token_verifier, @code_verifier,
                    @code_key_id, @created_at, @admission_expires_at, @reservation_expires_at, @code_quarantine);
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, record.InvitationId);
        command.Parameters.AddWithValue("mode", NpgsqlDbType.Text, record.Mode.ToString());
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, record.TargetId);
        command.Parameters.AddWithValue("owner_generation", NpgsqlDbType.Text, (object?)record.OwnerGeneration ?? DBNull.Value);
        command.Parameters.AddWithValue("link_token_verifier", NpgsqlDbType.Bytea, candidate.LinkTokenVerifier);
        command.Parameters.AddWithValue("code_verifier", NpgsqlDbType.Bytea, candidate.CodeVerifier);
        command.Parameters.AddWithValue("code_key_id", NpgsqlDbType.Text, record.CodeKeyId);
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, record.CreatedAt);
        command.Parameters.AddWithValue("code_quarantine", NpgsqlDbType.Integer,
            request.CodeReuseQuarantine is { } quarantine ? (object)(int)quarantine.TotalSeconds : DBNull.Value);
        command.Parameters.AddWithValue(
            "admission_expires_at",
            NpgsqlDbType.TimestampTz,
            (object?)record.AdmissionExpiresAt ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "reservation_expires_at",
            NpgsqlDbType.TimestampTz,
            (object?)record.ReservationExpiresAt ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return LobbyInvitationIssueResult.Success(record, candidate.LinkToken, candidate.Code);
    }

    private static async Task<bool> LinkVerifierExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        byte[] verifier,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM public.lobby_invitations WHERE link_token_verifier = @verifier);",
            connection,
            transaction);
        command.Parameters.AddWithValue("verifier", NpgsqlDbType.Bytea, verifier);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<List<CodeRow>> ReadRelevantCodeRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        TimeSpan quarantine,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT invitation_id, mode, target_id, owner_generation, code_key_id, created_at,
                admission_expires_at, reservation_expires_at, admission_closed_at, released_at,
                release_reason, code_verifier
            FROM public.lobby_invitations
            WHERE (released_at IS NULL AND (reservation_expires_at IS NULL OR reservation_expires_at > @now))
                OR (released_at IS NOT NULL AND
                    ((code_quarantine_seconds IS NULL AND released_at > @quarantine_cutoff)
                    OR (code_quarantine_seconds IS NOT NULL AND released_at + code_quarantine_seconds * interval '1 second' > @now)));
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        command.Parameters.AddWithValue(
            "quarantine_cutoff",
            NpgsqlDbType.TimestampTz,
            LobbyInvitationRules.ExpiresAt(now, -quarantine)!.Value);
        var rows = new List<CodeRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CodeRow(ReadRecord(reader), reader.GetFieldValue<byte[]>(11)));
        }

        return rows;
    }

    private bool HasCompleteKeyRing(IEnumerable<CodeRow> codeRows) =>
        codeRows.All(row => this.settings.KeyRing.IsAccepted(row.Record.CodeKeyId));

    private async Task<LobbyInvitationRecord?> FindActiveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LobbyInvitationMode mode,
        string targetId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT invitation_id, mode, target_id, owner_generation, code_key_id, created_at,
                admission_expires_at, reservation_expires_at, admission_closed_at, released_at, release_reason
            FROM public.lobby_invitations
            WHERE mode = @mode AND target_id = @target_id
                AND released_at IS NULL
                AND (reservation_expires_at IS NULL OR reservation_expires_at > @now)
            LIMIT 1;
            """,
            connection,
            transaction);
        AddTarget(command, mode, targetId);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        return await ReadSingleRecordAsync(command, cancellationToken);
    }

    private static async Task<LobbyInvitationRecord?> FindByLinkVerifierAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        byte[] verifier,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT invitation_id, mode, target_id, owner_generation, code_key_id, created_at,
                admission_expires_at, reservation_expires_at, admission_closed_at, released_at, release_reason
            FROM public.lobby_invitations
            WHERE link_token_verifier = @verifier
                AND released_at IS NULL
                AND (reservation_expires_at IS NULL OR reservation_expires_at > @now)
            LIMIT 1;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("verifier", NpgsqlDbType.Bytea, verifier);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        return await ReadSingleRecordAsync(command, cancellationToken);
    }

    private static async Task<LobbyInvitationRecord?> ReadSingleRecordAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
    }

    private static LobbyInvitationRecord ReadRecord(NpgsqlDataReader reader)
    {
        if (!LobbyInvitationRules.TryParseMode(reader.GetString(1), out var mode))
        {
            throw new LobbyInvitationStorageException("The invitation store contains an invalid mode.");
        }

        LobbyInvitationReleaseReason? reason = null;
        if (!reader.IsDBNull(10))
        {
            if (!LobbyInvitationRules.TryParseReason(reader.GetString(10), out var parsedReason))
            {
                throw new LobbyInvitationStorageException("The invitation store contains an invalid release reason.");
            }

            reason = parsedReason;
        }

        return new LobbyInvitationRecord(
            reader.GetGuid(0),
            mode,
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            reason);
    }

    private static async Task<int> ExpireDueAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET released_at = reservation_expires_at, release_reason = @reason
            WHERE released_at IS NULL AND reservation_expires_at IS NOT NULL
                AND reservation_expires_at <= @now;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, LobbyInvitationReleaseReason.Expired.ToString());
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReleaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid invitationId,
        DateTimeOffset releasedAt,
        LobbyInvitationReleaseReason reason,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET released_at = @released_at, release_reason = @reason
            WHERE invitation_id = @invitation_id AND released_at IS NULL;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("released_at", NpgsqlDbType.TimestampTz, releasedAt);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, reason.ToString());
        command.Parameters.AddWithValue("invitation_id", NpgsqlDbType.Uuid, invitationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new LobbyInvitationStorageException("The invitation could not be released atomically.");
        }
    }

    private static async Task<bool> ReleaseTargetAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LobbyInvitationMode mode,
        string targetId,
        DateTimeOffset now,
        LobbyInvitationReleaseReason reason,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE public.lobby_invitations
            SET released_at = @now, release_reason = @reason
            WHERE mode = @mode AND target_id = @target_id
                AND released_at IS NULL
                AND (reservation_expires_at IS NULL OR reservation_expires_at > @now);
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, reason.ToString());
        AddTarget(command, mode, targetId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void AddTarget(NpgsqlCommand command, LobbyInvitationMode mode, string targetId)
    {
        command.Parameters.AddWithValue("mode", NpgsqlDbType.Text, mode.ToString());
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
    }

    private DateTimeOffset GetCurrentTime() =>
        LobbyInvitationRules.TruncateToMicroseconds(this.utcNow().ToUniversalTime());

    private static async Task<TResult> ExecuteWithoutDatabaseDetailsAsync<TResult>(Func<Task<TResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (NpgsqlException)
        {
            throw new LobbyInvitationStorageException("The invitation storage operation failed.");
        }
    }

    private sealed record CodeRow(LobbyInvitationRecord Record, byte[] CodeVerifier);

    private sealed class LockedSession(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Func<NpgsqlTransaction, CancellationToken, Task>? afterTransactionDispose,
        ILogger<PostgresLobbyInvitationRegistry>? logger) : IAsyncDisposable
    {
        public NpgsqlConnection Connection { get; } = connection;

        public NpgsqlTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            var failed = false;
            try
            {
                await this.Transaction.DisposeAsync();
            }
            catch
            {
                failed = true;
            }

            if (afterTransactionDispose is not null)
            {
                try
                {
                    await afterTransactionDispose(
                        this.Transaction,
                        CancellationToken.None);
                }
                catch
                {
                    failed = true;
                }
            }

            try
            {
                await this.Connection.DisposeAsync();
            }
            catch
            {
                failed = true;
            }

            if (failed)
            {
                var failure = new LobbyInvitationStorageException(
                    "The invitation storage cleanup failed.");
                logger?.LogWarning(
                    failure,
                    "Invitation storage cleanup failed after resource disposal.");
                throw failure;
            }
        }
    }
}

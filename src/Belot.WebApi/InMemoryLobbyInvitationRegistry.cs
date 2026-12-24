namespace Belot.WebApi;

using Belot.Engine.Players;

/// <summary>Thread-safe process-local invitation registry. A database-backed implementation may replace this store.</summary>
internal sealed class InMemoryLobbyInvitationRegistry : ILobbyInvitationRegistry
{
    private readonly object gate = new();
    private readonly LobbyInvitationSettings settings;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly ILobbyInvitationRandom random;
    private readonly Dictionary<Guid, StoredInvitation> invitations = new();
    private readonly Dictionary<TargetKey, Guid> activeByTarget = new();
    private readonly HashSet<string> usedLinkVerifiers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> activeByLinkVerifier = new(StringComparer.Ordinal);

    public InMemoryLobbyInvitationRegistry(
        LobbyInvitationSettings settings,
        Func<DateTimeOffset> utcNow,
        ILobbyInvitationRandom random)
    {
        this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
        this.utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        this.random = random ?? throw new ArgumentNullException(nameof(random));
    }

    public Task<LobbyInvitationIssueResult> IssueAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidRequest(request);
        lock (this.gate)
        {
            return Task.FromResult(this.IssueLocked(request, this.GetCurrentTime()));
        }
    }

    public Task<LobbyInvitationIssueResult> RotateAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidRequest(request);
        lock (this.gate)
        {
            return Task.FromResult(this.RotateLocked(request, this.GetCurrentTime()));
        }
    }

    private LobbyInvitationIssueResult IssueLocked(LobbyInvitationRequest request, DateTimeOffset now)
    {
        this.ExpireDue(now);
        var target = new TargetKey(request.Mode, request.TargetId);
        if (this.activeByTarget.TryGetValue(target, out var activeId))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AlreadyActive, this.invitations[activeId].Record);
        }

        return this.HasCompleteKeyRing(now)
            ? this.TryIssue(request, now)
            : LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.KeyRingIncomplete);
    }

    private LobbyInvitationIssueResult RotateLocked(LobbyInvitationRequest request, DateTimeOffset now, DateTimeOffset? admissionDeadline = null)
    {
        this.ExpireDue(now);
        var target = new TargetKey(request.Mode, request.TargetId);
        if (!this.activeByTarget.TryGetValue(target, out var activeId))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.NotFound);
        }

        var existing = this.invitations[activeId];
        if (!existing.Record.IsAdmissionOpen(now))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AdmissionClosed, existing.Record);
        }

        if (!this.HasCompleteKeyRing(now))
        {
            return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.KeyRingIncomplete, existing.Record);
        }

        var result = this.TryIssue(
            request, now, admissionDeadline, existing.Record.AdmissionExpiresAt, existing.Record.ReservationExpiresAt);
        if (!result.IsIssued)
        {
            return LobbyInvitationIssueResult.Failure(result.Status, existing.Record);
        }

        now = result.Invitation!.CreatedAt;
        this.Release(existing, now, LobbyInvitationReleaseReason.Rotated);
        this.activeByTarget[target] = result.Invitation!.InvitationId;
        this.PruneReleased(now);
        return result;
    }

    internal Task<PrestartInvitationResult> CreateMultiplayerAsync(
        InMemoryMultiplayerRoomRepository rooms, string hostUserId, int maximumHumanPlayers, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        MultiplayerPrestartRules.ValidateCreate(hostUserId, maximumHumanPlayers);
        lock (this.gate)
        {
            return Task.FromResult(rooms.CreateWithInvitation(hostUserId, maximumHumanPlayers, this.GetCurrentTime, room =>
                this.IssueLocked(PrestartInvitationPolicy.Request(room, room.CreatedAt), room.CreatedAt)));
        }
    }

    internal TeamMatchCreationResult CreateTeamMatch(
        TeamMatchLobbyService rooms,
        TeamMatchCreationCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(candidate);

        // Coordinated in-memory operations always acquire the registry lock before
        // the Team Match monitor.
        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            var request = TeamMatchInvitationPolicy.Request(candidate, now);
            if (request is null)
            {
                return new TeamMatchCreationResult(
                    TeamMatchCreationStatus.AllocationFailed);
            }

            var issued = this.IssueLocked(request, now);
            if (!issued.IsIssued)
            {
                return new TeamMatchCreationResult(
                    TeamMatchCreationStatus.AllocationFailed,
                    Invitation: issued);
            }

            if (this.GetCurrentTime() >= candidate.WaitingDeadlineAt)
            {
                this.ReleaseExactTeamMatchLocked(
                    candidate,
                    issued.Invitation!.InvitationId,
                    this.GetCurrentTime());
                return new TeamMatchCreationResult(
                    TeamMatchCreationStatus.AllocationFailed,
                    Invitation: LobbyInvitationIssueResult.Failure(
                        LobbyInvitationIssueStatus.AdmissionClosed));
            }

            try
            {
                var lobby = rooms.PublishRegistryManagedV2(
                    candidate,
                    issued.Invitation!);
                return new TeamMatchCreationResult(
                    TeamMatchCreationStatus.Success,
                    lobby,
                    issued);
            }
            catch
            {
                this.ReleaseExactTeamMatchLocked(
                    candidate,
                    issued.Invitation!.InvitationId,
                    this.GetCurrentTime());
                throw;
            }
        }
    }

    internal Task<PrestartInvitationResult> RotateMultiplayerAsync(
        InMemoryMultiplayerRoomRepository rooms, string roomId, string userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            return Task.FromResult(rooms.RotateInvitation(roomId, userId, room =>
            {
                var now = this.GetCurrentTime();
                if (now >= room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime)
                {
                    return new PrestartInvitationResult(PrestartInvitationStatus.AdmissionClosed);
                }

                var result = this.RotateLocked(PrestartInvitationPolicy.Request(room, now), now, room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime);
                return PrestartInvitationPolicy.ResultFor(room, result);
            }));
        }
    }

    internal Task<PrestartStartResult> BeginMultiplayerStartAsync(
        InMemoryMultiplayerRoomRepository rooms, string roomId, string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            return Task.FromResult(rooms.BeginCoordinated(roomId, userId, room =>
            {
                var now = this.GetCurrentTime();
                var key = new TargetKey(LobbyInvitationMode.Multiplayer, roomId);
                return now < room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime
                    && this.activeByTarget.TryGetValue(key, out var id)
                    && this.invitations[id].Record.IsAdmissionOpen(now)
                    && this.invitations[id].Record.AdmissionExpiresAt == room.CreatedAt + PrestartInvitationPolicy.AdmissionLifetime
                    && this.invitations[id].Record.ReservationExpiresAt is null
                    ? id : null;
            }));
        }
    }

    internal Task<PrestartRoomResult> CancelMultiplayerAsync(
        InMemoryMultiplayerRoomRepository rooms, string roomId, string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            return Task.FromResult(rooms.CancelCoordinated(
                roomId, userId, room => this.ReleaseMultiplayer(room.RoomId, this.GetCurrentTime(), LobbyInvitationReleaseReason.Cancelled)));
        }
    }

    internal Task<int> ExpireMultiplayerAsync(
        InMemoryMultiplayerRoomRepository rooms, int maximumRooms, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PrestartClosurePolicy.ValidateBatchSize(maximumRooms);
        lock (this.gate)
        {
            return Task.FromResult(rooms.ExpireCoordinated(
                maximumRooms, this.GetCurrentTime, (room, now) => this.ReleaseMultiplayer(room.RoomId, now, LobbyInvitationReleaseReason.Expired)));
        }
    }

    internal Task<PrestartRoomStatus> CompleteMultiplayerAsync(
        InMemoryMultiplayerRoomRepository rooms, ActiveMultiplayerGame game, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(game);
        if (!game.RequiresCompletionRelease || !game.Match.IsFinished || game.Match.IsStopped)
        {
            return Task.FromResult(PrestartRoomStatus.LobbyClosed);
        }

        var roomId = game.GameId;
        LobbyInvitationRules.EnsureValidTarget(LobbyInvitationMode.Multiplayer, roomId);
        lock (this.gate)
        {
            return Task.FromResult(rooms.CompleteCoordinated(roomId, () =>
            {
                var target = new TargetKey(LobbyInvitationMode.Multiplayer, roomId);
                var now = this.GetCurrentTime();
                if (!this.activeByTarget.TryGetValue(target, out var id)
                    || !this.invitations[id].Record.IsReserved(now)
                    || this.invitations[id].Record.ReservationExpiresAt is not null
                    || this.invitations[id].Record.AdmissionClosedAt is null)
                {
                    return false;
                }

                this.Release(this.invitations[id], now, LobbyInvitationReleaseReason.Completed);
                return true;
            }));
        }
    }

    private void ReleaseMultiplayer(string roomId, DateTimeOffset now, LobbyInvitationReleaseReason reason)
    {
        var target = new TargetKey(LobbyInvitationMode.Multiplayer, roomId);
        if (this.activeByTarget.TryGetValue(target, out var id))
        {
            this.Release(this.invitations[id], now, reason);
        }
    }

    internal Task<PrestartRoomResult> FinishMultiplayerStartAsync(
        InMemoryMultiplayerRoomRepository rooms, PrestartStartLease lease, bool success, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(lease);
        lock (this.gate)
        {
            return Task.FromResult(rooms.FinishCoordinated(lease, success, () =>
            {
                var now = this.GetCurrentTime();
                var key = new TargetKey(LobbyInvitationMode.Multiplayer, lease.RoomId);
                if (!this.activeByTarget.TryGetValue(key, out var id)
                    || id != lease.InvitationId
                    || !this.invitations[id].Record.IsReserved(now)
                    || this.invitations[id].Record.ReservationExpiresAt is not null
                    || this.invitations[id].Record.AdmissionClosedAt is not null)
                {
                    return false;
                }

                var invitation = this.invitations[id];
                invitation.Record = invitation.Record with { AdmissionClosedAt = now };
                return true;
            }));
        }
    }

    public Task<LobbyInvitationResolution> ResolveByLinkTokenAsync(
        string? linkToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            return Task.FromResult(this.ResolveByLinkToken(linkToken));
        }
    }

    public Task<LobbyInvitationResolution> ResolveByCodeAsync(
        string? code,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            return Task.FromResult(this.ResolveByCode(code));
        }
    }

    /// <summary>Redeems a credential for a user whose identity has already been authenticated by trusted server code.</summary>
    internal Task<PrestartRoomResult> RedeemMultiplayerAsync(
        InMemoryMultiplayerRoomRepository rooms,
        string userId,
        string? credential,
        bool isCode,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        MultiplayerPrestartRules.ValidateUserId(userId);
        // All operations spanning both stores must acquire the registry before the room.
        lock (this.gate)
        {
            var resolution = this.ResolveCredential(credential, isCode);
            if (resolution.Status != LobbyInvitationResolveStatus.Resolved || resolution.Invitation?.Mode != LobbyInvitationMode.Multiplayer)
            {
                return Task.FromResult(new PrestartRoomResult(PrestartRoomStatus.NotFound));
            }

            var invitationId = resolution.Invitation.InvitationId;
            var result = rooms.AdmitWithRevalidation(resolution.Invitation.TargetId, userId, () =>
            {
                var current = this.ResolveCredential(credential, isCode);
                return current.Status == LobbyInvitationResolveStatus.Resolved
                    && current.Invitation?.InvitationId == invitationId
                    && current.Invitation.Mode == LobbyInvitationMode.Multiplayer;
            });
            return Task.FromResult(result);
        }
    }

    internal Task<TeamMatchInvitationAdmissionResult> PreviewTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string userId,
        string? credential,
        bool isCode,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            var resolution = this.ResolveCredential(credential, isCode);
            if (resolution.Status != LobbyInvitationResolveStatus.Resolved
                || resolution.Invitation?.Mode != LobbyInvitationMode.TeamMatch)
            {
                return Task.FromResult(new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.NotFound));
            }

            var invitation = resolution.Invitation;
            return Task.FromResult(rooms.PreviewRegistryManagedV2(
                invitation,
                userId,
                () => this.IsCurrentTeamMatchCredential(
                    invitation,
                    credential,
                    isCode)));
        }
    }

    internal Task<TeamMatchInvitationRotationResult> RotateTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        LobbyInvitationRules.EnsureValidTarget(
            LobbyInvitationMode.TeamMatch,
            matchId);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            return Task.FromResult(rooms.RotateRegistryManagedV2(
                matchId,
                userId,
                lease =>
                {
                    var now = this.GetCurrentTime();
                    var request = TeamMatchInvitationPolicy.RotationRequest(
                        lease,
                        now);
                    if (request is null
                        || !this.IsExactTeamMatchInvitation(lease, now))
                    {
                        return LobbyInvitationIssueResult.Failure(
                            LobbyInvitationIssueStatus.AdmissionClosed);
                    }

                    return this.RotateLocked(
                        request,
                        now,
                        lease.WaitingDeadlineAt);
                }));
        }
    }

    internal Task<TeamMatchInvitationAdmissionResult> AdmitTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string userId,
        string? credential,
        bool isCode,
        int table,
        PlayerPosition seat,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        MultiplayerPrestartRules.ValidateUserId(userId);
        if (!TeamMatchLobbyService.IsValidSeat(table, seat))
        {
            return Task.FromResult(new TeamMatchInvitationAdmissionResult(
                TeamMatchInvitationAdmissionStatus.Invalid,
                Error: "Choose a valid table and compass seat."));
        }

        lock (this.gate)
        {
            var resolution = this.ResolveCredential(credential, isCode);
            if (resolution.Status != LobbyInvitationResolveStatus.Resolved
                || resolution.Invitation?.Mode != LobbyInvitationMode.TeamMatch)
            {
                return Task.FromResult(new TeamMatchInvitationAdmissionResult(
                    TeamMatchInvitationAdmissionStatus.NotFound));
            }

            var invitation = resolution.Invitation;
            return Task.FromResult(rooms.AdmitRegistryManagedV2(
                invitation,
                userId,
                table,
                seat,
                () => this.IsCurrentTeamMatchCredential(
                    invitation,
                    credential,
                    isCode)));
        }
    }

    internal Task<TeamMatchHostResult> AcceptNamedTeamMatchInvitationAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        string invitationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        LobbyInvitationRules.EnsureValidTarget(
            LobbyInvitationMode.TeamMatch,
            matchId);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            var target = new TargetKey(
                    LobbyInvitationMode.TeamMatch,
                    matchId);
            if (!this.activeByTarget.TryGetValue(
                        target,
                        out var activeId)
                    || !this.invitations.TryGetValue(
                        activeId,
                        out var active)
                    || !active.Record.IsAdmissionOpen(now))
            {
                    return Task.FromResult(
                        new TeamMatchHostResult(
                            TeamMatchLobbyStatus.NotFound));
            }

            return Task.FromResult(
                    rooms.AcceptRegistryManagedPrestartInvitation(
                        active.Record,
                        userId,
                        invitationId));
        }
    }

    internal Task<TeamMatchLobbyResult> StartTeamMatchAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        LobbyInvitationRules.EnsureValidTarget(
            LobbyInvitationMode.TeamMatch,
            matchId);
        MultiplayerPrestartRules.ValidateUserId(userId);
        lock (this.gate)
        {
            var begin = rooms.BeginStart(matchId, userId);
            if (begin.Status != TeamMatchLobbyStatus.Success)
            {
                return Task.FromResult(
                    new TeamMatchLobbyResult(
                        begin.Status,
                        Error: begin.Error));
            }

            var lease = begin.Lease!;
            TeamMatchStartCandidate? candidate = null;
            var registryConfirmed = false;
            var unresolved = false;
            try
            {
                try
                {
                    candidate = rooms.ConstructStart(lease);
                }
                catch
                {
                    throw new InvalidOperationException(
                        "The Team Match game could not be constructed.");
                }
                if (candidate is null)
                {
                    rooms.RollbackStart(lease);
                    return Task.FromResult(
                        new TeamMatchLobbyResult(
                            TeamMatchLobbyStatus.Conflict,
                            Error: "The Team Match start attempt is no longer owned."));
                }

                var key = new TargetKey(
                    LobbyInvitationMode.TeamMatch,
                    matchId);
                var now = this.GetCurrentTime();
                if (!this.activeByTarget.TryGetValue(
                        key,
                        out var activeId)
                    || activeId != lease.InvitationId
                    || !this.invitations.TryGetValue(
                        activeId,
                        out var current))
                {
                    if (lease.IsRecovery)
                    {
                        unresolved = true;
                        rooms.MarkStartUnresolved(lease);
                        return Task.FromResult(
                            new TeamMatchLobbyResult(
                                TeamMatchLobbyStatus.Conflict,
                                Error: "The Team Match invitation identity is unavailable."));
                    }

                    rooms.RollbackStart(lease);
                    return Task.FromResult(
                        new TeamMatchLobbyResult(
                            TeamMatchLobbyStatus.Conflict,
                            Error: "The Team Match invitation identity is unavailable."));
                }

                var record = current.Record;
                var identityMatches =
                    record.Mode == LobbyInvitationMode.TeamMatch
                    && record.TargetId == matchId
                    && record.OwnerGeneration == lease.OwnerGeneration
                    && record.AdmissionExpiresAt == lease.WaitingDeadlineAt
                    && record.ReservationExpiresAt is null;
                if (!identityMatches)
                {
                    if (lease.IsRecovery)
                    {
                        unresolved = true;
                        rooms.MarkStartUnresolved(lease);
                        return Task.FromResult(
                            new TeamMatchLobbyResult(
                                TeamMatchLobbyStatus.Conflict,
                                Error: "The Team Match invitation identity is unexpected."));
                    }

                    rooms.RollbackStart(lease);
                    return Task.FromResult(
                        new TeamMatchLobbyResult(
                            TeamMatchLobbyStatus.Conflict,
                            Error: "The Team Match invitation identity is unexpected."));
                }

                if (lease.IsRecovery
                    && record.AdmissionClosedAt is not null)
                {
                    registryConfirmed = true;
                    var recovered = rooms.PublishStarted(lease);
                    if (recovered.Status
                        != TeamMatchLobbyStatus.Success)
                    {
                        unresolved = true;
                        throw new InvalidOperationException(
                            "The Team Match start recovery could not be published.");
                    }

                    return Task.FromResult(recovered);
                }

                if (now >= lease.WaitingDeadlineAt
                    || lease.InvitationId is null
                    || lease.OwnerGeneration is null
                    || !record.IsReserved(now)
                    || record.AdmissionClosedAt is not null)
                {
                    rooms.RollbackStart(lease);
                    return Task.FromResult(
                        new TeamMatchLobbyResult(
                            TeamMatchLobbyStatus.Conflict,
                            Error: "The Team Match invitation is unavailable for start."));
                }

                current.Record = record with
                {
                    AdmissionClosedAt = now,
                };
                registryConfirmed = true;
                var published = rooms.PublishStarted(lease);
                if (published.Status
                    != TeamMatchLobbyStatus.Success)
                {
                    unresolved = true;
                    throw new InvalidOperationException(
                        "The Team Match start could not be published.");
                }

                return Task.FromResult(published);
            }
            catch
            {
                if (!registryConfirmed && !unresolved)
                {
                    rooms.RollbackStart(lease);
                }
                else if (unresolved)
                {
                    rooms.MarkStartUnresolved(lease);
                }

                throw;
            }
        }
    }

    internal Task<TeamMatchTerminalResult> ReleaseTeamMatchTerminalAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var terminal = rooms.GetTerminalRelease(matchId);
        return terminal.Release is null
            ? Task.FromResult(terminal)
            : this.ReleaseTeamMatchTerminalAsync(
                rooms,
                terminal,
                cancellationToken);
    }

    internal Task<TeamMatchTerminalResult> ReleaseTeamMatchTerminalAsync(
        TeamMatchLobbyService rooms,
        TeamMatchTerminalResult terminal,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(terminal);
        var release = terminal.Release
            ?? throw new ArgumentException(
                "A terminal release identity is required.",
                nameof(terminal));
        lock (this.gate)
        {
            if (!this.invitations.TryGetValue(
                    release.InvitationId,
                    out var stored)
                || stored.Record.Mode != LobbyInvitationMode.TeamMatch
                || stored.Record.TargetId != release.MatchId
                || stored.Record.OwnerGeneration != release.OwnerGeneration)
            {
                return Task.FromResult(
                    terminal with
                    {
                        Status = TeamMatchTerminalStatus.Conflict,
                        Error = "The Team Match invitation identity is unexpected.",
                    });
            }

            if (stored.Record.ReleasedAt is not null)
            {
                if (stored.Record.ReleaseReason != release.Reason)
                {
                    return Task.FromResult(
                        terminal with
                        {
                            Status = TeamMatchTerminalStatus.Conflict,
                            Error = "The Team Match invitation was released for another reason.",
                        });
                }

                rooms.AcknowledgeTerminalRelease(release);
                return Task.FromResult(terminal);
            }

            var target = new TargetKey(
                LobbyInvitationMode.TeamMatch,
                release.MatchId);
            if (!this.activeByTarget.TryGetValue(
                    target,
                    out var activeId)
                || activeId != stored.Record.InvitationId)
            {
                return Task.FromResult(
                    terminal with
                    {
                        Status = TeamMatchTerminalStatus.Conflict,
                        Error = "The Team Match invitation is not actively owned.",
                    });
            }

            this.Release(
                stored,
                this.GetCurrentTime(),
                release.Reason);
            rooms.AcknowledgeTerminalRelease(release);
            return Task.FromResult(terminal);
        }
    }

    internal Task<TeamMatchLobbyResult> ReconcileTeamMatchStartAsync(
        TeamMatchLobbyService rooms,
        string matchId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            var claimed = rooms.ClaimUnresolvedStart(matchId);
            if (claimed.Status != TeamMatchLobbyStatus.Success)
            {
                return Task.FromResult(
                    new TeamMatchLobbyResult(
                        claimed.Status,
                        Error: claimed.Error));
            }

            var lease = claimed.Lease!;
            try
            {
                var key = new TargetKey(
                    LobbyInvitationMode.TeamMatch,
                    matchId);
                if (!this.activeByTarget.TryGetValue(
                        key,
                        out var invitationId)
                    || invitationId != lease.InvitationId
                    || !this.invitations.TryGetValue(
                        invitationId,
                        out var stored)
                    || !MatchesTeamMatchInvitation(
                        stored.Record,
                        invitationId,
                        lease.MatchId,
                        lease.OwnerGeneration,
                        lease.WaitingDeadlineAt))
                {
                    rooms.MarkStartUnresolved(lease);
                    return Task.FromResult(
                        new TeamMatchLobbyResult(
                            TeamMatchLobbyStatus.Conflict,
                            Error: "The Team Match start identity is unresolved."));
                }

                if (stored.Record.AdmissionClosedAt is not null)
                {
                    var published = rooms.PublishStarted(lease);
                    return Task.FromResult(published);
                }

                rooms.RollbackStart(lease);
                return Task.FromResult(
                    new TeamMatchLobbyResult(
                        TeamMatchLobbyStatus.Success));
            }
            finally
            {
                rooms.MarkStartUnresolved(lease);
                rooms.RelinquishStartExecution(lease);
            }
        }
    }

    internal Task<TeamMatchInvitationRotationResult>
        ReconcileTeamMatchRotationAsync(
            TeamMatchLobbyService rooms,
            string matchId,
            CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            var claimed = rooms.ClaimUnresolvedRotation(matchId);
            var lease = claimed.Lease;
            if (lease is null)
            {
                return Task.FromResult(claimed);
            }

            try
            {
                var key = new TargetKey(
                    LobbyInvitationMode.TeamMatch,
                    lease.MatchId);
                if (!this.activeByTarget.TryGetValue(
                        key,
                        out var invitationId)
                    || !this.invitations.TryGetValue(
                        invitationId,
                        out var stored)
                    || !MatchesTeamMatchInvitation(
                        stored.Record,
                        invitationId,
                        lease.MatchId,
                        lease.OwnerGeneration,
                        lease.WaitingDeadlineAt)
                    || invitationId != lease.InvitationId
                        && invitationId != lease.CandidateInvitationId)
                {
                    rooms.MarkRegistryManagedV2RotationUnresolved(
                        lease);
                    return Task.FromResult(
                        new TeamMatchInvitationRotationResult(
                            TeamMatchInvitationRotationStatus.Conflict,
                            Error: "The Team Match rotation identity is unresolved."));
                }

                if (invitationId == lease.CandidateInvitationId)
                {
                    return Task.FromResult(
                        rooms.CompleteRegistryManagedV2Rotation(
                            lease,
                            invitationId)
                            ? new TeamMatchInvitationRotationResult(
                                TeamMatchInvitationRotationStatus.Success)
                            : new TeamMatchInvitationRotationResult(
                                TeamMatchInvitationRotationStatus.Conflict));
                }

                rooms.RollbackRegistryManagedV2Rotation(lease);
                return Task.FromResult(
                    new TeamMatchInvitationRotationResult(
                        TeamMatchInvitationRotationStatus.Success));
            }
            finally
            {
                rooms.MarkRegistryManagedV2RotationUnresolved(lease);
                rooms.RelinquishRegistryManagedV2RotationExecution(lease);
            }
        }
    }

    private static bool MatchesTeamMatchInvitation(
        LobbyInvitationRecord invitation,
        Guid invitationId,
        string matchId,
        string? ownerGeneration,
        DateTimeOffset? waitingDeadlineAt) =>
        invitation.InvitationId == invitationId
        && invitation.Mode == LobbyInvitationMode.TeamMatch
        && string.Equals(
            invitation.TargetId,
            matchId,
            StringComparison.Ordinal)
        && string.Equals(
            invitation.OwnerGeneration,
            ownerGeneration,
            StringComparison.Ordinal)
        && invitation.AdmissionExpiresAt == waitingDeadlineAt
        && invitation.ReservationExpiresAt is null;

    internal Task<LobbyInvitationRecord?> FindInvitationByIdForAuditAsync(
        Guid invitationId)
    {
        lock (this.gate)
        {
            return Task.FromResult<LobbyInvitationRecord?>(
                this.invitations.TryGetValue(
                    invitationId,
                    out var invitation)
                    ? invitation.Record
                    : null);
        }
    }

    public Task<LobbyInvitationRecord?> FindActiveAsync(
        LobbyInvitationMode mode,
        string targetId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(mode, targetId);
        lock (this.gate)
        {
            var target = new TargetKey(mode, targetId);
            var now = this.GetCurrentTime();
            if (this.activeByTarget.TryGetValue(target, out var invitationId)
                && this.invitations[invitationId].Record.IsReserved(now))
            {
                return Task.FromResult<LobbyInvitationRecord?>(this.invitations[invitationId].Record);
            }

            return Task.FromResult<LobbyInvitationRecord?>(null);
        }
    }

    public Task<LobbyInvitationRecord?> CloseAdmissionAsync(
        LobbyInvitationMode mode,
        string targetId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidTarget(mode, targetId);
        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            this.ExpireDue(now);
            var target = new TargetKey(mode, targetId);
            if (!this.activeByTarget.TryGetValue(target, out var invitationId))
            {
                return Task.FromResult<LobbyInvitationRecord?>(null);
            }

            var invitation = this.invitations[invitationId];
            if (invitation.Record.AdmissionClosedAt is null)
            {
                invitation.Record = invitation.Record with { AdmissionClosedAt = now };
            }

            return Task.FromResult<LobbyInvitationRecord?>(invitation.Record);
        }
    }

    public Task<bool> ReleaseAsync(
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

        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            this.ExpireDue(now);
            var target = new TargetKey(mode, targetId);
            if (!this.activeByTarget.TryGetValue(target, out var invitationId))
            {
                return Task.FromResult(false);
            }

            this.Release(this.invitations[invitationId], now, reason);
            this.PruneReleased(now);
            return Task.FromResult(true);
        }
    }

    public Task<int> ExpireDueAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            return Task.FromResult(this.ExpireDue(this.GetCurrentTime()));
        }
    }

    public Task<int> ReleaseOrphanedAsync(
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

        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            this.ExpireDue(now);
            var orphaned = this.invitations.Values
                .Where(invitation =>
                    invitation.Record.Mode == mode
                    && invitation.Record.OwnerGeneration is not null
                    && invitation.Record.OwnerGeneration != keepOwnerGeneration
                    && invitation.Record.IsReserved(now))
                .ToArray();
            foreach (var invitation in orphaned)
            {
                this.Release(invitation, now, LobbyInvitationReleaseReason.Orphaned);
            }

            this.PruneReleased(now);
            return Task.FromResult(orphaned.Length);
        }
    }

    private LobbyInvitationResolution ResolveCredential(string? credential, bool isCode) =>
        isCode ? this.ResolveByCode(credential) : this.ResolveByLinkToken(credential);

    private bool IsCurrentTeamMatchCredential(
        LobbyInvitationRecord expected,
        string? credential,
        bool isCode)
    {
        var current = this.ResolveCredential(credential, isCode);
        return current.Status == LobbyInvitationResolveStatus.Resolved
            && current.Invitation is { } invitation
            && invitation.InvitationId == expected.InvitationId
            && invitation.Mode == LobbyInvitationMode.TeamMatch
            && string.Equals(
                invitation.TargetId,
                expected.TargetId,
                StringComparison.Ordinal)
            && string.Equals(
                invitation.OwnerGeneration,
                expected.OwnerGeneration,
                StringComparison.Ordinal)
            && invitation.AdmissionExpiresAt == expected.AdmissionExpiresAt;
    }

    private bool IsExactTeamMatchInvitation(
        TeamMatchInvitationRotationLease lease,
        DateTimeOffset now)
    {
        var target = new TargetKey(
            LobbyInvitationMode.TeamMatch,
            lease.MatchId);
        return this.activeByTarget.TryGetValue(target, out var invitationId)
            && invitationId == lease.InvitationId
            && this.invitations.TryGetValue(invitationId, out var stored)
            && stored.Record.InvitationId == lease.InvitationId
            && stored.Record.Mode == LobbyInvitationMode.TeamMatch
            && string.Equals(
                stored.Record.TargetId,
                lease.MatchId,
                StringComparison.Ordinal)
            && string.Equals(
                stored.Record.OwnerGeneration,
                lease.OwnerGeneration,
                StringComparison.Ordinal)
            && stored.Record.AdmissionExpiresAt == lease.WaitingDeadlineAt
            && stored.Record.IsAdmissionOpen(now);
    }

    private LobbyInvitationResolution ResolveByLinkToken(string? linkToken)
    {
        if (!LobbyInvitationCredentials.IsWellFormedLinkToken(linkToken))
        {
            return LobbyInvitationResolution.NotFound;
        }

        var verifierId = Convert.ToHexString(LobbyInvitationCredentials.ComputeLinkTokenVerifier(linkToken));
        var now = this.GetCurrentTime();
        if (!this.activeByLinkVerifier.TryGetValue(verifierId, out var invitationId))
        {
            return LobbyInvitationResolution.NotFound;
        }

        var record = this.invitations[invitationId].Record;
        if (!record.IsReserved(now))
        {
            return LobbyInvitationResolution.NotFound;
        }

        return record.IsAdmissionOpen(now)
            ? new LobbyInvitationResolution(LobbyInvitationResolveStatus.Resolved, record)
            : new LobbyInvitationResolution(LobbyInvitationResolveStatus.AdmissionClosed, record);
    }

    private LobbyInvitationResolution ResolveByCode(string? code)
    {
        if (!LobbyInvitationCredentials.IsWellFormedCode(code))
        {
            return LobbyInvitationResolution.NotFound;
        }

        var now = this.GetCurrentTime();
        if (!this.HasCompleteKeyRing(now))
        {
            return LobbyInvitationResolution.NotFound;
        }

        StoredInvitation? found = null;
        foreach (var invitation in this.invitations.Values)
        {
            if (!invitation.Record.IsReserved(now))
            {
                continue;
            }

            var verifier = this.settings.KeyRing.TryComputeCodeVerifier(invitation.Record.CodeKeyId, code);
            if (verifier is null)
            {
                return LobbyInvitationResolution.NotFound;
            }

            if (LobbyInvitationCredentials.VerifiersEqual(verifier, invitation.CodeVerifier))
            {
                if (found is not null)
                {
                    return LobbyInvitationResolution.NotFound;
                }

                found = invitation;
            }
        }

        if (found is null)
        {
            return LobbyInvitationResolution.NotFound;
        }

        return found.Record.IsAdmissionOpen(now)
            ? new LobbyInvitationResolution(LobbyInvitationResolveStatus.Resolved, found.Record)
            : new LobbyInvitationResolution(LobbyInvitationResolveStatus.AdmissionClosed, found.Record);
    }

    private LobbyInvitationIssueResult TryIssue(
        LobbyInvitationRequest request,
        DateTimeOffset now,
        DateTimeOffset? admissionDeadline = null,
        DateTimeOffset? previousAdmissionDeadline = null,
        DateTimeOffset? previousReservationDeadline = null)
    {
        var lifetimes = request.Lifetimes ?? this.settings.DefaultLifetimes;
        var target = new TargetKey(request.Mode, request.TargetId);
        for (var attempt = 0; attempt < this.settings.MaxAllocationAttempts; attempt++)
        {
            var candidate = LobbyInvitationCredentials.CreateCandidate(this.settings.KeyRing, this.random);
            var tokenVerifierId = Convert.ToHexString(candidate.LinkTokenVerifier);
            if (this.usedLinkVerifiers.Contains(tokenVerifierId)
                || !this.IsCodeAvailable(candidate, now))
            {
                continue;
            }

            if (admissionDeadline is { } deadline)
            {
                now = this.GetCurrentTime();
                if (now >= deadline
                    || (previousAdmissionDeadline is { } previous && now >= previous)
                    || (previousReservationDeadline is { } reservation && now >= reservation))
                {
                    return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.AdmissionClosed);
                }

                lifetimes = new LobbyInvitationLifetimes(deadline - now, null);
            }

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
            var stored = new StoredInvitation(record, candidate, tokenVerifierId, request.CodeReuseQuarantine);
            this.invitations.Add(record.InvitationId, stored);
            this.activeByTarget[target] = record.InvitationId;
            this.usedLinkVerifiers.Add(tokenVerifierId);
            this.activeByLinkVerifier.Add(tokenVerifierId, record.InvitationId);
            return LobbyInvitationIssueResult.Success(record, candidate.LinkToken, candidate.Code);
        }

        return LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.Exhausted);
    }

    private bool IsCodeAvailable(
        LobbyInvitationCandidate candidate,
        DateTimeOffset now)
    {
        foreach (var existing in this.invitations.Values)
        {
            if (!this.IsCodeUnavailable(existing, now))
            {
                continue;
            }

            var candidateVerifier = this.settings.KeyRing.TryComputeCodeVerifier(
                existing.Record.CodeKeyId,
                candidate.Code);
            if (candidateVerifier is null)
            {
                return false;
            }

            if (LobbyInvitationCredentials.VerifiersEqual(candidateVerifier, existing.CodeVerifier))
            {
                return false;
            }
        }

        return true;
    }

    private bool HasCompleteKeyRing(DateTimeOffset now)
    {
        foreach (var invitation in this.invitations.Values)
        {
            if (!this.IsCodeUnavailable(invitation, now))
            {
                continue;
            }

            if (!this.settings.KeyRing.IsAccepted(invitation.Record.CodeKeyId))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsCodeUnavailable(StoredInvitation invitation, DateTimeOffset now)
    {
        var record = invitation.Record;
        if (record.IsReserved(now))
        {
            return true;
        }

        var quarantine = invitation.CodeReuseQuarantine ?? this.settings.CodeReuseQuarantine;
        return record.ReleasedAt is { } releasedAt
            && quarantine > TimeSpan.Zero
            && LobbyInvitationRules.ExpiresAt(releasedAt, quarantine) is { } quarantineExpiresAt
            && quarantineExpiresAt > now;
    }

    private bool ReleaseExactTeamMatchLocked(
        TeamMatchCreationCandidate candidate,
        Guid invitationId,
        DateTimeOffset now)
    {
        var target = new TargetKey(
            LobbyInvitationMode.TeamMatch,
            candidate.MatchId);
        if (!this.activeByTarget.TryGetValue(target, out var activeId)
            || activeId != invitationId
            || !this.invitations.TryGetValue(activeId, out var invitation)
            || invitation.Record.InvitationId != invitationId
            || !string.Equals(
                invitation.Record.OwnerGeneration,
                candidate.OwnerGeneration,
                StringComparison.Ordinal)
            || !invitation.Record.IsReserved(now))
        {
            return false;
        }

        this.Release(invitation, now, LobbyInvitationReleaseReason.Cancelled);
        this.PruneReleased(now);
        return true;
    }

    private int ExpireDue(DateTimeOffset now)
    {
        var expired = this.invitations.Values
            .Where(invitation =>
                invitation.Record.ReleasedAt is null
                && invitation.Record.ReservationExpiresAt is { } reservationExpiresAt
                && reservationExpiresAt <= now)
            .ToArray();
        foreach (var invitation in expired)
        {
            this.Release(invitation, invitation.Record.ReservationExpiresAt!.Value, LobbyInvitationReleaseReason.Expired);
        }

        this.PruneReleased(now);
        return expired.Length;
    }

    private void Release(StoredInvitation invitation, DateTimeOffset releasedAt, LobbyInvitationReleaseReason reason)
    {
        invitation.Record = invitation.Record with { ReleasedAt = releasedAt, ReleaseReason = reason };
        var target = new TargetKey(invitation.Record.Mode, invitation.Record.TargetId);
        if (this.activeByTarget.TryGetValue(target, out var activeId)
            && activeId == invitation.Record.InvitationId)
        {
            this.activeByTarget.Remove(target);
        }

        if (this.activeByLinkVerifier.TryGetValue(invitation.LinkVerifierId, out var linkInvitationId)
            && linkInvitationId == invitation.Record.InvitationId)
        {
            this.activeByLinkVerifier.Remove(invitation.LinkVerifierId);
        }
    }

    private void PruneReleased(DateTimeOffset now)
    {
        var expiredHistory = this.invitations.Values
            .Where(invitation =>
                invitation.Record.ReleasedAt is not null
                && !this.IsCodeUnavailable(invitation, now))
            .Select(invitation => invitation.Record.InvitationId)
            .ToArray();
        foreach (var invitationId in expiredHistory)
        {
            this.invitations.Remove(invitationId);
        }
    }

    private DateTimeOffset GetCurrentTime() =>
        LobbyInvitationRules.TruncateToMicroseconds(this.utcNow());

    private readonly record struct TargetKey(LobbyInvitationMode Mode, string TargetId);

    private sealed class StoredInvitation
    {
        public StoredInvitation(
            LobbyInvitationRecord record,
            LobbyInvitationCandidate candidate,
            string linkVerifierId,
            TimeSpan? codeReuseQuarantine)
        {
            this.Record = record;
            this.LinkVerifierId = linkVerifierId;
            this.CodeVerifier = (byte[])candidate.CodeVerifier.Clone();
            this.CodeReuseQuarantine = codeReuseQuarantine;
        }

        public LobbyInvitationRecord Record { get; set; }

        public string LinkVerifierId { get; }

        public byte[] CodeVerifier { get; }

        public TimeSpan? CodeReuseQuarantine { get; }
    }
}

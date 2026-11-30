namespace Belot.WebApi;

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
        var target = new TargetKey(request.Mode, request.TargetId);

        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            this.ExpireDue(now);
            if (this.activeByTarget.TryGetValue(target, out var activeId))
            {
                return Task.FromResult(LobbyInvitationIssueResult.Failure(
                    LobbyInvitationIssueStatus.AlreadyActive,
                    this.invitations[activeId].Record));
            }

            if (!this.HasCompleteKeyRing(now))
            {
                return Task.FromResult(LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.KeyRingIncomplete));
            }

            var result = this.TryIssue(request, now);
            return Task.FromResult(result);
        }
    }

    public Task<LobbyInvitationIssueResult> RotateAsync(
        LobbyInvitationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LobbyInvitationRules.EnsureValidRequest(request);
        var target = new TargetKey(request.Mode, request.TargetId);

        lock (this.gate)
        {
            var now = this.GetCurrentTime();
            this.ExpireDue(now);
            if (!this.activeByTarget.TryGetValue(target, out var activeId))
            {
                return Task.FromResult(LobbyInvitationIssueResult.Failure(LobbyInvitationIssueStatus.NotFound));
            }

            var existing = this.invitations[activeId];
            if (!existing.Record.IsAdmissionOpen(now))
            {
                return Task.FromResult(LobbyInvitationIssueResult.Failure(
                    LobbyInvitationIssueStatus.AdmissionClosed,
                    existing.Record));
            }

            if (!this.HasCompleteKeyRing(now))
            {
                return Task.FromResult(LobbyInvitationIssueResult.Failure(
                    LobbyInvitationIssueStatus.KeyRingIncomplete,
                    existing.Record));
            }

            var result = this.TryIssue(request, now);
            if (!result.IsIssued)
            {
                return Task.FromResult(LobbyInvitationIssueResult.Failure(result.Status, existing.Record));
            }

            this.Release(existing, now, LobbyInvitationReleaseReason.Rotated);
            var replacement = this.invitations[result.Invitation!.InvitationId];
            this.activeByTarget[target] = replacement.Record.InvitationId;
            this.PruneReleased(now);
            return Task.FromResult(result);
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
        DateTimeOffset now)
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
            var stored = new StoredInvitation(record, candidate, tokenVerifierId);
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
            if (!this.IsCodeUnavailable(existing.Record, now))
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
            if (!this.IsCodeUnavailable(invitation.Record, now))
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

    private bool IsCodeUnavailable(LobbyInvitationRecord record, DateTimeOffset now)
    {
        if (record.IsReserved(now))
        {
            return true;
        }

        return record.ReleasedAt is { } releasedAt
            && this.settings.CodeReuseQuarantine > TimeSpan.Zero
            && LobbyInvitationRules.ExpiresAt(releasedAt, this.settings.CodeReuseQuarantine) is { } quarantineExpiresAt
            && quarantineExpiresAt > now;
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
                && !this.IsCodeUnavailable(invitation.Record, now))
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
            string linkVerifierId)
        {
            this.Record = record;
            this.LinkVerifierId = linkVerifierId;
            this.CodeVerifier = (byte[])candidate.CodeVerifier.Clone();
        }

        public LobbyInvitationRecord Record { get; set; }

        public string LinkVerifierId { get; }

        public byte[] CodeVerifier { get; }
    }
}

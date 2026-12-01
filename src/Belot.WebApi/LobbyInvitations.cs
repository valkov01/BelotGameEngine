namespace Belot.WebApi;

using System.Diagnostics.CodeAnalysis;
using System.Text;

/// <summary>
/// The game mode that owns an invitation. Stored by name, so the names must not change.
/// Classic Multiplayer and Team Matches share one registry and therefore one numeric code space.
/// </summary>
internal enum LobbyInvitationMode
{
    Multiplayer,
    TeamMatch,
}

/// <summary>Why an invitation stopped reserving its numeric code. Stored by name, so the names must not change.</summary>
internal enum LobbyInvitationReleaseReason
{
    /// <summary>The owner withdrew the invitation.</summary>
    Revoked,

    /// <summary>A newer invitation for the same target replaced it.</summary>
    Rotated,

    /// <summary>The match finished.</summary>
    Completed,

    /// <summary>The lobby or match was cancelled before it finished.</summary>
    Cancelled,

    /// <summary>The reservation lifetime ran out.</summary>
    Expired,

    /// <summary>The target no longer exists (for example a process-local Team Match lost in a restart).</summary>
    Orphaned,
}

/// <summary>
/// One invitation as stored, without its credential verifiers. A record is <em>reserved</em> from issue until it is
/// released or its reservation runs out: only then does it own its numeric code. Ordinary <em>admission</em>
/// (resolving a link or code to the target) is a shorter window inside the reservation: it ends when it is closed
/// (the match starts) or its own lifetime runs out, while the code stays reserved.
/// </summary>
internal sealed record LobbyInvitationRecord(
    Guid InvitationId,
    LobbyInvitationMode Mode,
    string TargetId,
    string? OwnerGeneration,
    string CodeKeyId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? AdmissionExpiresAt,
    DateTimeOffset? ReservationExpiresAt,
    DateTimeOffset? AdmissionClosedAt,
    DateTimeOffset? ReleasedAt,
    LobbyInvitationReleaseReason? ReleaseReason)
{
    public bool IsReserved(DateTimeOffset now) =>
        this.ReleasedAt is null && (this.ReservationExpiresAt is null || this.ReservationExpiresAt > now);

    public bool IsAdmissionOpen(DateTimeOffset now) =>
        this.IsReserved(now)
        && this.AdmissionClosedAt is null
        && (this.AdmissionExpiresAt is null || this.AdmissionExpiresAt > now);

    // The target id names a private lobby; the generated ToString must not put it into logs.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InvitationId = ").Append(this.InvitationId).Append(", Mode = ").Append(this.Mode);
        return true;
    }
}

/// <summary>
/// The lifetimes of one invitation. A <c>null</c> member means no time-based expiry, and the reservation must not
/// end before the admission window does. Nothing here is a product default: the values come from configuration or
/// from the caller.
/// </summary>
internal readonly record struct LobbyInvitationLifetimes(TimeSpan? Admission, TimeSpan? Reservation);

/// <summary>
/// Asks to issue (or, for rotation, replace) the invitation of one target.
/// <see cref="Lifetimes"/> <c>null</c> means the configured defaults; a value replaces them as a whole.
/// <see cref="OwnerGeneration"/> optionally names the process generation that owns a process-local target, so that
/// invitations of a lost generation can be released in bulk. <see cref="CodeReuseQuarantine"/> overrides the
/// configured quarantine for this invitation.
/// </summary>
internal sealed record LobbyInvitationRequest(
    LobbyInvitationMode Mode,
    string TargetId,
    string? OwnerGeneration = null,
    LobbyInvitationLifetimes? Lifetimes = null,
    TimeSpan? CodeReuseQuarantine = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Mode = ").Append(this.Mode);
        return true;
    }
}

internal enum LobbyInvitationIssueStatus
{
    /// <summary>A new invitation exists (also the result of a rotation).</summary>
    Issued,

    /// <summary>The target already has an active invitation, whose credentials cannot be shown again.</summary>
    AlreadyActive,

    /// <summary>Rotation found no active invitation for the target.</summary>
    NotFound,

    /// <summary>Rotation was refused because ordinary admission is closed.</summary>
    AdmissionClosed,

    /// <summary>No free numeric code was found within the bounded number of attempts.</summary>
    Exhausted,

    /// <summary>
    /// A reserved or quarantined code was issued under a key that is no longer configured, so uniqueness cannot be
    /// guaranteed and nothing is allocated.
    /// </summary>
    KeyRingIncomplete,
}

/// <summary>
/// The outcome of an issue or rotation. When <see cref="IsIssued"/> it carries the plaintext credentials, which exist
/// only here and in the caller: they are never stored and are not part of <see cref="ToString"/>.
/// </summary>
internal sealed class LobbyInvitationIssueResult
{
    private LobbyInvitationIssueResult(
        LobbyInvitationIssueStatus status,
        LobbyInvitationRecord? invitation,
        string? linkToken,
        string? code)
    {
        this.Status = status;
        this.Invitation = invitation;
        this.LinkToken = linkToken;
        this.Code = code;
    }

    public LobbyInvitationIssueStatus Status { get; }

    /// <summary>The new invitation, or for <see cref="LobbyInvitationIssueStatus.AlreadyActive"/> and <see cref="LobbyInvitationIssueStatus.AdmissionClosed"/> the existing one.</summary>
    public LobbyInvitationRecord? Invitation { get; }

    /// <summary>The opaque link token (43 base64url characters); only when issued.</summary>
    public string? LinkToken { get; }

    /// <summary>The six-digit numeric code, leading zeros included; only when issued.</summary>
    public string? Code { get; }

    public bool IsIssued => this.Status == LobbyInvitationIssueStatus.Issued;

    public static LobbyInvitationIssueResult Success(LobbyInvitationRecord invitation, string linkToken, string code) =>
        new(LobbyInvitationIssueStatus.Issued, invitation, linkToken, code);

    public static LobbyInvitationIssueResult Failure(LobbyInvitationIssueStatus status, LobbyInvitationRecord? existing = null)
    {
        if (status == LobbyInvitationIssueStatus.Issued)
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        return new(status, existing, null, null);
    }

    public override string ToString() => $"{nameof(LobbyInvitationIssueResult)} {this.Status}";
}

internal enum LobbyInvitationResolveStatus
{
    /// <summary>The credential names an invitation whose admission is open.</summary>
    Resolved,

    /// <summary>The invitation is still reserved but ordinary admission has ended (the match started, or the admission lifetime ran out).</summary>
    AdmissionClosed,

    /// <summary>Unknown, malformed, released, expired or replaced: indistinguishable on purpose.</summary>
    NotFound,
}

internal sealed record LobbyInvitationResolution(LobbyInvitationResolveStatus Status, LobbyInvitationRecord? Invitation)
{
    public static LobbyInvitationResolution NotFound { get; } = new(LobbyInvitationResolveStatus.NotFound, null);
}

/// <summary>
/// The shared invitation registry of classic Multiplayer and Team Matches: one lifecycle, one authenticated-redemption
/// primitive for links, QR codes (the same link) and six-digit codes.
/// <para>
/// A link token and a numeric code are independent random credentials of one invitation; only verifiers are stored.
/// The registry guarantees that an active numeric code belongs to exactly one invitation across both modes, and that a
/// link token can never resolve to another target after its numeric code has been reused.
/// </para>
/// <para>
/// The standalone interface operations are atomic within this registry's store only, not with the owning lobby.
/// Callers must not use a separately resolved credential as admission authorization; provider-specific internal
/// redemption operations coordinate the invitation and classic Multiplayer prestart room.
/// </para>
/// <para>Arguments that can never be valid (malformed ids, undefined modes, impossible lifetimes) throw; every expected outcome is a status.</para>
/// </summary>
internal interface ILobbyInvitationRegistry
{
    /// <summary>
    /// Issues the first invitation of a target: <see cref="LobbyInvitationIssueStatus.Issued"/>,
    /// <see cref="LobbyInvitationIssueStatus.AlreadyActive"/> (nothing changes), <see cref="LobbyInvitationIssueStatus.Exhausted"/>
    /// or <see cref="LobbyInvitationIssueStatus.KeyRingIncomplete"/>.
    /// </summary>
    Task<LobbyInvitationIssueResult> IssueAsync(LobbyInvitationRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces the active invitation of a target with a new one: both credentials change and the old
    /// token and code stop working at once. Refused once admission is closed.
    /// </summary>
    Task<LobbyInvitationIssueResult> RotateAsync(LobbyInvitationRequest request, CancellationToken cancellationToken = default);

    /// <summary>Resolves a link token. Anything but exactly an issued, still-reserved token is <see cref="LobbyInvitationResolveStatus.NotFound"/>.</summary>
    Task<LobbyInvitationResolution> ResolveByLinkTokenAsync(string? linkToken, CancellationToken cancellationToken = default);

    /// <summary>Resolves a six-digit code (strictly six ASCII digits; no trimming).</summary>
    Task<LobbyInvitationResolution> ResolveByCodeAsync(string? code, CancellationToken cancellationToken = default);

    /// <summary>The reserved invitation of a target, if any.</summary>
    Task<LobbyInvitationRecord?> FindActiveAsync(LobbyInvitationMode mode, string targetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends ordinary admission (the match started) while the numeric code stays reserved. Idempotent and one-way.
    /// Returns the invitation, or <c>null</c> when the target has no reserved invitation.
    /// </summary>
    Task<LobbyInvitationRecord?> CloseAdmissionAsync(LobbyInvitationMode mode, string targetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the target's invitation so its code can be reused (after the configured quarantine).
    /// <paramref name="reason"/> must be <see cref="LobbyInvitationReleaseReason.Revoked"/>,
    /// <see cref="LobbyInvitationReleaseReason.Completed"/> or <see cref="LobbyInvitationReleaseReason.Cancelled"/>.
    /// Returns whether a reserved invitation was released.
    /// </summary>
    Task<bool> ReleaseAsync(LobbyInvitationMode mode, string targetId, LobbyInvitationReleaseReason reason, CancellationToken cancellationToken = default);

    /// <summary>Releases every invitation whose reservation has run out. Every mutating operation also does this first.</summary>
    Task<int> ExpireDueAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the invitations of <paramref name="mode"/> that were issued under another owner generation, for
    /// process-local targets that did not survive a restart. Invitations without a generation are never touched.
    /// </summary>
    Task<int> ReleaseOrphanedAsync(LobbyInvitationMode mode, string keepOwnerGeneration, CancellationToken cancellationToken = default);
}

/// <summary>A storage invariant was violated. The message names at most a constraint, never row contents (they hold verifiers).</summary>
internal sealed class LobbyInvitationStorageException : InvalidOperationException
{
    public LobbyInvitationStorageException(string message)
        : base(message)
    {
    }

    public LobbyInvitationStorageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal static class LobbyInvitationRules
{
    public const int MaximumIdentifierLength = 64;

    // A sanity bound against misconfiguration and DateTimeOffset overflow, not a product lifetime.
    public static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(3650);

    /// <summary>1-64 characters of <c>[A-Za-z0-9_-]</c>: the alphabet of the room and match ids, and what the table's CHECK allows.</summary>
    public static bool IsValidIdentifier([NotNullWhen(true)] string? value)
    {
        if (value is null || value.Length is 0 or > MaximumIdentifierLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static void EnsureValidTarget(LobbyInvitationMode mode, string? targetId, string? ownerGeneration = null)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), "The invitation mode is not defined.");
        }

        // The messages never include the values: a target id names a private lobby.
        if (!IsValidIdentifier(targetId))
        {
            throw new ArgumentException("The invitation target id is not valid.", nameof(targetId));
        }

        if (ownerGeneration is not null && !IsValidIdentifier(ownerGeneration))
        {
            throw new ArgumentException("The invitation owner generation is not valid.", nameof(ownerGeneration));
        }
    }

    public static void EnsureValidRequest(LobbyInvitationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureValidTarget(request.Mode, request.TargetId, request.OwnerGeneration);
        if (request.Lifetimes is { } lifetimes && ValidateLifetimes(lifetimes) is { } error)
        {
            throw new ArgumentException(error, nameof(request));
        }

        if (request.CodeReuseQuarantine is { } quarantine
            && (quarantine < TimeSpan.Zero || quarantine > MaximumLifetime || quarantine.Ticks % TimeSpan.TicksPerSecond != 0))
        {
            throw new ArgumentException("The code quarantine must be a whole number of seconds within the allowed range.", nameof(request));
        }
    }

    /// <summary>Returns an error message, or <c>null</c> when the lifetimes are usable.</summary>
    public static string? ValidateLifetimes(LobbyInvitationLifetimes lifetimes)
    {
        if (lifetimes.Admission is { } admission && (admission <= TimeSpan.Zero || admission > MaximumLifetime))
        {
            return $"The admission lifetime must be greater than zero and at most {MaximumLifetime.TotalDays:0} days.";
        }

        if (lifetimes.Reservation is { } reservation && (reservation <= TimeSpan.Zero || reservation > MaximumLifetime))
        {
            return $"The reservation lifetime must be greater than zero and at most {MaximumLifetime.TotalDays:0} days.";
        }

        // The code must stay reserved for as long as ordinary admission can resolve it.
        if (lifetimes.Admission is { } a && lifetimes.Reservation is { } r && r < a)
        {
            return "The reservation lifetime must not be shorter than the admission lifetime.";
        }

        return null;
    }

    /// <summary>The instant <paramref name="lifetime"/> after <paramref name="now"/>, or <c>null</c> for no expiry; whole microseconds, as PostgreSQL stores them.</summary>
    public static DateTimeOffset? ExpiresAt(DateTimeOffset now, TimeSpan? lifetime) =>
        lifetime is { } value ? TruncateToMicroseconds(now + value) : null;

    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMicrosecond), value.Offset);

    /// <summary>The reasons a caller may release with; the others are applied by the registry itself.</summary>
    public static bool IsCallerReleaseReason(LobbyInvitationReleaseReason reason) =>
        reason is LobbyInvitationReleaseReason.Revoked
            or LobbyInvitationReleaseReason.Completed
            or LobbyInvitationReleaseReason.Cancelled;

    public static bool TryParseMode(string? text, out LobbyInvitationMode mode) =>
        Enum.TryParse(text, ignoreCase: false, out mode)
        && Enum.IsDefined(mode)
        && string.Equals(mode.ToString(), text, StringComparison.Ordinal);

    public static bool TryParseReason(string? text, out LobbyInvitationReleaseReason reason) =>
        Enum.TryParse(text, ignoreCase: false, out reason)
        && Enum.IsDefined(reason)
        && string.Equals(reason.ToString(), text, StringComparison.Ordinal);
}

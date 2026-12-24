namespace Belot.WebApi;

using Microsoft.Extensions.Options;

/// <summary>
/// Configuration of the shared lobby invitation registry (section <c>LobbyInvitations</c>).
/// Nothing here fixes a product lifetime: without a configured or explicitly supplied lifetime an invitation has no
/// time-based expiry and lasts until it is released.
/// </summary>
internal sealed class LobbyInvitationOptions
{
    public const string SectionName = "LobbyInvitations";

    /// <summary>Id of the key that verifies newly issued numeric codes. It must name one of <see cref="Keys"/>.</summary>
    public string? CurrentKeyId { get; init; }

    /// <summary>
    /// Base64 HMAC keys (at least 32 bytes each) by id; ids are case-insensitive. Every key that still verifies a
    /// reserved or quarantined code must stay listed, because the uniqueness of active codes is checked under all of them.
    /// </summary>
    public Dictionary<string, string> Keys { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default time during which ordinary admission stays open; <c>null</c> means until it is closed.</summary>
    public TimeSpan? AdmissionLifetime { get; init; }

    /// <summary>Default time during which the numeric code stays reserved; <c>null</c> means until it is released.</summary>
    public TimeSpan? ReservationLifetime { get; init; }

    /// <summary>How long a released numeric code stays unavailable for a new invitation.</summary>
    public TimeSpan CodeReuseQuarantine { get; init; }

    /// <summary>Upper bound of candidate codes tried by one allocation before it reports exhaustion.</summary>
    public int MaxAllocationAttempts { get; init; } = 16;

    // The keys are secrets: a stray log statement must not be able to print them.
    public override string ToString() => nameof(LobbyInvitationOptions);
}

/// <summary>Raised when the invitation configuration is missing or invalid. Messages never contain key material.</summary>
internal sealed class LobbyInvitationConfigurationException : InvalidOperationException
{
    public LobbyInvitationConfigurationException(string message)
        : base(message)
    {
    }
}

/// <summary>The validated, immutable form of <see cref="LobbyInvitationOptions"/>.</summary>
internal sealed class LobbyInvitationSettings
{
    public const int MaximumAllocationAttemptsLimit = 1000;

    private LobbyInvitationSettings(
        LobbyInvitationKeyRing keyRing,
        int maxAllocationAttempts,
        TimeSpan codeReuseQuarantine,
        LobbyInvitationLifetimes defaultLifetimes)
    {
        this.KeyRing = keyRing;
        this.MaxAllocationAttempts = maxAllocationAttempts;
        this.CodeReuseQuarantine = codeReuseQuarantine;
        this.DefaultLifetimes = defaultLifetimes;
    }

    public LobbyInvitationKeyRing KeyRing { get; }

    public int MaxAllocationAttempts { get; }

    public TimeSpan CodeReuseQuarantine { get; }

    public LobbyInvitationLifetimes DefaultLifetimes { get; }

    /// <summary>
    /// Validates the configuration for startup: no keys at all is accepted (the registry then fails closed when it is
    /// first used), a partial or malformed configuration is not. Returns <c>null</c> when valid.
    /// </summary>
    public static string? Validate(LobbyInvitationOptions options) => Build(options, requireKeys: false, out _);

    /// <summary>Builds the settings, failing closed when the keys are not configured or invalid.</summary>
    public static LobbyInvitationSettings Create(LobbyInvitationOptions options)
    {
        var error = Build(options, requireKeys: true, out var settings);
        return settings
            ?? throw new LobbyInvitationConfigurationException(error ?? "The lobby invitation configuration is invalid.");
    }

    private static string? Build(LobbyInvitationOptions options, bool requireKeys, out LobbyInvitationSettings? settings)
    {
        settings = null;
        const string section = LobbyInvitationOptions.SectionName;
        if (options.MaxAllocationAttempts < 1 || options.MaxAllocationAttempts > MaximumAllocationAttemptsLimit)
        {
            return $"{section}:MaxAllocationAttempts must be between 1 and {MaximumAllocationAttemptsLimit}.";
        }

        if (options.CodeReuseQuarantine < TimeSpan.Zero || options.CodeReuseQuarantine > LobbyInvitationRules.MaximumLifetime)
        {
            return $"{section}:CodeReuseQuarantine must not be negative or exceed {LobbyInvitationRules.MaximumLifetime.TotalDays:0} days.";
        }

        var defaultLifetimes = new LobbyInvitationLifetimes(options.AdmissionLifetime, options.ReservationLifetime);
        var lifetimeError = LobbyInvitationRules.ValidateLifetimes(defaultLifetimes);
        if (lifetimeError is not null)
        {
            return $"{section}: {lifetimeError}";
        }

        if (options.Keys.Count == 0 && string.IsNullOrWhiteSpace(options.CurrentKeyId))
        {
            return requireKeys ? $"{section}:Keys and {section}:CurrentKeyId are not configured." : null;
        }

        var keyError = LobbyInvitationKeyRing.TryCreate(options.CurrentKeyId, options.Keys, out var keyRing);
        if (keyError is not null || keyRing is null)
        {
            return keyError ?? $"{section}: the key configuration is invalid.";
        }

        settings = new LobbyInvitationSettings(
            keyRing,
            options.MaxAllocationAttempts,
            options.CodeReuseQuarantine,
            defaultLifetimes);
        return null;
    }
}

internal sealed class LobbyInvitationOptionsValidator : IValidateOptions<LobbyInvitationOptions>
{
    public ValidateOptionsResult Validate(string? name, LobbyInvitationOptions options)
    {
        var error = LobbyInvitationSettings.Validate(options);
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}

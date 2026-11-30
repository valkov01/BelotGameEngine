namespace Belot.WebApi;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

/// <summary>Randomness for invitation credentials; a seam so tests can force collisions and duplicates.</summary>
internal interface ILobbyInvitationRandom
{
    /// <summary>Returns a uniformly distributed value in [0, <paramref name="exclusiveMax"/>).</summary>
    int NextInt32(int exclusiveMax);

    void Fill(Span<byte> buffer);
}

internal sealed class SecureLobbyInvitationRandom : ILobbyInvitationRandom
{
    public int NextInt32(int exclusiveMax) => RandomNumberGenerator.GetInt32(exclusiveMax);

    public void Fill(Span<byte> buffer) => RandomNumberGenerator.Fill(buffer);
}

/// <summary>
/// The HMAC keys that verify numeric codes. The numeric code space is tiny, so only a keyed verifier is stored: a
/// database leak alone does not let anybody enumerate the active codes offline.
/// </summary>
internal sealed class LobbyInvitationKeyRing
{
    public const int MinimumKeyBytes = 32;
    public const int MaximumKeyIdLength = 32;

    private readonly Dictionary<string, byte[]> keys;

    private LobbyInvitationKeyRing(string currentKeyId, Dictionary<string, byte[]> keys)
    {
        this.CurrentKeyId = currentKeyId;
        this.keys = keys;
        this.AcceptedKeyIds = keys.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The key that verifies newly issued codes.</summary>
    public string CurrentKeyId { get; }

    /// <summary>Every key that may still verify a reserved code: the uniqueness of active codes is checked under all of them.</summary>
    public IReadOnlyList<string> AcceptedKeyIds { get; }

    /// <summary>
    /// Builds the key ring. Returns an error message (never containing key material or unvalidated key ids), or
    /// <c>null</c> on success.
    /// </summary>
    public static string? TryCreate(
        string? currentKeyId,
        IReadOnlyDictionary<string, string> encodedKeys,
        out LobbyInvitationKeyRing? keyRing)
    {
        keyRing = null;
        const string section = LobbyInvitationOptions.SectionName;
        if (encodedKeys.Count == 0)
        {
            return $"{section}:Keys must contain at least one key.";
        }

        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var pair in encodedKeys)
        {
            if (!TryNormalizeKeyId(pair.Key, out var keyId))
            {
                return $"{section}:Keys contains an invalid key id: use 1-{MaximumKeyIdLength} letters, digits, '-' or '_', starting with a letter or digit.";
            }

            if (keys.ContainsKey(keyId))
            {
                return $"{section}:Keys contains the key id '{keyId}' more than once (ids are case-insensitive).";
            }

            if (!TryDecodeKey(pair.Value, out var key))
            {
                return $"{section}:Keys:{keyId} must be base64 and decode to at least {MinimumKeyBytes} bytes.";
            }

            keys.Add(keyId, key);
        }

        if (string.IsNullOrWhiteSpace(currentKeyId))
        {
            return $"{section}:CurrentKeyId is required when keys are configured.";
        }

        if (!TryNormalizeKeyId(currentKeyId, out var current) || !keys.ContainsKey(current))
        {
            return $"{section}:CurrentKeyId must name one of the configured keys.";
        }

        keyRing = new LobbyInvitationKeyRing(current, keys);
        return null;
    }

    public bool IsAccepted(string keyId) => this.keys.ContainsKey(keyId);

    /// <summary>The verifier of <paramref name="code"/> under <paramref name="keyId"/>, or <c>null</c> if that key is not accepted.</summary>
    public byte[]? TryComputeCodeVerifier(string keyId, string code) =>
        this.keys.TryGetValue(keyId, out var key) ? LobbyInvitationCredentials.ComputeCodeVerifier(key, code) : null;

    private static bool TryNormalizeKeyId(string? value, [NotNullWhen(true)] out string? keyId)
    {
        keyId = null;
        if (value is null || value.Length is 0 or > MaximumKeyIdLength)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var alphanumeric = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
            if (!alphanumeric && (i == 0 || c is not ('-' or '_')))
            {
                return false;
            }
        }

        // All characters are ASCII here, so the invariant lower-casing is exact.
        keyId = value.ToLowerInvariant();
        return true;
    }

    private static bool TryDecodeKey(string? encoded, [NotNullWhen(true)] out byte[]? key)
    {
        key = null;
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        var buffer = new byte[encoded.Length];
        try
        {
            if (!Convert.TryFromBase64String(encoded.Trim(), buffer, out var written) || written < MinimumKeyBytes)
            {
                return false;
            }

            key = buffer.AsSpan(0, written).ToArray();
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}

/// <summary>One freshly generated credential pair, not yet stored. It holds plaintext secrets: never log or serialize it.</summary>
internal sealed class LobbyInvitationCandidate
{
    public required string LinkToken { get; init; }

    public required string Code { get; init; }

    public required byte[] LinkTokenVerifier { get; init; }

    /// <summary>The key under which <see cref="CodeVerifier"/> is stored.</summary>
    public required string CodeKeyId { get; init; }

    public required byte[] CodeVerifier { get; init; }

    /// <summary>The code's verifier under every accepted key, for the uniqueness check against reserved codes.</summary>
    public required (string KeyId, byte[] Verifier)[] CodeVerifiersByKey { get; init; }

    public override string ToString() => nameof(LobbyInvitationCandidate);
}

internal static class LobbyInvitationCredentials
{
    public const int LinkTokenByteLength = 32;
    public const int LinkTokenLength = 43;
    public const int CodeLength = 6;
    public const int CodeSpace = 1_000_000;
    public const int VerifierLength = 32;

    // Domain separation: the new verifiers can never equal the legacy SHA-256(invitation code) hashes, and a link
    // token's verifier can never be mistaken for a code's.
    private const string LinkTokenContext = "belot.lobby-invite.link.v1";
    private const string CodeContext = "belot.lobby-invite.code.v1";

    /// <summary>Creates a random token and an independent random six-digit code, with their verifiers.</summary>
    public static LobbyInvitationCandidate CreateCandidate(LobbyInvitationKeyRing keyRing, ILobbyInvitationRandom random)
    {
        var linkToken = CreateLinkToken(random);
        var code = CreateCode(random);
        var verifiers = new (string KeyId, byte[] Verifier)[keyRing.AcceptedKeyIds.Count];
        byte[]? current = null;
        for (var i = 0; i < verifiers.Length; i++)
        {
            var keyId = keyRing.AcceptedKeyIds[i];
            var verifier = keyRing.TryComputeCodeVerifier(keyId, code)
                ?? throw new InvalidOperationException("The key ring is inconsistent.");
            verifiers[i] = (keyId, verifier);
            if (keyId == keyRing.CurrentKeyId)
            {
                current = verifier;
            }
        }

        return new LobbyInvitationCandidate
        {
            LinkToken = linkToken,
            Code = code,
            LinkTokenVerifier = ComputeLinkTokenVerifier(linkToken),
            CodeKeyId = keyRing.CurrentKeyId,
            CodeVerifier = current ?? throw new InvalidOperationException("The key ring is inconsistent."),
            CodeVerifiersByKey = verifiers,
        };
    }

    /// <summary>A 256-bit opaque token, base64url without padding (43 characters).</summary>
    public static string CreateLinkToken(ILobbyInvitationRandom random)
    {
        var bytes = new byte[LinkTokenByteLength];
        try
        {
            random.Fill(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>A uniformly random six-digit code as a string, so leading zeros are preserved.</summary>
    public static string CreateCode(ILobbyInvitationRandom random) =>
        random.NextInt32(CodeSpace).ToString("D" + CodeLength, CultureInfo.InvariantCulture);

    public static byte[] ComputeLinkTokenVerifier(string linkToken) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(LinkTokenContext + '\0' + linkToken));

    public static byte[] ComputeCodeVerifier(ReadOnlySpan<byte> key, string code) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(CodeContext + '\0' + code));

    public static bool VerifiersEqual(byte[] left, byte[] right) =>
        left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);

    /// <summary>Exactly 43 base64url characters; anything else cannot be an issued token and is not looked up.</summary>
    public static bool IsWellFormedLinkToken([NotNullWhen(true)] string? value)
    {
        if (value is null || value.Length != LinkTokenLength)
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

    /// <summary>Exactly six ASCII digits (leading zeros are significant); no trimming and no other Unicode digits.</summary>
    public static bool IsWellFormedCode([NotNullWhen(true)] string? value)
    {
        if (value is null || value.Length != CodeLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}

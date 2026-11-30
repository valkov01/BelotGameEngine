namespace Belot.WebApi.Tests;

using System.Security.Cryptography;
using System.Text;

using Belot.WebApi;

using Microsoft.Extensions.Options;

using Xunit;

public sealed class LobbyInvitationCredentialTests
{
    private const string ValidKeyId = "primary";

    private static readonly byte[] Key = Enumerable.Range(0, LobbyInvitationKeyRing.MinimumKeyBytes)
        .Select(value => (byte)value)
        .ToArray();

    private static string EncodedKey => Convert.ToBase64String(Key);

    [Fact]
    public void CodeGenerationPreservesAllSixDigitsIncludingLeadingZeros()
    {
        var random = new StubInvitationRandom(0, 7, LobbyInvitationCredentials.CodeSpace - 1);

        Assert.Equal("000000", LobbyInvitationCredentials.CreateCode(random));
        Assert.Equal("000007", LobbyInvitationCredentials.CreateCode(random));
        Assert.Equal("999999", LobbyInvitationCredentials.CreateCode(random));
        Assert.All(random.RequestedMaxValues, maximum => Assert.Equal(LobbyInvitationCredentials.CodeSpace, maximum));
    }

    [Fact]
    public void CandidateContainsExpectedTokenAndCodeVerifiersForEveryAcceptedKey()
    {
        var secondKey = Enumerable.Range(32, LobbyInvitationKeyRing.MinimumKeyBytes)
            .Select(value => (byte)value)
            .ToArray();
        var keyRing = CreateKeyRing(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ValidKeyId] = EncodedKey,
            ["previous"] = Convert.ToBase64String(secondKey),
        });
        var candidate = LobbyInvitationCredentials.CreateCandidate(keyRing, new StubInvitationRandom(42));
        var tokenBytes = Enumerable.Range(0, LobbyInvitationCredentials.LinkTokenByteLength)
            .Select(value => (byte)value)
            .ToArray();
        var expectedToken = Convert.ToBase64String(tokenBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var expectedCodeVerifier = HMACSHA256.HashData(
            Key,
            Encoding.UTF8.GetBytes("belot.lobby-invite.code.v1\0" + candidate.Code));

        Assert.Equal(expectedToken, candidate.LinkToken);
        Assert.Equal("000042", candidate.Code);
        Assert.True(LobbyInvitationCredentials.IsWellFormedLinkToken(candidate.LinkToken));
        Assert.Equal(
            SHA256.HashData(Encoding.UTF8.GetBytes("belot.lobby-invite.link.v1\0" + candidate.LinkToken)),
            candidate.LinkTokenVerifier);
        Assert.Equal(ValidKeyId, candidate.CodeKeyId);
        Assert.Equal(expectedCodeVerifier, candidate.CodeVerifier);

        var verifiers = candidate.CodeVerifiersByKey.ToDictionary(item => item.KeyId, item => item.Verifier);
        Assert.Equal(2, verifiers.Count);
        Assert.Equal(expectedCodeVerifier, verifiers[ValidKeyId]);
        Assert.Equal(
            HMACSHA256.HashData(
                secondKey,
                Encoding.UTF8.GetBytes("belot.lobby-invite.code.v1\0" + candidate.Code)),
            verifiers["previous"]);
    }

    [Fact]
    public void CredentialFormatValidationRequiresExactAsciiLengths()
    {
        Assert.True(LobbyInvitationCredentials.IsWellFormedCode("000000"));
        Assert.True(LobbyInvitationCredentials.IsWellFormedCode("012345"));
        Assert.True(LobbyInvitationCredentials.IsWellFormedCode("999999"));
        Assert.False(LobbyInvitationCredentials.IsWellFormedCode(null));
        Assert.False(LobbyInvitationCredentials.IsWellFormedCode("12345"));
        Assert.False(LobbyInvitationCredentials.IsWellFormedCode("1234567"));
        Assert.False(LobbyInvitationCredentials.IsWellFormedCode(" 12345"));
        Assert.False(LobbyInvitationCredentials.IsWellFormedCode("１２３４５６"));

        Assert.True(LobbyInvitationCredentials.IsWellFormedLinkToken(new string('a', LobbyInvitationCredentials.LinkTokenLength)));
        Assert.False(LobbyInvitationCredentials.IsWellFormedLinkToken(null));
        Assert.False(LobbyInvitationCredentials.IsWellFormedLinkToken(new string('a', LobbyInvitationCredentials.LinkTokenLength - 1)));
        Assert.False(LobbyInvitationCredentials.IsWellFormedLinkToken(new string('a', LobbyInvitationCredentials.LinkTokenLength - 1) + "+"));
    }

    [Fact]
    public void KeyRingNormalizesIdsAndRejectsInvalidConfigurationWithoutLeakingKeyMaterial()
    {
        var error = LobbyInvitationKeyRing.TryCreate(
            "PRIMARY",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Primary"] = EncodedKey,
                ["previous_1"] = EncodedKey,
            },
            out var keyRing);

        Assert.Null(error);
        Assert.NotNull(keyRing);
        Assert.Equal("primary", keyRing.CurrentKeyId);
        Assert.Equal(new[] { "previous_1", "primary" }, keyRing.AcceptedKeyIds);
        Assert.True(keyRing.IsAccepted("primary"));
        Assert.False(keyRing.IsAccepted("PRIMARY"));
        Assert.NotNull(keyRing.TryComputeCodeVerifier("primary", "000007"));
        Assert.Null(keyRing.TryComputeCodeVerifier("missing", "000007"));

        const string malformedSecret = "definitely-not-base64-key-material";
        error = LobbyInvitationKeyRing.TryCreate(
            ValidKeyId,
            new Dictionary<string, string> { [ValidKeyId] = malformedSecret },
            out keyRing);

        Assert.NotNull(error);
        Assert.Null(keyRing);
        Assert.DoesNotContain(malformedSecret, error, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyRingRejectsEmptyDuplicateInvalidAndUnknownKeyIds()
    {
        Assert.NotNull(LobbyInvitationKeyRing.TryCreate(
            ValidKeyId,
            new Dictionary<string, string>(),
            out _));
        Assert.NotNull(LobbyInvitationKeyRing.TryCreate(
            "bad/id",
            new Dictionary<string, string> { ["bad/id"] = EncodedKey },
            out _));
        Assert.NotNull(LobbyInvitationKeyRing.TryCreate(
            ValidKeyId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["primary"] = EncodedKey,
                ["PRIMARY"] = EncodedKey,
            },
            out _));
        Assert.NotNull(LobbyInvitationKeyRing.TryCreate(
            "missing",
            new Dictionary<string, string> { [ValidKeyId] = EncodedKey },
            out _));
        Assert.NotNull(LobbyInvitationKeyRing.TryCreate(
            null,
            new Dictionary<string, string> { [ValidKeyId] = EncodedKey },
            out _));
        Assert.NotNull(LobbyInvitationKeyRing.TryCreate(
            ValidKeyId,
            new Dictionary<string, string>
            {
                [ValidKeyId] = Convert.ToBase64String(Key[..(LobbyInvitationKeyRing.MinimumKeyBytes - 1)]),
            },
            out _));
    }

    [Fact]
    public void SettingsValidateKeyRequirementsAndConfigurationBounds()
    {
        var unconfigured = new LobbyInvitationOptions();
        Assert.Null(LobbyInvitationSettings.Validate(unconfigured));
        Assert.Throws<LobbyInvitationConfigurationException>(() => LobbyInvitationSettings.Create(unconfigured));

        var validOptions = new LobbyInvitationOptions
        {
            CurrentKeyId = ValidKeyId,
            Keys = new Dictionary<string, string> { [ValidKeyId] = EncodedKey },
            MaxAllocationAttempts = LobbyInvitationSettings.MaximumAllocationAttemptsLimit,
            AdmissionLifetime = LobbyInvitationRules.MaximumLifetime,
            ReservationLifetime = LobbyInvitationRules.MaximumLifetime,
            CodeReuseQuarantine = LobbyInvitationRules.MaximumLifetime,
        };
        var settings = LobbyInvitationSettings.Create(validOptions);
        Assert.Equal(ValidKeyId, settings.KeyRing.CurrentKeyId);
        Assert.Equal(LobbyInvitationSettings.MaximumAllocationAttemptsLimit, settings.MaxAllocationAttempts);
        Assert.Equal(LobbyInvitationRules.MaximumLifetime, settings.CodeReuseQuarantine);
        Assert.Null(new LobbyInvitationOptionsValidator().Validate(Options.DefaultName, validOptions).FailureMessage);

        Assert.NotNull(LobbyInvitationSettings.Validate(new LobbyInvitationOptions
        {
            MaxAllocationAttempts = 0,
        }));
        Assert.NotNull(LobbyInvitationSettings.Validate(new LobbyInvitationOptions
        {
            MaxAllocationAttempts = LobbyInvitationSettings.MaximumAllocationAttemptsLimit + 1,
        }));
        Assert.NotNull(LobbyInvitationSettings.Validate(new LobbyInvitationOptions
        {
            CodeReuseQuarantine = TimeSpan.FromTicks(-1),
        }));
        Assert.NotNull(LobbyInvitationSettings.Validate(new LobbyInvitationOptions
        {
            CodeReuseQuarantine = LobbyInvitationRules.MaximumLifetime + TimeSpan.FromTicks(1),
        }));
        Assert.NotNull(LobbyInvitationSettings.Validate(new LobbyInvitationOptions
        {
            CurrentKeyId = ValidKeyId,
        }));
        Assert.NotNull(new LobbyInvitationOptionsValidator().Validate(
            Options.DefaultName,
            new LobbyInvitationOptions { AdmissionLifetime = TimeSpan.Zero }).FailureMessage);
    }

    [Fact]
    public void LifetimesAndExpirationHonorPositiveOrderedBoundsAndMicrosecondPrecision()
    {
        Assert.Null(LobbyInvitationRules.ValidateLifetimes(new LobbyInvitationLifetimes(null, null)));
        Assert.Null(LobbyInvitationRules.ValidateLifetimes(new LobbyInvitationLifetimes(
            LobbyInvitationRules.MaximumLifetime,
            LobbyInvitationRules.MaximumLifetime)));
        Assert.NotNull(LobbyInvitationRules.ValidateLifetimes(new LobbyInvitationLifetimes(TimeSpan.Zero, null)));
        Assert.NotNull(LobbyInvitationRules.ValidateLifetimes(new LobbyInvitationLifetimes(
            LobbyInvitationRules.MaximumLifetime + TimeSpan.FromTicks(1),
            null)));
        Assert.NotNull(LobbyInvitationRules.ValidateLifetimes(new LobbyInvitationLifetimes(
            TimeSpan.FromHours(2),
            TimeSpan.FromHours(1))));

        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero).AddTicks(7);
        Assert.Null(LobbyInvitationRules.ExpiresAt(now, null));
        var expiry = LobbyInvitationRules.ExpiresAt(now, TimeSpan.FromTicks(19));
        var expectedTicks = (now + TimeSpan.FromTicks(19)).Ticks;
        expectedTicks -= expectedTicks % TimeSpan.TicksPerMicrosecond;
        Assert.Equal(expectedTicks, expiry!.Value.Ticks);
    }

    [Fact]
    public void RecordAdmissionAndReservationAreOpenOnlyBeforeTheirExclusiveBoundaries()
    {
        var now = DateTimeOffset.UtcNow;
        var invitation = new LobbyInvitationRecord(
            Guid.NewGuid(),
            LobbyInvitationMode.Multiplayer,
            "target",
            null,
            ValidKeyId,
            now.AddDays(-1),
            now.AddMinutes(1),
            now.AddMinutes(2),
            null,
            null,
            null);

        Assert.True(invitation.IsReserved(now));
        Assert.True(invitation.IsAdmissionOpen(now));
        Assert.True(invitation.IsAdmissionOpen(now.AddMinutes(1).AddTicks(-1)));
        Assert.False(invitation.IsAdmissionOpen(now.AddMinutes(1)));
        Assert.True(invitation.IsReserved(now.AddMinutes(1)));
        Assert.False(invitation.IsReserved(now.AddMinutes(2)));
        Assert.False(invitation.IsAdmissionOpen(now.AddMinutes(2)));
        Assert.False((invitation with { AdmissionClosedAt = now }).IsAdmissionOpen(now));
        Assert.False((invitation with { ReleasedAt = now }).IsReserved(now));

        var withoutExpiry = invitation with { AdmissionExpiresAt = null, ReservationExpiresAt = null };
        Assert.True(withoutExpiry.IsAdmissionOpen(now.AddYears(100)));
        Assert.True(withoutExpiry.IsReserved(now.AddYears(100)));
    }

    private static LobbyInvitationKeyRing CreateKeyRing(IReadOnlyDictionary<string, string> keys)
    {
        var error = LobbyInvitationKeyRing.TryCreate(ValidKeyId, keys, out var keyRing);
        Assert.Null(error);
        return Assert.IsType<LobbyInvitationKeyRing>(keyRing);
    }

    private sealed class StubInvitationRandom(params int[] values) : ILobbyInvitationRandom
    {
        private int valueIndex;

        public List<int> RequestedMaxValues { get; } = new();

        public int NextInt32(int exclusiveMax)
        {
            this.RequestedMaxValues.Add(exclusiveMax);
            return values[this.valueIndex++];
        }

        public void Fill(Span<byte> buffer)
        {
            for (var index = 0; index < buffer.Length; index++)
            {
                buffer[index] = (byte)index;
            }
        }
    }
}

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BuildZync.Infrastructure.Identity;

public static class BuildZyncAccessTokenPolicy
{
    public const string Audience = "buildzync-api";
    public const string TokenType = "at+jwt";
    public const string SigningAlgorithm = SecurityAlgorithms.RsaSha256;
    public const int MinimumRsaKeySizeBits = 3072;

    public static TimeSpan LifetimeFor(string accountCategory) => accountCategory switch
    {
        AccountCategories.PlatformAdmin => TimeSpan.FromHours(8),
        AccountCategories.ProjectOwner or AccountCategories.ContractorPm or AccountCategories.SiteSupervisor =>
            TimeSpan.FromHours(24),
        _ => throw new InvalidOperationException("The account category is not eligible for an access session.")
    };

    public static void ValidateIssuer(string issuer)
    {
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException("A configured environment-specific HTTPS issuer URI is required.");
        }
    }
}

/// <summary>
/// The provider must bind to a managed key store/HSM and return only the active signing
/// credential plus public verification keys. No file-based or environment-secret provider
/// is supplied by this assembly.
/// </summary>
public interface IBuildZyncSigningKeyProvider
{
    BuildZyncSigningMaterial GetCurrentSigningMaterial();

    IReadOnlyCollection<SecurityKey> GetValidationKeys();
}

public sealed record BuildZyncSigningMaterial(
    string KeyId,
    SigningCredentials SigningCredentials,
    int RsaKeySizeBits);

/// <summary>Values resolved by trusted server-side identity/account/session services.</summary>
public sealed record TrustedSessionIdentity(
    string UserId,
    string AccountCategory,
    string AccountState,
    string SessionFamilyId,
    bool ServerVerifiedMfa);

public sealed record IssuedBuildZyncAccessToken(string Value, DateTimeOffset ExpiresAt, string TokenType);

/// <summary>
/// Production facade remains disabled until the explicit session gate is opened after
/// contract, deployment-key, API and integration review. Its signer is still independently
/// testable with ephemeral keys in the integration test assembly.
/// </summary>
public class BuildZyncAccessTokenIssuer(
    string issuer,
    IBuildZyncSigningKeyProvider signingKeyProvider,
    ISessionIssuanceGate? issuanceGate = null)
{
    private readonly ISessionIssuanceGate _issuanceGate = issuanceGate ?? new ProductionSessionIssuanceGate();

    public virtual IssuedBuildZyncAccessToken Issue(TrustedSessionIdentity identity, DateTimeOffset now)
    {
        if (!_issuanceGate.IsIssuanceApproved)
        {
            throw new InvalidOperationException(SessionProductionGate.Blocker);
        }

        return BuildZyncAccessTokenFactory.Create(
            identity,
            issuer,
            signingKeyProvider.GetCurrentSigningMaterial(),
            now);
    }
}

internal static class BuildZyncAccessTokenFactory
{
    internal static IssuedBuildZyncAccessToken Create(
        TrustedSessionIdentity identity,
        string issuer,
        BuildZyncSigningMaterial signingMaterial,
        DateTimeOffset now)
    {
        BuildZyncAccessTokenPolicy.ValidateIssuer(issuer);
        ArgumentNullException.ThrowIfNull(identity);

        if (string.IsNullOrWhiteSpace(identity.UserId)
            || string.IsNullOrWhiteSpace(identity.SessionFamilyId)
            || identity.AccountState != AccountStates.Active)
        {
            throw new InvalidOperationException("Only an active canonical account and server-issued session family may receive a token.");
        }

        if (identity.AccountCategory == AccountCategories.PlatformAdmin && !identity.ServerVerifiedMfa)
        {
            throw new InvalidOperationException("A privileged Admin session requires server-verified MFA.");
        }

        var lifetime = BuildZyncAccessTokenPolicy.LifetimeFor(identity.AccountCategory);
        ValidateSigningMaterial(signingMaterial);

        var issuedAt = now.ToUniversalTime();
        var expiresAt = issuedAt.Add(lifetime);
        var claims = new Dictionary<string, object>
        {
            ["sub"] = identity.UserId,
            ["sid"] = identity.SessionFamilyId,
            ["jti"] = Guid.NewGuid().ToString("N")
        };
        if (identity.AccountCategory == AccountCategories.PlatformAdmin)
        {
            // Signed server assertion of the MFA gate used for privileged requests.
            claims["amr"] = "mfa";
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = BuildZyncAccessTokenPolicy.Audience,
            IssuedAt = issuedAt.UtcDateTime,
            NotBefore = issuedAt.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            TokenType = BuildZyncAccessTokenPolicy.TokenType,
            SigningCredentials = signingMaterial.SigningCredentials,
            Claims = claims
        };

        return new IssuedBuildZyncAccessToken(
            new JsonWebTokenHandler().CreateToken(descriptor),
            expiresAt,
            BuildZyncAccessTokenPolicy.TokenType);
    }

    private static void ValidateSigningMaterial(BuildZyncSigningMaterial material)
    {
        if (string.IsNullOrWhiteSpace(material.KeyId)
            || !string.Equals(material.SigningCredentials.Algorithm, BuildZyncAccessTokenPolicy.SigningAlgorithm, StringComparison.Ordinal)
            || !string.Equals(material.SigningCredentials.Key.KeyId, material.KeyId, StringComparison.Ordinal)
            || material.RsaKeySizeBits < BuildZyncAccessTokenPolicy.MinimumRsaKeySizeBits
            || GetSigningRsaKeySize(material.SigningCredentials.Key) < BuildZyncAccessTokenPolicy.MinimumRsaKeySizeBits)
        {
            throw new InvalidOperationException("The active signing key must be a kid-bound RSA key of at least 3072 bits using RS256.");
        }
    }

    private static int GetSigningRsaKeySize(SecurityKey key) => key switch
    {
        RsaSecurityKey { Rsa: not null } rsa => rsa.Rsa.KeySize,
        RsaSecurityKey rsa => (rsa.Parameters.Modulus?.Length ?? 0) * 8,
        X509SecurityKey certificate => GetCertificateRsaKeySize(certificate),
        _ => 0
    };

    private static int GetCertificateRsaKeySize(X509SecurityKey key)
    {
        using var rsa = key.Certificate.GetRSAPrivateKey();
        return rsa?.KeySize ?? 0;
    }
}

public static class BuildZyncJwtValidation
{
    public static TokenValidationParameters CreateParameters(string issuer, IReadOnlyCollection<SecurityKey> validationKeys)
        => CreateParameters(issuer, () => validationKeys);

    public static TokenValidationParameters CreateParameters(
        string issuer,
        Func<IReadOnlyCollection<SecurityKey>> getValidationKeys)
    {
        BuildZyncAccessTokenPolicy.ValidateIssuer(issuer);
        ArgumentNullException.ThrowIfNull(getValidationKeys);

        return new TokenValidationParameters
        {
            ValidIssuer = issuer,
            ValidAudience = BuildZyncAccessTokenPolicy.Audience,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = [BuildZyncAccessTokenPolicy.SigningAlgorithm],
            ValidTypes = [BuildZyncAccessTokenPolicy.TokenType],
            ClockSkew = TimeSpan.Zero,
            NameClaimType = "sub",
            IssuerSigningKeyResolver = (_, _, keyId, _) =>
                string.IsNullOrWhiteSpace(keyId)
                    ? []
                    : getValidationKeys()
                        .Where(key => string.Equals(key.KeyId, keyId, StringComparison.Ordinal)
                            && HasApprovedRsaSize(key))
                        .ToArray()
        };
    }

    public static bool HasRequiredSessionClaims(JsonWebToken token) =>
        token.TryGetPayloadValue<string>("sub", out var subject)
        && !string.IsNullOrWhiteSpace(subject)
        && token.TryGetPayloadValue<string>("sid", out var sessionId)
        && !string.IsNullOrWhiteSpace(sessionId)
        && token.TryGetPayloadValue<string>("jti", out var tokenId)
        && !string.IsNullOrWhiteSpace(tokenId)
        && token.TryGetPayloadValue<long>("iat", out _)
        && token.TryGetPayloadValue<long>("nbf", out _)
        && token.TryGetPayloadValue<long>("exp", out _);

    private static bool HasApprovedRsaSize(SecurityKey key) => key switch
    {
        RsaSecurityKey rsa when rsa.Rsa is not null => rsa.Rsa.KeySize >= BuildZyncAccessTokenPolicy.MinimumRsaKeySizeBits,
        RsaSecurityKey rsa => (rsa.Parameters.Modulus?.Length ?? 0) * 8 >= BuildZyncAccessTokenPolicy.MinimumRsaKeySizeBits,
        X509SecurityKey x509 => HasApprovedCertificateSize(x509),
        _ => false
    };

    private static bool HasApprovedCertificateSize(X509SecurityKey key)
    {
        using var rsa = key.Certificate.GetRSAPublicKey();
        return rsa?.KeySize >= BuildZyncAccessTokenPolicy.MinimumRsaKeySizeBits;
    }
}

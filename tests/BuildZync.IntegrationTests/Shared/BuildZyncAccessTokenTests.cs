using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using BuildZync.Api.Authentication;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BuildZync.IntegrationTests;

[Trait("Stakeholder", "Shared")]
public sealed class BuildZyncAccessTokenTests
{
    private const string Issuer = "https://issuer.example.test/buildzync";
    private const string KeyId = "test-rsa-3072-v1";
    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    [Fact]
    public void Managed_certificate_provider_rejects_exportable_or_unsupported_private_keys()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var nonExportableKey = CreateCngRsa(CngExportPolicies.None);
        using var exportableKey = CreateCngRsa(CngExportPolicies.AllowExport);
        using var archivableKey = CreateCngRsa(CngExportPolicies.AllowArchiving);
        using var unsupportedKey = RSA.Create(3072);

        Assert.True(CertificateStoreBuildZyncSigningKeyProvider.HasNonExportablePrivateKey(nonExportableKey));
        Assert.False(CertificateStoreBuildZyncSigningKeyProvider.HasNonExportablePrivateKey(exportableKey));
        Assert.False(CertificateStoreBuildZyncSigningKeyProvider.HasNonExportablePrivateKey(archivableKey));
        Assert.False(CertificateStoreBuildZyncSigningKeyProvider.HasNonExportablePrivateKey(unsupportedKey));
    }

    [Fact]
    public async Task Owner_access_token_has_approved_claims_type_key_and_lifetime()
    {
        using var rsa = RSA.Create(3072);
        var material = SigningMaterial(rsa);
        var now = Now;

        var issued = BuildZyncAccessTokenFactory.Create(Owner(), Issuer, material, now);
        var token = new JsonWebTokenHandler().ReadJsonWebToken(issued.Value);

        Assert.Equal("at+jwt", token.Typ);
        Assert.Equal("RS256", token.Alg);
        Assert.Equal(KeyId, token.Kid);
        Assert.Equal("buildzync-api", token.Audiences.Single());
        Assert.Equal(Issuer, token.Issuer);
        Assert.Equal("usr_owner_1", token.Subject);
        Assert.Equal("family_owner_1", token.GetClaim("sid")?.Value);
        Assert.False(string.IsNullOrWhiteSpace(token.GetClaim("jti")?.Value));
        Assert.False(token.TryGetPayloadValue<string>("role", out _));
        Assert.True(BuildZyncJwtValidation.HasRequiredSessionClaims(token));
        Assert.Equal(now.AddHours(24), issued.ExpiresAt);
        Assert.Equal("at+jwt", issued.TokenType);
        Assert.Equal(SecurityAlgorithms.RsaSha256, material.SigningCredentials.Algorithm);

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            issued.Value,
            BuildZyncJwtValidation.CreateParameters(Issuer, [new RsaSecurityKey(rsa) { KeyId = KeyId }]));

        Assert.True(result.IsValid, result.Exception?.Message);
    }

    [Fact]
    public void Admin_token_requires_server_mfa_and_uses_five_minutes()
    {
        using var rsa = RSA.Create(3072);
        var material = SigningMaterial(rsa);
        var now = Now;
        var admin = new TrustedSessionIdentity(
            "usr_admin_1",
            AccountCategories.PlatformAdmin,
            AccountStates.Active,
            "family_admin_1",
            ServerVerifiedMfa: false);

        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(admin, Issuer, material, now));

        var verifiedAdmin = admin with { ServerVerifiedMfa = true };
        var issued = BuildZyncAccessTokenFactory.Create(verifiedAdmin, Issuer, material, now);

        Assert.Equal(now.AddHours(8), issued.ExpiresAt);
        var adminToken = new JsonWebTokenHandler().ReadJsonWebToken(issued.Value);
        Assert.Equal("mfa", adminToken.GetClaim("amr")?.Value);
    }

    [Theory]
    [InlineData(AccountStates.Pending)]
    [InlineData(AccountStates.Suspended)]
    [InlineData(AccountStates.Deactivated)]
    public void Non_active_account_cannot_receive_access_token(string accountState)
    {
        using var rsa = RSA.Create(3072);
        var identity = Owner() with { AccountState = accountState };

        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(identity, Issuer, SigningMaterial(rsa), Now));
    }

    [Fact]
    public async Task Validation_rejects_wrong_issuer_audience_key_and_unknown_kid()
    {
        using var rsa = RSA.Create(3072);
        using var otherRsa = RSA.Create(3072);
        var issued = BuildZyncAccessTokenFactory.Create(Owner(), Issuer, SigningMaterial(rsa), Now);
        var handler = new JsonWebTokenHandler();

        var wrongIssuer = await handler.ValidateTokenAsync(
            issued.Value,
            BuildZyncJwtValidation.CreateParameters("https://wrong.example.test", [new RsaSecurityKey(rsa) { KeyId = KeyId }]));
        var wrongAudienceParameters = BuildZyncJwtValidation.CreateParameters(Issuer, [new RsaSecurityKey(rsa) { KeyId = KeyId }]);
        wrongAudienceParameters.ValidAudience = "another-api";
        var wrongAudience = await handler.ValidateTokenAsync(issued.Value, wrongAudienceParameters);
        var wrongKey = await handler.ValidateTokenAsync(
            issued.Value,
            BuildZyncJwtValidation.CreateParameters(Issuer, [new RsaSecurityKey(otherRsa) { KeyId = KeyId }]));
        var unknownKeyId = await handler.ValidateTokenAsync(
            issued.Value,
            BuildZyncJwtValidation.CreateParameters(Issuer, [new RsaSecurityKey(rsa) { KeyId = "old-or-unknown-key" }]));

        Assert.False(wrongIssuer.IsValid);
        Assert.False(wrongAudience.IsValid);
        Assert.False(wrongKey.IsValid);
        Assert.False(unknownKeyId.IsValid);
    }

    [Fact]
    public async Task Validation_rejects_expired_tokens_and_non_rs256_algorithms()
    {
        using var rsa = RSA.Create(3072);
        var handler = new JsonWebTokenHandler();
        var expired = BuildZyncAccessTokenFactory.Create(Owner(), Issuer, SigningMaterial(rsa), Now.AddHours(-25));
        var expiredResult = await handler.ValidateTokenAsync(
            expired.Value,
            BuildZyncJwtValidation.CreateParameters(Issuer, [new RsaSecurityKey(rsa) { KeyId = KeyId }]));

        var hmacKey = new SymmetricSecurityKey(new byte[64]) { KeyId = KeyId };
        var hmacToken = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = BuildZyncAccessTokenPolicy.Audience,
            IssuedAt = Now.UtcDateTime,
            NotBefore = Now.UtcDateTime,
            Expires = Now.AddMinutes(5).UtcDateTime,
            TokenType = BuildZyncAccessTokenPolicy.TokenType,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "usr_owner_1",
                ["sid"] = "family_owner_1",
                ["jti"] = "hmac-token"
            },
            SigningCredentials = new SigningCredentials(hmacKey, SecurityAlgorithms.HmacSha256)
        });
        var hmacResult = await handler.ValidateTokenAsync(
            hmacToken,
            BuildZyncJwtValidation.CreateParameters(Issuer, [new RsaSecurityKey(rsa) { KeyId = KeyId }]));

        Assert.False(expiredResult.IsValid);
        Assert.False(hmacResult.IsValid);
    }

    [Fact]
    public void Production_issuer_remains_closed_until_global_gate_is_approved()
    {
        Assert.False(SessionProductionGate.IssuanceApproved);
        var provider = new CountingSigningKeyProvider();
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, provider);

        Assert.Throws<InvalidOperationException>(() => issuer.Issue(Owner(), Now));
        Assert.Equal(0, provider.SigningKeyReads);
    }

    [Fact]
    public void Invalid_issuer_and_undersized_or_unkeyed_signing_material_are_rejected()
    {
        using var rsa = RSA.Create(3072);
        var validMaterial = SigningMaterial(rsa);
        using var undersizedRsa = RSA.Create(2048);
        var falselyDeclaredKeySize = new BuildZyncSigningMaterial(
            KeyId,
            new SigningCredentials(new RsaSecurityKey(undersizedRsa) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256),
            3072);
        var symmetricKey = new SymmetricSecurityKey(new byte[64]) { KeyId = KeyId };
        var nonRsaMaterial = new BuildZyncSigningMaterial(
            KeyId,
            new SigningCredentials(symmetricKey, SecurityAlgorithms.RsaSha256),
            3072);

        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(Owner(), "http://insecure.example.test", validMaterial, Now));
        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(Owner(), Issuer, validMaterial with { RsaKeySizeBits = 2048 }, Now));
        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(Owner(), Issuer, validMaterial with { KeyId = "" }, Now));
        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(Owner(), Issuer, falselyDeclaredKeySize, Now));
        Assert.Throws<InvalidOperationException>(() =>
            BuildZyncAccessTokenFactory.Create(Owner(), Issuer, nonRsaMaterial, Now));
    }

    [Fact]
    public async Task Jwt_bearer_test_host_accepts_only_active_signed_session_families()
    {
        using var rsa = RSA.Create(3072);
        var keyProvider = new StaticSigningKeyProvider(rsa);
        var resolver = new TestActiveSessionStateResolver(new ActiveSessionState(AccountCategories.ProjectOwner));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IActiveSessionStateResolver>(resolver);
        builder.Services.AddBuildZyncJwtBearerAuthentication(Issuer, keyProvider);
        builder.Services.AddAuthorization();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/protected", (System.Security.Claims.ClaimsPrincipal principal) =>
            Results.Text(principal.FindFirst("sub")?.Value)).RequireAuthorization();
        await app.StartAsync();

        var client = app.GetTestClient();
        var issued = BuildZyncAccessTokenFactory.Create(Owner(), Issuer, keyProvider.GetCurrentSigningMaterial(), Now);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Value);
        var accepted = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("usr_owner_1", await accepted.Content.ReadAsStringAsync());
        Assert.Equal("usr_owner_1", resolver.LastUserId);
        Assert.Equal("family_owner_1", resolver.LastFamilyId);

        resolver.State = new ActiveSessionState(AccountCategories.PlatformAdmin);
        using var adminWithoutMfaRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        adminWithoutMfaRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Value);
        var adminWithoutMfa = await client.SendAsync(adminWithoutMfaRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, adminWithoutMfa.StatusCode);

        resolver.State = null;
        using var revokedRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        revokedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Value);
        var rejected = await client.SendAsync(revokedRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        using var googleRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        googleRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-buildzync-jwt");
        var malformed = await client.SendAsync(googleRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, malformed.StatusCode);

        var googleProof = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://accounts.google.com",
            Audience = "google-client-id",
            IssuedAt = Now.UtcDateTime,
            NotBefore = Now.UtcDateTime,
            Expires = Now.AddMinutes(5).UtcDateTime,
            SigningCredentials = SigningMaterial(rsa).SigningCredentials
        });
        using var googleIdTokenRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        googleIdTokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", googleProof);
        var googleIdToken = await client.SendAsync(googleIdTokenRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, googleIdToken.StatusCode);
        await app.StopAsync();
    }

    private static TrustedSessionIdentity Owner() => new(
        "usr_owner_1",
        AccountCategories.ProjectOwner,
        AccountStates.Active,
        "family_owner_1",
        ServerVerifiedMfa: false);

    private static BuildZyncSigningMaterial SigningMaterial(RSA rsa)
    {
        var key = new RsaSecurityKey(rsa) { KeyId = KeyId };
        return new BuildZyncSigningMaterial(
            KeyId,
            new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            rsa.KeySize);
    }

    [SupportedOSPlatform("windows")]
    private static RSACng CreateCngRsa(CngExportPolicies exportPolicy)
    {
        var key = CngKey.Create(CngAlgorithm.Rsa, null, new CngKeyCreationParameters
        {
            ExportPolicy = exportPolicy
        });
        return new RSACng(key);
    }

    private sealed class CountingSigningKeyProvider : IBuildZyncSigningKeyProvider
    {
        public int SigningKeyReads { get; private set; }

        public BuildZyncSigningMaterial GetCurrentSigningMaterial()
        {
            SigningKeyReads++;
            throw new InvalidOperationException("No signing provider should be read while the production gate is closed.");
        }

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() => [];
    }

    private sealed class StaticSigningKeyProvider(RSA rsa) : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial() => SigningMaterial(rsa);

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() => [new RsaSecurityKey(rsa) { KeyId = KeyId }];
    }

    private sealed class TestActiveSessionStateResolver(ActiveSessionState? initialState) : IActiveSessionStateResolver
    {
        public ActiveSessionState? State { get; set; } = initialState;
        public string? LastUserId { get; private set; }
        public string? LastFamilyId { get; private set; }

        public ValueTask<ActiveSessionState?> ResolveAsync(
            string canonicalUserId,
            string sessionFamilyId,
            CancellationToken cancellationToken = default)
        {
            LastUserId = canonicalUserId;
            LastFamilyId = sessionFamilyId;
            return ValueTask.FromResult(State);
        }
    }
}

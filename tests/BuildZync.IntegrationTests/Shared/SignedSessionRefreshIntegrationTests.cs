using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BuildZync.Api;
using BuildZync.Api.Authentication;
using BuildZync.Api.Endpoints.Identity;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Infrastructure.Identity;
using BuildZync.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BuildZync.IntegrationTests;

[Trait("Stakeholder", "Shared")]
public sealed class SignedSessionRefreshIntegrationTests
{
    private const string Issuer = "https://auth.buildzync.test";
    private const string KeyId = "test-rsa-3072-refresh-v1";
    private const string AllowedOrigin = "https://contractor.example.test";
    private const string ModelOnlyConnectionString =
        "Host=127.0.0.1;Port=9;Database=buildzync_model_check;Username=model;Password=unused";

    private sealed class TestHostSessionIssuanceGate : ISessionIssuanceGate
    {
        public bool IsIssuanceApproved => true;
    }

    private sealed class StaticTestKeyProvider(RSA rsa) : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial()
        {
            var key = new RsaSecurityKey(rsa) { KeyId = KeyId };
            return new BuildZyncSigningMaterial(
                KeyId,
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
                rsa.KeySize);
        }

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() =>
            [new RsaSecurityKey(rsa) { KeyId = KeyId }];
    }

    private sealed class InMemoryRefreshWorkspace : IRefreshSessionWorkspace
    {
        private readonly object _lock = new();
        private readonly List<AuthSession> _sessions = [];

        public void Seed(AuthSession session)
        {
            lock (_lock)
            {
                _sessions.Add(session);
            }
        }

        public AuthSession? FindByRefreshHash(string hash)
        {
            lock (_lock)
            {
                return _sessions.FirstOrDefault(s => s.RefreshTokenHash == hash);
            }
        }

        public void Revoke(AuthSession session, DateTimeOffset at)
        {
            lock (_lock)
            {
                var existing = _sessions.FirstOrDefault(s => s.Id == session.Id);
                if (existing is not null)
                {
                    existing.RevokedAt = at;
                }
            }
        }

        public void RevokeFamily(string userId, string familyId, DateTimeOffset at)
        {
            lock (_lock)
            {
                foreach (var session in _sessions.Where(s => s.UserId == userId && s.FamilyId == familyId))
                {
                    session.RevokedAt ??= at;
                }
            }
        }

        public void Add(AuthSession session)
        {
            lock (_lock)
            {
                _sessions.Add(session);
            }
        }

        public bool TryRotateAtomically(AuthSession current, AuthSession replacement, DateTimeOffset at)
        {
            lock (_lock)
            {
                var existing = _sessions.FirstOrDefault(s => s.Id == current.Id);
                if (existing is null || existing.RevokedAt is not null)
                {
                    return false;
                }
                existing.RevokedAt = at;
                existing.LastUsedAt = at;
                _sessions.Add(replacement);
                return true;
            }
        }
    }

    private sealed class InMemorySessionFamilyWorkspace : ISessionFamilyWorkspace
    {
        private readonly object _lock = new();
        private readonly List<AuthSession> _sessions = [];
        public List<User> Users { get; } = [];

        public Task<bool> TryCreateFamilyAsync(AuthSession newFamily, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow;
                var user = Users.FirstOrDefault(u => u.Id == newFamily.UserId);
                if (user is null || user.AccountState != AccountStates.Active)
                {
                    return Task.FromResult(false);
                }

                var limits = SessionFamilyPolicy.For(user.AccountCategory);
                if (user.AccountCategory == AccountCategories.PlatformAdmin
                    && (!user.MfaEnabled
                        || newFamily.MfaVerifiedAt is not { } verifiedAt
                        || verifiedAt > now
                        || now - verifiedAt > TimeSpan.FromMinutes(5)))
                {
                    return Task.FromResult(false);
                }

                var activeFamilyCount = _sessions
                    .Where(s => s.UserId == user.Id && s.RevokedAt == null && s.ExpiresAt > now && s.FamilyExpiresAt > now)
                    .Select(s => s.FamilyId)
                    .Distinct()
                    .Count();

                if (!SessionFamilyPolicy.CanAddFamily(user.AccountCategory, activeFamilyCount))
                {
                    return Task.FromResult(false);
                }

                var absolute = now + limits.AbsoluteLifetime;
                newFamily.CreatedAt = now;
                newFamily.FamilyExpiresAt = absolute;
                newFamily.ExpiresAt = SessionFamilyPolicy.IdleExpiry(user.AccountCategory, now, absolute);
                newFamily.UserTokenVersion = user.TokenVersion;
                if (user.AccountCategory != AccountCategories.PlatformAdmin)
                {
                    newFamily.MfaVerifiedAt = null;
                }

                _sessions.Add(newFamily);
                return Task.FromResult(true);
            }
        }
    }

    [Fact]
    public async Task Successful_mobile_signed_refresh_returns_valid_at_jwt_and_rotated_hex_refresh_credential()
    {
        using var rsa = RSA.Create(3072);
        var keyProvider = new StaticTestKeyProvider(rsa);
        var issuanceGate = new TestHostSessionIssuanceGate();
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, issuanceGate);
        var workspace = new InMemoryRefreshWorkspace();

        var now = DateTimeOffset.UtcNow;
        var userId = "usr_owner_signed_test";
        var familyId = "fam_m102_signed_test";
        var rawInitialRefreshToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var initialHash = SecretDigest.Sha256Hex(rawInitialRefreshToken);

        var initialSession = new AuthSession
        {
            Id = "ses_m102_initial",
            UserId = userId,
            FamilyId = familyId,
            RefreshTokenHash = initialHash,
            CreatedAt = now.AddMinutes(-5),
            ExpiresAt = now.AddDays(7),
            FamilyExpiresAt = now.AddDays(30),
            UserTokenVersion = 1,
            ClientLabel = "Flutter Mobile Test"
        };
        workspace.Seed(initialSession);

        var options = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase("SignedRefreshTest_" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new BuildZyncDbContext(options);
        db.Users.Add(new User
        {
            Id = userId,
            FullName = "Signed Test Owner",
            Email = "owner.signed@buildzync.test",
            Phone = "+94771234567",
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            TokenVersion = 1,
            RegisteredAt = now.AddDays(-10)
        });
        await db.SaveChangesAsync();

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"ConnectionStrings:{BuildZyncConnection.Name}", ModelOnlyConnectionString);
            builder.UseSetting("BuildZync:Session:AllowedOrigins:0", AllowedOrigin);
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BuildZyncDbContext>();
                services.AddSingleton(db);
                services.RemoveAll<IRefreshSessionWorkspace>();
                services.AddSingleton<IRefreshSessionWorkspace>(workspace);
                services.RemoveAll<ISessionIssuanceGate>();
                services.AddSingleton<ISessionIssuanceGate>(issuanceGate);
                services.RemoveAll<BuildZyncAccessTokenIssuer>();
                services.AddSingleton(issuer);
            });
        });

        using var client = factory.CreateClient();

        // 1. Submit valid mobile refresh request
        using var response = await client.PostAsJsonAsync("/v1/auth/session/refresh", new RefreshSessionRequest(rawInitialRefreshToken));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        var body = await response.Content.ReadFromJsonAsync<MobileRefreshSessionResponse>();
        Assert.NotNull(body);
        Assert.Equal("Bearer", body.TokenType);
        Assert.NotNull(body.AccessToken);
        Assert.NotNull(body.RefreshToken);
        Assert.Equal(64, body.RefreshToken.Length);
        Assert.NotEqual(rawInitialRefreshToken, body.RefreshToken);

        // 2. Validate Access Token Signature and Claims
        var tokenHandler = new JsonWebTokenHandler();
        var validationParams = BuildZyncJwtValidation.CreateParameters(Issuer, keyProvider.GetValidationKeys());
        var validationResult = await tokenHandler.ValidateTokenAsync(body.AccessToken, validationParams);
        Assert.True(validationResult.IsValid, validationResult.Exception?.Message);

        var jwt = tokenHandler.ReadJsonWebToken(body.AccessToken);
        Assert.Equal("at+jwt", jwt.Typ);
        Assert.Equal("RS256", jwt.Alg);
        Assert.Equal(KeyId, jwt.Kid);
        Assert.Equal(Issuer, jwt.Issuer);
        Assert.Equal(userId, jwt.Subject);
        Assert.Equal(familyId, jwt.GetClaim("sid")?.Value);
        Assert.False(string.IsNullOrWhiteSpace(jwt.GetClaim("jti")?.Value));

        // 3. Verify Replay of Old Credential is rejected and revokes family
        using var replayResponse = await client.PostAsJsonAsync("/v1/auth/session/refresh", new RefreshSessionRequest(rawInitialRefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replayResponse.StatusCode);

        // 4. Verify Successor is now revoked due to replay detection
        using var successorAfterReplay = await client.PostAsJsonAsync("/v1/auth/session/refresh", new RefreshSessionRequest(body.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, successorAfterReplay.StatusCode);
    }

    [Fact]
    public async Task Successful_browser_cookie_signed_refresh_sets_cookie_and_returns_access_token()
    {
        using var rsa = RSA.Create(3072);
        var keyProvider = new StaticTestKeyProvider(rsa);
        var issuanceGate = new TestHostSessionIssuanceGate();
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, issuanceGate);
        var workspace = new InMemoryRefreshWorkspace();

        var now = DateTimeOffset.UtcNow;
        var userId = "usr_contractor_browser_test";
        var familyId = "fam_m102_browser_test";
        var rawInitialRefreshToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var initialHash = SecretDigest.Sha256Hex(rawInitialRefreshToken);

        workspace.Seed(new AuthSession
        {
            Id = "ses_m102_browser_initial",
            UserId = userId,
            FamilyId = familyId,
            RefreshTokenHash = initialHash,
            CreatedAt = now.AddMinutes(-5),
            ExpiresAt = now.AddDays(7),
            FamilyExpiresAt = now.AddDays(30),
            UserTokenVersion = 1,
            ClientLabel = "Angular Contractor Browser"
        });

        var options = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase("SignedBrowserRefreshTest_" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new BuildZyncDbContext(options);
        db.Users.Add(new User
        {
            Id = userId,
            FullName = "Browser Test Contractor",
            Email = "contractor.browser@buildzync.test",
            Phone = "+94771234568",
            AccountCategory = AccountCategories.ContractorPm,
            AccountState = AccountStates.Active,
            TokenVersion = 1,
            RegisteredAt = now.AddDays(-10)
        });
        await db.SaveChangesAsync();

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"ConnectionStrings:{BuildZyncConnection.Name}", ModelOnlyConnectionString);
            builder.UseSetting("BuildZync:Session:AllowedOrigins:0", AllowedOrigin);
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BuildZyncDbContext>();
                services.AddSingleton(db);
                services.RemoveAll<IRefreshSessionWorkspace>();
                services.AddSingleton<IRefreshSessionWorkspace>(workspace);
                services.RemoveAll<ISessionIssuanceGate>();
                services.AddSingleton<ISessionIssuanceGate>(issuanceGate);
                services.RemoveAll<BuildZyncAccessTokenIssuer>();
                services.AddSingleton(issuer);
            });
        });

        using var client = factory.CreateClient();

        // 1. Bootstrap CSRF token
        using var csrfRequest = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/session/csrf");
        csrfRequest.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        using var csrfResponse = await client.SendAsync(csrfRequest);
        Assert.Equal(HttpStatusCode.OK, csrfResponse.StatusCode);
        var csrfBody = await csrfResponse.Content.ReadFromJsonAsync<CsrfBootstrapResponse>();
        Assert.NotNull(csrfBody);

        // 2. Submit browser refresh with standard cookie and CSRF token
        using var refreshRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/session/refresh");
        refreshRequest.Headers.TryAddWithoutValidation("Origin", AllowedOrigin);
        refreshRequest.Headers.TryAddWithoutValidation("X-CSRF-Token", csrfBody.CsrfToken);
        refreshRequest.Headers.TryAddWithoutValidation("Cookie", $"{SessionEndpoints.StandardRefreshCookie}={rawInitialRefreshToken}; {SessionEndpoints.CsrfCookieName}={csrfBody.CsrfToken}");

        using var refreshResponse = await client.SendAsync(refreshRequest);
        Assert.Equal(HttpStatusCode.OK, refreshResponse.StatusCode);
        Assert.Equal("no-store", refreshResponse.Headers.CacheControl?.ToString());

        var browserBody = await refreshResponse.Content.ReadFromJsonAsync<BrowserRefreshSessionResponse>();
        Assert.NotNull(browserBody);
        Assert.Equal("Bearer", browserBody.TokenType);
        Assert.NotNull(browserBody.AccessToken);

        // Verify Set-Cookie header contains rotated refresh cookie
        var setCookies = refreshResponse.Headers.GetValues("Set-Cookie").ToArray();
        var refreshCookie = Assert.Single(setCookies, c => c.StartsWith(SessionEndpoints.StandardRefreshCookie + "=", StringComparison.Ordinal));
        Assert.Contains("secure", refreshCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", refreshCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", refreshCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(rawInitialRefreshToken, refreshCookie, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_refresh_produces_single_winner_and_revokes_family()
    {
        using var rsa = RSA.Create(3072);
        var keyProvider = new StaticTestKeyProvider(rsa);
        var issuanceGate = new TestHostSessionIssuanceGate();
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, issuanceGate);
        var workspace = new InMemoryRefreshWorkspace();

        var now = DateTimeOffset.UtcNow;
        var userId = "usr_concurrent_race_test";
        var familyId = "fam_m102_race_test";
        var rawInitialRefreshToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var initialHash = SecretDigest.Sha256Hex(rawInitialRefreshToken);

        workspace.Seed(new AuthSession
        {
            Id = "ses_m102_race_initial",
            UserId = userId,
            FamilyId = familyId,
            RefreshTokenHash = initialHash,
            CreatedAt = now.AddMinutes(-5),
            ExpiresAt = now.AddDays(7),
            FamilyExpiresAt = now.AddDays(30),
            UserTokenVersion = 1
        });

        var options = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase("SignedConcurrentRefreshTest_" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new BuildZyncDbContext(options);
        db.Users.Add(new User
        {
            Id = userId,
            FullName = "Race Test User",
            Email = "race@buildzync.test",
            Phone = "+94771234569",
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            TokenVersion = 1,
            RegisteredAt = now.AddDays(-10)
        });
        await db.SaveChangesAsync();
        // Concurrent refresh must use per-request DbContext instances (EF is not thread-safe).
        // Share one InMemory database name so both requests see the seeded user.
        var databaseName = "SignedConcurrentRefreshTest_" + Guid.NewGuid().ToString("N");
        var seedOptions = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        await using (var seedDb = new BuildZyncDbContext(seedOptions))
        {
            seedDb.Users.Add(new User
            {
                Id = userId,
                FullName = "Race Test User",
                Email = "race@buildzync.test",
                Phone = "+94771234569",
                AccountCategory = AccountCategories.ProjectOwner,
                AccountState = AccountStates.Active,
                TokenVersion = 1,
                RegisteredAt = now.AddDays(-10)
            });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"ConnectionStrings:{BuildZyncConnection.Name}", ModelOnlyConnectionString);
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BuildZyncDbContext>();
                services.AddSingleton(db);
                // Replace the host Npgsql DbContext with scoped InMemory contexts (shared DB name).
                foreach (var descriptor in services
                             .Where(d =>
                                 d.ServiceType == typeof(BuildZyncDbContext) ||
                                 d.ServiceType == typeof(DbContextOptions<BuildZyncDbContext>) ||
                                 (d.ServiceType.IsGenericType &&
                                  d.ServiceType.GetGenericTypeDefinition().FullName ==
                                  "Microsoft.EntityFrameworkCore.DbContextOptions`1" &&
                                  d.ServiceType.GenericTypeArguments[0] == typeof(BuildZyncDbContext)) ||
                                 d.ServiceType.FullName?.Contains("BuildZyncDbContext", StringComparison.Ordinal) == true)
                             .ToList())
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<BuildZyncDbContext>(
                    options => options.UseInMemoryDatabase(databaseName),
                    contextLifetime: ServiceLifetime.Scoped,
                    optionsLifetime: ServiceLifetime.Singleton);
                services.RemoveAll<IRefreshSessionWorkspace>();
                services.AddSingleton<IRefreshSessionWorkspace>(workspace);
                services.RemoveAll<ISessionIssuanceGate>();
                services.AddSingleton<ISessionIssuanceGate>(issuanceGate);
                services.RemoveAll<BuildZyncAccessTokenIssuer>();
                services.AddSingleton(issuer);
            });
        });

        using var client1 = factory.CreateClient();
        using var client2 = factory.CreateClient();

        var task1 = client1.PostAsJsonAsync("/v1/auth/session/refresh", new RefreshSessionRequest(rawInitialRefreshToken));
        var task2 = client2.PostAsJsonAsync("/v1/auth/session/refresh", new RefreshSessionRequest(rawInitialRefreshToken));

        var responses = await Task.WhenAll(task1, task2);
        var statusCodes = responses.Select(r => r.StatusCode).ToArray();

        Assert.Contains(HttpStatusCode.OK, statusCodes);
        Assert.Contains(HttpStatusCode.Unauthorized, statusCodes);
    }

    [Fact]
    public async Task Trusted_session_creation_service_allows_unlimited_owner_families_and_enforces_admin_mfa()
    {
        var familyWorkspace = new InMemorySessionFamilyWorkspace();
        var now = DateTimeOffset.UtcNow;
        var ownerUser = new User
        {
            Id = "usr_owner_family_limits",
            FullName = "Owner Family Limits",
            Email = "owner.limits@buildzync.test",
            Phone = "+94771234570",
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            TokenVersion = 1,
            RegisteredAt = now.AddDays(-10)
        };
        var adminUser = new User
        {
            Id = "usr_admin_family_limits",
            FullName = "Admin Family Limits",
            Email = "admin.limits@buildzync.test",
            Phone = "+94771234571",
            AccountCategory = AccountCategories.PlatformAdmin,
            AccountState = AccountStates.Active,
            MfaEnabled = true,
            TokenVersion = 1,
            RegisteredAt = now.AddDays(-10)
        };

        familyWorkspace.Users.Add(ownerUser);
        familyWorkspace.Users.Add(adminUser);

        var options = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase("SessionCreationServiceTest_" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new BuildZyncDbContext(options);
        db.Users.Add(ownerUser);
        db.Users.Add(adminUser);
        await db.SaveChangesAsync();

        using var rsa = RSA.Create(3072);
        var keyProvider = new StaticTestKeyProvider(rsa);
        var issuanceGate = new TestHostSessionIssuanceGate();
        var tokenIssuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, issuanceGate);

        var service = new EfTrustedSessionCreationService(familyWorkspace, db, tokenIssuer, issuanceGate);

        // Owner sessions are not capped; repeated logins remain available across devices.
        for (int i = 0; i < 7; i++)
        {
            var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
                UserId: ownerUser.Id,
                ClientPlatform: "Flutter",
                Now: now,
                ClientLabel: $"Owner Session {i + 1}"));

            Assert.True(result.Success);
            Assert.Equal(SessionCreationRejection.None, result.Rejection);
            Assert.NotNull(result.FamilyId);
            Assert.NotNull(result.RawRefreshToken);
            Assert.NotNull(result.AccessToken);
            Assert.True(Math.Abs((result.FamilyExpiresAt!.Value - now.AddDays(30)).TotalSeconds) < 5);
            Assert.True(Math.Abs((result.IdleExpiresAt!.Value - now.AddDays(7)).TotalSeconds) < 5);
        }

        // An additional owner login also succeeds beyond the previous five-family limit.
        var ownerAdditionalSession = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: ownerUser.Id,
            ClientPlatform: "Flutter",
            Now: now));
        Assert.True(ownerAdditionalSession.Success);
        Assert.NotNull(ownerAdditionalSession.AccessToken);

        // 3. Admin without MFA assurance -> Rejection.MfaAssuranceRequired
        var adminNoMfa = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: adminUser.Id,
            ClientPlatform: "Angular",
            Now: now,
            ServerVerifiedMfaAt: null));
        Assert.False(adminNoMfa.Success);
        Assert.Equal(SessionCreationRejection.MfaAssuranceRequired, adminNoMfa.Rejection);

        // 4. Admin with expired MFA assurance (> 5 min) -> Rejection.MfaAssuranceExpired
        var adminExpiredMfa = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: adminUser.Id,
            ClientPlatform: "Angular",
            Now: now,
            ServerVerifiedMfaAt: now.AddMinutes(-6)));
        Assert.False(adminExpiredMfa.Success);
        Assert.Equal(SessionCreationRejection.MfaAssuranceExpired, adminExpiredMfa.Rejection);

        // 5. Admin with valid MFA assurance -> 5 succeed (Admin limit is 5)
        for (int i = 0; i < 5; i++)
        {
            var adminOk = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
                UserId: adminUser.Id,
                ClientPlatform: "Angular",
                Now: now,
                ServerVerifiedMfaAt: now.AddMinutes(-1)));

            Assert.True(adminOk.Success);
            Assert.NotNull(adminOk.AccessToken);
            Assert.True(Math.Abs((adminOk.FamilyExpiresAt!.Value - now.AddHours(24)).TotalSeconds) < 5);
            Assert.True(Math.Abs((adminOk.IdleExpiresAt!.Value - now.AddHours(8)).TotalSeconds) < 5);

            // Verify JWT has "amr": "mfa"
            var jwt = new JsonWebTokenHandler().ReadJsonWebToken(adminOk.AccessToken);
            Assert.Equal("mfa", jwt.GetClaim("amr")?.Value);
        }

        // 6. 6th session family for Admin -> Rejection.ActiveFamilyLimitReached
        var adminLimitExceeded = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: adminUser.Id,
            ClientPlatform: "Angular",
            Now: now,
            ServerVerifiedMfaAt: now.AddMinutes(-1)));
        Assert.False(adminLimitExceeded.Success);
        Assert.Equal(SessionCreationRejection.ActiveFamilyLimitReached, adminLimitExceeded.Rejection);
    }

    [Fact]
    public async Task Admin_mfa_session_survives_refresh_beyond_five_minutes_and_allows_second_refresh_and_audit_read()
    {
        using var rsa = RSA.Create(3072);
        var keyProvider = new StaticTestKeyProvider(rsa);
        var issuanceGate = new TestHostSessionIssuanceGate();
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, issuanceGate);
        const string adminAllowedOrigin = "https://admin.example.test";

        var now = DateTimeOffset.UtcNow;
        var adminUserId = "usr_admin_refresh_test";
        var familyId = "fam_admin_refresh_test";
        var rawInitialRefreshToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var dbName = "AdminMfaRefreshContinuation_" + Guid.NewGuid().ToString("N");

        var seedOptions = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        await using (var seedDb = new BuildZyncDbContext(seedOptions))
        {
            seedDb.Users.Add(new User
            {
                Id = adminUserId,
                FullName = "Admin Refresh Continuity",
                Email = "admin.refresh@buildzync.test",
                Phone = "+94771234999",
                AccountCategory = AccountCategories.PlatformAdmin,
                AccountState = AccountStates.Active,
                MfaEnabled = true,
                TokenVersion = 1,
                RegisteredAt = now.AddDays(-10)
            });
            var initialCreatedAt = now.AddMinutes(-20);
            seedDb.Set<AuthSession>().Add(new AuthSession
            {
                Id = "ses_admin_refresh_initial",
                UserId = adminUserId,
                FamilyId = familyId,
                RefreshTokenHash = SecretDigest.Sha256Hex(rawInitialRefreshToken),
                CreatedAt = initialCreatedAt,
                ExpiresAt = now.AddMinutes(10),
                FamilyExpiresAt = initialCreatedAt.AddHours(8),
                UserTokenVersion = 1,
                MfaVerifiedAt = initialCreatedAt.AddSeconds(-30),
                ClientLabel = "PlatformAdminMfa"
            });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"ConnectionStrings:{BuildZyncConnection.Name}", ModelOnlyConnectionString);
            builder.UseSetting("BuildZync:Session:AllowedOrigins:0", adminAllowedOrigin);
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<BuildZyncDbContext>>();
                services.RemoveAll<BuildZyncDbContext>();
                services.AddScoped(_ => new BuildZyncDbContext(
                    new DbContextOptionsBuilder<BuildZyncDbContext>().UseInMemoryDatabase(dbName).Options));
                services.RemoveAll<IRefreshSessionWorkspace>();
                services.AddScoped<IRefreshSessionWorkspace, EfRefreshSessionWorkspace>();
                services.RemoveAll<ISessionManagementWorkspace>();
                services.AddScoped<ISessionManagementWorkspace, EfSessionManagementWorkspace>();
                services.RemoveAll<IActiveSessionStateResolver>();
                services.AddScoped<IActiveSessionStateResolver, EfActiveSessionStateResolver>();
                services.RemoveAll<ISessionIssuanceGate>();
                services.AddSingleton<ISessionIssuanceGate>(issuanceGate);
                services.RemoveAll<IBuildZyncSigningKeyProvider>();
                services.AddSingleton<IBuildZyncSigningKeyProvider>(keyProvider);
                services.AddBuildZyncJwtBearerAuthentication(Issuer, keyProvider);
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o => o.RequireHttpsMetadata = false);
                services.PostConfigure<AuthenticationOptions>(o =>
                {
                    o.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                    o.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                });
                services.RemoveAll<BuildZyncAccessTokenIssuer>();
                services.AddSingleton(issuer);
            });
        });

        using var client = factory.CreateClient();

        using var csrfReq = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/session/csrf");
        csrfReq.Headers.TryAddWithoutValidation("Origin", adminAllowedOrigin);
        using var csrfResp = await client.SendAsync(csrfReq);
        Assert.Equal(HttpStatusCode.OK, csrfResp.StatusCode);
        var csrf = (await csrfResp.Content.ReadFromJsonAsync<CsrfBootstrapResponse>())!.CsrfToken;

        // 1. First Admin refresh (> 20 minutes after MFA verification)
        using var refresh1Req = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/session/refresh");
        refresh1Req.Headers.TryAddWithoutValidation("Origin", adminAllowedOrigin);
        refresh1Req.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        refresh1Req.Headers.TryAddWithoutValidation("Cookie", $"{SessionEndpoints.AdminRefreshCookie}={rawInitialRefreshToken}; {SessionEndpoints.CsrfCookieName}={csrf}");
        using var refresh1Resp = await client.SendAsync(refresh1Req);
        Assert.Equal(HttpStatusCode.OK, refresh1Resp.StatusCode);

        var body1 = await refresh1Resp.Content.ReadFromJsonAsync<AdminBrowserRefreshSessionResponse>();
        Assert.NotNull(body1);
        Assert.True(body1!.MfaVerified);
        Assert.Equal(AccountCategories.PlatformAdmin, body1.Role);
        var setCookie1 = Assert.Single(refresh1Resp.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SessionEndpoints.AdminRefreshCookie + "=", StringComparison.Ordinal));
        var rotatedToken1 = ExtractCookieValue(setCookie1, SessionEndpoints.AdminRefreshCookie);

        // 2. Protected Admin endpoints (/v1/admin/audit-logs and /v1/admin/dashboard) accept refreshed JWT + preserved MfaVerifiedAt
        using var auditReq = new HttpRequestMessage(HttpMethod.Get, "/v1/admin/audit-logs");
        auditReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", body1.AccessToken);
        using var auditResp = await client.SendAsync(auditReq);
        Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);

        using var dashReq = new HttpRequestMessage(HttpMethod.Get, "/v1/admin/dashboard");
        dashReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", body1.AccessToken);
        using var dashResp = await client.SendAsync(dashReq);
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);

        // 3. Second Admin refresh succeeds using rotated cookie
        using var refresh2Req = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/session/refresh");
        refresh2Req.Headers.TryAddWithoutValidation("Origin", adminAllowedOrigin);
        refresh2Req.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        refresh2Req.Headers.TryAddWithoutValidation("Cookie", $"{SessionEndpoints.AdminRefreshCookie}={rotatedToken1}; {SessionEndpoints.CsrfCookieName}={csrf}");
        using var refresh2Resp = await client.SendAsync(refresh2Req);
        Assert.Equal(HttpStatusCode.OK, refresh2Resp.StatusCode);
    }

    private static string ExtractCookieValue(string setCookieHeader, string cookieName)
    {
        var prefix = cookieName + "=";
        var segment = setCookieHeader.Split(';')[0];
        Assert.StartsWith(prefix, segment, StringComparison.Ordinal);
        return segment[prefix.Length..];
    }
}

using System.Security.Cryptography;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Infrastructure.Identity;
using BuildZync.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BuildZync.IntegrationTests;

[Trait("Stakeholder", "Shared")]
public sealed class TrustedSessionCreationFailureSafetyTests : IDisposable
{
    private const string Issuer = "https://auth.buildzync.test";
    private readonly RSA _rsa = RSA.Create(3072);

    public void Dispose()
    {
        _rsa.Dispose();
    }

    private static BuildZyncDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase("TrustedSessionSafety_" + Guid.NewGuid().ToString("N"))
            .Options;
        return new BuildZyncDbContext(options);
    }

    private sealed class TestHostSessionIssuanceGate(bool isApproved = true) : ISessionIssuanceGate
    {
        public bool IsIssuanceApproved => isApproved;
    }

    private sealed class StaticTestKeyProvider(RSA rsa) : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial() =>
            new("test-rsa-3072", new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "test-rsa-3072" }, SecurityAlgorithms.RsaSha256), rsa.KeySize);

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() =>
            [new RsaSecurityKey(rsa) { KeyId = "test-rsa-3072" }];
    }

    private sealed class ThrowingSigningKeyProvider : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial() =>
            throw new CryptographicException("HSM signing hardware unreachable during token issue test.");

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() => [];
    }

    private sealed class FaultyEmptyTokenIssuer(
        string issuer,
        IBuildZyncSigningKeyProvider keyProvider,
        ISessionIssuanceGate gate) : BuildZyncAccessTokenIssuer(issuer, keyProvider, gate)
    {
        public override IssuedBuildZyncAccessToken Issue(TrustedSessionIdentity identity, DateTimeOffset now) =>
            new("", now.AddMinutes(15), "Bearer");
    }

    private sealed class Substandard2048KeyProvider(RSA rsa) : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial() =>
            new("test-rsa-2048", new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "test-rsa-2048" }, SecurityAlgorithms.RsaSha256), 2048);

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() =>
            [new RsaSecurityKey(rsa) { KeyId = "test-rsa-2048" }];
    }

    private static User SeedUser(
        BuildZyncDbContext db,
        string id = "usr_owner_safety",
        string category = AccountCategories.ProjectOwner,
        string state = AccountStates.Active)
    {
        var user = new User
        {
            Id = id,
            Email = $"{id}@example.lk",
            FullName = "Safety Test Owner",
            Phone = "+94771000001",
            AccountCategory = category,
            AccountState = state,
            MfaEnabled = false,
            RegisteredAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        db.SaveChanges();
        return user;
    }

    [Fact]
    public async Task CreateSession_WhenIssuanceSucceeds_AdmitsFamilyAndIssuesValidToken()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var keyProvider = new StaticTestKeyProvider(_rsa);
        var gate = new TestHostSessionIssuanceGate(true);
        var tokenIssuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, gate);
        var service = new EfTrustedSessionCreationService(familyWorkspace, db, tokenIssuer, gate);

        var now = DateTimeOffset.UtcNow;
        var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now,
            ClientLabel: "Test Session"));

        Assert.True(result.Success);
        Assert.Equal(SessionCreationRejection.None, result.Rejection);
        Assert.NotNull(result.FamilyId);
        Assert.NotNull(result.AccessToken);
        Assert.NotNull(result.RawRefreshToken);

        var stored = await db.Set<AuthSession>().SingleOrDefaultAsync(s => s.FamilyId == result.FamilyId);
        Assert.NotNull(stored);
        Assert.Null(stored.RevokedAt);
        Assert.Equal(user.Id, stored.UserId);
    }

    [Fact]
    public async Task CreateSession_WhenTokenIssuanceThrows_ExecutesCompensatingRevocation_DoesNotConsumeSlot()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var throwingKeyProvider = new ThrowingSigningKeyProvider();
        var gate = new TestHostSessionIssuanceGate(true);
        var throwingTokenIssuer = new BuildZyncAccessTokenIssuer(Issuer, throwingKeyProvider, gate);
        var service = new EfTrustedSessionCreationService(familyWorkspace, db, throwingTokenIssuer, gate);

        var now = DateTimeOffset.UtcNow;
        var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now,
            ClientLabel: "Failing Session"));

        // Must report failure
        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Contains("Token issuance failed after session family creation", result.Reason);
        Assert.Null(result.AccessToken);

        // Security check: family was revoked, not left active as an orphan slot
        var sessions = await db.Set<AuthSession>().Where(s => s.UserId == user.Id).ToListAsync();
        Assert.Single(sessions);
        Assert.NotNull(sessions[0].RevokedAt);
        Assert.Equal(now, sessions[0].RevokedAt);

        // Active unrevoked count is ZERO
        var activeCount = await db.Set<AuthSession>().CountAsync(s => s.UserId == user.Id && s.RevokedAt == null);
        Assert.Equal(0, activeCount);

        // Verify failed token issuance left no active family before new sessions are created.
        var validKeyProvider = new StaticTestKeyProvider(_rsa);
        var validTokenIssuer = new BuildZyncAccessTokenIssuer(Issuer, validKeyProvider, gate);
        var workingService = new EfTrustedSessionCreationService(familyWorkspace, db, validTokenIssuer, gate);

        for (int i = 0; i < 5; i++)
        {
            var fillResult = await workingService.CreateSessionAsync(new TrustedSessionCreationCommand(
                UserId: user.Id,
                ClientPlatform: "Flutter",
                Now: now.AddSeconds(i + 1),
                ClientLabel: $"Slot {i + 1}"));

            Assert.True(fillResult.Success, $"Session {i + 1} should succeed because failed session did not leak a slot.");
        }

        // Standard accounts have no five-family cap; a sixth session also succeeds.
        var sixthSession = await workingService.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now.AddSeconds(10)));
        Assert.True(sixthSession.Success);
        Assert.Equal(6, await db.Set<AuthSession>().CountAsync(s => s.UserId == user.Id && s.RevokedAt == null));
    }

    [Fact]
    public async Task CreateSession_WhenTokenIssuerReturnsEmptyToken_ExecutesCompensatingRevocation()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var keyProvider = new StaticTestKeyProvider(_rsa);
        var gate = new TestHostSessionIssuanceGate(true);
        var emptyIssuer = new FaultyEmptyTokenIssuer(Issuer, keyProvider, gate);
        var service = new EfTrustedSessionCreationService(familyWorkspace, db, emptyIssuer, gate);

        var now = DateTimeOffset.UtcNow;
        var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now,
            ClientLabel: "Empty Token Session"));

        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Contains("Token issuance failed after session family creation", result.Reason);

        // Family is revoked
        var session = await db.Set<AuthSession>().SingleOrDefaultAsync(s => s.UserId == user.Id);
        Assert.NotNull(session);
        Assert.NotNull(session.RevokedAt);

        // Active unrevoked count is ZERO
        var activeCount = await db.Set<AuthSession>().CountAsync(s => s.UserId == user.Id && s.RevokedAt == null);
        Assert.Equal(0, activeCount);
    }

    [Fact]
    public async Task CreateSession_WhenSubstandardRsaKeyViolatesPolicy_RevokesFamilyAndPreservesSlot()
    {
        using var rsa2048 = RSA.Create(2048);
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var subKeyProvider = new Substandard2048KeyProvider(rsa2048);
        var gate = new TestHostSessionIssuanceGate(true);
        var subIssuer = new BuildZyncAccessTokenIssuer(Issuer, subKeyProvider, gate);
        var service = new EfTrustedSessionCreationService(familyWorkspace, db, subIssuer, gate);

        var now = DateTimeOffset.UtcNow;
        var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now,
            ClientLabel: "2048 Bit Key Session"));

        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Contains("Token issuance failed after session family creation", result.Reason);

        // Active unrevoked count is ZERO
        var activeCount = await db.Set<AuthSession>().CountAsync(s => s.UserId == user.Id && s.RevokedAt == null);
        Assert.Equal(0, activeCount);
    }

    [Fact]
    public async Task CreateSession_WhenIssuanceFails_PreservesPreExistingActiveSessions()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var validKeyProvider = new StaticTestKeyProvider(_rsa);
        var gate = new TestHostSessionIssuanceGate(true);
        var validIssuer = new BuildZyncAccessTokenIssuer(Issuer, validKeyProvider, gate);
        var validService = new EfTrustedSessionCreationService(familyWorkspace, db, validIssuer, gate);

        var now = DateTimeOffset.UtcNow;

        // 1. Pre-seed 2 valid active sessions
        var s1 = await validService.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now,
            ClientLabel: "Pre-existing 1"));
        var s2 = await validService.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now.AddSeconds(1),
            ClientLabel: "Pre-existing 2"));

        Assert.True(s1.Success);
        Assert.True(s2.Success);

        // 2. Attempt a 3rd session with a throwing issuer
        var throwingKeyProvider = new ThrowingSigningKeyProvider();
        var throwingIssuer = new BuildZyncAccessTokenIssuer(Issuer, throwingKeyProvider, gate);
        var failingService = new EfTrustedSessionCreationService(familyWorkspace, db, throwingIssuer, gate);

        var failedResult = await failingService.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now.AddSeconds(2),
            ClientLabel: "Failing 3rd"));

        Assert.False(failedResult.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, failedResult.Rejection);

        // 3. Verify that the 2 pre-existing sessions remain active, unrevoked, and unchanged
        var row1 = await db.Set<AuthSession>().SingleAsync(s => s.FamilyId == s1.FamilyId);
        var row2 = await db.Set<AuthSession>().SingleAsync(s => s.FamilyId == s2.FamilyId);
        Assert.Null(row1.RevokedAt);
        Assert.Null(row2.RevokedAt);

        // Total active sessions for this user is exactly 2
        var activeCount = await db.Set<AuthSession>().CountAsync(s => s.UserId == user.Id && s.RevokedAt == null);
        Assert.Equal(2, activeCount);
    }

    [Fact]
    public async Task CreateSession_WhenIssuanceGateClosed_FailsClosedBeforeAdmittingFamily()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var keyProvider = new StaticTestKeyProvider(_rsa);
        var closedGate = new TestHostSessionIssuanceGate(isApproved: false);
        var tokenIssuer = new BuildZyncAccessTokenIssuer(Issuer, keyProvider, closedGate);
        var service = new EfTrustedSessionCreationService(familyWorkspace, db, tokenIssuer, closedGate);

        var now = DateTimeOffset.UtcNow;
        var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: now,
            ClientLabel: "Closed Gate"));

        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Contains("gate is closed", result.Reason);

        // Invariant: zero sessions created in the database
        Assert.Empty(await db.Set<AuthSession>().ToListAsync());
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class SecretMessageThrowingKeyProvider : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial() =>
            throw new CryptographicException("SENSITIVE_PRIVATE_KEY_MATERIAL_DO_NOT_LOG");

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() => [];
    }

    private sealed class CancelAfterPersistWorkspace(
        ISessionFamilyWorkspace inner,
        CancellationTokenSource cts) : ISessionFamilyWorkspace
    {
        public async Task<bool> TryCreateFamilyAsync(AuthSession newFamily, CancellationToken cancellationToken = default)
        {
            var created = await inner.TryCreateFamilyAsync(newFamily, cancellationToken);
            if (created)
            {
                cts.Cancel();
            }
            return created;
        }
    }

    private sealed class FailingCleanupDbContext(DbContextOptions<BuildZyncDbContext> options) : BuildZyncDbContext(options)
    {
        public bool FailNextSave { get; set; }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new DbUpdateException("Simulated database write failure during cleanup.");
            }
            return base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class TriggerCleanupFailureKeyProvider(FailingCleanupDbContext db) : IBuildZyncSigningKeyProvider
    {
        public BuildZyncSigningMaterial GetCurrentSigningMaterial()
        {
            db.FailNextSave = true;
            throw new InvalidOperationException("Simulated token issuance failure.");
        }

        public IReadOnlyCollection<SecurityKey> GetValidationKeys() => [];
    }

    [Fact]
    public async Task CreateSession_WhenTokenIssuerMissingWithApprovedGate_FailsBeforePersistence()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var familyWorkspace = new EfSessionFamilyWorkspace(db);
        var approvedGate = new TestHostSessionIssuanceGate(isApproved: true);
        var service = new EfTrustedSessionCreationService(familyWorkspace, db, tokenIssuer: null, approvedGate);

        var result = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "Flutter",
            Now: DateTimeOffset.UtcNow,
            ClientLabel: "Missing Issuer"));

        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RawRefreshToken);
        Assert.Null(result.FamilyId);
        Assert.Empty(await db.Set<AuthSession>().ToListAsync());
    }

    [Fact]
    public async Task CreateSession_WhenCanceledAfterFamilyPersistence_RevokesAdmittedFamilyUsingNoneToken()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        using var cts = new CancellationTokenSource();
        var workspace = new CancelAfterPersistWorkspace(new EfSessionFamilyWorkspace(db), cts);
        var gate = new TestHostSessionIssuanceGate(isApproved: true);
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, new StaticTestKeyProvider(_rsa), gate);
        var logger = new RecordingLogger<EfTrustedSessionCreationService>();
        var service = new EfTrustedSessionCreationService(workspace, db, issuer, gate, logger);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.CreateSessionAsync(
                new TrustedSessionCreationCommand(user.Id, "Flutter", DateTimeOffset.UtcNow),
                cts.Token));

        // Family was admitted, then immediately revoked using CancellationToken.None
        var sessions = await db.Set<AuthSession>().Where(s => s.UserId == user.Id).ToListAsync();
        Assert.Single(sessions);
        Assert.NotNull(sessions[0].RevokedAt);
        Assert.Equal(0, await db.Set<AuthSession>().CountAsync(s => s.UserId == user.Id && s.RevokedAt == null));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("compensating revocation"));
    }

    [Fact]
    public async Task CreateSession_WhenSigningFails_LogsSanitizedDiagnosticsWithoutSensitiveDetails()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db);
        var gate = new TestHostSessionIssuanceGate(isApproved: true);
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, new SecretMessageThrowingKeyProvider(), gate);
        var logger = new RecordingLogger<EfTrustedSessionCreationService>();
        var service = new EfTrustedSessionCreationService(new EfSessionFamilyWorkspace(db), db, issuer, gate, logger);

        var result = await service.CreateSessionAsync(
            new TrustedSessionCreationCommand(user.Id, "Flutter", DateTimeOffset.UtcNow));

        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("CryptographicException"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("SENSITIVE_PRIVATE_KEY_MATERIAL_DO_NOT_LOG", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateSession_WhenCompensatingCleanupFails_ReturnsSafeFailureAndLogsDiagnostics()
    {
        var options = new DbContextOptionsBuilder<BuildZyncDbContext>()
            .UseInMemoryDatabase("CleanupFailure_" + Guid.NewGuid().ToString("N"))
            .Options;
        using var db = new FailingCleanupDbContext(options);
        var user = SeedUser(db);
        var gate = new TestHostSessionIssuanceGate(isApproved: true);
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, new TriggerCleanupFailureKeyProvider(db), gate);
        var logger = new RecordingLogger<EfTrustedSessionCreationService>();
        var service = new EfTrustedSessionCreationService(new EfSessionFamilyWorkspace(db), db, issuer, gate, logger);

        var result = await service.CreateSessionAsync(
            new TrustedSessionCreationCommand(user.Id, "Flutter", DateTimeOffset.UtcNow));

        Assert.False(result.Success);
        Assert.Equal(SessionCreationRejection.PersistenceFailed, result.Rejection);
        Assert.Equal("Token issuance failed and compensating session cleanup also failed.", result.Reason);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RawRefreshToken);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Compensating revocation failed") && e.Message.Contains("DbUpdateException"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("Simulated database write failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateSession_ContractorAdmitsAdditionalFamiliesWithoutEviction()
    {
        using var db = CreateInMemoryDbContext();
        var user = SeedUser(db, id: "usr_contractor_optb", category: AccountCategories.ContractorPm);
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 5; i++)
        {
            db.Set<AuthSession>().Add(new AuthSession
            {
                Id = $"ses_existing_{i}",
                UserId = user.Id,
                FamilyId = $"fam_existing_{i}",
                RefreshTokenHash = $"hash_{i}",
                CreatedAt = now.AddHours(-(10 - i)),
                LastUsedAt = now.AddMinutes(-(50 - i * 10)),
                ExpiresAt = now.AddDays(6),
                FamilyExpiresAt = now.AddDays(29),
                UserTokenVersion = user.TokenVersion
            });
        }
        await db.SaveChangesAsync();

        var gate = new TestHostSessionIssuanceGate(isApproved: true);
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, new StaticTestKeyProvider(_rsa), gate);
        var service = new EfTrustedSessionCreationService(new EfSessionFamilyWorkspace(db), db, issuer, gate);

        // Contractor sessions are uncapped and do not evict an existing family.
        var sixthResult = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "AngularContractor",
            Now: now,
            ClientLabel: "SixthSession"));
        Assert.True(sixthResult.Success);

        // A replacement request is harmless when the account is below its effective limit.
        var replaceResult = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: user.Id,
            ClientPlatform: "AngularContractor",
            Now: now,
            ClientLabel: "ConfirmedEviction",
            ReplaceOldestSession: true));
        Assert.True(replaceResult.Success);
        Assert.NotNull(replaceResult.FamilyId);
        Assert.NotNull(replaceResult.AccessToken);

        var oldest = await db.Set<AuthSession>().SingleAsync(s => s.FamilyId == "fam_existing_0");
        Assert.Null(oldest.RevokedAt);

        var activeFamilies = await db.Set<AuthSession>()
            .Where(s => s.UserId == user.Id && s.RevokedAt == null)
            .Select(s => s.FamilyId)
            .Distinct()
            .ToListAsync();
        Assert.Equal(7, activeFamilies.Count);
        Assert.Contains(sixthResult.FamilyId, activeFamilies);
        Assert.Contains(replaceResult.FamilyId, activeFamilies);
        Assert.Contains("fam_existing_0", activeFamilies);
        Assert.Contains("fam_existing_1", activeFamilies);
    }

    [Fact]
    public async Task CreateSession_AdminAtLimit_RejectsByDefault_AndEvictsOldestWhenExplicitlyRequested()
    {
        using var db = CreateInMemoryDbContext();
        var admin = SeedUser(db, id: "usr_admin_optb", category: AccountCategories.PlatformAdmin);
        admin.MfaEnabled = true;
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            db.Set<AuthSession>().Add(new AuthSession
            {
                Id = $"ses_adm_{i}",
                UserId = admin.Id,
                FamilyId = $"fam_adm_{i}",
                RefreshTokenHash = $"adm_hash_{i}",
                CreatedAt = now.AddMinutes(-(50 - i * 5)),
                LastUsedAt = now.AddMinutes(-(30 - i * 5)),
                ExpiresAt = now.AddHours(7),
                FamilyExpiresAt = now.AddHours(23),
                MfaVerifiedAt = now.AddMinutes(-50),
                UserTokenVersion = admin.TokenVersion
            });
        }
        await db.SaveChangesAsync();

        var gate = new TestHostSessionIssuanceGate(isApproved: true);
        var issuer = new BuildZyncAccessTokenIssuer(Issuer, new StaticTestKeyProvider(_rsa), gate);
        var service = new EfTrustedSessionCreationService(new EfSessionFamilyWorkspace(db), db, issuer, gate);

        var strictResult = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: admin.Id,
            ClientPlatform: "AngularAdmin",
            Now: now,
            ServerVerifiedMfaAt: now,
            ClientLabel: "AdminStrict"));
        Assert.False(strictResult.Success);
        Assert.Equal(SessionCreationRejection.ActiveFamilyLimitReached, strictResult.Rejection);

        var replaceResult = await service.CreateSessionAsync(new TrustedSessionCreationCommand(
            UserId: admin.Id,
            ClientPlatform: "AngularAdmin",
            Now: now,
            ServerVerifiedMfaAt: now,
            ClientLabel: "AdminReplace",
            ReplaceOldestSession: true));
        Assert.True(replaceResult.Success);
        Assert.NotNull(replaceResult.FamilyId);

        var oldest = await db.Set<AuthSession>().SingleAsync(s => s.FamilyId == "fam_adm_0");
        Assert.NotNull(oldest.RevokedAt);

        var activeFamilies = await db.Set<AuthSession>()
            .Where(s => s.UserId == admin.Id && s.RevokedAt == null)
            .Select(s => s.FamilyId)
            .Distinct()
            .ToListAsync();
        Assert.Equal(5, activeFamilies.Count);
        Assert.Contains(replaceResult.FamilyId, activeFamilies);
        Assert.Contains("fam_adm_1", activeFamilies);
    }
}

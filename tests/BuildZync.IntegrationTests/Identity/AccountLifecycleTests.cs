using BuildZync.Application.Identity.Onboarding;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Projects;
using BuildZync.Infrastructure.Identity;
using BuildZync.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BuildZync.IntegrationTests;

[Trait("Stakeholder", "Owner")]
[Trait("Stakeholder", "Contractor")]
[Trait("Stakeholder", "Shared")]
public sealed class AccountLifecycleTests
{
    private static (BuildZyncDbContext Db, AccountLifecycleService Service, Pbkdf2ContractorPasswordHasher Hasher) CreateHarness(
        string? name = null)
    {
        var dbName = name ?? $"bz_lifecycle_{Guid.NewGuid():N}";
        var db = new BuildZyncDbContext(
            new DbContextOptionsBuilder<BuildZyncDbContext>().UseInMemoryDatabase(dbName).Options);
        var hasher = new Pbkdf2ContractorPasswordHasher();
        var service = new AccountLifecycleService(
            db,
            hasher,
            NullLogger<AccountLifecycleService>.Instance);

        return (db, service, hasher);
    }

    [Fact]
    public async Task ChangePassword_VerifiesCurrentAndRevokesOtherSessionsOnly()
    {
        var (db, service, hasher) = CreateHarness();
        await using var _ = db;
        var now = DateTimeOffset.UtcNow;

        var user = new User
        {
            Id = "usr_pw_chg_1",
            FullName = "Kasun Fernando",
            Email = "kasun.fernando@gmail.com",
            Phone = "+94772223344",
            PasswordHash = hasher.HashPassword("OldPass@123"),
            AccountCategory = AccountCategories.ContractorPm,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-15)
        };
        db.Users.Add(user);
        db.Set<AuthSession>().AddRange(
            new AuthSession
            {
                Id = "sess_current",
                UserId = user.Id,
                RefreshTokenHash = "h1",
                FamilyId = "fam_current",
                CreatedAt = now.AddHours(-1),
                ExpiresAt = now.AddDays(7),
                FamilyExpiresAt = now.AddDays(30)
            },
            new AuthSession
            {
                Id = "sess_other",
                UserId = user.Id,
                RefreshTokenHash = "h2",
                FamilyId = "fam_other",
                CreatedAt = now.AddDays(-2),
                ExpiresAt = now.AddDays(7),
                FamilyExpiresAt = now.AddDays(30)
            });
        await db.SaveChangesAsync();

        var wrongCurrent = await service.ChangePasswordAsync(user.Id, "Wrong@123", "NewPass@999", "fam_current", now);
        Assert.False(wrongCurrent.Success);

        var samePw = await service.ChangePasswordAsync(user.Id, "OldPass@123", "OldPass@123", "fam_current", now);
        Assert.False(samePw.Success);

        var ok = await service.ChangePasswordAsync(user.Id, "OldPass@123", "NewPass@999", "fam_current", now);
        Assert.True(ok.Success);

        var updated = await db.Users.SingleAsync(u => u.Id == user.Id);
        Assert.True(hasher.VerifyPassword("NewPass@999", updated.PasswordHash!));
        Assert.Null((await db.Set<AuthSession>().SingleAsync(s => s.Id == "sess_current")).RevokedAt);
        Assert.NotNull((await db.Set<AuthSession>().SingleAsync(s => s.Id == "sess_other")).RevokedAt);
    }

    [Fact]
    public async Task DeleteAccount_BlocksWithActiveProject_AndAnonymizesWhenSafe()
    {
        var (db, service, hasher) = CreateHarness();
        await using var _ = db;
        var now = DateTimeOffset.UtcNow;

        var ownerWithActive = new User
        {
            Id = "usr_del_active",
            FullName = "Owner Busy",
            Email = "owner.busy@gmail.com",
            Phone = "+94771112233",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-30)
        };
        var ownerCompletedOnly = new User
        {
            Id = "usr_del_safe",
            FullName = "Owner Free",
            Email = "owner.free@gmail.com",
            Phone = "+94774445566",
            Address = "Colombo",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-30)
        };
        var admin = new User
        {
            Id = "usr_admin",
            FullName = "Admin User",
            Email = "admin@buildzync.lk",
            Phone = "+94770000001",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.PlatformAdmin,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-90)
        };
        db.Users.AddRange(ownerWithActive, ownerCompletedOnly, admin);
        db.Projects.AddRange(
            new Project
            {
                Id = "proj_active_1",
                OwnerUserId = ownerWithActive.Id,
                Title = "Villa Build",
                ProjectCode = "PRJ-001",
                ProjectType = "Residential",
                Location = "Kandy",
                District = "Kandy",
                Status = "InProgress",
                CreatedAt = now.AddDays(-20),
                UpdatedAt = now
            },
            new Project
            {
                Id = "proj_done_1",
                OwnerUserId = ownerCompletedOnly.Id,
                Title = "Old Build",
                ProjectCode = "PRJ-002",
                ProjectType = "Residential",
                Location = "Galle",
                District = "Galle",
                Status = "COMPLETED",
                CreatedAt = now.AddDays(-200),
                UpdatedAt = now.AddDays(-10)
            });
        db.Set<AuthSession>().Add(new AuthSession
        {
            Id = "sess_del_safe",
            UserId = ownerCompletedOnly.Id,
            RefreshTokenHash = "h_del",
            FamilyId = "fam_del",
            CreatedAt = now.AddDays(-1),
            ExpiresAt = now.AddDays(7),
            FamilyExpiresAt = now.AddDays(30)
        });
        await db.SaveChangesAsync();

        var blocked = await service.DeleteAccountAsync(ownerWithActive.Id, "Pass@1234", null, false, now);
        Assert.False(blocked.Success);
        Assert.Equal(AccountLifecycleFailure.Conflict, blocked.Failure);

        var adminBlocked = await service.DeleteAccountAsync(admin.Id, "Pass@1234", null, false, now);
        Assert.False(adminBlocked.Success);
        Assert.Equal(AccountLifecycleFailure.Forbidden, adminBlocked.Failure);

        var wrongPw = await service.DeleteAccountAsync(ownerCompletedOnly.Id, "WrongPass", null, false, now);
        Assert.False(wrongPw.Success);

        var deletedOk = await service.DeleteAccountAsync(ownerCompletedOnly.Id, "Pass@1234", null, false, now);
        Assert.True(deletedOk.Success);

        var anonymized = await db.Users.SingleAsync(u => u.Id == ownerCompletedOnly.Id);
        Assert.Equal(AccountStates.Deactivated, anonymized.AccountState);
        Assert.Null(anonymized.PasswordHash);
        Assert.Equal("Deleted User", anonymized.FullName);
        Assert.StartsWith("deleted_", anonymized.Email);
        Assert.NotNull((await db.Set<AuthSession>().SingleAsync(s => s.Id == "sess_del_safe")).RevokedAt);
    }

    [Fact]
    public async Task DeactivateAccount_BlocksWithActiveProject_AndRevokesSessionsWhenSafe()
    {
        var (db, service, hasher) = CreateHarness();
        await using var _ = db;
        var now = DateTimeOffset.UtcNow;

        var ownerWithActive = new User
        {
            Id = "usr_deact_active",
            FullName = "Owner Busy",
            Email = "owner.busy@gmail.com",
            Phone = "+94771112233",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-30)
        };
        var ownerCompletedOnly = new User
        {
            Id = "usr_deact_safe",
            FullName = "Owner Free",
            Email = "owner.free@gmail.com",
            Phone = "+94774445566",
            Address = "Colombo",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-30)
        };
        var googleOnlyOwner = new User
        {
            Id = "usr_deact_google",
            FullName = "Google Owner",
            Email = "owner.google@gmail.com",
            Phone = "+94775556677",
            PasswordHash = null,
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-10)
        };
        var admin = new User
        {
            Id = "usr_admin_deact",
            FullName = "Admin User",
            Email = "admin@buildzync.lk",
            Phone = "+94770000001",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.PlatformAdmin,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-90)
        };
        db.Users.AddRange(ownerWithActive, ownerCompletedOnly, googleOnlyOwner, admin);
        db.Projects.AddRange(
            new Project
            {
                Id = "proj_active_deact_1",
                OwnerUserId = ownerWithActive.Id,
                Title = "Villa Build",
                ProjectCode = "PRJ-001",
                ProjectType = "Residential",
                Location = "Kandy",
                District = "Kandy",
                Status = "InProgress",
                CreatedAt = now.AddDays(-20),
                UpdatedAt = now
            },
            new Project
            {
                Id = "proj_done_deact_1",
                OwnerUserId = ownerCompletedOnly.Id,
                Title = "Old Build",
                ProjectCode = "PRJ-002",
                ProjectType = "Residential",
                Location = "Galle",
                District = "Galle",
                Status = "COMPLETED",
                CreatedAt = now.AddDays(-200),
                UpdatedAt = now.AddDays(-10)
            });
        db.Set<AuthSession>().Add(new AuthSession
        {
            Id = "sess_deact_safe",
            UserId = ownerCompletedOnly.Id,
            RefreshTokenHash = "h_deact",
            FamilyId = "fam_deact",
            CreatedAt = now.AddDays(-1),
            ExpiresAt = now.AddDays(7),
            FamilyExpiresAt = now.AddDays(30)
        });
        await db.SaveChangesAsync();

        var blocked = await service.DeactivateAccountAsync(ownerWithActive.Id, "Pass@1234", null, now);
        Assert.False(blocked.Success);
        Assert.Equal(AccountLifecycleFailure.Conflict, blocked.Failure);

        var adminBlocked = await service.DeactivateAccountAsync(admin.Id, "Pass@1234", null, now);
        Assert.False(adminBlocked.Success);
        Assert.Equal(AccountLifecycleFailure.Forbidden, adminBlocked.Failure);

        var wrongPw = await service.DeactivateAccountAsync(ownerCompletedOnly.Id, "WrongPass", null, now);
        Assert.False(wrongPw.Success);

        var deactivatedOk = await service.DeactivateAccountAsync(ownerCompletedOnly.Id, "Pass@1234", null, now);
        Assert.True(deactivatedOk.Success);

        var deactivatedUser = await db.Users.SingleAsync(u => u.Id == ownerCompletedOnly.Id);
        Assert.Equal(AccountStates.Deactivated, deactivatedUser.AccountState);
        Assert.Equal("Owner Free", deactivatedUser.FullName);
        Assert.Equal("owner.free@gmail.com", deactivatedUser.Email);
        Assert.NotNull((await db.Set<AuthSession>().SingleAsync(s => s.Id == "sess_deact_safe")).RevokedAt);

        var wrongConfirm = await service.DeactivateAccountAsync(googleOnlyOwner.Id, null, "DELETE", now);
        Assert.False(wrongConfirm.Success);

        var googleDeactivatedOk = await service.DeactivateAccountAsync(googleOnlyOwner.Id, null, "DEACTIVATE", now);
        Assert.True(googleDeactivatedOk.Success);
        Assert.Equal(AccountStates.Deactivated, (await db.Users.SingleAsync(u => u.Id == googleOnlyOwner.Id)).AccountState);
    }

    [Fact]
    public async Task PurgeInactiveAccounts_DeletesOnly180DayInactiveNonAdminWithoutActiveProjects()
    {
        var (db, service, hasher) = CreateHarness();
        await using var _ = db;
        var now = DateTimeOffset.UtcNow;

        var staleUser = new User
        {
            Id = "usr_stale_185d",
            FullName = "Inactive User",
            Email = "stale.user@gmail.com",
            Phone = "+94771110000",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-250),
            LastLoginAt = now.AddDays(-185)
        };
        var activeViaSession = new User
        {
            Id = "usr_recent_session",
            FullName = "Session Active",
            Email = "recent.sess@gmail.com",
            Phone = "+94771110001",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-250),
            LastLoginAt = now.AddDays(-190)
        };
        var staleAdmin = new User
        {
            Id = "usr_stale_admin",
            FullName = "Stale Admin",
            Email = "admin.stale@buildzync.lk",
            Phone = "+94771110002",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.PlatformAdmin,
            AccountState = AccountStates.Active,
            RegisteredAt = now.AddDays(-300),
            LastLoginAt = now.AddDays(-200)
        };
        db.Users.AddRange(staleUser, activeViaSession, staleAdmin);
        db.Set<AuthSession>().Add(new AuthSession
        {
            Id = "sess_recent_token",
            UserId = activeViaSession.Id,
            RefreshTokenHash = "h_rec",
            FamilyId = "fam_rec",
            CreatedAt = now.AddDays(-20),
            LastUsedAt = now.AddDays(-5),
            ExpiresAt = now.AddDays(10),
            FamilyExpiresAt = now.AddDays(30)
        });
        await db.SaveChangesAsync();

        var purge = await service.PurgeInactiveAccountsAsync(180, now);
        Assert.Equal(1, purge.DeletedCount);
        Assert.Equal(1, purge.SkippedAdminCount);

        Assert.Equal(AccountStates.Deactivated, (await db.Users.SingleAsync(u => u.Id == staleUser.Id)).AccountState);
        Assert.Equal(AccountStates.Active, (await db.Users.SingleAsync(u => u.Id == activeViaSession.Id)).AccountState);
        Assert.Equal(AccountStates.Active, (await db.Users.SingleAsync(u => u.Id == staleAdmin.Id)).AccountState);
    }

    private sealed class NoOpOtpSink : IOtpNotificationSink
    {
        public Task DeliverRegistrationOtpAsync(
            string email,
            string fullName,
            string code,
            DateTimeOffset expiresAt,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Model1SupervisorLifecycle_RevokeSuspendsAndAllowsCrossFirmReinviteWithSameCredentials()
    {
        var dbName = $"bz_sup_model1_{Guid.NewGuid():N}";
        await using var db = new BuildZyncDbContext(
            new DbContextOptionsBuilder<BuildZyncDbContext>().UseInMemoryDatabase(dbName).Options);
        var now = DateTimeOffset.UtcNow;
        var hasher = new Pbkdf2ContractorPasswordHasher();
        var workspace = new EfContractorRegistrationWorkspace(db);
        var regService = new ContractorRegistrationService(workspace, hasher, new NoOpOtpSink());

        var orgA = new Organisation
        {
            Id = "org_a",
            LegalName = "Firm A Builders",
            TradingName = "Firm A",
            BusinessRegNo = "PV-1001",
            CidaGrade = "C2",
            LocationSummary = "Colombo",
            HeadOfficeAddress = "10 Main St, Colombo",
            ServiceCategories = ["Residential"],
            ServiceDistricts = ["Colombo"],
            VerificationState = "Verified",
            OwnerPmUserId = "pm_a",
            CreatedAt = now
        };
        var orgB = new Organisation
        {
            Id = "org_b",
            LegalName = "Firm B Builders",
            TradingName = "Firm B",
            BusinessRegNo = "PV-1002",
            CidaGrade = "C2",
            LocationSummary = "Kandy",
            HeadOfficeAddress = "20 Hill St, Kandy",
            ServiceCategories = ["Residential"],
            ServiceDistricts = ["Kandy"],
            VerificationState = "Verified",
            OwnerPmUserId = "pm_b",
            CreatedAt = now
        };
        var pmA = new User
        {
            Id = "pm_a",
            FullName = "PM A",
            Email = "pma.builders@gmail.com",
            Phone = "+94771000001",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ContractorPm,
            AccountState = AccountStates.Active,
            OrganisationId = orgA.Id,
            RegisteredAt = now
        };
        var pmB = new User
        {
            Id = "pm_b",
            FullName = "PM B",
            Email = "pmb.builders@gmail.com",
            Phone = "+94771000002",
            PasswordHash = hasher.HashPassword("Pass@1234"),
            AccountCategory = AccountCategories.ContractorPm,
            AccountState = AccountStates.Active,
            OrganisationId = orgB.Id,
            RegisteredAt = now
        };
        db.Organisations.AddRange(orgA, orgB);
        db.Users.AddRange(pmA, pmB);
        await db.SaveChangesAsync();

        // 1. Firm A invites supervisor adam.sup@gmail.com and adam accepts.
        var invA = await regService.CreateStaffInvitationAsync(
            pmA.Id, "Adam Perera", "adam.sup@gmail.com", "+94771234567", AccountCategories.SiteSupervisor,
            Array.Empty<string>(), "https://buildzync-contractor.pages.dev", now);
        Assert.True(invA.Success);
        var tokenA = Uri.UnescapeDataString(invA.ActivationUrl!.Split("/staff-invite/")[1]);

        var acceptA = await regService.AcceptStaffInvitationAsync(tokenA, "Adam Perera", "+94771234567", "SamePass@123", now);
        Assert.True(acceptA.Success);
        var supId = acceptA.User!.Id;
        Assert.Equal(orgA.Id, acceptA.User.OrganisationId);

        // 2. While active under Firm A, Firm B cannot invite adam.sup@gmail.com.
        var blockedByB = await regService.CreateStaffInvitationAsync(
            pmB.Id, "Adam Perera", "adam.sup@gmail.com", "+94771234567", AccountCategories.SiteSupervisor,
            Array.Empty<string>(), "https://buildzync-contractor.pages.dev", now);
        Assert.False(blockedByB.Success);
        Assert.Contains("another contracting firm", blockedByB.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 3. Firm A revokes adam -> deactivated (Option A: distinct from Admin suspension) & sessions invalidated.
        var revoked = await regService.RevokeStaffAccessAsync(pmA.Id, supId, "Released from Firm A project", now);
        Assert.True(revoked.Success);
        var deactivatedAdam = await db.Users.SingleAsync(u => u.Id == supId);
        Assert.Equal(AccountStates.Deactivated, deactivatedAdam.AccountState);

        // 4. Now Firm B invites adam.sup@gmail.com -> succeeds, and adam re-activates with SAME name & password.
        var invB = await regService.CreateStaffInvitationAsync(
            pmB.Id, "Adam Perera", "adam.sup@gmail.com", "+94771234567", AccountCategories.SiteSupervisor,
            Array.Empty<string>(), "https://buildzync-contractor.pages.dev", now.AddMinutes(5));
        Assert.True(invB.Success);
        var tokenB = Uri.UnescapeDataString(invB.ActivationUrl!.Split("/staff-invite/")[1]);

        var acceptB = await regService.AcceptStaffInvitationAsync(tokenB, "Adam Perera", "+94771234567", "SamePass@123", now.AddMinutes(6));
        Assert.True(acceptB.Success);
        var reactivated = await db.Users.SingleAsync(u => u.Id == supId);
        Assert.Equal(AccountStates.Active, reactivated.AccountState);
        Assert.Equal(orgB.Id, reactivated.OrganisationId);
        Assert.True(await db.Set<OrganisationMembership>().AnyAsync(m => m.OrgId == orgB.Id && m.UserId == supId && m.Status == "Active"));
    }
}

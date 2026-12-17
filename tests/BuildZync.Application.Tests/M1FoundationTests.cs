using BuildZync.Application.Identity;
using BuildZync.Application.Identity.Admin;
using BuildZync.Application.Identity.GoogleOidc;
using BuildZync.Application.Identity.Integration;
using BuildZync.Application.Identity.Onboarding;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.AdminGovernance;
using BuildZync.Domain.Modules.Shared;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;

namespace BuildZync.Application.Tests;

public class M1FoundationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Production_session_mfa_and_onboarding_gates_stay_closed()
    {
        Assert.False(SessionProductionGate.IssuanceApproved);
        Assert.False(AdminProductionGate.MfaChannelApproved);
        Assert.False(AdminProductionGate.CredentialPolicyApproved);
        Assert.False(OnboardingProductionGate.ProfileSchemaApproved);
        Assert.False(new UnconfiguredSessionBoundary().Issue().Issued);
        Assert.False(new UnconfiguredAdminMfaVerifier().Verify(new AdminMfaProof(true)).Accepted);
    }

    [Fact]
    public void Session_family_policy_enforces_lifetimes_and_admin_limit_without_sliding_absolute_expiry()
    {
        var standard = SessionFamilyPolicy.For(AccountCategories.ProjectOwner);
        Assert.Equal(TimeSpan.FromDays(7), standard.IdleLifetime);
        Assert.Equal(TimeSpan.FromDays(30), standard.AbsoluteLifetime);
        Assert.Equal(int.MaxValue, standard.MaximumActiveFamilies);
        var admin = SessionFamilyPolicy.For(AccountCategories.PlatformAdmin);
        Assert.Equal(TimeSpan.FromHours(8), admin.IdleLifetime);
        Assert.Equal(TimeSpan.FromHours(24), admin.AbsoluteLifetime);
        Assert.Equal(5, admin.MaximumActiveFamilies);

        var absolute = SessionFamilyPolicy.AbsoluteExpiry(AccountCategories.ProjectOwner, Now);
        Assert.Equal(Now.AddDays(30), absolute);
        Assert.Equal(absolute, SessionFamilyPolicy.IdleExpiry(AccountCategories.ProjectOwner, Now.AddDays(29), absolute));
        Assert.True(SessionFamilyPolicy.CanAddFamily(AccountCategories.PlatformAdmin, 4));
        Assert.False(SessionFamilyPolicy.CanAddFamily(AccountCategories.PlatformAdmin, 5));
        Assert.True(SessionFamilyPolicy.CanAddFamily(AccountCategories.ProjectOwner, 5));
        Assert.True(SessionFamilyPolicy.CanAddFamily(AccountCategories.ProjectOwner, 100));
    }

    [Fact]
    public void Refresh_rotation_rejects_expiry_revocation_version_replay_race_and_cross_user()
    {
        var store = new LockedRefreshStore();
        var family = "fam_1";
        var current = Seed(store, family, "refresh-1", Now.AddMinutes(5));

        var expired = RefreshSessionRules.Rotate(Command("refresh-1", AccountStates.Active, 1, 1, Now.AddMinutes(10), Now.AddMinutes(20)), store);
        Assert.Equal(RefreshRejection.Expired, expired.Rejection);

        current.ExpiresAt = Now.AddMinutes(5);
        var mismatch = RefreshSessionRules.Rotate(Command("refresh-1", AccountStates.Active, 1, 2, Now, Now.AddMinutes(5)), store);
        Assert.Equal(RefreshRejection.TokenVersionMismatch, mismatch.Rejection);
        Assert.True(mismatch.FamilyRevoked);

        store.ClearRevocation(family);
        var suspended = RefreshSessionRules.Rotate(Command("refresh-1", AccountStates.Suspended, 1, 1, Now, Now.AddMinutes(5)), store);
        Assert.Equal(RefreshRejection.AccountBlocked, suspended.Rejection);

        store.ClearRevocation(family);
        var cross = RefreshSessionRules.Rotate(Command("refresh-1", AccountStates.Active, 1, 1, Now, Now.AddMinutes(5), "usr_other"), store);
        Assert.Equal(RefreshRejection.CrossUser, cross.Rejection);

        var first = RefreshSessionRules.Rotate(Command("refresh-1", AccountStates.Active, 1, 1, Now, Now.AddMinutes(5)), store);
        Assert.True(first.Rotated);
        Assert.False(first.ProductionCredentialIssued);
        Assert.NotNull(first.NewRefreshToken);
        Assert.Equal(64, first.NewRefreshToken!.Length);
        Assert.NotEqual("refresh-1", first.NewRefreshToken);
        Assert.Contains(store.Family(family), session =>
            session.RefreshTokenHash == SecretDigest.Sha256Hex(first.NewRefreshToken));
        Assert.DoesNotContain(store.Family(family), session =>
            session.RefreshTokenHash == first.NewRefreshToken);
        var replay = RefreshSessionRules.Rotate(Command("refresh-1", AccountStates.Active, 1, 1, Now, Now.AddMinutes(5)), store);
        Assert.Equal(RefreshRejection.Replayed, replay.Rejection);
        Assert.True(replay.FamilyRevoked);
        Assert.All(store.Family(family), session => Assert.NotNull(session.RevokedAt));
    }

    [Fact]
    public void Concurrent_refresh_has_one_winner_and_revokes_the_family()
    {
        var store = new LockedRefreshStore();
        Seed(store, "fam_race", "refresh-race", Now.AddMinutes(5));
        var results = new RefreshRotateResult[2];
        Parallel.Invoke(
            () => results[0] = RefreshSessionRules.Rotate(Command("refresh-race", AccountStates.Active, 1, 1, Now, Now.AddMinutes(5)), store),
            () => results[1] = RefreshSessionRules.Rotate(Command("refresh-race", AccountStates.Active, 1, 1, Now, Now.AddMinutes(5)), store));

        Assert.Equal(1, results.Count(result => result.Rotated));
        Assert.Contains(results, result => result.Rejection == RefreshRejection.Replayed);
    }

    [Fact]
    public void Logout_revokes_the_family_and_recovery_is_single_use()
    {
        var store = new LockedRefreshStore();
        Seed(store, "fam_out", "refresh-out", Now.AddMinutes(5));
        RefreshSessionRules.Logout("usr_1", "fam_out", Now, store);
        var afterLogout = RefreshSessionRules.Rotate(Command("refresh-out", AccountStates.Active, 1, 1, Now, Now.AddMinutes(5)), store);
        Assert.Equal(RefreshRejection.Replayed, afterLogout.Rejection);

        var challenge = Challenge(RecoveryChallengeRules.PasswordResetPurpose, "secret", Now.AddMinutes(5));
        var consumed = RecoveryChallengeRules.Consume(challenge, RecoveryChallengeRules.PasswordResetPurpose, AccountStates.Active, Now);
        var replay = RecoveryChallengeRules.Consume(challenge, RecoveryChallengeRules.PasswordResetPurpose, AccountStates.Active, Now);
        Assert.True(consumed.Consumed);
        Assert.False(consumed.SessionIssued);
        Assert.Equal("replay", replay.Reason);
        Assert.Equal("expired", RecoveryChallengeRules.Consume(Challenge(RecoveryChallengeRules.PasswordResetPurpose, "secret", Now.AddMinutes(-1)), RecoveryChallengeRules.PasswordResetPurpose, AccountStates.Active, Now).Reason);
        Assert.Equal("account_blocked", RecoveryChallengeRules.Consume(Challenge(RecoveryChallengeRules.PasswordResetPurpose, "secret", Now.AddMinutes(5)), RecoveryChallengeRules.PasswordResetPurpose, AccountStates.Deactivated, Now).Reason);
    }

    [Fact]
    public void Missing_refresh_lifetime_fails_closed()
    {
        var store = new LockedRefreshStore();
        Seed(store, "fam_life", "refresh-life", Now.AddMinutes(5));
        var result = RefreshSessionRules.Rotate(Command("refresh-life", AccountStates.Active, 1, 1, Now, Now), store);
        Assert.Equal(RefreshRejection.LifetimeNotSupplied, result.Rejection);
        Assert.False(result.Rotated);
    }

    [Fact]
    public async Task Session_listing_is_user_scoped_groups_families_and_exposes_only_safe_metadata()
    {
        var workspace = new MemorySessionManagementWorkspace();
        workspace.Add(SeedSession("usr_1", "fam_current", "hash-a", Now.AddHours(1), "Owner phone"));
        var refreshed = SeedSession("usr_1", "fam_current", "hash-b", Now.AddHours(2), "Owner phone");
        refreshed.CreatedAt = Now.AddMinutes(1);
        refreshed.LastUsedAt = Now;
        workspace.Add(refreshed);
        workspace.Add(SeedSession("usr_1", "fam_old", "hash-c", Now.AddHours(1), "Tablet"));
        workspace.Add(SeedSession("usr_1", "fam_expired", "hash-d", Now.AddSeconds(-1), "Expired"));
        var revoked = SeedSession("usr_1", "fam_revoked", "hash-e", Now.AddHours(1), "Revoked");
        revoked.RevokedAt = Now;
        workspace.Add(revoked);
        workspace.Add(SeedSession("usr_other", "fam_foreign", "hash-f", Now.AddHours(1), "Other user"));

        var sessions = await SessionManagementRules.ListCurrentUserSessionsAsync("usr_1", "fam_current", Now, workspace);

        Assert.Equal(2, sessions.Count);
        Assert.True(sessions[0].IsCurrent);
        Assert.Equal(Now.AddHours(2), sessions[0].IdleExpiresAt);
        Assert.Equal(Now.AddMinutes(1), sessions[0].LastActiveAt);
        Assert.False(sessions[1].IsCurrent);
        var wire = System.Text.Json.JsonSerializer.Serialize(sessions);
        Assert.DoesNotContain("hash-a", wire);
        Assert.DoesNotContain("fam_current", wire);
        Assert.DoesNotContain("Other user", wire);
        Assert.DoesNotContain("Owner phone", wire);
    }

    [Fact]
    public async Task Revoke_other_sessions_preserves_current_family_and_cannot_revoke_another_users_sessions()
    {
        var workspace = new MemorySessionManagementWorkspace();
        var current = SeedSession("usr_1", "fam_current", "hash-current", Now.AddHours(1), "Current");
        var other = SeedSession("usr_1", "fam_other", "hash-other", Now.AddHours(1), "Other device");
        workspace.Add(SeedSession("usr_1", "fam_other", "hash-other-rotated", Now.AddHours(2), "Other device"));
        var foreign = SeedSession("usr_other", "fam_foreign", "hash-foreign", Now.AddHours(1), "Foreign");
        workspace.Add(current);
        workspace.Add(other);
        workspace.Add(foreign);

        var changed = await SessionManagementRules.RevokeOtherSessionsAsync("usr_1", "fam_current", Now, workspace);

        Assert.Equal(1, changed);
        Assert.Null(current.RevokedAt);
        Assert.Equal(Now, other.RevokedAt);
        Assert.Null(foreign.RevokedAt);
    }

    [Fact]
    public async Task Sign_out_revokes_only_the_authenticated_users_current_family()
    {
        var workspace = new MemorySessionManagementWorkspace();
        var owned = SeedSession("usr_1", "fam_shared_test", "hash-owned", Now.AddHours(1), "Current");
        var foreign = SeedSession("usr_other", "fam_shared_test", "hash-foreign", Now.AddHours(1), "Foreign");
        workspace.Add(owned);
        workspace.Add(foreign);

        var revokedFamilies = await SessionManagementRules.SignOutCurrentSessionAsync("usr_1", "fam_shared_test", Now, workspace);

        Assert.Equal(1, revokedFamilies);
        Assert.Equal(Now, owned.RevokedAt);
        Assert.Null(foreign.RevokedAt);
    }

    [Fact]
    public async Task Session_management_requires_trusted_user_and_current_family()
    {
        var workspace = new MemorySessionManagementWorkspace();
        await Assert.ThrowsAsync<ArgumentException>(() => SessionManagementRules.ListCurrentUserSessionsAsync(" ", "fam", Now, workspace));
        await Assert.ThrowsAsync<ArgumentException>(() => SessionManagementRules.RevokeOtherSessionsAsync("usr_1", " ", Now, workspace));
    }

    [Theory]
    [InlineData(AccountCategories.ProjectOwner, AdminSignInCode.NotAdmin)]
    [InlineData(AccountCategories.PlatformAdmin, AdminSignInCode.InvalidCredential)]
    public void Admin_sign_in_does_not_enumerate_or_issue_a_session(string category, AdminSignInCode code)
    {
        var result = AdminAuthenticationRules.Evaluate(new AdminCredentialCommand(category, AccountStates.Active, false, 0, 3, false));
        Assert.Equal(code, result.Code);
        Assert.Equal(AdminAuthenticationRules.PublicRejection, result.PublicReason);
        Assert.False(result.SessionIssued);
        Assert.False(result.Audit.ContainsPresentedSecret);
    }

    [Fact]
    public void Admin_mfa_rejects_expiry_replay_wrong_code_throttle_and_client_flags()
    {
        var blocked = AdminAuthenticationRules.Evaluate(new AdminCredentialCommand(AccountCategories.PlatformAdmin, AccountStates.Suspended, true, 0, 3, false));
        var throttled = AdminAuthenticationRules.Evaluate(new AdminCredentialCommand(AccountCategories.PlatformAdmin, AccountStates.Active, true, 3, 3, false));
        var flag = AdminAuthenticationRules.Evaluate(new AdminCredentialCommand(AccountCategories.PlatformAdmin, AccountStates.Active, true, 0, 3, true));
        var ready = AdminAuthenticationRules.Evaluate(new AdminCredentialCommand(AccountCategories.PlatformAdmin, AccountStates.Active, true, 0, 3, false));
        Assert.Equal(AdminSignInCode.AccountBlocked, blocked.Code);
        Assert.Equal(AdminSignInCode.Throttled, throttled.Code);
        Assert.Equal(AdminSignInCode.ClientFlagRejected, flag.Code);
        Assert.Equal(AdminSignInCode.MfaRequired, ready.Code);
        Assert.False(ready.SessionIssued);

        var code = "test-code";
        var challenge = Challenge(MfaChallengeRules.Purpose, SecretDigest.Sha256Hex(code), Now.AddMinutes(5), "usr_admin");
        Assert.Equal("expired", MfaChallengeRules.Verify(Challenge(MfaChallengeRules.Purpose, challenge.SecretHash, Now.AddMinutes(-1), "usr_admin"), "usr_admin", code, 3, Now, false).Reason);
        Assert.Equal("incorrect_code", MfaChallengeRules.Verify(challenge, "usr_admin", "wrong", 3, Now, false).Reason);
        Assert.Equal(1, challenge.AttemptCount);
        var accepted = MfaChallengeRules.Verify(challenge, "usr_admin", code, 3, Now, false);
        Assert.True(accepted.PrivilegedBoundarySatisfied);
        Assert.False(accepted.SessionIssued);
        Assert.False(accepted.Audit.ContainsPresentedSecret);
        Assert.DoesNotContain(code, accepted.Audit.Outcome, StringComparison.Ordinal);
        Assert.Equal("replay", MfaChallengeRules.Verify(challenge, "usr_admin", code, 3, Now, false).Reason);

        var limited = Challenge(MfaChallengeRules.Purpose, challenge.SecretHash, Now.AddMinutes(5), "usr_admin");
        limited.AttemptCount = 3;
        Assert.Equal("throttled", MfaChallengeRules.Verify(limited, "usr_admin", code, 3, Now, false).Reason);
        Assert.Equal("client_flag_rejected", MfaChallengeRules.Verify(Challenge(MfaChallengeRules.Purpose, challenge.SecretHash, Now.AddMinutes(5), "usr_admin"), "usr_admin", code, 3, Now, true).Reason);
    }

    [Fact]
    public void Owner_and_contractor_onboarding_stay_unverified_and_sessionless()
    {
        var directory = new MemoryDirectory();
        var ownerTicket = Ticket(GoogleWireCategories.Owner, Now.AddMinutes(10));
        var owner = OnboardingService.CompleteOwner(new OwnerOnboardingCommand(ownerTicket, "Owner One", "owner@example.com", "0770000000", Now), directory);
        Assert.True(owner.Created);
        Assert.Equal(AccountStates.Pending, owner.User!.AccountState);
        Assert.False(owner.SessionIssued);
        Assert.False(owner.ProjectAccessGranted);
        Assert.Null(owner.Organisation);
        Assert.Equal(OnboardingRejection.DuplicateSubject, OnboardingService.CompleteOwner(new OwnerOnboardingCommand(Ticket(GoogleWireCategories.Owner, Now.AddMinutes(5), "subject-1", "fresh@example.com"), "Owner Two", "fresh@example.com", "2", Now), directory).Rejection);

        var replay = OnboardingService.CompleteOwner(new OwnerOnboardingCommand(ownerTicket, "Owner One", "owner@example.com", "0770000000", Now), directory);
        Assert.Equal(OnboardingRejection.ReplayedTicket, replay.Rejection);

        var contractorTicket = Ticket(GoogleWireCategories.ContractorPm, Now.AddMinutes(10), "pm-subject", "pm@example.com");
        var contractor = OnboardingService.CompleteContractor(Contractor(contractorTicket), directory);
        Assert.True(contractor.Created);
        Assert.Equal(CompanyVerificationStatus.PendingReview.ToString(), contractor.Organisation!.VerificationState);
        Assert.False(contractor.OrganisationVerified);
        Assert.Equal(OnboardingMembershipAssignment.VocabularyStatus, "OPEN_POLICY");
        Assert.Equal(contractor.Organisation.Id, contractor.Membership!.OrgId);
        Assert.False(TenancyBoundary.OrganisationMembershipGrantsProjectAccess);

        var duplicate = OnboardingService.CompleteContractor(Contractor(Ticket(GoogleWireCategories.ContractorPm, Now.AddMinutes(10), "pm-subject-2", "pm2@example.com")), directory);
        Assert.Equal(OnboardingRejection.DuplicateOrganisation, duplicate.Rejection);
        Assert.Equal(OnboardingRejection.ExpiredTicket, OnboardingService.CompleteOwner(new OwnerOnboardingCommand(Ticket(GoogleWireCategories.Owner, Now.AddMinutes(-1)), "A", "a@example.com", "1", Now), directory).Rejection);
        Assert.Equal(OnboardingRejection.CategoryRejected, OnboardingService.CompleteOwner(new OwnerOnboardingCommand(Ticket(AccountCategories.PlatformAdmin, Now.AddMinutes(5)), "A", "admin@example.com", "1", Now), directory).Rejection);
        Assert.Equal(OnboardingRejection.CategoryRejected, OnboardingService.CompleteContractor(Contractor(Ticket(AccountCategories.SiteSupervisor, Now.AddMinutes(5), "sup-subject", "sup@example.com")), directory).Rejection);
        Assert.Equal(OnboardingRejection.EmailCollision, OnboardingService.CompleteOwner(new OwnerOnboardingCommand(Ticket(GoogleWireCategories.Owner, Now.AddMinutes(5), "other-subject"), "Other", "owner@example.com", "1", Now), directory).Rejection);
        Assert.Equal(OnboardingRejection.ClientRoleRejected, OnboardingService.RejectClientRole("PlatformAdmin").Rejection);
        Assert.Equal(OnboardingRejection.MissingFields, OnboardingService.CompleteContractor(Contractor(Ticket(GoogleWireCategories.ContractorPm, Now.AddMinutes(5), "pm-subject-3", "pm3@example.com")) with { BusinessRegNo = " " }, directory).Rejection);
    }

    [Fact]
    public void Protected_boundaries_distinguish_401_and_403_without_granting_governance()
    {
        var anonymous = ProtectedOperationBoundary.HttpStatus(false, new PermissionDecision(false, "none"));
        var forbidden = ProtectedOperationBoundary.HttpStatus(true, new PermissionDecision(false, "denied"));
        var owner = new ActorContext { UserId = "usr_owner", Role = ActorRole.Owner, MfaVerified = false };
        var admin = new ActorContext { UserId = "usr_admin", Role = ActorRole.PlatformAdmin, MfaVerified = false };
        var verifiedAdmin = admin with { MfaVerified = true };

        Assert.Equal(401, anonymous);
        Assert.Equal(403, forbidden);
        Assert.False(ProtectedOperationBoundary.AdminGovernanceEntry(owner).Allowed);
        Assert.False(ProtectedOperationBoundary.AdminGovernanceEntry(admin).Allowed);
        Assert.False(ProtectedOperationBoundary.AdminGovernanceEntry(verifiedAdmin).Allowed);
        Assert.False(ProtectedOperationBoundary.PrivateContractorResource(verifiedAdmin).Allowed);
        Assert.Contains("Dev2", ProtectedOperationBoundary.AdminGovernanceEntry(verifiedAdmin).Reason, StringComparison.Ordinal);
    }

    private static RefreshRotateCommand Command(
        string token,
        string state,
        int presented,
        int current,
        DateTimeOffset now,
        DateTimeOffset replacement,
        string userId = "usr_1") =>
        new(token, userId, state, presented, current, now, replacement);

    private static AuthSession Seed(LockedRefreshStore store, string family, string token, DateTimeOffset expires)
    {
        var session = new AuthSession
        {
            Id = "ses_" + family,
            UserId = "usr_1",
            RefreshTokenHash = SecretDigest.Sha256Hex(token),
            FamilyId = family,
            CreatedAt = Now,
            ExpiresAt = expires,
            FamilyExpiresAt = expires.AddDays(1)
        };
        store.Add(session);
        return session;
    }

    private static AuthSession SeedSession(string userId, string family, string hash, DateTimeOffset expires, string? clientLabel) => new()
    {
        Id = "ses_" + Guid.NewGuid().ToString("N"),
        UserId = userId,
        RefreshTokenHash = hash,
        FamilyId = family,
        CreatedAt = Now,
        ExpiresAt = expires,
        FamilyExpiresAt = expires.AddDays(1),
        ClientLabel = clientLabel
    };

    private static AuthChallenge Challenge(string purpose, string secretHash, DateTimeOffset expires, string? userId = "usr_1") =>
        new()
        {
            Id = "ch_" + Guid.NewGuid().ToString("N"),
            UserId = userId,
            Purpose = purpose,
            SecretHash = secretHash,
            ExpiresAt = expires,
            CreatedAt = Now
        };

    private static GoogleOnboardingTicket Ticket(string category, DateTimeOffset expires, string subject = "subject-1", string? email = "owner@example.com") =>
        new("obt_" + Guid.NewGuid().ToString("N"), category, GoogleOidcIssuers.Accounts, subject, email, expires);

    private static ContractorOnboardingCommand Contractor(GoogleOnboardingTicket ticket) =>
        new(ticket, "PM One", ticket.EmailAtProof ?? "pm@example.com", "0770000001", "PM Builders", "PM Builders", "BRN-1", "C1", "Colombo", "1 Main Street", Now);

    private sealed class LockedRefreshStore : IRefreshSessionWorkspace
    {
        private readonly Lock _gate = new();
        private readonly List<AuthSession> _sessions = [];

        public AuthSession? FindByRefreshHash(string hash)
        {
            lock (_gate)
            {
                return _sessions.FirstOrDefault(session => session.RefreshTokenHash == hash);
            }
        }

        public void Revoke(AuthSession session, DateTimeOffset at)
        {
            lock (_gate)
            {
                session.RevokedAt = at;
            }
        }

        public void RevokeFamily(string userId, string familyId, DateTimeOffset at)
        {
            lock (_gate)
            {
                foreach (var session in _sessions.Where(session => session.UserId == userId && session.FamilyId == familyId))
                {
                    session.RevokedAt = at;
                }
            }
        }

        public void Add(AuthSession session)
        {
            lock (_gate)
            {
                _sessions.Add(session);
            }
        }

        public bool TryRotateAtomically(AuthSession current, AuthSession replacement, DateTimeOffset at)
        {
            lock (_gate)
            {
                var persisted = _sessions.SingleOrDefault(session =>
                    session.Id == current.Id
                    && session.UserId == current.UserId
                    && session.FamilyId == current.FamilyId
                    && session.RefreshTokenHash == current.RefreshTokenHash);
                if (persisted is null || persisted.RevokedAt is not null || persisted.ExpiresAt <= at)
                {
                    return false;
                }

                persisted.RevokedAt = at;
                persisted.LastUsedAt = at;
                _sessions.Add(replacement);
                return true;
            }
        }

        public IReadOnlyList<AuthSession> Family(string familyId)
        {
            lock (_gate)
            {
                return _sessions.Where(session => session.FamilyId == familyId).ToArray();
            }
        }

        public void ClearRevocation(string familyId)
        {
            lock (_gate)
            {
                foreach (var session in _sessions.Where(session => session.FamilyId == familyId))
                {
                    session.RevokedAt = null;
                }
            }
        }
    }

    private sealed class MemorySessionManagementWorkspace : ISessionManagementWorkspace
    {
        private readonly List<AuthSession> _sessions = [];

        public void Add(AuthSession session) => _sessions.Add(session);

        public Task<IReadOnlyList<AuthSession>> GetActiveSessionsForUserAsync(
            string canonicalUserId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuthSession>>(_sessions.Where(session => session.UserId == canonicalUserId
                && session.RevokedAt is null
                && session.ExpiresAt > now)
                .ToArray());

        public Task<int> RevokeOtherActiveFamiliesAsync(
            string canonicalUserId,
            string currentFamilyId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var targets = _sessions.Where(session => session.UserId == canonicalUserId
                && session.FamilyId != currentFamilyId
                && session.RevokedAt is null
                && session.ExpiresAt > now)
                .ToArray();
            foreach (var session in targets)
            {
                session.RevokedAt = now;
            }
            return Task.FromResult(targets.Select(session => session.FamilyId).Distinct(StringComparer.Ordinal).Count());
        }

        public Task<int> RevokeCurrentFamilyAsync(
            string canonicalUserId,
            string currentFamilyId,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var targets = _sessions.Where(session => session.UserId == canonicalUserId
                && session.FamilyId == currentFamilyId
                && session.RevokedAt is null)
                .ToArray();
            foreach (var session in targets)
            {
                session.RevokedAt = now;
            }
            return Task.FromResult(targets.Select(session => session.FamilyId).Distinct(StringComparer.Ordinal).Count());
        }
    }

    private sealed class MemoryDirectory : IOnboardingDirectory
    {
        private readonly HashSet<string> _subjects = new(StringComparer.Ordinal);
        private readonly HashSet<string> _emails = new(StringComparer.Ordinal);
        private readonly HashSet<string> _registrations = new(StringComparer.Ordinal);
        private readonly HashSet<string> _tickets = new(StringComparer.Ordinal);

        public bool EmailBelongsToOtherSubject(string email, string issuer, string subject) => _emails.Contains(email);

        public bool SubjectExists(string issuer, string subject) => _subjects.Contains(issuer + "|" + subject);

        public bool BusinessRegNoExists(string businessRegNo) => _registrations.Contains(businessRegNo);

        public bool TryConsumeTicket(string ticketId) => _tickets.Add(ticketId);

        public void Save(User user, UserExternalIdentity link, Organisation? organisation, OrganisationMembership? membership)
        {
            _subjects.Add(link.Issuer + "|" + link.Subject);
            _emails.Add(user.Email);
            if (organisation is not null)
            {
                _registrations.Add(organisation.BusinessRegNo);
            }
        }
    }
}

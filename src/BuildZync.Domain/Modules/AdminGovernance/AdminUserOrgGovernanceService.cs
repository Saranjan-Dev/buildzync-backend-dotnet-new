using BuildZync.Domain.Common;

namespace BuildZync.Domain.Modules.AdminGovernance;

/// <summary>
/// M7-03 user/organisation suspension and reactivation with reasoned audit.
/// Account status stays separate from company verification (QA-STATE-01).
/// </summary>
public static class AdminUserOrgGovernanceService
{
    public static AdminGovernanceResult<AccountRestrictionResult> SuspendUser(
        ActorContext actor,
        PlatformUserAccount target,
        string reason,
        DateTimeOffset suspendedAt,
        long expectedRowVersion,
        PlatformAccountStatus? actorAccountStatus = null,
        Guid? auditId = null)
    {
        var gate = PlatformRoleScopePolicy.EnsureCanGovernAccounts(actor, actorAccountStatus);
        if (!gate.IsSuccess)
            return FailUser(gate.Error!);

        if (target.PlatformRole == ActorRole.SiteSupervisor)
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.UnauthorizedWrite,
                "Site Supervisor accounts are managed exclusively by their Contractor Organisation (ContractorPM). Platform Admin has read-only oversight.");
        }

        if (target.UserId == actor.UserId)
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.SelfRestrictionDenied,
                "Admin cannot suspend their own privileged account.");
        }

        if (target.PlatformRole == ActorRole.SiteSupervisor)
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.UnauthorizedWrite,
                "Site Supervisor accounts are managed exclusively by their Contractor Organisation (ContractorPM). Platform Admin has read-only oversight.");
        }

        var version = EnsureUserVersion(target, expectedRowVersion);
        if (!version.IsSuccess)
            return FailUser(version.Error!);

        if (string.IsNullOrWhiteSpace(reason))
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.ReasonRequired,
                "suspension reason is required.");
        }

        if (target.AccountStatus is not (PlatformAccountStatus.Active or PlatformAccountStatus.Pending))
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.InvalidTarget,
                $"Cannot suspend user '{target.UserId}' from status {target.AccountStatus}.");
        }

        var previous = target.AccountStatus;
        var verificationSnapshot = target.CompanyVerificationStatus;

        var suspended = target with
        {
            AccountStatus = PlatformAccountStatus.Suspended,
            RowVersion = target.RowVersion + 1,
            SuspendedAt = suspendedAt,
            SuspensionReason = reason.Trim(),
            ReactivatedAt = null
        };

        var audit = NewAudit(
            auditId,
            AdminAuditCategory.AccountSuspend,
            "ACCOUNT_SUSPEND",
            actor.UserId,
            suspended.UserId,
            (int)suspended.RowVersion,
            $"Suspended user '{suspended.UserId}' ({previous}→{suspended.AccountStatus}); verification unchanged={verificationSnapshot}; reason={suspended.SuspensionReason}",
            suspendedAt);

        return AdminGovernanceResult<AccountRestrictionResult>.Ok(
            new AccountRestrictionResult(suspended, audit, SessionsRevoked: true));
    }

    public static AdminGovernanceResult<AccountRestrictionResult> ReactivateUser(
        ActorContext actor,
        PlatformUserAccount target,
        string reason,
        DateTimeOffset reactivatedAt,
        long expectedRowVersion,
        PlatformAccountStatus? actorAccountStatus = null,
        Guid? auditId = null)
    {
        var gate = PlatformRoleScopePolicy.EnsureCanGovernAccounts(actor, actorAccountStatus);
        if (!gate.IsSuccess)
            return FailUser(gate.Error!);

        if (target.PlatformRole == ActorRole.SiteSupervisor)
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.UnauthorizedWrite,
                "Site Supervisor accounts are managed exclusively by their Contractor Organisation (ContractorPM). Platform Admin has read-only oversight.");
        }

        var version = EnsureUserVersion(target, expectedRowVersion);
        if (!version.IsSuccess)
            return FailUser(version.Error!);

        if (string.IsNullOrWhiteSpace(reason))
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.ReasonRequired,
                "reactivation reason is required.");
        }

        if (target.AccountStatus != PlatformAccountStatus.Suspended)
        {
            return AdminGovernanceResult<AccountRestrictionResult>.Fail(
                AdminGovernanceErrorCode.InvalidTarget,
                $"Cannot reactivate user '{target.UserId}' from status {target.AccountStatus}.");
        }

        var previous = target.AccountStatus;
        var verificationSnapshot = target.CompanyVerificationStatus;

        var reactivated = target with
        {
            AccountStatus = PlatformAccountStatus.Active,
            RowVersion = target.RowVersion + 1,
            ReactivatedAt = reactivatedAt,
            SuspensionReason = null
        };

        var audit = NewAudit(
            auditId,
            AdminAuditCategory.AccountReactivate,
            "ACCOUNT_REACTIVATE",
            actor.UserId,
            reactivated.UserId,
            (int)reactivated.RowVersion,
            $"Reactivated user '{reactivated.UserId}' ({previous}→{reactivated.AccountStatus}); verification unchanged={verificationSnapshot}; reason={reason.Trim()}",
            reactivatedAt);

        return AdminGovernanceResult<AccountRestrictionResult>.Ok(
            new AccountRestrictionResult(reactivated, audit, SessionsRevoked: false));
    }

    public static AdminGovernanceResult<OrganisationRestrictionResult> SuspendOrganisation(
        ActorContext actor,
        PlatformOrganisationAccount target,
        string reason,
        DateTimeOffset suspendedAt,
        long expectedRowVersion,
        PlatformAccountStatus? actorAccountStatus = null,
        Guid? auditId = null)
    {
        var gate = PlatformRoleScopePolicy.EnsureCanGovernAccounts(actor, actorAccountStatus);
        if (!gate.IsSuccess)
            return FailOrg(gate.Error!);

        var version = EnsureOrgVersion(target, expectedRowVersion);
        if (!version.IsSuccess)
            return FailOrg(version.Error!);

        if (string.IsNullOrWhiteSpace(reason))
        {
            return AdminGovernanceResult<OrganisationRestrictionResult>.Fail(
                AdminGovernanceErrorCode.ReasonRequired,
                "suspension reason is required.");
        }

        if (target.AccountStatus != OrganisationAccountStatus.Active)
        {
            return AdminGovernanceResult<OrganisationRestrictionResult>.Fail(
                AdminGovernanceErrorCode.InvalidTarget,
                $"Cannot suspend organisation '{target.OrganisationId}' from status {target.AccountStatus}.");
        }

        var previous = target.AccountStatus;
        var verificationSnapshot = target.VerificationStatus;

        var suspended = target with
        {
            AccountStatus = OrganisationAccountStatus.Suspended,
            RowVersion = target.RowVersion + 1,
            SuspendedAt = suspendedAt,
            SuspensionReason = reason.Trim(),
            ReactivatedAt = null
        };

        var audit = NewAudit(
            auditId,
            AdminAuditCategory.OrganisationSuspend,
            "ORG_SUSPEND",
            actor.UserId,
            suspended.OrganisationId,
            (int)suspended.RowVersion,
            $"Suspended org '{suspended.OrganisationId}' ({previous}→{suspended.AccountStatus}); verification unchanged={verificationSnapshot}; reason={suspended.SuspensionReason}",
            suspendedAt);

        return AdminGovernanceResult<OrganisationRestrictionResult>.Ok(
            new OrganisationRestrictionResult(suspended, audit, SessionsRevoked: true));
    }

    public static AdminGovernanceResult<OrganisationRestrictionResult> ReactivateOrganisation(
        ActorContext actor,
        PlatformOrganisationAccount target,
        string reason,
        DateTimeOffset reactivatedAt,
        long expectedRowVersion,
        PlatformAccountStatus? actorAccountStatus = null,
        Guid? auditId = null)
    {
        var gate = PlatformRoleScopePolicy.EnsureCanGovernAccounts(actor, actorAccountStatus);
        if (!gate.IsSuccess)
            return FailOrg(gate.Error!);

        var version = EnsureOrgVersion(target, expectedRowVersion);
        if (!version.IsSuccess)
            return FailOrg(version.Error!);

        if (string.IsNullOrWhiteSpace(reason))
        {
            return AdminGovernanceResult<OrganisationRestrictionResult>.Fail(
                AdminGovernanceErrorCode.ReasonRequired,
                "reactivation reason is required.");
        }

        if (target.AccountStatus != OrganisationAccountStatus.Suspended)
        {
            return AdminGovernanceResult<OrganisationRestrictionResult>.Fail(
                AdminGovernanceErrorCode.InvalidTarget,
                $"Cannot reactivate organisation '{target.OrganisationId}' from status {target.AccountStatus}.");
        }

        var previous = target.AccountStatus;
        var verificationSnapshot = target.VerificationStatus;

        var reactivated = target with
        {
            AccountStatus = OrganisationAccountStatus.Active,
            RowVersion = target.RowVersion + 1,
            ReactivatedAt = reactivatedAt,
            SuspensionReason = null
        };

        var audit = NewAudit(
            auditId,
            AdminAuditCategory.OrganisationReactivate,
            "ORG_REACTIVATE",
            actor.UserId,
            reactivated.OrganisationId,
            (int)reactivated.RowVersion,
            $"Reactivated org '{reactivated.OrganisationId}' ({previous}→{reactivated.AccountStatus}); verification unchanged={verificationSnapshot}; reason={reason.Trim()}",
            reactivatedAt);

        return AdminGovernanceResult<OrganisationRestrictionResult>.Ok(
            new OrganisationRestrictionResult(reactivated, audit, SessionsRevoked: false));
    }

    /// <summary>
    /// Verification decisions must never silently reactivate a suspended account (QA-STATE-01).
    /// </summary>
    public static AdminGovernanceResult<PlatformUserAccount> ApplyVerificationDecisionWithoutReactivation(
        PlatformUserAccount account,
        CompanyVerificationStatus newVerificationStatus)
    {
        if (account.AccountStatus == PlatformAccountStatus.Suspended &&
            newVerificationStatus == CompanyVerificationStatus.Verified)
        {
            // Keep suspended; only update verification snapshot.
            return AdminGovernanceResult<PlatformUserAccount>.Ok(
                account with { CompanyVerificationStatus = newVerificationStatus });
        }

        return AdminGovernanceResult<PlatformUserAccount>.Ok(
            account with { CompanyVerificationStatus = newVerificationStatus });
    }

    private static AdminGovernanceResult<object> EnsureUserVersion(
        PlatformUserAccount account,
        long expectedRowVersion)
    {
        if (expectedRowVersion != account.RowVersion)
        {
            return AdminGovernanceResult<object>.Fail(
                AdminGovernanceErrorCode.StaleVersion,
                $"User governance version conflict: expected row_version {expectedRowVersion}, actual {account.RowVersion}.");
        }

        return AdminGovernanceResult<object>.Ok(new object());
    }

    private static AdminGovernanceResult<object> EnsureOrgVersion(
        PlatformOrganisationAccount organisation,
        long expectedRowVersion)
    {
        if (expectedRowVersion != organisation.RowVersion)
        {
            return AdminGovernanceResult<object>.Fail(
                AdminGovernanceErrorCode.StaleVersion,
                $"Organisation governance version conflict: expected row_version {expectedRowVersion}, actual {organisation.RowVersion}.");
        }

        return AdminGovernanceResult<object>.Ok(new object());
    }

    private static AdminAuditEvent NewAudit(
        Guid? auditId,
        AdminAuditCategory category,
        string action,
        Guid actorUserId,
        Guid? subjectId,
        int? subjectVersion,
        string summary,
        DateTimeOffset occurredAt) =>
        new(
            auditId ?? Guid.NewGuid(),
            category,
            action,
            actorUserId,
            subjectId,
            subjectVersion,
            summary,
            occurredAt);

    private static AdminGovernanceResult<AccountRestrictionResult> FailUser(AdminGovernanceError error) =>
        AdminGovernanceResult<AccountRestrictionResult>.Fail(error.Code, error.Message);

    private static AdminGovernanceResult<OrganisationRestrictionResult> FailOrg(AdminGovernanceError error) =>
        AdminGovernanceResult<OrganisationRestrictionResult>.Fail(error.Code, error.Message);
}

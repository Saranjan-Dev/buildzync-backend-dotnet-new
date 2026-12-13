using System.Net.Mail;
using System.Security.Cryptography;
using BuildZync.Application.Identity.Admin;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.AdminGovernance;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;

namespace BuildZync.Application.Identity.Onboarding;

public interface IContractorPasswordHasher
{
    string HashPassword(string password);

    bool VerifyPassword(string password, string storedHash);
}

public enum OtpNotificationKind
{
    ContractorRegistration,
    OwnerRegistration,
    PasswordRecovery,
    AdminLoginMfa
}

public interface IOtpNotificationSink
{
    Task DeliverRegistrationOtpAsync(
        string email,
        string fullName,
        string code,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    Task DeliverChallengeAsync(
        string email,
        string fullName,
        string code,
        OtpNotificationKind kind,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default) =>
        DeliverRegistrationOtpAsync(email, fullName, code, expiresAt, cancellationToken);

    Task DeliverStaffInvitationAsync(
        string email,
        string fullName,
        string organisationName,
        string role,
        string activationUrl,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

public interface IContractorRegistrationWorkspace
{
    Task<bool> EmailExistsAsync(string normalizedEmail, CancellationToken cancellationToken = default);

    Task<bool> BusinessRegNoExistsAsync(string normalizedBrn, CancellationToken cancellationToken = default);

    Task<User?> FindUserByEmailAsync(string normalizedEmail, CancellationToken cancellationToken = default);

    Task<User?> FindUserByIdAsync(string userId, CancellationToken cancellationToken = default);

    Task<Organisation?> FindOrganisationByIdAsync(string organisationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> FindAssignedProjectIdsAsync(string userId, string? organisationId, CancellationToken cancellationToken = default);

    Task<AuthChallenge?> FindLatestUnconsumedChallengeAsync(
        string userId,
        string purpose,
        CancellationToken cancellationToken = default);

    Task<AuthChallenge?> FindChallengeByIdAsync(
        string challengeId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserExternalIdentity>> FindLinkedIdentitiesAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<UserExternalIdentity?> FindLinkedIdentityByIdAsync(
        string userId,
        string identityId,
        CancellationToken cancellationToken = default);

    void RemoveLinkedIdentity(UserExternalIdentity identity);

    Task PersistPendingRegistrationAsync(
        User user,
        Organisation organisation,
        OrganisationMembership membership,
        AuthChallenge challenge,
        CancellationToken cancellationToken = default);

    Task PersistPendingOwnerRegistrationAsync(
        User user,
        AuthChallenge challenge,
        CancellationToken cancellationToken = default);

    Task AddChallengeAsync(AuthChallenge challenge, CancellationToken cancellationToken = default);

    Task AddAuditEventAsync(AuditLogEvent auditEvent, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    Task RevokeActiveSessionsAsync(string userId, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task<StaffInvitationLookupResult?> FindStaffInvitationByTokenHashAsync(string tokenHash, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StaffInvitation>> ListStaffInvitationsByOrgAsync(string orgId, CancellationToken cancellationToken = default);

    Task<StaffInvitation?> FindStaffInvitationByIdAsync(string invitationId, string orgId, CancellationToken cancellationToken = default);

    Task<StaffInvitation?> FindPendingStaffInvitationByEmailAsync(string orgId, string emailNormalized, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<User>> ListOrganisationFieldStaffUsersAsync(string orgId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BuildZync.Domain.Modules.Projects.Project>> ListOrganisationProjectsAsync(string orgId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StaffAssignment>> ListStaffAssignmentsByOrgAsync(string orgId, CancellationToken cancellationToken = default);

    Task AddStaffInvitationAsync(StaffInvitation invitation, CancellationToken cancellationToken = default);

    Task AddStaffAssignmentAsync(StaffAssignment assignment, CancellationToken cancellationToken = default);

    Task PersistInvitationAcceptanceAsync(
        StaffInvitation invitation,
        User user,
        bool isNewUser,
        OrganisationMembership? membership,
        IReadOnlyList<StaffAssignment>? assignments = null,
        IReadOnlyList<BuildZync.Domain.Modules.Projects.ProjectMembership>? projectMemberships = null,
        CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}

public sealed record StaffInvitationLookupResult(
    StaffInvitation Invitation,
    Organisation Organisation,
    User? InvitedByUser,
    IReadOnlyList<string> AssignedProjectIds);

public sealed record ContractorRegisterCommand(
    string FullName,
    string Email,
    string Phone,
    string LegalName,
    string District,
    string Password,
    string? TradingName,
    string? BusinessRegNo,
    string? CidaGrade,
    string? HeadOfficeAddress,
    DateTimeOffset Now);

public sealed record OwnerRegisterCommand(
    string FullName,
    string Email,
    string Password,
    string? Phone,
    string? District,
    string? PreferredLanguage,
    DateTimeOffset Now);

public enum ContractorRegistrationRejection
{
    None,
    InvalidInput,
    DuplicateEmail,
    DuplicateBusinessRegNo,
    InvalidOtp,
    ExpiredOtp,
    TooManyOtpAttempts,
    InvalidCredentials,
    RequiresOtpVerification,
    RequiresPasswordChange,
    AccountSuspendedOrInactive,
    AccountLocked,
    PasswordReuseNotAllowed
}

public sealed record ContractorRegistrationOperationResult(
    bool Success,
    ContractorRegistrationRejection Rejection,
    User? User = null,
    Organisation? Organisation = null,
    string? ErrorMessage = null);

public sealed class ContractorRegistrationService(
    IContractorRegistrationWorkspace workspace,
    IContractorPasswordHasher passwordHasher,
    IOtpNotificationSink otpSink,
    IEmailDeliverabilityValidator? emailValidator = null)
{
    public const string RegistrationOtpPurpose = "ContractorRegisterOtp";
    public const string PasswordResetOtpPurpose = "PasswordResetOtp";
    public const int MaxOtpAttempts = 5;
    public const int MaxFailedSignInAttempts = 5;
    public static readonly TimeSpan OtpLifetime = TimeSpan.FromMinutes(10);

    public async Task<ContractorRegistrationOperationResult> RegisterAsync(
        ContractorRegisterCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var email = (command.Email ?? string.Empty).Trim().ToLowerInvariant();
        var fullName = (command.FullName ?? string.Empty).Trim();
        var phone = (command.Phone ?? string.Empty).Trim();
        var legalName = (command.LegalName ?? string.Empty).Trim();
        var district = (command.District ?? string.Empty).Trim();
        var tradingName = string.IsNullOrWhiteSpace(command.TradingName)
            ? legalName
            : command.TradingName.Trim();
        var brn = (command.BusinessRegNo ?? string.Empty).Trim().ToUpperInvariant();
        var cidaGrade = string.IsNullOrWhiteSpace(command.CidaGrade)
            ? "Pending"
            : command.CidaGrade.Trim();
        var headOfficeAddress = string.IsNullOrWhiteSpace(command.HeadOfficeAddress)
            ? district
            : command.HeadOfficeAddress.Trim();

        if (string.IsNullOrWhiteSpace(fullName)
            || !IsValidEmail(email)
            || string.IsNullOrWhiteSpace(phone)
            || string.IsNullOrWhiteSpace(legalName)
            || string.IsNullOrWhiteSpace(district))
        {
            return Reject(
                ContractorRegistrationRejection.InvalidInput,
                "Full name, valid work email, phone number, legal company name, and primary district are required.");
        }

        if (string.IsNullOrWhiteSpace(command.Password) || command.Password.Trim().Length < 8)
        {
            return Reject(
                ContractorRegistrationRejection.InvalidInput,
                "Password must be at least 8 characters long.");
        }

        if (emailValidator is not null)
        {
            var deliverability = await emailValidator.ValidateAsync(email, cancellationToken);
            if (!deliverability.IsDeliverable)
            {
                return Reject(
                    ContractorRegistrationRejection.InvalidInput,
                    deliverability.ErrorMessage ?? "Please enter a valid, active email address.");
            }
        }

        if (await workspace.EmailExistsAsync(email, cancellationToken))
        {
            return Reject(
                ContractorRegistrationRejection.DuplicateEmail,
                "An account with this work email address is already registered.");
        }

        if (!string.IsNullOrWhiteSpace(brn)
            && await workspace.BusinessRegNoExistsAsync(brn, cancellationToken))
        {
            return Reject(
                ContractorRegistrationRejection.DuplicateBusinessRegNo,
                "A contracting organisation with this Business Registration Number (BRN) is already registered.");
        }

        var orgId = "org_" + Guid.NewGuid().ToString("N");
        var effectiveBrn = string.IsNullOrWhiteSpace(brn)
            ? $"PENDING-{orgId[^8..].ToUpperInvariant()}"
            : brn;
        var userId = "usr_" + Guid.NewGuid().ToString("N");
        var membershipId = "mem_" + Guid.NewGuid().ToString("N");
        var passwordHash = passwordHasher.HashPassword(command.Password);

        var user = new User
        {
            Id = userId,
            FullName = fullName,
            Email = email,
            Phone = phone,
            PasswordHash = passwordHash,
            MustChangePassword = false,
            AccountCategory = AccountCategories.ContractorPm,
            AccountState = AccountStates.Pending,
            OrganisationId = orgId,
            RegisteredAt = command.Now,
            TokenVersion = 1,
            FailedLoginAttempts = 0
        };

        var organisation = new Organisation
        {
            Id = orgId,
            OwnerPmUserId = user.Id,
            LegalName = legalName,
            TradingName = tradingName,
            BusinessRegNo = effectiveBrn,
            CidaGrade = cidaGrade,
            LocationSummary = district,
            HeadOfficeAddress = headOfficeAddress,
            ServiceCategories = [],
            ServiceDistricts = [district],
            VerificationState = CompanyVerificationStatus.PendingReview.ToString(),
            CreatedAt = command.Now
        };

        var membership = new OrganisationMembership
        {
            Id = membershipId,
            OrgId = organisation.Id,
            UserId = user.Id,
            MembershipRole = OnboardingMembershipAssignment.RegisteringMemberRole,
            Status = OnboardingMembershipAssignment.AssignedStatus,
            JoinedAt = command.Now,
            CreatedAt = command.Now
        };

        var otpCode = GenerateOtpCode();
        var challenge = new AuthChallenge
        {
            Id = "chl_" + Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Purpose = RegistrationOtpPurpose,
            SecretHash = SecretDigest.Sha256Hex(otpCode),
            AttemptCount = 0,
            ExpiresAt = command.Now.Add(OtpLifetime),
            CreatedAt = command.Now
        };

        await workspace.PersistPendingRegistrationAsync(user, organisation, membership, challenge, cancellationToken);
        await otpSink.DeliverChallengeAsync(user.Email, user.FullName, otpCode, OtpNotificationKind.ContractorRegistration, challenge.ExpiresAt, cancellationToken);

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, organisation);
    }

    public async Task<ContractorRegistrationOperationResult> RegisterOwnerAsync(
        OwnerRegisterCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var email = (command.Email ?? string.Empty).Trim().ToLowerInvariant();
        var fullName = (command.FullName ?? string.Empty).Trim();
        var phone = string.IsNullOrWhiteSpace(command.Phone) ? "Not provided" : command.Phone.Trim();
        var district = string.IsNullOrWhiteSpace(command.District) ? null : command.District.Trim();
        var locale = (command.PreferredLanguage ?? "en").Trim().ToLowerInvariant();
        if (locale is not ("en" or "si" or "ta"))
        {
            locale = "en";
        }

        if (fullName.Length < 3 || !IsValidEmail(email))
        {
            return Reject(
                ContractorRegistrationRejection.InvalidInput,
                "Full name (minimum 3 characters) and a valid email address are required.");
        }

        if (string.IsNullOrWhiteSpace(command.Password) || command.Password.Trim().Length < 8)
        {
            return Reject(
                ContractorRegistrationRejection.InvalidInput,
                "Password must be at least 8 characters long.");
        }

        if (emailValidator is not null)
        {
            var deliverability = await emailValidator.ValidateAsync(email, cancellationToken);
            if (!deliverability.IsDeliverable)
            {
                return Reject(
                    ContractorRegistrationRejection.InvalidInput,
                    deliverability.ErrorMessage ?? "Please enter a valid, active email address.");
            }
        }

        if (await workspace.EmailExistsAsync(email, cancellationToken))
        {
            return Reject(
                ContractorRegistrationRejection.DuplicateEmail,
                "An account with this email address is already registered.");
        }

        var otpCode = GenerateOtpCode();
        var user = new User
        {
            Id = "usr_" + Guid.NewGuid().ToString("N"),
            FullName = fullName,
            Email = email,
            Phone = phone.Length > 32 ? phone[..32] : phone,
            PasswordHash = passwordHasher.HashPassword(command.Password),
            MustChangePassword = false,
            AccountCategory = AccountCategories.ProjectOwner,
            AccountState = AccountStates.Pending,
            Address = district,
            PreferredLocale = locale,
            RegisteredAt = command.Now,
            TokenVersion = 1,
            FailedLoginAttempts = 0
        };

        var challenge = new AuthChallenge
        {
            Id = "chl_" + Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Purpose = RegistrationOtpPurpose,
            SecretHash = SecretDigest.Sha256Hex(otpCode),
            AttemptCount = 0,
            ExpiresAt = command.Now.Add(OtpLifetime),
            CreatedAt = command.Now
        };

        await workspace.PersistPendingOwnerRegistrationAsync(user, challenge, cancellationToken);
        await otpSink.DeliverChallengeAsync(user.Email, user.FullName, otpCode, OtpNotificationKind.OwnerRegistration, challenge.ExpiresAt, cancellationToken);

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, null);
    }

    public async Task<bool> ResendOtpAsync(
        string rawEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidEmail(email))
        {
            return false;
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        if (user is null
            || user.AccountCategory is not (AccountCategories.ContractorPm or AccountCategories.ProjectOwner)
            || user.AccountState != AccountStates.Pending)
        {
            // Non-enumerating acceptance for unknown or non-pending emails
            return true;
        }

        var prior = await workspace.FindLatestUnconsumedChallengeAsync(user.Id, RegistrationOtpPurpose, cancellationToken);
        if (prior is not null)
        {
            prior.ConsumedAt = now;
        }

        var otpCode = GenerateOtpCode();
        var fresh = new AuthChallenge
        {
            Id = "chl_" + Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Purpose = RegistrationOtpPurpose,
            SecretHash = SecretDigest.Sha256Hex(otpCode),
            AttemptCount = 0,
            ExpiresAt = now.Add(OtpLifetime),
            CreatedAt = now
        };

        await workspace.AddChallengeAsync(fresh, cancellationToken);
        await workspace.SaveChangesAsync(cancellationToken);
        var kind = user.AccountCategory == AccountCategories.ProjectOwner
            ? OtpNotificationKind.OwnerRegistration
            : OtpNotificationKind.ContractorRegistration;
        await otpSink.DeliverChallengeAsync(user.Email, user.FullName, otpCode, kind, fresh.ExpiresAt, cancellationToken);
        return true;
    }

    public async Task<ContractorRegistrationOperationResult> VerifyOtpAsync(
        string rawEmail,
        string rawCode,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        var code = (rawCode ?? string.Empty).Trim();
        if (!IsValidEmail(email) || code.Length != 6 || !code.All(char.IsDigit))
        {
            return Reject(ContractorRegistrationRejection.InvalidOtp, "Provide your work email and a valid 6-digit verification code.");
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        if (user is null || user.AccountCategory is not (AccountCategories.ContractorPm or AccountCategories.ProjectOwner))
        {
            return Reject(ContractorRegistrationRejection.InvalidOtp, "Invalid verification code or account.");
        }

        if (user.AccountState != AccountStates.Pending)
        {
            return Reject(
                ContractorRegistrationRejection.InvalidOtp,
                "This account does not have a pending registration verification challenge.");
        }

        var challenge = await workspace.FindLatestUnconsumedChallengeAsync(user.Id, RegistrationOtpPurpose, cancellationToken);
        if (challenge is null)
        {
            return Reject(ContractorRegistrationRejection.InvalidOtp, "No active verification code was found. Request a fresh code.");
        }

        if (challenge.AttemptCount >= MaxOtpAttempts)
        {
            return Reject(ContractorRegistrationRejection.TooManyOtpAttempts, "Maximum verification attempts exceeded. Request a fresh code.");
        }

        if (challenge.ExpiresAt <= now)
        {
            return Reject(ContractorRegistrationRejection.ExpiredOtp, "Verification code has expired. Request a fresh code.");
        }

        var presentedHash = SecretDigest.Sha256Hex(code);
        if (!SecretDigest.FixedEquals(presentedHash, challenge.SecretHash))
        {
            challenge.AttemptCount++;
            await workspace.SaveChangesAsync(cancellationToken);
            if (challenge.AttemptCount >= MaxOtpAttempts)
            {
                return Reject(ContractorRegistrationRejection.TooManyOtpAttempts, "Maximum verification attempts exceeded. Request a fresh code.");
            }

            return Reject(ContractorRegistrationRejection.InvalidOtp, "Incorrect 6-digit verification code.");
        }

        challenge.ConsumedAt = now;
        user.AccountState = AccountStates.Active;
        user.LastLoginAt = now;
        await workspace.SaveChangesAsync(cancellationToken);

        var org = string.IsNullOrWhiteSpace(user.OrganisationId)
            ? null
            : await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, org);
    }

    public async Task<ContractorRegistrationOperationResult> VerifyCredentialsAsync(
        string rawEmail,
        string rawPassword,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidEmail(email) || string.IsNullOrWhiteSpace(rawPassword))
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "Enter your registered email address and password.");
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        if (user is null)
        {
            return Reject(ContractorRegistrationRejection.InvalidCredentials, "Invalid email address or password.");
        }

        if (string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            return Reject(
                ContractorRegistrationRejection.InvalidCredentials,
                "This account was registered with Google and has no password set yet. Sign in with Google, or use Forgot Password to create a password.");
        }

        if (user.FailedLoginAttempts >= MaxFailedSignInAttempts)
        {
            return Reject(ContractorRegistrationRejection.AccountLocked, "Account temporarily locked due to repeated failed sign-in attempts.");
        }

        if (!passwordHasher.VerifyPassword(rawPassword, user.PasswordHash))
        {
            user.FailedLoginAttempts++;
            await workspace.SaveChangesAsync(cancellationToken);
            if (user.FailedLoginAttempts >= MaxFailedSignInAttempts)
            {
                return Reject(ContractorRegistrationRejection.AccountLocked, "Account temporarily locked due to repeated failed sign-in attempts.");
            }

            return Reject(ContractorRegistrationRejection.InvalidCredentials, "Invalid email address or password.");
        }

        if (user.AccountState == AccountStates.Pending)
        {
            return new ContractorRegistrationOperationResult(
                false,
                ContractorRegistrationRejection.RequiresOtpVerification,
                User: user,
                ErrorMessage: "Email verification is required before signing in.");
        }

        if (user.AccountState != AccountStates.Active)
        {
            return Reject(ContractorRegistrationRejection.AccountSuspendedOrInactive, "Account is not active.");
        }

        if (user.MustChangePassword)
        {
            return new ContractorRegistrationOperationResult(
                false,
                ContractorRegistrationRejection.RequiresPasswordChange,
                User: user,
                ErrorMessage: "Password change required before continuing.");
        }

        user.FailedLoginAttempts = 0;
        user.LastLoginAt = now;
        await workspace.SaveChangesAsync(cancellationToken);

        var org = string.IsNullOrWhiteSpace(user.OrganisationId)
            ? null
            : await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, org);
    }

    public async Task<bool> StartPasswordRecoveryAsync(
        string rawEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidEmail(email))
        {
            return false;
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        if (user is null || user.AccountState != AccountStates.Active)
        {
            // Non-enumerating acceptance for unknown or non-active emails
            return true;
        }

        var prior = await workspace.FindLatestUnconsumedChallengeAsync(user.Id, PasswordResetOtpPurpose, cancellationToken);
        if (prior is not null)
        {
            prior.ConsumedAt = now;
        }

        var otpCode = GenerateOtpCode();
        var fresh = new AuthChallenge
        {
            Id = "chl_" + Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Purpose = PasswordResetOtpPurpose,
            SecretHash = SecretDigest.Sha256Hex(otpCode),
            AttemptCount = 0,
            ExpiresAt = now.Add(OtpLifetime),
            CreatedAt = now
        };

        await workspace.AddChallengeAsync(fresh, cancellationToken);
        await workspace.SaveChangesAsync(cancellationToken);
        await otpSink.DeliverChallengeAsync(user.Email, user.FullName, otpCode, OtpNotificationKind.PasswordRecovery, fresh.ExpiresAt, cancellationToken);
        return true;
    }

    /// <summary>
    /// Step 1 of recovery UI: validate the 6-digit OTP without changing the password.
    /// Challenge stays unconsumed so <see cref="CompletePasswordRecoveryAsync"/> can finish the reset.
    /// </summary>
    public async Task<ContractorRegistrationOperationResult> VerifyPasswordRecoveryAsync(
        string rawEmail,
        string rawCode,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var gate = await ValidatePasswordRecoveryOtpAsync(rawEmail, rawCode, now, consumeOnSuccess: false, cancellationToken);
        if (!gate.Success)
        {
            return gate.Failure!;
        }

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, gate.User);
    }

    public async Task<ContractorRegistrationOperationResult> CompletePasswordRecoveryAsync(
        string rawEmail,
        string rawCode,
        string rawNewPassword,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawNewPassword) || rawNewPassword.Trim().Length < 8)
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "New password must be at least 8 characters long.");
        }

        // Do not consume OTP until password policy checks pass (reuse rejection must leave OTP usable).
        var gate = await ValidatePasswordRecoveryOtpAsync(rawEmail, rawCode, now, consumeOnSuccess: false, cancellationToken);
        if (!gate.Success)
        {
            return gate.Failure!;
        }

        var user = gate.User!;
        var newPassword = rawNewPassword.Trim();

        if (!string.IsNullOrWhiteSpace(user.PasswordHash)
            && passwordHasher.VerifyPassword(newPassword, user.PasswordHash))
        {
            return Reject(
                ContractorRegistrationRejection.PasswordReuseNotAllowed,
                "New password must be different from your current password.");
        }

        gate.Challenge!.ConsumedAt = now;
        user.PasswordHash = passwordHasher.HashPassword(newPassword);
        user.MustChangePassword = false;
        user.FailedLoginAttempts = 0;
        user.TokenVersion++;
        await workspace.RevokeActiveSessionsAsync(user.Id, now, cancellationToken);
        await workspace.SaveChangesAsync(cancellationToken);

        var org = string.IsNullOrWhiteSpace(user.OrganisationId)
            ? null
            : await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, org);
    }

    private sealed record PasswordRecoveryOtpGate(
        bool Success,
        ContractorRegistrationOperationResult? Failure,
        User? User,
        AuthChallenge? Challenge);

    private async Task<PasswordRecoveryOtpGate> ValidatePasswordRecoveryOtpAsync(
        string rawEmail,
        string rawCode,
        DateTimeOffset now,
        bool consumeOnSuccess,
        CancellationToken cancellationToken)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        var code = (rawCode ?? string.Empty).Trim();
        if (!IsValidEmail(email) || code.Length != 6 || !code.All(char.IsDigit))
        {
            return new PasswordRecoveryOtpGate(
                false,
                Reject(ContractorRegistrationRejection.InvalidOtp, "Provide your work email and a valid 6-digit recovery code."),
                null,
                null);
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        if (user is null || user.AccountState != AccountStates.Active)
        {
            return new PasswordRecoveryOtpGate(
                false,
                Reject(ContractorRegistrationRejection.InvalidOtp, "Invalid recovery code or account."),
                null,
                null);
        }

        var challenge = await workspace.FindLatestUnconsumedChallengeAsync(user.Id, PasswordResetOtpPurpose, cancellationToken);
        if (challenge is null)
        {
            return new PasswordRecoveryOtpGate(
                false,
                Reject(ContractorRegistrationRejection.InvalidOtp, "No active recovery code was found. Request a fresh code."),
                null,
                null);
        }

        if (challenge.AttemptCount >= MaxOtpAttempts)
        {
            return new PasswordRecoveryOtpGate(
                false,
                Reject(ContractorRegistrationRejection.TooManyOtpAttempts, "Maximum verification attempts exceeded. Request a fresh code."),
                null,
                null);
        }

        if (challenge.ExpiresAt <= now)
        {
            return new PasswordRecoveryOtpGate(
                false,
                Reject(ContractorRegistrationRejection.ExpiredOtp, "Recovery code has expired. Request a fresh code."),
                null,
                null);
        }

        var presentedHash = SecretDigest.Sha256Hex(code);
        if (!SecretDigest.FixedEquals(presentedHash, challenge.SecretHash))
        {
            challenge.AttemptCount++;
            await workspace.SaveChangesAsync(cancellationToken);
            if (challenge.AttemptCount >= MaxOtpAttempts)
            {
                return new PasswordRecoveryOtpGate(
                    false,
                    Reject(ContractorRegistrationRejection.TooManyOtpAttempts, "Maximum verification attempts exceeded. Request a fresh code."),
                    null,
                    null);
            }

            return new PasswordRecoveryOtpGate(
                false,
                Reject(ContractorRegistrationRejection.InvalidOtp, "Incorrect 6-digit recovery code."),
                null,
                null);
        }

        if (consumeOnSuccess)
        {
            // Caller must set ConsumedAt after additional password policy checks succeed.
            return new PasswordRecoveryOtpGate(true, null, user, challenge);
        }

        await workspace.SaveChangesAsync(cancellationToken);
        return new PasswordRecoveryOtpGate(true, null, user, challenge);
    }

    public async Task<ContractorRegistrationOperationResult> CompleteFirstLoginPasswordChangeAsync(
        string rawUserId,
        string rawNewPassword,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var userId = (rawUserId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "User identifier is required.");
        }

        if (string.IsNullOrWhiteSpace(rawNewPassword) || rawNewPassword.Trim().Length < 8)
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "New password must be at least 8 characters long.");
        }

        var user = await workspace.FindUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return Reject(ContractorRegistrationRejection.InvalidCredentials, "Account could not be located.");
        }

        if (user.AccountState != AccountStates.Active)
        {
            return Reject(ContractorRegistrationRejection.AccountSuspendedOrInactive, "Account is not active.");
        }

        if (!user.MustChangePassword)
        {
            return Reject(ContractorRegistrationRejection.AccountSuspendedOrInactive, "Password change is not pending for this account.");
        }

        user.PasswordHash = passwordHasher.HashPassword(rawNewPassword);
        user.MustChangePassword = false;
        user.FailedLoginAttempts = 0;
        user.TokenVersion++;
        user.LastLoginAt = now;
        await workspace.RevokeActiveSessionsAsync(user.Id, now, cancellationToken);
        await workspace.SaveChangesAsync(cancellationToken);

        var org = string.IsNullOrWhiteSpace(user.OrganisationId)
            ? null
            : await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);

        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, org);
    }

    public async Task<StaffInvitationLookupResult?> LookupStaffInvitationAsync(
        string rawToken,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var token = (rawToken ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var hash = SecretDigest.Sha256Hex(token);
        var lookup = await workspace.FindStaffInvitationByTokenHashAsync(hash, cancellationToken);
        if (lookup is null)
        {
            return null;
        }

        if (string.Equals(lookup.Invitation.Status, "Pending", StringComparison.OrdinalIgnoreCase)
            && lookup.Invitation.RevokedAt is null
            && lookup.Invitation.ExpiresAt <= now)
        {
            lookup.Invitation.Status = "Expired";
            await workspace.SaveChangesAsync(cancellationToken);
        }

        return lookup;
    }

    public async Task<ContractorRegistrationOperationResult> AcceptStaffInvitationAsync(
        string rawToken,
        string? rawFullName,
        string? rawPhone,
        string rawPassword,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var token = (rawToken ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "Invitation token is required.");
        }

        if (string.IsNullOrWhiteSpace(rawPassword) || rawPassword.Trim().Length < 8)
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "Password must be at least 8 characters long.");
        }

        var lookup = await workspace.FindStaffInvitationByTokenHashAsync(SecretDigest.Sha256Hex(token), cancellationToken);
        if (lookup is null)
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "Invitation token was not found.");
        }

        var invitation = lookup.Invitation;
        if (invitation.RevokedAt is not null || string.Equals(invitation.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
        {
            return Reject(ContractorRegistrationRejection.AccountSuspendedOrInactive, "This invitation has been revoked.");
        }

        if (string.Equals(invitation.Status, "Accepted", StringComparison.OrdinalIgnoreCase) || invitation.AcceptedAt is not null)
        {
            return Reject(ContractorRegistrationRejection.DuplicateEmail, "This invitation has already been accepted.");
        }

        if (invitation.ExpiresAt <= now || string.Equals(invitation.Status, "Expired", StringComparison.OrdinalIgnoreCase))
        {
            return Reject(ContractorRegistrationRejection.ExpiredOtp, "This invitation has expired.");
        }

        var normalizedEmail = invitation.Email.Trim().ToLowerInvariant();
        var existingUser = await workspace.FindUserByEmailAsync(normalizedEmail, cancellationToken);
        if (existingUser is not null && string.Equals(existingUser.AccountState, AccountStates.Suspended, StringComparison.Ordinal))
        {
            return Reject(
                ContractorRegistrationRejection.AccountSuspendedOrInactive,
                "This account is suspended by Platform Administration and cannot be reactivated via staff invitation.");
        }

        if (existingUser is not null && existingUser.AccountState == AccountStates.Active)
        {
            var msg = string.Equals(existingUser.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal)
                ? string.Equals(existingUser.OrganisationId, invitation.OrgId, StringComparison.Ordinal)
                    ? "This supervisor is already active in your organisation. Assign them directly to the project."
                    : "This supervisor is currently active with another contracting firm. They can accept a new firm invite once released."
                : "An active account with this email already exists.";
            return Reject(ContractorRegistrationRejection.DuplicateEmail, msg);
        }

        var fullName = string.IsNullOrWhiteSpace(rawFullName) ? invitation.FullName : rawFullName.Trim();
        var phone = string.IsNullOrWhiteSpace(rawPhone) ? invitation.Phone : rawPhone.Trim();
        if (!string.Equals(invitation.Role, AccountCategories.SiteSupervisor, StringComparison.OrdinalIgnoreCase))
        {
            return Reject(ContractorRegistrationRejection.AccountSuspendedOrInactive, "Only SiteSupervisor invitations are enabled.");
        }

        const string category = AccountCategories.SiteSupervisor;
        var passwordHash = passwordHasher.HashPassword(rawPassword);

        var isNewUser = existingUser is null;
        var user = existingUser ?? new User
        {
            Id = "usr_" + Guid.NewGuid().ToString("N"),
            FullName = fullName,
            Email = normalizedEmail,
            Phone = phone,
            AccountCategory = category,
            AccountState = AccountStates.Active,
            RegisteredAt = now,
            TokenVersion = 1
        };

        user.FullName = fullName;
        user.Phone = phone;
        user.PasswordHash = passwordHash;
        user.MustChangePassword = false;
        user.FailedLoginAttempts = 0;
        user.AccountCategory = category;
        user.AccountState = AccountStates.Active;
        user.OrganisationId = invitation.OrgId;
        if (!string.IsNullOrWhiteSpace(invitation.AvatarUrl))
        {
            user.AvatarUrl = invitation.AvatarUrl.Trim();
        }
        user.LastLoginAt = now;

        var membership = new OrganisationMembership
        {
            Id = "mem_" + Guid.NewGuid().ToString("N"),
            OrgId = invitation.OrgId,
            UserId = user.Id,
            MembershipRole = category,
            Status = "Active",
            JoinedAt = now,
            CreatedAt = now
        };

        invitation.Status = "Accepted";
        invitation.AcceptedAt = now;
        invitation.AcceptedUserId = user.Id;

        var siblingInvitations = await workspace.ListStaffInvitationsByOrgAsync(invitation.OrgId, cancellationToken);
        foreach (var sibling in siblingInvitations)
        {
            if (string.Equals(sibling.Id, invitation.Id, StringComparison.Ordinal))
            {
                continue;
            }
            var siblingEmail = sibling.Email.Trim().ToLowerInvariant();
            if (string.Equals(siblingEmail, normalizedEmail, StringComparison.Ordinal)
                && string.Equals(sibling.Status, "Pending", StringComparison.OrdinalIgnoreCase)
                && sibling.RevokedAt is null)
            {
                sibling.Status = "Revoked";
                sibling.RevokedAt = now;
            }
        }

        var orgProjects = await workspace.ListOrganisationProjectsAsync(invitation.OrgId, cancellationToken);
        var validOrgProjectIds = new HashSet<string>(orgProjects.Select(p => p.Id), StringComparer.Ordinal);
        var assignedIds = (lookup.AssignedProjectIds.Count > 0
                ? lookup.AssignedProjectIds
                : StaffInvitation.ParseAssignedProjectIds(invitation.AssignedProjectIdsJson))
            .Where(id => validOrgProjectIds.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var existingAssignments = await workspace.ListStaffAssignmentsByOrgAsync(invitation.OrgId, cancellationToken);
        var staffAssignments = new List<StaffAssignment>();
        var projectMemberships = new List<BuildZync.Domain.Modules.Projects.ProjectMembership>();
        foreach (var projectId in assignedIds)
        {
            var alreadyAssigned = existingAssignments.Any(a =>
                string.Equals(a.UserId, user.Id, StringComparison.Ordinal)
                && string.Equals(a.ProjectId, projectId, StringComparison.Ordinal)
                && a.IsActive
                && a.RevokedAt is null);
            if (!alreadyAssigned)
            {
                staffAssignments.Add(new StaffAssignment
                {
                    Id = "asg_" + Guid.NewGuid().ToString("N"),
                    OrgId = invitation.OrgId,
                    UserId = user.Id,
                    ProjectId = projectId,
                    AssignedRole = category,
                    AssignedByUserId = invitation.InvitedByUserId,
                    IsActive = true,
                    AssignedAt = now
                });
            }

            projectMemberships.Add(new BuildZync.Domain.Modules.Projects.ProjectMembership
            {
                Id = "pmm_" + Guid.NewGuid().ToString("N"),
                ProjectId = projectId,
                UserId = user.Id,
                OrgId = invitation.OrgId,
                Role = category,
                Status = "Active",
                StartsAt = now,
                CreatedAt = now
            });
        }

        await workspace.PersistInvitationAcceptanceAsync(
            invitation,
            user,
            isNewUser,
            membership,
            staffAssignments,
            projectMemberships,
            cancellationToken);
        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, lookup.Organisation);
    }

    public async Task<(User User, Organisation? Organisation, IReadOnlyList<string> ProjectIds)?> FindCurrentUserSummaryAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var user = await workspace.FindUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var org = string.IsNullOrWhiteSpace(user.OrganisationId)
            ? null
            : await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);
        var projectIds = await workspace.FindAssignedProjectIdsAsync(user.Id, user.OrganisationId, cancellationToken);
        return (user, org, projectIds);
    }

    public async Task<bool> IsPlatformAdminEmailAsync(string rawEmail, CancellationToken cancellationToken = default)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidEmail(email))
        {
            return false;
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        return user is not null && string.Equals(user.AccountCategory, AccountCategories.PlatformAdmin, StringComparison.Ordinal);
    }

    public async Task<(bool Success, ContractorRegistrationRejection Rejection, User? User, AuthChallenge? Challenge, string? ErrorMessage)> StartAdminSignInMfaAsync(
        string rawEmail,
        string rawPassword,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidEmail(email) || string.IsNullOrWhiteSpace(rawPassword))
        {
            return (false, ContractorRegistrationRejection.InvalidCredentials, null, null, "Enter a valid administrator email and password.");
        }

        var user = await workspace.FindUserByEmailAsync(email, cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            return (false, ContractorRegistrationRejection.InvalidCredentials, null, null, "Invalid email address or password.");
        }

        var matches = passwordHasher.VerifyPassword(rawPassword, user.PasswordHash);
        var decision = AdminAuthenticationRules.Evaluate(new AdminCredentialCommand(
            user.AccountCategory,
            user.AccountState,
            matches,
            user.FailedLoginAttempts,
            MaxFailedSignInAttempts,
            ClientClaimsMfaVerified: false));

        if (decision.Code == AdminSignInCode.Throttled)
        {
            await RecordAdminSecurityAuditAsync("User", user.Id, "AdminSignInRejected", user.Id, "Rejected Platform Admin sign-in due to failed-attempt throttling.", "throttled", now, cancellationToken);
            return (false, ContractorRegistrationRejection.AccountLocked, user, null, "Too many authentication attempts. Try again later or reset password.");
        }

        if (decision.Code == AdminSignInCode.AccountBlocked || decision.Code == AdminSignInCode.NotAdmin)
        {
            await RecordAdminSecurityAuditAsync("User", user.Id, "AdminSignInRejected", user.Id, "Rejected Platform Admin sign-in for inactive or ineligible account.", "account_blocked", now, cancellationToken);
            return (false, ContractorRegistrationRejection.AccountSuspendedOrInactive, user, null, "Administrator account is not active or eligible.");
        }

        if (decision.Code != AdminSignInCode.MfaRequired)
        {
            user.FailedLoginAttempts++;
            var outcomeReason = user.FailedLoginAttempts >= MaxFailedSignInAttempts ? "throttled" : "invalid_credential";
            await RecordAdminSecurityAuditAsync("User", user.Id, "AdminSignInRejected", user.Id, "Rejected Platform Admin sign-in with invalid credentials.", outcomeReason, now, cancellationToken);
            if (user.FailedLoginAttempts >= MaxFailedSignInAttempts)
            {
                return (false, ContractorRegistrationRejection.AccountLocked, user, null, "Too many authentication attempts. Try again later or reset password.");
            }

            return (false, ContractorRegistrationRejection.InvalidCredentials, user, null, "Invalid email address or password.");
        }

        user.FailedLoginAttempts = 0;
        var prior = await workspace.FindLatestUnconsumedChallengeAsync(user.Id, MfaChallengeRules.Purpose, cancellationToken);
        if (prior is not null)
        {
            prior.ConsumedAt = now;
        }

        var otpCode = GenerateOtpCode();
        var challenge = new AuthChallenge
        {
            Id = "mfa_" + Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Purpose = MfaChallengeRules.Purpose,
            SecretHash = SecretDigest.Sha256Hex(otpCode),
            AttemptCount = 0,
            ExpiresAt = now.AddMinutes(5),
            CreatedAt = now
        };

        await workspace.AddChallengeAsync(challenge, cancellationToken);
        await RecordAdminSecurityAuditAsync("AuthChallenge", challenge.Id, "AdminMfaChallengeIssued", user.Id, $"Issued Platform Admin MFA challenge {challenge.Id}.", "mfa_required", now, cancellationToken);
        await otpSink.DeliverChallengeAsync(user.Email, user.FullName, otpCode, OtpNotificationKind.AdminLoginMfa, challenge.ExpiresAt, cancellationToken);
        return (true, ContractorRegistrationRejection.None, user, challenge, null);
    }

    public async Task<(bool Success, ContractorRegistrationRejection Rejection, User? User, AuthChallenge? Challenge, string? ErrorMessage)> ResendAdminMfaAsync(
        string rawChallengeId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var challengeId = (rawChallengeId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(challengeId))
        {
            return (false, ContractorRegistrationRejection.InvalidOtp, null, null, "MFA challenge ID is required.");
        }

        var existing = await workspace.FindChallengeByIdAsync(challengeId, cancellationToken);
        if (existing is null || existing.UserId is null || !string.Equals(existing.Purpose, MfaChallengeRules.Purpose, StringComparison.Ordinal))
        {
            return (false, ContractorRegistrationRejection.InvalidOtp, null, null, "MFA challenge was not found.");
        }

        if (existing.AttemptCount >= MaxOtpAttempts)
        {
            await RecordAdminSecurityAuditAsync("AuthChallenge", existing.Id, "AdminMfaResendRejected", existing.UserId, $"Rejected MFA resend for throttled challenge {existing.Id}.", "throttled", now, cancellationToken);
            return (false, ContractorRegistrationRejection.TooManyOtpAttempts, null, null, "Too many invalid MFA attempts. Sign in again.");
        }

        if (existing.ConsumedAt is not null)
        {
            await RecordAdminSecurityAuditAsync("AuthChallenge", existing.Id, "AdminMfaResendRejected", existing.UserId, $"Rejected MFA resend for consumed challenge {existing.Id}.", "replay", now, cancellationToken);
            return (false, ContractorRegistrationRejection.InvalidOtp, null, null, "MFA challenge was already used or superseded. Sign in again.");
        }

        var user = await workspace.FindUserByIdAsync(existing.UserId, cancellationToken);
        if (user is null
            || !string.Equals(user.AccountCategory, AccountCategories.PlatformAdmin, StringComparison.Ordinal)
            || user.AccountState != AccountStates.Active)
        {
            return (false, ContractorRegistrationRejection.AccountSuspendedOrInactive, null, null, "Administrator account is not active.");
        }

        existing.ConsumedAt = now;
        var otpCode = GenerateOtpCode();
        var fresh = new AuthChallenge
        {
            Id = "mfa_" + Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Purpose = MfaChallengeRules.Purpose,
            SecretHash = SecretDigest.Sha256Hex(otpCode),
            AttemptCount = 0,
            ExpiresAt = now.AddMinutes(5),
            CreatedAt = now
        };

        await workspace.AddChallengeAsync(fresh, cancellationToken);
        await RecordAdminSecurityAuditAsync("AuthChallenge", fresh.Id, "AdminMfaChallengeResent", user.Id, $"Resent Platform Admin MFA challenge {fresh.Id} superseding {existing.Id}.", "mfa_resent", now, cancellationToken);
        await otpSink.DeliverChallengeAsync(user.Email, user.FullName, otpCode, OtpNotificationKind.AdminLoginMfa, fresh.ExpiresAt, cancellationToken);
        return (true, ContractorRegistrationRejection.None, user, fresh, null);
    }

    public async Task<ContractorRegistrationOperationResult> VerifyAdminMfaAsync(
        string rawChallengeId,
        string rawCode,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var challengeId = (rawChallengeId ?? string.Empty).Trim();
        var code = (rawCode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(challengeId) || code.Length != 6 || !code.All(char.IsDigit))
        {
            return Reject(ContractorRegistrationRejection.InvalidOtp, "Provide a valid challenge ID and 6-digit MFA code.");
        }

        var challenge = await workspace.FindChallengeByIdAsync(challengeId, cancellationToken);
        if (challenge is null || string.IsNullOrWhiteSpace(challenge.UserId))
        {
            return Reject(ContractorRegistrationRejection.InvalidOtp, "MFA challenge is invalid or missing.");
        }

        var user = await workspace.FindUserByIdAsync(challenge.UserId, cancellationToken);
        if (user is null
            || !string.Equals(user.AccountCategory, AccountCategories.PlatformAdmin, StringComparison.Ordinal)
            || user.AccountState != AccountStates.Active)
        {
            return Reject(ContractorRegistrationRejection.AccountSuspendedOrInactive, "Administrator account is not active.");
        }

        var decision = MfaChallengeRules.Verify(
            challenge,
            user.Id,
            code,
            MaxOtpAttempts,
            now,
            clientClaimsVerified: false);

        if (!decision.Accepted)
        {
            await RecordAdminSecurityAuditAsync("AuthChallenge", challenge.Id, "AdminMfaRejected", user.Id, $"Rejected Platform Admin MFA verification for challenge {challenge.Id}.", decision.Reason, now, cancellationToken);
            if (decision.Reason == "throttled" || challenge.AttemptCount >= MaxOtpAttempts)
            {
                return Reject(ContractorRegistrationRejection.TooManyOtpAttempts, "Too many invalid MFA attempts. Sign in again.");
            }

            if (decision.Reason == "expired")
            {
                return Reject(ContractorRegistrationRejection.ExpiredOtp, "MFA challenge expired. Request a new code.");
            }

            if (decision.Reason == "replay")
            {
                return Reject(ContractorRegistrationRejection.InvalidOtp, "MFA challenge was already used.");
            }

            return Reject(ContractorRegistrationRejection.InvalidOtp, "Incorrect 6-digit MFA code.");
        }

        user.MfaEnabled = true;
        user.LastLoginAt = now;
        await RecordAdminSecurityAuditAsync("AuthChallenge", challenge.Id, "AdminMfaVerified", user.Id, $"Verified Platform Admin MFA challenge {challenge.Id}.", "mfa_completed", now, cancellationToken);
        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, null);
    }

    public async Task ReleaseAdminMfaChallengeForSessionLimitAsync(
        string rawChallengeId,
        CancellationToken cancellationToken = default)
    {
        var challengeId = (rawChallengeId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(challengeId))
        {
            return;
        }

        var challenge = await workspace.FindChallengeByIdAsync(challengeId, cancellationToken);
        if (challenge is not null && challenge.ConsumedAt is not null)
        {
            challenge.ConsumedAt = null;
            await workspace.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task RecordAdminSecurityAuditAsync(
        string entityType,
        string entityId,
        string actionType,
        string? actorUserId,
        string summary,
        string rationale,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await workspace.AddAuditEventAsync(
            new AuditLogEvent
            {
                Id = "aud_" + Guid.NewGuid().ToString("N"),
                EntityType = entityType,
                EntityId = entityId,
                ActionType = actionType,
                ActorUserId = actorUserId,
                ActorRole = AccountCategories.PlatformAdmin,
                Summary = summary,
                Rationale = rationale,
                OccurredAt = now
            },
            cancellationToken);
        await workspace.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<UserExternalIdentity>> GetLinkedIdentitiesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Array.Empty<UserExternalIdentity>();
        }

        return await workspace.FindLinkedIdentitiesAsync(userId, cancellationToken);
    }

    public async Task<ContractorRegistrationOperationResult> RemoveLinkedIdentityAsync(
        string userId,
        string identityId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var user = await workspace.FindUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return Reject(ContractorRegistrationRejection.InvalidCredentials, "Account not found.");
        }

        var target = await workspace.FindLinkedIdentityByIdAsync(userId, identityId, cancellationToken);
        if (target is null)
        {
            return Reject(ContractorRegistrationRejection.InvalidInput, "Linked identity was not found.");
        }

        var activeLinks = (await workspace.FindLinkedIdentitiesAsync(userId, cancellationToken))
            .Where(l => string.Equals(l.LinkStatus, "Active", StringComparison.Ordinal))
            .ToList();

        var hasPassword = !string.IsNullOrWhiteSpace(user.PasswordHash);
        if (!hasPassword && activeLinks.Count <= 1)
        {
            return Reject(
                ContractorRegistrationRejection.InvalidInput,
                "Cannot unlink your only remaining sign-in method. Set a password first.");
        }

        workspace.RemoveLinkedIdentity(target);
        await workspace.SaveChangesAsync(cancellationToken);
        return new ContractorRegistrationOperationResult(true, ContractorRegistrationRejection.None, user, null);
    }

    public async Task<(User User, Organisation? Organisation, IReadOnlyList<string> ProjectIds)?> UpdateCurrentUserProfileAsync(
        string userId,
        string rawName,
        string? rawPhone,
        string? rawDistrict,
        string? rawPreferredLocale,
        string? rawAvatarUrl = null,
        CancellationToken cancellationToken = default)
    {
        var user = await workspace.FindUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(rawName))
        {
            user.FullName = rawName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(rawPhone))
        {
            user.Phone = rawPhone.Trim();
        }

        if (!string.IsNullOrWhiteSpace(rawDistrict))
        {
            user.Address = rawDistrict.Trim();
        }

        if (!string.IsNullOrWhiteSpace(rawPreferredLocale))
        {
            var locale = rawPreferredLocale.Trim().ToLowerInvariant();
            if (locale is "en" or "si" or "ta")
            {
                user.PreferredLocale = locale;
            }
        }

        if (!string.IsNullOrWhiteSpace(rawAvatarUrl))
        {
            user.AvatarUrl = rawAvatarUrl.Trim();
        }

        await workspace.SaveChangesAsync(cancellationToken);
        var org = string.IsNullOrWhiteSpace(user.OrganisationId)
            ? null
            : await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);
        var projectIds = await workspace.FindAssignedProjectIdsAsync(user.Id, user.OrganisationId, cancellationToken);
        return (user, org, projectIds);
    }

    public static string MaskEmailAddress(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1)
        {
            return email;
        }

        return string.Concat(email.AsSpan(0, 1), "***", email.AsSpan(at));
    }

    public async Task<(bool Success, ContractorRegistrationRejection Rejection, User? PmUser, Organisation? Organisation, IReadOnlyList<StaffInvitation> Invitations, IReadOnlyList<User> StaffUsers, IReadOnlyList<BuildZync.Domain.Modules.Projects.Project> Projects, IReadOnlyList<StaffAssignment> Assignments, string? ErrorMessage)> ListOrganisationStaffAsync(
        string pmUserId,
        CancellationToken cancellationToken = default)
    {
        var pmGate = await ResolveActiveContractorPmAsync(pmUserId, cancellationToken);
        if (!pmGate.Success)
        {
            return (false, pmGate.Rejection, null, null, Array.Empty<StaffInvitation>(), Array.Empty<User>(), Array.Empty<BuildZync.Domain.Modules.Projects.Project>(), Array.Empty<StaffAssignment>(), pmGate.ErrorMessage);
        }

        var org = pmGate.Organisation!;
        var invitations = await workspace.ListStaffInvitationsByOrgAsync(org.Id, cancellationToken);
        var staffUsers = await workspace.ListOrganisationFieldStaffUsersAsync(org.Id, cancellationToken);
        var projects = await workspace.ListOrganisationProjectsAsync(org.Id, cancellationToken);
        var assignments = await workspace.ListStaffAssignmentsByOrgAsync(org.Id, cancellationToken);
        return (true, ContractorRegistrationRejection.None, pmGate.User, org, invitations, staffUsers, projects, assignments, null);
    }

    public async Task<(bool Success, ContractorRegistrationRejection Rejection, StaffInvitation? Invitation, Organisation? Organisation, IReadOnlyList<BuildZync.Domain.Modules.Projects.Project> MatchedProjects, string? ErrorMessage, string? ActivationUrl)> CreateStaffInvitationAsync(
        string pmUserId,
        string rawFullName,
        string rawEmail,
        string? rawPhone,
        string rawRole,
        IReadOnlyList<string>? requestedProjectIds,
        string activationBaseUrl,
        DateTimeOffset now,
        CancellationToken cancellationToken = default,
        string? rawAvatarUrl = null)
    {
        var pmGate = await ResolveActiveContractorPmAsync(pmUserId, cancellationToken);
        if (!pmGate.Success)
        {
            return (false, pmGate.Rejection, null, null, Array.Empty<BuildZync.Domain.Modules.Projects.Project>(), pmGate.ErrorMessage, null);
        }

        var fullName = (rawFullName ?? string.Empty).Trim();
        var email = (rawEmail ?? string.Empty).Trim();
        var normalizedEmail = email.ToLowerInvariant();
        if (fullName.Length < 2)
        {
            return (false, ContractorRegistrationRejection.InvalidInput, null, null, Array.Empty<BuildZync.Domain.Modules.Projects.Project>(), "Supervisor full name is required.", null);
        }

        if (!IsValidEmail(normalizedEmail))
        {
            return (false, ContractorRegistrationRejection.InvalidInput, null, null, Array.Empty<BuildZync.Domain.Modules.Projects.Project>(), "A valid work email address is required.", null);
        }

        var role = string.Equals(rawRole?.Trim(), "SiteEngineer", StringComparison.OrdinalIgnoreCase)
            ? "SiteEngineer"
            : AccountCategories.SiteSupervisor;

        var org = pmGate.Organisation!;
        var existingUser = await workspace.FindUserByEmailAsync(normalizedEmail, cancellationToken);
        if (existingUser is not null)
        {
            if (string.Equals(existingUser.AccountState, AccountStates.Suspended, StringComparison.Ordinal))
            {
                return (
                    false,
                    ContractorRegistrationRejection.AccountSuspendedOrInactive,
                    null,
                    null,
                    Array.Empty<BuildZync.Domain.Modules.Projects.Project>(),
                    "This account is suspended by Platform Administration and cannot be re-invited.",
                    null);
            }

            var isRevokedSupervisor =
                string.Equals(existingUser.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal)
                && (string.Equals(existingUser.AccountState, AccountStates.Deactivated, StringComparison.Ordinal)
                    || string.Equals(existingUser.AccountState, AccountStates.Pending, StringComparison.Ordinal));
            if (!isRevokedSupervisor)
            {
                var msg = string.Equals(existingUser.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal)
                    ? string.Equals(existingUser.OrganisationId, org.Id, StringComparison.Ordinal)
                        ? "This supervisor is already active in your organisation. Assign them directly to the project."
                        : "This supervisor is currently active with another contracting firm. They can accept a new firm invite once released."
                    : "An active account with this email already exists in BuildZync.";
                return (
                    false,
                    ContractorRegistrationRejection.DuplicateEmail,
                    null,
                    null,
                    Array.Empty<BuildZync.Domain.Modules.Projects.Project>(),
                    msg,
                    null);
            }
        }

        var orgInvitations = await workspace.ListStaffInvitationsByOrgAsync(org.Id, cancellationToken);
        var matchingPendingInvitations = orgInvitations
            .Where(i => string.Equals(i.Email.Trim(), normalizedEmail, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(i.Status, "Pending", StringComparison.OrdinalIgnoreCase)
                        && i.RevokedAt is null)
            .ToList();
        if (matchingPendingInvitations.Any(i => i.ExpiresAt > now))
        {
            return (
                false,
                ContractorRegistrationRejection.DuplicateEmail,
                null,
                null,
                Array.Empty<BuildZync.Domain.Modules.Projects.Project>(),
                "A pending invitation already exists for this work email. Use Resend Invitation if needed.",
                null);
        }

        foreach (var stalePending in matchingPendingInvitations)
        {
            stalePending.Status = "Expired";
        }

        var orgProjects = await workspace.ListOrganisationProjectsAsync(org.Id, cancellationToken);
        var projectSet = requestedProjectIds is { Count: > 0 }
            ? new HashSet<string>(requestedProjectIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var matchedProjects = orgProjects.Where(p => projectSet.Contains(p.Id)).ToList();
        var persistedProjectIds = matchedProjects.Count > 0
            ? matchedProjects.Select(p => p.Id)
            : projectSet;

        var rawToken = GenerateInvitationToken();
        var invitation = new StaffInvitation
        {
            Id = "sinv_" + Guid.NewGuid().ToString("N"),
            OrgId = org.Id,
            InvitedByUserId = pmGate.User!.Id,
            Email = normalizedEmail,
            Phone = string.IsNullOrWhiteSpace(rawPhone) ? string.Empty : rawPhone.Trim(),
            Role = role,
            FullName = fullName,
            Status = "Pending",
            ExpiresAt = now.AddDays(7),
            CreatedAt = now,
            InviteTokenHash = SecretDigest.Sha256Hex(rawToken),
            AvatarUrl = string.IsNullOrWhiteSpace(rawAvatarUrl) ? null : rawAvatarUrl.Trim(),
            AssignedProjectIdsJson = StaffInvitation.SerializeAssignedProjectIds(persistedProjectIds)
        };

        await workspace.AddStaffInvitationAsync(invitation, cancellationToken);
        await workspace.SaveChangesAsync(cancellationToken);

        var activationUrl = BuildActivationUrl(activationBaseUrl, rawToken);
        await otpSink.DeliverStaffInvitationAsync(
            invitation.Email,
            invitation.FullName,
            org.LegalName,
            invitation.Role,
            activationUrl,
            invitation.ExpiresAt,
            cancellationToken);

        return (true, ContractorRegistrationRejection.None, invitation, org, matchedProjects, null, activationUrl);
    }

    public async Task<(bool Success, ContractorRegistrationRejection Rejection, StaffInvitation? Invitation, Organisation? Organisation, string? ErrorMessage, string? ActivationUrl)> ResendStaffInvitationAsync(
        string pmUserId,
        string rawInvitationId,
        string activationBaseUrl,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var pmGate = await ResolveActiveContractorPmAsync(pmUserId, cancellationToken);
        if (!pmGate.Success)
        {
            return (false, pmGate.Rejection, null, null, pmGate.ErrorMessage, null);
        }

        var invitationId = (rawInvitationId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(invitationId))
        {
            return (false, ContractorRegistrationRejection.InvalidInput, null, null, "Invitation identifier is required.", null);
        }

        var org = pmGate.Organisation!;
        var invitation = await workspace.FindStaffInvitationByIdAsync(invitationId, org.Id, cancellationToken);
        if (invitation is null)
        {
            return (false, ContractorRegistrationRejection.InvalidInput, null, null, "Staff invitation was not found for your organisation.", null);
        }

        if (string.Equals(invitation.Status, "Accepted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(invitation.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
        {
            return (false, ContractorRegistrationRejection.InvalidInput, null, null, $"Invitation is already {invitation.Status} and cannot be resent.", null);
        }

        var rawToken = GenerateInvitationToken();
        invitation.InviteTokenHash = SecretDigest.Sha256Hex(rawToken);
        invitation.Status = "Pending";
        invitation.ExpiresAt = now.AddDays(7);
        await workspace.SaveChangesAsync(cancellationToken);

        var activationUrl = BuildActivationUrl(activationBaseUrl, rawToken);
        await otpSink.DeliverStaffInvitationAsync(
            invitation.Email,
            invitation.FullName,
            org.LegalName,
            invitation.Role,
            activationUrl,
            invitation.ExpiresAt,
            cancellationToken);

        return (true, ContractorRegistrationRejection.None, invitation, org, null, activationUrl);
    }

    public async Task<(bool Success, ContractorRegistrationRejection Rejection, string? ErrorMessage)> RevokeStaffAccessAsync(
        string pmUserId,
        string rawTargetId,
        string rawReason,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var pmGate = await ResolveActiveContractorPmAsync(pmUserId, cancellationToken);
        if (!pmGate.Success)
        {
            return (false, pmGate.Rejection, pmGate.ErrorMessage);
        }

        var targetId = (rawTargetId ?? string.Empty).Trim();
        var reason = (rawReason ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return (false, ContractorRegistrationRejection.InvalidInput, "Supervisor or invitation identifier is required.");
        }

        if (reason.Length < 5)
        {
            return (false, ContractorRegistrationRejection.InvalidInput, "A clear audit reason (minimum 5 characters) is required.");
        }

        var org = pmGate.Organisation!;
        var assignments = await workspace.ListStaffAssignmentsByOrgAsync(org.Id, cancellationToken);
        var invitation = await workspace.FindStaffInvitationByIdAsync(targetId, org.Id, cancellationToken);
        if (invitation is not null)
        {
            invitation.Status = "Revoked";
            invitation.RevokedAt = now;
            if (!string.IsNullOrWhiteSpace(invitation.AcceptedUserId))
            {
                await DeactivateSupervisorUserAndAssignmentsAsync(invitation.AcceptedUserId, org.Id, assignments, now, cancellationToken);
            }

            await workspace.SaveChangesAsync(cancellationToken);
            return (true, ContractorRegistrationRejection.None, null);
        }

        var staffUsers = await workspace.ListOrganisationFieldStaffUsersAsync(org.Id, cancellationToken);
        var targetUser = staffUsers.FirstOrDefault(u => string.Equals(u.Id, targetId, StringComparison.Ordinal));
        if (targetUser is not null)
        {
            await DeactivateSupervisorUserAndAssignmentsAsync(targetUser.Id, org.Id, assignments, now, cancellationToken);
            var orgInvitations = await workspace.ListStaffInvitationsByOrgAsync(org.Id, cancellationToken);
            foreach (var linked in orgInvitations.Where(i =>
                         string.Equals(i.AcceptedUserId, targetUser.Id, StringComparison.Ordinal)
                         || string.Equals(i.Email, targetUser.Email, StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.Equals(linked.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
                {
                    linked.Status = "Revoked";
                    linked.RevokedAt = now;
                }
            }

            await workspace.SaveChangesAsync(cancellationToken);
            return (true, ContractorRegistrationRejection.None, null);
        }

        return (false, ContractorRegistrationRejection.InvalidInput, "Target site supervisor or invitation was not found.");
    }

    private async Task DeactivateSupervisorUserAndAssignmentsAsync(
        string userId,
        string orgId,
        IReadOnlyList<StaffAssignment> orgAssignments,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        foreach (var assignment in orgAssignments.Where(a =>
                     string.Equals(a.UserId, userId, StringComparison.Ordinal)
                     && string.Equals(a.OrgId, orgId, StringComparison.Ordinal)
                     && a.IsActive))
        {
            assignment.IsActive = false;
            assignment.RevokedAt = now;
        }

        var user = await workspace.FindUserByIdAsync(userId, cancellationToken);
        if (user is not null && string.Equals(user.OrganisationId, orgId, StringComparison.Ordinal))
        {
            user.AccountState = AccountStates.Deactivated;
            user.TokenVersion++;
            await workspace.RevokeActiveSessionsAsync(user.Id, now, cancellationToken);
        }
    }

    private async Task<(bool Success, ContractorRegistrationRejection Rejection, User? User, Organisation? Organisation, string? ErrorMessage)> ResolveActiveContractorPmAsync(
        string pmUserId,
        CancellationToken cancellationToken)
    {
        var user = await workspace.FindUserByIdAsync(pmUserId, cancellationToken);
        if (user is null || user.AccountState != AccountStates.Active)
        {
            return (false, ContractorRegistrationRejection.AccountSuspendedOrInactive, null, null, "Active user account could not be resolved.");
        }

        if (!string.Equals(user.AccountCategory, AccountCategories.ContractorPm, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(user.OrganisationId))
        {
            return (false, ContractorRegistrationRejection.AccountSuspendedOrInactive, null, null, "Only an active Contractor PM can manage site supervisor invitations.");
        }

        var org = await workspace.FindOrganisationByIdAsync(user.OrganisationId, cancellationToken);
        if (org is null)
        {
            return (false, ContractorRegistrationRejection.AccountSuspendedOrInactive, null, null, "Contractor organisation could not be resolved.");
        }

        return (true, ContractorRegistrationRejection.None, user, org, null);
    }

    private static string BuildActivationUrl(string activationBaseUrl, string rawToken)
    {
        var baseUri = string.IsNullOrWhiteSpace(activationBaseUrl)
            ? "http://localhost:4200"
            : activationBaseUrl.Trim().TrimEnd('/');
        return $"{baseUri}/staff-invite/{Uri.EscapeDataString(rawToken)}";
    }

    private static string GenerateInvitationToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string GenerateOtpCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 180)
        {
            return false;
        }

        try
        {
            var addr = new MailAddress(email);
            return string.Equals(addr.Address, email, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static ContractorRegistrationOperationResult Reject(ContractorRegistrationRejection rejection, string message) =>
        new(false, rejection, ErrorMessage: message);
}

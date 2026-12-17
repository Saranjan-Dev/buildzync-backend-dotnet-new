using BuildZync.Domain.Modules.Identity;

namespace BuildZync.Application.Identity.Sessions;

public sealed record SessionFamilyLimits(TimeSpan IdleLifetime, TimeSpan AbsoluteLifetime, int MaximumActiveFamilies);

/// <summary>Approved M1-02 family limits. Admin creation still requires server MFA evidence.</summary>
public static class SessionFamilyPolicy
{
    public static SessionFamilyLimits For(string accountCategory) => accountCategory switch
    {
        AccountCategories.PlatformAdmin => new(TimeSpan.FromHours(8), TimeSpan.FromHours(24), 5),
        AccountCategories.ProjectOwner or AccountCategories.ContractorPm or AccountCategories.SiteSupervisor =>
            new(TimeSpan.FromDays(7), TimeSpan.FromDays(30), int.MaxValue),
        _ => throw new InvalidOperationException("The account category is not eligible for a session family.")
    };

    public static DateTimeOffset AbsoluteExpiry(string accountCategory, DateTimeOffset createdAt) =>
        createdAt + For(accountCategory).AbsoluteLifetime;

    public static DateTimeOffset IdleExpiry(string accountCategory, DateTimeOffset now, DateTimeOffset familyExpiry)
    {
        var idle = now + For(accountCategory).IdleLifetime;
        return idle < familyExpiry ? idle : familyExpiry;
    }

    public static bool CanAddFamily(string accountCategory, int activeFamilyCount) =>
        activeFamilyCount >= 0 && activeFamilyCount < For(accountCategory).MaximumActiveFamilies;
}

public interface ISessionFamilyWorkspace
{
    /// <summary>
    /// Serializes admission by locking the canonical User row, rechecks status and family
    /// limit, then persists the server-derived absolute expiry and token-version snapshot.
    /// </summary>
    Task<bool> TryCreateFamilyAsync(AuthSession newFamily, CancellationToken cancellationToken = default);

    /// <summary>
    /// Overload supporting explicit user-confirmed replacement of the oldest active session family
    /// when the account has reached its concurrent session family limit.
    /// </summary>
    Task<bool> TryCreateFamilyAsync(
        AuthSession newFamily,
        bool replaceOldestSession,
        CancellationToken cancellationToken = default) =>
        TryCreateFamilyAsync(newFamily, cancellationToken);
}

public interface ISessionIssuanceGate
{
    bool IsIssuanceApproved { get; }
}

public sealed class ProductionSessionIssuanceGate : ISessionIssuanceGate
{
    public bool IsIssuanceApproved => SessionProductionGate.IssuanceApproved;
}

public enum SessionCreationRejection
{
    None,
    InvalidRequest,
    UserNotFound,
    AccountNotActive,
    IneligibleCategory,
    MfaAssuranceRequired,
    MfaAssuranceExpired,
    ActiveFamilyLimitReached,
    PersistenceFailed
}

public sealed record TrustedSessionCreationCommand(
    string UserId,
    string ClientPlatform,
    DateTimeOffset Now,
    DateTimeOffset? ServerVerifiedMfaAt = null,
    string? ClientLabel = null,
    bool ReplaceOldestSession = false);

public sealed record TrustedSessionCreationResult(
    bool Success,
    SessionCreationRejection Rejection,
    string? FamilyId,
    string? SessionId,
    string? RawRefreshToken,
    string? AccessToken,
    DateTimeOffset? IdleExpiresAt,
    DateTimeOffset? FamilyExpiresAt,
    string? Reason);

public interface ITrustedSessionCreationService
{
    Task<TrustedSessionCreationResult> CreateSessionAsync(
        TrustedSessionCreationCommand command,
        CancellationToken cancellationToken = default);
}

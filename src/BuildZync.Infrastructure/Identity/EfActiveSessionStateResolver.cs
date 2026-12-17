using System.Collections.Concurrent;
using BuildZync.Application.Identity.Sessions;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BuildZync.Infrastructure.Identity;

public sealed class EfActiveSessionStateResolver(BuildZyncDbContext dbContext) : IActiveSessionStateResolver
{
    private static readonly TimeSpan PositiveCacheDuration = TimeSpan.FromSeconds(45);
    private static readonly ConcurrentDictionary<(string UserId, string FamilyId), (ActiveSessionState State, DateTimeOffset CachedUntilUtc)> SharedCache = new();
    private readonly Dictionary<(string UserId, string FamilyId), ActiveSessionState?> _requestCache = new();

    public static void InvalidateFamily(string userId, string familyId)
    {
        SharedCache.TryRemove((userId, familyId), out _);
    }

    public async ValueTask<ActiveSessionState?> ResolveAsync(
        string canonicalUserId,
        string sessionFamilyId,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = (canonicalUserId, sessionFamilyId);
        if (_requestCache.TryGetValue(cacheKey, out var cachedState))
        {
            return cachedState;
        }

        var now = DateTimeOffset.UtcNow;
        if (SharedCache.TryGetValue(cacheKey, out var sharedEntry) && sharedEntry.CachedUntilUtc > now)
        {
            _requestCache[cacheKey] = sharedEntry.State;
            return sharedEntry.State;
        }

        var user = await dbContext.Users
            .AsNoTracking()
            .Where(candidate => candidate.Id == canonicalUserId && candidate.AccountState == AccountStates.Active)
            .Select(candidate => new { candidate.Id, candidate.AccountCategory, candidate.MfaEnabled, candidate.TokenVersion })
            .SingleOrDefaultAsync(cancellationToken);

        if (user is null)
        {
            SharedCache.TryRemove(cacheKey, out _);
            _requestCache[cacheKey] = null;
            return null;
        }

        var adminMaxLifetime = SessionFamilyPolicy.For(AccountCategories.PlatformAdmin).AbsoluteLifetime;
        DateTimeOffset? familyStartedAt = null;
        if (user.AccountCategory == AccountCategories.PlatformAdmin)
        {
            familyStartedAt = await dbContext.Set<AuthSession>()
                .AsNoTracking()
                .Where(session => session.UserId == user.Id && session.FamilyId == sessionFamilyId)
                .Select(session => (DateTimeOffset?)session.CreatedAt)
                .MinAsync(cancellationToken);
            if (familyStartedAt is null)
            {
                SharedCache.TryRemove(cacheKey, out _);
                _requestCache[cacheKey] = null;
                return null;
            }
        }

        var familyIsActive = await dbContext.Set<AuthSession>()
            .AsNoTracking()
            .AnyAsync(session =>
                session.UserId == user.Id
                && session.FamilyId == sessionFamilyId
                && session.RevokedAt == null
                && session.UserTokenVersion == user.TokenVersion
                && session.ExpiresAt > now
                && session.FamilyExpiresAt > now
                && (user.AccountCategory != AccountCategories.PlatformAdmin
                    || (user.MfaEnabled
                        && session.MfaVerifiedAt != null
                        && session.MfaVerifiedAt <= familyStartedAt!.Value
                        && familyStartedAt.Value - session.MfaVerifiedAt <= TimeSpan.FromMinutes(5)
                        && session.CreatedAt - session.MfaVerifiedAt <= adminMaxLifetime)),
                cancellationToken);

        var resolved = familyIsActive ? new ActiveSessionState(user.AccountCategory) : null;
        if (resolved is not null)
        {
            SharedCache[cacheKey] = (resolved, now.Add(PositiveCacheDuration));
        }
        else
        {
            SharedCache.TryRemove(cacheKey, out _);
        }

        _requestCache[cacheKey] = resolved;
        return resolved;
    }
}

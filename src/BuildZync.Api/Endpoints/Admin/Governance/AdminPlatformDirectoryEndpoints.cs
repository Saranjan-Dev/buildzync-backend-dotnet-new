using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildZync.Application.Abstractions;
using BuildZync.Domain.Common;
using BuildZync.Domain.Modules.AdminGovernance;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Projects;
using BuildZync.Domain.Modules.ReferenceData;
using BuildZync.Domain.Modules.Tender.PrivateInvitation;
using BuildZync.Infrastructure.Persistence;
using BuildZync.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;

namespace BuildZync.Api.Endpoints.AdminGovernance;

public sealed record AdminRestrictUserInput(
    string? Action,
    string? PolicyRef,
    string Reason,
    int ExpectedRowVersion);

public sealed record AdminTemplatePatchInput(
    string? Name,
    string? Channel,
    string? Subject,
    string? Body,
    string? TemplateKey = null,
    int? ExpectedVersion = null,
    string? Status = null);

public sealed record AdminPolicyCreateInput(
    string Title,
    string? Category = null,
    string? TargetPortal = null,
    string? MarkdownContent = null,
    string? Version = null,
    string? Id = null,
    string? DocType = null,
    string? VersionLabel = null,
    string? Language = null,
    string? ContentMarkdown = null,
    string? Status = null,
    int? ExpectedRevision = null);

public sealed record AdminCategoryCreateInput(
    string Code,
    string NameEn,
    string? NameTa,
    string? NameSi,
    string? IconName);

public sealed record AdminProfileUpdateInput(
    string FullName,
    string? Phone,
    string? Department = null,
    string? AvatarAssetId = null,
    string? AvatarUrl = null);

public sealed record AdminAnnouncementCreateFlexibleInput(
    string? Title = null,
    string? Body = null,
    string? Audience = null,
    string? MessageBody = null,
    string? TargetAudience = null,
    string? ScheduledForUtc = null,
    string? CreatedByAdmin = null);

public sealed record AdminLandingVisibilityInput(bool Featured);

public sealed record AdminProjectHoldInput(string Reason, int? ExpectedRowVersion = null);

/// <summary>
/// PostgreSQL-backed Platform Admin directory, dashboard, project registry, announcements,
/// notification inbox, templates, policies, categories, and profile governance endpoints.
/// </summary>
public static class AdminPlatformDirectoryEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapAdminPlatformDirectoryEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var admin = app.MapGroup("")
            .WithTags("Admin - Governance")
            .RequireCors("BuildZyncSessionBrowser");

        admin.MapGet("/v1/admin/notifications", ListAdminNotifications);
        admin.MapPost("/v1/admin/notifications/{notificationId}/read", MarkAdminNotificationRead);
        admin.MapPost("/v1/admin/notifications/read-all", MarkAllAdminNotificationsRead);
        admin.MapPost("/v1/admin/announcements/deliveries/{deliveryId}/retry", RetryAnnouncementDeliveryById);

        admin.MapGet("/v1/admin/notification-templates", ListNotificationTemplates);
        admin.MapPost("/v1/admin/notification-templates", CreateNotificationTemplate);
        admin.MapPatch("/v1/admin/notification-templates/{templateId}", UpdateNotificationTemplate);
        admin.MapPost("/v1/admin/notification-templates/{templateId}/publish", PublishNotificationTemplate);

        admin.MapGet("/v1/admin/policies", ListPolicies);
        admin.MapPost("/v1/admin/policies", SavePolicy);

        admin.MapGet("/v1/admin/categories", ListServiceCategories);
        admin.MapPost("/v1/admin/categories", CreateServiceCategory);
        admin.MapPost("/v1/admin/categories/{categoryId}/toggle", ToggleServiceCategoryStatus);

        admin.MapGet("/v1/admin/profile", GetAdminProfile);
        admin.MapPatch("/v1/admin/profile", UpdateAdminProfile);
        admin.MapPost("/v1/admin/organisations/{organisationId}/landing-visibility", SetOrganisationLandingVisibility);
        admin.MapPost("/v1/admin/projects/{projectId}/hold", HoldAdminProject);
        admin.MapPost("/v1/admin/projects/{projectId}/resume", ResumeAdminProject);

        return app;
    }

    internal static async Task<IResult> PublishPostgresAnnouncementAsync(
        string announcementId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var row = await db.Set<BuildZync.Domain.Modules.Administration.PlatformAnnouncement>().FirstOrDefaultAsync(a => a.Id == announcementId, ct);
        if (row is null) return Results.NotFound();

        var now = DateTimeOffset.UtcNow;
        row.IsActive = true;
        row.ValidFrom = now;

        var adminUser = await ResolveActingAdminUserAsync(httpContext, db, ct);
        var recipientUserId = adminUser?.Id ?? row.CreatedByAdminId;
        var audienceLabel = MapTargetAudienceLabel(row.TargetRoles);
        var notifId = "ntf_ann_" + Guid.NewGuid().ToString("N")[..14];

        db.Set<Notification>().Add(new Notification
        {
            Id = notifId,
            RecipientUserId = recipientUserId,
            Category = "AnnouncementDelivery",
            Title = row.Title.Length > 180 ? row.Title[..180] : row.Title,
            Body = $"Announcement dispatch queued for {audienceLabel}.",
            DeepLinkRoute = "/admin/notifications",
            IsRead = true,
            ReadAt = now,
            CreatedAt = now,
            SourceEntityType = "PlatformAnnouncement",
            SourceEntityId = row.Id
        });

        db.Set<NotificationDeliveryAttempt>().Add(new NotificationDeliveryAttempt
        {
            Id = "nda_" + Guid.NewGuid().ToString("N")[..14],
            NotificationId = notifId,
            Channel = "Email",
            AttemptNo = 1,
            Status = "Delivered",
            AttemptedAt = now
        });

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "PlatformAnnouncement",
            EntityId = row.Id,
            ActionType = "PublishAnnouncement",
            ActorUserId = adminUser?.Id ?? row.CreatedByAdminId,
            ActorRole = "PlatformAdmin",
            Summary = $"Published announcement '{row.Title}' to {audienceLabel}.",
            OccurredAt = now,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);

        var (bodyText, versionNo) = UnwrapAnnouncementBody(row.Message);
        return Results.Ok(new
        {
            id = row.Id,
            title = row.Title,
            messageBody = bodyText,
            targetAudience = audienceLabel,
            status = "Published",
            createdByAdmin = adminUser?.FullName ?? "Platform Admin",
            createdAtUtc = row.CreatedAt.ToString("O"),
            publishedAtUtc = now.ToString("O"),
            recipientGroupCount = await ComputeAudienceRecipientCountAsync(db, audienceLabel, ct),
            version = versionNo
        });
    }

    internal static async Task<IResult> GetDirectoryUserDetail(
        string userId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Results.NotFound();

        var orgs = await db.Organisations.AsNoTracking().ToDictionaryAsync(o => o.Id, ct);
        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var sessionsCount = await db.Set<AuthSession>().AsNoTracking()
            .CountAsync(s => s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > DateTimeOffset.UtcNow, ct);

        Organisation? org = user.OrganisationId is not null && orgs.TryGetValue(user.OrganisationId, out var o) ? o : null;
        var orgMembers = org is null
            ? []
            : await db.Users.AsNoTracking().Where(u => u.OrganisationId == org.Id).ToListAsync(ct);

        var restrictions = await db.Set<AccountRestrictionRecord>().AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        var adminIds = restrictions
            .Select(r => r.AdminUserId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct()
            .ToList();
        var adminNames = adminIds.Count == 0
            ? new Dictionary<string, string>()
            : await db.Users.AsNoTracking()
                .Where(u => adminIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        return Results.Ok(new
        {
            user = MapUserDto(user, orgs, projects, new Dictionary<string, int> { [userId] = sessionsCount }),
            organisation = org is null ? null : new
            {
                orgId = org.Id,
                companyName = org.TradingName,
                businessRegNo = org.BusinessRegNo,
                cidaGrade = org.CidaGrade,
                district = org.LocationSummary,
                verificationState = org.VerificationState,
                featuredOnLanding = org.FeaturedOnLanding,
                memberCount = orgMembers.Count
            },
            relatedOrganisationUsers = orgMembers.Where(m => m.Id != userId).Select(m => new
            {
                userId = m.Id,
                displayName = m.FullName,
                category = MapUserCategoryLabel(m.AccountCategory),
                accountState = m.AccountState
            }).ToArray(),
            restrictionHistory = restrictions.Select(r =>
            {
                var (policyRef, cleanReason) = ParseRestrictionRationale(r.Rationale);
                var actingAdminName = adminNames.TryGetValue(r.AdminUserId, out var name)
                    ? name
                    : "Platform Admin";
                return new
                {
                    id = r.Id,
                    targetUserId = r.UserId,
                    action = r.Action == "Reactivate" ? "Reactivate" : "Restrict",
                    previousState = r.PreviousState,
                    newState = r.NewState,
                    policyRef,
                    reason = cleanReason,
                    actingAdminName,
                    timestampUtc = r.CreatedAt.ToString("O")
                };
            }).ToArray()
        });
    }

    internal static async Task<IResult> RestrictDirectoryUser(
        string userId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        return await MutateUserRestrictionAsync(userId, AccountStates.Suspended, "Restrict", httpContext, actorFactory, db, ct);
    }

    internal static async Task<IResult> ReactivateDirectoryUserById(
        string userId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        return await MutateUserRestrictionAsync(userId, AccountStates.Active, "Reactivate", httpContext, actorFactory, db, ct);
    }

    private static async Task<IResult> MutateUserRestrictionAsync(
        string userId,
        string newState,
        string actionName,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var body = await httpContext.Request.ReadFromJsonAsync<AdminRestrictUserInput>(ct);
        if (body is null || string.IsNullOrWhiteSpace(body.Reason))
        {
            return Results.BadRequest(new { title = "Reason required", status = 400, detail = "Provide rationale for user restriction change." });
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Results.NotFound();

        var adminSub = httpContext.User.FindFirst("sub")?.Value;
        if (!string.IsNullOrWhiteSpace(adminSub) && string.Equals(user.Id, adminSub, StringComparison.Ordinal))
        {
            return Results.Conflict(new
            {
                title = "Self-restriction denied",
                status = 409,
                code = "ADM_SELF_RESTRICTION_DENIED",
                errorCode = "ADM_SELF_RESTRICTION_DENIED",
                detail = "Platform Admin accounts cannot restrict themselves."
            });
        }

        if (user.AccountCategory == AccountCategories.PlatformAdmin)
        {
            return Results.Json(new
            {
                title = "Forbidden",
                status = 403,
                errorCode = "ADMIN_RESTRICTION_FORBIDDEN",
                detail = "Platform Admin accounts cannot be restricted via directory."
            }, statusCode: 403);
        }

        if (string.Equals(user.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal)
            || string.Equals(user.AccountCategory, "SiteEngineer", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(new
            {
                title = "Managed by Contractor Organisation",
                status = 403,
                code = "ADM_TENANT_STAFF_RESTRICTED_TO_CONTRACTOR",
                errorCode = "ADM_TENANT_STAFF_RESTRICTED_TO_CONTRACTOR",
                detail = "Site Supervisor accounts are managed exclusively by their Contractor Organisation (ContractorPM). Platform Admin has read-only oversight; suspend the Contractor Organisation instead if platform-level enforcement is required."
            }, statusCode: 403);
        }

        var currentRowVersion = Math.Max(1, user.TokenVersion);
        var ifMatchRaw = httpContext.Request.Headers.IfMatch.FirstOrDefault()?.Trim().Trim('"');
        var expectedVersion = int.TryParse(ifMatchRaw, out var headerVersion)
            ? headerVersion
            : body.ExpectedRowVersion;
        if (expectedVersion > 0 && expectedVersion != currentRowVersion)
        {
            return Results.Conflict(new
            {
                title = "Stale row version",
                status = 409,
                code = "ADM_STALE_VERSION",
                errorCode = "STALE_ROW_VERSION",
                expected = currentRowVersion,
                detail = $"User record changed concurrently (expected rowVersion {currentRowVersion})."
            });
        }

        var prevState = user.AccountState;
        user.AccountState = newState;
        user.TokenVersion += 1;

        var now = DateTimeOffset.UtcNow;
        if (string.Equals(newState, AccountStates.Suspended, StringComparison.Ordinal))
        {
            var activeSessions = await db.Set<AuthSession>()
                .Where(s => s.UserId == user.Id && s.RevokedAt == null)
                .ToListAsync(ct);
            foreach (var session in activeSessions)
            {
                session.RevokedAt = now;
            }
        }

        var resolvedAdmin = !string.IsNullOrWhiteSpace(adminSub) && await db.Users.AnyAsync(u => u.Id == adminSub, ct)
            ? adminSub
            : await db.Users.Where(u => u.AccountCategory == AccountCategories.PlatformAdmin).Select(u => u.Id).FirstAsync(ct);

        db.Set<AccountRestrictionRecord>().Add(new AccountRestrictionRecord
        {
            Id = "rst_" + Guid.NewGuid().ToString("N")[..16],
            UserId = user.Id,
            Action = actionName,
            PreviousState = prevState,
            NewState = newState,
            Rationale = FormatRestrictionRationale(body.PolicyRef, body.Reason),
            AdminUserId = resolvedAdmin,
            EffectiveFrom = now,
            CreatedAt = now
        });

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "UserAccount",
            EntityId = user.Id,
            ActionType = actionName == "Restrict" ? "SuspendAccount" : "ReactivateAccount",
            ActorUserId = resolvedAdmin,
            ActorRole = "PlatformAdmin",
            Summary = $"{actionName}ed user {user.FullName} ({prevState} -> {newState}).",
            Rationale = body.Reason.Trim(),
            OccurredAt = now,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);
        return await GetDirectoryUserDetail(userId, httpContext, actorFactory, db, ct);
    }

    internal static async Task<IResult> GetAdminProjectDetail(
        string projectId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var cleanup = httpContext.RequestServices.GetService<ExpiredTenderCleanupService>();
        if (cleanup is not null)
        {
            await cleanup.PurgeExpiredTendersAsync(cancellationToken: ct);
        }

        var pr = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (pr is null) return Results.NotFound();

        var org = pr.AwardedContractorOrgId is null
            ? null
            : await db.Organisations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == pr.AwardedContractorOrgId, ct);
        var history = await db.Set<ProjectStatusHistory>().AsNoTracking()
            .Where(h => h.ProjectId == projectId)
            .OrderByDescending(h => h.CreatedAt)
            .ToListAsync(ct);

        return Results.Ok(new
        {
            projectId = pr.Id,
            projectCode = pr.ProjectCode,
            title = pr.Title,
            district = pr.District,
            categoryLabel = pr.ProjectType,
            originType = pr.OriginType == "ContractorOriginated" ? "ContractorPrivate" : "OwnerTender",
            lifecycleStatus = MapProjectLifecycleLabel(pr.Status),
            complianceStatus = "Standard",
            rowVersion = pr.RowVersion,
            createdAtUtc = pr.CreatedAt.ToString("O"),
            updatedAtUtc = pr.UpdatedAt.ToString("O"),
            ownerOrgRef = pr.OwnerUserId ?? "UNLINKED",
            contractorOrgId = org?.Id,
            contractorOrgName = org?.TradingName,
            contractorCidaGrade = org?.CidaGrade,
            lifecycleEvents = history.Select(h => new
            {
                id = h.Id,
                actionType = $"{h.PreviousStatus} -> {h.NewStatus}",
                summary = h.ReasonOrNotes ?? $"Transitioned to {h.NewStatus}",
                actorRoleLabel = h.NewStatus == "OnHold" || h.PreviousStatus == "OnHold" ? "PlatformAdmin" : "Workflow",
                occurredAtUtc = h.CreatedAt.ToString("O")
            }).ToArray()
        });
    }

    internal static async Task<IResult> GetAnnouncementDeliveryById(
        string announcementId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var ann = await db.Set<BuildZync.Domain.Modules.Administration.PlatformAnnouncement>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == announcementId, ct);
        var linkedNotifIds = await db.Set<Notification>().AsNoTracking()
            .Where(n => n.SourceEntityId == announcementId)
            .Select(n => n.Id)
            .ToListAsync(ct);

        var attempts = linkedNotifIds.Count > 0
            ? await db.Set<NotificationDeliveryAttempt>().AsNoTracking()
                .Where(a => linkedNotifIds.Contains(a.NotificationId))
                .OrderByDescending(a => a.AttemptedAt)
                .Take(50)
                .ToListAsync(ct)
            : await db.Set<NotificationDeliveryAttempt>().AsNoTracking()
                .OrderByDescending(a => a.AttemptedAt)
                .Take(20)
                .ToListAsync(ct);

        var audienceLabel = ann is not null ? MapTargetAudienceLabel(ann.TargetRoles) : "Verified Contractors";
        var recipientRole = audienceLabel.Contains("Owner", StringComparison.OrdinalIgnoreCase)
            ? "ProjectOwner"
            : "ContractorPM";

        return Results.Ok(new
        {
            items = attempts.Select(a => new
            {
                id = a.Id,
                announcementId,
                sourceEventRef = a.NotificationId,
                recipientDisplay = a.Channel == "Email" ? audienceLabel : "Site Users",
                recipientRole,
                title = ann?.Title ?? $"Delivery Attempt #{a.AttemptNo}",
                channel = a.Channel,
                deliveryState = a.Status == "Sent" || a.Status == "Delivered" ? "Delivered" : a.Status,
                attemptCount = a.AttemptNo,
                maxAttempts = 3,
                errorCode = a.LastErrorCode,
                lastAttemptAtUtc = a.AttemptedAt.ToString("O")
            }).ToArray()
        });
    }

    internal static async Task<IResult> GetDashboardAnalyticsAsync(
        string periodRaw,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var period = periodRaw.Trim().ToLowerInvariant() switch
        {
            "90d" => "90d",
            "all" => "all",
            _ => "30d"
        };

        var now = DateTimeOffset.UtcNow;
        var windowDays = period == "90d" ? 90 : period == "30d" ? 30 : 0;
        var cutoff = windowDays > 0 ? now.AddDays(-windowDays) : DateTimeOffset.MinValue;
        var prevCutoff = windowDays > 0 ? now.AddDays(-(windowDays * 2)) : DateTimeOffset.MinValue;

        var users = await db.Users.AsNoTracking()
            .Where(u => u.AccountCategory != AccountCategories.PlatformAdmin)
            .Select(u => new { u.Id, u.AccountCategory, u.RegisteredAt })
            .ToListAsync(ct);

        var projects = await db.Projects.AsNoTracking()
            .Select(p => new { p.Id, p.CreatedAt })
            .ToListAsync(ct);

        var pendingVerificationCount = await db.Set<VerificationRequest>().AsNoTracking()
            .CountAsync(v => v.Status == "Pending"
                || v.Status == "PendingReview"
                || v.Status == "UnderReview"
                || v.Status == "NeedsInformation"
                || v.Status == "Appealed", ct);

        var adminUserIds = users
            .Where(u => u.AccountCategory == AccountCategories.PlatformAdmin)
            .Select(u => u.Id)
            .ToArray();

        var unreadNotificationsCount = await db.Set<Notification>().AsNoTracking()
            .CountAsync(n => !n.IsRead
                && n.Category != "AnnouncementDelivery"
                && n.Category != "ChatOutbox"
                && (adminUserIds.Contains(n.RecipientUserId) || n.Category == "Verification" || n.Category == "Security" || n.Category == "Governance"), ct);

        var scopedUsers = windowDays > 0 ? users.Where(u => u.RegisteredAt >= cutoff).ToList() : users;
        var scopedProjects = windowDays > 0 ? projects.Where(p => p.CreatedAt >= cutoff).ToList() : projects;

        int? userGrowthPercent = null;
        int? projectGrowthPercent = null;
        if (windowDays > 0)
        {
            var prevUsers = users.Count(u => u.RegisteredAt >= prevCutoff && u.RegisteredAt < cutoff);
            var prevProjects = projects.Count(p => p.CreatedAt >= prevCutoff && p.CreatedAt < cutoff);
            userGrowthPercent = prevUsers > 0
                ? (int)Math.Round((scopedUsers.Count - prevUsers) * 100.0 / prevUsers)
                : (scopedUsers.Count > 0 ? 100 : 0);
            projectGrowthPercent = prevProjects > 0
                ? (int)Math.Round((scopedProjects.Count - prevProjects) * 100.0 / prevProjects)
                : (scopedProjects.Count > 0 ? 100 : 0);
        }

        var trends = new List<object>();
        if (period == "30d")
        {
            for (var i = 3; i >= 0; i--)
            {
                var bucketStart = now.AddDays(-7 * (i + 1));
                var bucketEnd = now.AddDays(-7 * i);
                var label = $"Wk {4 - i}";
                var ownersCount = users.Count(u => u.RegisteredAt >= bucketStart && u.RegisteredAt < bucketEnd && u.AccountCategory == AccountCategories.ProjectOwner);
                var contractorsCount = users.Count(u => u.RegisteredAt >= bucketStart && u.RegisteredAt < bucketEnd && u.AccountCategory == AccountCategories.ContractorPm);
                trends.Add(new { label, projectOwners = ownersCount, mainContractors = contractorsCount });
            }
        }
        else
        {
            for (var i = 5; i >= 0; i--)
            {
                var monthStart = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(-i);
                var monthEnd = monthStart.AddMonths(1);
                var label = monthStart.ToString("MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
                var ownersCount = users.Count(u => u.RegisteredAt >= monthStart && u.RegisteredAt < monthEnd && u.AccountCategory == AccountCategories.ProjectOwner);
                var contractorsCount = users.Count(u => u.RegisteredAt >= monthStart && u.RegisteredAt < monthEnd && u.AccountCategory == AccountCategories.ContractorPm);
                trends.Add(new { label, projectOwners = ownersCount, mainContractors = contractorsCount });
            }
        }

        var distSource = scopedUsers.Count > 0 ? scopedUsers : users;
        var ownerTotal = distSource.Count(u => u.AccountCategory == AccountCategories.ProjectOwner);
        var contractorTotal = distSource.Count(u => u.AccountCategory == AccountCategories.ContractorPm);
        var supervisorTotal = distSource.Count(u => u.AccountCategory == AccountCategories.SiteSupervisor);
        var distTotal = ownerTotal + contractorTotal + supervisorTotal;

        int Pct(int c) => distTotal == 0 ? 0 : (int)Math.Round(c * 100.0 / distTotal);
        var ownerPct = Pct(ownerTotal);
        var contractorPct = Pct(contractorTotal);
        var supervisorPct = distTotal == 0 ? 0 : Math.Max(0, 100 - ownerPct - contractorPct);

        return Results.Ok(new
        {
            period,
            totalNonAdminUsers = scopedUsers.Count,
            totalProjectsCount = scopedProjects.Count,
            pendingVerificationCount,
            unreadNotificationsCount,
            userGrowthPercent,
            projectGrowthPercent,
            verificationSource = "postgres-live",
            reportingPeriod = now.ToString("yyyy-MM"),
            registrationTrends = trends,
            roleDistribution = new[]
            {
                new { categoryKey = "ProjectOwner", roleLabel = "Project Owners", count = ownerTotal, percentage = ownerPct, colorHex = "#FF7A00" },
                new { categoryKey = "ContractorPM", roleLabel = "Main Contractors", count = contractorTotal, percentage = contractorPct, colorHex = "#00A8FF" },
                new { categoryKey = "SiteSupervisor", roleLabel = "Site Supervisors", count = supervisorTotal, percentage = supervisorPct, colorHex = "#8B5CF6" }
            }
        });
    }

    internal static async Task<IResult> QueryDirectoryUsersAsync(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var cleanup = httpContext.RequestServices.GetService<ExpiredTenderCleanupService>();
        if (cleanup is not null)
        {
            await cleanup.PurgeExpiredTendersAsync(cancellationToken: ct);
        }

        var q = httpContext.Request.Query;
        var page = Math.Max(1, int.TryParse(q["page"], out var p) ? p : 1);
        var pageSize = Math.Clamp(int.TryParse(q["pageSize"], out var ps) ? ps : 6, 1, 100);
        var sortBy = q["sortBy"].FirstOrDefault()?.Trim() ?? "registeredAtDesc";
        var search = q["search"].FirstOrDefault()?.Trim() ?? string.Empty;
        var roleFilter = q["role"].FirstOrDefault()?.Trim() ?? "ALL";
        var stateFilter = q["state"].FirstOrDefault()?.Trim() ?? "ALL";

        var nonAdminUsers = await db.Users.AsNoTracking()
            .Where(u => u.AccountCategory != AccountCategories.PlatformAdmin)
            .ToListAsync(ct);
        var orgs = await db.Organisations.AsNoTracking().ToDictionaryAsync(o => o.Id, ct);
        var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var sessionCounts = await db.Set<AuthSession>().AsNoTracking()
            .Where(s => s.RevokedAt == null && s.ExpiresAt > now)
            .GroupBy(s => s.UserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

        var counts = new
        {
            total = nonAdminUsers.Count,
            owners = nonAdminUsers.Count(u => u.AccountCategory == AccountCategories.ProjectOwner),
            contractors = nonAdminUsers.Count(u => u.AccountCategory == AccountCategories.ContractorPm),
            staff = nonAdminUsers.Count(u => u.AccountCategory == AccountCategories.SiteSupervisor),
            active = nonAdminUsers.Count(u => u.AccountState == AccountStates.Active),
            pending = nonAdminUsers.Count(u => u.AccountState == AccountStates.Pending),
            suspended = nonAdminUsers.Count(u => u.AccountState == AccountStates.Suspended)
        };

        IEnumerable<User> filtered = nonAdminUsers;
        if (!string.IsNullOrWhiteSpace(roleFilter) && !roleFilter.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(u =>
                string.Equals(MapUserCategoryLabel(u.AccountCategory), roleFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(stateFilter) && !stateFilter.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(u =>
                string.Equals(u.AccountState, stateFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            filtered = filtered.Where(u =>
            {
                var orgName = u.OrganisationId is not null && orgs.TryGetValue(u.OrganisationId, out var o) ? o.TradingName : string.Empty;
                return u.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || u.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || orgName.Contains(search, StringComparison.OrdinalIgnoreCase);
            });
        }

        filtered = sortBy switch
        {
            "nameAsc" => filtered.OrderBy(u => u.FullName, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id),
            "stateAsc" => filtered.OrderBy(u => u.AccountState, StringComparer.OrdinalIgnoreCase).ThenByDescending(u => u.RegisteredAt),
            _ => filtered.OrderByDescending(u => u.RegisteredAt).ThenBy(u => u.Id)
        };

        var ordered = filtered.ToList();
        var totalCount = ordered.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        var safePage = Math.Clamp(page, 1, totalPages);
        var items = ordered
            .Skip((safePage - 1) * pageSize)
            .Take(pageSize)
            .Select(u => MapUserDto(u, orgs, projects, sessionCounts))
            .ToArray();

        return Results.Ok(new
        {
            pageResult = new
            {
                items,
                totalCount,
                page = safePage,
                pageSize,
                totalPages,
                hasPrevious = safePage > 1,
                hasNext = safePage < totalPages
            },
            counts
        });
    }

    internal static async Task<IResult> QueryAdminProjectsAsync(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var cleanup = httpContext.RequestServices.GetService<ExpiredTenderCleanupService>();
        if (cleanup is not null)
        {
            await cleanup.PurgeExpiredTendersAsync(cancellationToken: ct);
        }

        var q = httpContext.Request.Query;
        var page = Math.Max(1, int.TryParse(q["page"], out var p) ? p : 1);
        var pageSize = Math.Clamp(int.TryParse(q["pageSize"], out var ps) ? ps : 6, 1, 100);
        var statusFilter = q["status"].FirstOrDefault()?.Trim() ?? "ALL";
        var districtFilter = q["district"].FirstOrDefault()?.Trim() ?? "ALL";
        var search = q["search"].FirstOrDefault()?.Trim() ?? string.Empty;

        // Metadata-only projection: zero commercial budgets, quotes, or wages exposed.
        var allProjects = await db.Projects.AsNoTracking()
            .OrderByDescending(pr => pr.CreatedAt)
            .Select(pr => new
            {
                pr.Id,
                pr.ProjectCode,
                pr.Title,
                pr.District,
                pr.ProjectType,
                pr.OriginType,
                pr.Status,
                pr.CreatedAt
            })
            .ToListAsync(ct);

        var mapped = allProjects.Select(pr => new
        {
            projectId = pr.Id,
            projectCode = pr.ProjectCode,
            title = pr.Title,
            district = pr.District,
            categoryLabel = pr.ProjectType,
            originType = pr.OriginType == "ContractorOriginated" ? "ContractorPrivate" : "OwnerTender",
            lifecycleStatus = MapProjectLifecycleLabel(pr.Status),
            complianceStatus = "Standard",
            createdAtUtc = pr.CreatedAt.ToString("O"),
            createdSort = pr.CreatedAt
        }).ToList();

        var counts = new
        {
            total = mapped.Count,
            draft = mapped.Count(x => x.lifecycleStatus == "Draft"),
            tendering = mapped.Count(x => x.lifecycleStatus == "Tendering"),
            active = mapped.Count(x => x.lifecycleStatus == "Active"),
            onHold = mapped.Count(x => x.lifecycleStatus == "OnHold"),
            completed = mapped.Count(x => x.lifecycleStatus == "Completed")
        };

        var availableDistricts = mapped
            .Select(x => x.district)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var filtered = mapped.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(statusFilter) && !statusFilter.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(x => x.lifecycleStatus.Equals(statusFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(districtFilter) && !districtFilter.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(x => x.district.Equals(districtFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            filtered = filtered.Where(x =>
                x.projectId.Contains(search, StringComparison.OrdinalIgnoreCase)
                || x.projectCode.Contains(search, StringComparison.OrdinalIgnoreCase)
                || x.title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || x.district.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = filtered.ToList();
        var totalCount = ordered.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        var safePage = Math.Clamp(page, 1, totalPages);
        var items = ordered
            .Skip((safePage - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new
            {
                x.projectId,
                x.projectCode,
                x.title,
                x.district,
                x.categoryLabel,
                x.originType,
                x.lifecycleStatus,
                x.complianceStatus,
                x.createdAtUtc
            })
            .ToArray();

        return Results.Ok(new
        {
            pageResult = new
            {
                items,
                totalCount,
                page = safePage,
                pageSize,
                totalPages,
                hasPrevious = safePage > 1,
                hasNext = safePage < totalPages
            },
            counts,
            availableDistricts
        });
    }

    internal static async Task<IResult> ListPostgresAnnouncementsAsync(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var rows = await db.Set<BuildZync.Domain.Modules.Administration.PlatformAnnouncement>().AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        var admins = await db.Users.AsNoTracking()
            .Where(u => u.AccountCategory == AccountCategories.PlatformAdmin)
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var now = DateTimeOffset.UtcNow;
        var items = new List<object>(rows.Count);
        foreach (var row in rows)
        {
            var audienceLabel = MapTargetAudienceLabel(row.TargetRoles);
            var (bodyText, versionNo) = UnwrapAnnouncementBody(row.Message);
            var status = row.IsActive
                ? "Published"
                : (row.ValidFrom > now ? "Scheduled" : "Draft");
            items.Add(new
            {
                id = row.Id,
                title = row.Title,
                messageBody = bodyText,
                targetAudience = audienceLabel,
                status,
                createdByAdmin = admins.GetValueOrDefault(row.CreatedByAdminId, "Platform Admin"),
                createdAtUtc = row.CreatedAt.ToString("O"),
                scheduledForUtc = row.ValidFrom > row.CreatedAt ? row.ValidFrom.ToString("O") : null,
                publishedAtUtc = row.IsActive ? row.ValidFrom.ToString("O") : null,
                recipientGroupCount = await ComputeAudienceRecipientCountAsync(db, audienceLabel, ct),
                version = versionNo
            });
        }

        return Results.Ok(new { items });
    }

    internal static async Task<IResult> CreatePostgresAnnouncementAsync(
        AdminAnnouncementCreateFlexibleInput input,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        if (string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(input.MessageBody))
        {
            return AdminGovernanceHttp.BadRequest("title and messageBody are required.");
        }

        var idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
        var annId = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? "ann_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey))).ToLowerInvariant()[..20]
            : "ann_" + Guid.NewGuid().ToString("N")[..16];

        var existing = await db.Set<BuildZync.Domain.Modules.Administration.PlatformAnnouncement>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == annId, ct);
        if (existing is not null)
        {
            var audienceExisting = MapTargetAudienceLabel(existing.TargetRoles);
            var (existingBody, existingVer) = UnwrapAnnouncementBody(existing.Message);
            return Results.Ok(new
            {
                id = existing.Id,
                title = existing.Title,
                messageBody = existingBody,
                targetAudience = audienceExisting,
                status = existing.IsActive ? "Published" : "Draft",
                createdByAdmin = input.CreatedByAdmin ?? "Platform Admin",
                createdAtUtc = existing.CreatedAt.ToString("O"),
                scheduledForUtc = existing.ValidFrom > existing.CreatedAt ? existing.ValidFrom.ToString("O") : null,
                publishedAtUtc = existing.IsActive ? existing.ValidFrom.ToString("O") : null,
                recipientGroupCount = await ComputeAudienceRecipientCountAsync(db, audienceExisting, ct),
                version = existingVer
            });
        }

        var now = DateTimeOffset.UtcNow;
        var adminUser = await ResolveActingAdminUserAsync(httpContext, db, ct);
        var adminId = adminUser?.Id
            ?? await db.Users.Where(u => u.AccountCategory == AccountCategories.PlatformAdmin).Select(u => u.Id).FirstAsync(ct);

        var scheduled = DateTimeOffset.TryParse(input.ScheduledForUtc, out var parsedSched) && parsedSched > now
            ? parsedSched
            : (DateTimeOffset?)null;
        var targetAudience = string.IsNullOrWhiteSpace(input.TargetAudience) ? "All Users" : input.TargetAudience.Trim();
        var status = scheduled.HasValue ? "Scheduled" : "Draft";

        var row = new BuildZync.Domain.Modules.Administration.PlatformAnnouncement
        {
            Id = annId,
            Title = input.Title.Trim().Length > 200 ? input.Title.Trim()[..200] : input.Title.Trim(),
            Message = input.MessageBody.Trim(),
            TargetRoles = JsonSerializer.Serialize(new[] { targetAudience }, JsonOpts),
            Priority = "Standard",
            BannerColor = "Orange",
            IsActive = false,
            ValidFrom = scheduled ?? now,
            ValidUntil = (scheduled ?? now).AddDays(30),
            CreatedByAdminId = adminId,
            CreatedAt = now
        };
        db.Set<BuildZync.Domain.Modules.Administration.PlatformAnnouncement>().Add(row);

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "PlatformAnnouncement",
            EntityId = row.Id,
            ActionType = "CreateAnnouncementDraft",
            ActorUserId = adminId,
            ActorRole = "PlatformAdmin",
            Summary = $"Created announcement '{row.Title}' ({status}) for {targetAudience}.",
            OccurredAt = now,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            id = row.Id,
            title = row.Title,
            messageBody = row.Message,
            targetAudience,
            status,
            createdByAdmin = adminUser?.FullName ?? input.CreatedByAdmin ?? "Platform Admin",
            createdAtUtc = row.CreatedAt.ToString("O"),
            scheduledForUtc = scheduled?.ToString("O"),
            publishedAtUtc = (string?)null,
            recipientGroupCount = await ComputeAudienceRecipientCountAsync(db, targetAudience, ct),
            version = 1
        });
    }

    private static async Task<IResult> ListAdminNotifications(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var adminUserIds = await db.Users.AsNoTracking()
            .Where(u => u.AccountCategory == AccountCategories.PlatformAdmin)
            .Select(u => u.Id)
            .ToListAsync(ct);

        var rows = await db.Set<Notification>().AsNoTracking()
            .Where(n => n.Category != "AnnouncementDelivery"
                && (adminUserIds.Contains(n.RecipientUserId) || n.Category == "Verification" || n.Category == "Security" || n.Category == "Governance"))
            .OrderByDescending(n => n.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        return Results.Ok(new
        {
            items = rows.Select(n => new
            {
                id = n.Id,
                title = n.Title,
                message = n.Body,
                category = MapNotificationCategory(n.Category),
                isRead = n.IsRead,
                createdAtUtc = n.CreatedAt.ToString("O"),
                targetRoute = NormalizeAdminRoute(n.DeepLinkRoute),
                sourceLabel = n.SourceEntityType ?? "Platform"
            }).ToArray()
        });
    }

    private static async Task<IResult> MarkAdminNotificationRead(
        string notificationId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var row = await db.Set<Notification>().FirstOrDefaultAsync(n => n.Id == notificationId, ct);
        if (row is null) return Results.NotFound();

        row.IsRead = true;
        row.ReadAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            id = row.Id,
            title = row.Title,
            message = row.Body,
            category = MapNotificationCategory(row.Category),
            isRead = row.IsRead,
            createdAtUtc = row.CreatedAt.ToString("O"),
            targetRoute = NormalizeAdminRoute(row.DeepLinkRoute),
            sourceLabel = row.SourceEntityType ?? "Platform"
        });
    }

    private static async Task<IResult> MarkAllAdminNotificationsRead(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var adminUserIds = await db.Users.AsNoTracking()
            .Where(u => u.AccountCategory == AccountCategories.PlatformAdmin)
            .Select(u => u.Id)
            .ToArrayAsync(ct);

        var unread = await db.Set<Notification>()
            .Where(n => !n.IsRead
                && n.Category != "AnnouncementDelivery"
                && n.Category != "ChatOutbox"
                && (adminUserIds.Contains(n.RecipientUserId) || n.Category == "Verification" || n.Category == "Security" || n.Category == "Governance"))
            .ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var item in unread)
        {
            item.IsRead = true;
            item.ReadAt = now;
        }
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { updatedCount = unread.Count });
    }

    private static async Task<IResult> RetryAnnouncementDeliveryById(
        string deliveryId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var attempt = await db.Set<NotificationDeliveryAttempt>().FirstOrDefaultAsync(a => a.Id == deliveryId, ct);
        if (attempt is null) return Results.NotFound();

        var notif = await db.Set<Notification>().AsNoTracking()
            .FirstOrDefaultAsync(n => n.Id == attempt.NotificationId, ct);

        attempt.AttemptNo += 1;
        attempt.Status = "Delivered";
        attempt.AttemptedAt = DateTimeOffset.UtcNow;
        attempt.LastErrorCode = null;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            id = attempt.Id,
            announcementId = notif?.SourceEntityId ?? attempt.NotificationId,
            sourceEventRef = attempt.NotificationId,
            recipientDisplay = "Verified Contractors",
            recipientRole = "ContractorPM",
            title = notif?.Title ?? $"Retry #{attempt.AttemptNo}",
            channel = attempt.Channel,
            deliveryState = "Delivered",
            attemptCount = attempt.AttemptNo,
            maxAttempts = 3,
            lastAttemptAtUtc = attempt.AttemptedAt.ToString("O")
        });
    }

    private static async Task<IResult> ListNotificationTemplates(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var rows = await db.Set<NotificationTemplate>().AsNoTracking().OrderBy(t => t.TemplateKey).ToListAsync(ct);
        return Results.Ok(new
        {
            items = rows.Select(MapTemplateDto).ToArray()
        });
    }

    private static async Task<IResult> CreateNotificationTemplate(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var input = await httpContext.Request.ReadFromJsonAsync<AdminTemplatePatchInput>(ct);
        if (input is null || (string.IsNullOrWhiteSpace(input.Name) && string.IsNullOrWhiteSpace(input.TemplateKey)) || string.IsNullOrWhiteSpace(input.Body))
        {
            return Results.BadRequest(new { title = "Invalid template", status = 400, detail = "Template name/key and body are required." });
        }

        var keyRaw = !string.IsNullOrWhiteSpace(input.TemplateKey) ? input.TemplateKey.Trim() : input.Name!.Trim();
        var keyNorm = keyRaw.ToUpperInvariant().Replace(' ', '_');
        if (keyNorm.Length > 100) keyNorm = keyNorm[..100];

        var channelRaw = string.IsNullOrWhiteSpace(input.Channel) ? "Email" : input.Channel.Trim();
        if (channelRaw.Length > 20) channelRaw = channelRaw[..20];

        var row = new NotificationTemplate
        {
            Id = "tpl_" + Guid.NewGuid().ToString("N")[..14],
            TemplateKey = keyNorm,
            Channel = channelRaw,
            Locale = "en",
            VersionNo = 1,
            SubjectTemplate = input.Subject?.Trim(),
            BodyTemplate = input.Body.Trim(),
            IsPublished = string.Equals(input.Status, "Published", StringComparison.OrdinalIgnoreCase),
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Set<NotificationTemplate>().Add(row);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/v1/admin/notification-templates/{row.Id}", MapTemplateDto(row));
    }

    private static async Task<IResult> UpdateNotificationTemplate(
        string templateId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var row = await db.Set<NotificationTemplate>().FirstOrDefaultAsync(t => t.Id == templateId, ct);
        if (row is null) return Results.NotFound();

        var input = await httpContext.Request.ReadFromJsonAsync<AdminTemplatePatchInput>(ct);
        if (input is not null)
        {
            var ifMatch = httpContext.Request.Headers.IfMatch.FirstOrDefault()?.Trim().Trim('"');
            var expectedVer = int.TryParse(ifMatch, out var hv) ? hv : (input.ExpectedVersion ?? 0);
            if (expectedVer > 0 && expectedVer != row.VersionNo)
            {
                return Results.Conflict(new
                {
                    title = "Stale template version",
                    status = 409,
                    errorCode = "STALE_ROW_VERSION",
                    expected = row.VersionNo,
                    detail = $"Template changed concurrently (expected v{row.VersionNo})."
                });
            }

            if (!string.IsNullOrWhiteSpace(input.TemplateKey))
            {
                var k = input.TemplateKey.Trim().ToUpperInvariant().Replace(' ', '_');
                row.TemplateKey = k.Length > 100 ? k[..100] : k;
            }
            else if (!string.IsNullOrWhiteSpace(input.Name))
            {
                var k = input.Name.Trim().ToUpperInvariant().Replace(' ', '_');
                row.TemplateKey = k.Length > 100 ? k[..100] : k;
            }
            if (!string.IsNullOrWhiteSpace(input.Channel))
            {
                var c = input.Channel.Trim();
                row.Channel = c.Length > 20 ? c[..20] : c;
            }
            if (!string.IsNullOrWhiteSpace(input.Subject)) row.SubjectTemplate = input.Subject.Trim();
            if (!string.IsNullOrWhiteSpace(input.Body)) row.BodyTemplate = input.Body.Trim();
            row.VersionNo += 1;
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(MapTemplateDto(row));
    }

    private static async Task<IResult> PublishNotificationTemplate(
        string templateId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var row = await db.Set<NotificationTemplate>().FirstOrDefaultAsync(t => t.Id == templateId, ct);
        if (row is null) return Results.NotFound();

        row.IsPublished = true;
        await db.SaveChangesAsync(ct);

        return Results.Ok(MapTemplateDto(row));
    }

    private static async Task<IResult> ListPolicies(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var rows = await db.Set<PolicyHelpDoc>().AsNoTracking()
            .Where(p => p.Category != "AdminOperationalSetting")
            .OrderBy(p => p.Category)
            .ThenBy(p => p.Title)
            .ToListAsync(ct);

        var rowIds = rows.Select(r => r.Id).ToArray();
        var revisionsByPolicy = (await db.Set<AuditLogEvent>().AsNoTracking()
            .Where(a => a.EntityType == "PolicyHelpDoc" && rowIds.Contains(a.EntityId))
            .GroupBy(a => a.EntityId)
            .Select(g => new { EntityId = g.Key, Count = g.Count() })
            .ToListAsync(ct))
            .ToDictionary(x => x.EntityId, x => Math.Max(1, x.Count));

        var admins = await db.Users.AsNoTracking()
            .Where(u => u.AccountCategory == AccountCategories.PlatformAdmin)
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        return Results.Ok(new
        {
            items = rows.Select(p => MapPolicyDto(
                p,
                revisionsByPolicy.GetValueOrDefault(p.Id, 1),
                admins.GetValueOrDefault(p.LastUpdatedByAdminId, "Platform Admin"))).ToArray()
        });
    }

    private static async Task<IResult> SavePolicy(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var input = await httpContext.Request.ReadFromJsonAsync<AdminPolicyCreateInput>(ct);
        var markdown = !string.IsNullOrWhiteSpace(input?.ContentMarkdown)
            ? input.ContentMarkdown.Trim()
            : input?.MarkdownContent?.Trim();
        if (input is null || string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(markdown))
        {
            return Results.BadRequest(new { title = "Invalid policy document", status = 400, detail = "Title and markdown content are required." });
        }

        var adminUser = await ResolveActingAdminUserAsync(httpContext, db, ct);
        var resolvedAdmin = adminUser?.Id
            ?? await db.Users.Where(u => u.AccountCategory == AccountCategories.PlatformAdmin).Select(u => u.Id).FirstAsync(ct);

        var title = input.Title.Trim();
        if (title.Length > 180) title = title[..180];

        var docType = !string.IsNullOrWhiteSpace(input.DocType)
            ? input.DocType.Trim()
            : (!string.IsNullOrWhiteSpace(input.Category) ? input.Category.Trim() : "Privacy Policy");
        if (docType.Length > 64) docType = docType[..64];

        var portal = string.IsNullOrWhiteSpace(input.TargetPortal) ? "All" : input.TargetPortal.Trim();
        if (portal.Length > 32) portal = portal[..32];

        var locale = string.IsNullOrWhiteSpace(input.Language) ? "en" : input.Language.Trim().ToLowerInvariant();
        if (locale.Length > 8) locale = locale[..8];

        var versionLabel = !string.IsNullOrWhiteSpace(input.VersionLabel)
            ? input.VersionLabel.Trim()
            : (!string.IsNullOrWhiteSpace(input.Version) ? input.Version.Trim() : "v1.0");
        if (versionLabel.Length > 16) versionLabel = versionLabel[..16];

        var isPublished = !string.Equals(input.Status, "Draft", StringComparison.OrdinalIgnoreCase);

        var slugRaw = title.ToLowerInvariant().Replace(' ', '-');
        var slug = slugRaw.Length > 80 ? slugRaw[..80] : slugRaw;

        PolicyHelpDoc? row = null;
        if (!string.IsNullOrWhiteSpace(input.Id))
        {
            row = await db.Set<PolicyHelpDoc>().FirstOrDefaultAsync(p => p.Id == input.Id, ct);
        }
        row ??= await db.Set<PolicyHelpDoc>().FirstOrDefaultAsync(
            p => p.Slug == slug && p.Locale == locale && p.Version == versionLabel && p.Category != "AdminOperationalSetting", ct);

        var now = DateTimeOffset.UtcNow;
        int revisionNumber;
        if (row is null)
        {
            // Ensure unique index (Slug, Locale, Version) cannot collide if another draft changed title/version
            var slugSuffixCollision = await db.Set<PolicyHelpDoc>().AnyAsync(
                p => p.Slug == slug && p.Locale == locale && p.Version == versionLabel, ct);
            if (slugSuffixCollision)
            {
                var uniq = "-" + Guid.NewGuid().ToString("N")[..6];
                slug = (slug.Length + uniq.Length > 80 ? slug[..(80 - uniq.Length)] : slug) + uniq;
            }

            row = new PolicyHelpDoc
            {
                Id = "pol_" + Guid.NewGuid().ToString("N")[..14],
                Slug = slug,
                Title = title,
                Category = docType,
                TargetPortal = portal,
                Locale = locale,
                MarkdownContent = markdown,
                Version = versionLabel,
                IsPublished = isPublished,
                LastUpdatedByAdminId = resolvedAdmin,
                UpdatedAt = now
            };
            db.Set<PolicyHelpDoc>().Add(row);
            revisionNumber = 1;
        }
        else
        {
            var priorRevisions = await db.Set<AuditLogEvent>().AsNoTracking()
                .CountAsync(a => a.EntityType == "PolicyHelpDoc" && a.EntityId == row.Id, ct);
            var currentRevision = Math.Max(1, priorRevisions);
            if (input.ExpectedRevision.HasValue && input.ExpectedRevision.Value > 0 && input.ExpectedRevision.Value != currentRevision)
            {
                return Results.Conflict(new
                {
                    title = "Stale policy revision",
                    status = 409,
                    errorCode = "STALE_ROW_VERSION",
                    expected = currentRevision,
                    detail = $"Policy document updated concurrently (expected rev #{currentRevision})."
                });
            }

            row.Title = title;
            row.Category = docType;
            row.TargetPortal = portal;
            row.Locale = locale;
            row.MarkdownContent = markdown;
            row.Version = versionLabel;
            row.IsPublished = isPublished;
            row.UpdatedAt = now;
            row.LastUpdatedByAdminId = resolvedAdmin;
            revisionNumber = currentRevision + 1;
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "PolicyHelpDoc",
            EntityId = row.Id,
            ActionType = isPublished ? "PublishPolicyDoc" : "SavePolicyDraft",
            ActorUserId = resolvedAdmin,
            ActorRole = "PlatformAdmin",
            Summary = $"Saved policy '{row.Title}' ({row.Version}, rev #{revisionNumber}).",
            OccurredAt = now,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);

        return Results.Ok(MapPolicyDto(row, revisionNumber, adminUser?.FullName ?? "Platform Admin"));
    }

    private static async Task<IResult> ListServiceCategories(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var cats = await db.Set<ServiceCategory>().AsNoTracking().OrderBy(c => c.DisplayOrder).ToListAsync(ct);
        var orgCategories = await db.Organisations.AsNoTracking()
            .Select(o => o.ServiceCategories)
            .ToListAsync(ct);

        return Results.Ok(new
        {
            items = cats.Select(c =>
            {
                var usedCount = orgCategories.Count(list =>
                    list.Any(x => string.Equals(x, c.NameEn, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x, c.Code, StringComparison.OrdinalIgnoreCase)));
                return MapCategoryDto(c, usedCount);
            }).ToArray()
        });
    }

    private static async Task<IResult> CreateServiceCategory(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var input = await httpContext.Request.ReadFromJsonAsync<AdminCategoryCreateInput>(ct);
        if (input is null || string.IsNullOrWhiteSpace(input.Code) || string.IsNullOrWhiteSpace(input.NameEn))
        {
            return Results.BadRequest(new { title = "Invalid category", status = 400, detail = "Code and English name are required." });
        }

        var normalizedCode = input.Code.Trim().ToUpperInvariant();
        if (normalizedCode.Length > 32) normalizedCode = normalizedCode[..32];

        if (await db.Set<ServiceCategory>().AnyAsync(c => c.Code == normalizedCode, ct))
        {
            return Results.Conflict(new
            {
                title = "Duplicate category code",
                status = 409,
                errorCode = "DUPLICATE_CATEGORY_CODE",
                detail = $"Category code '{normalizedCode}' already exists."
            });
        }

        var row = new ServiceCategory
        {
            Id = "cat_" + Guid.NewGuid().ToString("N")[..12],
            Code = normalizedCode,
            NameEn = input.NameEn.Trim(),
            NameTa = string.IsNullOrWhiteSpace(input.NameTa) ? input.NameEn.Trim() : input.NameTa.Trim(),
            NameSi = string.IsNullOrWhiteSpace(input.NameSi) ? input.NameEn.Trim() : input.NameSi.Trim(),
            IconName = string.IsNullOrWhiteSpace(input.IconName) ? "category" : input.IconName.Trim(),
            IsActive = true,
            DisplayOrder = await db.Set<ServiceCategory>().CountAsync(ct) + 1
        };
        db.Set<ServiceCategory>().Add(row);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/v1/admin/categories/{row.Id}", MapCategoryDto(row, contractorsCount: 0));
    }

    private static async Task<IResult> ToggleServiceCategoryStatus(
        string categoryId,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var row = await db.Set<ServiceCategory>().FirstOrDefaultAsync(c => c.Id == categoryId, ct);
        if (row is null) return Results.NotFound();

        row.IsActive = !row.IsActive;
        await db.SaveChangesAsync(ct);

        var orgCategories = await db.Organisations.AsNoTracking()
            .Select(o => o.ServiceCategories)
            .ToListAsync(ct);
        var usedCount = orgCategories.Count(list =>
            list.Any(x => string.Equals(x, row.NameEn, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x, row.Code, StringComparison.OrdinalIgnoreCase)));

        return Results.Ok(MapCategoryDto(row, usedCount));
    }

    private static async Task<IResult> GetAdminProfile(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var user = await ResolveActingAdminUserAsync(httpContext, db, ct)
            ?? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.AccountCategory == AccountCategories.PlatformAdmin, ct);
        if (user is null) return Results.NotFound();

        return Results.Ok(await BuildAdminProfileDtoAsync(user, db, ct));
    }

    private static async Task<IResult> UpdateAdminProfile(
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;

        var input = await httpContext.Request.ReadFromJsonAsync<AdminProfileUpdateInput>(ct);
        if (input is null || string.IsNullOrWhiteSpace(input.FullName))
        {
            return Results.BadRequest(new { title = "Invalid profile update", status = 400, detail = "FullName is required." });
        }

        var adminSub = httpContext.User.FindFirst("sub")?.Value;
        var user = !string.IsNullOrWhiteSpace(adminSub)
            ? await db.Users.FirstOrDefaultAsync(u => u.Id == adminSub, ct)
            : await db.Users.FirstOrDefaultAsync(u => u.AccountCategory == AccountCategories.PlatformAdmin, ct);

        if (user is null) return Results.NotFound();

        user.FullName = input.FullName.Trim();
        if (!string.IsNullOrWhiteSpace(input.Phone)) user.Phone = input.Phone.Trim();
        if (!string.IsNullOrWhiteSpace(input.Department)) user.Address = input.Department.Trim();
        if (!string.IsNullOrWhiteSpace(input.AvatarAssetId))
        {
            user.AvatarUrl = $"/v1/files/{input.AvatarAssetId.Trim()}/download-url";
        }
        else if (!string.IsNullOrWhiteSpace(input.AvatarUrl))
        {
            user.AvatarUrl = input.AvatarUrl.Trim();
        }
        await db.SaveChangesAsync(ct);

        return Results.Ok(await BuildAdminProfileDtoAsync(user, db, ct));
    }

    private static async Task<User?> ResolveActingAdminUserAsync(
        HttpContext httpContext,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var adminSub = httpContext.User.FindFirst("sub")?.Value;
        if (!string.IsNullOrWhiteSpace(adminSub))
        {
            var found = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == adminSub, ct);
            if (found is not null) return found;
        }
        return await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.AccountCategory == AccountCategories.PlatformAdmin && u.AccountState == AccountStates.Active, ct);
    }

    private static async Task<object> BuildAdminProfileDtoAsync(
        User user,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var activeSessionCount = await db.Set<AuthSession>().AsNoTracking()
            .CountAsync(s => s.UserId == user.Id && s.RevokedAt == null && s.ExpiresAt > now, ct);
        var lastSessionAt = await db.Set<AuthSession>().AsNoTracking()
            .Where(s => s.UserId == user.Id)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => (DateTimeOffset?)s.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return new
        {
            userId = user.Id,
            fullName = user.FullName,
            email = user.Email,
            phone = user.Phone,
            department = string.IsNullOrWhiteSpace(user.Address) ? "Trust, Compliance & Platform Operations" : user.Address,
            mfaMethod = "Email OTP / Authenticator (Enforced)",
            lastLoginUtc = (lastSessionAt ?? user.RegisteredAt).ToString("O"),
            activeSessionCount = Math.Max(1, activeSessionCount),
            accountState = user.AccountState,
            mfaEnabled = user.MfaEnabled,
            avatarUrl = user.AvatarUrl
        };
    }

    private static object MapTemplateDto(NotificationTemplate t) => new
    {
        id = t.Id,
        templateKey = t.TemplateKey,
        name = t.TemplateKey,
        channel = t.Channel,
        subject = t.SubjectTemplate ?? t.TemplateKey,
        body = t.BodyTemplate,
        status = t.IsPublished ? "Published" : "Draft",
        version = t.VersionNo,
        updatedAtUtc = t.CreatedAt.ToString("O")
    };

    private static object MapPolicyDto(PolicyHelpDoc p, int revisionNumber, string updatedByAdmin) => new
    {
        id = p.Id,
        slug = p.Slug,
        docType = p.Category is "Privacy Policy" or "Terms & Conditions" or "Help Guide" ? p.Category : "Privacy Policy",
        title = p.Title,
        category = p.Category,
        targetPortal = p.TargetPortal,
        versionLabel = p.Version,
        language = p.Locale,
        contentMarkdown = p.MarkdownContent,
        markdownContent = p.MarkdownContent,
        status = p.IsPublished ? "Published" : "Draft",
        version = p.Version,
        isPublished = p.IsPublished,
        revisionNumber,
        updatedByAdmin,
        updatedAtUtc = p.UpdatedAt.ToString("O")
    };

    private static object MapCategoryDto(ServiceCategory c, int contractorsCount) => new
    {
        id = c.Id,
        code = c.Code,
        nameEn = c.NameEn,
        nameTa = c.NameTa,
        nameSi = c.NameSi,
        iconName = c.IconName,
        isActive = c.IsActive,
        status = c.IsActive ? "Active" : "Disabled",
        displayOrder = c.DisplayOrder,
        contractorsCount,
        version = 1,
        updatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
    };

    private static (string Body, int Version) UnwrapAnnouncementBody(string rawMessage)
    {
        if (!string.IsNullOrWhiteSpace(rawMessage) && rawMessage.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawMessage);
                var body = doc.RootElement.TryGetProperty("body", out var b) ? b.GetString() ?? rawMessage : rawMessage;
                var ver = doc.RootElement.TryGetProperty("payloadVersion", out var v) && v.TryGetInt32(out var vi) ? vi : 1;
                return (body, ver);
            }
            catch (JsonException)
            {
                // Fallback to raw text
            }
        }
        return (rawMessage, 1);
    }

    private static async Task<int> ComputeAudienceRecipientCountAsync(
        BuildZyncDbContext db,
        string audienceLabel,
        CancellationToken ct)
    {
        if (audienceLabel.Contains("Contractor", StringComparison.OrdinalIgnoreCase))
        {
            return await db.Users.AsNoTracking().CountAsync(u => u.AccountCategory == AccountCategories.ContractorPm && u.AccountState == AccountStates.Active, ct);
        }
        if (audienceLabel.Contains("Owner", StringComparison.OrdinalIgnoreCase))
        {
            return await db.Users.AsNoTracking().CountAsync(u => u.AccountCategory == AccountCategories.ProjectOwner && u.AccountState == AccountStates.Active, ct);
        }
        if (audienceLabel.Contains("Suspended", StringComparison.OrdinalIgnoreCase))
        {
            return await db.Users.AsNoTracking().CountAsync(u => u.AccountState == AccountStates.Suspended, ct);
        }
        return await db.Users.AsNoTracking().CountAsync(u => u.AccountCategory != AccountCategories.PlatformAdmin, ct);
    }

    private static string MapNotificationCategory(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "verification" => "verification",
        "account" or "security" => "account",
        "announcement" => "announcement",
        _ => "system"
    };

    private static string NormalizeAdminRoute(string? route)
    {
        if (string.IsNullOrWhiteSpace(route)) return "/admin/verification";
        if (route.StartsWith("/admin/", StringComparison.Ordinal)) return route;
        if (route.StartsWith('/')) return "/admin" + route;
        return "/admin/verification";
    }

    private static object MapUserDto(
        User u,
        Dictionary<string, Organisation> orgs,
        List<Project> projects,
        Dictionary<string, int> activeSessions)
    {
        Organisation? org = u.OrganisationId is not null && orgs.TryGetValue(u.OrganisationId, out var o) ? o : null;
        var linkedProjects = projects
            .Where(p => p.OwnerUserId == u.Id || (org is not null && p.AwardedContractorOrgId == org.Id))
            .Take(8)
            .Select(p => new { projectId = p.Id, projectCode = p.ProjectCode, title = p.Title })
            .ToArray();

        return new
        {
            userId = u.Id,
            displayName = u.FullName,
            category = MapUserCategoryLabel(u.AccountCategory),
            organisationId = org?.Id,
            organisationName = org?.TradingName,
            organisationVerificationState = org?.VerificationState,
            organisationFeaturedOnLanding = org?.FeaturedOnLanding ?? false,
            accountState = u.AccountState,
            registeredAtUtc = u.RegisteredAt.ToString("O"),
            tokenVersion = u.TokenVersion,
            activeSessionCount = activeSessions.GetValueOrDefault(u.Id, 0),
            rowVersion = Math.Max(1, u.TokenVersion),
            linkedProjects
        };
    }

    private static async Task<IResult> SetOrganisationLandingVisibility(
        string organisationId,
        AdminLandingVisibilityInput? input,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;
        if (input is null) return AdminGovernanceHttp.BadRequest("featured boolean is required.");

        var org = await db.Organisations.SingleOrDefaultAsync(o => o.Id == organisationId, ct);
        if (org is null) return Results.NotFound();

        if (input.Featured && !string.Equals(org.VerificationState, ContractorVerificationStates.Verified, StringComparison.Ordinal))
        {
            return AdminGovernanceHttp.BadRequest("Only Verified contractor organisations can be featured on the public Landing Page.");
        }

        org.FeaturedOnLanding = input.Featured;
        var canonicalAdminId = httpContext.User.FindFirst("sub")?.Value;
        var validAdminId = !string.IsNullOrWhiteSpace(canonicalAdminId)
            && await db.Users.AsNoTracking().AnyAsync(u => u.Id == canonicalAdminId, ct)
                ? canonicalAdminId
                : null;

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = "Organisation",
            EntityId = org.Id,
            ActionType = input.Featured ? "OrganisationFeaturedOnLanding" : "OrganisationRemovedFromLanding",
            ActorUserId = validAdminId,
            ActorRole = "PlatformAdmin",
            ActorOrgId = org.Id,
            Summary = input.Featured
                ? $"Enabled public Landing Page showcase for verified contractor {org.TradingName}."
                : $"Removed contractor {org.TradingName} from public Landing Page showcase.",
            OccurredAt = DateTimeOffset.UtcNow,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            orgId = org.Id,
            companyName = org.TradingName,
            businessRegNo = org.BusinessRegNo,
            cidaGrade = org.CidaGrade,
            district = org.LocationSummary,
            verificationState = org.VerificationState,
            featuredOnLanding = org.FeaturedOnLanding
        });
    }

    internal static async Task<IResult> HoldAdminProject(
        string projectId,
        AdminProjectHoldInput? input,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;
        if (input is null || string.IsNullOrWhiteSpace(input.Reason))
        {
            return AdminGovernanceHttp.BadRequest("A governance reason is required to place a project on hold.");
        }

        var pr = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (pr is null) return Results.NotFound();

        if (input.ExpectedRowVersion is > 0 && input.ExpectedRowVersion.Value != pr.RowVersion)
        {
            return Results.Conflict(new
            {
                title = "Stale row version",
                status = 409,
                errorCode = "STALE_ROW_VERSION",
                detail = $"Project modified concurrently (expected rowVersion {pr.RowVersion})."
            });
        }

        if (string.Equals(pr.Status, "Completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pr.Status, "Handover", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pr.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pr.Status, "OnHold", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                title = "Invalid lifecycle transition",
                status = 409,
                errorCode = "INVALID_LIFECYCLE_TRANSITION",
                detail = $"Project in '{pr.Status}' status cannot be placed On Hold."
            });
        }

        var now = DateTimeOffset.UtcNow;
        var prevStatus = pr.Status;
        var adminUser = await ResolveActingAdminUserAsync(httpContext, db, ct);
        var cleanReason = input.Reason.Trim();

        pr.Status = "OnHold";
        pr.UpdatedAt = now;
        pr.RowVersion += 1;

        db.Set<ProjectStatusHistory>().Add(new ProjectStatusHistory
        {
            Id = "psh_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = pr.Id,
            PreviousStatus = prevStatus,
            NewStatus = "OnHold",
            ChangedByUserId = adminUser?.Id ?? actor.UserId.ToString("D"),
            ReasonOrNotes = $"Platform Admin Hold: {cleanReason}",
            CreatedAt = now
        });

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "Project",
            EntityId = pr.Id,
            ActionType = "HoldProject",
            ActorUserId = adminUser?.Id,
            ActorRole = "PlatformAdmin",
            Summary = $"Placed project {pr.ProjectCode} on hold ({prevStatus} -> OnHold).",
            Rationale = cleanReason,
            OccurredAt = now,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);
        return await GetAdminProjectDetail(pr.Id, httpContext, actorFactory, db, ct);
    }

    internal static async Task<IResult> ResumeAdminProject(
        string projectId,
        AdminProjectHoldInput? input,
        HttpContext httpContext,
        ISyntheticActorContextFactory actorFactory,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, error) = AdminGovernanceHttp.ResolveAdminActor(httpContext, actorFactory);
        if (error is not null || actor is null) return error!;
        if (input is null || string.IsNullOrWhiteSpace(input.Reason))
        {
            return AdminGovernanceHttp.BadRequest("A governance reason is required to resume a held project.");
        }

        var pr = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);
        if (pr is null) return Results.NotFound();

        if (input.ExpectedRowVersion is > 0 && input.ExpectedRowVersion.Value != pr.RowVersion)
        {
            return Results.Conflict(new
            {
                title = "Stale row version",
                status = 409,
                errorCode = "STALE_ROW_VERSION",
                detail = $"Project modified concurrently (expected rowVersion {pr.RowVersion})."
            });
        }

        if (!string.Equals(pr.Status, "OnHold", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                title = "Invalid lifecycle transition",
                status = 409,
                errorCode = "INVALID_LIFECYCLE_TRANSITION",
                detail = $"Only OnHold projects can be resumed (current status: '{pr.Status}')."
            });
        }

        var lastHold = await db.Set<ProjectStatusHistory>().AsNoTracking()
            .Where(h => h.ProjectId == pr.Id && h.NewStatus == "OnHold")
            .OrderByDescending(h => h.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var restoredStatus = lastHold is not null
            && !string.IsNullOrWhiteSpace(lastHold.PreviousStatus)
            && !string.Equals(lastHold.PreviousStatus, "OnHold", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(lastHold.PreviousStatus, "Completed", StringComparison.OrdinalIgnoreCase)
            ? lastHold.PreviousStatus
            : "Active";

        var now = DateTimeOffset.UtcNow;
        var adminUser = await ResolveActingAdminUserAsync(httpContext, db, ct);
        var cleanReason = input.Reason.Trim();

        pr.Status = restoredStatus;
        pr.UpdatedAt = now;
        pr.RowVersion += 1;

        db.Set<ProjectStatusHistory>().Add(new ProjectStatusHistory
        {
            Id = "psh_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = pr.Id,
            PreviousStatus = "OnHold",
            NewStatus = restoredStatus,
            ChangedByUserId = adminUser?.Id ?? actor.UserId.ToString("D"),
            ReasonOrNotes = $"Platform Admin Resume: {cleanReason}",
            CreatedAt = now
        });

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "Project",
            EntityId = pr.Id,
            ActionType = "ResumeProject",
            ActorUserId = adminUser?.Id,
            ActorRole = "PlatformAdmin",
            Summary = $"Resumed project {pr.ProjectCode} from hold (OnHold -> {restoredStatus}).",
            Rationale = cleanReason,
            OccurredAt = now,
            RequestId = httpContext.TraceIdentifier
        });

        await db.SaveChangesAsync(ct);
        return await GetAdminProjectDetail(pr.Id, httpContext, actorFactory, db, ct);
    }

    private static string FormatRestrictionRationale(string? policyRef, string reason)
    {
        var cleanRef = string.IsNullOrWhiteSpace(policyRef) ? "POL-GOV-01" : policyRef.Trim();
        var cleanReason = reason.Trim();
        return $"[PolicyRef:{cleanRef}] {cleanReason}";
    }

    private static (string PolicyRef, string Reason) ParseRestrictionRationale(string? stored)
    {
        var raw = stored?.Trim() ?? string.Empty;
        const string prefix = "[PolicyRef:";
        if (raw.StartsWith(prefix, StringComparison.Ordinal))
        {
            var endIdx = raw.IndexOf(']');
            if (endIdx > prefix.Length)
            {
                var policy = raw[prefix.Length..endIdx].Trim();
                var reason = raw[(endIdx + 1)..].Trim();
                return (string.IsNullOrWhiteSpace(policy) ? "POL-GOV-01" : policy, reason);
            }
        }
        return ("POL-GOV-01", raw);
    }

    private static string MapUserCategoryLabel(string raw) => raw switch
    {
        AccountCategories.ContractorPm => "ContractorPM",
        AccountCategories.SiteSupervisor => "SiteSupervisor",
        _ => "ProjectOwner"
    };

    private static string MapProjectLifecycleLabel(string status) => status.Trim().ToUpperInvariant() switch
    {
        "DRAFT" => "Draft",
        "TENDER" or "AGREEMENT_PENDING" => "Tendering",
        "ACTIVE" => "Active",
        "ONHOLD" or "SUSPENDED" => "OnHold",
        "COMPLETED" or "HANDOVER" => "Completed",
        _ => "Draft"
    };

    private static string MapTargetAudienceLabel(string targetRolesJson)
    {
        if (targetRolesJson.Contains("Suspended", StringComparison.OrdinalIgnoreCase))
        {
            return "Suspended Watchlist";
        }
        if (targetRolesJson.Contains("Verified Contractors", StringComparison.OrdinalIgnoreCase)
            || targetRolesJson.Contains("ContractorPm", StringComparison.OrdinalIgnoreCase)
            || targetRolesJson.Contains("ContractorsOnly", StringComparison.OrdinalIgnoreCase))
        {
            return "Verified Contractors";
        }
        if (targetRolesJson.Contains("Project Owners", StringComparison.OrdinalIgnoreCase)
            || targetRolesJson.Contains("OwnersOnly", StringComparison.OrdinalIgnoreCase))
        {
            return "Project Owners";
        }
        return "All Users";
    }
}

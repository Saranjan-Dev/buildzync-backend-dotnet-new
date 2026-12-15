using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildZync.Api.Endpoints.Identity;
using BuildZync.Api.Endpoints.Shared;
using BuildZync.Application.Abstractions;
using BuildZync.Application.Identity;
using BuildZync.Application.Identity.Onboarding;
using BuildZync.Api.Endpoints.Tender;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Commercial;
using BuildZync.Domain.Modules.Execution;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Procurement;
using BuildZync.Domain.Modules.Projects;
using BuildZync.Domain.Modules.Shared;
using BuildZync.Domain.Modules.Tender;
using BuildZync.Domain.Modules.Workforce;
using BuildZync.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BuildZync.Api.Endpoints.Tender;

public sealed record StaffInviteCreateInput(string FullName, string Email, string Role, string[] AssignedProjectIds, string? Phone = null, string? AvatarUrl = null);
public sealed record RevokeStaffInput(string Reason);
public sealed record CreateExpenseInput(string Category, string Description, long AmountLkr, string PaymentMode, string PaidTo, string ExpenseDate, string? MilestoneId = null, string? VendorOrRecipient = null, string? ReceiptNumber = null);
public sealed record CreateClaimInput(string Title, string? ClaimType = null, string? ClaimCategory = null, string? MilestoneId = null, long? BaseAmountLkr = null, long? PlannedBaseCostLkr = null, long? VariationAmountLkr = null, long? VariationExtraCostLkr = null, long? UnforeseenExtraCostLkr = null, string? ExtraCostReason = null, string? SupportingEvidenceTitle = null, bool IsDraft = false);
public sealed record VerifyPaymentInput(long? AmountAcknowledgedLkr = null, long? ActualAmountLkr = null, string? Notes = null, string? VerificationNote = null);
public sealed record CreateVariationInput(string Title, string? Description = null, long? CostImpactLkr = null, int? TimeImpactDays = null, int? ScheduleDays = null, string? Category = null, string? Justification = null, string? RelatedMilestoneId = null, string? SupportingDocumentRef = null, bool IsDraft = false);
public sealed record ContractorChatSendInput(string? BodyText = null, string? Text = null, string? Channel = null, string? ThreadId = null);
public sealed record RegisterSiteWorkerInput(string FullName, string Trade, string? Phone = null, long? DailyRateLkr = null);
public sealed record MarkWorkerAttendanceInput(string WorkerId, string Date, string Status, string? AuditNote = null, string? MilestoneId = null, string? TaskId = null, decimal OvertimeHours = 0m);
public sealed record SettlePayrollInput(string[] ShiftIds, string? PaymentMode = "Cash", string? PaymentDate = null, string? Notes = null);
public sealed record SubmitDailySiteReportInput(string ReportDate, string WeatherCondition, string SummaryOfWork, int LabourHeadcount, string? MachineryOnSite = null, string? DeliveriesReceived = null, string? DelaysOrStoppages = null, string? SafetyIncidents = null, string[]? Photos = null, string? SubmittedByName = null);

/// <summary>
/// PostgreSQL-backed Contractor PM & Site Supervisor endpoints covering dashboard aggregates,
/// projects portfolio, client relationship directory, staff management, active finance, variations,
/// documents, procurement, handover, chat, and daily site operations.
/// </summary>
public static class ContractorOperationsEndpoints
{
    public static IEndpointRouteBuilder MapContractorOperationsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var ops = app.MapGroup("")
            .WithTags("Contractor - Operations")
            .RequireCors("BuildZyncSessionBrowser");

        ops.MapGet("/v1/contractor/dashboard", GetDashboard);
        ops.MapGet("/v1/contractor/projects", ListProjects);
        ops.MapPost("/v1/contractor/projects", CreateContractorProject);
        ops.MapGet("/v1/contractor/projects/{projectId}", GetProjectWorkspace);
        ops.MapPost("/v1/contractor/projects/{projectId}/owner-invite", UpdateProjectOwnerInvite);

        ops.MapGet("/v1/contractor/clients/kpis", GetClientKpis);
        ops.MapGet("/v1/contractor/clients/{clientKey}/finance", GetClientFinance);
        ops.MapGet("/v1/contractor/clients/{clientKey}", GetClientDetail);
        ops.MapGet("/v1/contractor/clients", ListClients);

        ops.MapGet("/v1/contractor/staff", ListStaffDirectory);
        ops.MapPost("/v1/contractor/staff/invitations", InviteStaffMember);
        ops.MapPost("/v1/contractor/staff/invitations/{invitationId}/resend", ResendStaffInvitation);
        ops.MapPost("/v1/contractor/staff/assignments/{assignmentId}/revoke", RevokeStaffAssignment);

        ops.MapGet("/v1/contractor/projects/{projectId}/finance", GetProjectFinance);
        ops.MapPost("/v1/contractor/projects/{projectId}/expenses", LogContractorExpense);
        ops.MapPost("/v1/contractor/projects/{projectId}/payroll/settle", SettleCrewPayroll);
        ops.MapPost("/v1/contractor/payments/{paymentId}/verify", VerifyExternalPayment);

        ops.MapGet("/v1/contractor/projects/{projectId}/variations", ListProjectVariations);
        ops.MapGet("/v1/contractor/projects/{projectId}/documents", ListProjectDocuments);
        ops.MapGet("/v1/contractor/projects/{projectId}/procurement", GetProjectProcurement);
        ops.MapGet("/v1/contractor/projects/{projectId}/handover", GetProjectHandover);
        ops.MapGet("/v1/contractor/projects/{projectId}/chat", ListProjectChat);
        ops.MapPost("/v1/contractor/projects/{projectId}/chat/messages", SendProjectChatMessage);
        ops.MapGet("/v1/contractor/notifications", ListContractorNotifications);
        ops.MapPost("/v1/contractor/notifications/{notificationId}/read", MarkContractorNotificationRead);
        ops.MapPost("/v1/contractor/notifications/read-all", MarkAllContractorNotificationsRead);
        ops.MapGet("/v1/contractor/reports/audit-logs", ListOrgAuditEvents);

        return app;
    }

    private static string NormalizeProjectStatus(string? status)
    {
        var normalized = (status ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "AGREEMENT_PENDING" => "AGREEMENT",
            "" => "ACTIVE",
            _ => normalized
        };
    }

    internal static async Task<(ActorContext? Actor, string? OrgId, IResult? Error)> ResolveContractorAsync(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken ct,
        bool pmOnly = false)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, ct);
        if (!resolved.Authenticated || resolved.Actor is null)
        {
            return (null, null, Results.Unauthorized());
        }
        if (resolved.Actor.Role != ActorRole.ContractorPm && resolved.Actor.Role != ActorRole.SiteSupervisor)
        {
            return (null, null, Results.Forbid());
        }
        if (pmOnly && resolved.Actor.Role != ActorRole.ContractorPm)
        {
            return (null, null, Results.Forbid());
        }

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == resolved.Actor.UserId, ct);
        if (user is null || !string.Equals(user.AccountState, AccountStates.Active, StringComparison.Ordinal))
        {
            return (null, null, Results.Unauthorized());
        }

        var orgId = user.OrganisationId;
        if (string.IsNullOrWhiteSpace(orgId))
        {
            orgId = await db.Organisations.AsNoTracking()
                .Where(o => o.OwnerPmUserId == resolved.Actor.UserId)
                .Select(o => o.Id)
                .FirstOrDefaultAsync(ct);
        }

        return (resolved.Actor, orgId, null);
    }

    internal static async Task<bool> HasProjectAccessAsync(
        BuildZyncDbContext db,
        string projectId,
        string? orgId,
        ActorContext actor,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(orgId)) return false;
        var belongsToOrg = await db.Projects.AsNoTracking()
            .AnyAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct);
        if (!belongsToOrg) return false;

        if (actor.Role == ActorRole.SiteSupervisor)
        {
            var hasStaffGrant = await db.Set<StaffAssignment>().AsNoTracking()
                .AnyAsync(sa => sa.ProjectId == projectId && sa.UserId == actor.UserId && sa.IsActive && sa.RevokedAt == null, ct);
            if (hasStaffGrant) return true;

            return await db.Set<ProjectTask>().AsNoTracking()
                .AnyAsync(t => t.ProjectId == projectId && t.AssignedToUserId == actor.UserId, ct);
        }

        return true;
    }

    private static async Task<IResult> GetDashboard(HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (string.IsNullOrWhiteSpace(orgId))
        {
            return Results.Ok(new
            {
                projects = Array.Empty<object>(),
                ownerLinkedCount = 0,
                awaitingCount = 0,
                openTendersCount = 0,
                pendingAgreementsCount = 0,
                activeStaffCount = 0,
                openIssuesCount = 0,
                actionQueueCount = 0,
                actionQueueItems = Array.Empty<object>()
            });
        }

        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.AwardedContractorOrgId == orgId && (p.Status.ToUpper() == "ACTIVE" || p.Status.ToUpper() == "HANDOVER" || p.Status.ToUpper() == "COMPLETED"))
            .OrderByDescending(p => p.UpdatedAt)
            .ToListAsync(ct);

        if (actor.Role == ActorRole.SiteSupervisor)
        {
            var staffProjIds = await db.Set<StaffAssignment>().AsNoTracking()
                .Where(sa => sa.UserId == actor.UserId && sa.IsActive && sa.RevokedAt == null)
                .Select(sa => sa.ProjectId)
                .ToListAsync(ct);
            var taskProjIds = await db.Set<ProjectTask>().AsNoTracking()
                .Where(t => t.AssignedToUserId == actor.UserId)
                .Select(t => t.ProjectId)
                .ToListAsync(ct);
            var assignedProjIds = staffProjIds.Concat(taskProjIds).ToHashSet(StringComparer.Ordinal);
            projects = projects.Where(p => assignedProjIds.Contains(p.Id)).ToList();
        }

        var projIds = projects.Select(p => p.Id).ToArray();
        var milestones = projIds.Length == 0 ? new List<Milestone>() : await db.Set<Milestone>().AsNoTracking().Where(m => projIds.Contains(m.ProjectId)).ToListAsync(ct);
        var tasks = await db.Set<ProjectTask>().AsNoTracking().Where(t => projIds.Contains(t.ProjectId)).ToListAsync(ct);

        var isSupervisor = actor.Role == ActorRole.SiteSupervisor;
        var todayUtc = DateOnly.FromDateTime(DateTime.UtcNow);
        var openInvitations = isSupervisor
            ? new List<TenderInvitation>()
            : await db.Set<TenderInvitation>().AsNoTracking()
                .Where(i => i.OrgId == orgId
                    && (i.Status == "Invited" || i.Status == "Accepted")
                    && !projIds.Contains(i.ProjectId)
                    && i.SubmissionDeadline >= todayUtc)
                .OrderBy(i => i.SubmissionDeadline)
                .ToListAsync(ct);
        var pendingAgreements = isSupervisor
            ? new List<Agreement>()
            : await db.Set<Agreement>().AsNoTracking()
                .Where(a => a.OrgId == orgId
                    && a.ActivatedAt == null
                    && a.Status != "Activated"
                    && a.Status != "ActiveConfirmed"
                    && a.Status != "Superseded"
                    && a.Status != "Cancelled")
                .OrderByDescending(a => a.UpdatedAt)
                .ToListAsync(ct);
        var pendingPayments = isSupervisor || projIds.Length == 0
            ? new List<ExternalPaymentRecord>()
            : await db.Set<ExternalPaymentRecord>().AsNoTracking()
                .Where(p => projIds.Contains(p.ProjectId)
                    && p.PmVerificationStatus != "Verified"
                    && p.PmVerificationStatus != "Disputed")
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync(ct);

        var openTendersCount = openInvitations.Count;
        var pendingAgreementsCount = pendingAgreements.Count;
        var activeStaffCount = await db.Set<StaffAssignment>().AsNoTracking()
            .CountAsync(sa => sa.OrgId == orgId && sa.IsActive, ct);
        var openIssuesCount = tasks.Count(t => t.OwnerIssueStatus == "Flagged");

        var queueItems = new List<object>();
        foreach (var ag in pendingAgreements.Take(3))
        {
            queueItems.Add(new
            {
                id = $"ag-{ag.Id}",
                title = $"Agreement Pending: LKR {ag.AgreedContractSumMinorUnits / 100.0:N0}",
                subtitle = ag.OwnerSigned
                    ? "Owner confirmed. Confirm to activate project."
                    : "Pending bilateral review and confirmation.",
                actionLabel = "Review Agreement",
                route = "/contractor/tenders",
                tone = "sky",
                icon = "clipboard"
            });
        }
        foreach (var pay in pendingPayments.Take(3))
        {
            queueItems.Add(new
            {
                id = $"pay-{pay.Id}",
                title = "Payment Awaiting Confirmation",
                subtitle = $"Owner sent LKR {pay.AmountPaidMinorUnits / 100.0:N0} ({pay.PaymentRef})",
                actionLabel = "Verify & Acknowledge",
                route = $"/contractor/projects/{pay.ProjectId}",
                queryParams = new { tab = "finance" },
                tone = "orange",
                icon = "finance"
            });
        }
        foreach (var inv in openInvitations.Take(4))
        {
            var isDirect = string.Equals(inv.TenderRefNo, "DIRECT", StringComparison.OrdinalIgnoreCase)
                || inv.TenderTitle.Contains("Direct", StringComparison.OrdinalIgnoreCase);
            queueItems.Add(new
            {
                id = $"inv-{inv.Id}",
                title = isDirect ? $"Direct 1-on-1 Request: {inv.TenderTitle}" : $"Tender Invite: {inv.TenderTitle}",
                subtitle = $"Closes {inv.SubmissionDeadline:dd MMM yyyy}",
                actionLabel = "Respond Now",
                route = $"/contractor/tenders/{inv.Id}",
                tone = "emerald",
                icon = "tender"
            });
        }
        if (openIssuesCount > 0)
        {
            queueItems.Add(new
            {
                id = "issues-flagged",
                title = $"{openIssuesCount} Flagged Site Issue(s)",
                subtitle = "Owner flagged site work requiring contractor review.",
                actionLabel = "Inspect Issues",
                route = "/contractor/projects",
                tone = "orange",
                icon = "alert-triangle"
            });
        }

        var coverUrls = await TenderCoreEndpoints.ResolveProjectCoverUrlsAsync(projIds, http, db, storage, ct);

        var projectDtos = projects.Select(p =>
        {
            var pMilestones = milestones.Where(m => m.ProjectId == p.Id).ToList();
            var pTasks = tasks.Where(t => t.ProjectId == p.Id).ToList();
            var isCompleted = string.Equals(p.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase);
            var progress = ProjectProgressCalculator.Compute(p.Status, pMilestones, pTasks);
            return new
            {
                id = p.Id,
                title = p.Title,
                district = p.District,
                originType = p.OriginType == "ContractorOriginated" ? "ContractorOriginated" : "OwnerProject",
                status = isCompleted ? "Completed" : "Active",
                reportedProgress = (int)Math.Round(progress.ReportedProgress),
                acceptedProgress = (int)Math.Round(progress.AcceptedProgress),
                contractAmount = $"LKR {p.ApprovedContractMinorUnits / 100_000_000.0:0.00}M",
                targetDate = (p.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(6))).ToString("dd MMM yyyy"),
                coverImage = coverUrls.TryGetValue(p.Id, out var dashCover) ? dashCover : null
            };
        }).ToArray();

        return Results.Ok(new
        {
            projects = projectDtos,
            ownerLinkedCount = projects.Count(p => p.OwnerUserId is not null),
            awaitingCount = pendingAgreementsCount,
            openTendersCount,
            pendingAgreementsCount,
            activeStaffCount,
            openIssuesCount,
            actionQueueCount = Math.Max(queueItems.Count, openTendersCount + pendingAgreementsCount + pendingPayments.Count + openIssuesCount),
            actionQueueItems = queueItems
        });
    }

    private static async Task<IResult> ListProjects(HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.Ok(new { items = Array.Empty<object>() });

        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.AwardedContractorOrgId == orgId)
            .OrderByDescending(p => p.UpdatedAt)
            .ToListAsync(ct);

        if (actor.Role == ActorRole.SiteSupervisor)
        {
            var staffAssigned = await db.Set<StaffAssignment>().AsNoTracking()
                .Where(sa => sa.UserId == actor.UserId && sa.IsActive && sa.RevokedAt == null)
                .Select(sa => sa.ProjectId)
                .ToListAsync(ct);
            var taskAssigned = await db.Set<ProjectTask>().AsNoTracking()
                .Where(t => t.AssignedToUserId == actor.UserId)
                .Select(t => t.ProjectId)
                .ToListAsync(ct);
            var assigned = staffAssigned.Concat(taskAssigned).ToHashSet(StringComparer.Ordinal);
            projects = projects.Where(p => assigned.Contains(p.Id)).ToList();
        }

        var ownerIds = projects.Where(p => p.OwnerUserId is not null).Select(p => p.OwnerUserId!).Distinct().ToArray();
        var owners = await db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);
        var projIds = projects.Select(p => p.Id).ToArray();
        var listMilestones = projIds.Length == 0 ? new List<Milestone>() : await db.Set<Milestone>().AsNoTracking().Where(m => projIds.Contains(m.ProjectId)).ToListAsync(ct);
        var tasks = await db.Set<ProjectTask>().AsNoTracking().Where(t => projIds.Contains(t.ProjectId)).ToListAsync(ct);

        var coverUrls = await TenderCoreEndpoints.ResolveProjectCoverUrlsAsync(projIds, http, db, storage, ct);
        var invitesByProj = await PrivateProjectLinkingHelper.LoadLatestInvitesByProjectAsync(db, projIds, ct);

        var items = projects.Select(p =>
        {
            User? owner = p.OwnerUserId is not null && owners.TryGetValue(p.OwnerUserId, out var o) ? o : null;
            invitesByProj.TryGetValue(p.Id, out var invite);
            var pMilestones = listMilestones.Where(m => m.ProjectId == p.Id).ToList();
            var pTasks = tasks.Where(t => t.ProjectId == p.Id).ToList();
            var progress = (int)Math.Round(ProjectProgressCalculator.Compute(p.Status, pMilestones, pTasks).ReportedProgress);
            var normalizedStatus = string.Equals(p.Status, "AGREEMENT_PENDING", StringComparison.OrdinalIgnoreCase)
                ? "AGREEMENT"
                : p.Status.ToUpperInvariant();
            return new
            {
                id = p.Id,
                name = p.Title,
                clientName = owner?.FullName
                    ?? (!string.IsNullOrWhiteSpace(invite?.InvitedOwnerName)
                        ? $"{invite.InvitedOwnerName} (Pending Link)"
                        : p.OriginType == "ContractorOriginated"
                            ? "Owner Link Pending"
                            : "Private Owner"),
                clientContactEmail = owner?.Email ?? invite?.InvitedOwnerEmail ?? string.Empty,
                district = p.District,
                location = p.Location,
                originType = p.OriginType == "ContractorOriginated" ? "ContractorOriginated" : "OwnerProject",
                privateOwnerLinkStatus = p.PrivateOwnerLinkStatus,
                inviteCode = invite?.InviteCode,
                invitedOwnerEmail = invite?.InvitedOwnerEmail,
                status = normalizedStatus,
                contractValueMinorUnits = p.ApprovedContractMinorUnits.ToString(),
                currency = "LKR",
                startDate = (p.StartDate ?? DateOnly.FromDateTime(p.CreatedAt.UtcDateTime)).ToString("yyyy-MM-dd"),
                targetCompletionDate = (p.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(8))).ToString("yyyy-MM-dd"),
                progressPercentage = progress,
                organisationId = orgId,
                coverImageUrl = coverUrls.TryGetValue(p.Id, out var projCover) ? projCover : null
            };
        }).ToArray();

        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetProjectWorkspace(string projectId, HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (!await HasProjectAccessAsync(db, projectId, orgId, actor, ct)) return Results.Forbid();

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct);
        if (project is null) return Results.NotFound();

        var owner = project.OwnerUserId is not null ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == project.OwnerUserId, ct) : null;
        var milestones = await db.Set<Milestone>().AsNoTracking().Where(m => m.ProjectId == projectId).OrderBy(m => m.SequenceOrder).ToListAsync(ct);
        var tasksQuery = db.Set<ProjectTask>().AsNoTracking().Where(t => t.ProjectId == projectId);
        if (actor.Role == ActorRole.SiteSupervisor)
        {
            tasksQuery = tasksQuery.Where(t => t.AssignedToUserId == actor.UserId);
        }
        var tasks = await tasksQuery.OrderBy(t => t.TaskCode).ToListAsync(ct);
        var (users, profiles, fallbackProfile) = await LoadTaskAssigneeProfilesAsync(
            db, http, projectId, tasks.Select(t => t.AssignedToUserId), ct);

        var taskDirectives = await LoadTaskDirectivesAsync(db, projectId, ct);
        var taskVisualChecks = await LoadTaskVisualPrechecksAsync(db, projectId, ct);

        var projectProgress = ProjectProgressCalculator.Compute(project.Status, milestones, tasks);
        var milestoneDtos = milestones.Select(m =>
        {
            var mTasks = tasks.Where(t => t.MilestoneId == m.Id)
                .Select(t => MapProjectTask(t, users, taskDirectives, profiles, fallbackProfile, taskVisualChecks))
                .ToArray();
            projectProgress.ByMilestone.TryGetValue(m.Id, out var msProg);
            var pct = msProg is not null
                ? (int)Math.Round(msProg.ReportedProgress)
                : (m.Status == "Completed" || m.Status == "Accepted" ? 100 : 0);
            return new
            {
                id = m.Id,
                projectId = m.ProjectId,
                title = m.Title,
                phaseName = m.Title,
                orderIndex = m.SequenceOrder,
                targetCompletionDate = m.TargetDate.ToString("yyyy-MM-dd"),
                percentComplete = pct,
                status = m.Status == "Accepted" ? "QualityAccepted" : m.Status,
                tasks = mTasks
            };
        }).ToArray();

        var wsCoverUrls = await TenderCoreEndpoints.ResolveProjectCoverUrlsAsync([project.Id], http, db, storage, ct);
        wsCoverUrls.TryGetValue(project.Id, out var wsCoverUrl);
        var wsInvites = await PrivateProjectLinkingHelper.LoadLatestInvitesByProjectAsync(db, [project.Id], ct);
        wsInvites.TryGetValue(project.Id, out var wsInvite);

        return Results.Ok(new
        {
            project = new
            {
                id = project.Id,
                name = project.Title,
                clientName = owner?.FullName
                    ?? (!string.IsNullOrWhiteSpace(wsInvite?.InvitedOwnerName)
                        ? $"{wsInvite.InvitedOwnerName} (Pending Link)"
                        : project.OriginType == "ContractorOriginated"
                            ? "Owner Link Pending"
                            : "Owner"),
                clientContactEmail = owner?.Email ?? wsInvite?.InvitedOwnerEmail ?? string.Empty,
                district = project.District,
                location = project.Location,
                originType = project.OriginType == "ContractorOriginated" ? "ContractorOriginated" : "OwnerProject",
                privateOwnerLinkStatus = project.PrivateOwnerLinkStatus,
                inviteCode = wsInvite?.InviteCode,
                invitedOwnerEmail = wsInvite?.InvitedOwnerEmail,
                status = NormalizeProjectStatus(project.Status),
                contractValueMinorUnits = project.ApprovedContractMinorUnits.ToString(),
                baselineContractLkr = (project.BaselineBudgetMinorUnits ?? project.ApprovedContractMinorUnits) / 100m,
                durationDays = Math.Max(30, project.RequestedHandoverMonths * 30),
                currency = "LKR",
                startDate = (project.StartDate ?? DateOnly.FromDateTime(project.CreatedAt.UtcDateTime)).ToString("yyyy-MM-dd"),
                targetCompletionDate = (project.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(6))).ToString("yyyy-MM-dd"),
                progressPercentage = (int)Math.Round(projectProgress.ReportedProgress),
                organisationId = orgId ?? string.Empty,
                coverImageUrl = wsCoverUrl
            },
            milestones = milestoneDtos,
            tasks = tasks.Select(t => MapProjectTask(t, users, taskDirectives, profiles, fallbackProfile, taskVisualChecks)).ToArray()
        });
    }

    private static async Task<IResult> ListClients(HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.Ok(new { items = Array.Empty<object>() });

        var filter = http.Request.Query["filter"].FirstOrDefault()?.Trim();
        var search = http.Request.Query["search"].FirstOrDefault()?.Trim();

        var summaries = await BuildClientSummariesAsync(http, db, storage, orgId, ct);
        IEnumerable<InternalClientSummary> filtered = summaries;
        if (string.Equals(filter, "ACTIVE", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(c => c.ActiveCount > 0);
        }
        else if (string.Equals(filter, "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(c => c.CompletedCount > 0);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            filtered = filtered.Where(c =>
                c.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || c.Email.Contains(search, StringComparison.OrdinalIgnoreCase)
                || c.Phone.Contains(search, StringComparison.OrdinalIgnoreCase)
                || c.PrimaryDistrict.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return Results.Ok(new { items = filtered.ToArray() });
    }

    private static async Task<IResult> GetClientDetail(string clientKey, HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.NotFound();

        var summaries = await BuildClientSummariesAsync(http, db, storage, orgId, ct);
        var match = summaries.FirstOrDefault(s => string.Equals(s.Key, clientKey, StringComparison.OrdinalIgnoreCase));
        return match is null ? Results.NotFound() : Results.Ok(match);
    }

    private static async Task<IResult> GetClientKpis(HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        if (string.IsNullOrWhiteSpace(orgId))
        {
            return Results.Ok(new { verifiedClientsCount = 0, activeSitesCount = 0, completedHandoverCount = 0 });
        }

        var summaries = await BuildClientSummariesAsync(http, db, storage, orgId, ct);
        return Results.Ok(new
        {
            verifiedClientsCount = summaries.Count,
            activeSitesCount = summaries.Sum(c => c.ActiveCount),
            completedHandoverCount = summaries.Sum(c => c.CompletedCount)
        });
    }

    private static async Task<IResult> GetClientFinance(string clientKey, HttpContext http, BuildZyncDbContext db, IObjectStorageService storage, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.NotFound();

        var summaries = await BuildClientSummariesAsync(http, db, storage, orgId, ct);
        var match = summaries.FirstOrDefault(s => string.Equals(s.Key, clientKey, StringComparison.OrdinalIgnoreCase));
        if (match is null) return Results.NotFound();

        return Results.Ok(new
        {
            totalContractPortfolioLkr = match.TotalContractLkr,
            verifiedCashReceivedLkr = match.AcknowledgedPaidLkr,
            pendingClaimValueLkr = match.PendingPaymentLkr,
            pendingDecisionsCount = match.PendingDecisionsCount,
            activeProjectsCount = match.ActiveCount,
            totalProjectsCount = match.Projects.Length
        });
    }

    private static async Task<IResult> ListStaffDirectory(HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        if (string.IsNullOrWhiteSpace(orgId))
        {
            return Results.Ok(new { ok = true, supervisors = Array.Empty<object>(), assignments = Array.Empty<object>(), assignableProjects = Array.Empty<object>() });
        }

        var orgProjects = await db.Projects.AsNoTracking().Where(p => p.AwardedContractorOrgId == orgId).ToListAsync(ct);
        var projById = orgProjects.ToDictionary(p => p.Id);
        var staffUsers = await db.Users.AsNoTracking().Where(u => u.OrganisationId == orgId && u.AccountCategory != AccountCategories.ContractorPm).ToListAsync(ct);
        var assignments = await db.Set<StaffAssignment>().AsNoTracking().Where(a => a.OrgId == orgId).ToListAsync(ct);
        var invitations = await db.Set<StaffInvitation>().AsNoTracking().Where(i => i.OrgId == orgId).ToListAsync(ct);

        var supervisors = staffUsers.Select(u =>
        {
            var userAssigns = assignments.Where(a => a.UserId == u.Id && a.IsActive).ToList();
            return new
            {
                id = u.Id,
                fullName = u.FullName,
                email = u.Email,
                phoneNumber = (string?)u.Phone,
                role = u.AccountCategory == AccountCategories.SiteSupervisor ? "SiteSupervisor" : "SiteEngineer",
                status = u.AccountState,
                invitedAt = u.RegisteredAt.ToString("O"),
                expiresAt = u.RegisteredAt.AddDays(7).ToString("O"),
                lastLoginAt = u.LastLoginAt?.ToString("O"),
                assignedProjectIds = userAssigns.Select(a => a.ProjectId).ToArray(),
                assignedProjectNames = userAssigns.Select(a => projById.TryGetValue(a.ProjectId, out var pr) ? pr.Title : a.ProjectId).ToArray(),
                userId = (string?)u.Id,
                avatarUrl = u.AvatarUrl
            };
        }).ToList();

        var seenEmails = new HashSet<string>(
            staffUsers.Select(u => (u.Email ?? string.Empty).Trim()).Where(e => !string.IsNullOrWhiteSpace(e)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var inv in invitations
            .Where(i => i.Status == "Pending" && i.RevokedAt == null)
            .OrderByDescending(i => i.CreatedAt))
        {
            var invEmail = (inv.Email ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(invEmail) && !seenEmails.Add(invEmail))
            {
                continue;
            }
            var invProjIds = StaffInvitation.ParseAssignedProjectIds(inv.AssignedProjectIdsJson).ToArray();
            supervisors.Add(new
            {
                id = inv.Id,
                fullName = inv.FullName,
                email = inv.Email ?? string.Empty,
                phoneNumber = (string?)inv.Phone,
                role = inv.Role,
                status = "InvitationPending",
                invitedAt = inv.CreatedAt.ToString("O"),
                expiresAt = inv.ExpiresAt.ToString("O"),
                lastLoginAt = (string?)null,
                assignedProjectIds = invProjIds,
                assignedProjectNames = invProjIds.Select(pid => projById.TryGetValue(pid, out var pr) ? pr.Title : pid).ToArray(),
                userId = (string?)null,
                avatarUrl = inv.AvatarUrl
            });
        }

        var assignmentDtos = assignments.Select(a => new
        {
            id = a.Id,
            supervisorId = a.UserId,
            projectId = a.ProjectId,
            projectName = projById.TryGetValue(a.ProjectId, out var pr) ? pr.Title : a.ProjectId,
            assignedAt = a.AssignedAt.ToString("O"),
            assignedBy = a.AssignedByUserId,
            isActive = a.IsActive
        }).ToArray();

        return Results.Ok(new
        {
            ok = true,
            supervisors,
            assignments = assignmentDtos,
            assignableProjects = orgProjects.Select(p => new { id = p.Id, title = p.Title, code = p.ProjectCode, district = p.District, status = p.Status }).ToArray()
        });
    }

    private static async Task<IResult> InviteStaffMember(
        HttpContext http,
        BuildZyncDbContext db,
        IOtpNotificationSink otpSink,
        IConfiguration configuration,
        CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.BadRequest(new { ok = false, error = "Organisation not linked." });

        var input = await http.Request.ReadFromJsonAsync<StaffInviteCreateInput>(ct);
        if (input is null || string.IsNullOrWhiteSpace(input.FullName) || string.IsNullOrWhiteSpace(input.Email))
        {
            return Results.BadRequest(new { ok = false, error = "FullName and Email are required." });
        }

        var email = input.Email.Trim().ToLowerInvariant();
        var existingUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email.ToLower() == email, ct);
        if (existingUser is not null)
        {
            var isRevokedSupervisor =
                string.Equals(existingUser.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal)
                && !string.Equals(existingUser.AccountState, AccountStates.Active, StringComparison.Ordinal);
            if (!isRevokedSupervisor)
            {
                var msg = string.Equals(existingUser.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal)
                    ? string.Equals(existingUser.OrganisationId, orgId, StringComparison.Ordinal)
                        ? "This supervisor is already active in your organisation. Assign them directly to the project."
                        : "This supervisor is currently active with another contracting firm. They can accept a new firm invite once released."
                    : "An active BuildZync account with this email already exists.";
                return Results.Conflict(new { ok = false, error = msg });
            }
        }

        var now = DateTimeOffset.UtcNow;
        var existingInvites = await db.Set<StaffInvitation>()
            .Where(i => i.OrgId == orgId && i.Email.ToLower() == email && i.Status == "Pending" && i.RevokedAt == null)
            .ToListAsync(ct);
        if (existingInvites.Any(i => i.ExpiresAt > now))
        {
            return Results.Conflict(new { ok = false, error = "A pending invitation already exists for this work email. Use Resend Invitation if needed." });
        }
        foreach (var staleInvite in existingInvites)
        {
            staleInvite.Status = "Expired";
        }

        var rawToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..16];
        var invite = new StaffInvitation
        {
            Id = "sinv_" + Guid.NewGuid().ToString("N")[..14],
            OrgId = orgId,
            InvitedByUserId = actor.UserId,
            Email = email,
            Phone = input.Phone?.Trim() ?? "+94 77 000 0000",
            Role = input.Role,
            FullName = input.FullName.Trim(),
            Status = "Pending",
            ExpiresAt = now.AddDays(7),
            CreatedAt = now,
            InviteTokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant(),
            AvatarUrl = string.IsNullOrWhiteSpace(input.AvatarUrl) ? null : input.AvatarUrl.Trim(),
            AssignedProjectIdsJson = StaffInvitation.SerializeAssignedProjectIds(input.AssignedProjectIds)
        };
        db.Set<StaffInvitation>().Add(invite);
        await db.SaveChangesAsync(ct);

        var orgName = await db.Organisations.AsNoTracking()
            .Where(o => o.Id == orgId)
            .Select(o => o.TradingName ?? o.LegalName)
            .FirstOrDefaultAsync(ct) ?? "BuildZync Contractor";
        var webBase = (configuration["BuildZync:Urls:ContractorWeb"] ?? "https://app.buildzync.lk").TrimEnd('/');
        var activationUrl = $"{webBase}/auth/staff-invite?token={Uri.EscapeDataString(rawToken)}";
        await otpSink.DeliverStaffInvitationAsync(invite.Email, invite.FullName, orgName, invite.Role, activationUrl, invite.ExpiresAt, ct);

        return Results.Ok(new
        {
            ok = true,
            supervisor = new
            {
                id = invite.Id,
                fullName = invite.FullName,
                email = invite.Email,
                phoneNumber = invite.Phone,
                role = invite.Role,
                status = "InvitationPending",
                invitedAt = invite.CreatedAt.ToString("O"),
                expiresAt = invite.ExpiresAt.ToString("O"),
                assignedProjectIds = input.AssignedProjectIds ?? [],
                assignedProjectNames = Array.Empty<string>()
            },
            assignments = Array.Empty<object>()
        });
    }

    private static async Task<IResult> ResendStaffInvitation(
        string invitationId,
        HttpContext http,
        BuildZyncDbContext db,
        IOtpNotificationSink otpSink,
        IConfiguration configuration,
        CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;

        var inv = await db.Set<StaffInvitation>().FirstOrDefaultAsync(i => i.Id == invitationId && i.OrgId == orgId, ct);
        if (inv is null) return Results.NotFound();

        var rawToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..16];
        inv.InviteTokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();
        inv.ExpiresAt = DateTimeOffset.UtcNow.AddDays(7);
        await db.SaveChangesAsync(ct);

        var orgName = await db.Organisations.AsNoTracking()
            .Where(o => o.Id == orgId)
            .Select(o => o.TradingName ?? o.LegalName)
            .FirstOrDefaultAsync(ct) ?? "BuildZync Contractor";
        var webBase = (configuration["BuildZync:Urls:ContractorWeb"] ?? "https://app.buildzync.lk").TrimEnd('/');
        var activationUrl = $"{webBase}/auth/staff-invite?token={Uri.EscapeDataString(rawToken)}";
        await otpSink.DeliverStaffInvitationAsync(inv.Email, inv.FullName, orgName, inv.Role, activationUrl, inv.ExpiresAt, ct);
        return Results.Ok(new { ok = true });
    }

    private static async Task<IResult> RevokeStaffAssignment(string assignmentId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null) return error!;

        var body = await http.Request.ReadFromJsonAsync<RevokeStaffInput>(ct);
        if (body is null || body.Reason.Trim().Length < 5)
        {
            return Results.BadRequest(new { ok = false, error = "Revocation reason must be at least 5 characters." });
        }

        var row = await db.Set<StaffAssignment>().FirstOrDefaultAsync(a => a.Id == assignmentId && a.OrgId == orgId, ct);
        if (row is null) return Results.NotFound();

        var now = DateTimeOffset.UtcNow;
        row.IsActive = false;
        row.RevokedAt = now;

        // Deactivate project-scoped ProjectMembership & clear open task assignments for the revoked project only
        var memberships = await db.Set<ProjectMembership>()
            .Where(m => m.ProjectId == row.ProjectId && m.UserId == row.UserId && m.Status == "Active")
            .ToListAsync(ct);
        foreach (var membership in memberships)
        {
            membership.Status = "Revoked";
        }

        var openTasks = await db.Set<ProjectTask>()
            .Where(t => t.ProjectId == row.ProjectId
                        && t.AssignedToUserId == row.UserId
                        && t.Status != "Completed"
                        && t.Status != "Accepted")
            .ToListAsync(ct);
        foreach (var task in openTasks)
        {
            task.AssignedToUserId = null;
            task.UpdatedAt = now;
        }

        // Model 1 clean-cut: if this SiteSupervisor has zero remaining active project assignments,
        // deactivate their account (distinct from Admin governance suspension), invalidate tokens/sessions,
        // and revoke organisation membership so they are immediately signed out (and can be re-invited by ContractorPM).
        var hasOtherActiveAssignments = await db.Set<StaffAssignment>()
            .AsNoTracking()
            .AnyAsync(a => a.Id != row.Id && a.UserId == row.UserId && a.IsActive, ct);
        if (!hasOtherActiveAssignments)
        {
            var targetUser = await db.Users.SingleOrDefaultAsync(u => u.Id == row.UserId, ct);
            if (targetUser is not null
                && string.Equals(targetUser.AccountCategory, AccountCategories.SiteSupervisor, StringComparison.Ordinal))
            {
                targetUser.AccountState = AccountStates.Deactivated;
                targetUser.TokenVersion++;

                var activeSessions = await db.Set<AuthSession>()
                    .Where(s => s.UserId == targetUser.Id && s.RevokedAt == null)
                    .ToListAsync(ct);
                foreach (var session in activeSessions)
                {
                    session.RevokedAt = now;
                }

                var orgMemberships = await db.Set<OrganisationMembership>()
                    .Where(m => m.OrgId == orgId && m.UserId == targetUser.Id && m.Status == "Active")
                    .ToListAsync(ct);
                foreach (var orgMem in orgMemberships)
                {
                    orgMem.Status = "Revoked";
                }
            }
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N")[..16],
            EntityType = "StaffAssignment",
            EntityId = row.Id,
            ActionType = "RevokeStaffAccess",
            ActorUserId = actor.UserId,
            ActorRole = "ContractorPm",
            ActorOrgId = orgId,
            ProjectId = row.ProjectId,
            Summary = $"Revoked project assignment for {row.UserId}.",
            Rationale = body.Reason.Trim(),
            OccurredAt = now
        });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { ok = true });
    }

    private static async Task<IResult> GetProjectFinance(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct);
        if (project is null) return Results.Forbid();

        var milestoneRows = await db.Set<Milestone>().AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .OrderBy(m => m.SequenceOrder)
            .ToListAsync(ct);
        var milestones = milestoneRows.ToDictionary(m => m.Id, m => m.Title);
        var claims = await db.Set<MilestoneClaim>().AsNoTracking().Where(c => c.ProjectId == projectId).OrderByDescending(c => c.CreatedAt).ToListAsync(ct);
        var payments = await db.Set<ExternalPaymentRecord>().AsNoTracking().Where(p => p.ProjectId == projectId).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
        var expenses = await db.Set<ContractorExpense>().AsNoTracking().Where(e => e.ProjectId == projectId).OrderByDescending(e => e.CreatedAt).ToListAsync(ct);
        var approvedVariationsMinor = await db.Set<VariationRequest>().AsNoTracking()
            .Where(v => v.ProjectId == projectId && v.Status == "Approved" && v.AppliedToContract)
            .SumAsync(v => v.CostImpactMinorUnits, ct);
        var openPoRows = await db.Set<ExternalPurchaseOrder>().AsNoTracking()
            .Where(po => po.ProjectId == projectId
                         && po.Status != "Closed"
                         && po.Status != "Cancelled"
                         && po.PaymentStatus != "PaidDisbursed")
            .Select(po => new { po.MilestoneId, po.MaterialRequestId, po.TotalAmountMinorUnits })
            .ToListAsync(ct);
        var openPosMinor = openPoRows.Sum(po => po.TotalAmountMinorUnits);
        var openPoReqIds = openPoRows
            .Where(po => string.IsNullOrWhiteSpace(po.MilestoneId) && !string.IsNullOrWhiteSpace(po.MaterialRequestId))
            .Select(po => po.MaterialRequestId!)
            .Distinct()
            .ToArray();
        var reqTaskMilestoneByReqId = openPoReqIds.Length == 0
            ? new Dictionary<string, string>()
            : await (
                from r in db.Set<MaterialRequest>().AsNoTracking()
                join t in db.Set<ProjectTask>().AsNoTracking() on r.TaskId equals t.Id
                where r.ProjectId == projectId && openPoReqIds.Contains(r.Id)
                select new { r.Id, t.MilestoneId }
            ).ToDictionaryAsync(x => x.Id, x => x.MilestoneId, ct);
        var attendance = await db.Set<AttendanceRecord>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.IsPresent && a.PayrollSettledAt == null)
            .OrderByDescending(a => a.Date)
            .ThenByDescending(a => a.CreatedAt)
            .ToListAsync(ct);
        var workers = await db.Set<WorkforceMember>().AsNoTracking().Where(w => w.OrgId == orgId).ToDictionaryAsync(w => w.Id, ct);
        var taskLabels = await db.Set<ProjectTask>().AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .ToDictionaryAsync(t => t.Id, t => string.IsNullOrWhiteSpace(t.TaskCode) ? t.Title : $"{t.TaskCode}: {t.Title}", ct);
        var musters = await db.Set<AttendanceMusterVerification>().AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .ToListAsync(ct);
        var musterByDate = musters
            .GroupBy(m => m.Date)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.VerifiedAt ?? x.CreatedAt).First().VerificationStatus);
        var defaultMilestoneId = milestoneRows
            .OrderBy(m => m.Status == "InProgress" ? 0 : 1)
            .ThenBy(m => m.SequenceOrder)
            .Select(m => m.Id)
            .FirstOrDefault() ?? "ms-general";

        var salaryPoolShifts = attendance.Select(a =>
        {
            workers.TryGetValue(a.WorkforceMemberId, out var w);
            var (_, overtimePayLkr, calculatedWageLkr) = ComputeAttendanceWage(w, a.HoursWorked, a.OvertimeHours);
            var effectiveMsId = !string.IsNullOrWhiteSpace(a.MilestoneId) && milestones.ContainsKey(a.MilestoneId)
                ? a.MilestoneId
                : defaultMilestoneId;
            var effectiveMsTitle = milestones.TryGetValue(effectiveMsId, out var mt) ? mt : "General Site Work";
            var musterStatus = musterByDate.TryGetValue(a.Date, out var mStat) ? mStat : "NotSubmitted";
            var normalizedMusterStatus = musterStatus == "VerifiedLocked" ? "VerifiedLocked"
                : musterStatus == "FlaggedDiscrepancy" ? "FlaggedDiscrepancy"
                : musterStatus == "Pending" ? "PendingVerification"
                : musterStatus;
            return new
            {
                id = a.Id,
                date = a.Date.ToString("yyyy-MM-dd"),
                workerName = w?.FullName ?? "Site Worker",
                trade = w?.TradeType ?? "General",
                milestoneId = effectiveMsId,
                milestoneTitle = effectiveMsTitle,
                taskId = a.TaskId,
                taskTitle = a.TaskId is not null && taskLabels.TryGetValue(a.TaskId, out var tt) ? tt : null,
                shiftHours = (double)a.HoursWorked,
                overtimeHours = (double)a.OvertimeHours,
                overtimePayLkr,
                calculatedWageLkr,
                isMusterVerified = string.Equals(musterStatus, "VerifiedLocked", StringComparison.OrdinalIgnoreCase),
                musterStatus = normalizedMusterStatus
            };
        }).ToArray();

        // ApprovedContractMinorUnits already reflects variations applied to baseline; subtract applied variations to derive original baseline.
        var revisedMinor = project.ApprovedContractMinorUnits > 0
            ? project.ApprovedContractMinorUnits
            : (project.BaselineBudgetMinorUnits ?? 0L) + approvedVariationsMinor;
        var baselineMinor = project.ApprovedContractMinorUnits > 0
            ? Math.Max(0L, revisedMinor - approvedVariationsMinor)
            : (project.BaselineBudgetMinorUnits ?? 0L);

        var agreed = await db.Set<Agreement>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.Status != "Cancelled" && a.Status != "Superseded")
            .OrderByDescending(a => a.AgreementVersion)
            .FirstOrDefaultAsync(ct);
        var retentionPct = agreed?.RetentionPct ?? RetentionPolicyCalculator.DefaultRetentionPct;
        var dlpMonths = agreed?.DefectLiabilityMonths ?? RetentionPolicyCalculator.DefaultDefectLiabilityMonths;
        var handover = await db.Set<DigitalHandover>().AsNoTracking()
            .FirstOrDefaultAsync(h => h.ProjectId == projectId, ct);
        var retentionSummary = RetentionPolicyCalculator.SummarizeProject(retentionPct, dlpMonths, claims, handover?.AcceptedByOwnerAt);

        var openPosByMilestone = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var po in openPoRows)
        {
            var msKey = !string.IsNullOrWhiteSpace(po.MilestoneId) && milestones.ContainsKey(po.MilestoneId)
                ? po.MilestoneId!
                : (!string.IsNullOrWhiteSpace(po.MaterialRequestId)
                   && reqTaskMilestoneByReqId.TryGetValue(po.MaterialRequestId, out var resolvedMs)
                   && milestones.ContainsKey(resolvedMs)
                    ? resolvedMs
                    : defaultMilestoneId);
            openPosByMilestone[msKey] = openPosByMilestone.GetValueOrDefault(msKey) + (po.TotalAmountMinorUnits / 100m);
        }

        var slipAssetIds = payments.Where(p => !string.IsNullOrWhiteSpace(p.SlipFileAssetId)).Select(p => p.SlipFileAssetId!).Distinct().ToArray();
        var slipAssets = slipAssetIds.Length == 0
            ? new Dictionary<string, FileAsset>()
            : await db.Set<FileAsset>().AsNoTracking().Where(a => slipAssetIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);

        return Results.Ok(new
        {
            baselineContractLkr = baselineMinor / 100m,
            approvedVariationsLkr = approvedVariationsMinor / 100m,
            revisedContractValueLkr = revisedMinor / 100m,
            openPosCommitmentLkr = openPosMinor / 100m,
            openPosByMilestone,
            retentionPct = retentionSummary.RetentionPct,
            defectLiabilityMonths = retentionSummary.DefectLiabilityMonths,
            retentionHeldLkr = retentionSummary.TotalRetentionHeldMinorUnits / 100m,
            retentionReleasedLkr = retentionSummary.TotalRetentionReleasedMinorUnits / 100m,
            retentionOutstandingLkr = retentionSummary.RetentionOutstandingMinorUnits / 100m,
            dlpReleaseEligibleAt = retentionSummary.DlpReleaseEligibleAt?.ToString("O"),
            salaryPoolShifts,
            claims = claims.Select(c =>
            {
                var claimPayments = payments.Where(p => p.ClaimId == c.Id).ToList();
                var verifiedMinor = claimPayments.Where(p => p.PmVerificationStatus == "Verified").Sum(p => p.ReceivedAmountMinorUnits ?? p.AmountPaidMinorUnits);
                var brk = RetentionPolicyCalculator.ComputeClaimBreakdown(c.ClaimType, c.TotalClaimedMinorUnits, retentionPct);
                var claimedLkr = brk.GrossAmountMinorUnits / 100m;
                var netPayableLkr = brk.NetPayableMinorUnits / 100m;
                var verifiedLkr = verifiedMinor / 100m;
                var mTitle = c.MilestoneId is not null && milestones.TryGetValue(c.MilestoneId, out var mt) ? mt : "Project Work Stage";
                return new
                {
                    id = c.Id,
                    projectId = c.ProjectId,
                    milestoneId = c.MilestoneId ?? "ms-general",
                    milestoneTitle = mTitle,
                    claimNumber = c.ClaimNumber,
                    claimCategory = c.ClaimType,
                    title = string.Equals(c.ClaimType, "MaterialAdvance", StringComparison.OrdinalIgnoreCase)
                        ? $"Material Full Payment {c.ClaimNumber}"
                        : string.Equals(c.ClaimType, "LabourDraw", StringComparison.OrdinalIgnoreCase)
                            ? $"Milestone Salary Claim {c.ClaimNumber}"
                            : c.VariationAmountMinorUnits > 0 && c.BaseAmountMinorUnits == 0
                                ? $"Variation Extra Claim {c.ClaimNumber}"
                                : $"Interim Valuation {c.ClaimNumber}",
                    supportingEvidenceTitle = $"{c.ClaimNumber} Breakdown & Sign-Off",
                    evidenceFiles = Array.Empty<string>(),
                    claimAmountLkr = claimedLkr,
                    plannedBaseCostLkr = c.BaseAmountMinorUnits / 100m,
                    variationExtraCostLkr = c.VariationAmountMinorUnits / 100m,
                    unforeseenExtraCostLkr = c.UnforeseenAmountMinorUnits / 100m,
                    extraCostReason = string.Equals(c.Status, "Rejected", StringComparison.OrdinalIgnoreCase) ? null : c.RejectionReason,
                    rejectionReason = c.RejectionReason,
                    baseAmountLkr = c.BaseAmountMinorUnits / 100m,
                    variationAmountLkr = c.VariationAmountMinorUnits / 100m,
                    totalAmountLkr = claimedLkr,
                    retentionPct = brk.RetentionPct,
                    retentionHoldbackLkr = brk.RetentionHoldbackMinorUnits / 100m,
                    netPayableLkr,
                    status = c.Status,
                    submittedAt = c.SubmittedAt?.ToString("O") ?? c.CreatedAt.ToString("O"),
                    verifiedAmountLkr = verifiedLkr,
                    outstandingBalanceLkr = Math.Max(0m, netPayableLkr - verifiedLkr),
                    remittances = claimPayments.Select(p => MapRemittanceDto(p, slipAssets)).ToArray()
                };
            }).ToArray(),
            expenses = expenses.Select(e => MapExpenseDto(e, e.MilestoneId)).ToArray()
        });
    }

    internal static async Task<IResult> SubmitMilestoneClaim(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct);
        if (project is null) return Results.Forbid();

        var input = await http.Request.ReadFromJsonAsync<CreateClaimInput>(ct);
        var claimType = !string.IsNullOrWhiteSpace(input?.ClaimCategory) ? input!.ClaimCategory!
            : !string.IsNullOrWhiteSpace(input?.ClaimType) ? input!.ClaimType! : "MilestoneProgress";
        var isRetentionRelease = string.Equals(claimType, "RetentionRelease", StringComparison.OrdinalIgnoreCase);

        if (isRetentionRelease)
        {
            if (ExecutionStatusNormalizer.IsProjectClosed(project.Status))
            {
                var orgStatus = string.IsNullOrWhiteSpace(project.AwardedContractorOrgId)
                    ? null
                    : await db.Organisations.AsNoTracking()
                        .Where(o => o.Id == project.AwardedContractorOrgId)
                        .Select(o => o.AccountStatus)
                        .FirstOrDefaultAsync(ct);
                if (string.Equals(orgStatus, "Suspended", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new { title = "Organisation Suspended", status = 403, detail = "Contractor organisation account is currently suspended." }, statusCode: 403);
                }
            }
            else if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, projectId, ct) is { } blockedRet)
            {
                return blockedRet;
            }
        }
        else if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, projectId, ct) is { } blocked)
        {
            return blocked;
        }

        var baseLkr = input?.PlannedBaseCostLkr ?? input?.BaseAmountLkr ?? 0L;
        var varLkr = input?.VariationExtraCostLkr ?? input?.VariationAmountLkr ?? 0L;
        var unfLkr = input?.UnforeseenExtraCostLkr ?? 0L;
        if (input is null || baseLkr < 0 || varLkr < 0 || unfLkr < 0 || (baseLkr + varLkr + unfLkr) <= 0)
        {
            return Results.BadRequest(new { error = "Claim amounts must be non-negative and total must exceed zero LKR." });
        }

        if ((varLkr > 0 || unfLkr > 0) && string.IsNullOrWhiteSpace(input.ExtraCostReason))
        {
            return Results.BadRequest(new { error = "extraCostReason is required when claiming variation or unforeseen extras." });
        }

        var milestoneId = !string.IsNullOrWhiteSpace(input.MilestoneId)
            && await db.Set<Milestone>().AnyAsync(m => m.Id == input.MilestoneId && m.ProjectId == projectId, ct)
            ? input.MilestoneId
            : null;
        var milestoneTitle = milestoneId is not null
            ? await db.Set<Milestone>().Where(m => m.Id == milestoneId).Select(m => m.Title).FirstOrDefaultAsync(ct) ?? "Project Work Stage"
            : "Project Work Stage";

        var agreed = await db.Set<Agreement>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.Status != "Cancelled" && a.Status != "Superseded")
            .OrderByDescending(a => a.AgreementVersion)
            .FirstOrDefaultAsync(ct);
        var retentionPct = agreed?.RetentionPct ?? RetentionPolicyCalculator.DefaultRetentionPct;
        var dlpMonths = agreed?.DefectLiabilityMonths ?? RetentionPolicyCalculator.DefaultDefectLiabilityMonths;

        var now = DateTimeOffset.UtcNow;

        var grossMinor = (baseLkr + varLkr + unfLkr) * 100L;
        if (string.Equals(claimType, "RetentionRelease", StringComparison.OrdinalIgnoreCase))
        {
            var handover = await db.Set<DigitalHandover>().AsNoTracking()
                .FirstOrDefaultAsync(h => h.ProjectId == projectId, ct);
            if (handover is null || (handover.Status is not ("Accepted" or "Acknowledged" or "AcceptedCompleted")))
            {
                return Results.Conflict(new { error = "Retention release claims require Owner-acknowledged Final Handover." });
            }

            var existingClaims = await db.Set<MilestoneClaim>().AsNoTracking()
                .Where(c => c.ProjectId == projectId)
                .ToListAsync(ct);
            var retSummary = RetentionPolicyCalculator.SummarizeProject(retentionPct, dlpMonths, existingClaims, handover.AcceptedByOwnerAt);
            if (retSummary.DlpReleaseEligibleAt is null || retSummary.DlpReleaseEligibleAt > now)
            {
                return Results.Conflict(new
                {
                    errorCode = "DLP_NOT_EXPIRED",
                    error = $"Retention cannot be released before the {dlpMonths}-month Defect Liability Period expires on {retSummary.DlpReleaseEligibleAt:yyyy-MM-dd}."
                });
            }
            if (grossMinor > retSummary.RetentionOutstandingMinorUnits)
            {
                return Results.BadRequest(new
                {
                    error = $"Retention release claim LKR {grossMinor / 100m:N2} exceeds held retention balance LKR {retSummary.RetentionOutstandingMinorUnits / 100m:N2}."
                });
            }
        }

        if (string.Equals(claimType, "LabourDraw", StringComparison.OrdinalIgnoreCase) && milestoneId is not null)
        {
            var msTasks = await db.Set<ProjectTask>().AsNoTracking()
                .Where(t => t.ProjectId == projectId && t.MilestoneId == milestoneId)
                .ToListAsync(ct);
            var hasWbsProgress = msTasks.Count == 0
                || msTasks.Any(t => t.CompletionPct > 0 || t.SupervisorSignedOff || t.PublishedToOwner || t.OwnerAccepted);
            if (!hasWbsProgress)
            {
                var hasAttendance = await db.Set<AttendanceRecord>().AsNoTracking()
                    .AnyAsync(a => a.ProjectId == projectId && a.IsPresent && (a.MilestoneId == null || a.MilestoneId == milestoneId), ct);
                var hasLockedMuster = await db.Set<AttendanceMusterVerification>().AsNoTracking()
                    .AnyAsync(m => m.ProjectId == projectId && m.VerificationStatus == "VerifiedLocked", ct);
                if (!hasAttendance && !hasLockedMuster)
                {
                    return Results.Conflict(new
                    {
                        error = "At least one WBS task must have progress or workers must have logged daily attendance before requesting a Labour Salary Draw."
                    });
                }
            }

            if (!input.IsDraft && baseLkr > 0)
            {
                var milestoneRowsForGuard = await db.Set<Milestone>().AsNoTracking()
                    .Where(m => m.ProjectId == projectId)
                    .OrderBy(m => m.SequenceOrder)
                    .ToListAsync(ct);
                var validMsIds = milestoneRowsForGuard.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                var defaultMsId = milestoneRowsForGuard
                    .OrderBy(m => m.Status == "InProgress" ? 0 : 1)
                    .ThenBy(m => m.SequenceOrder)
                    .Select(m => m.Id)
                    .FirstOrDefault() ?? "ms-general";

                var unsettledShifts = await db.Set<AttendanceRecord>().AsNoTracking()
                    .Where(a => a.ProjectId == projectId && a.IsPresent && a.PayrollSettledAt == null)
                    .ToListAsync(ct);
                var workerMap = await db.Set<WorkforceMember>().AsNoTracking()
                    .Where(w => w.OrgId == orgId)
                    .ToDictionaryAsync(w => w.Id, ct);

                long unsettledAccruedMinor = 0;
                foreach (var shift in unsettledShifts)
                {
                    var effectiveMsId = !string.IsNullOrWhiteSpace(shift.MilestoneId) && validMsIds.Contains(shift.MilestoneId)
                        ? shift.MilestoneId
                        : defaultMsId;
                    if (!string.Equals(effectiveMsId, milestoneId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    workerMap.TryGetValue(shift.WorkforceMemberId, out var worker);
                    unsettledAccruedMinor += ComputeAttendanceWage(worker, shift.HoursWorked, shift.OvertimeHours).TotalWageMinorUnits;
                }

                var settledLaborMinor = await db.Set<ContractorExpense>().AsNoTracking()
                    .Where(e => e.ProjectId == projectId && e.MilestoneId == milestoneId && e.Category == "Labor")
                    .SumAsync(e => (long?)e.AmountMinorUnits, ct) ?? 0L;

                var totalEarnedSalaryMinor = unsettledAccruedMinor + settledLaborMinor;

                var alreadyClaimedBaseMinor = await db.Set<MilestoneClaim>().AsNoTracking()
                    .Where(c => c.ProjectId == projectId
                        && c.MilestoneId == milestoneId
                        && c.ClaimType == "LabourDraw"
                        && c.Status != "Rejected"
                        && c.Status != "Draft")
                    .SumAsync(c => (long?)c.BaseAmountMinorUnits, ct) ?? 0L;

                if (totalEarnedSalaryMinor > 0)
                {
                    var remainingClaimableBaseMinor = Math.Max(0L, totalEarnedSalaryMinor - alreadyClaimedBaseMinor);
                    var requestedBaseMinor = baseLkr * 100L;
                    if (requestedBaseMinor > remainingClaimableBaseMinor)
                    {
                        var message = remainingClaimableBaseMinor <= 0
                            ? $"Salary for \"{milestoneTitle}\" (LKR {totalEarnedSalaryMinor / 100m:N0}) has already been claimed. Log new attendance shifts before submitting another salary claim."
                            : $"Requested base salary LKR {baseLkr:N0} exceeds remaining unclaimed salary LKR {remainingClaimableBaseMinor / 100m:N0} for \"{milestoneTitle}\".";
                        return Results.Conflict(new
                        {
                            errorCode = "SALARY_ALREADY_CLAIMED",
                            error = message,
                            totalEarnedSalaryLkr = totalEarnedSalaryMinor / 100m,
                            alreadyClaimedSalaryLkr = alreadyClaimedBaseMinor / 100m,
                            remainingClaimableSalaryLkr = remainingClaimableBaseMinor / 100m
                        });
                    }
                }
            }
        }

        var seq = await db.Set<MilestoneClaim>().CountAsync(c => c.ProjectId == projectId, ct) + 1;
        var claimSuffix = (projectId.Length >= 4 ? projectId[^4..] : projectId).ToUpperInvariant();
        string claimNumber;
        do
        {
            claimNumber = $"CLM-{claimSuffix}-{seq:000}";
            seq++;
        }
        while (await db.Set<MilestoneClaim>().AnyAsync(c => c.ProjectId == projectId && c.ClaimNumber == claimNumber, ct));

        var breakdown = RetentionPolicyCalculator.ComputeClaimBreakdown(claimType, grossMinor, retentionPct);
        var row = new MilestoneClaim
        {
            Id = "clm_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = projectId,
            MilestoneId = milestoneId,
            ClaimNumber = claimNumber,
            ClaimType = claimType,
            BaseAmountMinorUnits = baseLkr * 100L,
            VariationAmountMinorUnits = varLkr * 100L,
            UnforeseenAmountMinorUnits = unfLkr * 100L,
            TotalClaimedMinorUnits = grossMinor,
            Status = input.IsDraft ? "Draft" : "Submitted",
            SubmittedAt = input.IsDraft ? null : now,
            CreatedAt = now
        };
        db.Set<MilestoneClaim>().Add(row);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/v1/contractor/projects/{projectId}/claims/{row.Id}", new
        {
            id = row.Id,
            projectId = row.ProjectId,
            milestoneId = row.MilestoneId ?? "ms-general",
            milestoneTitle,
            claimNumber = row.ClaimNumber,
            claimCategory = row.ClaimType,
            title = input.Title,
            supportingEvidenceTitle = input.SupportingEvidenceTitle ?? $"{input.Title} Breakdown & Sign-Off",
            evidenceFiles = Array.Empty<string>(),
            claimAmountLkr = row.TotalClaimedMinorUnits / 100m,
            plannedBaseCostLkr = row.BaseAmountMinorUnits / 100m,
            variationExtraCostLkr = row.VariationAmountMinorUnits / 100m,
            unforeseenExtraCostLkr = row.UnforeseenAmountMinorUnits / 100m,
            extraCostReason = input.ExtraCostReason,
            baseAmountLkr = row.BaseAmountMinorUnits / 100m,
            variationAmountLkr = row.VariationAmountMinorUnits / 100m,
            totalAmountLkr = row.TotalClaimedMinorUnits / 100m,
            retentionPct = breakdown.RetentionPct,
            retentionHoldbackLkr = breakdown.RetentionHoldbackMinorUnits / 100m,
            netPayableLkr = breakdown.NetPayableMinorUnits / 100m,
            status = row.Status,
            submittedAt = row.SubmittedAt?.ToString("O"),
            verifiedAmountLkr = 0m,
            outstandingBalanceLkr = breakdown.NetPayableMinorUnits / 100m,
            remittances = Array.Empty<object>()
        });
    }

    private static async Task<IResult> LogContractorExpense(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null || string.IsNullOrWhiteSpace(orgId)) return error ?? Results.Forbid();
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct)) return Results.Forbid();
        if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, projectId, ct) is { } blocked) return blocked;

        var input = await http.Request.ReadFromJsonAsync<CreateExpenseInput>(ct);
        if (input is null || input.AmountLkr <= 0) return Results.BadRequest();

        var vendor = !string.IsNullOrWhiteSpace(input.VendorOrRecipient) ? input.VendorOrRecipient : input.PaidTo;
        var resolvedMsId = !string.IsNullOrWhiteSpace(input.MilestoneId)
            && await db.Set<Milestone>().AsNoTracking().AnyAsync(m => m.Id == input.MilestoneId && m.ProjectId == projectId, ct)
            ? input.MilestoneId
            : null;
        var row = new ContractorExpense
        {
            Id = "exp_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = projectId,
            MilestoneId = resolvedMsId,
            OrgId = orgId,
            ExpenseDate = DateOnly.TryParse(input.ExpenseDate, out var ed) ? ed : DateOnly.FromDateTime(DateTime.UtcNow),
            Category = string.IsNullOrWhiteSpace(input.Category) ? "Equipment" : input.Category,
            Description = input.Description,
            AmountMinorUnits = input.AmountLkr * 100L,
            PaymentMode = string.IsNullOrWhiteSpace(input.PaymentMode) ? "BankTransfer" : input.PaymentMode,
            PaidTo = string.IsNullOrWhiteSpace(vendor) ? "External Vendor" : vendor.Trim(),
            ReceiptUrl = input.ReceiptNumber,
            LoggedByUserId = actor.UserId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Set<ContractorExpense>().Add(row);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/v1/contractor/projects/{projectId}/expenses/{row.Id}", MapExpenseDto(row, row.MilestoneId));
    }

    private const long DefaultDailyWageMinorUnits = 480000L;

    private static (long TotalWageMinorUnits, decimal OvertimePayLkr, decimal CalculatedWageLkr) ComputeAttendanceWage(
        WorkforceMember? worker,
        decimal hoursWorked,
        decimal overtimeHours)
    {
        var dayWageMinor = worker is { DailyWageMinorUnits: > 0 }
            ? worker.DailyWageMinorUnits
            : DefaultDailyWageMinorUnits;
        var factor = hoursWorked >= 8m ? 1m : hoursWorked > 0m ? 0.5m : 0m;
        if (factor <= 0m)
        {
            return (0L, 0m, 0m);
        }

        var baseMinor = (long)Math.Round(dayWageMinor * factor, MidpointRounding.AwayFromZero);
        var clampedOt = Math.Clamp(overtimeHours, 0m, 8m);
        var otMinor = clampedOt > 0m
            ? (long)Math.Round((dayWageMinor / 8m) * 1.5m * clampedOt, MidpointRounding.AwayFromZero)
            : 0L;
        var totalMinor = baseMinor + otMinor;
        return (totalMinor, Math.Round(otMinor / 100m, 2), Math.Round(totalMinor / 100m, 2));
    }

    private static async Task<IResult> SettleCrewPayroll(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null || string.IsNullOrWhiteSpace(orgId)) return error ?? Results.Forbid();
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct)) return Results.Forbid();
        if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, projectId, ct) is { } blocked) return blocked;

        var input = await http.Request.ReadFromJsonAsync<SettlePayrollInput>(ct);
        var requestedIds = (input?.ShiftIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();
        if (requestedIds.Length == 0)
        {
            return Results.BadRequest(new { error = "Select at least one attendance shift to settle payroll." });
        }

        var shifts = await db.Set<AttendanceRecord>()
            .Where(a => a.ProjectId == projectId && requestedIds.Contains(a.Id))
            .ToListAsync(ct);
        if (shifts.Count != requestedIds.Length)
        {
            return Results.NotFound(new { error = "One or more selected attendance shifts were not found for this project." });
        }
        if (shifts.Any(s => !s.IsPresent || s.HoursWorked <= 0m))
        {
            return Results.BadRequest(new { error = "Only present or half-day attendance shifts can be settled in payroll." });
        }
        if (shifts.Any(s => s.PayrollSettledAt is not null))
        {
            return Results.Conflict(new { error = "One or more selected attendance shifts have already been settled in payroll." });
        }

        var distinctDates = shifts.Select(s => s.Date).Distinct().ToArray();
        var verifiedDates = await db.Set<AttendanceMusterVerification>().AsNoTracking()
            .Where(m => m.ProjectId == projectId && distinctDates.Contains(m.Date) && m.VerificationStatus == "VerifiedLocked")
            .Select(m => m.Date)
            .ToListAsync(ct);
        var verifiedSet = verifiedDates.ToHashSet();
        var unverifiedDates = distinctDates.Where(d => !verifiedSet.Contains(d)).OrderBy(d => d).ToArray();
        if (unverifiedDates.Length > 0)
        {
            var dateList = string.Join(", ", unverifiedDates.Select(d => d.ToString("yyyy-MM-dd")));
            return Results.Conflict(new
            {
                error = $"Morning muster verification (VerifiedLocked) is required before payroll settlement for: {dateList}."
            });
        }

        var workers = await db.Set<WorkforceMember>().AsNoTracking()
            .Where(w => w.OrgId == orgId)
            .ToDictionaryAsync(w => w.Id, ct);
        var milestones = await db.Set<Milestone>().AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .OrderBy(m => m.SequenceOrder)
            .ToListAsync(ct);
        var milestoneMap = milestones.ToDictionary(m => m.Id, m => m.Title);
        var fallbackMilestoneId = milestones
            .OrderBy(m => m.Status == "InProgress" ? 0 : 1)
            .ThenBy(m => m.SequenceOrder)
            .Select(m => m.Id)
            .FirstOrDefault();

        var payDate = DateOnly.TryParse(input?.PaymentDate, out var parsedDate)
            ? parsedDate
            : DateOnly.FromDateTime(DateTime.UtcNow);
        var paymentMode = string.IsNullOrWhiteSpace(input?.PaymentMode) ? "Cash" : input!.PaymentMode!.Trim();
        var now = DateTimeOffset.UtcNow;

        var grouped = shifts.GroupBy(s =>
            !string.IsNullOrWhiteSpace(s.MilestoneId) && milestoneMap.ContainsKey(s.MilestoneId)
                ? s.MilestoneId
                : fallbackMilestoneId);

        var createdExpenses = new List<ContractorExpense>();
        var totalPaidMinor = 0L;
        var settledIds = new List<string>(shifts.Count);

        foreach (var grp in grouped)
        {
            var groupShifts = grp.ToList();
            var groupTotalMinor = 0L;
            foreach (var shift in groupShifts)
            {
                workers.TryGetValue(shift.WorkforceMemberId, out var w);
                var (wageMinor, _, _) = ComputeAttendanceWage(w, shift.HoursWorked, shift.OvertimeHours);
                groupTotalMinor += wageMinor;
            }
            if (groupTotalMinor <= 0L) continue;

            var msTitle = grp.Key is not null && milestoneMap.TryGetValue(grp.Key, out var title)
                ? title
                : "General Site Work";
            var workerCount = groupShifts.Select(s => s.WorkforceMemberId).Distinct().Count();
            var minDate = groupShifts.Min(s => s.Date).ToString("yyyy-MM-dd");
            var maxDate = groupShifts.Max(s => s.Date).ToString("yyyy-MM-dd");
            var dateSpan = minDate == maxDate ? minDate : $"{minDate} to {maxDate}";

            var exp = new ContractorExpense
            {
                Id = "exp_" + Guid.NewGuid().ToString("N")[..14],
                ProjectId = projectId,
                MilestoneId = grp.Key,
                OrgId = orgId,
                ExpenseDate = payDate,
                Category = "Labor",
                Description = $"Crew Payroll ({groupShifts.Count} shifts · {msTitle})",
                AmountMinorUnits = groupTotalMinor,
                PaymentMode = paymentMode,
                PaidTo = $"{workerCount} Site Crew ({dateSpan})",
                ReceiptUrl = string.IsNullOrWhiteSpace(input?.Notes) ? null : input!.Notes!.Trim(),
                LoggedByUserId = actor.UserId,
                CreatedAt = now
            };
            db.Set<ContractorExpense>().Add(exp);
            createdExpenses.Add(exp);
            totalPaidMinor += groupTotalMinor;

            foreach (var shift in groupShifts)
            {
                shift.MilestoneId ??= grp.Key;
                shift.PayrollExpenseId = exp.Id;
                shift.PayrollSettledAt = now;
                shift.SettledByUserId = actor.UserId;
                shift.UpdatedAt = now;
                settledIds.Add(shift.Id);
            }
        }

        if (createdExpenses.Count == 0)
        {
            return Results.BadRequest(new { error = "Calculated payroll amount for selected shifts must exceed zero." });
        }

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            settledShiftIds = settledIds.ToArray(),
            expensesCreated = createdExpenses.Select(e => MapExpenseDto(e, e.MilestoneId)).ToArray(),
            totalPaidLkr = totalPaidMinor / 100m
        });
    }

    private static async Task<IResult> VerifyExternalPayment(string paymentId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null) return error!;

        var pay = await db.Set<ExternalPaymentRecord>().FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (pay is null) return Results.NotFound();
        if (!await db.Projects.AnyAsync(p => p.Id == pay.ProjectId && p.AwardedContractorOrgId == orgId, ct)) return Results.Forbid();
        if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, pay.ProjectId, ct) is { } blocked) return blocked;
        if (string.Equals(pay.PmVerificationStatus, "Verified", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new { error = "This bank remittance has already been verified." });
        }

        var input = await http.Request.ReadFromJsonAsync<VerifyPaymentInput>(ct);
        var ackLkr = input?.ActualAmountLkr ?? input?.AmountAcknowledgedLkr ?? (pay.AmountPaidMinorUnits / 100L);
        if (ackLkr <= 0 || ackLkr * 100L > pay.AmountPaidMinorUnits)
        {
            return Results.BadRequest(new { error = "Verified amount must be positive and cannot exceed sent amount." });
        }

        var now = DateTimeOffset.UtcNow;
        pay.PmVerificationStatus = "Verified";
        pay.VerifiedByPmUserId = actor.UserId;
        pay.VerifiedAt = now;
        pay.ReconciledAt = now;
        pay.ReceivedAmountMinorUnits = ackLkr * 100L;
        pay.RowVersion += 1;
        if (!string.IsNullOrWhiteSpace(input?.VerificationNote ?? input?.Notes))
        {
            pay.Notes = (input?.VerificationNote ?? input?.Notes)!.Trim();
        }

        var claim = await db.Set<MilestoneClaim>().FirstOrDefaultAsync(c => c.Id == pay.ClaimId, ct);
        if (claim is not null)
        {
            var agreed = await db.Set<Agreement>().AsNoTracking()
                .Where(a => a.ProjectId == pay.ProjectId && a.Status != "Cancelled" && a.Status != "Superseded")
                .OrderByDescending(a => a.AgreementVersion)
                .FirstOrDefaultAsync(ct);
            var retentionPct = agreed?.RetentionPct ?? RetentionPolicyCalculator.DefaultRetentionPct;
            var claimBreakdown = RetentionPolicyCalculator.ComputeClaimBreakdown(claim.ClaimType, claim.TotalClaimedMinorUnits, retentionPct);

            var claimPays = await db.Set<ExternalPaymentRecord>()
                .AsNoTracking()
                .Where(p => p.ClaimId == claim.Id)
                .ToListAsync(ct);
            var allVerifiedMinor = claimPays.Sum(p =>
                p.Id == pay.Id
                    ? (pay.ReceivedAmountMinorUnits ?? pay.AmountPaidMinorUnits)
                    : (p.PmVerificationStatus == "Verified" ? (p.ReceivedAmountMinorUnits ?? p.AmountPaidMinorUnits) : 0L));
            claim.Status = allVerifiedMinor >= claimBreakdown.NetPayableMinorUnits ? "PaidAcknowledged" : "PartiallyPaid";
            claim.RowVersion += 1;
        }

        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == pay.ProjectId, ct);
        if (project is not null)
        {
            var projectPays = await db.Set<ExternalPaymentRecord>()
                .AsNoTracking()
                .Where(p => p.ProjectId == pay.ProjectId)
                .ToListAsync(ct);
            project.TotalPaidMinorUnits = projectPays.Sum(p =>
                p.Id == pay.Id
                    ? (pay.ReceivedAmountMinorUnits ?? pay.AmountPaidMinorUnits)
                    : (p.PmVerificationStatus == "Verified" ? (p.ReceivedAmountMinorUnits ?? p.AmountPaidMinorUnits) : 0L));
            project.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(MapRemittanceDto(pay));
    }

    private static async Task<IResult> ListProjectVariations(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null) return error!;
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct);
        if (project is null) return Results.Forbid();

        var rows = await db.Set<VariationRequest>().AsNoTracking().Where(v => v.ProjectId == projectId).OrderByDescending(v => v.CreatedAt).ToListAsync(ct);
        var varIds = rows.Select(r => r.Id).ToArray();
        var lines = varIds.Length == 0
            ? new List<VariationLineItem>()
            : await db.Set<VariationLineItem>().AsNoTracking().Where(l => varIds.Contains(l.VariationId)).ToListAsync(ct);

        var appliedVariationsMinor = rows.Where(v => v.Status == "Approved" && v.AppliedToContract).Sum(v => v.CostImpactMinorUnits);
        var originalContractMinor = project.ApprovedContractMinorUnits > 0
            ? Math.Max(0L, project.ApprovedContractMinorUnits - appliedVariationsMinor)
            : (project.BaselineBudgetMinorUnits ?? 0L);

        var items = rows.Select(v => MapVariationOrderDto(v, lines.Where(l => l.VariationId == v.Id).ToArray())).ToArray();
        return Results.Ok(new
        {
            originalContractValueLkr = originalContractMinor / 100m,
            originalDurationDays = Math.Max(30, project.RequestedHandoverMonths * 30),
            originalTargetCompletionDate = (project.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(6))).ToString("yyyy-MM-dd"),
            items
        });
    }

    internal static async Task<IResult> CreateProjectVariation(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null) return error!;
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct)) return Results.Forbid();
        if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, projectId, ct, allowDuringHandover: false) is { } blocked) return blocked;

        var input = await http.Request.ReadFromJsonAsync<CreateVariationInput>(ct);
        if (input is null || string.IsNullOrWhiteSpace(input.Title)) return Results.BadRequest();

        var count = await db.Set<VariationRequest>().CountAsync(v => v.ProjectId == projectId, ct);
        var suffix = projectId.Length >= 4
            ? projectId[^4..].ToUpperInvariant()
            : projectId.ToUpperInvariant();
        var seq = count + 1;
        string requestCode;
        do
        {
            requestCode = $"VAR-{suffix}-{seq:000}";
            seq++;
        }
        while (await db.Set<VariationRequest>().AnyAsync(v => v.RequestCode == requestCode, ct));

        var costLkr = input.CostImpactLkr ?? 0L;
        var days = input.ScheduleDays ?? input.TimeImpactDays ?? 0;
        var desc = !string.IsNullOrWhiteSpace(input.Justification) ? input.Justification : (input.Description ?? input.Title);
        var row = new VariationRequest
        {
            Id = "var_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = projectId,
            RelatedMilestoneId = string.IsNullOrWhiteSpace(input.RelatedMilestoneId) ? null : input.RelatedMilestoneId.Trim(),
            RequestCode = requestCode,
            Title = input.Title.Trim(),
            Description = desc.Trim(),
            CostImpactMinorUnits = costLkr * 100L,
            TimeImpactDays = days,
            InitiatorRole = "ContractorPM",
            InitiatorUserId = actor.UserId,
            Status = input.IsDraft ? "Draft" : "Submitted",
            OwnerApprovalStatus = "Pending",
            ContractorApprovalStatus = "Approved",
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Set<VariationRequest>().Add(row);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/v1/contractor/projects/{projectId}/variations/{row.Id}", MapVariationOrderDto(row, []));
    }

    private static async Task<IResult> ListProjectDocuments(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (!await HasProjectAccessAsync(db, projectId, orgId, actor, ct)) return Results.Forbid();

        var items = await BuildProjectDocumentDtosAsync(db, projectId, actor.Role == ActorRole.SiteSupervisor, ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetProjectProcurement(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.Forbid();
        if (!await HasProjectAccessAsync(db, projectId, orgId, actor, ct)) return Results.Forbid();

        var isSupervisor = actor.Role == ActorRole.SiteSupervisor;
        var vendors = await db.Set<ExternalVendor>().AsNoTracking().Where(v => v.OrgId == orgId).ToListAsync(ct);
        var requests = await db.Set<MaterialRequest>().AsNoTracking().Where(r => r.ProjectId == projectId).OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        var pos = await db.Set<ExternalPurchaseOrder>().AsNoTracking().Where(p => p.ProjectId == projectId).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
        var receipts = await db.Set<MaterialReceipt>().AsNoTracking().Where(r => r.ProjectId == projectId).OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        var tasks = await db.Set<ProjectTask>().AsNoTracking().Where(t => t.ProjectId == projectId).ToDictionaryAsync(t => t.Id, ct);
        var milestones = await db.Set<Milestone>().AsNoTracking().Where(m => m.ProjectId == projectId).ToDictionaryAsync(m => m.Id, m => m.Title, ct);
        var linkedClaimIds = requests
            .Where(r => !string.IsNullOrWhiteSpace(r.LinkedClaimId))
            .Select(r => r.LinkedClaimId!)
            .Distinct()
            .ToArray();
        var claimsById = linkedClaimIds.Length == 0
            ? new Dictionary<string, MilestoneClaim>()
            : await db.Set<MilestoneClaim>().AsNoTracking()
                .Where(c => c.ProjectId == projectId && linkedClaimIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, ct);
        var claimStatuses = claimsById.ToDictionary(kv => kv.Key, kv => kv.Value.Status);
        var claimAmountsLkr = isSupervisor
            ? new Dictionary<string, decimal>()
            : claimsById.ToDictionary(kv => kv.Key, kv => kv.Value.TotalClaimedMinorUnits / 100m);
        var claimPayments = (isSupervisor || linkedClaimIds.Length == 0)
            ? new List<ExternalPaymentRecord>()
            : await db.Set<ExternalPaymentRecord>().AsNoTracking()
                .Where(p => p.ProjectId == projectId && linkedClaimIds.Contains(p.ClaimId))
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync(ct);
        var procSlipAssetIds = claimPayments
            .Where(p => !string.IsNullOrWhiteSpace(p.SlipFileAssetId))
            .Select(p => p.SlipFileAssetId!)
            .Distinct()
            .ToArray();
        var procSlipAssets = procSlipAssetIds.Length == 0
            ? new Dictionary<string, FileAsset>()
            : await db.Set<FileAsset>().AsNoTracking()
                .Where(a => procSlipAssetIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, ct);
        var claimRemittances = claimPayments
            .GroupBy(p => p.ClaimId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var picked = g.FirstOrDefault(p => p.PmVerificationStatus != "Verified") ?? g.First();
                    return MapRemittanceDto(picked, procSlipAssets);
                });
        var decisions = await db.Set<OwnerDecisionItem>().AsNoTracking().Where(d => d.ProjectId == projectId).OrderByDescending(d => d.CreatedAt).ToListAsync(ct);
        var decisionIds = decisions.Select(d => d.Id).ToArray();
        var decisionOptions = decisionIds.Length == 0
            ? new List<DecisionOption>()
            : await db.Set<DecisionOption>().AsNoTracking().Where(o => decisionIds.Contains(o.DecisionItemId)).OrderBy(o => o.CreatedAt).ToListAsync(ct);

        var userIds = requests.Select(r => r.RequestedByUserId).Concat(pos.Select(p => p.IssuedByUserId)).Concat(receipts.Select(rc => rc.GateKeeperUserId)).Distinct().ToArray();
        var users = userIds.Length == 0
            ? new Dictionary<string, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var vendorLookup = vendors.ToDictionary(v => v.Id, v => v.VendorName);
        var poLookup = pos.ToDictionary(p => p.Id);

        var mappedRequests = requests.Select(r => MapMaterialRequestDto(r, users, tasks, milestones, claimStatuses, claimAmountsLkr, claimRemittances)).ToArray();
        var mappedPos = pos.Select(po => MapPurchaseOrderDto(po, vendorLookup, users, receipts, isSupervisor, milestones)).ToArray();
        var mappedReceipts = receipts.Select(rc => MapMaterialReceiptDto(rc, poLookup, users)).ToArray();
        var mappedDecisions = decisions.Select(d =>
        {
            var opts = decisionOptions.Where(o => o.DecisionItemId == d.Id).ToList();
            var chosen = opts.FirstOrDefault(o => o.Id == d.SelectedOptionId || o.IsSelected);
            return new
            {
                id = d.Id,
                projectId = d.ProjectId,
                decisionCode = d.DecisionCode,
                title = d.Title,
                description = d.Description,
                category = d.Category,
                milestoneId = d.MilestoneId,
                milestoneTitle = d.MilestoneId is not null && milestones.TryGetValue(d.MilestoneId, out var mt) ? mt : null,
                dueDate = d.DueDate.ToString("yyyy-MM-dd"),
                status = d.Status,
                selectedOptionId = d.SelectedOptionId,
                selectedOptionName = chosen is not null ? $"{chosen.Brand} · {chosen.OptionName}" : null,
                ownerChoiceNote = d.OwnerChoiceNote,
                costImpactLkr = isSupervisor ? 0m : d.CostImpactMinorUnits / 100m,
                decisionMadeAt = d.DecisionMadeAt?.ToString("O"),
                createdAt = d.CreatedAt.ToString("O"),
                options = opts.Select(o => new
                {
                    id = o.Id,
                    optionName = o.OptionName,
                    brand = o.Brand,
                    supplierName = isSupervisor ? null : o.SupplierName,
                    unitCostImpactLkr = isSupervisor ? 0m : o.UnitCostImpactMinorUnits / 100m,
                    imageUrl = o.ImageUrl,
                    description = o.Description,
                    isRecommended = o.IsRecommended,
                    isSelected = o.IsSelected || o.Id == d.SelectedOptionId
                }).ToArray()
            };
        }).ToArray();
        var mappedVendors = vendors.Select(v => new
        {
            id = v.Id,
            orgId = v.OrgId,
            name = v.VendorName,
            vendorName = v.VendorName,
            contactPerson = v.ContactPerson,
            phone = v.Phone,
            email = v.Email,
            specialty = v.Category,
            rating = v.Rating
        }).ToArray();

        return Results.Ok(new
        {
            vendors = mappedVendors,
            requests = mappedRequests,
            materialRequests = mappedRequests,
            purchaseOrders = mappedPos,
            materialReceipts = mappedReceipts,
            decisions = mappedDecisions
        });
    }

    private static async Task<IResult> GetProjectHandover(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (!await HasProjectAccessAsync(db, projectId, orgId, actor, ct)) return Results.Forbid();

        var (milestonesCompleted, completedMilestonesCount, totalMilestonesCount) = await GetMilestoneCompletionGateAsync(db, projectId, ct);
        var handover = await db.Set<DigitalHandover>().AsNoTracking().FirstOrDefaultAsync(h => h.ProjectId == projectId, ct);
        var packages = await BuildHandoverPackagesAsync(db, projectId, handover, ct);
        return Results.Ok(new
        {
            handover,
            packages,
            milestonesCompleted,
            completedMilestonesCount,
            totalMilestonesCount
        });
    }

    internal static async Task<(bool AllAccepted, int CompletedCount, int TotalCount)> GetMilestoneCompletionGateAsync(
        BuildZyncDbContext db,
        string projectId,
        CancellationToken ct)
    {
        var milestones = await db.Set<Milestone>().AsNoTracking()
            .Where(m => m.ProjectId == projectId)
            .ToListAsync(ct);
        if (milestones.Count == 0)
            return (false, 0, 0);

        var tasks = await db.Set<ProjectTask>().AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .ToListAsync(ct);

        var completedCount = 0;
        foreach (var m in milestones)
        {
            var msTasks = tasks.Where(t => t.MilestoneId == m.Id).ToList();
            var msDone = msTasks.Count > 0
                ? msTasks.All(t => t.OwnerAccepted && t.OwnerIssueStatus != "Flagged" && t.OwnerIssueStatus != "Open")
                : (string.Equals(m.Status, "Accepted", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(m.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(m.Status, "CompletedAccepted", StringComparison.OrdinalIgnoreCase));
            if (msDone) completedCount++;
        }

        return (completedCount == milestones.Count, completedCount, milestones.Count);
    }

    private static async Task<IResult> ListProjectChat(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (!await HasProjectAccessAsync(db, projectId, orgId, actor, ct)) return Results.Forbid();

        var isSupervisor = actor.Role == ActorRole.SiteSupervisor;
        var threads = await db.Set<ProjectChatThread>().AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync(ct);
        var visibleThreads = isSupervisor
            ? threads.Where(t => string.Equals(t.Visibility, "InternalTeam", StringComparison.OrdinalIgnoreCase)).ToList()
            : threads;
        var threadLookup = visibleThreads.ToDictionary(t => t.Id);

        var messages = await db.Set<ProjectChatMessage>().AsNoTracking().Where(m => m.ProjectId == projectId).OrderBy(m => m.SentAt).ToListAsync(ct);
        var filteredMsgs = messages.Where(m => threadLookup.ContainsKey(m.ThreadId)).ToList();

        var senderIds = filteredMsgs.Select(m => m.SenderUserId).Distinct().ToArray();
        var users = await db.Users.AsNoTracking().Where(u => senderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);

        var mappedItems = filteredMsgs.Select(m => MapChatMessageDto(m, threadLookup[m.ThreadId], users)).ToArray();
        return Results.Ok(new { items = mappedItems, threads = visibleThreads, messages = filteredMsgs });
    }

    private static async Task<IResult> SendProjectChatMessage(string projectId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;
        if (!await HasProjectAccessAsync(db, projectId, orgId, actor, ct)) return Results.Forbid();
        if (await ActiveProjectExecutionGuard.EnsureProjectActiveAsync(db, projectId, ct) is { } blocked) return blocked;

        var input = await http.Request.ReadFromJsonAsync<ContractorChatSendInput>(ct);
        var bodyText = (!string.IsNullOrWhiteSpace(input?.Text) ? input!.Text : input?.BodyText)?.Trim();
        if (input is null || string.IsNullOrWhiteSpace(bodyText)) return Results.BadRequest();

        var channel = string.Equals(input.Channel, "InternalTeam", StringComparison.OrdinalIgnoreCase)
            ? "InternalTeam"
            : "OwnerContractor";
        if (actor.Role == ActorRole.SiteSupervisor && channel == "OwnerContractor")
        {
            return Results.Forbid();
        }

        var targetVisibility = channel == "InternalTeam" ? "InternalTeam" : "OwnerAndPm";
        var targetKind = channel == "InternalTeam" ? "InternalSite" : "ProjectGeneral";

        ProjectChatThread? thread = null;
        if (!string.IsNullOrWhiteSpace(input.ThreadId))
        {
            thread = await db.Set<ProjectChatThread>().FirstOrDefaultAsync(t => t.Id == input.ThreadId && t.ProjectId == projectId, ct);
        }
        thread ??= await db.Set<ProjectChatThread>().FirstOrDefaultAsync(t => t.ProjectId == projectId && t.Visibility == targetVisibility, ct);
        if (thread is null)
        {
            thread = new ProjectChatThread
            {
                Id = "thr_" + Guid.NewGuid().ToString("N")[..12],
                ProjectId = projectId,
                ThreadKind = targetKind,
                Visibility = targetVisibility,
                CreatedByUserId = actor.UserId,
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.Set<ProjectChatThread>().Add(thread);
        }

        var msg = new ProjectChatMessage
        {
            Id = "msg_" + Guid.NewGuid().ToString("N")[..14],
            ThreadId = thread.Id,
            ProjectId = projectId,
            SenderUserId = actor.UserId,
            BodyText = bodyText,
            SourceLocale = "en",
            SentAt = DateTimeOffset.UtcNow
        };
        db.Set<ProjectChatMessage>().Add(msg);
        await db.SaveChangesAsync(ct);

        var sender = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actor.UserId, ct);
        var users = sender is null ? new Dictionary<string, User>() : new Dictionary<string, User> { [sender.Id] = sender };
        return Results.Created($"/v1/contractor/projects/{projectId}/chat/{msg.Id}", MapChatMessageDto(msg, thread, users));
    }

    private static async Task<IResult> ListContractorNotifications(HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, _, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;

        var isSupervisor = actor.Role == ActorRole.SiteSupervisor;
        var rows = await db.Set<Notification>().AsNoTracking()
            .Where(n => n.RecipientUserId == actor.UserId
                && n.Category != "ChatOutbox"
                && n.Category != "AnnouncementDelivery")
            .OrderByDescending(n => n.CreatedAt)
            .Take(50)
            .ToListAsync(ct);

        var items = rows.Select(n =>
        {
            var route = n.DeepLinkRoute ?? (isSupervisor ? "/supervisor/dashboard" : "/contractor/dashboard");
            if (!isSupervisor)
            {
                if (route.StartsWith("/tenders/", StringComparison.OrdinalIgnoreCase) || route.Equals("/tenders", StringComparison.OrdinalIgnoreCase))
                {
                    route = "/contractor/tenders";
                }
                else if (route.StartsWith("/projects/", StringComparison.OrdinalIgnoreCase))
                {
                    route = "/contractor" + route;
                }
            }
            if (isSupervisor && (route.Contains("finance", StringComparison.OrdinalIgnoreCase)
                || route.Contains("variation", StringComparison.OrdinalIgnoreCase)
                || route.Contains("tenders", StringComparison.OrdinalIgnoreCase)
                || route.Contains("agreements", StringComparison.OrdinalIgnoreCase)))
            {
                route = string.IsNullOrWhiteSpace(n.ProjectId)
                    ? "/supervisor/dashboard"
                    : $"/supervisor/sites/{n.ProjectId}?tab=tasks";
            }

            return new
            {
                id = n.Id,
                recipientUserId = n.RecipientUserId,
                targetRole = isSupervisor ? "SiteSupervisor" : "ContractorPM",
                projectId = n.ProjectId,
                title = n.Title,
                message = n.Body,
                time = n.CreatedAt.ToString("g"),
                timestamp = n.CreatedAt.ToString("O"),
                category = n.Category,
                isRead = n.IsRead,
                route,
                targetEntityId = n.SourceEntityId
            };
        }).ToArray();

        return Results.Ok(new { items, unreadCount = items.Count(i => !i.isRead) });
    }

    private static async Task<IResult> MarkContractorNotificationRead(string notificationId, HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, _, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;

        var n = await db.Set<Notification>().FirstOrDefaultAsync(x => x.Id == notificationId && x.RecipientUserId == actor.UserId, ct);
        if (n is null) return Results.NotFound();

        n.IsRead = true;
        n.ReadAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { ok = true, id = n.Id, isRead = n.IsRead });
    }

    private static async Task<IResult> MarkAllContractorNotificationsRead(HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (actor, _, error) = await ResolveContractorAsync(http, db, ct);
        if (error is not null || actor is null) return error!;

        var unread = await db.Set<Notification>().Where(x => x.RecipientUserId == actor.UserId && !x.IsRead).ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var n in unread)
        {
            n.IsRead = true;
            n.ReadAt = now;
        }
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { ok = true, updatedCount = unread.Count });
    }

    internal static object MapRemittanceDto(ExternalPaymentRecord p) => MapRemittanceDto(p, null);

    internal static object MapRemittanceDto(ExternalPaymentRecord p, Dictionary<string, FileAsset>? slipAssets)
    {
        var asset = slipAssets is not null && !string.IsNullOrWhiteSpace(p.SlipFileAssetId) && slipAssets.TryGetValue(p.SlipFileAssetId, out var sa)
            ? sa
            : null;
        var receiptFileName = asset?.ObjectKey.Split('/').LastOrDefault()
            ?? (!string.IsNullOrWhiteSpace(p.SlipImageUrl) && !p.SlipImageUrl.StartsWith("/") && !p.SlipImageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? p.SlipImageUrl
                : null);
        return new
        {
            id = p.Id,
            claimId = p.ClaimId,
            projectId = p.ProjectId,
            referenceNumber = p.PaymentRef,
            paymentMethod = p.PaymentMethod,
            bankName = p.BankName,
            amountSentLkr = p.AmountPaidMinorUnits / 100m,
            dateSent = p.PaymentDate.ToString("yyyy-MM-dd"),
            slipUrl = p.SlipImageUrl,
            slipFileAssetId = p.SlipFileAssetId,
            slipFileName = receiptFileName ?? (string.IsNullOrWhiteSpace(p.SlipImageUrl) ? null : $"{p.PaymentRef}_Receipt"),
            receiptFileName,
            receiptMimeType = asset?.MimeType,
            contractorAcknowledged = p.PmVerificationStatus == "Verified",
            amountAcknowledgedLkr = p.PmVerificationStatus == "Verified" ? (p.ReceivedAmountMinorUnits ?? p.AmountPaidMinorUnits) / 100m : (decimal?)null,
            acknowledgedAt = p.VerifiedAt?.ToString("O"),
            acknowledgedByName = p.VerifiedByPmUserId,
            verifiedAt = p.VerifiedAt?.ToString("O"),
            isDiscrepancy = p.PmVerificationStatus == "Disputed" || (p.ReceivedAmountMinorUnits is not null && p.ReceivedAmountMinorUnits < p.AmountPaidMinorUnits),
            disputeNotes = p.Notes,
            officialReceiptNumber = p.PmVerificationStatus == "Verified" ? $"REC-{p.PaymentRef}" : null
        };
    }

    internal static object MapExpenseDto(ContractorExpense e, string? milestoneId = null) => new
    {
        id = e.Id,
        projectId = e.ProjectId,
        milestoneId = e.MilestoneId ?? milestoneId ?? "ms-general",
        date = e.ExpenseDate.ToString("yyyy-MM-dd"),
        category = e.Category,
        description = e.Description,
        vendorOrRecipient = e.PaidTo,
        paidTo = e.PaidTo,
        amountLkr = e.AmountMinorUnits / 100m,
        paymentMode = e.PaymentMode,
        receiptNumber = e.ReceiptUrl ?? e.Id,
        isPaid = true
    };

    internal static object MapVariationOrderDto(VariationRequest v, VariationLineItem[] lines)
    {
        var costLkr = v.CostImpactMinorUnits / 100m;
        var originRole = v.InitiatorRole.Equals("Owner", StringComparison.OrdinalIgnoreCase) ? "Owner" : "ContractorPM";
        var status = v.Status switch
        {
            "PendingOwner" => "Submitted",
            "RevisionRequested" => "Returned",
            _ => v.Status
        };
        return new
        {
            id = v.Id,
            projectId = v.ProjectId,
            relatedMilestoneId = v.RelatedMilestoneId,
            voNumber = v.RequestCode,
            title = v.Title,
            description = v.Description,
            reason = v.Description,
            category = "ClientUpgrade",
            originRole,
            status,
            currentVersion = (int)Math.Max(1, v.RowVersion),
            assessedCostImpactLkr = costLkr,
            assessedScheduleDays = v.TimeImpactDays,
            costImpactMinorUnits = v.CostImpactMinorUnits,
            timeImpactDays = v.TimeImpactDays,
            breakdownItems = lines.Select(l => new { category = "Materials", amountLkr = l.AmountMinorUnits / 100m, description = l.ItemDescription }).ToArray(),
            contractorNotes = v.Description,
            ownerDecisionNotes = v.RejectionReason,
            appliedToBaseline = v.AppliedToContract,
            appliedToContract = v.AppliedToContract,
            appliedAt = v.ApprovedAt?.ToString("O"),
            createdAt = v.CreatedAt.ToString("O"),
            submittedAt = status != "Draft" ? v.CreatedAt.ToString("O") : null,
            decidedAt = v.ApprovedAt?.ToString("O"),
            history = new[]
            {
                new
                {
                    id = "hist-" + v.Id,
                    version = 1,
                    action = status == "Draft" ? "DraftCreated" : "SubmittedForApproval",
                    actorName = originRole == "Owner" ? "Project Owner" : "Contractor PM",
                    actorRole = originRole,
                    timestamp = v.CreatedAt.ToString("O"),
                    costImpactLkr = costLkr,
                    scheduleImpactDays = v.TimeImpactDays,
                    notes = v.Description
                }
            }
        };
    }

    internal static async Task<object[]> BuildProjectDocumentDtosAsync(BuildZyncDbContext db, string projectId, bool supervisorRedacted, CancellationToken ct)
    {
        var docs = await db.Set<ProjectDocument>().AsNoTracking().Where(d => d.ProjectId == projectId).OrderByDescending(d => d.UpdatedAt).ToListAsync(ct);
        if (supervisorRedacted)
        {
            docs = docs.Where(d => d.Category is "Architectural" or "Structural" or "MEP").ToList();
        }
        if (docs.Count == 0) return [];

        var docIds = docs.Select(d => d.Id).ToArray();
        var revisions = await db.Set<DocumentRevision>().AsNoTracking().Where(r => docIds.Contains(r.DocumentId)).OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        var revIds = revisions.Select(r => r.Id).ToArray();
        var comments = revIds.Length == 0 ? [] : await db.Set<DocumentComment>().AsNoTracking().Where(c => revIds.Contains(c.DocumentRevisionId)).OrderByDescending(c => c.CreatedAt).ToListAsync(ct);
        var assetIds = revisions.Select(r => r.FileAssetId).Distinct().ToArray();
        var assets = assetIds.Length == 0 ? new Dictionary<string, FileAsset>() : await db.Set<FileAsset>().AsNoTracking().Where(a => assetIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);
        var userIds = docs.Select(d => d.UploadedByUserId).Concat(revisions.Select(r => r.UploadedByUserId)).Concat(comments.Select(c => c.SenderUserId)).Distinct().ToArray();
        var users = userIds.Length == 0 ? new Dictionary<string, User>() : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);

        return docs.Select(d =>
        {
            var docRevs = revisions.Where(r => r.DocumentId == d.Id).ToList();
            if (supervisorRedacted)
            {
                docRevs = docRevs.Where(r => string.Equals(r.PublicationState, "Published", StringComparison.OrdinalIgnoreCase)).ToList();
            }
            var docRevIds = docRevs.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var revDtos = docRevs.Select(r =>
            {
                assets.TryGetValue(r.FileAssetId, out var ast);
                users.TryGetValue(r.UploadedByUserId, out var up);
                var pubUser = r.PublishedByPmUserId is not null && users.TryGetValue(r.PublishedByPmUserId, out var pu) ? pu.FullName : null;
                var isPublished = string.Equals(r.PublicationState, "Published", StringComparison.OrdinalIgnoreCase);
                var isWithdrawn = string.Equals(r.PublicationState, "Withdrawn", StringComparison.OrdinalIgnoreCase);
                var isVerified = string.Equals(r.ReviewState, "Reviewed", StringComparison.OrdinalIgnoreCase) || isPublished;
                return new
                {
                    id = r.Id,
                    revision = r.RevisionCode,
                    fileAssetId = r.FileAssetId,
                    fileName = ast?.ObjectKey.Split('/').LastOrDefault() ?? $"{d.DocCode}_{r.RevisionCode}.pdf",
                    fileUrl = ast is { StorageState: "Active" } && ast.ObjectKey.StartsWith("projects/", StringComparison.OrdinalIgnoreCase)
                        ? $"/v1/files/{ast.Id}/download-url"
                        : (d.FileUrl ?? $"/assets/documents/{d.DocCode}_{r.RevisionCode}.pdf"),
                    fileSizeBytes = ast?.SizeBytes ?? 1024000L,
                    fileMimeType = ast?.MimeType ?? "application/pdf",
                    uploadedByUserId = r.UploadedByUserId,
                    uploadedByName = up?.FullName ?? "Contractor PM",
                    uploadedAt = r.CreatedAt.ToString("O"),
                    techReviewerName = isVerified ? (pubUser ?? up?.FullName ?? "Contractor PM") : null,
                    techReviewDate = isVerified ? r.CreatedAt.ToString("yyyy-MM-dd") : null,
                    techReviewOutcome = isVerified ? "Approved by Contractor Technical Lead" : null,
                    isTechnicallyVerified = isVerified,
                    isPublishedToOwner = isPublished,
                    publishedAt = r.PublishedAt?.ToString("O"),
                    publishedByName = pubUser,
                    isSuperseded = string.Equals(r.PublicationState, "Superseded", StringComparison.OrdinalIgnoreCase),
                    isWithdrawn,
                    requiresAcknowledgement = d.RequiresOwnerAcknowledgement,
                    isAcknowledgedByOwner = r.AcknowledgedByOwnerAt is not null,
                    acknowledgedAt = r.AcknowledgedByOwnerAt?.ToString("O")
                };
            }).ToArray();

            var comDtos = comments.Where(c => docRevIds.Contains(c.DocumentRevisionId)).Select(c =>
            {
                users.TryGetValue(c.SenderUserId, out var cu);
                var revCode = docRevs.FirstOrDefault(r => r.Id == c.DocumentRevisionId)?.RevisionCode ?? d.CurrentRevision;
                return new
                {
                    id = c.Id,
                    authorId = c.SenderUserId,
                    authorRole = cu?.AccountCategory ?? "ContractorPM",
                    authorName = cu?.FullName ?? "Team Member",
                    text = c.CommentText,
                    revision = revCode,
                    timestamp = c.CreatedAt.ToString("O")
                };
            }).ToArray();

            return (object)new
            {
                id = d.Id,
                projectId = d.ProjectId,
                title = d.Title,
                category = d.Category,
                revisions = revDtos,
                comments = comDtos,
                createdAt = d.CreatedAt.ToString("O")
            };
        }).ToArray();
    }

    internal static object MapMaterialRequestDto(
        MaterialRequest r,
        Dictionary<string, string> users,
        Dictionary<string, ProjectTask>? tasks = null,
        Dictionary<string, string>? milestones = null,
        Dictionary<string, string>? claimStatuses = null,
        Dictionary<string, decimal>? claimAmountsLkr = null,
        Dictionary<string, object>? claimRemittances = null)
    {
        ProjectTask? task = null;
        if (tasks is not null) tasks.TryGetValue(r.TaskId, out task);
        var milestoneId = task?.MilestoneId;
        var milestoneTitle = milestoneId is not null && milestones is not null && milestones.TryGetValue(milestoneId, out var mt) ? mt : null;
        var advanceClaimStatus = !string.IsNullOrWhiteSpace(r.LinkedClaimId) && claimStatuses is not null && claimStatuses.TryGetValue(r.LinkedClaimId, out var cs)
            ? cs
            : null;
        decimal? advanceClaimAmountLkr = !string.IsNullOrWhiteSpace(r.LinkedClaimId) && claimAmountsLkr is not null && claimAmountsLkr.TryGetValue(r.LinkedClaimId, out var ca)
            ? ca
            : null;
        object? advanceRemittance = !string.IsNullOrWhiteSpace(r.LinkedClaimId) && claimRemittances is not null && claimRemittances.TryGetValue(r.LinkedClaimId, out var cr)
            ? cr
            : null;
        return new
        {
            id = r.Id,
            projectId = r.ProjectId,
            taskId = r.TaskId,
            taskTitle = task is not null ? (string.IsNullOrWhiteSpace(task.TaskCode) ? task.Title : $"{task.TaskCode}: {task.Title}") : null,
            milestoneId,
            milestoneTitle,
            materialName = r.MaterialName,
            specification = r.Specification,
            unit = r.Unit,
            requestedQty = r.RequestedQty,
            needByDate = r.NeedByDate.ToString("yyyy-MM-dd"),
            requestedByUserId = r.RequestedByUserId,
            requestedByName = users.TryGetValue(r.RequestedByUserId, out var n) ? n : "Site Team",
            status = r.Status,
            pmDecisionNotes = r.PmDecisionNotes,
            createdAt = r.CreatedAt.ToString("O"),
            requiresOwnerSelection = r.RequiresOwnerSelection,
            selectionCategory = r.SelectionCategory,
            linkedDecisionId = r.LinkedDecisionId,
            selectionStatus = r.SelectionStatus,
            selectedOptionName = r.SelectedOptionName,
            linkedClaimId = r.LinkedClaimId,
            advanceClaimStatus,
            advanceClaimAmountLkr,
            advanceRemittance
        };
    }

    internal static object MapPurchaseOrderDto(
        ExternalPurchaseOrder po,
        Dictionary<string, string> vendorLookup,
        Dictionary<string, string> users,
        List<MaterialReceipt> receipts,
        bool isSupervisor,
        Dictionary<string, string>? milestones = null)
    {
        string matName = "Construction Material";
        string unit = "Units";
        decimal qty = 1m;
        string? spec = null;
        try
        {
            using var doc = JsonDocument.Parse(po.Items);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var first = doc.RootElement[0];
                if (first.TryGetProperty("materialName", out var mn)) matName = mn.GetString() ?? matName;
                if (first.TryGetProperty("unit", out var un)) unit = un.GetString() ?? unit;
                if (first.TryGetProperty("orderedQty", out var qt) && qt.TryGetDecimal(out var qd)) qty = qd;
                if (first.TryGetProperty("specification", out var sp)) spec = sp.GetString();
            }
        }
        catch (JsonException) { }

        decimal received = 0m;
        foreach (var rc in receipts.Where(r => r.PoId == po.Id))
        {
            try
            {
                using var rdoc = JsonDocument.Parse(rc.ItemsReceived);
                if (rdoc.RootElement.TryGetProperty("acceptedQty", out var aq) && aq.TryGetDecimal(out var aqd)) received += aqd;
            }
            catch (JsonException) { }
        }

        var totalLkr = po.TotalAmountMinorUnits / 100m;
        var unitPriceLkr = qty > 0 ? Math.Round(totalLkr / qty, 2) : totalLkr;
        var msTitle = po.MilestoneId is not null && milestones is not null && milestones.TryGetValue(po.MilestoneId, out var mt) ? mt : null;
        var hasUnresolvedDispute = receipts.Any(r =>
            r.PoId == po.Id
            && string.Equals(r.ConditionStatus, "Discrepancy", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(r.ReviewStatus, "Resolved", StringComparison.OrdinalIgnoreCase));

        return new
        {
            id = po.Id,
            projectId = po.ProjectId,
            materialRequestId = po.MaterialRequestId,
            milestoneId = po.MilestoneId,
            milestoneTitle = msTitle,
            linkedVariationId = po.LinkedVariationId,
            hasUnresolvedDispute,
            vendorId = po.VendorId,
            vendorName = vendorLookup.TryGetValue(po.VendorId, out var vn) ? vn : "Vendor",
            poNumber = po.PoNumber,
            materialName = matName,
            selectedSpecification = spec,
            unit,
            orderedQty = qty,
            receivedQty = received,
            unitPriceLkr = isSupervisor ? 0m : unitPriceLkr,
            totalPoLkr = isSupervisor ? 0m : totalLkr,
            expectedDeliveryDate = po.ExpectedDeliveryDate.ToString("yyyy-MM-dd"),
            status = po.Status,
            paymentStatus = isSupervisor ? null : po.PaymentStatus,
            expenseId = isSupervisor ? null : po.ExpenseId,
            paidAt = isSupervisor ? null : po.PaidAt?.ToString("O"),
            approvedByPmName = users.TryGetValue(po.IssuedByUserId, out var pn) ? pn : "Contractor PM",
            createdAt = po.CreatedAt.ToString("O")
        };
    }

    internal static object MapMaterialReceiptDto(MaterialReceipt rc, Dictionary<string, ExternalPurchaseOrder> poLookup, Dictionary<string, string> users)
    {
        poLookup.TryGetValue(rc.PoId, out var po);
        decimal accepted = 0m, damaged = 0m, rejected = 0m;
        string matName = "Delivery Material";
        try
        {
            using var doc = JsonDocument.Parse(rc.ItemsReceived);
            if (doc.RootElement.TryGetProperty("acceptedQty", out var aq) && aq.TryGetDecimal(out var a)) accepted = a;
            if (doc.RootElement.TryGetProperty("damagedQty", out var dq) && dq.TryGetDecimal(out var d)) damaged = d;
            if (doc.RootElement.TryGetProperty("rejectedQty", out var rq) && rq.TryGetDecimal(out var r)) rejected = r;
            if (doc.RootElement.TryGetProperty("materialName", out var mn)) matName = mn.GetString() ?? matName;
        }
        catch (JsonException) { }

        return new
        {
            id = rc.Id,
            projectId = rc.ProjectId,
            poId = rc.PoId,
            poNumber = po?.PoNumber ?? rc.GrnNumber,
            materialName = matName,
            deliveryNoteNo = rc.DeliveryNoteNo,
            receivedDate = rc.ReceivedDate.ToString("yyyy-MM-dd"),
            acceptedQty = accepted,
            rejectedQty = rejected,
            damagedQty = damaged,
            photoUrl = rc.DeliverySlipPhotoUrl,
            photoUrls = new[] { rc.DeliverySlipPhotoUrl },
            notes = rc.DiscrepanciesNote ?? "Gate receipt attested.",
            attestedByUserId = rc.GateKeeperUserId,
            attestedByName = users.TryGetValue(rc.GateKeeperUserId, out var gn) ? gn : "Site Supervisor",
            attestedRole = "SiteSupervisor",
            pmDisputed = string.Equals(rc.ConditionStatus, "Discrepancy", StringComparison.OrdinalIgnoreCase) && !string.Equals(rc.ReviewStatus, "Resolved", StringComparison.OrdinalIgnoreCase),
            disputeResolutionNotes = string.Equals(rc.ReviewStatus, "Resolved", StringComparison.OrdinalIgnoreCase) ? rc.DiscrepanciesNote : null
        };
    }

    internal static async Task<object[]> BuildHandoverPackagesAsync(BuildZyncDbContext db, string projectId, DigitalHandover? handover, CancellationToken ct)
    {
        if (handover is null) return [];

        var snapshotEvent = await db.Set<HandoverEvent>().AsNoTracking()
            .Where(e => e.HandoverId == handover.Id && e.EventType == "PackageMetadataSnapshot" && e.Reason != null)
            .OrderByDescending(e => e.OccurredAt)
            .Select(e => e.Reason)
            .FirstOrDefaultAsync(ct);

        if (!string.IsNullOrWhiteSpace(snapshotEvent))
        {
            try
            {
                using var doc = JsonDocument.Parse(snapshotEvent);
                return [JsonSerializer.Deserialize<object>(doc.RootElement.GetRawText())!];
            }
            catch (JsonException) { }
        }

        var normalizedStatus = handover.Status.Trim() switch
        {
            "Accepted" => "Acknowledged",
            "Returned" or "ReturnedForRectification" => "ReturnedForCompletion",
            _ => handover.Status
        };

        return
        [
            new
            {
                id = handover.Id,
                projectId = handover.ProjectId,
                version = $"v{Math.Max(1, handover.PackageVersion)}.0",
                status = normalizedStatus,
                submissionDate = handover.SubmittedAt?.ToString("O"),
                acknowledgedAt = handover.AcceptedByOwnerAt?.ToString("O"),
                returnReason = handover.ReturnReason,
                checklistItems = new[]
                {
                    new { id = "chk-asbuilt", category = "Drawings", title = "Final As-Built Structural & MEP Set", description = "Verified construction record drawings.", isRequired = true, isCompleted = true },
                    new { id = "chk-warranty", category = "Warranties", title = "Manufacturer Equipment & Waterproofing Warranties", description = "Signed warranty certificates.", isRequired = true, isCompleted = !string.IsNullOrWhiteSpace(handover.WarrantyDocsPackUrl) },
                    new { id = "chk-coc", category = "Statutory", title = "Certificate of Conformity (COC)", description = "Local authority closeout sign-off.", isRequired = true, isCompleted = !string.IsNullOrWhiteSpace(handover.CompletionCertificateUrl) }
                },
                warranties = Array.Empty<object>(),
                asBuiltDrawings = Array.Empty<object>(),
                manualDocuments = Array.Empty<string>(),
                completionEvidences = Array.Empty<object>(),
                outstandingIssues = Array.Empty<string>(),
                createdAt = handover.CreatedAt.ToString("O"),
                updatedAt = (handover.SubmittedAt ?? handover.CreatedAt).ToString("O"),
                isCurrentVersion = true
            }
        ];
    }

    private static object MapChatMessageDto(ProjectChatMessage m, ProjectChatThread thread, Dictionary<string, User> users)
    {
        users.TryGetValue(m.SenderUserId, out var u);
        var senderRole = u?.AccountCategory switch
        {
            AccountCategories.ContractorPm => "ContractorPM",
            AccountCategories.SiteSupervisor => "SiteSupervisor",
            "SiteEngineer" => "SiteEngineer",
            _ => "ProjectOwner"
        };
        var channel = string.Equals(thread.Visibility, "InternalTeam", StringComparison.OrdinalIgnoreCase)
            ? "InternalTeam"
            : "OwnerContractor";
        return new
        {
            id = m.Id,
            projectId = m.ProjectId,
            channel,
            senderId = m.SenderUserId,
            senderName = u?.FullName ?? senderRole,
            senderRole,
            text = m.BodyText,
            originalLanguage = m.SourceLocale ?? "en",
            timestamp = m.SentAt.ToString("O"),
            isFormalized = false
        };
    }

    private static async Task<IResult> ListOrgAuditEvents(HttpContext http, BuildZyncDbContext db, CancellationToken ct)
    {
        var (_, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || string.IsNullOrWhiteSpace(orgId)) return error ?? Results.Forbid();

        var projectsCount = await db.Projects.AsNoTracking().CountAsync(p => p.AwardedContractorOrgId == orgId, ct);
        var agreementsCount = await db.Set<Agreement>().AsNoTracking().CountAsync(a => a.OrgId == orgId && a.ContractorSigned, ct);
        var auditRows = await db.Set<AuditLogEvent>().AsNoTracking()
            .Where(a => a.ActorOrgId == orgId)
            .OrderByDescending(a => a.OccurredAt)
            .Take(100)
            .ToListAsync(ct);

        var notifCount = await db.Set<Notification>().AsNoTracking().CountAsync(n => n.RecipientUserId != null && projectsCount >= 0, ct);
        return Results.Ok(new
        {
            stats = new
            {
                projectsTracked = projectsCount,
                signedAgreements = agreementsCount,
                auditEventsCount = auditRows.Count,
                notificationsCount = notifCount
            },
            items = auditRows.Select(a => new
            {
                id = a.Id,
                timestamp = a.OccurredAt.ToString("O"),
                eventType = a.ActionType,
                category = a.EntityType.Contains("Agreement") ? "Contract" : a.EntityType.Contains("Payment") ? "Finance" : "Security",
                actorName = a.ActorRole,
                actorRole = a.ActorRole,
                projectRef = a.ProjectId ?? "Organization Level",
                description = a.Summary,
                status = "Verified"
            }).ToArray()
        });
    }

    internal static async Task<Dictionary<string, string>> LoadTaskDirectivesAsync(
        BuildZyncDbContext db,
        string projectId,
        CancellationToken ct)
    {
        var events = await db.Set<TaskStateEvent>()
            .AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.EventType == "DirectiveIssued" && e.Reason != null)
            .OrderByDescending(e => e.OccurredAt)
            .ToListAsync(ct);

        var directives = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var evt in events)
        {
            if (!directives.ContainsKey(evt.TaskId) && !string.IsNullOrWhiteSpace(evt.Reason))
            {
                directives[evt.TaskId] = evt.Reason.Trim();
            }
        }
        return directives;
    }

    internal static async Task<Dictionary<string, object>> LoadTaskVisualPrechecksAsync(
        BuildZyncDbContext db,
        string projectId,
        CancellationToken ct)
    {
        var outputs = await db.Set<AiGeneratedOutput>()
            .AsNoTracking()
            .Where(o => o.ProjectId == projectId
                && o.OutputKind == "TaskVisualPrecheck"
                && o.PromptVersion == "v2.0-gemini-vision-visual-precheck"
                && o.SourceEntityId != null)
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync(ct);

        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var o in outputs)
        {
            if (string.IsNullOrWhiteSpace(o.SourceEntityId) || result.ContainsKey(o.SourceEntityId) || string.IsNullOrWhiteSpace(o.OutputJson))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(o.OutputJson);
                var root = doc.RootElement;
                var readinessScore = root.TryGetProperty("readinessScore", out var rs) && rs.TryGetInt32(out var score) ? score : 75;
                var summary = root.TryGetProperty("summaryText", out var st) ? st.GetString() ?? o.SummaryText ?? string.Empty : o.SummaryText ?? string.Empty;
                var stageContextAlignment = root.TryGetProperty("stageContextAlignment", out var sa) ? sa.GetString() ?? summary : summary;
                var disclaimer = root.TryGetProperty("disclaimer", out var disc)
                    ? disc.GetString() ?? "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner."
                    : "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner.";

                var checkItems = new List<object>();
                if (root.TryGetProperty("checkItems", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        var category = item.TryGetProperty("category", out var c) ? c.GetString()
                            : item.TryGetProperty("Category", out var c2) ? c2.GetString() : "Visual Check";
                        var observation = item.TryGetProperty("observation", out var obs) ? obs.GetString()
                            : item.TryGetProperty("Observation", out var obs2) ? obs2.GetString() : string.Empty;
                        var passed = item.TryGetProperty("passed", out var p) ? p.GetBoolean()
                            : item.TryGetProperty("Passed", out var p2) && p2.GetBoolean();
                        checkItems.Add(new { category, observation, passed });
                    }
                }

                result[o.SourceEntityId] = new
                {
                    jobId = o.JobId,
                    outputId = o.Id,
                    readinessScore,
                    summary,
                    stageContextAlignment,
                    checkItems,
                    disclaimer,
                    createdAt = o.CreatedAt.ToString("O")
                };
            }
            catch (JsonException)
            {
                // Ignore malformed cached payload
            }
        }
        return result;
    }

    internal sealed record TaskAssigneeProfileDto(
        string FullName,
        string? Email,
        string? Phone,
        string? AvatarUrl,
        string Role,
        string Status,
        string? LastLoginAt);

    internal static async Task<(Dictionary<string, string> Users, Dictionary<string, TaskAssigneeProfileDto> Profiles, TaskAssigneeProfileDto? FallbackProfile)>
        LoadTaskAssigneeProfilesAsync(
            BuildZyncDbContext db,
            HttpContext http,
            string projectId,
            IEnumerable<string?> explicitUserIds,
            CancellationToken ct)
    {
        var activeProjectUserIds = await db.Set<StaffAssignment>()
            .AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.IsActive && a.RevokedAt == null)
            .OrderByDescending(a => a.AssignedAt)
            .Select(a => a.UserId)
            .ToListAsync(ct);

        var allUserIds = explicitUserIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Concat(activeProjectUserIds)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var dbUsers = allUserIds.Length == 0
            ? new List<BuildZync.Domain.Modules.Identity.User>()
            : await db.Users.AsNoTracking().Where(u => allUserIds.Contains(u.Id)).ToListAsync(ct);

        var users = new Dictionary<string, string>(StringComparer.Ordinal);
        var profiles = new Dictionary<string, TaskAssigneeProfileDto>(StringComparer.Ordinal);
        foreach (var u in dbUsers)
        {
            users[u.Id] = u.FullName;
            var resolvedAvatar = await IdentityAuthEndpointHelpers.ResolveAvatarDisplayUrlAsync(u.AvatarUrl, http, ct);
            profiles[u.Id] = new TaskAssigneeProfileDto(
                FullName: u.FullName,
                Email: u.Email,
                Phone: u.Phone,
                AvatarUrl: resolvedAvatar,
                Role: u.AccountCategory == AccountCategories.ContractorPm
                    ? "ContractorPM"
                    : (u.AccountCategory == AccountCategories.SiteSupervisor ? "SiteSupervisor" : "SiteEngineer"),
                Status: u.AccountState == AccountStates.Active ? "Active" : u.AccountState,
                LastLoginAt: u.LastLoginAt?.ToString("O"));
        }

        TaskAssigneeProfileDto? fallbackProfile = null;
        foreach (var uid in activeProjectUserIds)
        {
            if (profiles.TryGetValue(uid, out var prof))
            {
                fallbackProfile = prof;
                break;
            }
        }

        return (users, profiles, fallbackProfile);
    }

    internal static object MapProjectTaskPublic(
        ProjectTask t,
        Dictionary<string, string> users,
        Dictionary<string, string>? directivesByTaskId = null,
        Dictionary<string, TaskAssigneeProfileDto>? profiles = null,
        TaskAssigneeProfileDto? fallbackProfile = null,
        Dictionary<string, object>? aiVisualChecksByTaskId = null) =>
        MapProjectTask(t, users, directivesByTaskId, profiles, fallbackProfile, aiVisualChecksByTaskId);

    private static object MapProjectTask(
        ProjectTask t,
        Dictionary<string, string> users,
        Dictionary<string, string>? directivesByTaskId = null,
        Dictionary<string, TaskAssigneeProfileDto>? profiles = null,
        TaskAssigneeProfileDto? fallbackProfile = null,
        Dictionary<string, object>? aiVisualChecksByTaskId = null)
    {
        var (evidencePhotos, evidenceDocuments) = BuildZync.Api.Endpoints.Shared.TaskEvidenceCodec.PartitionEvidence(t.EvidencePhotos);
        var directiveText = directivesByTaskId is not null && directivesByTaskId.TryGetValue(t.Id, out var dir)
            ? dir
            : null;
        var status = t.OwnerAccepted
            ? "Accepted"
            : t.OwnerIssueStatus == "Flagged"
                ? "FlaggedIssue"
                : t.PublishedToOwner
                    ? "Published"
                    : t.Status;
        var pmReview = t.PublishedToOwner
            ? "Published"
            : t.Status == "ReportedComplete"
                ? "AwaitingReview"
                : (t.Status == "InProgress" && t.OwnerIssueStatus == "Returned")
                    ? "Returned"
                    : "NotSubmitted";
        TaskAssigneeProfileDto? assigneeProfile = null;
        if (t.AssignedToUserId is not null && profiles is not null)
        {
            profiles.TryGetValue(t.AssignedToUserId, out assigneeProfile);
        }
        assigneeProfile ??= t.AssignedToUserId is null ? fallbackProfile : null;
        var resolvedAssigneeName = t.AssignedToUserId is not null && users.TryGetValue(t.AssignedToUserId, out var n)
            ? n
            : assigneeProfile?.FullName ?? "Assigned Staff";

        return new
        {
            id = t.Id,
            projectId = t.ProjectId,
            milestoneId = t.MilestoneId,
            taskCode = t.TaskCode,
            title = t.Title,
            description = t.Description ?? string.Empty,
            instructionText = directiveText,
            reportedPercentage = t.CompletionPct,
            publishedPercentage = t.PublishedToOwner ? t.CompletionPct : 0,
            acceptedPercentage = t.OwnerAccepted ? 100 : 0,
            status,
            pmReviewStatus = pmReview,
            ownerIssueStatus = t.OwnerIssueStatus,
            assignedSupervisorId = t.AssignedToUserId,
            assigneeName = resolvedAssigneeName,
            assigneeEmail = assigneeProfile?.Email,
            assigneePhone = assigneeProfile?.Phone,
            assigneeAvatarUrl = assigneeProfile?.AvatarUrl,
            assigneeRole = assigneeProfile?.Role,
            assigneeStatus = assigneeProfile?.Status,
            assigneeLastLoginAt = assigneeProfile?.LastLoginAt,
            dueDate = t.PlannedEndDate.ToString("yyyy-MM-dd"),
            evidencePhotos,
            photoUrls = evidencePhotos,
            evidenceDocuments,
            publishedToOwner = t.PublishedToOwner,
            ownerIssueNote = t.OwnerIssueStatus == "Flagged" ? t.OwnerIssueNote : null,
            supervisorCompletionNotes = t.SupervisorSignedOff && t.OwnerIssueStatus != "Flagged" && t.OwnerIssueStatus != "Returned"
                ? t.OwnerIssueNote
                : null,
            blockerReason = status == "Blocked" ? t.OwnerIssueNote : null,
            pmReturnReason = pmReview == "Returned" ? t.OwnerIssueNote : null,
            isRectificationTask = t.TaskCode.StartsWith("RCT-", StringComparison.OrdinalIgnoreCase),
            completedAt = t.SupervisorSignedOffAt?.ToString("O"),
            pmPublishedAt = t.PublishedAt?.ToString("O"),
            evidenceHistory = Array.Empty<object>(),
            aiVisualCheck = aiVisualChecksByTaskId is not null && aiVisualChecksByTaskId.TryGetValue(t.Id, out var vc) ? vc : null,
            version = (int)t.RowVersion
        };
    }

    private sealed record InternalClientSummary(
        string Key,
        string OwnerUserId,
        string FullName,
        string Initials,
        string Email,
        string Phone,
        string Classification,
        string AccountState,
        string PreferredLocale,
        string PrimaryDistrict,
        object[] Projects,
        int ActiveCount,
        int CompletedCount,
        long TotalContractLkr,
        long AcknowledgedPaidLkr,
        long PendingPaymentLkr,
        int PendingDecisionsCount);

    private static async Task<List<InternalClientSummary>> BuildClientSummariesAsync(
        HttpContext http,
        BuildZyncDbContext db,
        IObjectStorageService storage,
        string orgId,
        CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.AwardedContractorOrgId == orgId && p.OwnerUserId != null)
            .ToListAsync(ct);
        var ownerIds = projects.Select(p => p.OwnerUserId!).Distinct().ToArray();
        var owners = await db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);
        var projIds = projects.Select(p => p.Id).ToArray();
        var coverUrls = await TenderCoreEndpoints.ResolveProjectCoverUrlsAsync(projIds, http, db, storage, ct);
        var claims = await db.Set<MilestoneClaim>().AsNoTracking().Where(c => projIds.Contains(c.ProjectId)).ToListAsync(ct);
        var payments = await db.Set<ExternalPaymentRecord>().AsNoTracking().Where(p => projIds.Contains(p.ProjectId)).ToListAsync(ct);
        var decisions = await db.Set<OwnerDecisionItem>().AsNoTracking().Where(d => projIds.Contains(d.ProjectId) && d.Status == "Pending").ToListAsync(ct);
        var clientMilestones = projIds.Length == 0 ? new List<Milestone>() : await db.Set<Milestone>().AsNoTracking().Where(m => projIds.Contains(m.ProjectId)).ToListAsync(ct);
        var tasks = await db.Set<ProjectTask>().AsNoTracking().Where(t => projIds.Contains(t.ProjectId)).ToListAsync(ct);

        var result = new List<InternalClientSummary>();
        foreach (var group in projects.GroupBy(p => p.OwnerUserId!))
        {
            if (!owners.TryGetValue(group.Key, out var owner)) continue;
            var ownerProjects = group.ToList();
            var ownerProjIds = ownerProjects.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var paidMinor = payments.Where(p => ownerProjIds.Contains(p.ProjectId) && p.PmVerificationStatus == "Verified").Sum(p => p.ReceivedAmountMinorUnits ?? p.AmountPaidMinorUnits);
            var claimedMinor = claims.Where(c => ownerProjIds.Contains(c.ProjectId)).Sum(c => c.TotalClaimedMinorUnits);
            var parts = owner.FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var initials = string.Concat(parts.Take(2).Select(x => char.ToUpperInvariant(x[0])));

            result.Add(new InternalClientSummary(
                Key: owner.Id,
                OwnerUserId: owner.Id,
                FullName: owner.FullName,
                Initials: string.IsNullOrEmpty(initials) ? "OW" : initials,
                Email: owner.Email,
                Phone: owner.Phone,
                Classification: ownerProjects.Count > 1 ? "Repeat Property Investor" : "Residential Homeowner",
                AccountState: owner.AccountState,
                PreferredLocale: owner.PreferredLocale,
                PrimaryDistrict: ownerProjects[0].District,
                Projects: ownerProjects.Select(pr =>
                {
                    var pMilestones = clientMilestones.Where(m => m.ProjectId == pr.Id).ToList();
                    var pTasks = tasks.Where(t => t.ProjectId == pr.Id).ToList();
                    var prProgress = ProjectProgressCalculator.Compute(pr.Status, pMilestones, pTasks);
                    var rep = (int)Math.Round(prProgress.ReportedProgress);
                    var acc = (int)Math.Round(prProgress.AcceptedProgress);
                    return (object)new
                    {
                        id = pr.Id,
                        title = pr.Title,
                        category = pr.ProjectType,
                        district = pr.District,
                        privateSiteAddress = pr.Location,
                        sizeDescription = $"{pr.RequestedHandoverMonths} Months",
                        status = string.Equals(pr.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase) ? "Completed" : "Active",
                        reportedProgressPercent = rep,
                        acceptedProgressPercent = acc,
                        originalContractLkr = (pr.BaselineBudgetMinorUnits ?? pr.ApprovedContractMinorUnits) / 100,
                        approvedContractLkr = pr.ApprovedContractMinorUnits / 100,
                        targetCompletionDate = (pr.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(6))).ToString("yyyy-MM-dd"),
                        coverImageUrl = coverUrls.TryGetValue(pr.Id, out var clientProjCover) ? clientProjCover : null
                    };
                }).ToArray(),
                ActiveCount: ownerProjects.Count(p =>
                    string.Equals(p.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Status, "AGREEMENT_PENDING", StringComparison.OrdinalIgnoreCase)),
                CompletedCount: ownerProjects.Count(p =>
                    string.Equals(p.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Status, "HANDOVER", StringComparison.OrdinalIgnoreCase)),
                TotalContractLkr: ownerProjects.Sum(p => p.ApprovedContractMinorUnits) / 100,
                AcknowledgedPaidLkr: paidMinor / 100,
                PendingPaymentLkr: Math.Max(0, claimedMinor - paidMinor) / 100,
                PendingDecisionsCount: decisions.Count(d => ownerProjIds.Contains(d.ProjectId))
            ));
        }
        return result;
    }

    private sealed record ContractorCreateProjectMilestoneInput(
        string? Title,
        long PlannedAmountMinorUnits,
        string? TargetDate);

    private sealed record ContractorCreateProjectInput(
        string? Title,
        string? ProjectType,
        string? Location,
        string? District,
        string? StartDate,
        string? ExpectedCompletionDate,
        long ApprovedContractMinorUnits,
        decimal? RetentionPct,
        int? DefectLiabilityMonths,
        string? PaymentTermsText,
        string? OwnerEmail,
        string? OwnerName,
        string? OwnerPhone,
        ContractorCreateProjectMilestoneInput[]? Milestones);

    private sealed record UpdateOwnerInviteInput(
        string? OwnerEmail,
        string? OwnerName,
        string? OwnerPhone,
        bool RegenerateCode = false);

    private static async Task<IResult> CreateContractorProject(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.Forbid();

        var org = await db.Organisations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null) return Results.Forbid();
        if (string.Equals(org.AccountStatus, "Suspended", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(new { title = "Organisation Suspended", detail = "Suspended organisations cannot create new projects." }, statusCode: 403);
        }

        var input = await http.Request.ReadFromJsonAsync<ContractorCreateProjectInput>(ct);
        if (input is null
            || string.IsNullOrWhiteSpace(input.Title)
            || string.IsNullOrWhiteSpace(input.Location)
            || string.IsNullOrWhiteSpace(input.District)
            || input.ApprovedContractMinorUnits <= 0)
        {
            return Results.BadRequest(new { error = "title, location, district, and positive approvedContractMinorUnits are required." });
        }

        var milestoneInputs = (input.Milestones ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Title))
            .ToList();
        if (milestoneInputs.Count == 0)
        {
            return Results.BadRequest(new { error = "At least one initial milestone stage is required for WBS execution." });
        }

        var retentionPct = input.RetentionPct ?? RetentionPolicyCalculator.DefaultRetentionPct;
        if (retentionPct < 0m || retentionPct > 25m)
        {
            return Results.BadRequest(new { error = "retentionPct must be between 0 and 25." });
        }

        var dlpMonths = input.DefectLiabilityMonths ?? RetentionPolicyCalculator.DefaultDefectLiabilityMonths;
        if (dlpMonths < 0 || dlpMonths > 60)
        {
            return Results.BadRequest(new { error = "defectLiabilityMonths must be between 0 and 60." });
        }

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var startDate = DateOnly.TryParse(input.StartDate, out var parsedStart) ? parsedStart : today;
        var endDate = DateOnly.TryParse(input.ExpectedCompletionDate, out var parsedEnd) && parsedEnd >= startDate
            ? parsedEnd
            : startDate.AddMonths(8);
        var handoverMonths = Math.Max(1, ((endDate.Year - startDate.Year) * 12) + (endDate.Month - startDate.Month));

        var normalizedEmail = string.IsNullOrWhiteSpace(input.OwnerEmail)
            ? null
            : input.OwnerEmail.Trim().ToLowerInvariant();
        User? matchedOwner = null;
        if (normalizedEmail is not null)
        {
            matchedOwner = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u =>
                    u.Email.ToLower() == normalizedEmail
                    && u.AccountCategory == AccountCategories.ProjectOwner
                    && u.AccountState == AccountStates.Active, ct);
        }

        var inviteStatus = matchedOwner is not null ? "PendingOwnerLink" : "PendingClaim";
        var projectId = "prj_" + Guid.NewGuid().ToString("N")[..14];
        var projectCode = "CTR-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var inviteCode = await PrivateProjectLinkingHelper.GenerateUniqueInviteCodeAsync(db, ct);

        var project = new Project
        {
            Id = projectId,
            OwnerUserId = null,
            AwardedContractorOrgId = orgId,
            Title = input.Title.Trim(),
            ProjectCode = projectCode,
            ProjectType = string.IsNullOrWhiteSpace(input.ProjectType) ? "Residential" : input.ProjectType.Trim(),
            Location = input.Location.Trim(),
            District = input.District.Trim(),
            StartDate = startDate,
            ExpectedCompletionDate = endDate,
            RequestedHandoverMonths = handoverMonths,
            CurrentPhase = "Execution",
            BaselineBudgetMinorUnits = input.ApprovedContractMinorUnits,
            ApprovedContractMinorUnits = input.ApprovedContractMinorUnits,
            TotalPaidMinorUnits = 0,
            Status = "ACTIVE",
            DraftReadinessPct = 100,
            IsPrivateTender = true,
            CreatedAt = now,
            UpdatedAt = now,
            OriginType = "ContractorOriginated",
            PrivateOwnerLinkStatus = inviteStatus,
            OwnerRequiredStartDate = startDate
        };
        db.Projects.Add(project);

        var wp = new WorkPackage
        {
            Id = "wp_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = projectId,
            Code = "WP-01",
            Title = "Primary Execution Package",
            Description = "Contractor-originated baseline work breakdown structure.",
            DisplayOrder = 1,
            CreatedAt = now
        };
        db.Set<WorkPackage>().Add(wp);

        var totalMilestonePlanned = milestoneInputs.Sum(m => Math.Max(0L, m.PlannedAmountMinorUnits));
        var fallbackWeight = Math.Round(100m / milestoneInputs.Count, 2);
        for (var i = 0; i < milestoneInputs.Count; i++)
        {
            var mIn = milestoneInputs[i];
            var mPlanned = mIn.PlannedAmountMinorUnits > 0
                ? mIn.PlannedAmountMinorUnits
                : input.ApprovedContractMinorUnits / milestoneInputs.Count;
            var weight = totalMilestonePlanned > 0
                ? Math.Round((decimal)mPlanned * 100m / totalMilestonePlanned, 2)
                : fallbackWeight;
            var targetDate = DateOnly.TryParse(mIn.TargetDate, out var parsedMsDate)
                ? parsedMsDate
                : startDate.AddMonths(Math.Max(1, (int)Math.Ceiling((double)(i + 1) * handoverMonths / milestoneInputs.Count)));

            db.Set<Milestone>().Add(new Milestone
            {
                Id = "ms_" + Guid.NewGuid().ToString("N")[..14],
                ProjectId = projectId,
                WorkPackageId = wp.Id,
                Title = mIn.Title!.Trim(),
                SequenceOrder = i + 1,
                WeightPercentage = weight,
                TargetDate = targetDate,
                Status = "Pending",
                PlannedAmountMinorUnits = mPlanned,
                TotalClaimableAmountMinorUnits = mPlanned,
                CreatedAt = now
            });
        }

        var inviteRecord = new PrivateProjectInviteRecord
        {
            Id = "pinv_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = projectId,
            OrgId = orgId,
            CreatedByUserId = actor.UserId,
            InviteCode = inviteCode,
            InvitedOwnerEmail = normalizedEmail,
            InvitedOwnerName = input.OwnerName?.Trim(),
            InvitedOwnerPhone = input.OwnerPhone?.Trim(),
            RetentionPct = retentionPct,
            DefectLiabilityMonths = dlpMonths,
            PaymentTermsText = input.PaymentTermsText?.Trim(),
            Status = inviteStatus,
            ExpiresAt = now.AddDays(90),
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Set<ProjectStatusHistory>().Add(new ProjectStatusHistory
        {
            Id = inviteRecord.Id,
            ProjectId = projectId,
            PreviousStatus = PrivateProjectLinkingHelper.HistoryKindActive,
            NewStatus = inviteCode,
            ChangedByUserId = actor.UserId,
            ReasonOrNotes = PrivateProjectLinkingHelper.SerializePayload(inviteRecord),
            CreatedAt = now
        });

        if (matchedOwner is not null)
        {
            db.Set<Notification>().Add(new Notification
            {
                Id = "ntf_" + Guid.NewGuid().ToString("N")[..14],
                RecipientUserId = matchedOwner.Id,
                Category = "ProjectInvite",
                Title = "Project Workspace Invitation",
                Body = $"{org.TradingName} invited you to connect to {project.Title} ({projectCode}). Review & accept in My Projects.",
                DeepLinkRoute = "/projects",
                ProjectId = projectId,
                SourceEntityType = "Project",
                SourceEntityId = projectId,
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(ct);

        return Results.Created($"/v1/contractor/projects/{projectId}", new
        {
            id = project.Id,
            projectCode = project.ProjectCode,
            name = project.Title,
            clientName = matchedOwner?.FullName ?? input.OwnerName?.Trim() ?? "Owner Link Pending",
            clientContactEmail = normalizedEmail ?? string.Empty,
            district = project.District,
            location = project.Location,
            originType = "ContractorOriginated",
            privateOwnerLinkStatus = inviteStatus,
            inviteCode,
            invitedOwnerEmail = normalizedEmail,
            status = "ACTIVE",
            contractValueMinorUnits = project.ApprovedContractMinorUnits.ToString(),
            currency = "LKR",
            startDate = startDate.ToString("yyyy-MM-dd"),
            targetCompletionDate = endDate.ToString("yyyy-MM-dd"),
            progressPercentage = 0,
            organisationId = orgId,
            milestonesCreated = milestoneInputs.Count
        });
    }

    private static async Task<IResult> UpdateProjectOwnerInvite(
        string projectId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken ct)
    {
        var (actor, orgId, error) = await ResolveContractorAsync(http, db, ct, pmOnly: true);
        if (error is not null || actor is null) return error!;
        if (string.IsNullOrWhiteSpace(orgId)) return Results.Forbid();

        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.AwardedContractorOrgId == orgId, ct);
        if (project is null) return Results.NotFound();
        if (!string.IsNullOrWhiteSpace(project.OwnerUserId))
        {
            return Results.Conflict(new { error = "An Owner account is already linked to this project." });
        }

        var input = await http.Request.ReadFromJsonAsync<UpdateOwnerInviteInput>(ct);
        if (input is null) return Results.BadRequest(new { error = "Invite details are required." });

        var org = await db.Organisations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct);
        var existingRows = await db.Set<ProjectStatusHistory>()
            .Where(h => h.ProjectId == projectId && h.PreviousStatus == PrivateProjectLinkingHelper.HistoryKindActive)
            .OrderByDescending(h => h.CreatedAt)
            .ToListAsync(ct);

        var latestPayload = existingRows.Select(r => PrivateProjectLinkingHelper.TryDeserialize(r.ReasonOrNotes)).FirstOrDefault(p => p is not null);
        var now = DateTimeOffset.UtcNow;

        foreach (var old in existingRows)
        {
            old.PreviousStatus = PrivateProjectLinkingHelper.HistoryKindSuperseded;
        }

        var normalizedEmail = string.IsNullOrWhiteSpace(input.OwnerEmail)
            ? latestPayload?.InvitedOwnerEmail
            : input.OwnerEmail.Trim().ToLowerInvariant();
        User? matchedOwner = null;
        if (!string.IsNullOrWhiteSpace(normalizedEmail))
        {
            matchedOwner = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u =>
                    u.Email.ToLower() == normalizedEmail
                    && u.AccountCategory == AccountCategories.ProjectOwner
                    && u.AccountState == AccountStates.Active, ct);
        }

        var code = input.RegenerateCode || string.IsNullOrWhiteSpace(latestPayload?.InviteCode)
            ? await PrivateProjectLinkingHelper.GenerateUniqueInviteCodeAsync(db, ct)
            : latestPayload!.InviteCode;

        var status = matchedOwner is not null ? "PendingOwnerLink" : "PendingClaim";
        var updatedInvite = new PrivateProjectInviteRecord
        {
            Id = "pinv_" + Guid.NewGuid().ToString("N")[..14],
            ProjectId = projectId,
            OrgId = orgId,
            CreatedByUserId = actor.UserId,
            InviteCode = code,
            InvitedOwnerEmail = normalizedEmail,
            InvitedOwnerName = input.OwnerName?.Trim() ?? latestPayload?.InvitedOwnerName,
            InvitedOwnerPhone = input.OwnerPhone?.Trim() ?? latestPayload?.InvitedOwnerPhone,
            RetentionPct = latestPayload?.RetentionPct ?? RetentionPolicyCalculator.DefaultRetentionPct,
            DefectLiabilityMonths = latestPayload?.DefectLiabilityMonths ?? RetentionPolicyCalculator.DefaultDefectLiabilityMonths,
            PaymentTermsText = latestPayload?.PaymentTermsText,
            Status = status,
            ExpiresAt = now.AddDays(90),
            CreatedAt = now,
            UpdatedAt = now
        };

        project.PrivateOwnerLinkStatus = status;
        project.UpdatedAt = now;
        project.RowVersion += 1;

        db.Set<ProjectStatusHistory>().Add(new ProjectStatusHistory
        {
            Id = updatedInvite.Id,
            ProjectId = projectId,
            PreviousStatus = PrivateProjectLinkingHelper.HistoryKindActive,
            NewStatus = code,
            ChangedByUserId = actor.UserId,
            ReasonOrNotes = PrivateProjectLinkingHelper.SerializePayload(updatedInvite),
            CreatedAt = now
        });

        if (matchedOwner is not null)
        {
            db.Set<Notification>().Add(new Notification
            {
                Id = "ntf_" + Guid.NewGuid().ToString("N")[..14],
                RecipientUserId = matchedOwner.Id,
                Category = "ProjectInvite",
                Title = "Project Workspace Invitation",
                Body = $"{org?.TradingName ?? "Contractor"} invited you to connect to {project.Title} ({project.ProjectCode}).",
                DeepLinkRoute = "/projects",
                ProjectId = projectId,
                SourceEntityType = "Project",
                SourceEntityId = projectId,
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            projectId,
            privateOwnerLinkStatus = status,
            inviteCode = code,
            invitedOwnerEmail = normalizedEmail
        });
    }
}

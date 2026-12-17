using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildZync.Application.Abstractions;
using BuildZync.Application.Features.CompanyVault;
using BuildZync.Application.Features.OwnerAdvisory;
using BuildZync.Application.Features.OwnerDrafts;
using BuildZync.Application.Features.OwnerQuoteComparison;
using BuildZync.Application.Features.PrivateInvitations;
using BuildZync.Application.Features.Quotations;
using BuildZync.Application.Features.TenderApi;
using BuildZync.Application.Identity;
using BuildZync.Contracts;
using BuildZync.Contracts.Modules.Tender.Proposed;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Advisory;
using BuildZync.Domain.Modules.Commercial;
using BuildZync.Domain.Modules.Execution;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Projects;
using BuildZync.Domain.Modules.Projects.OwnerDraft;
using BuildZync.Domain.Modules.Tender;
using BuildZync.Domain.Modules.Tender.PrivateInvitation;
using BuildZync.Domain.Modules.Tender.Quotations;
using BuildZync.Infrastructure.Persistence;
using BuildZync.Infrastructure.Workers;
using Microsoft.EntityFrameworkCore;

namespace BuildZync.Api.Endpoints.Tender;

public sealed record OwnerAttachmentCreateRequest(
    string FileName,
    string MimeType,
    long FileSizeBytes,
    string? Category = null,
    string? FileUrl = null,
    string? Sha256 = null,
    string? FileAssetId = null);

public sealed record SavedContractorRequest(string OrganisationId);

public sealed record TenderAddendumCreateRequest(string? NoteText = null, string? Notes = null, string? AttachmentUrl = null);

public sealed record OwnerQuotationRejectRequest(string? Reason = null);

public sealed record TenderClarificationCreateRequest(
    string QuotationId,
    string MessageText,
    string? AttachmentUrl = null);

public sealed record OwnerContractorMatchRequest(
    string? ProjectId = null,
    string? District = null,
    string? ProjectType = null,
    string? ScopeText = null,
    string? CidaGrade = null,
    string? ClientOwnerUserId = null,
    string? ClientOrganisationId = null);

public sealed record OwnerScopeDraftAiRequest(
    string? ProjectId = null,
    string? ProjectType = null,
    string? District = null,
    string? Location = null,
    string? OwnerDescription = null,
    IReadOnlyList<string>? WorkAreas = null,
    IReadOnlyList<string>? Preferences = null,
    string? TimelineNote = null,
    string? TargetBudgetSummary = null,
    string? ClientOwnerUserId = null,
    string? Text = null,
    string? Locale = null,
    string? FinishTier = null,
    string? BuildingType = null);

public sealed record OwnerBudgetSanityAiRequest(
    string? ProjectId = null,
    string? ProjectType = null,
    string? District = null,
    string? ScopeNote = null,
    string? TargetBudgetMinorUnits = null,
    string? ClientOwnerUserId = null,
    double? AreaSqFt = null,
    string? BuildingType = null,
    long? PlannedBudgetMinorUnits = null);

public sealed record CompanyVaultIngestRequest(
    string? FileAssetId = null,
    string? DocumentTitle = null,
    string? DocType = null,
    string? MimeType = null,
    string? ClientOrganisationId = null);

public sealed record CompanyVaultQueryRequest(
    string? Question = null,
    IReadOnlyList<string>? PermittedSourceIds = null,
    int? MaxCitations = null,
    string? ClientOrganisationId = null);

public sealed record CompanyBoqEstimateRequest(
    string? Assumptions = null,
    string? Quantity = null,
    string? RateMinorUnits = null,
    string? ClientOrganisationId = null,
    string? InvitationId = null,
    string? DrawingUrl = null,
    string? BidStrategy = null,
    bool? FlagAmbiguousAsUnpriced = null,
    string? ScopeSummary = null,
    string? ProjectTitle = null,
    string? District = null,
    string? Category = null,
    string? SizeDescription = null,
    string? BudgetSummary = null);

public static class TenderCoreEndpoints
{
    public const bool RoutesPublished = true;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapTenderCoreEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // M2-01 Owner drafts list, draft delete & scope document attachments
        endpoints.MapGet("/v1/owner/projects", ListOwnerProjects).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapDelete("/v1/owner/projects/{projectId}", DeleteOwnerDraftProject).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/projects/{projectId}/mark-tender-ready", MarkProjectTenderReady).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/projects/{projectId}/status-history", GetProjectStatusHistory).WithTags("Shared - Tender & Public").RequireAuthorization();
        endpoints.MapGet("/v1/owner/projects/{projectId}/attachments", ListProjectAttachments).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/projects/{projectId}/attachments", AddProjectAttachment).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapDelete("/v1/owner/projects/{projectId}/attachments/{attachmentId}", DeleteProjectAttachment).WithTags("Owner - Tender & Agreements").RequireAuthorization();

        // M2-02 Public contractor profile detail & Owner saved contractors
        endpoints.MapGet("/v1/public/contractors/{organisationId}", ReadPublicContractor).WithTags("Shared - Tender & Public").RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/public/contractors/{organisationId}/media/{kind}", ReadPublicContractorMedia).WithTags("Shared - Tender & Public").WithSummary("Download public contractor thumbnail or cover image").RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/owner/saved-contractors", ListSavedContractors).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/saved-contractors", SaveContractor).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapDelete("/v1/owner/saved-contractors/{organisationId}", RemoveSavedContractor).WithTags("Owner - Tender & Agreements").RequireAuthorization();

        // M2-02 & M2-03 Private invitations, owner tracking, addenda, cancellations, contractor inbox & tender files
        endpoints.MapPost("/v1/owner/projects/{projectId}/tenders", IssuePrivateTender).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/owner/projects/{projectId}/tenders", ReadOwnerTenders).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/owner/tenders", ListAllOwnerTenders).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/tenders/{tenderId}/cancel", CancelOwnerTenderRound).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/projects/{projectId}/tenders/cancel", CancelOwnerProjectTenderRound).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/tenders/{tenderId}/invitations/{invitationId}/cancel", CancelSingleInvitation).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/projects/{projectId}/tenders/{tenderId}/invitations/{invitationId}/withdraw", CancelSingleInvitationByProject).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/tenders/{tenderId}/addenda", PublishAddendum).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/tenders/{tenderId}/addenda", ListTenderAddenda).WithTags("Shared - Tender & Public").RequireAuthorization();

        endpoints.MapGet("/v1/contractor/tenders", ListContractorTenders).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/contractor/tenders/inbox", ListContractorTenderInbox).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/contractor/tenders/{tenderId}", ReadContractorTender).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/contractor/tenders/{tenderId}/documents/{documentId}", ReadContractorSharedDocument).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/tenders/{tenderId}/acknowledge-addendum", AcknowledgeAddendum).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");

        // M2-04 & M2-05 Quotations (create, edit, submit, revise, read BOQ lines), Owner quote views & clarifications
        endpoints.MapPost("/v1/contractor/tenders/{tenderId}/quotes", CreateQuotation).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/contractor/tenders/{tenderId}/quotes", ListContractorQuotesForInvitation).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPatch("/v1/contractor/quotations/{quotationId}", EditQuotationDraft).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/quotations/{quotationId}/submit", SubmitQuotation).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/quotations/{quotationId}/withdraw", WithdrawQuotation).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/quotations/{quotationId}/revisions", ReviseQuotation).WithTags("Contractor - Tender & Agreements").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/quotations/{quotationId}/boq-lines", ReadQuotationLines).WithTags("Shared - Tender & Public").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/owner/projects/{projectId}/tenders/{tenderId}/quotes", ListOwnerSubmittedQuotes).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/owner/projects/{projectId}/quotes", ListOwnerProjectQuotes).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/owner/quotations/{quotationId}", ReadOwnerSubmittedQuote).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapPost("/v1/owner/quotations/{quotationId}/reject", RejectSubmittedQuote).WithTags("Owner - Tender & Agreements").RequireAuthorization();
        endpoints.MapGet("/v1/tender-clarifications", ListClarificationsByQuery).WithTags("Shared - Tender & Public").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/tender-clarifications/{quotationId}", ListClarifications).WithTags("Shared - Tender & Public").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/tender-clarifications", PostClarification).WithTags("Shared - Tender & Public").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");

        // M2-11 & M2-12 Owner advisory AI & Company AI Vault / BOQ estimator
        endpoints.MapPost("/v1/owner/ai/contractor-match", AdvisoryMatchContractors).WithTags("Owner - Advisory").RequireAuthorization();
        endpoints.MapPost("/v1/owner/ai/match-contractors", AdvisoryMatchContractors).WithTags("Owner - Advisory").RequireAuthorization();
        endpoints.MapPost("/v1/owner/ai/scope-draft", AdvisoryDraftScope).WithTags("Owner - Advisory").RequireAuthorization();
        endpoints.MapPost("/v1/owner/ai/budget-sanity", AdvisoryBudgetSanity).WithTags("Owner - Advisory").RequireAuthorization();
        endpoints.MapPost("/v1/contractor/ai-vault/ingest", VaultIngestDocument).WithTags("Contractor - Company & Vault").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/ai-vault/query", VaultQuery).WithTags("Contractor - Company & Vault").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/projects/{projectId}/ai-estimator/generate-boq", VaultGenerateBoq).WithTags("Contractor - Company & Vault").RequireAuthorization().RequireCors("BuildZyncSessionBrowser");

        return endpoints;
    }

    private static async Task PurgeExpiredTendersIfAvailableAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var cleanup = http.RequestServices.GetService<ExpiredTenderCleanupService>();
        if (cleanup is not null)
        {
            await cleanup.PurgeExpiredTendersAsync(cancellationToken: cancellationToken);
        }
    }

    private static async Task<IResult> ListOwnerProjects(
        HttpContext http,
        OwnerDraftApplicationService drafts,
        BuildZyncDbContext db,
        IObjectStorageService storage,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is not null)
        {
            await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);
        }
        var (gate, projects) = await drafts.ListForOwnerAsync(resolved.Actor, cancellationToken);
        if (!gate.Succeeded)
        {
            return ProblemResult(gate.Failure, http.TraceIdentifier);
        }

        var allProjIds = projects.Select(p => p.Id).ToArray();
        var activeRoundsByProject = allProjIds.Length == 0
            ? new Dictionary<string, TenderRound>(StringComparer.Ordinal)
            : (await db.Set<TenderRound>().AsNoTracking()
                .Where(r => allProjIds.Contains(r.ProjectId) && r.Status != "Cancelled")
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync(cancellationToken))
                .GroupBy(r => r.ProjectId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var activeAgreementRows = allProjIds.Length == 0
            ? []
            : await db.Set<Agreement>().AsNoTracking()
                .Where(a => allProjIds.Contains(a.ProjectId)
                         && a.Status != "Cancelled"
                         && a.Status != "Superseded")
                .OrderByDescending(a => a.AgreementVersion)
                .ThenByDescending(a => a.CreatedAt)
                .Select(a => new { a.ProjectId, a.Id, a.ActivatedAt, a.Status })
                .ToListAsync(cancellationToken);
        var pendingAgreementByProject = activeAgreementRows
            .GroupBy(a => a.ProjectId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var pendingAgreementProjectIds = activeAgreementRows
            .Where(a => a.ActivatedAt == null
                     && a.Status != "Activated"
                     && a.Status != "ActiveConfirmed")
            .Select(a => a.ProjectId)
            .ToHashSet(StringComparer.Ordinal);
        var coverUrls = await ResolveProjectCoverUrlsAsync(allProjIds, http, db, storage, cancellationToken);

        var statusFilter = http.Request.Query["status"].FirstOrDefault()?.Trim();
        if (string.Equals(statusFilter, "DRAFT", StringComparison.OrdinalIgnoreCase))
        {
            var draftItems = projects
                .Where(p => string.Equals(p.Status, OwnerDraftRules.StoredDraftStatus, StringComparison.Ordinal)
                    && !activeRoundsByProject.ContainsKey(p.Id)
                    && !pendingAgreementProjectIds.Contains(p.Id))
                .Select(p =>
                {
                    var mapped = TenderResponseMaps.Project(p);
                    coverUrls.TryGetValue(p.Id, out var coverUrl);
                    return new
                    {
                        id = mapped.ProjectId,
                        projectId = mapped.ProjectId,
                        projectCode = mapped.ProjectCode,
                        title = mapped.Title,
                        district = mapped.District,
                        location = mapped.Location,
                        projectType = mapped.ProjectType,
                        status = mapped.Status,
                        requestedHandoverMonths = mapped.RequestedHandoverMonths,
                        baselineBudgetMinorUnits = mapped.BaselineBudgetMinorUnits,
                        rowVersion = mapped.RowVersion,
                        eTag = mapped.ETag,
                        coverPhotoUrl = coverUrl,
                        coverImageUrl = coverUrl,
                        coverPhotoAsset = coverUrl
                    };
                })
                .ToArray();
            return JsonResult(StatusCodes.Status200OK, new { items = draftItems });
        }

        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            projects = projects
                .Where(p => string.Equals(p.Status, statusFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (projects.Count == 0)
        {
            return JsonResult(StatusCodes.Status200OK, new { items = Array.Empty<object>() });
        }

        var orgIds = projects
            .Where(p => p.AwardedContractorOrgId is not null)
            .Select(p => p.AwardedContractorOrgId!)
            .Distinct()
            .ToArray();
        var orgs = orgIds.Length == 0
            ? new Dictionary<string, Organisation>(StringComparer.Ordinal)
            : await db.Organisations.AsNoTracking()
                .Where(o => orgIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, cancellationToken);

        var projIds = projects.Select(p => p.Id).ToArray();
        var tasks = await db.Set<ProjectTask>().AsNoTracking()
            .Where(t => projIds.Contains(t.ProjectId) && t.PublishedToOwner)
            .ToListAsync(cancellationToken);
        var claims = await db.Set<MilestoneClaim>().AsNoTracking()
            .Where(c => projIds.Contains(c.ProjectId))
            .ToListAsync(cancellationToken);

        var items = projects.Select(p =>
        {
            Organisation? org = p.AwardedContractorOrgId is not null && orgs.TryGetValue(p.AwardedContractorOrgId, out var foundOrg)
                ? foundOrg
                : null;
            var pubTasks = tasks.Where(t => t.ProjectId == p.Id).ToList();
            var claimed = claims.Where(c => c.ProjectId == p.Id).Sum(c => c.TotalClaimedMinorUnits);
            var reported = pubTasks.Count > 0 ? pubTasks.Average(t => (double)t.CompletionPct) : (p.Status == "COMPLETED" ? 100.0 : 0.0);
            var accepted = pubTasks.Count > 0 ? pubTasks.Count(t => t.OwnerAccepted) * 100.0 / pubTasks.Count : (p.Status == "COMPLETED" ? 100.0 : 0.0);
            var mapped = TenderResponseMaps.Project(p);
            activeRoundsByProject.TryGetValue(p.Id, out var activeRound);
            var isDirectRound = activeRound is not null
                && (string.Equals(activeRound.Kind, "DirectQuotation", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(activeRound.Kind, "Direct", StringComparison.OrdinalIgnoreCase));
            string effectiveStatus;
            if (string.Equals(p.Status, "Active", StringComparison.OrdinalIgnoreCase))
            {
                effectiveStatus = "ACTIVE";
            }
            else if (string.Equals(p.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                effectiveStatus = "COMPLETED";
            }
            else if (string.Equals(p.Status, "Handover", StringComparison.OrdinalIgnoreCase))
            {
                effectiveStatus = "HANDOVER";
            }
            else if (pendingAgreementProjectIds.Contains(p.Id))
            {
                effectiveStatus = "AGREEMENT_PENDING";
            }
            else if (string.Equals(p.Status, OwnerDraftRules.StoredDraftStatus, StringComparison.Ordinal)
                && activeRound is not null)
            {
                effectiveStatus = isDirectRound ? "DIRECT_REQUEST" : "TENDER";
            }
            else
            {
                effectiveStatus = mapped.Status.ToUpperInvariant();
            }

            return new
            {
                id = mapped.ProjectId,
                projectId = mapped.ProjectId,
                agreementId = pendingAgreementByProject.TryGetValue(p.Id, out var agrId) ? agrId : null,
                projectCode = mapped.ProjectCode,
                title = mapped.Title,
                district = mapped.District,
                location = mapped.Location,
                siteLocation = mapped.Location,
                projectType = mapped.ProjectType,
                status = effectiveStatus,
                isDirect = isDirectRound,
                kind = activeRound?.Kind,
                requestedHandoverMonths = mapped.RequestedHandoverMonths,
                baselineBudgetMinorUnits = mapped.BaselineBudgetMinorUnits,
                rowVersion = mapped.RowVersion,
                etag = mapped.ETag,
                coverPhotoUrl = coverUrls.TryGetValue(p.Id, out var projCoverUrl) ? projCoverUrl : null,
                coverImageUrl = projCoverUrl,
                contractorName = org?.TradingName ?? "Awaiting Award",
                contractorGrade = org?.CidaGrade ?? "Pending",
                contractAmountMinorUnits = p.ApprovedContractMinorUnits,
                claimedAmountMinorUnits = claimed,
                paidAmountMinorUnits = p.TotalPaidMinorUnits,
                reportedProgress = Math.Round(reported, 1),
                acceptedProgress = Math.Round(accepted, 1),
                startDate = (p.StartDate ?? DateOnly.FromDateTime(p.CreatedAt.UtcDateTime)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                targetCompletionDate = (p.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(8))).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            };
        }).ToArray();

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> DeleteOwnerDraftProject(
        string projectId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null || !string.Equals(project.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        if (!string.Equals(project.Status, "DRAFT", StringComparison.OrdinalIgnoreCase))
        {
            return ProblemResult("not-draft", http.TraceIdentifier, "Only DRAFT projects can be deleted.");
        }

        var hasTenderOrAgreement =
            await db.Set<TenderRound>().AsNoTracking().AnyAsync(r => r.ProjectId == projectId, cancellationToken)
            || await db.Set<Agreement>().AsNoTracking().AnyAsync(a => a.ProjectId == projectId, cancellationToken);
        if (hasTenderOrAgreement)
        {
            return ProblemResult("transition-rejected", http.TraceIdentifier, "Cannot delete a project with tenders or agreements.");
        }

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await db.Set<ProjectAttachment>().Where(a => a.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
        await db.Set<ProjectStatusHistory>().Where(h => h.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
        db.Projects.Remove(project);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ListProjectAttachments(
        string projectId,
        HttpContext http,
        OwnerDraftApplicationService drafts,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var read = await drafts.ReadAsync(resolved.Actor, projectId, cancellationToken);
        if (!read.Succeeded || read.Project is null)
        {
            return ProblemResult(read.Failure, http.TraceIdentifier);
        }

        var items = await db.Set<ProjectAttachment>()
            .AsNoTracking()
            .Where(a => a.ProjectId == projectId)
            .OrderByDescending(a => a.CreatedAt)
            .ToArrayAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> AddProjectAttachment(
        string projectId,
        HttpContext http,
        OwnerDraftApplicationService drafts,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var read = await drafts.ReadAsync(resolved.Actor, projectId, cancellationToken);
        if (!read.Succeeded || read.Project is null || resolved.Actor is null)
        {
            return ProblemResult(read.Failure, http.TraceIdentifier);
        }

        var (ok, req) = await ReadJsonAsync<OwnerAttachmentCreateRequest>(http.Request, cancellationToken);
        if (!ok || req is null || string.IsNullOrWhiteSpace(req.FileName) || string.IsNullOrWhiteSpace(req.MimeType) || req.FileSizeBytes < 0)
        {
            return ProblemResult("invalid-metadata", http.TraceIdentifier, "Valid fileName, mimeType, and non-negative fileSizeBytes are required.");
        }

        var now = DateTimeOffset.UtcNow;
        var assetId = "ast_" + Guid.NewGuid().ToString("N");
        FileAsset asset;
        if (!string.IsNullOrWhiteSpace(req.FileAssetId))
        {
            var requestedAssetId = req.FileAssetId.Trim();
            var existing = await db.Set<FileAsset>().FirstOrDefaultAsync(
                a => a.Id == requestedAssetId
                    && a.UploadedByUserId == resolved.Actor.UserId
                    && (a.StorageState == "Active" || a.StorageState == "Stored"),
                cancellationToken);
            if (existing is null)
            {
                return ProblemResult("not-found", http.TraceIdentifier, "Uploaded file asset was not found or not completed.");
            }

            existing.ProjectId ??= projectId;
            existing.AccessClass = "ProjectPrivate";
            asset = existing;
        }
        else
        {
            var sha = !string.IsNullOrWhiteSpace(req.Sha256) && req.Sha256.Trim().Length == 64
                ? req.Sha256.Trim().ToLowerInvariant()
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{projectId}:{req.FileName}:{now.UtcTicks}"))).ToLowerInvariant();

            asset = new FileAsset
            {
                Id = assetId,
                ProjectId = projectId,
                OrgId = null,
                UploadedByUserId = resolved.Actor.UserId,
                ObjectKey = $"projects/{projectId}/scope/{assetId}/{req.FileName.Trim()}",
                MimeType = req.MimeType.Trim(),
                SizeBytes = req.FileSizeBytes,
                Sha256 = sha,
                AccessClass = "ProjectPrivate",
                StorageState = "Stored",
                CreatedAt = now
            };
            db.Set<FileAsset>().Add(asset);
        }

        var attachment = new ProjectAttachment
        {
            Id = "att_" + Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            UploaderUserId = resolved.Actor.UserId,
            FileName = req.FileName.Trim(),
            FileUrl = !string.IsNullOrWhiteSpace(req.FileAssetId) ? $"/v1/files/{asset.Id}/download-url" : null,
            FileSizeBytes = asset.SizeBytes > 0 ? asset.SizeBytes : req.FileSizeBytes,
            MimeType = asset.MimeType,
            Category = string.IsNullOrWhiteSpace(req.Category) ? "ScopeDocument" : req.Category.Trim(),
            CreatedAt = now,
            FileAssetId = asset.Id
        };

        db.Set<ProjectAttachment>().Add(attachment);
        await db.SaveChangesAsync(cancellationToken);

        return JsonResult(StatusCodes.Status201Created, attachment);
    }

    private static async Task<IResult> DeleteProjectAttachment(
        string projectId,
        string attachmentId,
        HttpContext http,
        OwnerDraftApplicationService drafts,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var read = await drafts.ReadAsync(resolved.Actor, projectId, cancellationToken);
        if (!read.Succeeded || read.Project is null)
        {
            return ProblemResult(read.Failure, http.TraceIdentifier);
        }

        var attachment = await db.Set<ProjectAttachment>()
            .FirstOrDefaultAsync(a => a.Id == attachmentId, cancellationToken);
        if (attachment is null)
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var inspect = drafts.InspectScopeDocument(resolved.Actor, read.Project, attachment);
        if (!inspect.Succeeded)
        {
            return ProblemResult(inspect.Failure, http.TraceIdentifier);
        }

        var sharedInTender = await db.Set<TenderInvitationDocument>()
            .AsNoTracking()
            .AnyAsync(doc => doc.ProjectAttachmentId == attachmentId && doc.RevokedAt == null, cancellationToken);
        if (sharedInTender)
        {
            return ProblemResult("transition-rejected", http.TraceIdentifier, "Cannot delete an attachment currently shared in an active tender.");
        }

        db.Set<ProjectAttachment>().Remove(attachment);
        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ReadPublicContractor(
        string organisationId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var org = await db.Organisations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == organisationId, cancellationToken);
        if (org is null || !PrivateInvitationRules.IsEligible(org, DateOnly.FromDateTime(DateTime.UtcNow)))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var card = PrivateInvitationRules.Search([org], new ContractorDirectoryFilter(null, null, null), DateOnly.FromDateTime(DateTime.UtcNow))
            .Directory?.SingleOrDefault();
        if (card is null)
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var externalizedCard = card with
        {
            ThumbnailUrl = ExternalizeOversizedContractorImage(http.Request, org.Id, "thumbnail", card.ThumbnailUrl),
            CoverImageUrl = ExternalizeOversizedContractorImage(http.Request, org.Id, "cover", card.CoverImageUrl)
        };

        var portfolio = await db.Set<OrganisationPortfolioItem>()
            .AsNoTracking()
            .Where(item => item.OrgId == org.Id)
            .OrderBy(item => item.Id)
            .ToArrayAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new { contractor = externalizedCard, portfolio });
    }

    internal static string? ExternalizeOversizedContractorImage(
        HttpRequest request,
        string organisationId,
        string kind,
        string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || url.Length <= 16_384)
        {
            return url;
        }

        var hashBytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url));
        var versionTag = Convert.ToHexString(hashBytes.AsSpan(0, 4)).ToLowerInvariant();
        var path = $"/v1/public/contractors/{Uri.EscapeDataString(organisationId)}/media/{kind}?v={versionTag}";
        return request.Host.HasValue
            ? $"{request.Scheme}://{request.Host.Value}{path}"
            : path;
    }

    private static async Task<IResult> ReadPublicContractorMedia(
        string organisationId,
        string kind,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var normalizedKind = kind.Trim().ToLowerInvariant();
        if (normalizedKind is not ("cover" or "thumbnail"))
        {
            return Results.NotFound();
        }

        var row = await db.Organisations.AsNoTracking()
            .Where(o => o.Id == organisationId)
            .Select(o => new { o.ThumbnailUrl, o.CoverImageUrl })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return Results.NotFound();
        }

        var rawUrl = normalizedKind == "thumbnail" ? row.ThumbnailUrl : row.CoverImageUrl;
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !rawUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return Results.NotFound();
        }

        var commaIndex = rawUrl.IndexOf(',');
        if (commaIndex <= 5)
        {
            return Results.NotFound();
        }

        var header = rawUrl[5..commaIndex];
        var base64Index = header.IndexOf(";base64", StringComparison.OrdinalIgnoreCase);
        if (base64Index < 0)
        {
            return Results.NotFound();
        }

        var contentType = header[..base64Index];
        if (string.IsNullOrWhiteSpace(contentType))
        {
            contentType = "image/jpeg";
        }

        try
        {
            var bytes = Convert.FromBase64String(rawUrl[(commaIndex + 1)..].Trim());
            http.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Bytes(bytes, contentType);
        }
        catch (FormatException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> ListSavedContractors(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var items = await db.Set<OwnerSavedContractor>()
            .AsNoTracking()
            .Where(row => row.OwnerUserId == resolved.Actor.UserId)
            .OrderByDescending(row => row.SavedAt)
            .ToArrayAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> SaveContractor(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<SavedContractorRequest>(http.Request, cancellationToken);
        if (!ok || req is null || string.IsNullOrWhiteSpace(req.OrganisationId))
        {
            return ProblemResult("invalid-metadata", http.TraceIdentifier);
        }

        var org = await db.Organisations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == req.OrganisationId.Trim(), cancellationToken);
        if (org is null || !PrivateInvitationRules.IsEligible(org, DateOnly.FromDateTime(DateTime.UtcNow)))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var existing = await db.Set<OwnerSavedContractor>()
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OwnerUserId == resolved.Actor.UserId && s.OrgId == org.Id, cancellationToken);
        if (existing is not null)
        {
            return JsonResult(StatusCodes.Status200OK, existing);
        }

        var saved = new OwnerSavedContractor
        {
            Id = "sav_" + Guid.NewGuid().ToString("N"),
            OwnerUserId = resolved.Actor.UserId,
            OrgId = org.Id,
            SavedAt = DateTimeOffset.UtcNow
        };
        db.Set<OwnerSavedContractor>().Add(saved);
        await db.SaveChangesAsync(cancellationToken);
        return JsonResult(StatusCodes.Status201Created, saved);
    }

    private static async Task<IResult> RemoveSavedContractor(
        string organisationId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        await db.Set<OwnerSavedContractor>()
            .Where(s => s.OwnerUserId == resolved.Actor.UserId && s.OrgId == organisationId)
            .ExecuteDeleteAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> IssuePrivateTender(
        string projectId,
        HttpContext http,
        PrivateInvitationApplicationService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<TenderIssueRequest>(http.Request, cancellationToken);
        if (!ok) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var mapped = TenderRequestMaps.Issue(projectId, req);
        if (!mapped.Accepted) return ProblemResult(mapped.Failure, http.TraceIdentifier);

        var hasOpenRound = await db.Set<TenderRound>().AsNoTracking()
            .AnyAsync(r => r.ProjectId == projectId && r.Status == RoundStatuses.Open, cancellationToken);
        if (hasOpenRound)
        {
            return ProblemResult("duplicate-firm", http.TraceIdentifier, "An open tender round already exists for this project.");
        }

        var outcome = await service.IssueAsync(resolved.Actor, mapped.Value!, cancellationToken);
        if (!outcome.Succeeded || outcome.Round is null || outcome.Invitations is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        // Share genuine scope attachments & notify invited contractor PMs
        var attachments = await db.Set<ProjectAttachment>()
            .AsNoTracking()
            .Where(a => a.ProjectId == projectId
                     && a.Category != "CoverPhoto"
                     && a.Category != "ScopeDescription"
                     && a.FileName != "tender-description.txt")
            .ToArrayAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var invitedOrgIds = outcome.Invitations.Select(i => i.OrgId).Distinct(StringComparer.Ordinal).ToArray();
        var pmByOrg = await db.Organisations.AsNoTracking()
            .Where(o => invitedOrgIds.Contains(o.Id) && o.OwnerPmUserId != null)
            .ToDictionaryAsync(o => o.Id, o => o.OwnerPmUserId!, cancellationToken);
        var pmIds = pmByOrg.Values.Distinct(StringComparer.Ordinal).ToArray();
        var activeUsers = pmIds.Length == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await db.Users.AsNoTracking().Where(u => pmIds.Contains(u.Id) && u.AccountState == "Active").Select(u => u.Id).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var changesPending = false;

        foreach (var invitation in outcome.Invitations)
        {
            foreach (var attachment in attachments)
            {
                db.Set<TenderInvitationDocument>().Add(new TenderInvitationDocument
                {
                    Id = "tid_" + Guid.NewGuid().ToString("N"),
                    TenderInvitationId = invitation.Id,
                    ProjectAttachmentId = attachment.Id,
                    SharedAt = now,
                    CreatedByUserId = resolved.Actor.UserId
                });
                changesPending = true;
            }

            if (pmByOrg.TryGetValue(invitation.OrgId, out var pmUserId) && activeUsers.Contains(pmUserId))
            {
                db.Set<Notification>().Add(new Notification
                {
                    Id = "ntf_" + Guid.NewGuid().ToString("N"),
                    RecipientUserId = pmUserId,
                    Category = "TenderInvitation",
                    Title = $"New Tender Invitation — {invitation.TenderTitle}",
                    Body = $"You have been invited to submit a quotation by {invitation.SubmissionDeadline:yyyy-MM-dd}.",
                    DeepLinkRoute = $"/tenders/{invitation.Id}",
                    IsRead = false,
                    ProjectId = projectId,
                    SourceEntityType = nameof(TenderInvitation),
                    SourceEntityId = invitation.Id,
                    CreatedAt = now
                });
                changesPending = true;
            }
        }

        if (changesPending)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return JsonResult(StatusCodes.Status201Created, TenderResponseMaps.Round(outcome.Round, outcome.Invitations));
    }

    private static async Task<IResult> ReadOwnerTenders(
        string projectId,
        HttpContext http,
        PrivateInvitationApplicationService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is not null)
        {
            await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);
        }
        var outcome = await service.ReadForOwnerAsync(resolved.Actor, projectId, cancellationToken);
        if (!outcome.Succeeded || outcome.Invitations is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);

        var rounds = await db.Set<TenderRound>()
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.CreatedAt)
            .ToArrayAsync(cancellationToken);

        var orgIds = outcome.Invitations.Select(i => i.OrgId).Distinct().ToArray();
        var orgs = orgIds.Length == 0
            ? new Dictionary<string, Organisation>(StringComparer.Ordinal)
            : await db.Organisations.AsNoTracking()
                .Where(o => orgIds.Contains(o.Id))
                .ToDictionaryAsync(o => o.Id, cancellationToken);

        var submittedQuotes = await db.Set<Quotation>().AsNoTracking()
            .Where(q => q.ProjectId == projectId
                     && q.Status != QuotationStatuses.Draft
                     && q.Status != "Withdrawn")
            .ToListAsync(cancellationToken);
        var quotes = submittedQuotes
            .Where(q => !string.IsNullOrWhiteSpace(q.TenderInvitationId))
            .GroupBy(q => q.TenderInvitationId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(q => q.VersionNo).First(),
                StringComparer.Ordinal);
        var quotesByOrg = submittedQuotes
            .GroupBy(q => q.OrgId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(q => q.VersionNo).First(),
                StringComparer.Ordinal);

        var sharedAttachments = await db.Set<ProjectAttachment>().AsNoTracking()
            .Where(a => a.ProjectId == projectId
                     && a.Category != "CoverPhoto"
                     && a.Category != "ScopeDescription"
                     && a.FileName != "tender-description.txt")
            .OrderBy(a => a.CreatedAt)
            .Select(a => new { a.Id, a.FileName })
            .ToListAsync(cancellationToken);

        var nowUtc = DateTimeOffset.UtcNow;
        var primaryRound = rounds.FirstOrDefault();
        var primaryInv = outcome.Invitations.FirstOrDefault();
        var primaryTiming = primaryInv is not null
            ? TenderResponseMaps.ResolveTimingWindows(primaryInv, rounds.FirstOrDefault(r => r.Id == primaryInv.TenderRoundId) ?? primaryRound)
            : (ExpiresAt: (DateTimeOffset?)null, AwardClosesAt: (DateTimeOffset?)null, SubmissionWindowDays: 5, AwardWindowDays: 10);

        var enrichedInvitations = outcome.Invitations.Select(inv =>
        {
            orgs.TryGetValue(inv.OrgId, out var org);
            if (!quotes.TryGetValue(inv.Id, out var quote))
            {
                quotesByOrg.TryGetValue(inv.OrgId, out quote);
            }
            var invRound = rounds.FirstOrDefault(r => r.Id == inv.TenderRoundId) ?? primaryRound;
            var timing = TenderResponseMaps.ResolveTimingWindows(inv, invRound);
            var effectiveQuotationId = quote?.Id ?? inv.SubmittedQuotationId;
            var effectiveStatus = inv.Status switch
            {
                InvitationStatuses.Awarded or InvitationStatuses.NotSelected or "Cancelled" or "Declined" or "Expired" => inv.Status,
                _ when quote is not null => "QuoteSubmitted",
                InvitationStatuses.Invited or "Accepted" when nowUtc > timing.ExpiresAt || inv.SubmissionDeadline < DateOnly.FromDateTime(nowUtc.UtcDateTime) => "Expired",
                InvitationStatuses.Invited => "PendingResponse",
                _ => inv.Status
            };

            return new
            {
                id = inv.Id,
                invitationId = inv.Id,
                tenderId = inv.TenderRoundId,
                tenderRoundId = inv.TenderRoundId,
                projectId = inv.ProjectId,
                contractorId = inv.OrgId,
                organisationId = inv.OrgId,
                orgId = inv.OrgId,
                contractorName = org?.TradingName ?? org?.LegalName ?? "Contractor",
                tradingName = org?.TradingName ?? "Contractor",
                contractorGrade = org?.CidaGrade ?? "CIDA",
                cidaGrade = org?.CidaGrade ?? "CIDA",
                contractorLogo = org?.CoverImageUrl ?? "assets/images/phase1/contractor_logo.png",
                status = effectiveStatus,
                submissionDeadline = inv.SubmissionDeadline.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                submissionDeadlineAt = timing.ExpiresAt.ToString("O"),
                expiresAt = timing.ExpiresAt.ToString("O"),
                awardClosesAt = timing.AwardClosesAt.ToString("O"),
                submissionWindowDays = timing.SubmissionWindowDays,
                awardWindowDays = timing.AwardWindowDays,
                submittedQuotationId = effectiveQuotationId,
                quotationId = effectiveQuotationId,
                quotedAmountMinorUnits = quote?.TotalBidMinorUnits,
                quoteSubmittedAt = quote?.SubmittedAt?.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                respondedAt = inv.AcceptedAt?.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
                declinedReason = inv.DeclinedReason
            };
        }).ToArray();

        var activeAgreement = await db.Set<Agreement>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.Status != "Cancelled" && a.Status != "Superseded")
            .OrderByDescending(a => a.AgreementVersion)
            .Select(a => new { a.Id, a.QuotationId })
            .FirstOrDefaultAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new
        {
            projectId,
            projectTitle = project?.Title ?? "Project Tender",
            projectDistrict = project?.District ?? "Colombo",
            hasAgreement = activeAgreement is not null,
            agreementId = activeAgreement?.Id,
            selectedQuotationId = activeAgreement?.QuotationId,
            submissionWindowDays = primaryTiming.SubmissionWindowDays,
            awardWindowDays = primaryTiming.AwardWindowDays,
            submissionDeadlineAt = primaryTiming.ExpiresAt?.ToString("O"),
            awardClosesAt = primaryTiming.AwardClosesAt?.ToString("O"),
            createdAt = primaryRound?.CreatedAt.ToString("O"),
            sharedAttachmentIds = sharedAttachments.Select(a => a.Id).ToArray(),
            sharedAttachmentNames = sharedAttachments.Select(a => a.FileName).ToArray(),
            rounds,
            invitations = enrichedInvitations
        });
    }

    private static async Task<IResult> CancelOwnerTenderRound(
        string tenderId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var round = await db.Set<TenderRound>().FirstOrDefaultAsync(r => r.Id == tenderId, cancellationToken);
        if (round is null || !string.Equals(round.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var activeAgreement = await db.Set<Agreement>().AsNoTracking()
            .AnyAsync(a => a.ProjectId == round.ProjectId && a.Status != "Cancelled" && a.Status != "Superseded", cancellationToken);
        if (activeAgreement)
        {
            return ProblemResult("transition-rejected", http.TraceIdentifier, "Cancel the pending agreement before cancelling this tender round.");
        }

        var now = DateTimeOffset.UtcNow;
        round.Status = "Cancelled";
        var invitations = await db.Set<TenderInvitation>()
            .Where(i => i.TenderRoundId == tenderId && (i.Status == InvitationStatuses.Invited || i.Status == "Accepted" || i.Status == "QuoteSubmitted"))
            .ToListAsync(cancellationToken);
        var invIds = invitations.Select(i => i.Id).ToArray();
        foreach (var inv in invitations)
        {
            inv.Status = "Cancelled";
            inv.UpdatedAt = now;
        }
        if (invIds.Length > 0)
        {
            var docsToRevoke = await db.Set<TenderInvitationDocument>()
                .Where(d => invIds.Contains(d.TenderInvitationId) && d.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var doc in docsToRevoke)
            {
                doc.RevokedAt = now;
            }
            var draftQuotes = await db.Set<Quotation>()
                .Where(q => invIds.Contains(q.TenderInvitationId) && q.Status == QuotationStatuses.Draft)
                .ToListAsync(cancellationToken);
            foreach (var dq in draftQuotes)
            {
                dq.Status = "Withdrawn";
                dq.UpdatedAt = now;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        return JsonResult(StatusCodes.Status200OK, TenderResponseMaps.Round(round, invitations));
    }

    private static async Task<IResult> CancelSingleInvitation(
        string tenderId,
        string invitationId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var invitation = await db.Set<TenderInvitation>()
            .FirstOrDefaultAsync(i => i.Id == invitationId && i.TenderRoundId == tenderId, cancellationToken);
        if (invitation is null || !string.Equals(invitation.InvitedByUserId, resolved.Actor.UserId, StringComparison.Ordinal))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        if (invitation.Status is "Declined" or "Expired" or "Cancelled")
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier);
        }

        var now = DateTimeOffset.UtcNow;
        invitation.Status = "Cancelled";
        invitation.UpdatedAt = now;
        var docsToRevoke = await db.Set<TenderInvitationDocument>()
            .Where(d => d.TenderInvitationId == invitation.Id && d.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var doc in docsToRevoke)
        {
            doc.RevokedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        return JsonResult(StatusCodes.Status200OK, TenderResponseMaps.Invitation(invitation));
    }

    private static async Task<IResult> PublishAddendum(
        string tenderId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var round = await db.Set<TenderRound>().FirstOrDefaultAsync(r => r.Id == tenderId, cancellationToken);
        if (round is null || !string.Equals(round.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var (ok, req) = await ReadJsonAsync<TenderAddendumCreateRequest>(http.Request, cancellationToken);
        var resolvedNoteText = (!string.IsNullOrWhiteSpace(req?.NoteText) ? req!.NoteText : req?.Notes)?.Trim();
        if (!ok || req is null || string.IsNullOrWhiteSpace(resolvedNoteText))
        {
            return ProblemResult("invalid-metadata", http.TraceIdentifier);
        }

        round.ScopeVersion += 1;
        var addendum = new TenderAddendumNote
        {
            Id = "add_" + Guid.NewGuid().ToString("N"),
            ProjectId = round.ProjectId,
            TenderRoundId = round.Id,
            AuthorUserId = resolved.Actor.UserId,
            NoteText = resolvedNoteText,
            AttachmentUrl = req.AttachmentUrl,
            VersionNo = round.ScopeVersion,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Set<TenderAddendumNote>().Add(addendum);
        await db.SaveChangesAsync(cancellationToken);
        return JsonResult(StatusCodes.Status201Created, addendum);
    }

    private static async Task<IResult> ListContractorTenders(
        HttpContext http,
        PrivateInvitationApplicationService service,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is not null)
        {
            await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);
        }
        var outcome = await service.ListOwnAsync(resolved.Actor, cancellationToken);
        if (!outcome.Succeeded || outcome.Invitations is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        return JsonResult(StatusCodes.Status200OK, new { items = outcome.Invitations.Select(TenderResponseMaps.Invitation).ToArray() });
    }

    private static async Task<Dictionary<string, string>> ReadScopeDescriptionsAsync(
        BuildZyncDbContext db,
        IObjectStorageService storage,
        string[] projectIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (projectIds.Length == 0)
        {
            return result;
        }

        var descAssets = await db.Set<ProjectAttachment>().AsNoTracking()
            .Where(a => projectIds.Contains(a.ProjectId)
                     && a.FileAssetId != null
                     && (a.Category == "ScopeDescription" || a.FileName == "tender-description.txt"))
            .OrderByDescending(a => a.CreatedAt)
            .Join(
                db.Set<FileAsset>().AsNoTracking(),
                a => a.FileAssetId,
                f => f.Id,
                (a, f) => new { a.ProjectId, f.ObjectKey })
            .ToListAsync(cancellationToken);

        foreach (var item in descAssets)
        {
            if (result.ContainsKey(item.ProjectId) || string.IsNullOrWhiteSpace(item.ObjectKey))
            {
                continue;
            }

            try
            {
                var bytes = await storage.TryReadBytesAsync(item.ObjectKey, cancellationToken);
                if (bytes is { Length: > 0 })
                {
                    var text = Encoding.UTF8.GetString(bytes).Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        result[item.ProjectId] = text;
                    }
                }
            }
            catch
            {
                // Non-blocking fallback to default summary if object storage is unavailable
            }
        }

        return result;
    }

    private static async Task<IResult> ListContractorTenderInbox(
        HttpContext http,
        PrivateInvitationApplicationService service,
        BuildZyncDbContext db,
        IObjectStorageService storage,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is not null)
        {
            await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);
        }
        var outcome = await service.ListOwnAsync(resolved.Actor, cancellationToken);
        if (!outcome.Succeeded || outcome.Invitations is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var invitations = outcome.Invitations;
        if (invitations.Count == 0)
        {
            return JsonResult(StatusCodes.Status200OK, new { items = Array.Empty<object>() });
        }

        var projectIds = invitations.Select(i => i.ProjectId).Distinct().ToArray();
        var roundIds = invitations.Select(i => i.TenderRoundId).Distinct().ToArray();
        var orgIds = invitations.Select(i => i.OrgId).Distinct().ToArray();
        var invIds = invitations.Select(i => i.Id).ToArray();

        var projects = await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var rounds = await db.Set<TenderRound>().AsNoTracking().Where(r => roundIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancellationToken);
        var orgs = await db.Organisations.AsNoTracking().Where(o => orgIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, cancellationToken);
        var ownerIds = projects.Values.Where(p => p.OwnerUserId != null).Select(p => p.OwnerUserId!).Distinct().ToArray();
        var owners = await db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, cancellationToken);
        var addenda = await db.Set<TenderAddendumNote>().AsNoTracking().Where(a => roundIds.Contains(a.TenderRoundId)).OrderByDescending(a => a.VersionNo).ToListAsync(cancellationToken);
        var ackRows = await db.Set<AuditLogEvent>().AsNoTracking()
            .Where(a => a.ActionType == "AddendumAcknowledged" && invIds.Contains(a.EntityId))
            .Select(a => new { a.EntityId, a.Summary })
            .ToListAsync(cancellationToken);
        var ackedVersionByInv = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in ackRows)
        {
            var parsedVer = ParseAcknowledgedVersion(row.Summary);
            if (!ackedVersionByInv.TryGetValue(row.EntityId, out var prev) || parsedVer > prev)
            {
                ackedVersionByInv[row.EntityId] = parsedVer;
            }
        }
        var scopeDescriptions = await ReadScopeDescriptionsAsync(db, storage, projectIds, cancellationToken);
        var coverUrls = await ResolveProjectCoverUrlsAsync(projectIds, http, db, storage, cancellationToken);
        var sharedDocs = await db.Set<TenderInvitationDocument>().AsNoTracking()
            .Where(d => invIds.Contains(d.TenderInvitationId) && d.RevokedAt == null)
            .Join(db.Set<ProjectAttachment>().AsNoTracking(), d => d.ProjectAttachmentId, a => a.Id, (d, a) => new
            {
                d.TenderInvitationId,
                id = d.Id,
                fileAssetId = a.FileAssetId,
                name = a.FileName,
                type = a.MimeType,
                sizeBytes = a.FileSizeBytes,
                category = a.Category
            })
            .Where(d => d.category != "CoverPhoto" && d.category != "ScopeDescription" && d.name != "tender-description.txt")
            .ToListAsync(cancellationToken);

        var nowUtc = DateTimeOffset.UtcNow;
        var todayUtc = DateOnly.FromDateTime(nowUtc.UtcDateTime);
        var submittedInvIds = (await db.Set<Quotation>().AsNoTracking()
            .Where(q => invIds.Contains(q.TenderInvitationId) && q.Status == QuotationStatuses.Submitted)
            .Select(q => q.TenderInvitationId)
            .Distinct()
            .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        var enriched = invitations.Select(inv =>
        {
            projects.TryGetValue(inv.ProjectId, out var proj);
            rounds.TryGetValue(inv.TenderRoundId, out var rnd);
            orgs.TryGetValue(inv.OrgId, out var org);
            var timing = TenderResponseMaps.ResolveTimingWindows(inv, rnd);
            var hasSubmittedQuote = submittedInvIds.Contains(inv.Id)
                || string.Equals(inv.Status, "Submitted", StringComparison.OrdinalIgnoreCase)
                || string.Equals(inv.Status, "QuoteSubmitted", StringComparison.OrdinalIgnoreCase);
            var isSubmissionClosed = inv.SubmissionDeadline < todayUtc || nowUtc > timing.ExpiresAt;
            var effectiveInboxStatus = inv.Status switch
            {
                "Awarded" or "NotSelected" or "Cancelled" or "Declined" or "Expired" => inv.Status,
                _ when hasSubmittedQuote => "QuoteSubmitted",
                "Invited" => isSubmissionClosed ? "Expired" : "PendingResponse",
                "Accepted" when isSubmissionClosed => "Expired",
                _ => inv.Status
            };
            User? owner = proj?.OwnerUserId != null && owners.TryGetValue(proj.OwnerUserId, out var ow) ? ow : null;
            var scopeVer = rnd?.ScopeVersion ?? 1;
            var roundAddenda = addenda.Where(a => a.TenderRoundId == inv.TenderRoundId).ToList();
            var ackedVer = ackedVersionByInv.TryGetValue(inv.Id, out var ver) ? ver : 1;
            var isDisclosed = rnd?.TargetBudgetDisclosed ?? false;
            var ownerBudget = isDisclosed && proj?.BaselineBudgetMinorUnits != null ? proj.BaselineBudgetMinorUnits.Value / 100m : (decimal?)null;
            var isActivatedForOrg = proj is not null
                && (string.Equals(proj.Status, "Active", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(proj.Status, "Handover", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(proj.Status, "Completed", StringComparison.OrdinalIgnoreCase))
                && string.Equals(proj.AwardedContractorOrgId, inv.OrgId, StringComparison.Ordinal);

            return new
            {
                id = inv.Id,
                invitationId = inv.Id,
                tenderRoundId = inv.TenderRoundId,
                projectId = inv.ProjectId,
                projectTitle = proj?.Title ?? $"Project {inv.ProjectId}",
                projectDistrict = proj?.District ?? "Sri Lanka",
                projectCategory = proj?.ProjectType ?? "Residential",
                coverImageUrl = coverUrls.TryGetValue(inv.ProjectId, out var tenderCoverUrl) ? tenderCoverUrl : null,
                contractorOrgId = inv.OrgId,
                contractorName = org?.TradingName ?? string.Empty,
                isDirectRequest = string.Equals(rnd?.Kind, "Direct", StringComparison.OrdinalIgnoreCase) || string.Equals(rnd?.Kind, "DirectQuotation", StringComparison.OrdinalIgnoreCase),
                isProjectActivated = isActivatedForOrg,
                projectStatus = proj?.Status,
                scopeVersion = scopeVer,
                acknowledgedScopeVersion = Math.Min(scopeVer, ackedVer),
                submissionWindowDays = timing.SubmissionWindowDays,
                awardWindowDays = timing.AwardWindowDays,
                acceptanceValidityDays = timing.AwardWindowDays,
                sentAt = inv.CreatedAt.ToString("O"),
                expiresAt = timing.ExpiresAt.ToString("O"),
                submissionDeadlineAt = timing.ExpiresAt.ToString("O"),
                awardClosesAt = timing.AwardClosesAt.ToString("O"),
                status = effectiveInboxStatus,
                ownerBudgetDisclosedLkr = ownerBudget,
                declineExplanation = inv.DeclinedReason,
                ownerName = owner?.FullName ?? "Project Owner",
                ownerUserId = proj?.OwnerUserId ?? string.Empty,
                addendumNotes = roundAddenda.Select(a => new
                {
                    version = a.VersionNo,
                    note = a.NoteText,
                    issuedAt = a.CreatedAt.ToString("O"),
                    addendumId = a.Id
                }).ToArray(),
                scope = proj is null ? null : new
                {
                    category = proj.ProjectType,
                    district = proj.District,
                    sizeDescription = $"{(proj.RequestedHandoverMonths > 0 ? proj.RequestedHandoverMonths : 8)} Months Scope",
                    requestedStartDate = (proj.StartDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30))).ToString("yyyy-MM-dd"),
                    targetCompletionDate = (proj.ExpectedCompletionDate ?? DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(proj.RequestedHandoverMonths > 0 ? proj.RequestedHandoverMonths : 8))).ToString("yyyy-MM-dd"),
                    scopeSummary = scopeDescriptions.TryGetValue(proj.Id, out var scopeDesc) && !string.IsNullOrWhiteSpace(scopeDesc)
                        ? scopeDesc
                        : $"{proj.ProjectType} — {proj.Title} ({proj.District})",
                    isBudgetDisclosed = isDisclosed,
                    ownerBudgetLkr = ownerBudget,
                    privateSiteAddress = isActivatedForOrg ? proj.Location : "Disclosed upon dual agreement",
                    unlockedSiteAddress = isActivatedForOrg ? proj.Location : null,
                    attachments = sharedDocs.Where(d => d.TenderInvitationId == inv.Id).Select(d => new
                    {
                        id = d.id,
                        fileAssetId = d.fileAssetId,
                        name = d.name,
                        sizeLabel = $"{Math.Max(1, d.sizeBytes / 1024)} KB",
                        type = d.type
                    }).ToArray()
                }
            };
        })
        .Where(item => !item.isProjectActivated)
        .ToArray();

        return JsonResult(StatusCodes.Status200OK, new { items = enriched });
    }

    private static int ParseAcknowledgedVersion(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return 1;
        const string marker = "scope version ";
        var idx = summary.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 2;
        var rest = summary[(idx + marker.Length)..].Trim().TrimEnd('.');
        return int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1
            ? parsed
            : 2;
    }

    private static async Task<IResult> ReadContractorTender(
        string tenderId,
        HttpContext http,
        PrivateInvitationApplicationService service,
        BuildZyncDbContext db,
        IObjectStorageService storage,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is not null)
        {
            await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);
        }
        var outcome = await service.ReadOwnAsync(resolved.Actor, tenderId, cancellationToken);
        if (!outcome.Succeeded || outcome.Invitations is null || outcome.Invitations.Count != 1)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var invitation = outcome.Invitations[0];
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == invitation.ProjectId, cancellationToken);
        var round = await db.Set<TenderRound>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == invitation.TenderRoundId, cancellationToken);
        var scopeDescriptions = await ReadScopeDescriptionsAsync(db, storage, [invitation.ProjectId], cancellationToken);
        var coverUrls = await ResolveProjectCoverUrlsAsync([invitation.ProjectId], http, db, storage, cancellationToken);
        coverUrls.TryGetValue(invitation.ProjectId, out var singleCoverUrl);
        var documents = await db.Set<TenderInvitationDocument>()
            .AsNoTracking()
            .Where(d => d.TenderInvitationId == invitation.Id && d.RevokedAt == null)
            .Join(
                db.Set<ProjectAttachment>().AsNoTracking(),
                d => d.ProjectAttachmentId,
                a => a.Id,
                (d, a) => new
                {
                    documentId = d.Id,
                    d.ProjectAttachmentId,
                    a.FileAssetId,
                    a.FileName,
                    a.MimeType,
                    a.FileSizeBytes,
                    a.Category,
                    d.SharedAt
                })
            .Where(d => d.Category != "CoverPhoto" && d.Category != "ScopeDescription" && d.FileName != "tender-description.txt")
            .ToArrayAsync(cancellationToken);
        var addenda = await db.Set<TenderAddendumNote>()
            .AsNoTracking()
            .Where(a => a.TenderRoundId == invitation.TenderRoundId)
            .OrderByDescending(a => a.VersionNo)
            .ToArrayAsync(cancellationToken);
        var isActivatedForOrg = project is not null
            && string.Equals(project.Status, "Active", StringComparison.OrdinalIgnoreCase)
            && string.Equals(project.AwardedContractorOrgId, invitation.OrgId, StringComparison.Ordinal);

        var timing = TenderResponseMaps.ResolveTimingWindows(invitation, round);
        return JsonResult(StatusCodes.Status200OK, new
        {
            invitation = TenderResponseMaps.Invitation(invitation, round),
            submissionWindowDays = timing.SubmissionWindowDays,
            awardWindowDays = timing.AwardWindowDays,
            acceptanceValidityDays = timing.AwardWindowDays,
            sentAt = invitation.CreatedAt.ToString("O"),
            expiresAt = timing.ExpiresAt.ToString("O"),
            awardClosesAt = timing.AwardClosesAt.ToString("O"),
            project = project is null ? null : new
            {
                project.Id,
                project.Title,
                project.District,
                location = isActivatedForOrg ? project.Location : "Disclosed upon dual agreement",
                project.ProjectType,
                coverImageUrl = singleCoverUrl,
                scopeSummary = scopeDescriptions.TryGetValue(project.Id, out var scopeDesc) && !string.IsNullOrWhiteSpace(scopeDesc)
                    ? scopeDesc
                    : $"{project.ProjectType} — {project.Title} ({project.District})",
                baselineBudgetMinorUnits = round is { TargetBudgetDisclosed: true }
                    ? project.BaselineBudgetMinorUnits?.ToString(CultureInfo.InvariantCulture)
                    : null
            },
            scopeVersion = round?.ScopeVersion ?? 1,
            documents,
            addenda
        });
    }

    private static async Task<IResult> ReadContractorSharedDocument(
        string tenderId,
        string documentId,
        HttpContext http,
        PrivateInvitationApplicationService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.ReadSharedDocumentAsync(resolved.Actor, tenderId, documentId, cancellationToken);
        if (!outcome.Succeeded || outcome.Document is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var attachment = await db.Set<ProjectAttachment>()
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == outcome.Document.ProjectAttachmentId, cancellationToken);
        return JsonResult(StatusCodes.Status200OK, new
        {
            outcome.Document.DocumentId,
            outcome.Document.InvitationId,
            outcome.Document.ProjectAttachmentId,
            attachment?.FileAssetId,
            attachment?.FileName,
            attachment?.MimeType,
            attachment?.FileSizeBytes
        });
    }

    private static async Task<IResult> AcknowledgeAddendum(
        string tenderId,
        HttpContext http,
        PrivateInvitationApplicationService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var read = await service.ReadOwnAsync(resolved.Actor, tenderId, cancellationToken);
        if (!read.Succeeded || read.Invitations is null || read.Invitations.Count != 1 || resolved.Actor is null)
        {
            return ProblemResult(read.Failure, http.TraceIdentifier);
        }

        var invitation = read.Invitations[0];
        if (invitation.Status is "Cancelled" or "Declined" or "Expired" or "Awarded" or "NotSelected")
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, "This tender invitation is closed and cannot acknowledge addenda.");
        }

        var round = await db.Set<TenderRound>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == invitation.TenderRoundId, cancellationToken);
        var hasAgreement = await db.Set<Agreement>().AsNoTracking()
            .AnyAsync(a => a.ProjectId == invitation.ProjectId && a.Status != "Cancelled" && a.Status != "Superseded", cancellationToken);
        if (hasAgreement || (round is not null && !string.Equals(round.Status, RoundStatuses.Open, StringComparison.OrdinalIgnoreCase)))
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, "This tender round is closed or in the agreement stage.");
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(TenderInvitation),
            EntityId = invitation.Id,
            ActionType = "AddendumAcknowledged",
            ActorUserId = resolved.Actor.UserId,
            ActorRole = resolved.Actor.Role.ToString(),
            ActorOrgId = invitation.OrgId,
            ProjectId = invitation.ProjectId,
            Summary = $"Acknowledged tender addendum scope version {round?.ScopeVersion ?? 1}.",
            OccurredAt = DateTimeOffset.UtcNow,
            RequestId = http.TraceIdentifier
        });
        await db.SaveChangesAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new
        {
            invitationId = invitation.Id,
            acknowledgedScopeVersion = round?.ScopeVersion ?? 1
        });
    }

    private static async Task<IResult?> ValidateQuotationWindowAsync(
        BuildZyncDbContext db,
        string invitationId,
        bool isRevision,
        bool requireAddendumAck,
        string traceId,
        CancellationToken cancellationToken)
    {
        var invitation = await db.Set<TenderInvitation>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == invitationId, cancellationToken);
        if (invitation is null) return ProblemResult("not-found", traceId);

        if (invitation.Status is "Cancelled" or "Declined" or "Expired" or "Awarded" or "NotSelected")
        {
            return ProblemResult("invalid-transition", traceId, $"Cannot prepare or submit a quotation when invitation status is {invitation.Status}.");
        }

        if (isRevision && invitation.Status is not ("Accepted" or "QuoteSubmitted" or "Invited"))
        {
            return ProblemResult("invalid-transition", traceId);
        }

        var round = await db.Set<TenderRound>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == invitation.TenderRoundId, cancellationToken);
        if (round is null || !string.Equals(round.Status, RoundStatuses.Open, StringComparison.OrdinalIgnoreCase))
        {
            return ProblemResult("invalid-transition", traceId, "This tender round is no longer open for quotations.");
        }

        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var timing = TenderResponseMaps.ResolveTimingWindows(invitation, round);
        if (invitation.SubmissionDeadline < today || now > timing.ExpiresAt)
        {
            return ProblemResult("invalid-transition", traceId, "The tender submission deadline has passed.");
        }

        var hasAgreement = await db.Set<Agreement>().AsNoTracking()
            .AnyAsync(a => a.ProjectId == invitation.ProjectId && a.Status != "Cancelled" && a.Status != "Superseded", cancellationToken);
        if (hasAgreement)
        {
            return ProblemResult("invalid-transition", traceId, "A quotation selection/agreement is already active for this project.");
        }

        var org = await db.Organisations.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == invitation.OrgId, cancellationToken);
        if (org is null || !PrivateInvitationRules.IsEligible(org, today))
        {
            return ProblemResult("firm-ineligible", traceId, "Contractor firm verification is missing, revoked, or expired.");
        }

        if (requireAddendumAck && round.ScopeVersion > 1)
        {
            var ackSummaries = await db.Set<AuditLogEvent>().AsNoTracking()
                .Where(a => a.EntityType == nameof(TenderInvitation)
                         && a.EntityId == invitation.Id
                         && a.ActionType == "AddendumAcknowledged")
                .Select(a => a.Summary)
                .ToListAsync(cancellationToken);
            var maxAck = ackSummaries.Count == 0 ? 1 : ackSummaries.Max(ParseAcknowledgedVersion);
            if (maxAck < round.ScopeVersion)
            {
                return ProblemResult("invalid-transition", traceId, $"Acknowledge tender addendum v{round.ScopeVersion} before submitting your quotation.");
            }
        }

        return null;
    }

    private static async Task<IResult> CreateQuotation(
        string tenderId,
        HttpContext http,
        QuotationApplicationService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.ContractorPm) return ProblemResult("wrong-role", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<QuotationWriteRequest>(http.Request, cancellationToken);
        if (!ok) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var mapped = TenderRequestMaps.Quotation(tenderId, req);
        if (!mapped.Accepted) return ProblemResult(mapped.Failure, http.TraceIdentifier);

        var windowError = await ValidateQuotationWindowAsync(db, tenderId, isRevision: false, requireAddendumAck: false, http.TraceIdentifier, cancellationToken);
        if (windowError is not null) return windowError;

        var outcome = await service.CreateAsync(resolved.Actor, mapped.Value!, cancellationToken);
        if (!outcome.Succeeded || outcome.Quotation is null || outcome.Lines is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var dto = TenderResponseMaps.Quotation(outcome.Quotation, outcome.Lines);
        return JsonResult(StatusCodes.Status201Created, dto, dto.ETag);
    }

    private static async Task<IResult> ListContractorQuotesForInvitation(
        string tenderId,
        HttpContext http,
        QuotationApplicationService service,
        IQuotationStore quoteStore,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.ListOwnAsync(resolved.Actor, tenderId, cancellationToken);
        if (!outcome.Succeeded || outcome.History is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var items = new List<QuotationDetail>(outcome.History.Count);
        foreach (var quotation in outcome.History)
        {
            var lines = await quoteStore.ListLinesAsync(quotation.Id, cancellationToken);
            items.Add(TenderResponseMaps.Quotation(quotation, lines));
        }

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> EditQuotationDraft(
        string quotationId,
        HttpContext http,
        QuotationApplicationService service,
        IQuotationStore quoteStore,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.ContractorPm) return ProblemResult("wrong-role", http.TraceIdentifier);

        var precondition = TenderPreconditions.ParseIfMatch(http.Request.Headers.IfMatch.ToString());
        if (!precondition.Succeeded) return ProblemResult(precondition.Failure, http.TraceIdentifier);

        var existing = await quoteStore.FindQuotationAsync(quotationId, cancellationToken);
        if (existing is null) return ProblemResult("not-found", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<QuotationWriteRequest>(http.Request, cancellationToken);
        if (!ok) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var mapped = TenderRequestMaps.Quotation(existing.TenderInvitationId, req);
        if (!mapped.Accepted) return ProblemResult(mapped.Failure, http.TraceIdentifier);

        var windowError = await ValidateQuotationWindowAsync(db, existing.TenderInvitationId, isRevision: existing.VersionNo > 1, requireAddendumAck: false, http.TraceIdentifier, cancellationToken);
        if (windowError is not null) return windowError;

        var outcome = await service.ReplaceDraftAsync(resolved.Actor, quotationId, mapped.Value!, precondition.RowVersion, cancellationToken);
        if (!outcome.Succeeded || outcome.Quotation is null || outcome.Lines is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var dto = TenderResponseMaps.Quotation(outcome.Quotation, outcome.Lines);
        return JsonResult(StatusCodes.Status200OK, dto, dto.ETag);
    }

    private static async Task<IResult> SubmitQuotation(
        string quotationId,
        HttpContext http,
        QuotationApplicationService service,
        IQuotationStore quoteStore,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.ContractorPm) return ProblemResult("wrong-role", http.TraceIdentifier);

        var precondition = TenderPreconditions.ParseIfMatch(http.Request.Headers.IfMatch.ToString());
        if (!precondition.Succeeded) return ProblemResult(precondition.Failure, http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<TenderAcceptRequest>(http.Request, cancellationToken);
        if (!ok) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var existingQuote = await quoteStore.FindQuotationAsync(quotationId, cancellationToken);
        if (existingQuote is null) return ProblemResult("not-found", http.TraceIdentifier);
        var windowError = await ValidateQuotationWindowAsync(db, existingQuote.TenderInvitationId, isRevision: existingQuote.VersionNo > 1, requireAddendumAck: true, http.TraceIdentifier, cancellationToken);
        if (windowError is not null) return windowError;

        var outcome = await service.SubmitAsync(resolved.Actor, quotationId, precondition.RowVersion, req?.OrganisationId, cancellationToken);
        if (!outcome.Succeeded || outcome.Quotation is null || outcome.Lines is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var now = DateTimeOffset.UtcNow;
        var invitation = await db.Set<TenderInvitation>().FirstOrDefaultAsync(i => i.Id == outcome.Quotation.TenderInvitationId, cancellationToken);
        if (invitation is not null)
        {
            invitation.SubmittedQuotationId = outcome.Quotation.Id;
            invitation.Status = "QuoteSubmitted";
            invitation.AcceptedAt ??= now;
            invitation.UpdatedAt = now;

            var ownerExists = await db.Users.AsNoTracking().AnyAsync(u => u.Id == invitation.InvitedByUserId && u.AccountState == "Active", cancellationToken);
            if (ownerExists)
            {
                db.Set<Notification>().Add(new Notification
                {
                    Id = "ntf_" + Guid.NewGuid().ToString("N"),
                    RecipientUserId = invitation.InvitedByUserId,
                    Category = "QuotationSubmitted",
                    Title = $"Quotation v{outcome.Quotation.VersionNo} Submitted",
                    Body = $"A contractor submitted quotation {outcome.Quotation.QuotationRefNo} for {invitation.TenderTitle}.",
                    DeepLinkRoute = $"/projects/{outcome.Quotation.ProjectId}/tenders",
                    IsRead = false,
                    ProjectId = outcome.Quotation.ProjectId,
                    SourceEntityType = nameof(Quotation),
                    SourceEntityId = outcome.Quotation.Id,
                    CreatedAt = now
                });
            }
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Quotation),
            EntityId = outcome.Quotation.Id,
            ActionType = "QuotationSubmitted",
            ActorUserId = resolved.Actor.UserId,
            ActorRole = resolved.Actor.Role.ToString(),
            ActorOrgId = outcome.Quotation.OrgId,
            ProjectId = outcome.Quotation.ProjectId,
            Summary = $"Submitted quotation version {outcome.Quotation.VersionNo}.",
            OccurredAt = now,
            RequestId = http.TraceIdentifier
        });
        await db.SaveChangesAsync(cancellationToken);

        var dto = TenderResponseMaps.Quotation(outcome.Quotation, outcome.Lines);
        return JsonResult(StatusCodes.Status200OK, dto, dto.ETag);
    }

    private static async Task<IResult> WithdrawQuotation(
        string quotationId,
        HttpContext http,
        IQuotationStore quoteStore,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.ContractorPm) return ProblemResult("wrong-role", http.TraceIdentifier);

        var quote = await db.Set<Quotation>().FirstOrDefaultAsync(q => q.Id == quotationId, cancellationToken);
        if (quote is null) return ProblemResult("not-found", http.TraceIdentifier);

        var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
            .Where(m => m.UserId == resolved.Actor.UserId)
            .ToListAsync(cancellationToken);
        if (!PrivateInvitationRules.ActivePmOrgIds(resolved.Actor.UserId, memberships).Contains(quote.OrgId, StringComparer.Ordinal))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var hasAgreement = await db.Set<Agreement>().AsNoTracking()
            .AnyAsync(a => a.ProjectId == quote.ProjectId && a.Status != "Cancelled" && a.Status != "Superseded", cancellationToken);
        if (hasAgreement)
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, "Cannot withdraw or modify quotations once this project has entered the agreement stage.");
        }

        var currentInv = await db.Set<TenderInvitation>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == quote.TenderInvitationId, cancellationToken);
        if (currentInv is not null && currentInv.Status is "Cancelled" or "Declined" or "Expired" or "Awarded" or "NotSelected")
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, $"Cannot withdraw quotation when invitation status is {currentInv.Status}.");
        }

        if (string.Equals(quote.Status, "Withdrawn", StringComparison.Ordinal))
        {
            var lines = await quoteStore.ListLinesAsync(quote.Id, cancellationToken);
            return JsonResult(StatusCodes.Status200OK, TenderResponseMaps.Quotation(quote, lines));
        }

        var now = DateTimeOffset.UtcNow;
        quote.Status = "Withdrawn";
        quote.UpdatedAt = now;
        quote.RowVersion += 1;

        var invitation = await db.Set<TenderInvitation>().FirstOrDefaultAsync(i => i.Id == quote.TenderInvitationId, cancellationToken);
        if (invitation is not null && string.Equals(invitation.SubmittedQuotationId, quote.Id, StringComparison.Ordinal))
        {
            var priorSubmitted = await db.Set<Quotation>().AsNoTracking()
                .Where(q => q.TenderInvitationId == invitation.Id && q.Id != quote.Id && q.Status == QuotationStatuses.Submitted)
                .OrderByDescending(q => q.VersionNo)
                .FirstOrDefaultAsync(cancellationToken);
            invitation.SubmittedQuotationId = priorSubmitted?.Id;
            if (priorSubmitted is null && string.Equals(invitation.Status, "QuoteSubmitted", StringComparison.Ordinal))
            {
                invitation.Status = "Accepted";
            }
            invitation.UpdatedAt = now;
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Quotation),
            EntityId = quote.Id,
            ActionType = "QuotationWithdrawn",
            ActorUserId = resolved.Actor.UserId,
            ActorRole = resolved.Actor.Role.ToString(),
            ActorOrgId = quote.OrgId,
            ProjectId = quote.ProjectId,
            Summary = $"Contractor withdrew quotation v{quote.VersionNo}.",
            OccurredAt = now,
            RequestId = http.TraceIdentifier
        });
        await db.SaveChangesAsync(cancellationToken);

        var remainingLines = await quoteStore.ListLinesAsync(quote.Id, cancellationToken);
        var dto = TenderResponseMaps.Quotation(quote, remainingLines);
        return JsonResult(StatusCodes.Status200OK, dto, dto.ETag);
    }

    private static async Task<IResult> ReviseQuotation(
        string quotationId,
        HttpContext http,
        QuotationApplicationService service,
        IQuotationStore quoteStore,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.ContractorPm) return ProblemResult("wrong-role", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<TenderAcceptRequest>(http.Request, cancellationToken);
        if (!ok) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var existingQuote = await quoteStore.FindQuotationAsync(quotationId, cancellationToken);
        if (existingQuote is null) return ProblemResult("not-found", http.TraceIdentifier);
        var windowError = await ValidateQuotationWindowAsync(db, existingQuote.TenderInvitationId, isRevision: true, requireAddendumAck: false, http.TraceIdentifier, cancellationToken);
        if (windowError is not null) return windowError;

        var outcome = await service.ReviseAsync(resolved.Actor, quotationId, req?.OrganisationId, cancellationToken);
        if (!outcome.Succeeded || outcome.Quotation is null || outcome.Lines is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var dto = TenderResponseMaps.Quotation(outcome.Quotation, outcome.Lines);
        return JsonResult(StatusCodes.Status201Created, dto, dto.ETag);
    }

    private static async Task<IResult> ReadQuotationLines(
        string quotationId,
        HttpContext http,
        QuotationApplicationService quoteService,
        OwnerQuoteComparisonService comparisonService,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);

        if (resolved.Actor.Role == ActorRole.Owner)
        {
            var ownerOutcome = await comparisonService.ReadSubmittedAsync(resolved.Actor, quotationId, null, cancellationToken);
            if (!ownerOutcome.Succeeded || ownerOutcome.Detail is null)
            {
                return ProblemResult(ownerOutcome.Failure, http.TraceIdentifier);
            }
            return JsonResult(StatusCodes.Status200OK, ownerOutcome.Detail);
        }

        var outcome = await quoteService.ReadAsync(resolved.Actor, quotationId, cancellationToken);
        if (!outcome.Succeeded || outcome.Quotation is null || outcome.Lines is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var contractorDto = TenderResponseMaps.Quotation(outcome.Quotation, outcome.Lines);
        return JsonResult(StatusCodes.Status200OK, contractorDto, contractorDto.ETag);
    }

    private static async Task<IResult> ListOwnerSubmittedQuotes(
        string projectId,
        string tenderId,
        HttpContext http,
        OwnerQuoteComparisonService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.CompareAsync(resolved.Actor, projectId, null, cancellationToken);
        var mapped = TenderResponseMaps.Comparison(outcome, tenderId);
        if (!mapped.Accepted)
        {
            return ProblemResult(mapped.Failure, http.TraceIdentifier);
        }

        var activeAgreement = await db.Set<Agreement>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.Status != "Cancelled" && a.Status != "Superseded")
            .OrderByDescending(a => a.AgreementVersion)
            .Select(a => new { a.QuotationId })
            .FirstOrDefaultAsync(cancellationToken);

        var body = activeAgreement is not null
            ? mapped.Value! with
            {
                HasAgreement = true,
                SelectedQuotationId = activeAgreement.QuotationId
            }
            : mapped.Value!;

        return JsonResult(StatusCodes.Status200OK, body);
    }

    private static async Task<IResult> ReadOwnerSubmittedQuote(
        string quotationId,
        HttpContext http,
        OwnerQuoteComparisonService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.ReadSubmittedAsync(resolved.Actor, quotationId, null, cancellationToken);
        if (!outcome.Succeeded || outcome.Detail is null)
        {
            return ProblemResult(outcome.Failure, http.TraceIdentifier);
        }

        var d = outcome.Detail;
        var quoteRow = await db.Set<Quotation>().AsNoTracking()
            .FirstOrDefaultAsync(q => q.Id == quotationId, cancellationToken);
        var quoteProjectId = outcome.ProjectId ?? quoteRow?.ProjectId ?? string.Empty;
        var activeQuoteAgreement = string.IsNullOrWhiteSpace(quoteProjectId)
            ? null
            : await db.Set<Agreement>().AsNoTracking()
                .Where(a => a.ProjectId == quoteProjectId && a.Status != "Cancelled" && a.Status != "Superseded")
                .OrderByDescending(a => a.AgreementVersion)
                .Select(a => new { a.Id, a.QuotationId })
                .FirstOrDefaultAsync(cancellationToken);

        var inclusions = new List<string>();
        var exclusions = new List<string>();
        var attachments = new List<object>();
        if (!string.IsNullOrWhiteSpace(quoteRow?.PaymentTermsText))
        {
            try
            {
                using var doc = JsonDocument.Parse(quoteRow.PaymentTermsText);
                if (doc.RootElement.TryGetProperty("inclusions", out var incEl) && incEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in incEl.EnumerateArray())
                    {
                        var val = item.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) inclusions.Add(val);
                    }
                }
                if (doc.RootElement.TryGetProperty("exclusions", out var excEl) && excEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in excEl.EnumerateArray())
                    {
                        var val = item.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) exclusions.Add(val);
                    }
                }
                if (doc.RootElement.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in attEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var attName = item.TryGetProperty("name", out var nEl) ? nEl.GetString()
                            : (item.TryGetProperty("fileName", out var fnEl) ? fnEl.GetString() : null);
                        if (string.IsNullOrWhiteSpace(attName)) continue;

                        var attId = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        var fileAssetId = item.TryGetProperty("fileAssetId", out var faEl) ? faEl.GetString() : null;
                        var attType = item.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                        var mimeType = item.TryGetProperty("mimeType", out var mtEl) ? mtEl.GetString() : null;
                        var sizeBytes = item.TryGetProperty("sizeBytes", out var szEl) && szEl.ValueKind == JsonValueKind.Number
                            ? szEl.GetInt64()
                            : 0L;
                        var attUrl = item.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                        var uploadedAt = item.TryGetProperty("uploadedAt", out var upEl) ? upEl.GetString() : null;

                        if (string.IsNullOrWhiteSpace(attUrl) && !string.IsNullOrWhiteSpace(fileAssetId))
                        {
                            attUrl = $"/v1/files/{Uri.EscapeDataString(fileAssetId)}/download-url";
                        }

                        attachments.Add(new
                        {
                            id = string.IsNullOrWhiteSpace(attId) ? (fileAssetId ?? Guid.NewGuid().ToString("N")) : attId,
                            fileAssetId = string.IsNullOrWhiteSpace(fileAssetId) ? null : fileAssetId,
                            name = attName.Trim(),
                            fileName = attName.Trim(),
                            type = string.IsNullOrWhiteSpace(attType) ? "pdf" : attType.Trim(),
                            mimeType = string.IsNullOrWhiteSpace(mimeType) ? null : mimeType.Trim(),
                            sizeBytes,
                            url = attUrl,
                            uploadedAt = string.IsNullOrWhiteSpace(uploadedAt)
                                ? (quoteRow.SubmittedAt ?? quoteRow.UpdatedAt).ToString("O")
                                : uploadedAt
                        });
                    }
                }
            }
            catch (JsonException)
            {
                // Plain payment terms text
            }
        }

        if (attachments.Count == 0 && !string.IsNullOrWhiteSpace(quoteRow?.BoqFileUrl))
        {
            var rawUrl = quoteRow.BoqFileUrl.Trim();
            var fallbackName = Path.GetFileName(rawUrl.Split('?')[0]);
            if (string.IsNullOrWhiteSpace(fallbackName)) fallbackName = "BOQ-Document.pdf";
            attachments.Add(new
            {
                id = $"boq_{quoteRow.Id}",
                fileAssetId = (string?)null,
                name = fallbackName,
                fileName = fallbackName,
                type = "pdf",
                mimeType = "application/pdf",
                sizeBytes = 0L,
                url = rawUrl,
                uploadedAt = (quoteRow.SubmittedAt ?? quoteRow.UpdatedAt).ToString("O")
            });
        }

        var clarificationRows = await db.Set<QuotationClarification>().AsNoTracking()
            .Where(c => c.QuotationId == quotationId)
            .OrderBy(c => c.SentAt)
            .ToArrayAsync(cancellationToken);
        var clrSenderIds = clarificationRows.Select(r => r.SenderUserId).Distinct().ToArray();
        var clrSenders = clrSenderIds.Length == 0
            ? new Dictionary<string, User>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking().Where(u => clrSenderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, cancellationToken);
        var clarificationMessages = clarificationRows.Select(c =>
        {
            clrSenders.TryGetValue(c.SenderUserId, out var u);
            var isContractor = string.Equals(u?.AccountCategory, AccountCategories.ContractorPm, StringComparison.Ordinal);
            var role = isContractor ? "ContractorPM" : "Owner";
            return new
            {
                id = c.Id,
                quotationId = c.QuotationId,
                senderUserId = c.SenderUserId,
                recipientUserId = c.RecipientUserId,
                senderRole = role,
                authorRole = isContractor ? "CONTRACTOR" : "OWNER",
                senderName = u?.FullName ?? role,
                authorName = u?.FullName ?? role,
                isOwner = !isContractor,
                messageText = c.MessageText,
                message = c.MessageText,
                attachmentUrl = c.AttachmentUrl,
                sentAt = c.SentAt,
                timestamp = c.SentAt.ToString("O")
            };
        }).ToArray();

        return JsonResult(StatusCodes.Status200OK, new
        {
            id = d.QuotationId,
            quotationId = d.QuotationId,
            projectId = outcome.ProjectId ?? quoteRow?.ProjectId ?? string.Empty,
            invitationId = d.InvitationId,
            tenderId = d.TenderRoundId,
            tenderRoundId = d.TenderRoundId,
            contractorId = d.OrganisationId,
            organisationId = d.OrganisationId,
            contractorName = d.TradingName ?? "Contractor",
            tradingName = d.TradingName,
            contractorGrade = d.CidaGrade ?? "CIDA",
            cidaGrade = d.CidaGrade,
            status = string.Equals(activeQuoteAgreement?.QuotationId, d.QuotationId, StringComparison.Ordinal)
                ? "Awarded"
                : (quoteRow?.Status ?? "Submitted"),
            hasAgreement = activeQuoteAgreement is not null,
            agreementId = activeQuoteAgreement?.Id,
            selectionReady = d.SelectionReady,
            version = d.VersionNo ?? 1,
            versionNo = d.VersionNo ?? 1,
            submittedAt = d.SubmittedAt,
            submittedByUserId = d.SubmittedByUserId,
            totalAmountMinorUnits = d.TotalBidMinorUnits ?? 0,
            totalBidMinorUnits = d.TotalBidMinorUnits ?? 0,
            durationMonths = d.ProposedDurationMonths ?? 6,
            proposedDurationMonths = d.ProposedDurationMonths ?? 6,
            validityDays = d.ValidityDays ?? 14,
            proposedStartDate = quoteRow?.ProposedStartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            proposedEndDate = quoteRow?.EstimatedCompletionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            validityDate = quoteRow?.SubmittedAt?.AddDays(d.ValidityDays ?? 14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            hasUnpricedLines = d.HasUnpricedLines,
            storedTotalMatchesPricedLines = d.StoredTotalMatchesPricedLines,
            inclusions,
            exclusions,
            attachments,
            clarificationMessages,
            lines = d.Lines
        });
    }

    private static async Task<IResult> ListClarifications(
        string quotationId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);

        var (authorized, quote, _) = await ResolveClarificationAccessAsync(resolved.Actor, quotationId, db, cancellationToken);
        if (!authorized || quote is null) return ProblemResult("not-found", http.TraceIdentifier);

        var rows = await db.Set<QuotationClarification>()
            .AsNoTracking()
            .Where(c => c.QuotationId == quotationId)
            .OrderBy(c => c.SentAt)
            .ToArrayAsync(cancellationToken);

        var senderIds = rows.Select(r => r.SenderUserId).Distinct().ToArray();
        var senders = senderIds.Length == 0
            ? new Dictionary<string, User>()
            : await db.Users.AsNoTracking().Where(u => senderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, cancellationToken);

        var items = rows.Select(c =>
        {
            senders.TryGetValue(c.SenderUserId, out var u);
            var isContractor = string.Equals(u?.AccountCategory, AccountCategories.ContractorPm, StringComparison.Ordinal);
            var role = u?.AccountCategory switch
            {
                AccountCategories.ContractorPm => "ContractorPM",
                AccountCategories.PlatformAdmin => "Admin",
                _ => "Owner"
            };
            return new
            {
                id = c.Id,
                quotationId = c.QuotationId,
                senderUserId = c.SenderUserId,
                recipientUserId = c.RecipientUserId,
                senderRole = role,
                authorRole = isContractor ? "CONTRACTOR" : "OWNER",
                senderName = u?.FullName ?? role,
                authorName = u?.FullName ?? role,
                isOwner = !isContractor,
                messageText = c.MessageText,
                message = c.MessageText,
                attachmentUrl = c.AttachmentUrl,
                sentAt = c.SentAt,
                timestamp = c.SentAt.ToString("O"),
                scopeVersion = 1
            };
        }).ToArray();

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> PostClarification(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<TenderClarificationCreateRequest>(http.Request, cancellationToken);
        if (!ok || req is null || string.IsNullOrWhiteSpace(req.QuotationId) || string.IsNullOrWhiteSpace(req.MessageText))
        {
            return ProblemResult("invalid-metadata", http.TraceIdentifier);
        }

        var (authorized, quote, recipientUserId) = await ResolveClarificationAccessAsync(resolved.Actor, req.QuotationId, db, cancellationToken);
        if (!authorized || quote is null || recipientUserId is null)
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var clarificationInv = await db.Set<TenderInvitation>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == quote.TenderInvitationId, cancellationToken);
        if (clarificationInv is not null && clarificationInv.Status is "Cancelled" or "Declined" or "Expired" or "NotSelected")
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, "This tender invitation is closed; new clarifications are disabled.");
        }

        var blockedByAgreement = await db.Set<Agreement>().AsNoTracking()
            .AnyAsync(a => a.ProjectId == quote.ProjectId && a.Status != "Cancelled" && a.Status != "Superseded" && a.OrgId != quote.OrgId, cancellationToken);
        if (blockedByAgreement)
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, "Another contractor has been selected for this tender.");
        }

        var message = new QuotationClarification
        {
            Id = "clr_" + Guid.NewGuid().ToString("N"),
            QuotationId = quote.Id,
            SenderUserId = resolved.Actor.UserId,
            RecipientUserId = recipientUserId,
            MessageText = req.MessageText.Trim(),
            AttachmentUrl = req.AttachmentUrl,
            SentAt = DateTimeOffset.UtcNow
        };
        db.Set<QuotationClarification>().Add(message);
        await db.SaveChangesAsync(cancellationToken);

        var sender = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == resolved.Actor.UserId, cancellationToken);
        var isContractor = resolved.Actor.Role == ActorRole.ContractorPm;
        var role = isContractor ? "ContractorPM" : "Owner";
        return JsonResult(StatusCodes.Status201Created, new
        {
            id = message.Id,
            clarificationId = message.Id,
            quotationId = message.QuotationId,
            senderUserId = message.SenderUserId,
            recipientUserId = message.RecipientUserId,
            senderRole = role,
            authorRole = isContractor ? "CONTRACTOR" : "OWNER",
            senderName = sender?.FullName ?? role,
            authorName = sender?.FullName ?? role,
            isOwner = !isContractor,
            messageText = message.MessageText,
            message = message.MessageText,
            attachmentUrl = message.AttachmentUrl,
            sentAt = message.SentAt,
            timestamp = message.SentAt.ToString("O"),
            scopeVersion = 1
        });
    }

    private static async Task<IResult> AdvisoryMatchContractors(
        HttpContext http,
        OwnerAdvisoryService advisory,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var (ok, req) = await ReadJsonAsync<OwnerContractorMatchRequest>(http.Request, cancellationToken);
        if (!ok || req is null) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var result = await advisory.MatchAsync(
            resolved.Actor,
            new MatchInput(req.ProjectId, req.District, req.ProjectType, req.ScopeText, req.CidaGrade, req.ClientOwnerUserId, req.ClientOrganisationId),
            quota: null,
            cancellationToken);
        if (!result.Succeeded)
        {
            return AdvisoryOutcomeToResult(false, result.Failure, result, http.TraceIdentifier);
        }

        var recommendations = result.Recommendations ?? [];
        var aiReasonMap = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        string? aiSummary = null;
        string? providerState = null;
        string? modelUsed = null;

        if (gemini is { IsConfigured: true } && recommendations.Count > 0)
        {
            var candidateSummary = string.Join("\n", recommendations.Take(8).Select(r =>
                $"- OrgId={r.OrganisationId} | Name={r.TradingName} | CIDA={r.CidaGrade} | Location={r.LocationSummary} | Experience={r.ExperienceYears} yrs | CompletedBuilds={r.CompletedBuildsCount} | Factors={string.Join("; ", r.Factors.Select(f => $"{f.Code}: {f.Evidence}"))}"));
            var systemInstruction =
                "You are BuildZync's Construction Contractor Matchmaking Advisor for Sri Lankan Project Owners. " +
                "Rank and explain ONLY the verified contractors supplied below based on district fit, CIDA grade, experience, and scope alignment. " +
                "Never invent contractors, never invent prices, and never auto-award. Respond with STRICT valid JSON only (no markdown fences).";
            var prompt =
                $"Owner Requirements: District={req.District ?? "Any"}, ProjectType={req.ProjectType ?? "Residential"}, PreferredCIDA={req.CidaGrade ?? "Any"}, Scope={req.ScopeText ?? "General construction"}\n\n" +
                $"Verified Contractors:\n{candidateSummary}\n\n" +
                "Return STRICT JSON with exact keys:\n" +
                "{\n" +
                "  \"summary\": \"2-3 sentence helpful summary explaining the best contractor matches for this project\",\n" +
                "  \"reasonsByOrgId\": { \"<OrgId>\": [\"2 to 3 concise, grounded match reasons referencing actual CIDA grade, location, and experience\"] }\n" +
                "}";

            var raw = await gemini.GenerateContentAsync(prompt, systemInstruction, null, null, null, maxOutputTokens: 700, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Results.Problem(
                    title: "ai-provider-failed",
                    detail: gemini.LastErrorMessage ?? "Gemini AI could not match contractors right now. Please try again.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            providerState = "gemini-live";
            modelUsed = gemini.ModelId;
            var cleaned = StripCodeFences(raw);
            try
            {
                using var parsed = JsonDocument.Parse(cleaned);
                var root = parsed.RootElement;
                if (root.TryGetProperty("summary", out var sm) && sm.ValueKind == JsonValueKind.String)
                    aiSummary = sm.GetString()?.Trim();
                if (root.TryGetProperty("reasonsByOrgId", out var mapEl) && mapEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in mapEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            var reasons = prop.Value.EnumerateArray()
                                .Where(e => e.ValueKind == JsonValueKind.String)
                                .Select(e => e.GetString()!.Trim())
                                .Where(s => s.Length > 0)
                                .ToArray();
                            if (reasons.Length > 0)
                                aiReasonMap[prop.Name] = reasons;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                aiSummary = cleaned.Length > 400 ? cleaned[..400] : cleaned;
            }
        }

        var candidates = recommendations.Select((r, idx) => new
        {
            organisationId = r.OrganisationId,
            tradingName = r.TradingName,
            cidaGrade = r.CidaGrade,
            locationSummary = r.LocationSummary,
            experienceYears = r.ExperienceYears,
            completedBuildsCount = r.CompletedBuildsCount,
            matchScore = Math.Max(70, 95 - idx * 5),
            reasons = aiReasonMap.TryGetValue(r.OrganisationId, out var aiReasons)
                ? aiReasons
                : r.Factors.Select(f => $"{f.Code}: {f.Evidence}").ToArray()
        }).ToArray();

        return JsonResult(StatusCodes.Status200OK, new
        {
            result.Succeeded,
            result.Failure,
            message = !string.IsNullOrWhiteSpace(aiSummary) ? aiSummary : result.Message,
            providerState = providerState ?? result.Disposition?.ProviderState,
            model = modelUsed,
            result.Disposition,
            result.Recommendations,
            result.Limitations,
            candidates
        });
    }

    private static async Task<IResult> AdvisoryDraftScope(
        HttpContext http,
        OwnerAdvisoryService advisory,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var (ok, req) = await ReadJsonAsync<OwnerScopeDraftAiRequest>(http.Request, cancellationToken);
        if (!ok || req is null) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var projectType = req.ProjectType ?? req.BuildingType ?? (string.IsNullOrWhiteSpace(req.Text) ? null : "Residential");
        var district = req.District ?? (string.IsNullOrWhiteSpace(req.Text) ? null : "Colombo");
        var location = req.Location ?? district;
        var description = req.OwnerDescription ?? req.Text;
        var locale = string.IsNullOrWhiteSpace(req.Locale) ? "en" : req.Locale.Trim();
        var finishTier = string.IsNullOrWhiteSpace(req.FinishTier) ? "Semi-Luxury" : req.FinishTier.Trim();
        var workAreas = req.WorkAreas;

        if (gemini is { IsConfigured: true }
            && resolved.Actor is not null
            && resolved.Actor.Role == ActorRole.Owner
            && !string.IsNullOrWhiteSpace(description))
        {
            var langName = locale.ToLowerInvariant() switch
            {
                "ta" => "Tamil (with technical construction terms kept clear)",
                "si" => "Sinhala (with technical construction terms kept clear)",
                _ => "English"
            };
            var systemInstruction =
                "You are BuildZync's Senior Quantity Surveyor & Construction Scope Architect for Sri Lanka (CIDA standards). " +
                "Produce a thorough, practical, realistic construction project scope based strictly on the owner's input. " +
                "Never invent binding contract prices or select a contractor. Respond with STRICT valid JSON only (no markdown fences).";
            var prompt =
                $"Owner Request: {description.Trim()}\n" +
                $"Building Type: {projectType ?? "Residential"}\n" +
                $"Finish Tier: {finishTier}\n" +
                $"District / Location: {location ?? "Sri Lanka"}\n" +
                $"Work Areas: {(workAreas is { Count: > 0 } ? string.Join(", ", workAreas) : "Full turnkey scope")}\n" +
                $"Preferences: {(req.Preferences is { Count: > 0 } ? string.Join(", ", req.Preferences) : "None specified")}\n" +
                $"Timeline Note: {req.TimelineNote ?? "Standard schedule"}\n" +
                $"Output Language: {langName} (locale={locale})\n\n" +
                "Return STRICT JSON with exact keys:\n" +
                "{\n" +
                "  \"detectedLanguage\": \"en|ta|si\",\n" +
                "  \"summary\": \"1-2 sentence executive scope summary\",\n" +
                "  \"generatedScope\": \"Well-structured multi-section CIDA-aligned construction scope covering Preliminaries & Site Prep, Substructure, Superstructure, Roofing, MEP (Electrical & Plumbing), Finishes, and Standard Exclusions\",\n" +
                "  \"keyItems\": [\"5 to 8 concise trade/deliverable bullet items\"]\n" +
                "}";

            var raw = await gemini.GenerateContentAsync(prompt, systemInstruction, null, null, null, maxOutputTokens: 1200, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Results.Problem(
                    title: "ai-provider-failed",
                    detail: gemini.LastErrorMessage ?? "Gemini AI could not generate the scope right now. Please check your Gemini API key and try again.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var cleaned = StripCodeFences(raw);
            string generatedScope = cleaned;
            string summary = $"AI-structured {finishTier} {projectType ?? "construction"} scope generated.";
            string detectedLanguage = locale;
            string[] keyItems = [];

            try
            {
                using var parsed = JsonDocument.Parse(cleaned);
                var root = parsed.RootElement;
                if (root.TryGetProperty("generatedScope", out var gs) && gs.ValueKind == JsonValueKind.String)
                    generatedScope = gs.GetString()?.Trim() ?? cleaned;
                if (root.TryGetProperty("summary", out var sm) && sm.ValueKind == JsonValueKind.String)
                    summary = sm.GetString()?.Trim() ?? summary;
                if (root.TryGetProperty("detectedLanguage", out var dl) && dl.ValueKind == JsonValueKind.String)
                    detectedLanguage = dl.GetString()?.Trim() ?? locale;
                if (root.TryGetProperty("keyItems", out var ki) && ki.ValueKind == JsonValueKind.Array)
                    keyItems = ki.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
            }
            catch (JsonException)
            {
                keyItems = generatedScope.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(6).Select(l => l.Trim()).ToArray();
            }

            return JsonResult(StatusCodes.Status200OK, new
            {
                succeeded = true,
                failure = (string?)null,
                message = summary,
                providerState = "gemini-live",
                model = gemini.ModelId,
                generatedScope,
                detectedLanguage,
                keyItems,
                summary,
                generatedAt = DateTimeOffset.UtcNow
            });
        }

        var result = await advisory.DraftScopeAsync(
            resolved.Actor,
            new ScopeDraftInput(
                req.ProjectId,
                projectType,
                district,
                location,
                description,
                workAreas,
                req.Preferences,
                req.TimelineNote,
                locale,
                req.ClientOwnerUserId),
            quota: null,
            cancellationToken);
        if (!result.Succeeded)
        {
            return AdvisoryOutcomeToResult(false, result.Failure, result, http.TraceIdentifier);
        }

        var fallbackKeyItems = (result.Sections ?? []).Select(s => s.Text).ToArray();
        var fallbackGeneratedScope = fallbackKeyItems.Length > 0
            ? string.Join("\n\n", (result.Sections ?? []).Select(s => $"[{s.Code}] {s.Text}"))
            : result.Message;

        return JsonResult(StatusCodes.Status200OK, new
        {
            result.Succeeded,
            result.Failure,
            result.Message,
            result.Disposition,
            result.Sections,
            result.Limitations,
            generatedScope = fallbackGeneratedScope,
            detectedLanguage = req.Locale ?? "en",
            keyItems = fallbackKeyItems,
            summary = result.Message,
            generatedAt = DateTimeOffset.UtcNow
        });
    }

    private static async Task<IResult> AdvisoryBudgetSanity(
        HttpContext http,
        OwnerAdvisoryService advisory,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var (ok, req) = await ReadJsonAsync<OwnerBudgetSanityAiRequest>(http.Request, cancellationToken);
        if (!ok || req is null) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var projectType = req.ProjectType ?? req.BuildingType ?? (req.AreaSqFt is not null ? "Residential" : null);
        var budgetWire = req.TargetBudgetMinorUnits
            ?? (req.PlannedBudgetMinorUnits is not null
                ? req.PlannedBudgetMinorUnits.Value.ToString(CultureInfo.InvariantCulture)
                : null);

        var result = await advisory.ReviewBudgetAsync(
            resolved.Actor,
            new BudgetSanityInput(req.ProjectId, projectType, req.District, req.ScopeNote, budgetWire, req.ClientOwnerUserId),
            quota: null,
            cancellationToken);
        if (!result.Succeeded)
        {
            return AdvisoryOutcomeToResult(false, result.Failure, result, http.TraceIdentifier);
        }

        if (gemini is { IsConfigured: true })
        {
            var plannedMinor = result.TargetMinorUnits ?? req.PlannedBudgetMinorUnits ?? 0L;
            var plannedLkr = plannedMinor / 100.0m;
            var areaSqFt = req.AreaSqFt is > 0 ? req.AreaSqFt.Value : 0.0;
            var systemInstruction =
                "You are BuildZync's Senior Sri Lankan Quantity Surveyor (CIDA market cost advisor). " +
                "Assess whether the Project Owner's target budget is realistic for the given Sri Lankan district, building type, floor area (sq.ft), and scope. " +
                "Provide advisory benchmark ranges only (never binding contract quotes). Respond with STRICT valid JSON only (no markdown fences).";
            var prompt =
                $"Project Type: {projectType ?? "Residential"}\n" +
                $"District: {req.District ?? "Colombo"}\n" +
                $"Floor Area (sq.ft): {(areaSqFt > 0 ? areaSqFt.ToString("N0", CultureInfo.InvariantCulture) : "Not specified")}\n" +
                $"Owner Planned Budget: LKR {plannedLkr:N2}\n" +
                $"Scope Note: {req.ScopeNote ?? "Standard turnkey construction"}\n\n" +
                "Return STRICT JSON with exact keys:\n" +
                "{\n" +
                "  \"status\": \"withinMarket|belowMarket|aboveMarket\",\n" +
                "  \"benchmarkMinPerSqFtLkr\": 14000,\n" +
                "  \"benchmarkMaxPerSqFtLkr\": 22000,\n" +
                "  \"advisoryMessage\": \"2-3 concise sentences explaining how the planned budget compares to current Sri Lankan construction rates and key cost drivers\",\n" +
                "  \"confidence\": \"Medium (AI Sri Lanka Market Benchmark)\"\n" +
                "}";

            var raw = await gemini.GenerateContentAsync(prompt, systemInstruction, null, null, null, maxOutputTokens: 450, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Results.Problem(
                    title: "ai-provider-failed",
                    detail: gemini.LastErrorMessage ?? "Gemini AI could not analyze the budget right now. Please try again.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var cleaned = StripCodeFences(raw);
            string aiStatus = "withinMarket";
            double? minPerSqFt = null;
            double? maxPerSqFt = null;
            string aiAdvisoryMessage = cleaned;
            string aiConfidence = "Medium (Gemini Sri Lanka Market Benchmark)";

            try
            {
                using var parsed = JsonDocument.Parse(cleaned);
                var root = parsed.RootElement;
                if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                {
                    var s = st.GetString()?.Trim();
                    if (s is "withinMarket" or "belowMarket" or "aboveMarket" or "insufficientEvidence")
                        aiStatus = s;
                }
                if (root.TryGetProperty("benchmarkMinPerSqFtLkr", out var mn) && mn.ValueKind == JsonValueKind.Number && mn.TryGetDouble(out var minV) && minV > 0)
                    minPerSqFt = minV;
                if (root.TryGetProperty("benchmarkMaxPerSqFtLkr", out var mx) && mx.ValueKind == JsonValueKind.Number && mx.TryGetDouble(out var maxV) && maxV > 0)
                    maxPerSqFt = maxV;
                if (root.TryGetProperty("advisoryMessage", out var msg) && msg.ValueKind == JsonValueKind.String)
                    aiAdvisoryMessage = msg.GetString()?.Trim() ?? aiAdvisoryMessage;
                if (root.TryGetProperty("confidence", out var cf) && cf.ValueKind == JsonValueKind.String)
                    aiConfidence = cf.GetString()?.Trim() ?? aiConfidence;
            }
            catch (JsonException)
            {
            }

            long? calcMinMinor = (areaSqFt > 0 && minPerSqFt.HasValue) ? (long)Math.Round(areaSqFt * minPerSqFt.Value * 100.0) : null;
            long? calcMaxMinor = (areaSqFt > 0 && maxPerSqFt.HasValue) ? (long)Math.Round(areaSqFt * maxPerSqFt.Value * 100.0) : null;
            double? variancePct = null;
            if (plannedMinor > 0 && calcMinMinor.HasValue && calcMaxMinor.HasValue)
            {
                var mid = (calcMinMinor.Value + calcMaxMinor.Value) / 2.0;
                if (mid > 0)
                    variancePct = Math.Round(((plannedMinor - mid) / mid) * 100.0, 1);
            }

            return JsonResult(StatusCodes.Status200OK, new
            {
                result.Succeeded,
                result.Failure,
                message = aiAdvisoryMessage,
                providerState = "gemini-live",
                model = gemini.ModelId,
                result.Disposition,
                sufficientEvidence = true,
                result.TargetMinorUnits,
                result.TargetSource,
                result.ReviewAreas,
                result.Sources,
                result.Assumptions,
                result.Limitations,
                status = aiStatus,
                benchmarkMinPerSqFtLkr = minPerSqFt,
                benchmarkMaxPerSqFtLkr = maxPerSqFt,
                calculatedMinBudgetMinorUnits = calcMinMinor,
                calculatedMaxBudgetMinorUnits = calcMaxMinor,
                variancePercentage = variancePct,
                advisoryMessage = aiAdvisoryMessage,
                confidence = aiConfidence,
                provenance = $"Gemini AI ({gemini.ModelId}) Sri Lanka construction cost benchmark (advisory only)",
                analyzedAt = DateTimeOffset.UtcNow
            });
        }

        var hasEvidence = result.SufficientEvidence;
        var status = hasEvidence ? "withinMarket" : "insufficientEvidence";

        return JsonResult(StatusCodes.Status200OK, new
        {
            result.Succeeded,
            result.Failure,
            result.Message,
            result.Disposition,
            result.SufficientEvidence,
            result.TargetMinorUnits,
            result.TargetSource,
            result.ReviewAreas,
            result.Sources,
            result.Assumptions,
            result.Limitations,
            status,
            benchmarkMinPerSqFtLkr = (double?)null,
            benchmarkMaxPerSqFtLkr = (double?)null,
            calculatedMinBudgetMinorUnits = (long?)null,
            calculatedMaxBudgetMinorUnits = (long?)null,
            variancePercentage = (double?)null,
            advisoryMessage = result.Message,
            confidence = hasEvidence ? "High (Approved Reference Pricing)" : "Unavailable (Reference pricing index not configured)",
            provenance = string.Join("; ", (result.Sources ?? []).Select(s => s.Detail).DefaultIfEmpty("No approved construction price reference configured")),
            analyzedAt = DateTimeOffset.UtcNow
        });
    }

    private static async Task<IResult> VaultIngestDocument(
        HttpContext http,
        CompanyVaultService vaultService,
        ICompanyVaultStore vaultStore,
        IInvitationClock clock,
        BuildZyncDbContext db,
        BuildZync.Application.Features.CompanyVault.IVaultDocumentChunker chunker,
        BuildZync.Application.Features.CompanyVault.IVaultEmbeddingProvider embeddingProvider,
        BuildZync.Infrastructure.Persistence.CompanyVault.EfVaultChunkStore chunkStore,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);

        var (ok, req) = await ReadJsonAsync<CompanyVaultIngestRequest>(http.Request, cancellationToken);
        if (!ok || req is null) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var now = clock.UtcNow;
        var invitationActor = new InvitationActor(
            resolved.Actor.UserId,
            resolved.Actor.Role switch
            {
                ActorRole.Owner => BuildZync.Domain.Modules.Identity.AccountCategories.ProjectOwner,
                ActorRole.ContractorPm => BuildZync.Domain.Modules.Identity.AccountCategories.ContractorPm,
                ActorRole.SiteSupervisor => BuildZync.Domain.Modules.Identity.AccountCategories.SiteSupervisor,
                ActorRole.PlatformAdmin => BuildZync.Domain.Modules.Identity.AccountCategories.PlatformAdmin,
                _ => "Unknown"
            },
            true);
        var memberships = await vaultStore.ListMembershipsAsync(resolved.Actor.UserId, cancellationToken);
        var activeOrgIds = PrivateInvitationRules.ActivePmOrgIds(resolved.Actor.UserId, memberships);
        var orgEntity = activeOrgIds.Count == 1
            ? await vaultStore.FindOrganisationAsync(activeOrgIds[0], cancellationToken)
            : null;
        if (!CompanyVaultRules.TryResolveOrg(
                invitationActor,
                memberships,
                orgEntity is null ? [] : [orgEntity],
                req.ClientOrganisationId,
                DateOnly.FromDateTime(now.UtcDateTime),
                out var resolvedOrgId,
                out var orgFailure,
                out var orgMessage))
        {
            return AdvisoryOutcomeToResult(false, orgFailure, VaultIngestOutcome.Fail(orgFailure!, orgMessage!), http.TraceIdentifier);
        }

        // Ensure an Active CompanyAiVault row exists for eligible organisations before PlanIngestionAsync runs.
        var vault = await db.Set<CompanyAiVault>()
            .FirstOrDefaultAsync(v => v.OrgId == resolvedOrgId && v.Status == "Active", cancellationToken);
        if (vault is null)
        {
            vault = new CompanyAiVault
            {
                Id = "vlt_" + resolvedOrgId,
                OrgId = resolvedOrgId!,
                VaultName = "Company Knowledge Vault",
                Status = "Active",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Set<CompanyAiVault>().Add(vault);
            await db.SaveChangesAsync(cancellationToken);
        }

        var result = await vaultService.PlanIngestionAsync(
            resolved.Actor,
            new VaultIngestInput(req.FileAssetId, req.DocumentTitle, req.DocType, req.MimeType, req.ClientOrganisationId),
            cancellationToken);
        if (!result.Succeeded || result.Plan is null)
        {
            return AdvisoryOutcomeToResult(false, result.Failure, result, http.TraceIdentifier);
        }

        var doc = new CompanyAiKnowledgeDoc
        {
            Id = "cdoc_" + Guid.NewGuid().ToString("N"),
            VaultId = vault.Id,
            OrgId = result.Plan.OrgId,
            DocumentTitle = result.Plan.DocumentTitle,
            DocType = result.Plan.DocType,
            MimeType = result.Plan.MimeType,
            Status = VaultDocumentStates.Indexed,
            ChunkCount = 0,
            UploadedByUserId = resolved.Actor.UserId,
            FileAssetId = string.IsNullOrWhiteSpace(result.Plan.FileAssetId) ? null : result.Plan.FileAssetId,
            CreatedAt = now
        };
        db.Set<CompanyAiKnowledgeDoc>().Add(doc);
        await db.SaveChangesAsync(cancellationToken);

        var docVersion = BuildZync.Domain.Modules.Advisory.CompanyVaultRules.VersionOf(doc);
        var chunkCount = await chunkStore.IndexDocumentTextAsync(
            result.Plan.OrgId,
            vault.Id,
            doc.Id,
            docVersion,
            $"{result.Plan.DocumentTitle} ({result.Plan.DocType})",
            chunker,
            embeddingProvider,
            cancellationToken);
        if (chunkCount > 0)
        {
            doc.ChunkCount = chunkCount;
            await db.SaveChangesAsync(cancellationToken);
        }

        return JsonResult(StatusCodes.Status201Created, new { plan = result.Plan with { Persisted = true, VaultId = vault.Id, ChunkCount = doc.ChunkCount }, document = doc });
    }

    private static async Task<IResult> VaultQuery(
        HttpContext http,
        CompanyVaultService vaultService,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var (ok, req) = await ReadJsonAsync<CompanyVaultQueryRequest>(http.Request, cancellationToken);
        if (!ok || req is null) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        var result = await vaultService.QueryAsync(
            resolved.Actor,
            new VaultQueryInput(req.Question, req.PermittedSourceIds, req.MaxCitations, req.ClientOrganisationId),
            cancellationToken);
        return AdvisoryOutcomeToResult(result.Succeeded, result.Failure, result, http.TraceIdentifier);
    }

    private static async Task<IResult> VaultGenerateBoq(
        string projectId,
        HttpContext http,
        CompanyVaultService vaultService,
        BuildZyncDbContext db,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var (ok, req) = await ReadJsonAsync<CompanyBoqEstimateRequest>(http.Request, cancellationToken);
        if (!ok || req is null) return ProblemResult("invalid-metadata", http.TraceIdentifier);

        if (gemini is { IsConfigured: true }
            && resolved.Actor is not null
            && resolved.Actor.Role == ActorRole.ContractorPm
            && string.IsNullOrWhiteSpace(req.ClientOrganisationId)
            && string.IsNullOrWhiteSpace(req.DrawingUrl))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == resolved.Actor.UserId, cancellationToken);
            var org = user is null
                ? null
                : await db.Organisations.AsNoTracking().FirstOrDefaultAsync(
                    o => o.Id == user.OrganisationId || o.OwnerPmUserId == user.Id,
                    cancellationToken);
            if (org is not null)
            {
                var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken);
                var vault = await db.Set<BuildZync.Domain.Modules.Administration.CompanyAiVault>().AsNoTracking()
                    .FirstOrDefaultAsync(v => v.OrgId == org.Id && v.Status == "Active", cancellationToken);
                var vaultDocs = vault is null
                    ? Array.Empty<BuildZync.Domain.Modules.Administration.CompanyAiKnowledgeDoc>()
                    : await db.Set<BuildZync.Domain.Modules.Administration.CompanyAiKnowledgeDoc>().AsNoTracking()
                        .Where(d => d.OrgId == org.Id && d.VaultId == vault.Id)
                        .OrderByDescending(d => d.CreatedAt)
                        .Take(6)
                        .ToArrayAsync(cancellationToken);
                var latestVaultConfig = vault is null
                    ? null
                    : await db.Set<BuildZync.Domain.Modules.Administration.AuditLogEvent>().AsNoTracking()
                        .Where(a => a.EntityType == "CompanyAiVault" && a.EntityId == vault.Id && a.AfterSnapshotJson != null)
                        .OrderByDescending(a => a.OccurredAt)
                        .Select(a => a.AfterSnapshotJson)
                        .FirstOrDefaultAsync(cancellationToken);

                var bidStrategy = string.IsNullOrWhiteSpace(req.BidStrategy) ? "Balanced" : req.BidStrategy.Trim();
                var flagUnpriced = req.FlagAmbiguousAsUnpriced ?? false;
                var projTitle = project?.Title ?? req.ProjectTitle ?? "Construction Project";
                var projType = project?.ProjectType ?? req.Category ?? "Residential";
                var projDistrict = project?.District ?? req.District ?? "Colombo";
                var projScope = !string.IsNullOrWhiteSpace(req.ScopeSummary)
                    ? req.ScopeSummary.Trim()
                    : (!string.IsNullOrWhiteSpace(req.Assumptions) ? req.Assumptions.Trim() : $"{projTitle} ({projType} in {projDistrict})");
                var projSize = !string.IsNullOrWhiteSpace(req.SizeDescription)
                    ? req.SizeDescription.Trim()
                    : "2,500 sq.ft";
                var projBudget = !string.IsNullOrWhiteSpace(req.BudgetSummary)
                    ? req.BudgetSummary.Trim()
                    : (project?.BaselineBudgetMinorUnits is > 0 ? $"LKR {project.BaselineBudgetMinorUnits / 100.0m:N0}" : "Undisclosed");

                var vaultContext = !string.IsNullOrWhiteSpace(latestVaultConfig)
                    ? latestVaultConfig
                    : $"Default Sri Lankan CIDA contractor rates (~7,200 LKR/sq.ft base, 10% margin, 8% overhead).";
                var docContext = vaultDocs.Length > 0
                    ? string.Join("; ", vaultDocs.Select(d => $"{d.DocumentTitle} ({d.DocType})"))
                    : "None uploaded";

                var systemInstruction =
                    "You are BuildZync's Senior Sri Lankan Quantity Surveyor generating an itemized Bill of Quantities (BOQ) draft for a Contractor PM. " +
                    "Ground your rates in the contractor's Company AI Vault profile and Sri Lankan LKR market pricing. " +
                    "Respond with STRICT valid JSON only (no markdown fences).";
                var prompt =
                    $"Contractor Firm: {org.TradingName} (CIDA: {org.CidaGrade})\n" +
                    $"Bid Strategy: {bidStrategy} (CompetitiveWin = tighter margin, Balanced = target margin, Conservative = higher contingency)\n" +
                    $"Flag Ambiguous Items As Unpriced (null amountLkr): {flagUnpriced}\n" +
                    $"Company AI Vault Pricing Profile: {vaultContext}\n" +
                    $"Company Knowledge Docs: {docContext}\n\n" +
                    $"Project Title: {projTitle}\n" +
                    $"Category: {projType}\n" +
                    $"District: {projDistrict}\n" +
                    $"Estimated Area: {projSize}\n" +
                    $"Owner Budget Hint: {projBudget}\n" +
                    $"Scope & Assumptions: {projScope}\n\n" +
                    "Generate 6 to 10 realistic trade-level BOQ line items tailored specifically to this project scope. " +
                    "Return STRICT JSON with exact keys:\n" +
                    "{\n" +
                    "  \"estimatedSqFt\": 2500,\n" +
                    "  \"directCostLkr\": 15000000,\n" +
                    "  \"overheadAmountLkr\": 1200000,\n" +
                    "  \"profitMarginAmountLkr\": 1500000,\n" +
                    "  \"recommendedTotalLkr\": 17700000,\n" +
                    "  \"effectiveMarginPct\": 10,\n" +
                    "  \"recommendedMonths\": 9,\n" +
                    "  \"companyDnaSummary\": \"1 sentence explaining how the firm's vault rates & strategy shaped this estimate\",\n" +
                    "  \"budgetComparisonNote\": \"1 sentence comparing recommendedTotalLkr vs Owner budget (or null if undisclosed)\",\n" +
                    "  \"suggestedClarificationQuestion\": \"1 practical technical RFI question the PM should ask the Owner before final submission\",\n" +
                    "  \"inclusions\": [\"3-5 standard inclusions\"],\n" +
                    "  \"exclusions\": [\"3-5 standard exclusions\"],\n" +
                    "  \"lineItems\": [\n" +
                    "    { \"id\": \"boq-1\", \"title\": \"Short Trade Title\", \"description\": \"Detailed spec\", \"quantity\": 1, \"unit\": \"Item\", \"unitRate\": 1500000, \"amountLkr\": 1500000 }\n" +
                    "  ]\n" +
                    "}";

                var raw = await gemini.GenerateContentAsync(prompt, systemInstruction, cancellationToken: cancellationToken);
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return Results.Problem(
                        title: "ai-provider-failed",
                        detail: gemini.LastErrorMessage ?? "Gemini AI could not generate the BOQ draft right now.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var cleaned = StripCodeFences(raw);
                try
                {
                    using var parsed = JsonDocument.Parse(cleaned);
                    var root = parsed.RootElement;
                    var parsedObj = JsonSerializer.Deserialize<Dictionary<string, object?>>(root.GetRawText(), Json) ?? [];
                    parsedObj["orgId"] = org.Id;
                    parsedObj["companyName"] = org.TradingName;
                    parsedObj["bidStrategy"] = bidStrategy;
                    parsedObj["providerState"] = "gemini-live";
                    parsedObj["model"] = gemini.ModelId;
                    return JsonResult(StatusCodes.Status200OK, parsedObj);
                }
                catch (JsonException)
                {
                    return Results.Problem(
                        title: "ai-malformed-response",
                        detail: "Gemini returned an invalid BOQ JSON structure. Please try generating again.",
                        statusCode: StatusCodes.Status502BadGateway);
                }
            }
        }

        var result = await vaultService.DraftBoqAsync(
            resolved.Actor,
            new BoqDraftInput(
                projectId,
                req.Assumptions,
                req.Quantity,
                req.RateMinorUnits,
                req.ClientOrganisationId,
                req.InvitationId,
                req.DrawingUrl),
            cancellationToken);
        return AdvisoryOutcomeToResult(result.Succeeded, result.Failure, result, http.TraceIdentifier);
    }

    private static string StripCodeFences(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = text.IndexOf('\n');
            if (nl >= 0) text = text[(nl + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        return text;
    }

    private static async Task<(bool Authorized, Quotation? Quote, string? RecipientUserId)> ResolveClarificationAccessAsync(
        ActorContext actor,
        string quotationId,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var quote = await db.Set<Quotation>().AsNoTracking()
            .SingleOrDefaultAsync(q => q.Id == quotationId, cancellationToken);
        if (quote is null) return (false, null, null);

        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == quote.ProjectId, cancellationToken);
        if (project is null || string.IsNullOrWhiteSpace(project.OwnerUserId))
        {
            return (false, null, null);
        }

        if (actor.Role == ActorRole.Owner && string.Equals(project.OwnerUserId, actor.UserId, StringComparison.Ordinal))
        {
            if (!string.Equals(quote.Status, QuotationStatuses.Submitted, StringComparison.Ordinal)
                || quote.SubmittedAt is null)
            {
                return (false, null, null);
            }

            var org = await db.Organisations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == quote.OrgId, cancellationToken);
            return (org is not null, quote, org?.OwnerPmUserId);
        }

        if (actor.Role == ActorRole.ContractorPm)
        {
            var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
                .Where(m => m.UserId == actor.UserId)
                .ToListAsync(cancellationToken);
            if (PrivateInvitationRules.ActivePmOrgIds(actor.UserId, memberships).Contains(quote.OrgId, StringComparer.Ordinal))
            {
                return (true, quote, project.OwnerUserId);
            }
        }

        return (false, null, null);
    }

    private static IResult AdvisoryOutcomeToResult(bool succeeded, string? failure, object body, string traceId)
    {
        if (succeeded)
        {
            return JsonResult(StatusCodes.Status200OK, body);
        }

        var status = failure switch
        {
            "unauthenticated" => StatusCodes.Status401Unauthorized,
            "wrong-role" => StatusCodes.Status403Forbidden,
            "not-owner" or "not-available" => StatusCodes.Status404NotFound,
            "quota-exceeded" => StatusCodes.Status429TooManyRequests,
            "provider-failed" or "provider-timeout" => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status400BadRequest
        };
        var problem = new ApiProblem
        {
            Title = "Advisory request rejected",
            Status = status,
            Code = failure ?? "unavailable",
            TraceId = string.IsNullOrWhiteSpace(traceId) ? "unassigned" : traceId
        };
        return JsonResult(status, problem, null, ApiProblem.MediaType);
    }

    private static async Task<IResult> MarkProjectTenderReady(
        string projectId,
        HttpContext http,
        OwnerDraftApplicationService drafts,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var read = await drafts.ReadAsync(resolved.Actor, projectId, cancellationToken);
        if (!read.Succeeded || read.Project is null || resolved.Actor is null)
        {
            return ProblemResult(read.Failure, http.TraceIdentifier);
        }

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(read.Project.Title)) missing.Add("title");
        if (string.IsNullOrWhiteSpace(read.Project.District)) missing.Add("district");
        if (string.IsNullOrWhiteSpace(read.Project.Location)) missing.Add("location");
        if (string.IsNullOrWhiteSpace(read.Project.ProjectType)) missing.Add("projectType");
        if (missing.Count > 0)
        {
            return ProblemResult("invalid-metadata", http.TraceIdentifier, $"Required fields missing: {string.Join(", ", missing)}.");
        }

        var now = DateTimeOffset.UtcNow;
        var trackedProject = await db.Projects.FirstOrDefaultAsync(p => p.Id == read.Project.Id, cancellationToken);
        if (trackedProject is not null)
        {
            trackedProject.DraftReadinessPct = 100;
            trackedProject.UpdatedAt = now;
        }
        db.Set<ProjectStatusHistory>().Add(new ProjectStatusHistory
        {
            Id = "psh_" + Guid.NewGuid().ToString("N"),
            ProjectId = read.Project.Id,
            PreviousStatus = read.Project.Status,
            NewStatus = read.Project.Status,
            ChangedByUserId = resolved.Actor.UserId,
            ReasonOrNotes = "Owner validated project readiness for private tendering.",
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new
        {
            projectId = read.Project.Id,
            status = read.Project.Status,
            readinessPct = 100,
            missingFields = Array.Empty<string>(),
            ready = true
        });
    }

    private static async Task<IResult> GetProjectStatusHistory(
        string projectId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);

        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null) return ProblemResult("not-found", http.TraceIdentifier);

        var authorized = resolved.Actor.Role == ActorRole.PlatformAdmin
            || (resolved.Actor.Role == ActorRole.Owner && string.Equals(project.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal));
        if (!authorized && resolved.Actor.Role == ActorRole.ContractorPm)
        {
            var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
                .Where(m => m.UserId == resolved.Actor.UserId)
                .ToListAsync(cancellationToken);
            var orgIds = PrivateInvitationRules.ActivePmOrgIds(resolved.Actor.UserId, memberships);
            authorized = await db.Set<TenderInvitation>().AsNoTracking()
                .AnyAsync(i => i.ProjectId == projectId && orgIds.Contains(i.OrgId), cancellationToken);
        }

        if (!authorized) return ProblemResult("not-found", http.TraceIdentifier);

        var items = await db.Set<ProjectStatusHistory>()
            .AsNoTracking()
            .Where(h => h.ProjectId == projectId)
            .OrderBy(h => h.CreatedAt)
            .ToArrayAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> ListAllOwnerTenders(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);
        await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);

        var rounds = await db.Set<TenderRound>().AsNoTracking()
            .Where(r => r.OwnerUserId == resolved.Actor.UserId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
        var roundIds = rounds.Select(r => r.Id).ToArray();
        var invitations = await db.Set<TenderInvitation>().AsNoTracking()
            .Where(i => roundIds.Contains(i.TenderRoundId))
            .ToListAsync(cancellationToken);
        var projectIds = rounds.Select(r => r.ProjectId).Distinct().ToArray();
        var agreementProjectIds = projectIds.Length == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await db.Set<Agreement>().AsNoTracking()
                .Where(a => projectIds.Contains(a.ProjectId) && a.Status != "Cancelled" && a.Status != "Superseded")
                .Select(a => a.ProjectId)
                .Distinct()
                .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        return JsonResult(StatusCodes.Status200OK, new
        {
            items = rounds.Select(r => TenderResponseMaps.Round(
                r,
                invitations.Where(i => i.TenderRoundId == r.Id).ToArray(),
                agreementProjectIds.Contains(r.ProjectId))).ToArray()
        });
    }

    private static async Task<IResult> CancelOwnerProjectTenderRound(
        string projectId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var round = await db.Set<TenderRound>().AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.OwnerUserId == resolved.Actor.UserId && r.Status == "Open")
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return round is null
            ? ProblemResult("not-found", http.TraceIdentifier)
            : await CancelOwnerTenderRound(round.Id, http, db, cancellationToken);
    }

    private static async Task<IResult> CancelSingleInvitationByProject(
        string projectId,
        string tenderId,
        string invitationId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var matchesProject = await db.Set<TenderInvitation>().AsNoTracking()
            .AnyAsync(i => i.Id == invitationId && i.TenderRoundId == tenderId && i.ProjectId == projectId, cancellationToken);
        if (!matchesProject)
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }
        return await CancelSingleInvitation(tenderId, invitationId, http, db, cancellationToken);
    }

    private static async Task<IResult> ListTenderAddenda(
        string tenderId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);

        var round = await db.Set<TenderRound>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == tenderId, cancellationToken);
        if (round is null)
        {
            var inv = await db.Set<TenderInvitation>().AsNoTracking().SingleOrDefaultAsync(i => i.Id == tenderId, cancellationToken);
            if (inv is not null)
            {
                round = await db.Set<TenderRound>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == inv.TenderRoundId, cancellationToken);
            }
        }
        if (round is null) return ProblemResult("not-found", http.TraceIdentifier);

        var authorized = resolved.Actor.Role == ActorRole.Owner && string.Equals(round.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal);
        if (!authorized && resolved.Actor.Role == ActorRole.ContractorPm)
        {
            var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
                .Where(m => m.UserId == resolved.Actor.UserId)
                .ToListAsync(cancellationToken);
            var orgIds = PrivateInvitationRules.ActivePmOrgIds(resolved.Actor.UserId, memberships);
            authorized = await db.Set<TenderInvitation>().AsNoTracking()
                .AnyAsync(i => i.TenderRoundId == round.Id && orgIds.Contains(i.OrgId), cancellationToken);
        }
        if (!authorized) return ProblemResult("not-found", http.TraceIdentifier);

        var items = await db.Set<TenderAddendumNote>()
            .AsNoTracking()
            .Where(a => a.TenderRoundId == round.Id)
            .OrderBy(a => a.VersionNo)
            .ThenBy(a => a.CreatedAt)
            .ToArrayAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new { items });
    }

    private static async Task<IResult> ListOwnerProjectQuotes(
        string projectId,
        HttpContext http,
        OwnerQuoteComparisonService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);
        await PurgeExpiredTendersIfAvailableAsync(http, cancellationToken);

        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == projectId && p.OwnerUserId == resolved.Actor.UserId, cancellationToken);
        if (project is null)
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var latestRoundId = await db.Set<TenderRound>().AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(latestRoundId))
        {
            return JsonResult(StatusCodes.Status200OK, new { items = Array.Empty<object>() });
        }

        return await ListOwnerSubmittedQuotes(projectId, latestRoundId, http, service, db, cancellationToken);
    }

    private static async Task<IResult> RejectSubmittedQuote(
        string quotationId,
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return ProblemResult("unauthenticated", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return ProblemResult("wrong-role", http.TraceIdentifier);

        var quote = await db.Set<Quotation>().SingleOrDefaultAsync(q => q.Id == quotationId, cancellationToken);
        if (quote is null
            || !string.Equals(quote.Status, QuotationStatuses.Submitted, StringComparison.Ordinal)
            || quote.SubmittedAt is null)
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == quote.ProjectId, cancellationToken);
        if (project is null || !string.Equals(project.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal))
        {
            return ProblemResult("not-found", http.TraceIdentifier);
        }

        var (ok, req) = await ReadJsonAsync<OwnerQuotationRejectRequest>(http.Request, cancellationToken);
        if (!ok || string.IsNullOrWhiteSpace(req?.Reason))
        {
            return ProblemResult("invalid-metadata", http.TraceIdentifier, "Rejection reason is required.");
        }

        var hasAgreement = await db.Set<Agreement>().AsNoTracking()
            .AnyAsync(a => a.QuotationId == quote.Id && a.Status != "Cancelled" && a.Status != "Superseded", cancellationToken);
        if (hasAgreement)
        {
            return ProblemResult("invalid-transition", http.TraceIdentifier, "Cannot reject a quotation that already has a pending or active agreement.");
        }

        // Persist Rejected status on the submitted quotation, revert invitation if no other active bid remains, and notify Contractor
        var now = DateTimeOffset.UtcNow;
        quote.Status = "Rejected";
        quote.UpdatedAt = now;
        quote.RowVersion += 1;

        var invitation = await db.Set<TenderInvitation>().FirstOrDefaultAsync(i => i.Id == quote.TenderInvitationId, cancellationToken);
        if (invitation is not null && string.Equals(invitation.SubmittedQuotationId, quote.Id, StringComparison.Ordinal))
        {
            var priorSubmitted = await db.Set<Quotation>().AsNoTracking()
                .Where(q => q.TenderInvitationId == invitation.Id && q.Id != quote.Id && q.Status == QuotationStatuses.Submitted)
                .OrderByDescending(q => q.VersionNo)
                .FirstOrDefaultAsync(cancellationToken);
            invitation.SubmittedQuotationId = priorSubmitted?.Id;
            if (priorSubmitted is null && string.Equals(invitation.Status, "QuoteSubmitted", StringComparison.Ordinal))
            {
                invitation.Status = "Accepted";
            }
            invitation.UpdatedAt = now;
        }

        var note = new QuotationClarification
        {
            Id = "clr_" + Guid.NewGuid().ToString("N"),
            QuotationId = quote.Id,
            SenderUserId = resolved.Actor.UserId,
            RecipientUserId = quote.SubmittedByUserId ?? resolved.Actor.UserId,
            MessageText = $"[Quotation Declined by Owner] {req.Reason.Trim()}",
            SentAt = now
        };
        db.Set<QuotationClarification>().Add(note);

        if (!string.IsNullOrWhiteSpace(quote.SubmittedByUserId)
            && await db.Users.AsNoTracking().AnyAsync(u => u.Id == quote.SubmittedByUserId && u.AccountState == "Active", cancellationToken))
        {
            db.Set<Notification>().Add(new Notification
            {
                Id = "ntf_" + Guid.NewGuid().ToString("N"),
                RecipientUserId = quote.SubmittedByUserId,
                Category = "QuotationDeclined",
                Title = "Quotation Declined by Project Owner",
                Body = $"Your quotation {quote.QuotationRefNo} was declined: {req.Reason.Trim()}",
                DeepLinkRoute = $"/tenders/{quote.TenderInvitationId}",
                IsRead = false,
                ProjectId = quote.ProjectId,
                SourceEntityType = nameof(Quotation),
                SourceEntityId = quote.Id,
                CreatedAt = now
            });
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = "Quotation",
            EntityId = quote.Id,
            ActionType = "QuotationDeclinedByOwner",
            ActorUserId = resolved.Actor.UserId,
            ActorRole = "Owner",
            ProjectId = quote.ProjectId,
            ActorOrgId = quote.OrgId,
            Summary = "Owner declined submitted quotation with feedback.",
            Rationale = req.Reason.Trim(),
            OccurredAt = now,
            RequestId = http.TraceIdentifier
        });
        await db.SaveChangesAsync(cancellationToken);

        return JsonResult(StatusCodes.Status200OK, new { status = "Rejected", quotationId = quote.Id, recordedAt = now });
    }

    private static Task<IResult> ListClarificationsByQuery(
        HttpContext http,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var quotationId = http.Request.Query["quotationId"].FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(quotationId)
            ? Task.FromResult(ProblemResult("invalid-metadata", http.TraceIdentifier, "quotationId query parameter is required."))
            : ListClarifications(quotationId, http, db, cancellationToken);
    }

    internal static async Task<Dictionary<string, string>> ResolveProjectCoverUrlsAsync(
        IReadOnlyCollection<string> projectIds,
        HttpContext http,
        BuildZyncDbContext db,
        IObjectStorageService storage,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (projectIds.Count == 0)
        {
            return result;
        }

        var coverRows = await db.Set<ProjectAttachment>().AsNoTracking()
            .Where(a => projectIds.Contains(a.ProjectId) && a.Category == "CoverPhoto")
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(cancellationToken);

        var latestByProject = coverRows
            .GroupBy(a => a.ProjectId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        if (latestByProject.Count == 0)
        {
            return result;
        }

        var assetIds = latestByProject.Values
            .Where(a => !string.IsNullOrWhiteSpace(a.FileAssetId))
            .Select(a => a.FileAssetId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var assets = assetIds.Length == 0
            ? new Dictionary<string, FileAsset>(StringComparer.Ordinal)
            : await db.Set<FileAsset>().AsNoTracking()
                .Where(f => assetIds.Contains(f.Id) && (f.StorageState == "Active" || f.StorageState == "Stored"))
                .ToDictionaryAsync(f => f.Id, cancellationToken);

        var origin = $"{http.Request.Scheme}://{http.Request.Host}";
        var expiry = TimeSpan.FromMinutes(30);

        foreach (var (projectId, att) in latestByProject)
        {
            if (!string.IsNullOrWhiteSpace(att.FileAssetId) && assets.TryGetValue(att.FileAssetId, out var asset))
            {
                try
                {
                    var fileName = asset.ObjectKey.Split('/').LastOrDefault() ?? att.FileName;
                    var presigned = await storage.CreatePresignedDownloadAsync(
                        new PresignedDownloadRequest(asset.Id, asset.ObjectKey, fileName, asset.MimeType, Inline: true, expiry),
                        cancellationToken);
                    var url = presigned.DownloadUrl;
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        result[projectId] = url.StartsWith('/') ? $"{origin}{url}" : url;
                        continue;
                    }
                }
                catch
                {
                    // Non-blocking fallback
                }
            }

            if (!string.IsNullOrWhiteSpace(att.FileUrl)
                && (att.FileUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || att.FileUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || att.FileUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
            {
                result[projectId] = att.FileUrl;
            }
        }

        return result;
    }

    private static IResult ProblemResult(string? failure, string traceId, string? detail = null)
    {
        var problem = TenderProblemMapper.FromFailure(failure, traceId, detail);
        return JsonResult(problem.Status, problem, null, ApiProblem.MediaType);
    }

    private static IResult JsonResult(int statusCode, object body, string? etag = null, string contentType = "application/json") =>
        new TenderCoreEtagResult(statusCode, body, etag, contentType);

    private static async Task<(bool Succeeded, T? Value)> ReadJsonAsync<T>(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (request.ContentLength is 0)
            {
                return (true, default);
            }

            using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var raw = await reader.ReadToEndAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return (true, default);
            }

            var value = JsonSerializer.Deserialize<T>(raw, Json);
            return (true, value);
        }
        catch (JsonException)
        {
            return (false, default);
        }
    }

    private sealed class TenderCoreEtagResult(int statusCode, object body, string? etag, string contentType) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            if (!string.IsNullOrWhiteSpace(etag))
            {
                httpContext.Response.Headers.ETag = etag;
            }

            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = contentType;
            try
            {
                await JsonSerializer.SerializeAsync(httpContext.Response.Body, body, body.GetType(), Json, httpContext.RequestAborted);
            }
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                // Client disconnected before the response finished writing.
            }
        }
    }
}

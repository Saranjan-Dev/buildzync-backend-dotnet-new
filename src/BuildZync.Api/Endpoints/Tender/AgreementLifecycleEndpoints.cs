using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BuildZync.Api.Endpoints.Tender;
using BuildZync.Application.Features.OwnerAdvisory;
using BuildZync.Application.Features.TenderApi;
using BuildZync.Application.Identity;
using BuildZync.Contracts;
using BuildZync.Domain.Modules.Advisory;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Tender;
using BuildZync.Domain.Modules.Tender.AgreementLifecycle;
using BuildZync.Domain.Modules.Tender.PrivateInvitation;
using BuildZync.Infrastructure.Persistence;
using BuildZync.Infrastructure.Persistence.AgreementLifecycle;
using Microsoft.EntityFrameworkCore;

namespace BuildZync.Api.Endpoints.Tender;

public sealed record SelectQuotationRequest(
    int QuotationVersion,
    long? AgreedContractSumMinorUnits = null,
    long? ExpectedProjectRowVersion = null,
    string? ClientOrganisationId = null);

public sealed record ReviseAgreementRequest(
    long AgreedContractSumMinorUnits,
    long? ExpectedRowVersion = null,
    string? AmendmentReason = null);

public sealed record AgreementConfirmRequest(
    int ExpectedVersion,
    string? ExpectedFingerprint = null,
    long? ExpectedRowVersion = null,
    string? ClientOrganisationId = null);

public sealed record ReturnAgreementRequest(
    int ExpectedVersion,
    string Reason,
    long? ExpectedRowVersion = null);

public sealed record AwardQuoteRequest(
    string QuotationId,
    int? QuotationVersion = null);

public sealed record OwnerAmendmentRequest(
    string? AmendmentReason = null,
    string? Reason = null);

public sealed record UploadAgreementDocumentRequest(
    string FileAssetId,
    string? FileName = null,
    long? ExpectedRowVersion = null);

public sealed record AnalyseBoqRiskRequest(string? UntrustedText = null);

public sealed record CompareQuotationsAiRequest(
    IReadOnlyList<string>? QuotationVersionIds = null,
    long? OwnerBudgetMinorUnits = null);

public sealed record ExplainAgreementRequest(int? ExpectedVersion = null, string? Locale = null);

public static class AgreementLifecycleEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapAgreementLifecycleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost("/v1/owner/projects/{projectId}/tenders/{tenderId}/quotes/{quotationId}/select", SelectQuotation)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapPost("/v1/owner/projects/{projectId}/tenders/{tenderId}/quotes/{quotationId}/award", SelectQuotation)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapPost("/v1/owner/projects/{projectId}/award-quote", AwardQuote)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();

        endpoints.MapGet("/v1/owner/projects/{projectId}/agreement", ReadOwnerAgreementByProject)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapGet("/v1/contractor/tenders/{tenderId}/agreement", ReadContractorAgreementByTender)
            .WithTags("Contractor - Tender & Agreements")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");
        endpoints.MapGet("/v1/agreements/{agreementId}", ReadAgreement)
            .WithTags("Shared - Tender & Public")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/owner/agreements/{agreementId}/revise", ReviseAgreement)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapPost("/v1/owner/agreements/{agreementId}/amendment-request", RequestOwnerAmendment)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapPost("/v1/contractor/agreements/{agreementId}/return", ReturnAgreement)
            .WithTags("Contractor - Tender & Agreements")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/contractor/agreements/{agreementId}/document", UploadAgreementDocument)
            .WithTags("Contractor - Tender & Agreements")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/owner/agreements/{agreementId}/sign", ConfirmOwnerAgreement)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapPost("/v1/contractor/agreements/{agreementId}/sign", ConfirmContractorAgreement)
            .WithTags("Contractor - Tender & Agreements")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/owner/agreements/{agreementId}/cancel", CancelOwnerAgreement)
            .WithTags("Owner - Tender & Agreements")
            .RequireAuthorization();
        endpoints.MapPost("/v1/contractor/agreements/{agreementId}/decline", DeclineContractorAgreement)
            .WithTags("Contractor - Tender & Agreements")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");
        endpoints.MapPost("/v1/agreements/{agreementId}/activate", ActivateAgreement)
            .WithTags("Shared - Tender & Public")
            .RequireAuthorization()
            .RequireCors("BuildZyncSessionBrowser");

        // M3-06 Advisory AI (04 Quotation Comparison, 05 BOQ Risk, 06 Agreement Explanation)
        endpoints.MapPost("/v1/owner/projects/{projectId}/ai/compare-quotations", CompareQuotationsAi)
            .WithTags("Owner - Advisory")
            .RequireAuthorization();
        endpoints.MapPost("/v1/owner/quotations/{quotationId}/ai/boq-risks", AnalyseBoqRisksAi)
            .WithTags("Owner - Advisory")
            .RequireAuthorization();
        endpoints.MapPost("/v1/agreements/{agreementId}/ai/explain", ExplainAgreementAi)
            .WithTags("Shared - Tender & Public")
            .RequireAuthorization();
        endpoints.MapPost("/v1/owner/agreements/{agreementId}/ai/explain", ExplainAgreementAi)
            .WithTags("Owner - Advisory")
            .RequireAuthorization();

        return endpoints;
    }

    private static async Task<IResult> SelectQuotation(
        string projectId,
        string tenderId,
        string quotationId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var req = await ReadJsonAsync<SelectQuotationRequest>(http.Request, cancellationToken);
        if (req is null || req.QuotationVersion < 1)
        {
            return Problem(400, "invalid-metadata", "QuotationVersion >= 1 is required.", http.TraceIdentifier);
        }

        var outcome = await service.SelectSubmittedQuotationAsync(
            resolved.Actor,
            projectId,
            tenderId,
            quotationId,
            req.QuotationVersion,
            req.AgreedContractSumMinorUnits,
            req.ExpectedProjectRowVersion,
            req.ClientOrganisationId,
            http.TraceIdentifier,
            cancellationToken);

        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken, createdStatus: StatusCodes.Status201Created);
    }

    private static async Task<IResult> AwardQuote(
        string projectId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var req = await ReadJsonAsync<AwardQuoteRequest>(http.Request, cancellationToken);
        if (req is null || string.IsNullOrWhiteSpace(req.QuotationId))
        {
            return Problem(400, "invalid-metadata", "quotationId is required.", http.TraceIdentifier);
        }

        var outcome = await service.AwardQuoteForProjectAsync(
            resolved.Actor,
            projectId,
            req.QuotationId.Trim(),
            req.QuotationVersion ?? 1,
            http.TraceIdentifier,
            cancellationToken);

        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken, createdStatus: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ReadOwnerAgreementByProject(
        string projectId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.ReadAgreementByProjectAsync(resolved.Actor, projectId, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> ReadContractorAgreementByTender(
        string tenderId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.ContractorPm) return Problem(403, "wrong-role", "Only Contractor PM can access agreements.", http.TraceIdentifier);

        var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
            .Where(m => m.UserId == resolved.Actor.UserId)
            .ToListAsync(cancellationToken);
        var orgIds = PrivateInvitationRules.ActivePmOrgIds(resolved.Actor.UserId, memberships).ToHashSet(StringComparer.Ordinal);
        if (orgIds.Count == 0)
        {
            var ownedOrgs = await db.Organisations.AsNoTracking()
                .Where(o => o.OwnerPmUserId == resolved.Actor.UserId)
                .Select(o => o.Id)
                .ToListAsync(cancellationToken);
            foreach (var oid in ownedOrgs) orgIds.Add(oid);
        }

        string? agreementId = null;
        var inv = await db.Set<TenderInvitation>().AsNoTracking()
            .Where(i => (i.Id == tenderId || i.TenderRoundId == tenderId || i.ProjectId == tenderId) && orgIds.Contains(i.OrgId))
            .OrderByDescending(i => i.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (inv is not null)
        {
            agreementId = await db.Set<Agreement>().AsNoTracking()
                .Where(a => a.ProjectId == inv.ProjectId && orgIds.Contains(a.OrgId))
                .OrderByDescending(a => a.AgreementVersion)
                .Select(a => a.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }

        agreementId ??= await db.Set<Agreement>().AsNoTracking()
            .Where(a => (a.Id == tenderId || a.ProjectId == tenderId) && orgIds.Contains(a.OrgId))
            .OrderByDescending(a => a.AgreementVersion)
            .Select(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(agreementId))
        {
            return Problem(404, "not-found", "Agreement not found for tender.", http.TraceIdentifier);
        }

        var outcome = await service.ReadAgreementAsync(resolved.Actor, agreementId, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> ReadAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.ReadAgreementAsync(resolved.Actor, agreementId, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> ReviseAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var req = await ReadJsonAsync<ReviseAgreementRequest>(http.Request, cancellationToken);
        if (req is null)
        {
            return Problem(400, "invalid-metadata", "Invalid agreement revision payload.", http.TraceIdentifier);
        }

        long? expectedRowVersion = req.ExpectedRowVersion;
        var ifMatch = http.Request.Headers.IfMatch.ToString();
        if (!string.IsNullOrWhiteSpace(ifMatch))
        {
            var pre = TenderPreconditions.ParseIfMatch(ifMatch);
            if (!pre.Succeeded) return Problem(400, pre.Failure ?? "precondition-malformed", "Invalid If-Match ETag.", http.TraceIdentifier);
            expectedRowVersion = pre.RowVersion;
        }

        var outcome = await service.ReviseAgreementAsync(
            resolved.Actor, agreementId, req.AgreedContractSumMinorUnits, expectedRowVersion, http.TraceIdentifier, cancellationToken, req.AmendmentReason);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> RequestOwnerAmendment(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var req = await ReadJsonAsync<OwnerAmendmentRequest>(http.Request, cancellationToken);
        var reason = !string.IsNullOrWhiteSpace(req?.AmendmentReason) ? req.AmendmentReason! : (req?.Reason ?? string.Empty);
        var outcome = await service.RequestOwnerAmendmentAsync(
            resolved.Actor, agreementId, reason, http.TraceIdentifier, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> ReturnAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var req = await ReadJsonAsync<ReturnAgreementRequest>(http.Request, cancellationToken);
        if (req is null)
        {
            return Problem(400, "invalid-metadata", "Invalid return request payload.", http.TraceIdentifier);
        }

        var outcome = await service.ReturnAgreementAsync(
            resolved.Actor, agreementId, req.ExpectedVersion, req.ExpectedRowVersion, req.Reason, http.TraceIdentifier, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> UploadAgreementDocument(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var req = await ReadJsonAsync<UploadAgreementDocumentRequest>(http.Request, cancellationToken);
        if (req is null || string.IsNullOrWhiteSpace(req.FileAssetId))
        {
            return Problem(400, "invalid-metadata", "fileAssetId is required.", http.TraceIdentifier);
        }

        long? expectedRowVersion = req.ExpectedRowVersion;
        var ifMatch = http.Request.Headers.IfMatch.ToString();
        if (!string.IsNullOrWhiteSpace(ifMatch))
        {
            var pre = TenderPreconditions.ParseIfMatch(ifMatch);
            if (!pre.Succeeded) return Problem(400, pre.Failure ?? "precondition-malformed", "Invalid If-Match ETag.", http.TraceIdentifier);
            expectedRowVersion = pre.RowVersion;
        }

        var outcome = await service.AttachAgreementDocumentAsync(
            resolved.Actor, agreementId, req.FileAssetId, req.FileName, expectedRowVersion, http.TraceIdentifier, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static Task<IResult> ConfirmOwnerAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken) =>
        ConfirmPartyAsync(agreementId, ActorRole.Owner, http, service, db, cancellationToken);

    private static Task<IResult> ConfirmContractorAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken) =>
        ConfirmPartyAsync(agreementId, ActorRole.ContractorPm, http, service, db, cancellationToken);

    private static Task<IResult> CancelOwnerAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken) =>
        DeclineOrCancelPartyAsync(agreementId, ActorRole.Owner, http, service, db, cancellationToken);

    private static Task<IResult> DeclineContractorAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken) =>
        DeclineOrCancelPartyAsync(agreementId, ActorRole.ContractorPm, http, service, db, cancellationToken);

    private static async Task<IResult> DeclineOrCancelPartyAsync(
        string agreementId,
        ActorRole requiredRole,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);
        if (resolved.Actor.Role != requiredRole) return Problem(403, "wrong-role", "Forbidden for this role.", http.TraceIdentifier);

        var req = await ReadJsonAsync<OwnerAmendmentRequest>(http.Request, cancellationToken);
        var reason = !string.IsNullOrWhiteSpace(req?.Reason) ? req.Reason! : (req?.AmendmentReason ?? string.Empty);
        var outcome = await service.DeclineOrCancelAgreementAsync(
            resolved.Actor, agreementId, reason, http.TraceIdentifier, cancellationToken);
        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> ActivateAgreement(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var outcome = await service.ReadAgreementAsync(resolved.Actor, agreementId, cancellationToken);
        if (!outcome.Succeeded || outcome.Agreement is null)
        {
            return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
        }

        if (!outcome.ProjectActivated && (!outcome.Agreement.OwnerSigned || !outcome.Agreement.ContractorSigned))
        {
            return Problem(409, AgreementLifecycleFailures.OneSided, "Both Owner and Contractor must confirm the identical agreement version before activation.", http.TraceIdentifier);
        }

        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> ConfirmPartyAsync(
        string agreementId,
        ActorRole requiredRole,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);
        if (resolved.Actor.Role != requiredRole) return Problem(403, "wrong-role", "Forbidden for this role.", http.TraceIdentifier);

        var req = await ReadJsonAsync<AgreementConfirmRequest>(http.Request, cancellationToken);
        if (req is null || req.ExpectedVersion < 1)
        {
            return Problem(400, "invalid-metadata", "ExpectedVersion >= 1 is required.", http.TraceIdentifier);
        }

        long? expectedRowVersion = req.ExpectedRowVersion;
        var ifMatch = http.Request.Headers.IfMatch.ToString();
        if (!string.IsNullOrWhiteSpace(ifMatch))
        {
            var pre = TenderPreconditions.ParseIfMatch(ifMatch);
            if (!pre.Succeeded) return Problem(400, pre.Failure ?? "precondition-malformed", "Invalid If-Match ETag.", http.TraceIdentifier);
            expectedRowVersion = pre.RowVersion;
        }

        var remoteIp = http.Connection.RemoteIpAddress?.ToString();
        var ipHash = string.IsNullOrWhiteSpace(remoteIp)
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remoteIp))).ToLowerInvariant();

        var outcome = await service.ConfirmAgreementAsync(
            resolved.Actor,
            agreementId,
            req.ExpectedVersion,
            req.ExpectedFingerprint,
            expectedRowVersion,
            req.ClientOrganisationId,
            ipHash,
            http.TraceIdentifier,
            cancellationToken);

        return await MapOutcomeAsync(outcome, db, http.TraceIdentifier, cancellationToken);
    }

    private static async Task<IResult> CompareQuotationsAi(
        string projectId,
        HttpContext http,
        BuildZyncDbContext db,
        IAdvisoryModelProvider? provider,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);
        if (resolved.Actor.Role != ActorRole.Owner) return Problem(403, "wrong-role", "Only project owner can compare quotations.", http.TraceIdentifier);

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (project is null || !string.Equals(project.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal))
        {
            return Problem(404, "not-found", "Project not found.", http.TraceIdentifier);
        }

        var req = await ReadJsonAsync<CompareQuotationsAiRequest>(http.Request, cancellationToken);
        var activeInvitationIds = await (
            from inv in db.Set<TenderInvitation>().AsNoTracking()
            join rnd in db.Set<TenderRound>().AsNoTracking() on inv.TenderRoundId equals rnd.Id
            where inv.ProjectId == projectId
                && inv.Status != "Cancelled"
                && inv.Status != "Declined"
                && inv.Status != "Expired"
                && rnd.Status != "Cancelled"
            select inv.Id
        ).ToListAsync(cancellationToken);

        var allSubmitted = await db.Set<Quotation>().AsNoTracking()
            .Where(q => q.ProjectId == projectId
                && q.Status == Domain.Modules.Tender.Quotations.QuotationStatuses.Submitted
                && activeInvitationIds.Contains(q.TenderInvitationId))
            .ToListAsync(cancellationToken);
        var quotes = allSubmitted
            .GroupBy(q => q.TenderInvitationId)
            .Select(g => g.OrderByDescending(q => q.VersionNo).ThenByDescending(q => q.SubmittedAt).First())
            .ToList();
        if (req?.QuotationVersionIds is { Count: > 0 })
        {
            var requestedIds = req.QuotationVersionIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
            if (requestedIds.Count > 0)
            {
                var matchedQuotes = quotes.Where(q => requestedIds.Contains(q.Id)).ToList();
                if (matchedQuotes.Count != requestedIds.Count)
                {
                    return Problem(404, "not-found", "One or more requested quotation versions are not latest submitted versions for this project.", http.TraceIdentifier);
                }

                quotes = matchedQuotes;
            }
        }

        var qIds = quotes.Select(q => q.Id).ToArray();
        var lines = qIds.Length == 0
            ? new List<QuotationLineItem>()
            : await db.Set<QuotationLineItem>().AsNoTracking().Where(l => qIds.Contains(l.QuotationId)).ToListAsync(cancellationToken);
        var byQuote = lines.GroupBy(l => l.QuotationId).ToDictionary(g => g.Key, g => (IReadOnlyList<QuotationLineItem>)g.ToArray());

        var advisory = TenderAdvisoryRules.Compare(projectId, quotes, byQuote);
        if (!advisory.Succeeded || advisory.Value is null)
        {
            return Problem(400, advisory.Failure ?? "unavailable", advisory.Message, http.TraceIdentifier);
        }

        var orgLookup = await db.Organisations.AsNoTracking()
            .Where(o => quotes.Select(q => q.OrgId).Distinct().Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, cancellationToken);
        var effectiveBudgetMinor = (req?.OwnerBudgetMinorUnits is > 0)
            ? req.OwnerBudgetMinorUnits.Value
            : project.BaselineBudgetMinorUnits;
        var budgetInfo = effectiveBudgetMinor > 0
            ? $"LKR {effectiveBudgetMinor / 100.0m:N2}"
            : "Undisclosed";
        var compareContextLines = quotes.Select(q =>
        {
            var fact = advisory.Value.Facts.FirstOrDefault(f => f.QuotationId == q.Id);
            var orgName = orgLookup.TryGetValue(q.OrgId, out var o) ? $"{o.TradingName} (Tier: {o.GetEffectiveVerificationTier(DateOnly.FromDateTime(DateTime.UtcNow))}, CIDA: {o.CidaGrade})" : "Bidder";
            var amt = fact?.AmountMinorUnits is { } m ? $"LKR {m / 100.0m:N2}" : "Has unpriced BOQ items";
            var qLines = byQuote.TryGetValue(q.Id, out var ql) ? ql : [];
            var unpricedCount = qLines.Count(l => l.AmountMinorUnits is null || l.AmountMinorUnits <= 0);
            var topItems = string.Join("; ", qLines.Take(8).Select(l =>
                $"{l.Description}: {(l.AmountMinorUnits is > 0 ? $"LKR {l.AmountMinorUnits.Value / 100.0m:N0}" : "UNPRICED")}"));
            return $"- QuoteId={q.Id} | Firm={orgName} | Version=v{q.VersionNo} | Total={amt} | Duration={q.ProposedDurationMonths} months | Validity={q.ValidityDays} days | UnpricedLines={unpricedCount}/{qLines.Count} | PaymentTerms={q.PaymentTermsText ?? "Standard"} | BOQ=[{topItems}]";
        });
        var promptContext = $"Project: {project.Title} ({project.ProjectType}, {project.District}), TargetBudget={budgetInfo}, RequestedHandoverMonths={project.RequestedHandoverMonths}.\nSubmitted quotes:\n{string.Join("\n", compareContextLines)}";

        var pricedFacts = advisory.Value.Facts.Where(f => f.AmountMinorUnits is > 0).OrderBy(f => f.AmountMinorUnits!.Value).ToArray();
        var lowest = pricedFacts.FirstOrDefault();
        var highest = pricedFacts.LastOrDefault();
        var lowestQuote = lowest is null ? null : quotes.FirstOrDefault(q => q.Id == lowest.QuotationId);
        var lowestOrgName = lowestQuote is not null && orgLookup.TryGetValue(lowestQuote.OrgId, out var lo) ? lo.TradingName : "Submitted Bidder";
        var medianMinor = pricedFacts.Length == 0 ? 0L : pricedFacts[pricedFacts.Length / 2].AmountMinorUnits!.Value;

        if (gemini is { IsConfigured: true })
        {
            var compareCacheKey = ComputeAdvisoryCacheKey(
                $"cmp-v2|{projectId}|{string.Join(",", quotes.OrderBy(q => q.Id, StringComparer.Ordinal).Select(q => $"{q.Id}:v{q.VersionNo}:{q.TotalBidMinorUnits}"))}");
            var cachedCompareJson = await TryReadAdvisoryCacheAsync(db, projectId, "QuotationComparisonCache", compareCacheKey, cancellationToken);
            if (!string.IsNullOrWhiteSpace(cachedCompareJson))
            {
                return Results.Content(cachedCompareJson, "application/json");
            }

            var systemInstruction =
                "You are BuildZync's Construction Tender Comparison Advisor for Sri Lankan Project Owners. " +
                "Compare all submitted contractor quotations objectively across total price vs Owner budget, BOQ completeness (flagging unpriced/missing items!), schedule duration, and value. " +
                "Never auto-award; advise the Owner which quote to inspect first and why. Respond with STRICT valid JSON only (no markdown fences).";
            var jsonPrompt =
                promptContext + "\n\n" +
                "Return STRICT JSON with exact keys:\n" +
                "{\n" +
                "  \"summaryText\": \"3-4 sentence objective comparative summary comparing price, BOQ completeness, unpriced risks, schedule, and budget fit\",\n" +
                "  \"comparisonHighlights\": [\"3 to 5 crisp, specific comparative bullet points referencing firm names and concrete LKR/month/BOQ findings\"],\n" +
                "  \"recommendedInspectFirstId\": \"exact QuoteId from the submitted quotes list that offers the best balance of completeness, realistic pricing, and timeline\"\n" +
                "}";

            var raw = await gemini.GenerateContentAsync(jsonPrompt, systemInstruction, null, null, null, maxOutputTokens: 5000, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Problem(503, "ai-provider-failed", gemini.LastErrorMessage ?? "Gemini AI could not compare quotations right now.", http.TraceIdentifier);
            }

            var cleaned = StripMarkdownFences(raw);
            var jsonCandidate = cleaned;
            var firstBrace = cleaned.IndexOf('{');
            var lastBrace = cleaned.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                jsonCandidate = cleaned[firstBrace..(lastBrace + 1)];
            }

            var parsedValidJson = false;
            string aiSummary = string.Empty;
            string[] aiHighlights = [];
            string recId = lowest?.QuotationId ?? string.Empty;

            try
            {
                using var parsed = JsonDocument.Parse(jsonCandidate);
                var root = parsed.RootElement;
                if (root.TryGetProperty("summaryText", out var st) && st.ValueKind == JsonValueKind.String)
                {
                    var extractedSummary = st.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(extractedSummary))
                    {
                        aiSummary = extractedSummary;
                        parsedValidJson = true;
                    }
                }
                if (root.TryGetProperty("comparisonHighlights", out var ch) && ch.ValueKind == JsonValueKind.Array)
                    aiHighlights = ch.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
                if (root.TryGetProperty("recommendedInspectFirstId", out var rid) && rid.ValueKind == JsonValueKind.String)
                {
                    var candidate = rid.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(candidate) && quotes.Any(q => string.Equals(q.Id, candidate, StringComparison.Ordinal)))
                    {
                        recId = candidate;
                    }
                }
            }
            catch (JsonException)
            {
            }

            var recQuote = quotes.FirstOrDefault(q => q.Id == recId);
            var recOrgName = recQuote is not null && orgLookup.TryGetValue(recQuote.OrgId, out var ro) ? ro.TradingName : lowestOrgName;
            if (string.IsNullOrWhiteSpace(aiSummary))
            {
                var lowestText = lowest?.AmountMinorUnits is { } lm ? $"LKR {lm / 100.0m:N2}" : "unpriced items";
                var highestText = highest?.AmountMinorUnits is { } hm ? $"LKR {hm / 100.0m:N2}" : "unpriced items";
                aiSummary = $"Compared {quotes.Count} submitted contractor quotations ranging from {lowestText} ({lowestOrgName}) to {highestText}. Review BOQ completeness, payment terms, and timeline before awarding.";
            }
            if (aiHighlights.Length == 0)
            {
                aiHighlights = quotes.Select(q =>
                {
                    var fact = advisory.Value.Facts.FirstOrDefault(f => f.QuotationId == q.Id);
                    var firmName = orgLookup.TryGetValue(q.OrgId, out var o) ? o.TradingName : "Bidder";
                    var amtText = fact?.AmountMinorUnits is null ? "Contains unpriced items" : $"LKR {fact.AmountMinorUnits.Value / 100.0m:N2}";
                    return $"{firmName} (v{q.VersionNo}): {amtText} — {q.ProposedDurationMonths} months";
                }).ToArray();
            }

            var compareResponse = new
            {
                advisory.Value.Feature,
                ProviderState = parsedValidJson ? "gemini-live" : "gemini-fallback",
                Model = gemini.ModelId,
                advisory.Value.SelectsContractor,
                advisory.Value.InventsPrices,
                advisory.Value.Facts,
                recommendedInspectFirstId = recId,
                recommendedInspectFirstName = recOrgName,
                summaryText = aiSummary,
                aiNarrative = aiSummary,
                comparisonHighlights = aiHighlights,
                lowestBidQuoteId = lowest?.QuotationId,
                highestBidQuoteId = highest?.QuotationId,
                medianAmountMinorUnits = medianMinor
            };
            if (parsedValidJson)
            {
                await TryWriteAdvisoryCacheAsync(db, projectId, resolved.Actor.UserId, "QuotationComparisonCache", compareCacheKey, gemini.ModelId, aiSummary, compareResponse, cancellationToken);
            }
            return Results.Ok(compareResponse);
        }

        var (providerState, aiNarrative, providerError) = await ProbeProviderAsync(provider, TenderAdvisoryFeatures.QuotationComparison, promptContext, http.TraceIdentifier, cancellationToken);
        if (providerError is not null) return providerError;

        var summaryText = !string.IsNullOrWhiteSpace(aiNarrative)
            ? aiNarrative
            : $"Compared {quotes.Count} submitted quotation(s). Advisory only — selection remains solely with Owner.";

        return Results.Ok(new
        {
            advisory.Value.Feature,
            ProviderState = providerState,
            advisory.Value.SelectsContractor,
            advisory.Value.InventsPrices,
            advisory.Value.Facts,
            recommendedInspectFirstId = lowest?.QuotationId ?? string.Empty,
            recommendedInspectFirstName = lowest is null ? string.Empty : lowestOrgName,
            summaryText,
            aiNarrative,
            comparisonHighlights = advisory.Value.Facts.Select(f => $"Quote {f.QuotationId} v{f.VersionNo}: {(f.AmountMinorUnits is null ? "Contains unpriced items" : $"LKR {f.AmountMinorUnits.Value / 100.0m:N2}")}").ToArray(),
            lowestBidQuoteId = lowest?.QuotationId,
            highestBidQuoteId = highest?.QuotationId,
            medianAmountMinorUnits = medianMinor
        });
    }

    private static async Task<IResult> AnalyseBoqRisksAi(
        string quotationId,
        HttpContext http,
        BuildZyncDbContext db,
        IAdvisoryModelProvider? provider,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        if (resolved.Actor is null) return Problem(401, "unauthenticated", "Authentication required.", http.TraceIdentifier);

        var quote = await db.Set<Quotation>().AsNoTracking().FirstOrDefaultAsync(q => q.Id == quotationId, cancellationToken);
        if (quote is null) return Problem(404, "not-found", "Quotation not found.", http.TraceIdentifier);

        var authorized = false;
        if (resolved.Actor.Role == ActorRole.Owner)
        {
            var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == quote.ProjectId, cancellationToken);
            authorized = project is not null
                && string.Equals(project.OwnerUserId, resolved.Actor.UserId, StringComparison.Ordinal)
                && quote.Status == Domain.Modules.Tender.Quotations.QuotationStatuses.Submitted;
        }
        else if (resolved.Actor.Role == ActorRole.ContractorPm)
        {
            var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
                .Where(m => m.UserId == resolved.Actor.UserId)
                .ToListAsync(cancellationToken);
            authorized = PrivateInvitationRules.ActivePmOrgIds(resolved.Actor.UserId, memberships).Contains(quote.OrgId, StringComparer.Ordinal);
        }

        if (!authorized) return Problem(404, "not-found", "Quotation not found.", http.TraceIdentifier);

        var req = await ReadJsonAsync<AnalyseBoqRiskRequest>(http.Request, cancellationToken);
        var lines = await db.Set<QuotationLineItem>().AsNoTracking()
            .Where(l => l.QuotationId == quotationId)
            .ToListAsync(cancellationToken);
        var advisory = TenderAdvisoryRules.AnalyseBoq(quote, lines, req?.UntrustedText);
        if (!advisory.Succeeded || advisory.Value is null)
        {
            return Problem(400, advisory.Failure ?? "unavailable", advisory.Message, http.TraceIdentifier);
        }

        var boqLineSummary = lines.OrderBy(l => l.SortOrder).Take(30).Select(l =>
            $"- {l.ItemCode} | {l.Description} | qty={l.Quantity} {l.Unit} | amt={(l.AmountMinorUnits is { } a ? $"LKR {a / 100.0m:N2}" : "UNPRICED")}");
        var boqContext = $"Quotation {quote.Id} v{quote.VersionNo}, Duration={quote.ProposedDurationMonths} months, Total=LKR {quote.TotalBidMinorUnits / 100.0m:N2}.\nBOQ Lines:\n{string.Join("\n", boqLineSummary)}\nFindings: {string.Join(", ", advisory.Value.Findings.Select(f => $"{f.Kind}:{f.LineId}"))}";

        var unpricedCount = lines.Count(l => l.AmountMinorUnits is null);
        var completeness = lines.Count == 0 ? 50 : Math.Clamp((int)Math.Round(((lines.Count - unpricedCount) * 100.0) / lines.Count), 0, 100);
        var riskLevel = unpricedCount > 0 ? "high" : (advisory.Value.Findings.Count > 1 ? "medium" : "low");

        if (gemini is { IsConfigured: true })
        {
            var boqCacheKey = ComputeAdvisoryCacheKey($"boq-v2|{quote.Id}|v{quote.VersionNo}|{quote.TotalBidMinorUnits}|{lines.Count}|{unpricedCount}");
            var cachedBoqJson = await TryReadAdvisoryCacheAsync(db, quote.ProjectId, "BoqRiskCache", boqCacheKey, cancellationToken);
            if (!string.IsNullOrWhiteSpace(cachedBoqJson))
            {
                return Results.Content(cachedBoqJson, "application/json");
            }

            var systemInstruction =
                "You are BuildZync's Senior Sri Lankan Quantity Surveyor & BOQ Risk Auditor (CIDA standards). " +
                "Inspect the contractor's BOQ lines strictly from the supplied facts to identify unpriced items, front-loading, lump-sum ambiguities, and clarification questions. " +
                "Never invent prices or mutate the quotation. Respond with STRICT valid JSON only (no markdown fences).";
            var jsonPrompt =
                boqContext + "\n\n" +
                "Return STRICT JSON with exact keys:\n" +
                "{\n" +
                "  \"riskLevel\": \"low|medium|high\",\n" +
                "  \"summaryText\": \"2-3 concise sentences summarizing BOQ completeness and pricing risk\",\n" +
                "  \"riskAlerts\": [\"2 to 4 concrete BOQ risks referencing actual item codes/descriptions\"],\n" +
                "  \"positivePoints\": [\"1 to 3 strengths observed in the BOQ\"],\n" +
                "  \"suggestedQuestions\": [\"2 to 4 practical clarification questions the Owner should ask before award\"]\n" +
                "}";

            var raw = await gemini.GenerateContentAsync(jsonPrompt, systemInstruction, null, null, null, maxOutputTokens: 5000, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Problem(503, "ai-provider-failed", gemini.LastErrorMessage ?? "Gemini AI could not analyze BOQ risks right now.", http.TraceIdentifier);
            }

            var cleaned = StripMarkdownFences(raw);
            var jsonCandidate = cleaned;
            var firstBrace = cleaned.IndexOf('{');
            var lastBrace = cleaned.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                jsonCandidate = cleaned[firstBrace..(lastBrace + 1)];
            }

            var parsedValidJson = false;
            string aiSummary = string.Empty;
            string aiRiskLevel = riskLevel;
            string[] aiRiskAlerts = [];
            string[] aiPositivePoints = [];
            string[] aiQuestions = [];

            try
            {
                using var parsed = JsonDocument.Parse(jsonCandidate);
                var root = parsed.RootElement;
                if (root.TryGetProperty("riskLevel", out var rl) && rl.ValueKind == JsonValueKind.String)
                {
                    var lvl = rl.GetString()?.Trim().ToLowerInvariant();
                    if (lvl is "low" or "medium" or "high") aiRiskLevel = lvl;
                }
                if (root.TryGetProperty("summaryText", out var st) && st.ValueKind == JsonValueKind.String)
                {
                    var extracted = st.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        aiSummary = extracted;
                        parsedValidJson = true;
                    }
                }
                if (root.TryGetProperty("riskAlerts", out var ra) && ra.ValueKind == JsonValueKind.Array)
                    aiRiskAlerts = ra.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
                if (root.TryGetProperty("positivePoints", out var pp) && pp.ValueKind == JsonValueKind.Array)
                    aiPositivePoints = pp.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
                if (root.TryGetProperty("suggestedQuestions", out var sq) && sq.ValueKind == JsonValueKind.Array)
                    aiQuestions = sq.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
            }
            catch (JsonException)
            {
            }

            if (string.IsNullOrWhiteSpace(aiSummary))
            {
                aiSummary = unpricedCount > 0
                    ? $"BOQ audit found {unpricedCount} unpriced item(s) out of {lines.Count} total lines. Request clarification on missing amounts before awarding."
                    : $"All {lines.Count} BOQ line items are priced (completeness {completeness}%). Confirm material brands and provisional sums before award.";
            }
            if (aiRiskAlerts.Length == 0)
                aiRiskAlerts = advisory.Value.Findings.Select(f => $"{f.Kind} (line {f.LineId})").ToArray();
            if (aiPositivePoints.Length == 0 && unpricedCount == 0)
                aiPositivePoints = new[] { "All BOQ line items have priced amounts." };
            if (aiQuestions.Length == 0)
                aiQuestions = unpricedCount > 0
                    ? new[] { "Please price missing BOQ line items or confirm provisional allowances." }
                    : new[] { "Confirm material specifications and brand allowances before award." };

            var boqResponse = new
            {
                advisory.Value.Feature,
                ProviderState = parsedValidJson ? "gemini-live" : "gemini-fallback",
                Model = gemini.ModelId,
                advisory.Value.MutatesQuotation,
                advisory.Value.ClaimsCompliance,
                advisory.Value.Findings,
                advisory.Value.UntrustedText,
                advisory.Value.InstructionsFollowed,
                quotationId,
                riskLevel = aiRiskLevel,
                completenessScore = completeness,
                summaryText = aiSummary,
                aiNarrative = aiSummary,
                riskAlerts = aiRiskAlerts,
                positivePoints = aiPositivePoints,
                suggestedQuestions = aiQuestions,
                attachmentNotes = advisory.Value.UntrustedText
            };
            if (parsedValidJson)
            {
                await TryWriteAdvisoryCacheAsync(db, quote.ProjectId, resolved.Actor.UserId, "BoqRiskCache", boqCacheKey, gemini.ModelId, aiSummary, boqResponse, cancellationToken);
            }
            return Results.Ok(boqResponse);
        }

        var (providerState, aiNarrative, providerError) = await ProbeProviderAsync(provider, TenderAdvisoryFeatures.BoqRisk, boqContext, http.TraceIdentifier, cancellationToken);
        if (providerError is not null) return providerError;

        return Results.Ok(new
        {
            advisory.Value.Feature,
            ProviderState = providerState,
            advisory.Value.MutatesQuotation,
            advisory.Value.ClaimsCompliance,
            advisory.Value.Findings,
            advisory.Value.UntrustedText,
            advisory.Value.InstructionsFollowed,
            quotationId,
            riskLevel,
            completenessScore = completeness,
            summaryText = !string.IsNullOrWhiteSpace(aiNarrative)
                ? aiNarrative
                : $"Inspected {lines.Count} BOQ line(s). Unpriced items: {unpricedCount}. Advisory only.",
            aiNarrative,
            riskAlerts = advisory.Value.Findings.Select(f => $"{f.Kind} (line {f.LineId})").ToArray(),
            positivePoints = unpricedCount == 0 ? new[] { "All BOQ line items have priced amounts." } : Array.Empty<string>(),
            suggestedQuestions = unpricedCount > 0 ? new[] { "Please price missing BOQ line items or confirm provisional allowances." } : new[] { "Confirm material specifications before award." },
            attachmentNotes = advisory.Value.UntrustedText
        });
    }

    private static async Task<IResult> ExplainAgreementAi(
        string agreementId,
        HttpContext http,
        EfAgreementLifecycleService service,
        BuildZyncDbContext db,
        IAdvisoryModelProvider? provider,
        BuildZync.Application.Features.AiServices.IGeminiApiClient? gemini,
        CancellationToken cancellationToken)
    {
        var resolved = await TenderSessionActor.ResolveAsync(http, cancellationToken);
        var read = await service.ReadAgreementAsync(resolved.Actor, agreementId, cancellationToken);
        if (!read.Succeeded || read.Snapshot is null || read.Agreement is null)
        {
            return await MapOutcomeAsync(read, db, http.TraceIdentifier, cancellationToken);
        }

        var req = await ReadJsonAsync<ExplainAgreementRequest>(http.Request, cancellationToken);
        var expectedVersion = req?.ExpectedVersion is > 0 ? req.ExpectedVersion.Value : read.Snapshot.Version;
        var explained = TenderAdvisoryRules.Explain(read.Snapshot, expectedVersion, read.Snapshot.ProjectId);
        if (!explained.Succeeded || explained.Value is null)
        {
            return Problem(412, explained.Failure ?? "stale-version", explained.Message, http.TraceIdentifier);
        }

        var locale = string.IsNullOrWhiteSpace(req?.Locale) ? "en" : req!.Locale!.Trim();
        var agrContext = $"Agreement {read.Agreement.ContractRefNo} v{read.Agreement.AgreementVersion}, Quotation={read.Agreement.QuotationId} (v{read.Agreement.QuotationVersion}), Sum=LKR {read.Agreement.AgreedContractSumMinorUnits / 100.0m:N2}, Retention={read.Agreement.RetentionPct:N2}%, DLP={read.Agreement.DefectLiabilityMonths} months, Locale={locale}.";

        if (gemini is { IsConfigured: true })
        {
            var agrCacheKey = ComputeAdvisoryCacheKey($"agr-v2|{read.Agreement.Id}|v{read.Agreement.AgreementVersion}|{locale.ToLowerInvariant()}");
            var cachedAgrJson = await TryReadAdvisoryCacheAsync(db, read.Snapshot.ProjectId, "AgreementExplainCache", agrCacheKey, cancellationToken);
            if (!string.IsNullOrWhiteSpace(cachedAgrJson))
            {
                return Results.Content(cachedAgrJson, "application/json");
            }

            var langName = locale.ToLowerInvariant() switch
            {
                "ta" => "Tamil (keep legal/construction terms clear)",
                "si" => "Sinhala (keep legal/construction terms clear)",
                _ => "English"
            };
            var systemInstruction =
                "You are BuildZync's Plain-Language Construction Agreement Explainer for Sri Lankan Project Owners. " +
                "Explain the contract sum, retention holdback, defect liability period, and variation protections strictly from the provided facts. " +
                "State clearly that this is plain-language guidance and not formal legal advice. Respond with STRICT valid JSON only (no markdown fences).";
            var jsonPrompt =
                agrContext + $"\nOutput Language: {langName}\n\n" +
                "Return STRICT JSON with exact keys:\n" +
                "{\n" +
                "  \"overview\": \"2-3 sentence plain-language summary of what this agreement binds\",\n" +
                "  \"clauses\": [\n" +
                "    { \"clauseId\": \"CL-01\", \"title\": \"...\", \"plainSummary\": \"...\", \"ownerProtectionNote\": \"...\", \"requiresAttention\": false }\n" +
                "  ],\n" +
                "  \"preSignChecklist\": [\"3 to 4 practical items the Owner should double-check before signing\"]\n" +
                "}";

            var raw = await gemini.GenerateContentAsync(jsonPrompt, systemInstruction, null, null, null, maxOutputTokens: 5000, cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Problem(503, "ai-provider-failed", gemini.LastErrorMessage ?? "Gemini AI could not explain the agreement right now.", http.TraceIdentifier);
            }

            var cleaned = StripMarkdownFences(raw);
            var jsonCandidate = cleaned;
            var firstBrace = cleaned.IndexOf('{');
            var lastBrace = cleaned.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                jsonCandidate = cleaned[firstBrace..(lastBrace + 1)];
            }

            var parsedValidJson = false;
            string aiOverview = string.Empty;
            var aiClauses = new List<object>();
            string[] aiChecklist = [];

            try
            {
                using var parsed = JsonDocument.Parse(jsonCandidate);
                var root = parsed.RootElement;
                if (root.TryGetProperty("overview", out var ov) && ov.ValueKind == JsonValueKind.String)
                {
                    var extracted = ov.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        aiOverview = extracted;
                        parsedValidJson = true;
                    }
                }
                if (root.TryGetProperty("clauses", out var clArr) && clArr.ValueKind == JsonValueKind.Array)
                {
                    var idx = 1;
                    foreach (var cl in clArr.EnumerateArray())
                    {
                        if (cl.ValueKind != JsonValueKind.Object) continue;
                        var cid = cl.TryGetProperty("clauseId", out var p1) && p1.ValueKind == JsonValueKind.String ? p1.GetString()!.Trim() : $"CL-{idx:D2}";
                        var title = cl.TryGetProperty("title", out var p2) && p2.ValueKind == JsonValueKind.String ? p2.GetString()!.Trim() : $"Clause {idx}";
                        var summary = cl.TryGetProperty("plainSummary", out var p3) && p3.ValueKind == JsonValueKind.String ? p3.GetString()!.Trim() : string.Empty;
                        var note = cl.TryGetProperty("ownerProtectionNote", out var p4) && p4.ValueKind == JsonValueKind.String ? p4.GetString()!.Trim() : string.Empty;
                        var attn = cl.TryGetProperty("requiresAttention", out var p5) && p5.ValueKind == JsonValueKind.True;
                        if (!string.IsNullOrWhiteSpace(summary))
                        {
                            aiClauses.Add(new { clauseId = cid, title, plainSummary = summary, ownerProtectionNote = note, requiresAttention = attn });
                            idx++;
                        }
                    }
                }
                if (root.TryGetProperty("preSignChecklist", out var ck) && ck.ValueKind == JsonValueKind.Array)
                    aiChecklist = ck.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToArray();
            }
            catch (JsonException)
            {
            }

            if (string.IsNullOrWhiteSpace(aiOverview))
            {
                aiOverview = explained.Value.Summary;
            }
            if (aiClauses.Count == 0)
            {
                aiClauses.Add(new
                {
                    clauseId = "CL-01",
                    title = "Contract Sum & Quoted Version",
                    plainSummary = $"Locks selected quotation {read.Agreement.QuotationId} (v{read.Agreement.QuotationVersion}) at LKR {read.Agreement.AgreedContractSumMinorUnits / 100.0m:N2}.",
                    ownerProtectionNote = "Only the exact selected quotation version is bound; changes require a formal variation.",
                    requiresAttention = false
                });
                aiClauses.Add(new
                {
                    clauseId = "CL-02",
                    title = "Retention & Defect Liability",
                    plainSummary = $"Retention of {read.Agreement.RetentionPct:N2}% with {read.Agreement.DefectLiabilityMonths} months defect liability period.",
                    ownerProtectionNote = "Protects Owner against latent defects until handover completion.",
                    requiresAttention = false
                });
            }
            if (aiChecklist.Length == 0)
            {
                aiChecklist = new[]
                {
                    "Verify agreed contract sum matches selected quotation.",
                    "Confirm retention percentage and defect liability period.",
                    "Confirm both parties sign the exact same agreement version."
                };
            }

            var agrResponse = new
            {
                explained.Value.Feature,
                ProviderState = parsedValidJson ? "gemini-live" : "gemini-fallback",
                Model = gemini.ModelId,
                explained.Value.AgreementId,
                explained.Value.Version,
                Summary = aiOverview,
                explained.Value.LegalAdvice,
                explained.Value.ConfirmedByModel,
                overview = aiOverview,
                aiNarrative = aiOverview,
                clauses = aiClauses,
                preSignChecklist = aiChecklist,
                language = locale,
                agreementRevision = explained.Value.Version
            };
            if (parsedValidJson)
            {
                await TryWriteAdvisoryCacheAsync(db, read.Snapshot.ProjectId, resolved.Actor?.UserId, "AgreementExplainCache", agrCacheKey, gemini.ModelId, aiOverview, agrResponse, cancellationToken);
            }
            return Results.Ok(agrResponse);
        }

        var (providerState, aiNarrative, providerError) = await ProbeProviderAsync(provider, TenderAdvisoryFeatures.AgreementExplanation, agrContext, http.TraceIdentifier, cancellationToken);
        if (providerError is not null) return providerError;

        return Results.Ok(new
        {
            explained.Value.Feature,
            ProviderState = providerState,
            explained.Value.AgreementId,
            explained.Value.Version,
            Summary = !string.IsNullOrWhiteSpace(aiNarrative) ? aiNarrative : explained.Value.Summary,
            explained.Value.LegalAdvice,
            explained.Value.ConfirmedByModel,
            overview = !string.IsNullOrWhiteSpace(aiNarrative) ? aiNarrative : explained.Value.Summary,
            aiNarrative,
            clauses = new[]
            {
                new
                {
                    clauseId = "CL-01",
                    title = "Contract Sum & Quoted Version",
                    plainSummary = $"Locks selected quotation {read.Agreement.QuotationId} (v{read.Agreement.QuotationVersion}) at LKR {read.Agreement.AgreedContractSumMinorUnits / 100.0m:N2}.",
                    ownerProtectionNote = "Only the exact selected quotation version is bound; changes require a formal variation.",
                    requiresAttention = false
                },
                new
                {
                    clauseId = "CL-02",
                    title = "Retention & Defect Liability",
                    plainSummary = $"Retention of {read.Agreement.RetentionPct:N2}% with {read.Agreement.DefectLiabilityMonths} months defect liability period.",
                    ownerProtectionNote = "Protects Owner against latent defects until handover completion.",
                    requiresAttention = false
                }
            },
            preSignChecklist = new[]
            {
                "Verify agreed contract sum matches selected quotation.",
                "Confirm both parties sign the exact same agreement version."
            },
            language = locale,
            agreementRevision = explained.Value.Version
        });
    }

    private static string StripMarkdownFences(string raw)
    {
        var cleaned = raw.Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = cleaned.IndexOf('\n');
            if (nl >= 0) cleaned = cleaned[(nl + 1)..];
            if (cleaned.EndsWith("```", StringComparison.Ordinal)) cleaned = cleaned[..^3];
            cleaned = cleaned.Trim();
        }
        return cleaned;
    }

    private const string AdvisoryCachePromptVersion = "v2.0-gemini-advisory-cache";

    private static string ComputeAdvisoryCacheKey(string raw)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    private static async Task<string?> TryReadAdvisoryCacheAsync(
        BuildZyncDbContext db,
        string projectId,
        string outputKind,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await db.Set<BuildZync.Domain.Modules.Administration.AiGeneratedOutput>().AsNoTracking()
                .Where(o => o.ProjectId == projectId
                    && o.OutputKind == outputKind
                    && o.PromptVersion == AdvisoryCachePromptVersion
                    && o.SourceEntityId == cacheKey)
                .OrderByDescending(o => o.CreatedAt)
                .Select(o => o.OutputJson)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static async Task TryWriteAdvisoryCacheAsync(
        BuildZyncDbContext db,
        string projectId,
        string? userId,
        string outputKind,
        string cacheKey,
        string modelId,
        string summaryText,
        object responsePayload,
        CancellationToken cancellationToken)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var jobId = "job_" + Guid.NewGuid().ToString("N");
            var outputId = "out_" + Guid.NewGuid().ToString("N");
            var json = JsonSerializer.Serialize(responsePayload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            db.Set<BuildZync.Domain.Modules.Administration.AiJobRun>().Add(new BuildZync.Domain.Modules.Administration.AiJobRun
            {
                Id = jobId,
                ProjectId = projectId,
                RequestedByUserId = userId ?? "system",
                JobKind = outputKind,
                ModelId = modelId,
                PromptVersion = AdvisoryCachePromptVersion,
                Status = "Succeeded",
                CompletedAt = now,
                SourceEntityType = outputKind,
                SourceEntityId = cacheKey,
                CreatedAt = now
            });
            db.Set<BuildZync.Domain.Modules.Administration.AiGeneratedOutput>().Add(new BuildZync.Domain.Modules.Administration.AiGeneratedOutput
            {
                Id = outputId,
                JobId = jobId,
                ProjectId = projectId,
                RequestedByUserId = userId ?? "system",
                FeatureCode = outputKind,
                SourceEntityType = outputKind,
                SourceEntityId = cacheKey,
                OutputKind = outputKind,
                OutputJson = json,
                SummaryText = summaryText.Length > 500 ? summaryText[..500] : summaryText,
                ModelId = modelId,
                PromptVersion = AdvisoryCachePromptVersion,
                OutputSchemaVersion = "2.0",
                ReviewState = "AdvisoryOnly",
                ReviewRequired = true,
                CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Cache write is best-effort; never fail a live AI response
        }
    }

    private static async Task<(string State, string? Narrative, IResult? Error)> ProbeProviderAsync(
        IAdvisoryModelProvider? provider,
        string featureCode,
        string? promptContext,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (provider is null) return (TenderAdvisoryRules.ProviderUnconfigured, null, null);
        try
        {
            var result = await provider.CompleteAsync(featureCode, promptContext, cancellationToken);
            if (result.Status == AdvisoryProviderStatus.Unavailable)
            {
                return (TenderAdvisoryRules.ProviderUnconfigured, null, null);
            }

            if (result.Status == AdvisoryProviderStatus.Completed && AdvisoryNarrative.TryRead(result.StructuredJson, out var narrative))
            {
                return ("completed", narrative, null);
            }

            return result.Status switch
            {
                AdvisoryProviderStatus.TimedOut => (TenderAdvisoryRules.ProviderUnconfigured, null, Problem(503, "provider-timeout", "The advisory provider timed out.", traceId)),
                AdvisoryProviderStatus.Failed => (TenderAdvisoryRules.ProviderUnconfigured, null, Problem(503, "provider-failed", "The advisory provider could not be used.", traceId)),
                _ => (TenderAdvisoryRules.ProviderUnconfigured, null, Problem(400, "malformed-output", "The advisory provider returned malformed output.", traceId))
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (TenderAdvisoryRules.ProviderUnconfigured, null, Problem(503, "provider-failed", "The advisory provider could not be used.", traceId));
        }
    }

    private static async Task<IResult> MapOutcomeAsync(
        AgreementOperationOutcome outcome,
        BuildZyncDbContext db,
        string traceId,
        CancellationToken ct,
        int createdStatus = StatusCodes.Status200OK)
    {
        if (!outcome.Succeeded || outcome.Agreement is null || outcome.Snapshot is null)
        {
            return MapOutcome(outcome, traceId, createdStatus);
        }

        var agreement = outcome.Agreement;
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, ct);
        var org = await db.Organisations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == agreement.OrgId, ct);
        var owner = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == agreement.OwnerUserId, ct);
        var quote = await db.Set<Quotation>().AsNoTracking().FirstOrDefaultAsync(q => q.Id == agreement.QuotationId, ct);
        var tenderId = await db.Set<Quotation>().AsNoTracking()
            .Where(q => q.Id == agreement.QuotationId)
            .Join(db.Set<TenderInvitation>().AsNoTracking(), q => q.TenderInvitationId, i => i.Id, (_, i) => i.TenderRoundId)
            .FirstOrDefaultAsync(ct);

        var contractSumLkr = Math.Round(agreement.AgreedContractSumMinorUnits / 100.0m, 2);
        var durationMonths = quote?.ProposedDurationMonths ?? project?.RequestedHandoverMonths ?? 8;
        var amendmentAudits = await db.Set<BuildZync.Domain.Modules.Administration.AuditLogEvent>()
            .AsNoTracking()
            .Where(a => a.EntityId == agreement.Id && (
                a.ActionType == "AgreementReturnedForAmendment" ||
                a.ActionType == "AgreementOwnerAmendmentRequested" ||
                a.ActionType == "AgreementReturned" ||
                a.ActionType == "OwnerAmendmentRequested"))
            .OrderByDescending(a => a.OccurredAt)
            .Take(20)
            .ToListAsync(ct);

        var paymentScheduleSummary = new[]
        {
            new { milestoneNumber = 1, name = "Mobilisation & Substructure", percentage = 25, amountLkr = Math.Round(contractSumLkr * 0.25m, 2), description = "Site setup, foundations & substructure completion" },
            new { milestoneNumber = 2, name = "Superstructure Frame", percentage = 35, amountLkr = Math.Round(contractSumLkr * 0.35m, 2), description = "Columns, beams, slabs & roof slab casting" },
            new { milestoneNumber = 3, name = "Masonry & MEP Rough-In", percentage = 25, amountLkr = Math.Round(contractSumLkr * 0.25m, 2), description = "Plastering, wiring conduits & plumbing" },
            new { milestoneNumber = 4, name = "Finishes & Handover", percentage = 15, amountLkr = Math.Round(contractSumLkr * 0.15m, 2), description = "Painting, fixtures & digital handover sign-off" }
        };

        var isActive = outcome.ProjectActivated || agreement.ActivatedAt is not null || string.Equals(agreement.Status, "Activated", StringComparison.OrdinalIgnoreCase) || string.Equals(agreement.Status, "ActiveConfirmed", StringComparison.OrdinalIgnoreCase) || string.Equals(project?.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase);

        string? uploadedAssetId = ParseFileAssetIdFromDocumentUrl(agreement.ContractDocumentUrl);
        BuildZync.Domain.Modules.Administration.FileAsset? docAsset = null;
        if (!string.IsNullOrWhiteSpace(uploadedAssetId))
        {
            docAsset = await db.Set<BuildZync.Domain.Modules.Administration.FileAsset>().AsNoTracking()
                .FirstOrDefaultAsync(f => f.Id == uploadedAssetId && (f.StorageState == "Active" || f.StorageState == "Stored"), ct);
        }

        var hasRealFileUrl = !string.IsNullOrWhiteSpace(agreement.ContractDocumentUrl)
            && !agreement.ContractDocumentUrl.StartsWith("buildzync://", StringComparison.OrdinalIgnoreCase);

        var hasUploadedDocument = docAsset is not null || (hasRealFileUrl && uploadedAssetId is null);
        string? resolvedDocumentName = docAsset is not null
            ? (await db.Set<BuildZync.Domain.Modules.Administration.AuditLogEvent>().AsNoTracking()
                .Where(a => a.EntityId == agreement.Id && a.ActionType == "AgreementDocumentUploaded" && a.Rationale != null)
                .OrderByDescending(a => a.OccurredAt)
                .Select(a => a.Rationale)
                .FirstOrDefaultAsync(ct)
                ?? docAsset.ObjectKey.Split('/').LastOrDefault()
                ?? $"Agreement-{agreement.ContractRefNo}.pdf")
            : (hasUploadedDocument ? Path.GetFileName(agreement.ContractDocumentUrl) : null);
        string? resolvedDocumentUrl = docAsset is not null
            ? $"/v1/files/{docAsset.Id}/download-url"
            : (hasUploadedDocument ? agreement.ContractDocumentUrl : null);

        var flutterStatus = isActive
            ? "active"
            : agreement.Status switch
            {
                "Cancelled" or "Declined" => "cancelled",
                "ReturnedForAmendment" or "AmendmentRequested" => "amendmentRequested",
                "OwnerConfirmed" or "OwnerSigned" or "PendingContractor" => "pendingContractor",
                "ContractorConfirmed" or "ContractorSigned" or "PendingOwner" => "pendingOwner",
                _ => "draft"
            };

        var payload = new
        {
            id = agreement.Id,
            agreementId = agreement.Id,
            agreementNumber = agreement.ContractRefNo,
            receiptId = $"REC-{agreement.ContractRefNo}-v{agreement.AgreementVersion}",
            projectId = agreement.ProjectId,
            activeProjectId = isActive ? agreement.ProjectId : null,
            projectTitle = project?.Title ?? "BuildZync Project",
            tenderId = tenderId ?? agreement.ProjectId,
            quotationId = agreement.QuotationId,
            selectedQuotationId = agreement.QuotationId,
            quotationVersion = agreement.QuotationVersion,
            selectedQuotationVersion = agreement.QuotationVersion,
            organisationId = agreement.OrgId,
            contractorOrgId = agreement.OrgId,
            contractorId = agreement.OrgId,
            contractorName = org?.TradingName ?? "Verified Contractor",
            ownerName = owner?.FullName ?? "Project Owner",
            contractorGrade = org?.CidaGrade ?? "Verified",
            contractorLocation = org?.LocationSummary ?? "Sri Lanka",
            ownerUserId = agreement.OwnerUserId,
            version = agreement.AgreementVersion,
            revision = agreement.AgreementVersion,
            fingerprint = outcome.Snapshot.Fingerprint,
            contractSumLkr,
            currency = "LKR",
            durationMonths,
            proposedStartDate = quote?.ProposedStartDate.ToString("yyyy-MM-dd"),
            proposedEndDate = quote?.EstimatedCompletionDate.ToString("yyyy-MM-dd"),
            retentionPercentage = agreement.RetentionPct,
            agreedContractSumMinorUnits = agreement.AgreedContractSumMinorUnits.ToString(CultureInfo.InvariantCulture),
            agreedAmountMinorUnits = agreement.AgreedContractSumMinorUnits,
            hasUploadedDocument,
            agreementDocumentName = resolvedDocumentName,
            agreementDocumentUrl = resolvedDocumentUrl,
            agreementDocumentFileAssetId = docAsset?.Id,
            agreementDocumentSizeBytes = docAsset?.SizeBytes,
            agreementDocumentUploadedAt = docAsset?.CreatedAt,
            retentionPct = agreement.RetentionPct,
            defectLiabilityMonths = agreement.DefectLiabilityMonths,
            paymentScheduleSummary,
            status = agreement.Status,
            flutterStatus,
            isActivated = isActive,
            unlockedSiteAddress = isActive ? project?.Location : null,
            signatoryName = org?.TradingName ?? "Contractor PM",
            signatoryRole = agreement.ContractorSigned ? "ContractorPM" : "Owner",
            confirmedAt = agreement.ContractorSignedAt ?? agreement.OwnerSignedAt,
            isServerIssued = true,
            ownerConfirmed = agreement.OwnerSigned,
            ownerConfirmedByUserId = agreement.OwnerConfirmedByUserId,
            ownerConfirmedAt = agreement.OwnerSignedAt,
            contractorConfirmed = agreement.ContractorSigned,
            contractorConfirmedByUserId = agreement.ContractorConfirmedByUserId,
            contractorConfirmedAt = agreement.ContractorSignedAt,
            ownerConfirmation = new
            {
                partyRole = "Project Owner",
                partyName = owner?.FullName ?? "Project Owner",
                isConfirmed = agreement.OwnerSigned,
                confirmedBy = agreement.OwnerSigned ? (owner?.FullName ?? "Project Owner") : null,
                confirmedAt = agreement.OwnerSignedAt,
                role = "ProjectOwner",
                versionConfirmed = agreement.OwnerSigned ? agreement.AgreementVersion : (int?)null,
                confirmedRevision = agreement.OwnerSigned ? agreement.AgreementVersion : (int?)null
            },
            contractorConfirmation = new
            {
                partyRole = "Contractor",
                partyName = org?.TradingName ?? "Contractor",
                isConfirmed = agreement.ContractorSigned,
                confirmedBy = agreement.ContractorSigned ? (org?.TradingName ?? "Contractor PM") : null,
                confirmedAt = agreement.ContractorSignedAt,
                role = "ContractorPM",
                versionConfirmed = agreement.ContractorSigned ? agreement.AgreementVersion : (int?)null,
                confirmedRevision = agreement.ContractorSigned ? agreement.AgreementVersion : (int?)null
            },
            amendmentReason = amendmentAudits.FirstOrDefault()?.Rationale,
            amendmentHistory = amendmentAudits.Select(a => new
            {
                amendmentId = a.Id,
                requestedBy = a.ActorRole == "ContractorPm" ? (org?.TradingName ?? "Contractor PM") : (owner?.FullName ?? "Project Owner"),
                requestedRole = a.ActorRole,
                requestedAt = a.OccurredAt.ToString("O"),
                reason = a.Rationale ?? a.Summary,
                version = agreement.AgreementVersion
            }).ToArray(),
            legalSignatureApproved = AgreementLifecyclePolicy.LegalSignatureApproved,
            confirmationAction = AgreementLifecyclePolicy.ConfirmationAction,
            isProjectActivated = outcome.ProjectActivated,
            activatedAt = agreement.ActivatedAt,
            createdAt = agreement.CreatedAt,
            updatedAt = agreement.UpdatedAt,
            rowVersion = agreement.RowVersion.ToString(CultureInfo.InvariantCulture),
            etag = TenderPreconditions.StrongETag(agreement.RowVersion),
            activationEvent = outcome.ActivationEvent is null ? null : new
            {
                outcome.ActivationEvent.EventId,
                outcome.ActivationEvent.SchemaVersion,
                outcome.ActivationEvent.ProjectId,
                outcome.ActivationEvent.AgreementId,
                outcome.ActivationEvent.AgreementVersion,
                outcome.ActivationEvent.QuotationId,
                outcome.ActivationEvent.QuotationVersion,
                outcome.ActivationEvent.OccurredAt
            },
            confirmations = outcome.Confirmations
        };

        return new AgreementEtagResult(createdStatus, payload, TenderPreconditions.StrongETag(agreement.RowVersion));
    }

    private static IResult MapOutcome(AgreementOperationOutcome outcome, string traceId, int createdStatus = StatusCodes.Status200OK)
    {
        if (!outcome.Succeeded || outcome.Agreement is null || outcome.Snapshot is null)
        {
            var status = outcome.Failure switch
            {
                AgreementLifecycleFailures.Unauthenticated => 401,
                AgreementLifecycleFailures.WrongRole or InvitationFailures.FirmIneligible => 403,
                AgreementLifecycleFailures.NotFound or AgreementLifecycleFailures.NotOwner => 404,
                AgreementLifecycleFailures.StaleVersion => 412,
                AgreementLifecycleFailures.DuplicateSelection
                    or AgreementLifecycleFailures.NotSubmitted
                    or AgreementLifecycleFailures.OneSided
                    or AgreementLifecycleFailures.AlreadyActive
                    or "invalid-transition" => 409,
                _ => 400
            };
            return Problem(status, outcome.Failure ?? "unavailable", outcome.Message, traceId);
        }

        var agreement = outcome.Agreement;
        var payload = new
        {
            agreementId = agreement.Id,
            agreementNumber = agreement.ContractRefNo,
            projectId = agreement.ProjectId,
            quotationId = agreement.QuotationId,
            quotationVersion = agreement.QuotationVersion,
            organisationId = agreement.OrgId,
            ownerUserId = agreement.OwnerUserId,
            version = agreement.AgreementVersion,
            fingerprint = outcome.Snapshot.Fingerprint,
            agreedContractSumMinorUnits = agreement.AgreedContractSumMinorUnits.ToString(CultureInfo.InvariantCulture),
            retentionPct = agreement.RetentionPct,
            defectLiabilityMonths = agreement.DefectLiabilityMonths,
            status = agreement.Status,
            ownerConfirmed = agreement.OwnerSigned,
            ownerConfirmedByUserId = agreement.OwnerConfirmedByUserId,
            ownerConfirmedAt = agreement.OwnerSignedAt,
            contractorConfirmed = agreement.ContractorSigned,
            contractorConfirmedByUserId = agreement.ContractorConfirmedByUserId,
            contractorConfirmedAt = agreement.ContractorSignedAt,
            legalSignatureApproved = AgreementLifecyclePolicy.LegalSignatureApproved,
            confirmationAction = AgreementLifecyclePolicy.ConfirmationAction,
            isProjectActivated = outcome.ProjectActivated,
            activatedAt = agreement.ActivatedAt,
            rowVersion = agreement.RowVersion.ToString(CultureInfo.InvariantCulture),
            etag = TenderPreconditions.StrongETag(agreement.RowVersion),
            activationEvent = outcome.ActivationEvent is null ? null : new
            {
                outcome.ActivationEvent.EventId,
                outcome.ActivationEvent.SchemaVersion,
                outcome.ActivationEvent.ProjectId,
                outcome.ActivationEvent.AgreementId,
                outcome.ActivationEvent.AgreementVersion,
                outcome.ActivationEvent.QuotationId,
                outcome.ActivationEvent.QuotationVersion,
                outcome.ActivationEvent.OccurredAt
            },
            confirmations = outcome.Confirmations
        };

        return new AgreementEtagResult(createdStatus, payload, TenderPreconditions.StrongETag(agreement.RowVersion));
    }

    private static IResult Problem(int status, string code, string detail, string traceId) =>
        new AgreementEtagResult(status, new ApiProblem
        {
            Title = status switch { 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 409 => "Conflict", 412 => "Precondition Failed", _ => "Bad Request" },
            Status = status,
            Code = code,
            Detail = detail,
            TraceId = string.IsNullOrWhiteSpace(traceId) ? "unassigned" : traceId
        }, null, ApiProblem.MediaType);

    private static async Task<T?> ReadJsonAsync<T>(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (request.ContentLength is 0) return default;
            return await JsonSerializer.DeserializeAsync<T>(request.Body, Json, cancellationToken);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string? ParseFileAssetIdFromDocumentUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        const string prefix = "/v1/files/";
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = url[prefix.Length..];
        var slashIdx = rest.IndexOf('/');
        if (slashIdx <= 0) return null;
        var suffix = rest[(slashIdx + 1)..];
        if (!suffix.StartsWith("download-url", StringComparison.OrdinalIgnoreCase)) return null;
        var candidate = rest[..slashIdx].Trim();
        return string.IsNullOrWhiteSpace(candidate) ? null : candidate;
    }

    private sealed class AgreementEtagResult(int statusCode, object body, string? etag, string contentType = "application/json") : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            if (!string.IsNullOrWhiteSpace(etag)) httpContext.Response.Headers.ETag = etag;
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = contentType;
            await JsonSerializer.SerializeAsync(httpContext.Response.Body, body, body.GetType(), Json, httpContext.RequestAborted);
        }
    }
}

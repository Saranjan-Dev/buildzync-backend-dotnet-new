using System.Data;
using System.Globalization;
using System.Text.Json;
using BuildZync.Application.Abstractions;
using BuildZync.Application.Identity;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Projects;
using BuildZync.Domain.Modules.Tender;
using BuildZync.Domain.Modules.Tender.AgreementLifecycle;
using BuildZync.Domain.Modules.Tender.PrivateInvitation;
using BuildZync.Domain.Modules.Tender.Quotations;
using BuildZync.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace BuildZync.Infrastructure.Persistence.AgreementLifecycle;

/// <summary>
/// Optional transaction hook for tests verifying atomic rollback on activation failure.
/// </summary>
public interface IActivationTransactionHook
{
    void BeforeCommitActivation(string projectId, string agreementId);
}

public sealed class NoOpActivationTransactionHook : IActivationTransactionHook
{
    public void BeforeCommitActivation(string projectId, string agreementId)
    {
    }
}

public sealed record AgreementOperationOutcome(
    bool Succeeded,
    string? Failure,
    string Message,
    Agreement? Agreement = null,
    AgreementSnapshot? Snapshot = null,
    ActivationEventDraft? ActivationEvent = null,
    bool ProjectActivated = false,
    IReadOnlyList<AgreementSignature>? Confirmations = null);

public sealed record ActivationConsumptionResult(
    bool Accepted,
    bool AlreadyConsumed,
    string? ProjectId,
    string? AgreementId,
    int AgreementVersion,
    string? QuotationId,
    int QuotationVersion,
    string Message);

public sealed class EfAgreementLifecycleService(
    BuildZyncDbContext db,
    IActivationTransactionHook? transactionHook = null,
    IActiveProjectActivationConsumer? defaultConsumer = null,
    IActivationOutboxSignal? activationOutboxSignal = null)
{
    private readonly IActivationTransactionHook _hook = transactionHook ?? new NoOpActivationTransactionHook();

    public async Task<AgreementOperationOutcome> SelectSubmittedQuotationAsync(
        ActorContext? actor,
        string projectId,
        string tenderId,
        string quotationId,
        int expectedQuotationVersion,
        long? agreedSumMinorUnits,
        long? expectedProjectRowVersion,
        string? clientOrganisationId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (agreedSumMinorUnits is <= 0)
        {
            return Fail("invalid-money", "Agreed contract sum must be positive minor units.");
        }

        var invActor = ToInvitationActor(actor);
        var now = DateTimeOffset.UtcNow;

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("projects", projectId, cancellationToken);
        }

        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        var quotation = await db.Set<Quotation>().AsNoTracking()
            .FirstOrDefaultAsync(q => q.Id == quotationId, cancellationToken);
        var invitation = quotation is null
            ? null
            : await db.Set<TenderInvitation>().AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == quotation.TenderInvitationId, cancellationToken);
        var round = await db.Set<TenderRound>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == tenderId, cancellationToken);

        IReadOnlyList<Quotation> history = invitation is null
            ? []
            : await db.Set<Quotation>().AsNoTracking()
                .Where(q => q.TenderInvitationId == invitation.Id)
                .ToListAsync(cancellationToken);

        var existingAgreement = await db.Set<Agreement>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.ProjectId == projectId && a.Status != "Superseded" && a.Status != "Cancelled", cancellationToken);
        var existingSnapshot = existingAgreement is null ? null : ToSnapshot(existingAgreement);

        if (round is not null && string.Equals(round.Status, "Cancelled", StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-transition", "Cannot select a quotation from a cancelled tender round.");
        }

        if (invitation is not null && invitation.Status is "Cancelled" or "Declined" or "Expired")
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-transition", "Cannot select a quotation from an inactive invitation.");
        }

        // Check latest submitted quotation & firm verification before selection
        var latestSubmittedVersion = history
            .Where(q => string.Equals(q.Status, QuotationStatuses.Submitted, StringComparison.Ordinal))
            .Select(q => q.VersionNo)
            .DefaultIfEmpty(quotation?.VersionNo ?? 0)
            .Max();
        if (quotation is not null && quotation.VersionNo < latestSubmittedVersion)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.StaleVersion, "A newer quotation revision exists; select the latest submitted version.");
        }

        if (quotation is not null)
        {
            var org = await db.Organisations.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == quotation.OrgId, cancellationToken);
            if (org is null || !PrivateInvitationRules.IsEligible(org, DateOnly.FromDateTime(now.UtcDateTime)))
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return Fail(InvitationFailures.FirmIneligible, "Contractor firm verification is missing, revoked, or expired.");
            }
        }

        var selected = QuotationSelectionRules.Select(
            invActor,
            project,
            invitation,
            quotation,
            history,
            existingSnapshot,
            tenderId,
            quotationId,
            expectedQuotationVersion,
            expectedProjectRowVersion,
            clientOrganisationId,
            now);

        if (!selected.Succeeded || selected.Value is null || project is null || quotation is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(selected.Failure, selected.Message);
        }

        // Idempotent replay when selecting the identical quotation & version already recorded in Agreement
        if (existingAgreement is not null
            && string.Equals(existingAgreement.QuotationId, quotation.Id, StringComparison.Ordinal)
            && existingAgreement.QuotationVersion == quotation.VersionNo)
        {
            if (agreedSumMinorUnits is > 0 && agreedSumMinorUnits.Value != existingAgreement.AgreedContractSumMinorUnits)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return Fail(AgreementLifecycleFailures.DuplicateSelection, "Agreed contract sum conflicts with existing agreement selection.");
            }

            var sigs = await db.Set<AgreementSignature>().AsNoTracking()
                .Where(s => s.AgreementId == existingAgreement.Id)
                .OrderBy(s => s.SignedAt)
                .ToListAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return new AgreementOperationOutcome(
                true, null, "Existing agreement selection returned.", existingAgreement, existingSnapshot, null,
                string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase), sigs);
        }

        var sum = agreedSumMinorUnits is > 0 ? agreedSumMinorUnits.Value : quotation.TotalBidMinorUnits;
        var agreementId = "agr_" + Guid.NewGuid().ToString("N");
        var drafted = AgreementConfirmationRules.Draft(selected.Value, agreementId, sum);
        if (!drafted.Succeeded || drafted.Value is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(drafted.Failure, drafted.Message);
        }

        var agreement = new Agreement
        {
            Id = agreementId,
            ProjectId = project.Id,
            QuotationId = quotation.Id,
            QuotationVersion = quotation.VersionNo,
            OrgId = quotation.OrgId,
            OwnerUserId = selected.Value.SelectedByUserId,
            ContractRefNo = "CTR-" + agreementId[4..12].ToUpperInvariant(),
            AgreedContractSumMinorUnits = sum,
            RetentionPct = 5.00m,
            DefectLiabilityMonths = 12,
            OwnerSigned = false,
            ContractorSigned = false,
            ContractDocumentUrl = $"buildzync://agreements/{agreementId}/v1",
            Status = "PendingConfirmation",
            AgreementVersion = drafted.Value.Version,
            DocumentSha256 = drafted.Value.Fingerprint,
            AgreedStartDate = quotation.ProposedStartDate,
            CreatedAt = now,
            UpdatedAt = now,
            RowVersion = 1L
        };

        db.Set<Agreement>().Add(agreement);

        // Immediately close the tender round, mark the winning invitation Awarded,
        // and automatically close/cancel competing invitations & draft quotations for other contractors.
        var trackedRound = await db.Set<TenderRound>()
            .FirstOrDefaultAsync(r => r.Id == tenderId, cancellationToken);
        if (trackedRound is not null && !string.Equals(trackedRound.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            trackedRound.Status = "Awarded";
        }

        var closedRivalsCount = 0;
        if (invitation is not null)
        {
            var winningInv = await db.Set<TenderInvitation>()
                .FirstOrDefaultAsync(i => i.Id == invitation.Id, cancellationToken);
            if (winningInv is not null)
            {
                winningInv.Status = InvitationStatuses.Awarded;
                winningInv.SubmittedQuotationId = quotation.Id;
                winningInv.UpdatedAt = now;
            }

            var rivalInvitations = await db.Set<TenderInvitation>()
                .Where(i => i.TenderRoundId == invitation.TenderRoundId
                         && i.Id != invitation.Id
                         && (i.Status == InvitationStatuses.Invited || i.Status == "Accepted" || i.Status == "QuoteSubmitted"))
                .ToListAsync(cancellationToken);

            if (rivalInvitations.Count > 0)
            {
                closedRivalsCount = rivalInvitations.Count;
                var rivalInvIds = rivalInvitations.Select(r => r.Id).ToArray();
                var rivalOrgIds = rivalInvitations.Select(r => r.OrgId).Distinct(StringComparer.Ordinal).ToArray();
                var rivalPmMap = rivalOrgIds.Length == 0
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : await db.Organisations.AsNoTracking()
                        .Where(o => rivalOrgIds.Contains(o.Id) && o.OwnerPmUserId != null)
                        .ToDictionaryAsync(o => o.Id, o => o.OwnerPmUserId!, cancellationToken);

                foreach (var rival in rivalInvitations)
                {
                    rival.Status = InvitationStatuses.NotSelected;
                    rival.UpdatedAt = now;
                    if (rivalPmMap.TryGetValue(rival.OrgId, out var rivalPmId))
                    {
                        await EnqueueNotificationIfActiveUserAsync(
                            rivalPmId,
                            "TenderClosed",
                            $"Tender Closed — {project.Title}",
                            "The Project Owner selected another contractor and moved to the Agreement stage. Your invitation and any pending draft are now closed.",
                            $"/tenders/{rival.Id}",
                            project.Id,
                            nameof(TenderInvitation),
                            rival.Id,
                            now,
                            cancellationToken);
                    }
                }

                var rivalDrafts = await db.Set<Quotation>()
                    .Where(q => rivalInvIds.Contains(q.TenderInvitationId) && q.Status == QuotationStatuses.Draft)
                    .ToListAsync(cancellationToken);
                foreach (var draft in rivalDrafts)
                {
                    draft.Status = "Cancelled";
                    draft.UpdatedAt = now;
                    draft.RowVersion += 1;
                }
            }
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Agreement),
            EntityId = agreement.Id,
            ActionType = "QuotationSelected",
            ActorUserId = actor!.UserId,
            ActorRole = actor.Role.ToString(),
            ProjectId = project.Id,
            Summary = $"Selected submitted quotation {quotation.Id} v{quotation.VersionNo}; closed {closedRivalsCount} rival invitation(s). Project remains non-active until confirmation.",
            OccurredAt = now,
            RequestId = requestId
        });

        var winningPmId = await ResolveOrgPmUserIdAsync(agreement.OrgId, cancellationToken);
        await EnqueueNotificationIfActiveUserAsync(
            winningPmId,
            "AgreementReady",
            $"Quotation Selected — {project.Title}",
            $"Your quotation (v{quotation.VersionNo}) was selected. Upload the formal Agreement PDF for {agreement.ContractRefNo} so the Owner can review and accept.",
            $"/tenders/{invitation?.Id ?? agreement.ProjectId}",
            project.Id,
            nameof(Agreement),
            agreement.Id,
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return new AgreementOperationOutcome(
            true, null, "Quotation selected and agreement draft created.", agreement, drafted.Value, null, false, []);
    }

    public async Task<AgreementOperationOutcome> ReadAgreementAsync(
        ActorContext? actor,
        string agreementId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        var agreement = await db.Set<Agreement>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null)
        {
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        var authorized = await IsPartyAuthorizedAsync(actor, agreement, cancellationToken);
        if (!authorized)
        {
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        var confirmations = await db.Set<AgreementSignature>().AsNoTracking()
            .Where(s => s.AgreementId == agreement.Id)
            .OrderBy(s => s.SignedAt)
            .ToListAsync(cancellationToken);

        return new AgreementOperationOutcome(
            true,
            null,
            "Agreement loaded.",
            agreement,
            ToSnapshot(agreement),
            null,
            string.Equals(project?.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase),
            confirmations);
    }

    public async Task<AgreementOperationOutcome> ReviseAgreementAsync(
        ActorContext? actor,
        string agreementId,
        long agreedSumMinorUnits,
        long? expectedRowVersion,
        string requestId,
        CancellationToken cancellationToken = default,
        string? amendmentReason = null)
    {
        var invActor = ToInvitationActor(actor);
        if (!invActor.IsAuthenticated)
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        if (agreedSumMinorUnits <= 0)
        {
            return Fail("invalid-money", "Agreed contract sum must be positive minor units.");
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("agreements", agreementId, cancellationToken);
        }

        var agreement = await db.Set<Agreement>().FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        if (project is not null && string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.AlreadyActive, "Cannot revise an already active agreement.");
        }

        var invitation = await db.Set<TenderInvitation>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.ProjectId == agreement.ProjectId && i.OrgId == agreement.OrgId, cancellationToken);

        var selection = new SelectedQuotation(
            agreement.ProjectId,
            invitation?.TenderRoundId ?? string.Empty,
            invitation?.Id ?? string.Empty,
            agreement.QuotationId,
            agreement.QuotationVersion,
            agreement.OrgId,
            agreement.OwnerUserId,
            agreement.CreatedAt);

        var revised = AgreementConfirmationRules.Revise(
            invActor, ToSnapshot(agreement), selection, agreedSumMinorUnits, expectedRowVersion);
        if (!revised.Succeeded || revised.Value is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(revised.Failure, revised.Message);
        }

        agreement.AgreedContractSumMinorUnits = agreedSumMinorUnits;
        agreement.AgreementVersion = revised.Value.Version;
        agreement.DocumentSha256 = revised.Value.Fingerprint;
        if (string.IsNullOrWhiteSpace(agreement.ContractDocumentUrl)
            || agreement.ContractDocumentUrl.StartsWith("buildzync://", StringComparison.OrdinalIgnoreCase))
        {
            agreement.ContractDocumentUrl = $"buildzync://agreements/{agreement.Id}/v{revised.Value.Version}";
        }
        agreement.OwnerSigned = false;
        agreement.OwnerSignedAt = null;
        agreement.OwnerConfirmedByUserId = null;
        agreement.ContractorSigned = false;
        agreement.ContractorSignedAt = null;
        agreement.ContractorConfirmedByUserId = null;
        agreement.Status = "PendingConfirmation";
        agreement.UpdatedAt = now;
        agreement.RowVersion = revised.Value.RowVersion;

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Agreement),
            EntityId = agreement.Id,
            ActionType = "AgreementRevised",
            ActorUserId = actor!.UserId,
            ActorRole = actor.Role.ToString(),
            ProjectId = agreement.ProjectId,
            Summary = $"Revised agreement to v{agreement.AgreementVersion}; prior party confirmations invalidated.",
            Rationale = string.IsNullOrWhiteSpace(amendmentReason) ? null : amendmentReason.Trim(),
            OccurredAt = now,
            RequestId = requestId
        });

        var contractorPmId = await ResolveOrgPmUserIdAsync(agreement.OrgId, cancellationToken);
        await EnqueueNotificationIfActiveUserAsync(
            contractorPmId,
            "AgreementRevised",
            $"Agreement Revised to v{agreement.AgreementVersion} — {project?.Title ?? agreement.ContractRefNo}",
            $"The Project Owner revised {agreement.ContractRefNo} to v{agreement.AgreementVersion}. Review and confirm the updated terms.",
            $"/tenders/{invitation?.Id ?? agreement.ProjectId}",
            agreement.ProjectId,
            nameof(Agreement),
            agreement.Id,
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return new AgreementOperationOutcome(true, null, revised.Message, agreement, revised.Value, null, false, []);
    }

    public async Task<AgreementOperationOutcome> ReturnAgreementAsync(
        ActorContext? actor,
        string agreementId,
        int expectedVersion,
        long? expectedRowVersion,
        string reason,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        if (actor.Role != ActorRole.ContractorPm)
        {
            return Fail(AgreementLifecycleFailures.WrongRole, "Only Contractor PM can return an agreement for amendment.");
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
        {
            return Fail("invalid-metadata", "Amendment reason must be at least 5 characters.");
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("agreements", agreementId, cancellationToken);
        }

        var agreement = await db.Set<Agreement>().FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null || !await IsPartyAuthorizedAsync(actor, agreement, cancellationToken))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        if (agreement.AgreementVersion != expectedVersion
            || (expectedRowVersion is not null && agreement.RowVersion != expectedRowVersion.Value))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.StaleVersion, "Agreement version changed before return.");
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        if (project is not null && string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.AlreadyActive, "Cannot return an active project agreement.");
        }

        agreement.Status = "ReturnedForAmendment";
        agreement.OwnerSigned = false;
        agreement.OwnerSignedAt = null;
        agreement.OwnerConfirmedByUserId = null;
        agreement.ContractorSigned = false;
        agreement.ContractorSignedAt = null;
        agreement.ContractorConfirmedByUserId = null;
        agreement.UpdatedAt = now;
        agreement.RowVersion += 1;

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Agreement),
            EntityId = agreement.Id,
            ActionType = "AgreementReturnedForAmendment",
            ActorUserId = actor.UserId,
            ActorRole = actor.Role.ToString(),
            ActorOrgId = agreement.OrgId,
            ProjectId = agreement.ProjectId,
            Summary = $"Contractor returned agreement v{agreement.AgreementVersion} for amendment.",
            Rationale = reason.Trim(),
            OccurredAt = now,
            RequestId = requestId
        });

        await EnqueueNotificationIfActiveUserAsync(
            agreement.OwnerUserId,
            "AgreementAmendment",
            $"Amendment Requested — {project?.Title ?? agreement.ContractRefNo}",
            $"Contractor returned agreement {agreement.ContractRefNo} (v{agreement.AgreementVersion}) for amendment: {reason.Trim()}",
            $"/project/{agreement.ProjectId}/agreement/review",
            agreement.ProjectId,
            nameof(Agreement),
            agreement.Id,
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return new AgreementOperationOutcome(true, null, "Agreement returned for amendment.", agreement, ToSnapshot(agreement), null, false, []);
    }

    public async Task<AgreementOperationOutcome> AttachAgreementDocumentAsync(
        ActorContext? actor,
        string agreementId,
        string fileAssetId,
        string? fileName,
        long? expectedRowVersion,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        if (actor.Role != ActorRole.ContractorPm)
        {
            return Fail(AgreementLifecycleFailures.WrongRole, "Only Contractor PM can upload the agreement PDF.");
        }

        if (string.IsNullOrWhiteSpace(fileAssetId))
        {
            return Fail("invalid-metadata", "fileAssetId is required.");
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("agreements", agreementId, cancellationToken);
        }

        var agreement = await db.Set<Agreement>().FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null || !await IsPartyAuthorizedAsync(actor, agreement, cancellationToken))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        if (expectedRowVersion is not null && agreement.RowVersion != expectedRowVersion.Value)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.StaleVersion, "The agreement changed before the PDF upload was attached.");
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        if (agreement.ActivatedAt is not null
            || string.Equals(agreement.Status, "ActiveConfirmed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(agreement.Status, "Activated", StringComparison.OrdinalIgnoreCase)
            || (project is not null && string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase)))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.AlreadyActive, "Cannot replace the agreement PDF after the project is already active.");
        }

        if (string.Equals(agreement.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(agreement.Status, "Superseded", StringComparison.OrdinalIgnoreCase))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-transition", "Cannot attach a document to a cancelled or superseded agreement.");
        }

        var asset = await db.Set<FileAsset>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == fileAssetId.Trim(), cancellationToken);
        if (asset is null || asset.StorageState is not ("Active" or "Stored"))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-metadata", "Uploaded agreement PDF asset was not found or has not been finalized.");
        }

        if (!string.Equals(asset.MimeType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-metadata", "Agreement document must be a valid PDF file (application/pdf).");
        }

        var sameOrg = !string.IsNullOrWhiteSpace(asset.OrgId) && string.Equals(asset.OrgId, agreement.OrgId, StringComparison.Ordinal);
        var sameUploader = string.Equals(asset.UploadedByUserId, actor.UserId, StringComparison.Ordinal);
        var sameProject = string.IsNullOrWhiteSpace(asset.ProjectId) || string.Equals(asset.ProjectId, agreement.ProjectId, StringComparison.Ordinal);
        if ((!sameOrg && !sameUploader) || !sameProject)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Uploaded file asset does not match this agreement.");
        }

        var hadOwnerConfirmation = agreement.OwnerSigned;
        if (hadOwnerConfirmation)
        {
            agreement.AgreementVersion += 1;
            agreement.OwnerSigned = false;
            agreement.OwnerSignedAt = null;
            agreement.OwnerConfirmedByUserId = null;
        }

        agreement.ContractDocumentUrl = $"/v1/files/{asset.Id}/download-url";
        if (!string.IsNullOrWhiteSpace(asset.Sha256))
        {
            agreement.DocumentSha256 = asset.Sha256.Trim();
        }
        agreement.ContractorSigned = true;
        agreement.ContractorSignedAt = now;
        agreement.ContractorConfirmedByUserId = actor.UserId;
        agreement.Status = "ContractorConfirmed";
        agreement.UpdatedAt = now;
        agreement.RowVersion += 1;

        var existingSig = await db.Set<AgreementSignature>().AsNoTracking()
            .AnyAsync(
                s => s.AgreementId == agreement.Id
                    && s.AgreementVersion == agreement.AgreementVersion
                    && s.SignerUserId == actor.UserId,
                cancellationToken);
        if (!existingSig)
        {
            db.Set<AgreementSignature>().Add(new AgreementSignature
            {
                Id = "sig_" + Guid.NewGuid().ToString("N"),
                AgreementId = agreement.Id,
                SignerUserId = actor.UserId,
                SignerRole = actor.Role.ToString(),
                Action = AgreementLifecyclePolicy.ConfirmationAction,
                AgreementVersion = agreement.AgreementVersion,
                DocumentSha256 = agreement.DocumentSha256 ?? asset.Sha256,
                SignedAt = now
            });
        }

        var resolvedFileName = !string.IsNullOrWhiteSpace(fileName)
            ? Path.GetFileName(fileName.Trim())
            : (asset.ObjectKey.Split('/').LastOrDefault() ?? $"Agreement-{agreement.ContractRefNo}.pdf");

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Agreement),
            EntityId = agreement.Id,
            ActionType = "AgreementDocumentUploaded",
            ActorUserId = actor.UserId,
            ActorRole = actor.Role.ToString(),
            ActorOrgId = agreement.OrgId,
            ProjectId = agreement.ProjectId,
            Summary = $"Contractor uploaded agreement PDF {resolvedFileName} ({asset.SizeBytes} bytes) for v{agreement.AgreementVersion}.",
            Rationale = resolvedFileName,
            OccurredAt = now,
            RequestId = requestId
        });

        var org = await db.Organisations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == agreement.OrgId, cancellationToken);
        await EnqueueNotificationIfActiveUserAsync(
            agreement.OwnerUserId,
            "AgreementDocumentUploaded",
            $"Agreement PDF Ready — {project?.Title ?? agreement.ContractRefNo}",
            $"{org?.TradingName ?? "Contractor"} uploaded {resolvedFileName}. Download and review it, then accept to proceed.",
            $"/project/{agreement.ProjectId}/agreement/review",
            agreement.ProjectId,
            nameof(Agreement),
            agreement.Id,
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        var signatures = await db.Set<AgreementSignature>().AsNoTracking()
            .Where(s => s.AgreementId == agreement.Id)
            .OrderBy(s => s.SignedAt)
            .ToListAsync(cancellationToken);

        return new AgreementOperationOutcome(true, null, "Agreement PDF attached and sent to Project Owner.", agreement, ToSnapshot(agreement), null, false, signatures);
    }

    public async Task<AgreementOperationOutcome> ReadAgreementByProjectAsync(
        ActorContext? actor,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        var agreementId = await db.Set<Agreement>().AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.Status != "Cancelled" && a.Status != "Superseded")
            .OrderByDescending(a => a.AgreementVersion)
            .ThenByDescending(a => a.CreatedAt)
            .Select(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);

        agreementId ??= await db.Set<Agreement>().AsNoTracking()
            .Where(a => a.ProjectId == projectId)
            .OrderByDescending(a => a.AgreementVersion)
            .ThenByDescending(a => a.CreatedAt)
            .Select(a => a.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(agreementId)
            ? Fail(AgreementLifecycleFailures.NotFound, "Agreement not found for project.")
            : await ReadAgreementAsync(actor, agreementId, cancellationToken);
    }

    public async Task<AgreementOperationOutcome> AwardQuoteForProjectAsync(
        ActorContext? actor,
        string projectId,
        string quotationId,
        int expectedQuotationVersion,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        var quote = await db.Set<Quotation>().AsNoTracking()
            .FirstOrDefaultAsync(q => q.Id == quotationId && q.ProjectId == projectId, cancellationToken);
        if (quote is null)
        {
            return Fail(AgreementLifecycleFailures.NotFound, "Submitted quotation not found.");
        }

        var tenderRoundId = await db.Set<TenderInvitation>().AsNoTracking()
            .Where(i => i.Id == quote.TenderInvitationId)
            .Select(i => i.TenderRoundId)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(tenderRoundId))
        {
            return Fail(AgreementLifecycleFailures.NotFound, "Tender round not found for quotation.");
        }

        return await SelectSubmittedQuotationAsync(
            actor,
            projectId,
            tenderRoundId,
            quotationId,
            expectedQuotationVersion >= 1 ? expectedQuotationVersion : quote.VersionNo,
            quote.TotalBidMinorUnits,
            expectedProjectRowVersion: null,
            clientOrganisationId: null,
            requestId,
            cancellationToken);
    }

    public async Task<AgreementOperationOutcome> RequestOwnerAmendmentAsync(
        ActorContext? actor,
        string agreementId,
        string reason,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        if (actor.Role != ActorRole.Owner)
        {
            return Fail(AgreementLifecycleFailures.WrongRole, "Only the Project Owner can request an Owner amendment.");
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
        {
            return Fail("invalid-metadata", "Amendment reason must be at least 5 characters.");
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("agreements", agreementId, cancellationToken);
        }

        var agreement = await db.Set<Agreement>().FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null || !string.Equals(agreement.OwnerUserId, actor.UserId, StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        if (project is not null && string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.AlreadyActive, "Cannot request amendment on an active project agreement.");
        }

        agreement.Status = "ReturnedForAmendment";
        agreement.OwnerSigned = false;
        agreement.OwnerSignedAt = null;
        agreement.OwnerConfirmedByUserId = null;
        agreement.ContractorSigned = false;
        agreement.ContractorSignedAt = null;
        agreement.ContractorConfirmedByUserId = null;
        agreement.UpdatedAt = now;
        agreement.RowVersion += 1;

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Agreement),
            EntityId = agreement.Id,
            ActionType = "AgreementOwnerAmendmentRequested",
            ActorUserId = actor.UserId,
            ActorRole = actor.Role.ToString(),
            ActorOrgId = agreement.OrgId,
            ProjectId = agreement.ProjectId,
            Summary = $"Owner requested amendment for agreement v{agreement.AgreementVersion}.",
            Rationale = reason.Trim(),
            OccurredAt = now,
            RequestId = requestId
        });

        var contractorPmId = await ResolveOrgPmUserIdAsync(agreement.OrgId, cancellationToken);
        await EnqueueNotificationIfActiveUserAsync(
            contractorPmId,
            "AgreementAmendment",
            $"Owner Requested Amendment — {project?.Title ?? agreement.ContractRefNo}",
            $"Owner requested an amendment on agreement {agreement.ContractRefNo} (v{agreement.AgreementVersion}): {reason.Trim()}",
            $"/tenders/{agreement.ProjectId}",
            agreement.ProjectId,
            nameof(Agreement),
            agreement.Id,
            now,
            cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return new AgreementOperationOutcome(true, null, "Agreement returned for amendment.", agreement, ToSnapshot(agreement), null, false, []);
    }

    public async Task<AgreementOperationOutcome> ConfirmAgreementAsync(
        ActorContext? actor,
        string agreementId,
        int expectedVersion,
        string? expectedFingerprint,
        long? expectedRowVersion,
        string? clientOrganisationId,
        string? ipHash,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        var invActor = ToInvitationActor(actor);
        var now = DateTimeOffset.UtcNow;

        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("agreements", agreementId, cancellationToken);
        }

        var agreement = await db.Set<Agreement>().FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        if (db.Database.IsRelational())
        {
            await LockRowAsync("projects", agreement.ProjectId, cancellationToken);
        }

        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        if (project is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Project not found.");
        }

        var memberships = actor is null
            ? []
            : await db.Set<OrganisationMembership>().AsNoTracking()
                .Where(m => m.UserId == actor.UserId)
                .ToListAsync(cancellationToken);

        var currentSnapshot = ToSnapshot(agreement);
        if (string.Equals(agreement.Status, "Cancelled", StringComparison.Ordinal)
            || string.Equals(agreement.Status, "Superseded", StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-transition", "This agreement is cancelled or superseded and cannot be confirmed.");
        }

        if (string.Equals(agreement.Status, "ReturnedForAmendment", StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail("invalid-transition", "Agreement was returned for amendment and must be revised before confirmation.");
        }

        var org = await db.Organisations.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == agreement.OrgId, cancellationToken);
        if (org is null || !PrivateInvitationRules.IsEligible(org, DateOnly.FromDateTime(now.UtcDateTime)))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(InvitationFailures.FirmIneligible, "Contractor firm verification is missing, revoked, or expired.");
        }

        var fingerprintToVerify = expectedFingerprint?.Trim();

        var confirmOutcome = AgreementConfirmationRules.Confirm(
            invActor,
            currentSnapshot,
            expectedVersion,
            fingerprintToVerify,
            expectedRowVersion,
            memberships,
            clientOrganisationId,
            now);

        if (!confirmOutcome.Succeeded || confirmOutcome.Value is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(confirmOutcome.Failure, confirmOutcome.Message);
        }

        var nextSnapshot = confirmOutcome.Value;
        var changed = nextSnapshot.RowVersion != currentSnapshot.RowVersion;

        if (changed)
        {
            agreement.OwnerSigned = nextSnapshot.OwnerConfirmed;
            agreement.OwnerConfirmedByUserId = nextSnapshot.OwnerConfirmedByUserId;
            agreement.OwnerSignedAt = nextSnapshot.OwnerConfirmedAt;
            agreement.ContractorSigned = nextSnapshot.ContractorConfirmed;
            agreement.ContractorConfirmedByUserId = nextSnapshot.ContractorConfirmedByUserId;
            agreement.ContractorSignedAt = nextSnapshot.ContractorConfirmedAt;
            agreement.RowVersion = nextSnapshot.RowVersion;
            agreement.UpdatedAt = now;
            agreement.Status = nextSnapshot.BothConfirmedSameVersion
                ? "ActiveConfirmed"
                : nextSnapshot.OwnerConfirmed ? "OwnerConfirmed" : "ContractorConfirmed";

            db.Set<AgreementSignature>().Add(new AgreementSignature
            {
                Id = "sig_" + Guid.NewGuid().ToString("N"),
                AgreementId = agreement.Id,
                SignerUserId = actor!.UserId,
                SignerRole = actor.Role.ToString(),
                Action = AgreementLifecyclePolicy.ConfirmationAction,
                AgreementVersion = agreement.AgreementVersion,
                DocumentSha256 = currentSnapshot.Fingerprint,
                SignedAt = now,
                IpHash = ipHash
            });

            db.Set<AuditLogEvent>().Add(new AuditLogEvent
            {
                Id = "aud_" + Guid.NewGuid().ToString("N"),
                EntityType = nameof(Agreement),
                EntityId = agreement.Id,
                ActionType = "AgreementPartyConfirmed",
                ActorUserId = actor.UserId,
                ActorRole = actor.Role.ToString(),
                ActorOrgId = actor.Role == ActorRole.ContractorPm ? agreement.OrgId : null,
                ProjectId = agreement.ProjectId,
                Summary = $"Recorded {AgreementLifecyclePolicy.ConfirmationAction} for agreement v{agreement.AgreementVersion}.",
                OccurredAt = now,
                RequestId = requestId
            });
        }

        ActivationEventDraft? activationEvent = null;
        var activatedNow = false;
        if (nextSnapshot.BothConfirmedSameVersion
            && !string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase))
        {
            var quotation = await db.Set<Quotation>().AsNoTracking()
                .FirstOrDefaultAsync(q => q.Id == agreement.QuotationId, cancellationToken);
            var activation = ProjectActivationRules.Evaluate(project, nextSnapshot, quotation, now);
            if (!activation.Succeeded || activation.Value is null)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return Fail(activation.Failure, activation.Message);
            }

            activationEvent = activation.Value;
            var previousStatus = project.Status;
            project.Status = AgreementLifecyclePolicy.ActiveStatusLabel;
            project.CurrentPhase = AgreementLifecyclePolicy.ActiveStatusLabel;
            project.AwardedContractorOrgId = agreement.OrgId;
            project.ApprovedContractMinorUnits = agreement.AgreedContractSumMinorUnits;
            if (quotation is not null)
            {
                project.StartDate ??= agreement.AgreedStartDate ?? quotation.ProposedStartDate;
                project.ExpectedCompletionDate ??= quotation.EstimatedCompletionDate;
            }
            project.UpdatedAt = now;
            project.RowVersion += 1;

            agreement.ActivatedAt = now;

            // Transition winning invitation & tender round to Awarded, and close rival open invitations
            if (quotation is not null)
            {
                var winningInvitation = await db.Set<TenderInvitation>()
                    .FirstOrDefaultAsync(i => i.Id == quotation.TenderInvitationId, cancellationToken);
                if (winningInvitation is not null)
                {
                    winningInvitation.Status = InvitationStatuses.Awarded;
                    winningInvitation.SubmittedQuotationId = quotation.Id;
                    winningInvitation.UpdatedAt = now;

                    var tenderRound = await db.Set<TenderRound>()
                        .FirstOrDefaultAsync(r => r.Id == winningInvitation.TenderRoundId, cancellationToken);
                    if (tenderRound is not null && !string.Equals(tenderRound.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        tenderRound.Status = "Awarded";
                    }

                    var rivalInvitations = await db.Set<TenderInvitation>()
                        .Where(i => i.TenderRoundId == winningInvitation.TenderRoundId
                                 && i.Id != winningInvitation.Id
                                 && (i.Status == "Invited" || i.Status == "Accepted" || i.Status == "QuoteSubmitted"))
                        .ToListAsync(cancellationToken);
                    var rivalOrgIds = rivalInvitations.Select(r => r.OrgId).Distinct(StringComparer.Ordinal).ToArray();
                    var rivalPmMap = rivalOrgIds.Length == 0
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : await db.Organisations.AsNoTracking()
                            .Where(o => rivalOrgIds.Contains(o.Id) && o.OwnerPmUserId != null)
                            .ToDictionaryAsync(o => o.Id, o => o.OwnerPmUserId!, cancellationToken);
                    foreach (var rival in rivalInvitations)
                    {
                        rival.Status = InvitationStatuses.NotSelected;
                        rival.UpdatedAt = now;
                        if (rivalPmMap.TryGetValue(rival.OrgId, out var rivalPmId))
                        {
                            await EnqueueNotificationIfActiveUserAsync(
                                rivalPmId,
                                "TenderClosed",
                                $"Tender Awarded — {project.Title}",
                                "The Project Owner finalized the contract with another contractor for this tender.",
                                $"/tenders/{rival.Id}",
                                project.Id,
                                nameof(TenderInvitation),
                                rival.Id,
                                now,
                                cancellationToken);
                        }
                    }
                }
            }

            db.Set<ProjectStatusHistory>().Add(new ProjectStatusHistory
            {
                Id = "psh_" + Guid.NewGuid().ToString("N"),
                ProjectId = project.Id,
                PreviousStatus = previousStatus,
                NewStatus = AgreementLifecyclePolicy.ActiveStatusLabel,
                ChangedByUserId = actor!.UserId,
                ReasonOrNotes = $"Mutual same-version agreement v{agreement.AgreementVersion} confirmation.",
                CreatedAt = now
            });

            await EnsureProjectMembershipAsync(project.Id, agreement.OwnerUserId, null, AccountCategories.ProjectOwner, now, cancellationToken);
            var contractorMemberIds = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(agreement.ContractorConfirmedByUserId))
            {
                contractorMemberIds.Add(agreement.ContractorConfirmedByUserId);
            }
            var orgPmUserId = await db.Organisations.AsNoTracking()
                .Where(o => o.Id == agreement.OrgId)
                .Select(o => o.OwnerPmUserId)
                .FirstOrDefaultAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(orgPmUserId))
            {
                contractorMemberIds.Add(orgPmUserId);
            }
            foreach (var pmUserId in contractorMemberIds)
            {
                await EnsureProjectMembershipAsync(project.Id, pmUserId, agreement.OrgId, AccountCategories.ContractorPm, now, cancellationToken);
            }

            await ActiveProjectBaselineInitializer.EnsureInitializedAsync(
                db,
                project,
                agreement,
                quotation,
                now,
                cancellationToken);

            // Write strictly allowed ConsumerFields in outbox payload (no private BOQ lines, legal names, phones, emails)
            var payloadJson = JsonSerializer.Serialize(new
            {
                eventId = activationEvent.EventId,
                schemaVersion = activationEvent.SchemaVersion,
                projectId = activationEvent.ProjectId,
                agreementId = activationEvent.AgreementId,
                agreementVersion = activationEvent.AgreementVersion,
                quotationId = activationEvent.QuotationId,
                quotationVersion = activationEvent.QuotationVersion,
                occurredAt = activationEvent.OccurredAt
            });

            db.Set<ProjectActivationOutboxEvent>().Add(new ProjectActivationOutboxEvent
            {
                Id = "out_" + Guid.NewGuid().ToString("N"),
                EventId = activationEvent.EventId,
                SchemaVersion = activationEvent.SchemaVersion,
                ProjectId = activationEvent.ProjectId,
                AgreementId = activationEvent.AgreementId,
                AgreementVersion = activationEvent.AgreementVersion,
                QuotationId = activationEvent.QuotationId,
                QuotationVersion = activationEvent.QuotationVersion,
                PayloadJson = payloadJson,
                OccurredAt = activationEvent.OccurredAt,
                DeliveryAttempts = 0
            });

            db.Set<AuditLogEvent>().Add(new AuditLogEvent
            {
                Id = "aud_" + Guid.NewGuid().ToString("N"),
                EntityType = nameof(Project),
                EntityId = project.Id,
                ActionType = "ProjectActivated",
                ActorUserId = actor.UserId,
                ActorRole = actor.Role.ToString(),
                ActorOrgId = agreement.OrgId,
                ProjectId = project.Id,
                Summary = $"Project transitioned to Active from agreement {agreement.Id} v{agreement.AgreementVersion}.",
                OccurredAt = now,
                RequestId = requestId
            });

            activatedNow = true;
        }
        else if (changed && !nextSnapshot.BothConfirmedSameVersion)
        {
            if (actor!.Role == ActorRole.Owner)
            {
                var contractorPmId = await ResolveOrgPmUserIdAsync(agreement.OrgId, cancellationToken);
                var invId = await db.Set<TenderInvitation>().AsNoTracking()
                    .Where(i => i.ProjectId == agreement.ProjectId && i.OrgId == agreement.OrgId)
                    .Select(i => i.Id)
                    .FirstOrDefaultAsync(cancellationToken);
                await EnqueueNotificationIfActiveUserAsync(
                    contractorPmId,
                    "AgreementSignatureNeeded",
                    $"Owner Confirmed Agreement — {project.Title}",
                    $"Owner confirmed {agreement.ContractRefNo} (v{agreement.AgreementVersion}). Confirm your side to activate the project.",
                    $"/tenders/{invId ?? agreement.ProjectId}",
                    project.Id,
                    nameof(Agreement),
                    agreement.Id,
                    now,
                    cancellationToken);
            }
            else if (actor.Role == ActorRole.ContractorPm)
            {
                await EnqueueNotificationIfActiveUserAsync(
                    agreement.OwnerUserId,
                    "AgreementSignatureNeeded",
                    $"Contractor Confirmed Agreement — {project.Title}",
                    $"Contractor confirmed {agreement.ContractRefNo} (v{agreement.AgreementVersion}). Confirm as Owner to activate the project.",
                    $"/project/{agreement.ProjectId}/agreement/review",
                    project.Id,
                    nameof(Agreement),
                    agreement.Id,
                    now,
                    cancellationToken);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (activatedNow)
        {
            _hook.BeforeCommitActivation(project.Id, agreement.Id);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        if (activatedNow)
        {
            activationOutboxSignal?.SignalActivationQueued();
        }

        var signatures = await db.Set<AgreementSignature>().AsNoTracking()
            .Where(s => s.AgreementId == agreement.Id)
            .OrderBy(s => s.SignedAt)
            .ToListAsync(cancellationToken);

        return new AgreementOperationOutcome(
            true,
            null,
            confirmOutcome.Message,
            agreement,
            nextSnapshot,
            activationEvent,
            string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase),
            signatures);
    }

    public Task<ActivationConsumptionResult> TryConsumeActivationEventAsync(
        string eventId,
        CancellationToken cancellationToken = default) =>
        ConsumeActivationEventAsync(eventId, defaultConsumer, cancellationToken);

    /// <summary>
    /// Validates outbox payload contract, project ACTIVE state, invokes optional downstream Dev2 consumer
    /// atomically once per eventId, and rejects/deduplicates replays idempotently (M3-08).
    /// </summary>
    public async Task<ActivationConsumptionResult> ConsumeActivationEventAsync(
        string eventId,
        IActiveProjectActivationConsumer? consumer,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            return new ActivationConsumptionResult(false, false, null, null, 0, null, 0, "EventId is required.");
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsNpgsql())
        {
            await LockOutboxByEventIdAsync(eventId, cancellationToken);
        }

        var outbox = await db.Set<ProjectActivationOutboxEvent>()
            .FirstOrDefaultAsync(e => e.EventId == eventId, cancellationToken);
        if (outbox is null)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return new ActivationConsumptionResult(false, false, null, null, 0, null, 0, "Activation event not found.");
        }

        if (!ProjectActivationEventContractV1.TryDeserialize(outbox.PayloadJson, out var contract, out var payloadError)
            || contract is null
            || !string.Equals(contract.EventId, outbox.EventId, StringComparison.Ordinal)
            || !string.Equals(contract.ProjectId, outbox.ProjectId, StringComparison.Ordinal)
            || !string.Equals(contract.AgreementId, outbox.AgreementId, StringComparison.Ordinal)
            || contract.AgreementVersion != outbox.AgreementVersion
            || !string.Equals(contract.QuotationId, outbox.QuotationId, StringComparison.Ordinal)
            || contract.QuotationVersion != outbox.QuotationVersion)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return new ActivationConsumptionResult(false, false, outbox.ProjectId, outbox.AgreementId, outbox.AgreementVersion, outbox.QuotationId, outbox.QuotationVersion, payloadError ?? "Outbox payload contract mismatch.");
        }

        var project = await db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == outbox.ProjectId, cancellationToken);
        // Accept both Dev1 domain canonical ("Active") and Dev2 seeded uppercase ("ACTIVE") active states.
        if (project is null || !string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return new ActivationConsumptionResult(false, false, outbox.ProjectId, outbox.AgreementId, outbox.AgreementVersion, outbox.QuotationId, outbox.QuotationVersion, "Project is not in Active status.");
        }

        var already = outbox.PublishedAt is not null;
        if (!already && consumer is not null)
        {
            var decision = await consumer.HandleProjectActivatedAsync(contract, cancellationToken);
            if (!decision.Accepted)
            {
                if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
                return new ActivationConsumptionResult(false, false, outbox.ProjectId, outbox.AgreementId, outbox.AgreementVersion, outbox.QuotationId, outbox.QuotationVersion, decision.ErrorReason ?? "Consumer rejected activation event.");
            }
        }

        outbox.DeliveryAttempts += 1;
        outbox.PublishedAt ??= now;

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return new ActivationConsumptionResult(
            true,
            already,
            outbox.ProjectId,
            outbox.AgreementId,
            outbox.AgreementVersion,
            outbox.QuotationId,
            outbox.QuotationVersion,
            already ? "Duplicate delivery ignored idempotently." : "Activation event consumed.");
    }

    /// <summary>
    /// Records a failed dispatcher sweep outside the rolled-back consumer transaction so
    /// poison outbox events halt cleanly at <see cref="ProjectActivationOutboxDispatcher.MaxDeliveryAttempts"/>.
    /// </summary>
    public async Task RecordDispatcherFailureAsync(string eventId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            return;
        }

        db.ChangeTracker.Clear();
        var outbox = await db.Set<ProjectActivationOutboxEvent>()
            .FirstOrDefaultAsync(e => e.EventId == eventId, cancellationToken);
        if (outbox is null
            || outbox.PublishedAt is not null
            || outbox.DeliveryAttempts >= ProjectActivationOutboxDispatcher.MaxDeliveryAttempts)
        {
            return;
        }

        outbox.DeliveryAttempts += 1;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<AgreementOperationOutcome> DeclineOrCancelAgreementAsync(
        ActorContext? actor,
        string agreementId,
        string reason,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (actor is null || string.IsNullOrWhiteSpace(actor.UserId))
        {
            return Fail(AgreementLifecycleFailures.Unauthenticated, "Authentication is required.");
        }

        if (actor.Role is not (ActorRole.Owner or ActorRole.ContractorPm))
        {
            return Fail(AgreementLifecycleFailures.WrongRole, "Only the Project Owner or invited Contractor PM can cancel or decline this agreement.");
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
        {
            return Fail("invalid-metadata", "Cancellation or award decline reason must be at least 5 characters.");
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (db.Database.IsRelational())
        {
            await LockRowAsync("agreements", agreementId, cancellationToken);
        }

        var agreement = await db.Set<Agreement>().FirstOrDefaultAsync(a => a.Id == agreementId, cancellationToken);
        if (agreement is null || !await IsPartyAuthorizedAsync(actor, agreement, cancellationToken))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.NotFound, "Agreement not found.");
        }

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == agreement.ProjectId, cancellationToken);
        if (agreement.ActivatedAt is not null
            || (project is not null && string.Equals(project.Status, AgreementLifecyclePolicy.ActiveStatusLabel, StringComparison.OrdinalIgnoreCase)))
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return Fail(AgreementLifecycleFailures.AlreadyActive, "Cannot cancel or decline an already activated agreement.");
        }

        if (string.Equals(agreement.Status, "Cancelled", StringComparison.Ordinal))
        {
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return new AgreementOperationOutcome(true, null, "Agreement already cancelled.", agreement, ToSnapshot(agreement), null, false, []);
        }

        var trimmedReason = reason.Trim();
        agreement.Status = "Cancelled";
        agreement.OwnerSigned = false;
        agreement.OwnerSignedAt = null;
        agreement.OwnerConfirmedByUserId = null;
        agreement.ContractorSigned = false;
        agreement.ContractorSignedAt = null;
        agreement.ContractorConfirmedByUserId = null;
        agreement.UpdatedAt = now;
        agreement.RowVersion += 1;

        var quotation = await db.Set<Quotation>().FirstOrDefaultAsync(q => q.Id == agreement.QuotationId, cancellationToken);
        if (quotation is not null)
        {
            var invitation = await db.Set<TenderInvitation>().FirstOrDefaultAsync(i => i.Id == quotation.TenderInvitationId, cancellationToken);
            if (invitation is not null)
            {
                if (actor.Role == ActorRole.ContractorPm)
                {
                    invitation.Status = "Declined";
                    invitation.DeclinedReason = trimmedReason;
                    quotation.Status = "Withdrawn";
                    quotation.UpdatedAt = now;
                    quotation.RowVersion += 1;
                }
                else
                {
                    invitation.Status = "QuoteSubmitted";
                }
                invitation.UpdatedAt = now;
            }
        }

        db.Set<AuditLogEvent>().Add(new AuditLogEvent
        {
            Id = "aud_" + Guid.NewGuid().ToString("N"),
            EntityType = nameof(Agreement),
            EntityId = agreement.Id,
            ActionType = actor.Role == ActorRole.ContractorPm ? "AwardDeclinedByContractor" : "AgreementCancelledByOwner",
            ActorUserId = actor.UserId,
            ActorRole = actor.Role.ToString(),
            ActorOrgId = agreement.OrgId,
            ProjectId = agreement.ProjectId,
            Summary = actor.Role == ActorRole.ContractorPm
                ? $"Contractor PM declined award for agreement {agreement.ContractRefNo}."
                : $"Project Owner cancelled pending agreement {agreement.ContractRefNo}.",
            Rationale = trimmedReason,
            OccurredAt = now,
            RequestId = requestId
        });

        if (actor.Role == ActorRole.ContractorPm)
        {
            await EnqueueNotificationIfActiveUserAsync(
                agreement.OwnerUserId,
                "AgreementDeclined",
                $"Award Declined — {project?.Title ?? agreement.ContractRefNo}",
                $"Contractor declined pending agreement {agreement.ContractRefNo}: {trimmedReason}",
                $"/project/{agreement.ProjectId}/tenders/quotes",
                agreement.ProjectId,
                nameof(Agreement),
                agreement.Id,
                now,
                cancellationToken);
        }
        else
        {
            var contractorPmId = await ResolveOrgPmUserIdAsync(agreement.OrgId, cancellationToken);
            await EnqueueNotificationIfActiveUserAsync(
                contractorPmId,
                "AgreementCancelled",
                $"Pending Agreement Cancelled — {project?.Title ?? agreement.ContractRefNo}",
                $"Owner cancelled pending agreement {agreement.ContractRefNo}: {trimmedReason}",
                $"/tenders/{agreement.ProjectId}",
                agreement.ProjectId,
                nameof(Agreement),
                agreement.Id,
                now,
                cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);

        return new AgreementOperationOutcome(true, null, "Agreement cancelled.", agreement, ToSnapshot(agreement), null, false, []);
    }

    private async Task EnsureProjectMembershipAsync(
        string projectId,
        string userId,
        string? orgId,
        string role,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await db.Set<ProjectMembership>()
            .FirstOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == userId && m.Role == role, cancellationToken);
        if (existing is null)
        {
            db.Set<ProjectMembership>().Add(new ProjectMembership
            {
                Id = "pmm_" + Guid.NewGuid().ToString("N"),
                ProjectId = projectId,
                UserId = userId,
                OrgId = orgId,
                Role = role,
                Status = "Active",
                StartsAt = now,
                CreatedAt = now
            });
            return;
        }

        if (!string.Equals(existing.Status, "Active", StringComparison.Ordinal) || existing.EndsAt is not null)
        {
            existing.Status = "Active";
            existing.EndsAt = null;
            existing.OrgId ??= orgId;
        }
    }

    private async Task LockOutboxByEventIdAsync(string eventId, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = "SELECT id FROM project_activation_outbox WHERE event_id = @id FOR UPDATE";
        var param = cmd.CreateParameter();
        param.ParameterName = "id";
        param.Value = eventId;
        cmd.Parameters.Add(param);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
        }
    }

    private async Task<string?> ResolveOrgPmUserIdAsync(string orgId, CancellationToken cancellationToken) =>
        await db.Organisations.AsNoTracking()
            .Where(o => o.Id == orgId)
            .Select(o => o.OwnerPmUserId)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task EnqueueNotificationIfActiveUserAsync(
        string? recipientUserId,
        string category,
        string title,
        string body,
        string deepLinkRoute,
        string projectId,
        string sourceEntityType,
        string sourceEntityId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(recipientUserId))
        {
            return;
        }

        var userActive = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == recipientUserId && u.AccountState == AccountStates.Active, cancellationToken);
        if (!userActive)
        {
            return;
        }

        db.Set<Notification>().Add(new Notification
        {
            Id = "ntf_" + Guid.NewGuid().ToString("N"),
            RecipientUserId = recipientUserId,
            Category = category,
            Title = title,
            Body = body,
            DeepLinkRoute = deepLinkRoute,
            IsRead = false,
            ProjectId = projectId,
            SourceEntityType = sourceEntityType,
            SourceEntityId = sourceEntityId,
            CreatedAt = now
        });
    }

    private async Task<bool> IsPartyAuthorizedAsync(
        ActorContext actor,
        Agreement agreement,
        CancellationToken cancellationToken)
    {
        if (actor.Role == ActorRole.Owner)
        {
            return string.Equals(agreement.OwnerUserId, actor.UserId, StringComparison.Ordinal);
        }

        if (actor.Role == ActorRole.ContractorPm)
        {
            var memberships = await db.Set<OrganisationMembership>().AsNoTracking()
                .Where(m => m.UserId == actor.UserId)
                .ToListAsync(cancellationToken);
            if (PrivateInvitationRules.ActivePmOrgIds(actor.UserId, memberships).Contains(agreement.OrgId, StringComparer.Ordinal))
            {
                return true;
            }

            return await db.Organisations.AsNoTracking()
                .AnyAsync(o => o.Id == agreement.OrgId && o.OwnerPmUserId == actor.UserId, cancellationToken);
        }

        return false;
    }

    private async Task LockRowAsync(string tableName, string id, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = $"SELECT id FROM {tableName} WHERE id = @id FOR UPDATE";
        var param = cmd.CreateParameter();
        param.ParameterName = "id";
        param.Value = id;
        cmd.Parameters.Add(param);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
        }
    }

    private static AgreementSnapshot ToSnapshot(Agreement agreement) => new(
        agreement.Id,
        agreement.ProjectId,
        agreement.QuotationId,
        agreement.QuotationVersion,
        agreement.OrgId,
        agreement.OwnerUserId,
        agreement.AgreementVersion,
        agreement.DocumentSha256?.Trim() ?? string.Empty,
        agreement.OwnerSigned,
        agreement.OwnerConfirmedByUserId,
        agreement.OwnerSignedAt,
        agreement.ContractorSigned,
        agreement.ContractorConfirmedByUserId,
        agreement.ContractorSignedAt,
        agreement.RowVersion);

    private static InvitationActor ToInvitationActor(ActorContext? actor) =>
        actor is null
            ? new InvitationActor(null, null, false)
            : new InvitationActor(actor.UserId, actor.Role switch
            {
                ActorRole.Owner => AccountCategories.ProjectOwner,
                ActorRole.ContractorPm => AccountCategories.ContractorPm,
                ActorRole.SiteSupervisor => AccountCategories.SiteSupervisor,
                ActorRole.PlatformAdmin => AccountCategories.PlatformAdmin,
                _ => "Unknown"
            }, true);

    private static AgreementOperationOutcome Fail(string? failure, string message) =>
        new(false, failure ?? "unavailable", message);
}

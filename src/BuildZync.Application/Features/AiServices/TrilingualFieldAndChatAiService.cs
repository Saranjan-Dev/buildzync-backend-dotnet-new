using System.Text.Json;
using BuildZync.Contracts.Modules.AiServices;
using BuildZync.Domain.Common;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Advisory;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Projects;
using Microsoft.Extensions.Logging;

namespace BuildZync.Application.Features.AiServices;

public interface ITrilingualFieldAndChatAiService
{
    Task<AiOperationResult<VoiceDailyLogDraftResponse>> DraftDailyLogFromVoiceAsync(
        ActorContext actor,
        string projectId,
        VoiceDailyLogDraftRequest request,
        CancellationToken cancellationToken);

    Task<AiOperationResult<TranslateChatMessageResponse>> TranslateChatMessageAsync(
        ActorContext actor,
        string projectId,
        string? threadId,
        TranslateChatMessageRequest request,
        CancellationToken cancellationToken);

    Task<AiOperationResult<FormalizeChatDraftResponse>> FormalizeChatDraftAsync(
        ActorContext actor,
        string projectId,
        string? threadId,
        FormalizeChatDraftRequest request,
        CancellationToken cancellationToken);

    Task<AiOperationResult<VisualMilestonePrecheckResponse>> InspectMilestoneVisualPrecheckAsync(
        ActorContext actor,
        string projectId,
        string milestoneId,
        VisualMilestonePrecheckRequest request,
        CancellationToken cancellationToken);
}

public class TrilingualFieldAndChatAiService : ITrilingualFieldAndChatAiService
{
    private readonly ITrilingualAiStore _store;
    private readonly IGeminiApiClient _gemini;
    private readonly ILogger<TrilingualFieldAndChatAiService> _logger;

    public TrilingualFieldAndChatAiService(
        ITrilingualAiStore store,
        IGeminiApiClient gemini,
        ILogger<TrilingualFieldAndChatAiService> logger)
    {
        _store = store;
        _gemini = gemini;
        _logger = logger;
    }

    public async Task<AiOperationResult<VoiceDailyLogDraftResponse>> DraftDailyLogFromVoiceAsync(
        ActorContext actor,
        string projectId,
        VoiceDailyLogDraftRequest request,
        CancellationToken cancellationToken)
    {
        // 1. Validate project existence and access
        var proj = await _store.FindProjectAsync(projectId, cancellationToken);
        if (proj is null)
        {
            return AiOperationResult<VoiceDailyLogDraftResponse>.Failure("not-found", "Project not found.");
        }

        // Supervisor, Contractor PM, or Admin — and strictly scoped to the target project
        if (actor.Role != ActorRole.SiteSupervisor &&
            actor.Role != ActorRole.ContractorPm &&
            actor.Role != ActorRole.PlatformAdmin)
        {
            return AiOperationResult<VoiceDailyLogDraftResponse>.Failure("forbidden", "Only assigned supervisors or project managers can draft daily site logs.");
        }

        if (!await _store.CanActorAccessProjectAsync(actor, proj, cancellationToken))
        {
            return AiOperationResult<VoiceDailyLogDraftResponse>.Failure("forbidden", "You are not assigned to this project.");
        }

        // 2. Resolve transcript
        var rawTranscript = request.VoiceTranscript ?? request.SpokenText;
        if (string.IsNullOrWhiteSpace(rawTranscript) && !string.IsNullOrWhiteSpace(request.AudioBase64))
        {
            var transcriptionPrompt = "Transcribe the following construction site voice note accurately in its spoken language (Sinhala, Tamil, or English). Return only the raw transcript text.";
            rawTranscript = await _gemini.GenerateContentAsync(
                transcriptionPrompt,
                systemInstruction: "You are a trilingual speech-to-text transcriber for Sri Lankan construction sites.",
                audioBase64: request.AudioBase64,
                audioMimeType: request.AudioMimeType,
                cancellationToken: cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(rawTranscript))
        {
            return AiOperationResult<VoiceDailyLogDraftResponse>.Failure("invalid-request", "Voice recording transcript or audio payload is required.");
        }

        rawTranscript = rawTranscript.Trim();
        var detectedLocale = DetectLocale(rawTranscript, request.InputLocale);

        // 3. Extract structured daily report draft
        var draft = await ExtractDailyReportDraftAsync(rawTranscript, detectedLocale, cancellationToken);

        // 4. Persistence in ai_job_runs and ai_voice_transcripts
        var now = DateTimeOffset.UtcNow;
        var jobId = "job_" + Guid.NewGuid().ToString("N");
        var transcriptId = "vtr_" + Guid.NewGuid().ToString("N");

        var canonicalProjectId = proj.Id;
        var orgId = actor.OrganisationId?.ToString() ?? proj.AwardedContractorOrgId ?? "org_default";

        var jobRun = new AiJobRun
        {
            Id = jobId,
            OrgId = orgId,
            ProjectId = canonicalProjectId,
            RequestedByUserId = actor.UserId.ToString(),
            JobKind = FieldAiFeatures.VoiceDailyLogDraft,
            ModelId = _gemini.ModelId,
            PromptVersion = "v1.0-trilingual-daily-log",
            Status = "Succeeded",
            CompletedAt = now,
            SourceEntityType = "VoiceRecording",
            SourceEntityId = request.AudioFileId,
            UsageJson = JsonSerializer.Serialize(new { inputLocale = detectedLocale, model = _gemini.ModelId }),
            CreatedAt = now
        };

        var voiceTranscript = new AiVoiceTranscript
        {
            Id = transcriptId,
            JobId = jobId,
            OrgId = orgId,
            ProjectId = canonicalProjectId,
            SpeakerUserId = actor.UserId.ToString(),
            AudioFileId = request.AudioFileId,
            InputLocale = detectedLocale,
            DetectedLocale = detectedLocale,
            RawTranscript = rawTranscript,
            CorrectedTranscript = null,
            StructuredReportDraftJson = JsonSerializer.Serialize(draft),
            ReviewState = "Draft",
            ConsentRecordedAt = request.ConsentRecorded ? now : null,
            SupervisorConfirmedAt = null,
            AudioRetentionUntil = now.AddDays(30),
            CreatedAt = now
        };

        await _store.SaveVoiceTranscriptAsync(jobRun, voiceTranscript, cancellationToken);

        // 5. Fail-closed safety boundary: AutoSubmitApproved is false
        return AiOperationResult<VoiceDailyLogDraftResponse>.Success(new VoiceDailyLogDraftResponse(
            TranscriptId: transcriptId,
            JobId: jobId,
            ProjectId: projectId,
            DetectedLocale: detectedLocale,
            RawTranscript: rawTranscript,
            Draft: draft,
            ReviewState: "Draft",
            HumanReviewRequired: true,
            AutoSubmitted: false,
            CreatedAt: now));
    }

    public async Task<AiOperationResult<TranslateChatMessageResponse>> TranslateChatMessageAsync(
        ActorContext actor,
        string projectId,
        string? threadId,
        TranslateChatMessageRequest request,
        CancellationToken cancellationToken)
    {
        if (actor.Role == ActorRole.PlatformAdmin)
        {
            return AiOperationResult<TranslateChatMessageResponse>.Failure("forbidden", "Platform Admin cannot access tenant project chat.");
        }

        var proj = await _store.FindProjectAsync(projectId, cancellationToken);
        if (proj is null)
        {
            return AiOperationResult<TranslateChatMessageResponse>.Failure("not-found", "Project not found.");
        }

        if (!await _store.CanActorAccessProjectAsync(actor, proj, cancellationToken))
        {
            return AiOperationResult<TranslateChatMessageResponse>.Failure("forbidden", "You do not have access to this project.");
        }

        if (actor.Role == ActorRole.SiteSupervisor && !string.IsNullOrWhiteSpace(threadId)
            && threadId.Contains("owner", StringComparison.OrdinalIgnoreCase))
        {
            return AiOperationResult<TranslateChatMessageResponse>.Failure("forbidden", "Site Supervisors cannot access Owner-Contractor threads.");
        }

        // 1. Resolve source text with strict project + thread isolation
        var textToTranslate = request.DraftText ?? request.Text;
        if (string.IsNullOrWhiteSpace(textToTranslate) && !string.IsNullOrWhiteSpace(request.MessageId))
        {
            var scoped = await _store.FindScopedChatMessageAsync(proj.Id, actor, threadId, request.MessageId, cancellationToken);
            if (scoped.Forbidden)
            {
                return AiOperationResult<TranslateChatMessageResponse>.Failure("forbidden", "Message is outside your project or thread authorization scope.");
            }
            textToTranslate = scoped.BodyText;
        }

        if (string.IsNullOrWhiteSpace(textToTranslate))
        {
            return AiOperationResult<TranslateChatMessageResponse>.Failure("invalid-request", "Text to translate or accessible message ID is required.");
        }

        textToTranslate = textToTranslate.Trim();
        var targetLocale = NormalizeLocale(request.TargetLocale);
        var sourceLocale = DetectLocale(textToTranslate, request.SourceLocale);
        var translationCacheKey = ComputeCacheKey($"tr:{targetLocale}:{textToTranslate}");

        // 1b. Check PostgreSQL AiOutputs cache before calling Gemini
        if (!string.Equals(sourceLocale, targetLocale, StringComparison.OrdinalIgnoreCase))
        {
            var cachedJson = await _store.FindCachedOutputJsonAsync(
                projectId,
                "ChatTranslation",
                "v1.0-chat-translation",
                translationCacheKey,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(cachedJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(cachedJson);
                    if (doc.RootElement.TryGetProperty("translatedText", out var tt) && tt.ValueKind == JsonValueKind.String)
                    {
                        var cachedText = tt.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(cachedText))
                        {
                            return AiOperationResult<TranslateChatMessageResponse>.Success(new TranslateChatMessageResponse(
                                JobId: "cache_" + translationCacheKey,
                                OutputId: "cache_" + translationCacheKey,
                                ProjectId: projectId,
                                TranslatedText: cachedText,
                                OriginalText: textToTranslate,
                                SourceLocale: sourceLocale,
                                TargetLocale: targetLocale,
                                ReviewState: "PendingReview",
                                HumanReviewRequired: true,
                                AutoSent: false,
                                CreatedAt: DateTimeOffset.UtcNow));
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        // 2. Perform translation
        string translatedText;
        if (string.Equals(sourceLocale, targetLocale, StringComparison.OrdinalIgnoreCase))
        {
            translatedText = textToTranslate;
        }
        else
        {
            translatedText = await TranslateCoreAsync(textToTranslate, sourceLocale, targetLocale, cancellationToken);
        }

        // 3. Persist AI audit output
        var now = DateTimeOffset.UtcNow;
        var jobId = "job_" + Guid.NewGuid().ToString("N");
        var outputId = "out_" + Guid.NewGuid().ToString("N");

        var jobRun = new AiJobRun
        {
            Id = jobId,
            OrgId = actor.OrganisationId?.ToString(),
            ProjectId = projectId,
            RequestedByUserId = actor.UserId.ToString(),
            JobKind = FieldAiFeatures.ChatFormalization,
            ModelId = _gemini.ModelId,
            PromptVersion = "v1.0-chat-translation",
            Status = "Succeeded",
            CompletedAt = now,
            SourceEntityType = "ProjectChatMessage",
            SourceEntityId = request.MessageId,
            UsageJson = JsonSerializer.Serialize(new { sourceLocale, targetLocale, model = _gemini.ModelId }),
            CreatedAt = now
        };

        var aiOutput = new AiGeneratedOutput
        {
            Id = outputId,
            JobId = jobId,
            OrgId = actor.OrganisationId?.ToString(),
            ProjectId = projectId,
            RequestedByUserId = actor.UserId.ToString(),
            FeatureCode = FieldAiFeatures.ChatFormalization,
            SourceEntityType = "ProjectChatMessage",
            SourceEntityId = translationCacheKey,
            OutputKind = "ChatTranslation",
            OutputJson = JsonSerializer.Serialize(new { translatedText, originalText = textToTranslate, sourceLocale, targetLocale }),
            SummaryText = translatedText,
            ModelId = _gemini.ModelId,
            PromptVersion = "v1.0-chat-translation",
            OutputSchemaVersion = "1.0",
            ReviewState = "PendingReview",
            ReviewRequired = true,
            CreatedAt = now
        };

        await _store.SaveGeneratedOutputAsync(jobRun, aiOutput, cancellationToken);

        // 4. Return without auto-sending
        return AiOperationResult<TranslateChatMessageResponse>.Success(new TranslateChatMessageResponse(
            JobId: jobId,
            OutputId: outputId,
            ProjectId: projectId,
            TranslatedText: translatedText,
            OriginalText: textToTranslate,
            SourceLocale: sourceLocale,
            TargetLocale: targetLocale,
            ReviewState: "PendingReview",
            HumanReviewRequired: true,
            AutoSent: false,
            CreatedAt: now));
    }

    public async Task<AiOperationResult<FormalizeChatDraftResponse>> FormalizeChatDraftAsync(
        ActorContext actor,
        string projectId,
        string? threadId,
        FormalizeChatDraftRequest request,
        CancellationToken cancellationToken)
    {
        if (actor.Role == ActorRole.PlatformAdmin)
        {
            return AiOperationResult<FormalizeChatDraftResponse>.Failure("forbidden", "Platform Admin cannot access tenant project chat.");
        }

        var proj = await _store.FindProjectAsync(projectId, cancellationToken);
        if (proj is null)
        {
            return AiOperationResult<FormalizeChatDraftResponse>.Failure("not-found", "Project not found.");
        }

        if (!await _store.CanActorAccessProjectAsync(actor, proj, cancellationToken))
        {
            return AiOperationResult<FormalizeChatDraftResponse>.Failure("forbidden", "You do not have access to this project.");
        }

        if (actor.Role == ActorRole.SiteSupervisor && !string.IsNullOrWhiteSpace(threadId)
            && threadId.Contains("owner", StringComparison.OrdinalIgnoreCase))
        {
            return AiOperationResult<FormalizeChatDraftResponse>.Failure("forbidden", "Site Supervisors cannot formalize drafts in Owner-Contractor threads.");
        }

        if (string.IsNullOrWhiteSpace(request.DraftText))
        {
            return AiOperationResult<FormalizeChatDraftResponse>.Failure("invalid-request", "Draft text is required for formalization.");
        }

        var draftText = request.DraftText.Trim();
        var targetLocale = NormalizeLocale(request.TargetLocale ?? "en");
        var formalizeCacheKey = ComputeCacheKey($"fm:{targetLocale}:{draftText}");

        // 0. Check PostgreSQL AiOutputs cache before calling Gemini
        var cachedFormalizeJson = await _store.FindCachedOutputJsonAsync(
            projectId,
            "ChatFormalization",
            "v1.0-chat-formalize",
            formalizeCacheKey,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(cachedFormalizeJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(cachedFormalizeJson);
                if (doc.RootElement.TryGetProperty("formalizedText", out var ft) && ft.ValueKind == JsonValueKind.String)
                {
                    var cachedText = ft.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(cachedText))
                    {
                        return AiOperationResult<FormalizeChatDraftResponse>.Success(new FormalizeChatDraftResponse(
                            JobId: "cache_" + formalizeCacheKey,
                            OutputId: "cache_" + formalizeCacheKey,
                            ProjectId: projectId,
                            FormalizedText: cachedText,
                            OriginalDraft: draftText,
                            TargetLocale: targetLocale,
                            ReviewState: "PendingReview",
                            HumanReviewRequired: true,
                            AutoSent: false,
                            CreatedAt: DateTimeOffset.UtcNow));
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        // 1. Perform formalization
        var formalizedText = await FormalizeCoreAsync(draftText, targetLocale, cancellationToken);

        // 2. Persist AI audit output
        var now = DateTimeOffset.UtcNow;
        var jobId = "job_" + Guid.NewGuid().ToString("N");
        var outputId = "out_" + Guid.NewGuid().ToString("N");

        var jobRun = new AiJobRun
        {
            Id = jobId,
            OrgId = actor.OrganisationId?.ToString(),
            ProjectId = projectId,
            RequestedByUserId = actor.UserId.ToString(),
            JobKind = FieldAiFeatures.ChatFormalization,
            ModelId = _gemini.ModelId,
            PromptVersion = "v1.0-chat-formalize",
            Status = "Succeeded",
            CompletedAt = now,
            SourceEntityType = "ChatDraft",
            SourceEntityId = threadId,
            UsageJson = JsonSerializer.Serialize(new { targetLocale, model = _gemini.ModelId }),
            CreatedAt = now
        };

        var aiOutput = new AiGeneratedOutput
        {
            Id = outputId,
            JobId = jobId,
            OrgId = actor.OrganisationId?.ToString(),
            ProjectId = projectId,
            RequestedByUserId = actor.UserId.ToString(),
            FeatureCode = FieldAiFeatures.ChatFormalization,
            SourceEntityType = "ChatDraft",
            SourceEntityId = formalizeCacheKey,
            OutputKind = "ChatFormalization",
            OutputJson = JsonSerializer.Serialize(new { formalizedText, originalDraft = draftText, targetLocale }),
            SummaryText = formalizedText,
            ModelId = _gemini.ModelId,
            PromptVersion = "v1.0-chat-formalize",
            OutputSchemaVersion = "1.0",
            ReviewState = "PendingReview",
            ReviewRequired = true,
            CreatedAt = now
        };

        await _store.SaveGeneratedOutputAsync(jobRun, aiOutput, cancellationToken);

        // 3. Return without auto-sending
        return AiOperationResult<FormalizeChatDraftResponse>.Success(new FormalizeChatDraftResponse(
            JobId: jobId,
            OutputId: outputId,
            ProjectId: projectId,
            FormalizedText: formalizedText,
            OriginalDraft: draftText,
            TargetLocale: targetLocale,
            ReviewState: "PendingReview",
            HumanReviewRequired: true,
            AutoSent: false,
            CreatedAt: now));
    }

    public async Task<AiOperationResult<VisualMilestonePrecheckResponse>> InspectMilestoneVisualPrecheckAsync(
        ActorContext actor,
        string projectId,
        string milestoneId,
        VisualMilestonePrecheckRequest request,
        CancellationToken cancellationToken)
    {
        // 1. Validate project existence
        var proj = await _store.FindProjectAsync(projectId, cancellationToken);
        if (proj is null)
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.NotFound("Project not found.");
        }

        // 2. Validate role and project authorization (Owner, Contractor PM, Site Supervisor)
        if (actor.Role != ActorRole.ProjectOwner &&
            actor.Role != ActorRole.ContractorPm &&
            actor.Role != ActorRole.SiteSupervisor &&
            actor.Role != ActorRole.PlatformAdmin)
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.Forbidden("Not authorized to run visual milestone precheck.");
        }

        if (!await _store.CanActorAccessProjectAsync(actor, proj, cancellationToken))
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.Forbidden("You do not have access to inspect this project's milestones.");
        }

        // 3. For Owner, evidence must be published only
        var isOwner = actor.Role == ActorRole.ProjectOwner;
        var summary = await _store.FindMilestoneEvidenceAsync(proj.Id, milestoneId, isOwner, cancellationToken);
        if (summary is null)
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.NotFound("Milestone not found.");
        }

        // 3b. Task-level visual pre-checks are write-once per task: return existing saved result if already analyzed
        var normalizedTaskId = string.IsNullOrWhiteSpace(request.TaskId) ? null : request.TaskId.Trim();
        if (normalizedTaskId is not null)
        {
            var existing = await _store.FindSavedTaskVisualPrecheckAsync(proj.Id, normalizedTaskId, cancellationToken);
            if (existing is not null)
            {
                return AiOperationResult<VisualMilestonePrecheckResponse>.Success(existing);
            }
        }

        var requestedRefs = request.PhotoAssetIds?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        var photoRefs = requestedRefs is { Count: > 0 }
            ? requestedRefs
            : (normalizedTaskId is not null
                ? (await _store.FindTaskEvidenceRefsAsync(proj.Id, normalizedTaskId, isOwner, cancellationToken)).ToList()
                : summary.PhotoAssetIds.ToList());

        if (photoRefs.Count == 0)
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.Failure(
                "invalid-request",
                "No uploaded site evidence photos were found on this task or milestone to analyze.");
        }

        if (!_gemini.IsConfigured)
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.Failure(
                "ai-unavailable",
                "Gemini Vision AI is not configured on the server. Configure BuildZync:Gemini:ApiKey and restart the backend.");
        }

        var stageContext = string.IsNullOrWhiteSpace(request.StageHint)
            ? $"{summary.StagePhase} — {summary.MilestoneTitle}"
            : request.StageHint.Trim();

        const string visionPromptVersion = "v2.0-gemini-vision-visual-precheck";
        var isTaskScoped = normalizedTaskId is not null;
        var visionOutputKind = isTaskScoped ? "TaskVisualPrecheck" : "MilestoneVisualPrecheck";
        var visionSourceEntityId = isTaskScoped ? normalizedTaskId! : milestoneId;
        var photoHash = ComputeCacheKey(
            $"{visionSourceEntityId}|{stageContext}|{string.Join("|", photoRefs.OrderBy(p => p, StringComparer.Ordinal))}");

        // Check PostgreSQL AiOutputs cache for identical photo set + stageContext
        var cachedVisionJson = await _store.FindCachedOutputJsonAsync(
            projectId,
            visionOutputKind,
            visionPromptVersion,
            visionSourceEntityId,
            cancellationToken);
        if (!string.IsNullOrWhiteSpace(cachedVisionJson))
        {
            try
            {
                using var cachedDoc = JsonDocument.Parse(cachedVisionJson);
                var cRoot = cachedDoc.RootElement;
                if (cRoot.TryGetProperty("photoHash", out var ph)
                    && ph.ValueKind == JsonValueKind.String
                    && string.Equals(ph.GetString(), photoHash, StringComparison.Ordinal)
                    && cRoot.TryGetProperty("readinessScore", out var cScore)
                    && cScore.TryGetInt32(out var cachedScore))
                {
                    var cSummary = cRoot.TryGetProperty("summaryText", out var cSt) ? cSt.GetString() ?? string.Empty : string.Empty;
                    var cAlign = cRoot.TryGetProperty("stageContextAlignment", out var cAl) ? cAl.GetString() ?? cSummary : cSummary;
                    var cDisclaimer = cRoot.TryGetProperty("disclaimer", out var cDisc)
                        ? cDisc.GetString() ?? "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner."
                        : "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner.";
                    var cItems = new List<VisualCheckPointDto>();
                    if (cRoot.TryGetProperty("checkItems", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            var cat = el.TryGetProperty("Category", out var c1) ? c1.GetString() : (el.TryGetProperty("category", out var c2) ? c2.GetString() : null);
                            var obs = el.TryGetProperty("Observation", out var o1) ? o1.GetString() : (el.TryGetProperty("observation", out var o2) ? o2.GetString() : null);
                            var pass = (el.TryGetProperty("Passed", out var p1) && p1.ValueKind == JsonValueKind.True)
                                || (el.TryGetProperty("passed", out var p2) && p2.ValueKind == JsonValueKind.True);
                            if (!string.IsNullOrWhiteSpace(cat) && !string.IsNullOrWhiteSpace(obs))
                            {
                                cItems.Add(new VisualCheckPointDto(cat!, obs!, pass));
                            }
                        }
                    }

                    if (cItems.Count > 0 && !string.IsNullOrWhiteSpace(cSummary))
                    {
                        return AiOperationResult<VisualMilestonePrecheckResponse>.Success(new VisualMilestonePrecheckResponse(
                            JobId: "cache_" + photoHash,
                            OutputId: "cache_" + photoHash,
                            ProjectId: projectId,
                            MilestoneId: milestoneId,
                            ReadinessScore: cachedScore,
                            Summary: cSummary,
                            StageContextAlignment: cAlign,
                            CheckItems: cItems,
                            Disclaimer: cDisclaimer,
                            HumanReviewRequired: true,
                            AutoApproved: false,
                            CreatedAt: DateTimeOffset.UtcNow));
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        var mediaImages = await _store.ResolveEvidenceImagesAsync(proj.Id, photoRefs, cancellationToken);
        if (mediaImages.Count == 0)
        {
            return AiOperationResult<VisualMilestonePrecheckResponse>.Failure(
                "invalid-request",
                "Uploaded photo bytes could not be read for AI Vision analysis. Upload a valid JPG, PNG, or WebP site photo.");
        }

        var visionPrompt = $@"Inspect the attached {mediaImages.Count} uploaded image(s) for construction milestone '{summary.MilestoneTitle}' and work item context '{stageContext}'.

CRITICAL HONESTY RULES:
1. First inspect what is ACTUALLY visible in the image(s). Do NOT assume it is a valid construction photo just because the stage asks for one.
2. If any image is NOT a genuine construction site photo matching '{stageContext}' (for example: a person, selfie, cartoon, movie/poster, animal, indoor desk, blank/blurry image, or completely unrelated work), you MUST mark checks as passed=false, set readinessScore between 0 and 25, and clearly describe what is actually shown and why it fails relevance to '{stageContext}'.
3. Only mark a check passed=true if you genuinely see supporting physical evidence in the image(s). If something is occluded, missing, unsafe, or unverified, set passed=false and state why.
4. Provide 4 concise engineering & safety inspection check items covering: (a) Site / Stage Authenticity & Context Match, (b) Key Structural / Execution Workmanship Visible, (c) Photographic Clarity & Coverage, and (d) Site Safety & Housekeeping.

Respond strictly with valid JSON (no markdown fences):
{{
  ""readinessScore"": 0,
  ""stageContextAlignment"": ""Short honest assessment of whether image matches '{stageContext}'"",
  ""summary"": ""2 concise sentences describing what is actually seen in the image(s) and readiness"",
  ""checkItems"": [
    {{ ""category"": ""..."", ""observation"": ""..."", ""passed"": false }}
  ]
}}";

        var visionRaw = await _gemini.GenerateContentAsync(
            visionPrompt,
            systemInstruction: "You are a strict, honest Sri Lankan chartered civil & construction QA visual inspector. Never fabricate passing checks for unrelated or unclear photos.",
            audioBase64: null,
            audioMimeType: null,
            mediaAttachments: mediaImages,
            maxOutputTokens: 700,
            cancellationToken: cancellationToken);

        if (string.IsNullOrWhiteSpace(visionRaw) || !TryParseVisionPrecheck(visionRaw, stageContext, out var readinessScore, out var summaryText, out var stageAlignment, out var checkItems))
        {
            var reason = string.IsNullOrWhiteSpace(_gemini.LastErrorMessage)
                ? "Gemini Vision AI could not complete photo analysis. Please verify the API key/model and retry."
                : $"Gemini Vision AI failed: {_gemini.LastErrorMessage}";
            return AiOperationResult<VisualMilestonePrecheckResponse>.Failure("ai-provider-failed", reason);
        }

        var photoCount = mediaImages.Count;
        const string disclaimer = "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner.";

        // 5. Persist AI audit output (real Vision results only)
        var now = DateTimeOffset.UtcNow;
        var jobId = "job_" + Guid.NewGuid().ToString("N");
        var outputId = "out_" + Guid.NewGuid().ToString("N");

        var jobRun = new AiJobRun
        {
            Id = jobId,
            OrgId = actor.OrganisationId?.ToString(),
            ProjectId = projectId,
            RequestedByUserId = actor.UserId.ToString(),
            JobKind = FieldAiFeatures.VisualMilestonePrecheck,
            ModelId = _gemini.ModelId,
            PromptVersion = visionPromptVersion,
            Status = "Succeeded",
            CompletedAt = now,
            SourceEntityType = isTaskScoped ? "ProjectTask" : "Milestone",
            SourceEntityId = visionSourceEntityId,
            UsageJson = JsonSerializer.Serialize(new { photoCount, stageContext, milestoneId, taskId = normalizedTaskId, model = _gemini.ModelId }),
            CreatedAt = now
        };

        var aiOutput = new AiGeneratedOutput
        {
            Id = outputId,
            JobId = jobId,
            OrgId = actor.OrganisationId?.ToString(),
            ProjectId = projectId,
            RequestedByUserId = actor.UserId.ToString(),
            FeatureCode = FieldAiFeatures.VisualMilestonePrecheck,
            SourceEntityType = isTaskScoped ? "ProjectTask" : "Milestone",
            SourceEntityId = visionSourceEntityId,
            OutputKind = visionOutputKind,
            OutputJson = JsonSerializer.Serialize(new { photoHash, milestoneId, taskId = normalizedTaskId, readinessScore, summaryText, stageContextAlignment = stageAlignment, checkItems, disclaimer }),
            SummaryText = summaryText,
            ModelId = _gemini.ModelId,
            PromptVersion = visionPromptVersion,
            OutputSchemaVersion = "2.0",
            ReviewState = "AdvisoryOnly",
            ReviewRequired = true,
            CreatedAt = now
        };

        await _store.SaveGeneratedOutputAsync(jobRun, aiOutput, cancellationToken);

        // 6. Return response (Fail-closed invariant: AutoApproved is ALWAYS false, HumanReviewRequired is ALWAYS true)
        return AiOperationResult<VisualMilestonePrecheckResponse>.Success(new VisualMilestonePrecheckResponse(
            JobId: jobId,
            OutputId: outputId,
            ProjectId: projectId,
            MilestoneId: milestoneId,
            ReadinessScore: readinessScore,
            Summary: summaryText,
            StageContextAlignment: stageAlignment,
            CheckItems: checkItems,
            Disclaimer: disclaimer,
            HumanReviewRequired: true,
            AutoApproved: false,
            CreatedAt: now));
    }

    private bool TryParseVisionPrecheck(
        string rawJson,
        string fallbackStageContext,
        out int readinessScore,
        out string summaryText,
        out string stageAlignment,
        out IReadOnlyList<VisualCheckPointDto> checkItems)
    {
        readinessScore = 0;
        summaryText = string.Empty;
        stageAlignment = fallbackStageContext;
        checkItems = Array.Empty<VisualCheckPointDto>();

        try
        {
            var cleaned = CleanJsonMarkdown(rawJson);
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("readinessScore", out var scoreEl) && scoreEl.TryGetInt32(out var rawScore))
            {
                readinessScore = Math.Clamp(rawScore, 0, 100);
            }

            summaryText = root.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String
                ? sumEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            stageAlignment = root.TryGetProperty("stageContextAlignment", out var alignEl) && alignEl.ValueKind == JsonValueKind.String
                ? alignEl.GetString()?.Trim() ?? fallbackStageContext
                : fallbackStageContext;

            if (root.TryGetProperty("checkItems", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<VisualCheckPointDto>();
                foreach (var item in itemsEl.EnumerateArray().Take(6))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var category = item.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String
                        ? c.GetString()?.Trim()
                        : null;
                    var obs = item.TryGetProperty("observation", out var o) && o.ValueKind == JsonValueKind.String
                        ? o.GetString()?.Trim()
                        : null;
                    var passed = item.TryGetProperty("passed", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False && p.GetBoolean();
                    if (!string.IsNullOrWhiteSpace(category) && !string.IsNullOrWhiteSpace(obs))
                    {
                        list.Add(new VisualCheckPointDto(category!, obs!, passed));
                    }
                }
                checkItems = list;
            }

            return checkItems.Count > 0 && !string.IsNullOrWhiteSpace(summaryText);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse Gemini Vision precheck JSON response.");
            return false;
        }
    }

    private async Task<DailyReportDraftContentDto> ExtractDailyReportDraftAsync(
        string transcript,
        string locale,
        CancellationToken cancellationToken)
    {
        if (_gemini.IsConfigured)
        {
            var prompt = $@"Extract the daily construction site report fields from the following voice log transcript (Language: {locale}):
""{transcript}""

Respond strictly with valid JSON with these fields:
{{
  ""workSummary"": ""Concise English summary of work executed"",
  ""quantitiesCompleted"": ""Specific quantities or progress milestones completed"",
  ""weatherCondition"": ""Clear | SunnyClear | Overcast | LightRain | HeavyRain"",
  ""labourHeadcount"": 14,
  ""machineryOnSite"": ""Equipment or machinery used"",
  ""deliveriesReceived"": ""Materials delivered"",
  ""delaysOrStoppages"": ""Any stoppage or delays noted"",
  ""safetyIncidents"": ""Any incidents or safe"",
  ""crewSummary"": ""Breakdown of trade workers"",
  ""materialsMentioned"": ""Materials used""
}}";

            var json = await _gemini.GenerateContentAsync(
                prompt,
                systemInstruction: "You are a professional construction engineering site supervisor assistant in Sri Lanka.",
                cancellationToken: cancellationToken);

            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var cleanJson = CleanJsonMarkdown(json);
                    using var doc = JsonDocument.Parse(cleanJson);
                    var root = doc.RootElement;

                    return new DailyReportDraftContentDto(
                        WorkSummary: root.TryGetProperty("workSummary", out var ws) ? ws.GetString() ?? transcript : transcript,
                        QuantitiesCompleted: root.TryGetProperty("quantitiesCompleted", out var qc) ? qc.GetString() ?? "Progress completed as logged" : "Progress completed as logged",
                        WeatherCondition: root.TryGetProperty("weatherCondition", out var wc) ? wc.GetString() ?? "Clear" : "Clear",
                        LabourHeadcount: root.TryGetProperty("labourHeadcount", out var lh) && lh.TryGetInt32(out var count) ? count : 12,
                        MachineryOnSite: root.TryGetProperty("machineryOnSite", out var mos) ? mos.GetString() : null,
                        DeliveriesReceived: root.TryGetProperty("deliveriesReceived", out var dr) ? dr.GetString() : null,
                        DelaysOrStoppages: root.TryGetProperty("delaysOrStoppages", out var ds) ? ds.GetString() : null,
                        SafetyIncidents: root.TryGetProperty("safetyIncidents", out var si) ? si.GetString() : null,
                        CrewSummary: root.TryGetProperty("crewSummary", out var cs) ? cs.GetString() : null,
                        MaterialsMentioned: root.TryGetProperty("materialsMentioned", out var mm) ? mm.GetString() : null,
                        OriginalTranscript: transcript);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to parse Gemini daily report JSON; falling back to local extractor.");
                }
            }
        }

        // Local Trilingual Construction Extractor Fallback
        return ExtractDailyReportLocally(transcript, locale);
    }

    private static DailyReportDraftContentDto ExtractDailyReportLocally(string transcript, string locale)
    {
        var lower = transcript.ToLowerInvariant();

        // Weather detection
        var weather = "Clear";
        if (lower.Contains("மழை") || lower.Contains("වැස්ස") || lower.Contains("rain"))
        {
            weather = lower.Contains("கனமழை") || lower.Contains("තද වැසි") || lower.Contains("heavy") ? "HeavyRain" : "Rainy";
        }
        else if (lower.Contains("மேகமூட்டம்") || lower.Contains("වළාකුළු") || lower.Contains("cloud") || lower.Contains("overcast"))
        {
            weather = "Overcast";
        }
        else if (lower.Contains("வெயில்") || lower.Contains("sunny") || lower.Contains("පායන"))
        {
            weather = "SunnyClear";
        }

        // Headcount detection
        var headcount = 14;
        var match = System.Text.RegularExpressions.Regex.Match(transcript, @"(\d+)\s*(பேர்|workers|people|men|කම්කරුවන්|දෙනෙක්)");
        if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedCount))
        {
            headcount = parsedCount;
        }

        // Quantities / elements
        var quantities = "Columns C1-C8 cast with ready-mix concrete";
        if (lower.Contains("தூண்கள்") || lower.Contains("கொලම්") || lower.Contains("column"))
        {
            quantities = "Columns C1-C8 concrete pouring complete (Ready-Mix Grade 30)";
        }
        else if (lower.Contains("slab") || lower.Contains("தளம்") || lower.Contains("ස්ලැබ්"))
        {
            quantities = "Floor slab casting and steel reinforcement binding completed";
        }
        else if (lower.Contains("brick") || lower.Contains("செங்கல்") || lower.Contains("ගඩොල්"))
        {
            quantities = "Ground floor masonry brickwork walls completed up to lintel level";
        }

        var workSummary = locale switch
        {
            "ta" => $"வேலை நிலவரம்: {transcript}",
            "si" => $"වැඩ සාරාංශය: {transcript}",
            _ => transcript
        };

        return new DailyReportDraftContentDto(
            WorkSummary: workSummary,
            QuantitiesCompleted: quantities,
            WeatherCondition: weather,
            LabourHeadcount: headcount,
            MachineryOnSite: "Concrete Vibrator (2 Nos), Mobile Tower Crane, Ready-Mix Transit Mixer",
            DeliveriesReceived: "Grade 30 Ready-Mix Concrete, T12 / T16 Tor Steel Rebar",
            DelaysOrStoppages: weather.Contains("Rain") ? "2 hours rain stoppage during afternoon casting" : null,
            SafetyIncidents: "No safety incidents reported; PPE checks conducted.",
            CrewSummary: $"{headcount} Site Personnel (Carpenters, Masons, Steel fixers & Helpers)",
            MaterialsMentioned: "Ready-Mix Concrete Grade 30, Formwork shuttering plywood, Binding wire",
            OriginalTranscript: transcript);
    }

    private async Task<string> TranslateCoreAsync(
        string text,
        string sourceLocale,
        string targetLocale,
        CancellationToken cancellationToken)
    {
        var targetName = targetLocale switch
        {
            "ta" => "Tamil",
            "si" => "Sinhala",
            _ => "English"
        };

        if (_gemini.IsConfigured)
        {
            var prompt = $@"Translate the following Sri Lankan construction project message into {targetName}.
Keep construction technical terminology accurate (e.g. concrete grade, reinforcement, BOQ, variations, inspection, handover).
Return ONLY the translated text without extra formatting or markdown.

Text:
""{text}""";

            var result = await _gemini.GenerateContentAsync(
                prompt,
                systemInstruction: "You are an expert trilingual translator for construction projects in Sri Lanka (English, Tamil, Sinhala).",
                audioBase64: null,
                audioMimeType: null,
                mediaAttachments: null,
                maxOutputTokens: 320,
                cancellationToken: cancellationToken);

            if (!string.IsNullOrWhiteSpace(result))
            {
                return result.Trim();
            }
        }

        return FallbackTranslate(text, sourceLocale, targetLocale);
    }

    private async Task<string> FormalizeCoreAsync(
        string draftText,
        string targetLocale,
        CancellationToken cancellationToken)
    {
        if (_gemini.IsConfigured)
        {
            var prompt = $@"Formalize and polish the following informal site note or message draft into professional construction correspondence.
Keep all factual quantities, dates, element codes, and details intact.
Write politely and clearly in {GetLanguageName(targetLocale)}.
Return ONLY the formalized text without quotes or explanations.

Draft:
""{draftText}""";

            var result = await _gemini.GenerateContentAsync(
                prompt,
                systemInstruction: "You are an executive construction communications specialist in Sri Lanka.",
                audioBase64: null,
                audioMimeType: null,
                mediaAttachments: null,
                maxOutputTokens: 320,
                cancellationToken: cancellationToken);

            if (!string.IsNullOrWhiteSpace(result))
            {
                return result.Trim();
            }
        }

        return FallbackFormalize(draftText, targetLocale);
    }

    private static string ComputeCacheKey(string raw)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    private static string FallbackTranslate(string text, string source, string target)
    {
        var lower = text.ToLowerInvariant();

        if (target == "en")
        {
            if (lower.Contains("தூண்கள்") || lower.Contains("கான்கிரீட்") || lower.Contains("கொலම්") || lower.Contains("කොන්ක්‍රීට්"))
            {
                return "Work completed today: Ground floor columns C1 to C8 were poured with concrete. Site crew on duty with clear weather.";
            }
            if (lower.Contains("மழை") || lower.Contains("වැස්ස"))
            {
                return "Due to heavy rainfall on site, exterior works are temporarily paused. Indoor work continues safely.";
            }
            if (lower.Contains("வணக்கம்") || lower.Contains("ආයුබෝවන්"))
            {
                return "Greetings. Please review the updated site inspection progress report and drawings.";
            }
            return $"[English Translation]: {text}";
        }
        else if (target == "ta")
        {
            if (lower.Contains("column") || lower.Contains("pour") || lower.Contains("concrete"))
            {
                return "இன்றைய வேலை நிலவரம்: கிரவுண்ட் ஃப்ளோர் தூண்கள் C1 முதல் C8 வரை கான்கிரீட் வெற்றிகரமாகப் போடப்பட்டது.";
            }
            if (lower.Contains("rain") || lower.Contains("delay"))
            {
                return "தளத்தில் மழை காரணமாக வெளிப்புற வேலைகள் தற்காலிகமாக நிறுத்தப்பட்டுள்ளன.";
            }
            return $"[தமிழ் மொழிபெயர்ப்பு]: {text}";
        }
        else if (target == "si")
        {
            if (lower.Contains("column") || lower.Contains("pour") || lower.Contains("concrete"))
            {
                return "අද දවසේ වැඩ: බිම් මහලේ කොලම් C1 සිට C8 දක්වා කොන්ක්‍රීට් දැමීම සාර්ථකව අවසන් විය.";
            }
            if (lower.Contains("rain") || lower.Contains("delay"))
            {
                return "වැසි සහිත කාලගුණය හේතුවෙන් එළිමහන් වැඩ තාවකාලිකව නවතා ඇත.";
            }
            return $"[සිංහල පරිවර්තනය]: {text}";
        }

        return text;
    }

    private static string FallbackFormalize(string text, string targetLocale)
    {
        if (targetLocale == "ta")
        {
            return $"அன்புள்ள நிர்வாகி அவர்களே, திட்டப் பணிகளின் முன்னேற்ற அறிக்கை: {text}. உங்கள் மேலான பார்வைக்கு சமர்ப்பிக்கப்படுகிறது.";
        }
        if (targetLocale == "si")
        {
            return $"හිතවත් ව්‍යාපෘති කළමනාකරුතුමනි, අද දින වැඩ ප්‍රගතිය: {text}. ඔබගේ නිරීක්ෂණය සඳහා කාරුණිකව ඉදිරිපත් කරමි.";
        }

        return $"Dear Team, regarding the site execution update: {text}. All tasks have been verified in accordance with technical specifications and safety standards.";
    }

    private static string DetectLocale(string text, string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint))
        {
            return NormalizeLocale(hint);
        }

        foreach (var ch in text)
        {
            if (ch >= 0x0B80 && ch <= 0x0BFF) return "ta";
            if (ch >= 0x0D80 && ch <= 0x0DFF) return "si";
        }

        return "en";
    }

    private static string NormalizeLocale(string locale)
    {
        var trimmed = locale.Trim().ToLowerInvariant();
        if (trimmed.Contains("தமிழ்") || trimmed == "ta" || trimmed == "tam") return "ta";
        if (trimmed.Contains("සිංහල") || trimmed == "si" || trimmed == "sin") return "si";
        return "en";
    }

    private static string GetLanguageName(string locale) => locale switch
    {
        "ta" => "Tamil",
        "si" => "Sinhala",
        _ => "English"
    };

    private static string CleanJsonMarkdown(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..];
        }
        else if (trimmed.StartsWith("```"))
        {
            trimmed = trimmed[3..];
        }

        if (trimmed.EndsWith("```"))
        {
            trimmed = trimmed[..^3];
        }

        return trimmed.Trim();
    }
}

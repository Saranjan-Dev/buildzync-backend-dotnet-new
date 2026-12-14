using System.Text.Json;
using System.Text.RegularExpressions;
using BuildZync.Application.Abstractions;
using BuildZync.Application.Features.AiServices;
using BuildZync.Contracts.Modules.AiServices;
using BuildZync.Application.TestSupport;
using BuildZync.Domain.Common;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Execution;
using BuildZync.Domain.Modules.Identity;
using BuildZync.Domain.Modules.Organisations;
using BuildZync.Domain.Modules.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;
using CommercialChatMessage = BuildZync.Domain.Modules.Commercial.ProjectChatMessage;
using CommercialChatThread = BuildZync.Domain.Modules.Commercial.ProjectChatThread;

namespace BuildZync.Infrastructure.Persistence.AiServices;

public class EfTrilingualAiStore : ITrilingualAiStore
{
    private const int MaxVisionImages = 3;
    private const int MaxVisionDimensionPx = 1024;
    private const int VisionJpegQuality = 78;
    private const int MaxImageBytes = 8 * 1024 * 1024;
    private static readonly Regex FileDownloadAssetRegex = new(@"/v1/files/(?:dev-download/|uploads/)?([^/?]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly BuildZyncDbContext _db;
    private readonly IConfiguration? _configuration;
    private readonly IObjectStorageService? _objectStorage;

    public EfTrilingualAiStore(
        BuildZyncDbContext db,
        IConfiguration? configuration = null,
        IObjectStorageService? objectStorage = null)
    {
        _db = db;
        _configuration = configuration;
        _objectStorage = objectStorage;
    }

    private bool IsSyntheticEnabled() =>
        _configuration is not null
        && string.Equals(_configuration[SyntheticFixtureEnvironment.EnableConfigKey], "true", StringComparison.OrdinalIgnoreCase);

    public async Task<Project?> FindProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var project = await FindDatabaseProjectAsync(projectId, cancellationToken);
        if (project is not null)
        {
            return project;
        }

        if (IsSyntheticEnabled() &&
            (string.Equals(projectId, SyntheticFixtureIds.ProjectId.ToString(), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(projectId, "proj-active-001", StringComparison.OrdinalIgnoreCase)))
        {
            return new Project
            {
                Id = projectId,
                Title = "Colombo Villa Residential Complex",
                ProjectCode = "CVR-001",
                ProjectType = "Residential",
                Location = "Colombo",
                District = "Colombo",
                Status = "Active",
                CurrentPhase = "Execution",
                OwnerUserId = SyntheticFixtureIds.OwnerUserId.ToString(),
                AwardedContractorOrgId = SyntheticFixtureIds.OrganisationId.ToString(),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }

        return null;
    }

    public async Task<bool> CanActorAccessProjectAsync(ActorContext actor, Project project, CancellationToken cancellationToken)
    {
        if (actor.Role == ActorRole.PlatformAdmin)
        {
            return true;
        }

        var resolvedUserId = await ResolveUserIdAsync(actor.UserId.ToString("D"), cancellationToken);

        if (actor.Role == ActorRole.ProjectOwner)
        {
            if (IsSyntheticEnabled() && actor.UserId == SyntheticFixtureIds.OwnerUserId &&
                (string.Equals(project.OwnerUserId, SyntheticFixtureIds.OwnerUserId.ToString(), StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(project.OwnerUserId))
            {
                return false;
            }

            return (!string.IsNullOrWhiteSpace(resolvedUserId) && string.Equals(project.OwnerUserId, resolvedUserId, StringComparison.OrdinalIgnoreCase))
                || DbIdCodec.ToGuid(project.OwnerUserId) == actor.UserId;
        }

        if (actor.Role is ActorRole.ContractorPm or ActorRole.SiteSupervisor)
        {
            if (IsSyntheticEnabled() &&
                (actor.UserId == SyntheticFixtureIds.ContractorPmUserId || actor.UserId == SyntheticFixtureIds.SupervisorUserId) &&
                string.Equals(project.AwardedContractorOrgId, SyntheticFixtureIds.OrganisationId.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(project.AwardedContractorOrgId))
            {
                return false;
            }

            var awardedOrg = await _db.Organisations.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == project.AwardedContractorOrgId, cancellationToken);
            if (awardedOrg is not null && string.Equals(awardedOrg.AccountStatus, "Suspended", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var resolvedOrgId = actor.OrganisationId is Guid orgGuid
                ? await ResolveOrganisationIdAsync(orgGuid.ToString("D"), cancellationToken)
                : null;
            if (resolvedOrgId is null && resolvedUserId is not null)
            {
                resolvedOrgId = await _db.Users.AsNoTracking()
                    .Where(u => u.Id == resolvedUserId)
                    .Select(u => u.OrganisationId)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            var orgMatches = (!string.IsNullOrWhiteSpace(resolvedOrgId)
                    && string.Equals(project.AwardedContractorOrgId, resolvedOrgId, StringComparison.OrdinalIgnoreCase))
                || (actor.OrganisationId is Guid g && DbIdCodec.ToGuid(project.AwardedContractorOrgId) == g);

            if (!orgMatches)
            {
                return false;
            }

            if (actor.Role == ActorRole.ContractorPm)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(resolvedUserId))
            {
                return false;
            }

            return await _db.Set<StaffAssignment>().AsNoTracking()
                .AnyAsync(sa => sa.ProjectId == project.Id
                    && sa.UserId == resolvedUserId
                    && sa.RevokedAt == null, cancellationToken);
        }

        return false;
    }

    public Task<string?> FindChatMessageBodyAsync(Guid messageId, CancellationToken cancellationToken) =>
        FindChatMessageBodyByIdAsync(messageId.ToString("D"), cancellationToken);

    public async Task<string?> FindChatMessageBodyByIdAsync(string messageId, CancellationToken cancellationToken)
    {
        var msg = await FindMessageEntityAsync(messageId, cancellationToken);
        return msg?.BodyText;
    }

    public async Task<ScopedChatMessageResult> FindScopedChatMessageAsync(
        string projectId,
        ActorContext actor,
        string? threadId,
        string messageId,
        CancellationToken cancellationToken)
    {
        var msg = await FindMessageEntityAsync(messageId, cancellationToken);
        if (msg is null)
        {
            return new ScopedChatMessageResult(Found: false, Forbidden: false, BodyText: null);
        }

        if (!string.Equals(msg.ProjectId, projectId, StringComparison.Ordinal)
            && DbIdCodec.ToGuid(msg.ProjectId) != DbIdCodec.ToGuid(projectId))
        {
            return new ScopedChatMessageResult(Found: true, Forbidden: true, BodyText: null);
        }

        var thread = await _db.Set<CommercialChatThread>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == msg.ThreadId, cancellationToken);

        var visibility = thread?.Visibility ?? string.Empty;
        var kind = thread?.ThreadKind ?? string.Empty;
        var isInternalTeam = string.Equals(visibility, "InternalTeam", StringComparison.OrdinalIgnoreCase)
            || string.Equals(visibility, "ContractorInternal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "InternalTeam", StringComparison.OrdinalIgnoreCase)
            || msg.ThreadId.Contains("internal", StringComparison.OrdinalIgnoreCase);

        if (actor.Role == ActorRole.ProjectOwner && isInternalTeam)
        {
            return new ScopedChatMessageResult(Found: true, Forbidden: true, BodyText: null);
        }

        var isOwnerContractor = string.Equals(visibility, "OwnerContractor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(visibility, "OwnerVisible", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "OwnerContractor", StringComparison.OrdinalIgnoreCase)
            || msg.ThreadId.Contains("owner", StringComparison.OrdinalIgnoreCase);

        if (actor.Role == ActorRole.SiteSupervisor && isOwnerContractor)
        {
            return new ScopedChatMessageResult(Found: true, Forbidden: true, BodyText: null);
        }

        return new ScopedChatMessageResult(Found: true, Forbidden: false, BodyText: msg.BodyText);
    }

    private async Task<CommercialChatMessage?> FindMessageEntityAsync(string messageId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return null;
        }

        var direct = await _db.Set<CommercialChatMessage>()
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (direct is not null)
        {
            return direct;
        }

        if (!Guid.TryParse(messageId, out var messageGuid))
        {
            return null;
        }

        var candidates = DbIdCodec.CandidateIds(messageGuid, "msg", "cmsg");
        return await _db.Set<CommercialChatMessage>()
            .AsNoTracking()
            .FirstOrDefaultAsync(m => candidates.Contains(m.Id), cancellationToken);
    }

    public async Task<MilestoneEvidenceSummary?> FindMilestoneEvidenceAsync(
        string projectId,
        string milestoneId,
        bool publishedOnly,
        CancellationToken cancellationToken)
    {
        // 1. Synthetic Fixture Fallback (Development / Testing fixtures only)
        if (IsSyntheticEnabled() &&
            (string.Equals(projectId, SyntheticFixtureIds.ProjectId.ToString(), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(projectId, "proj-active-001", StringComparison.OrdinalIgnoreCase)))
        {
            var isFoundation = string.Equals(milestoneId, SyntheticFixtureIds.FoundationMilestoneId.ToString(), StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(milestoneId, "ms-foundation", StringComparison.OrdinalIgnoreCase);
            var title = isFoundation ? "Foundation & Earthworks" : "Superstructure";
            var phase = isFoundation ? "Substructure" : "Superstructure";
            return new MilestoneEvidenceSummary(
                MilestoneId: milestoneId,
                MilestoneTitle: title,
                StagePhase: phase,
                PhotoCount: 3,
                PhotoAssetIds: new[] { "asset_photo_01", "asset_photo_02", "asset_photo_03" });
        }

        // 2. Database Lookup
        var milestone = await _db.Set<Milestone>().AsNoTracking()
            .FirstOrDefaultAsync(m => m.ProjectId == projectId && (m.Id == milestoneId || m.Id == $"ms_{milestoneId}"), cancellationToken);

        if (milestone is null && Guid.TryParse(milestoneId, out var msGuid))
        {
            var allMs = await _db.Set<Milestone>().AsNoTracking()
                .Where(m => m.ProjectId == projectId).ToListAsync(cancellationToken);
            milestone = allMs.FirstOrDefault(m => DbIdCodec.ToGuid(m.Id) == msGuid);
        }

        if (milestone is null)
        {
            return null;
        }

        var tasksQuery = _db.Set<ProjectTask>().AsNoTracking()
            .Where(t => t.ProjectId == projectId && t.MilestoneId == milestone.Id);

        if (publishedOnly)
        {
            tasksQuery = tasksQuery.Where(t => t.PublishedToOwner);
        }

        var tasks = await tasksQuery.ToListAsync(cancellationToken);
        var photos = new List<string>();
        foreach (var task in tasks)
        {
            if (!string.IsNullOrWhiteSpace(task.EvidencePhotos) && task.EvidencePhotos != "[]")
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<string>>(task.EvidencePhotos);
                    if (parsed is not null) photos.AddRange(parsed);
                }
                catch
                {
                    // Ignore malformed json
                }
            }
        }

        return new MilestoneEvidenceSummary(
            MilestoneId: milestone.Id,
            MilestoneTitle: milestone.Title,
            StagePhase: milestone.WorkPackageId ?? "Execution",
            PhotoCount: photos.Count,
            PhotoAssetIds: photos);
    }

    public async Task<IReadOnlyList<string>> FindTaskEvidenceRefsAsync(
        string projectId,
        string taskId,
        bool publishedOnly,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(taskId))
        {
            return [];
        }

        var resolvedProject = await FindDatabaseProjectAsync(projectId, cancellationToken);
        var targetProjectId = resolvedProject?.Id ?? projectId;

        var taskQuery = _db.Set<ProjectTask>().AsNoTracking()
            .Where(t => t.ProjectId == targetProjectId && t.Id == taskId);
        if (publishedOnly)
        {
            taskQuery = taskQuery.Where(t => t.PublishedToOwner);
        }

        var task = await taskQuery.FirstOrDefaultAsync(cancellationToken);
        if (task is null || string.IsNullOrWhiteSpace(task.EvidencePhotos) || task.EvidencePhotos == "[]")
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(task.EvidencePhotos) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<GeminiInlineMedia>> ResolveEvidenceImagesAsync(
        string projectId,
        IReadOnlyList<string> photoRefs,
        CancellationToken cancellationToken)
    {
        if (photoRefs is null || photoRefs.Count == 0)
        {
            return [];
        }

        var resolvedProject = await FindDatabaseProjectAsync(projectId, cancellationToken);
        var targetProjectId = resolvedProject?.Id ?? projectId;

        var result = new List<GeminiInlineMedia>(MaxVisionImages);
        foreach (var raw in photoRefs)
        {
            if (result.Count >= MaxVisionImages) break;
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            if (trimmed.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var semiIdx = trimmed.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (semiIdx > 5)
                {
                    var mime = trimmed[5..semiIdx].ToLowerInvariant();
                    var b64 = trimmed[(semiIdx + ";base64,".Length)..].Trim();
                    if ((mime is "image/jpeg" or "image/jpg" or "image/png" or "image/webp") && b64.Length > 16)
                    {
                        try
                        {
                            var rawBytes = Convert.FromBase64String(b64);
                            if (rawBytes.Length > 0 && rawBytes.Length <= MaxImageBytes)
                            {
                                result.Add(CompressForVision(rawBytes, mime == "image/jpg" ? "image/jpeg" : mime));
                                continue;
                            }
                        }
                        catch (FormatException)
                        {
                            // Ignore malformed base64 URI
                        }
                    }
                }
            }

            if (_objectStorage is not null)
            {
                string? candidateAssetId = null;
                if (trimmed.StartsWith("fil_", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("fa_", StringComparison.OrdinalIgnoreCase)
                    || Guid.TryParse(trimmed, out _))
                {
                    candidateAssetId = trimmed;
                }
                else
                {
                    var match = FileDownloadAssetRegex.Match(trimmed);
                    if (match.Success)
                    {
                        candidateAssetId = Uri.UnescapeDataString(match.Groups[1].Value);
                    }
                }

                if (!string.IsNullOrWhiteSpace(candidateAssetId))
                {
                    var asset = await _db.Set<FileAsset>().AsNoTracking()
                        .FirstOrDefaultAsync(
                            a => a.Id == candidateAssetId && (a.ProjectId == targetProjectId || a.ProjectId == null),
                            cancellationToken);
                    if (asset is not null
                        && !string.IsNullOrWhiteSpace(asset.ObjectKey)
                        && asset.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        var bytes = await _objectStorage.TryReadBytesAsync(asset.ObjectKey, cancellationToken);
                        if (bytes is { Length: > 0 and <= MaxImageBytes })
                        {
                            result.Add(CompressForVision(bytes, asset.MimeType.ToLowerInvariant()));
                        }
                    }
                }
            }
        }

        return result;
    }

    private static GeminiInlineMedia CompressForVision(byte[] rawBytes, string fallbackMime)
    {
        try
        {
            using var image = Image.Load(rawBytes);
            var needsResize = image.Width > MaxVisionDimensionPx || image.Height > MaxVisionDimensionPx;
            if (needsResize)
            {
                image.Mutate(ctx => ctx.Resize(new ResizeOptions
                {
                    Mode = ResizeMode.Max,
                    Size = new Size(MaxVisionDimensionPx, MaxVisionDimensionPx)
                }));
            }

            using var ms = new MemoryStream();
            image.Save(ms, new JpegEncoder { Quality = VisionJpegQuality });
            var compressed = ms.ToArray();
            if (compressed.Length > 0 && (needsResize || compressed.Length < rawBytes.Length))
            {
                return new GeminiInlineMedia("image/jpeg", Convert.ToBase64String(compressed));
            }
        }
        catch
        {
            // Fall back to original bytes if image decoding fails (e.g. minimal test fixture bytes)
        }

        return new GeminiInlineMedia(fallbackMime, Convert.ToBase64String(rawBytes));
    }

    public async Task<string?> FindCachedOutputJsonAsync(
        string projectId,
        string outputKind,
        string promptVersion,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(cacheKey))
        {
            return null;
        }

        var resolvedProject = await FindDatabaseProjectAsync(projectId, cancellationToken);
        var targetProjectId = resolvedProject?.Id ?? projectId;

        return await _db.Set<AiGeneratedOutput>().AsNoTracking()
            .Where(o => o.ProjectId == targetProjectId
                && o.OutputKind == outputKind
                && o.PromptVersion == promptVersion
                && o.SourceEntityId == cacheKey)
            .OrderByDescending(o => o.CreatedAt)
            .Select(o => o.OutputJson)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<VisualMilestonePrecheckResponse?> FindSavedTaskVisualPrecheckAsync(
        string projectId,
        string taskId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var resolvedProject = await FindDatabaseProjectAsync(projectId, cancellationToken);
        var targetProjectId = resolvedProject?.Id ?? projectId;

        var existing = await _db.Set<AiGeneratedOutput>().AsNoTracking()
            .Where(o => o.ProjectId == targetProjectId
                && o.OutputKind == "TaskVisualPrecheck"
                && o.PromptVersion == "v2.0-gemini-vision-visual-precheck"
                && o.SourceEntityId == taskId)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is null || string.IsNullOrWhiteSpace(existing.OutputJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(existing.OutputJson);
            var root = doc.RootElement;
            var milestoneId = root.TryGetProperty("milestoneId", out var mId) ? mId.GetString() ?? string.Empty : string.Empty;
            var readinessScore = root.TryGetProperty("readinessScore", out var rs) && rs.TryGetInt32(out var score) ? score : 75;
            var summary = root.TryGetProperty("summaryText", out var st) ? st.GetString() ?? existing.SummaryText ?? string.Empty : existing.SummaryText ?? string.Empty;
            var stageAlignment = root.TryGetProperty("stageContextAlignment", out var sa) ? sa.GetString() ?? summary : summary;
            var disclaimer = root.TryGetProperty("disclaimer", out var disc)
                ? disc.GetString() ?? "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner."
                : "Visual photo aid only — not structural certification. Final acceptance remains with Project Owner.";

            var checkItems = new List<VisualCheckPointDto>();
            if (root.TryGetProperty("checkItems", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var category = item.TryGetProperty("category", out var c) ? c.GetString()
                        : item.TryGetProperty("Category", out var c2) ? c2.GetString() : "Visual Check";
                    var obs = item.TryGetProperty("observation", out var o) ? o.GetString()
                        : item.TryGetProperty("Observation", out var o2) ? o2.GetString() : string.Empty;
                    var passed = item.TryGetProperty("passed", out var p) ? p.GetBoolean()
                        : item.TryGetProperty("Passed", out var p2) && p2.GetBoolean();
                    checkItems.Add(new VisualCheckPointDto(category ?? "Visual Check", obs ?? string.Empty, passed));
                }
            }

            return new VisualMilestonePrecheckResponse(
                JobId: existing.JobId,
                OutputId: existing.Id,
                ProjectId: targetProjectId,
                MilestoneId: milestoneId,
                ReadinessScore: readinessScore,
                Summary: summary,
                StageContextAlignment: stageAlignment,
                CheckItems: checkItems,
                Disclaimer: disclaimer,
                HumanReviewRequired: existing.ReviewRequired,
                AutoApproved: false,
                CreatedAt: existing.CreatedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task SaveVoiceTranscriptAsync(AiJobRun job, AiVoiceTranscript transcript, CancellationToken cancellationToken)
    {
        await ResolveRelationalForeignKeysAsync(job, output: null, transcript: transcript, cancellationToken);
        _db.Set<AiJobRun>().Add(job);
        _db.Set<AiVoiceTranscript>().Add(transcript);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task SaveGeneratedOutputAsync(AiJobRun job, AiGeneratedOutput output, CancellationToken cancellationToken)
    {
        await ResolveRelationalForeignKeysAsync(job, output: output, transcript: null, cancellationToken);
        _db.Set<AiJobRun>().Add(job);
        _db.Set<AiGeneratedOutput>().Add(output);
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task<Project?> FindDatabaseProjectAsync(string? projectId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        var direct = await _db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);
        if (direct is not null)
        {
            return direct;
        }

        if (!Guid.TryParse(projectId, out var projectGuid))
        {
            return null;
        }

        var candidates = DbIdCodec.CandidateIds(projectGuid, "prj");
        var byCandidate = await _db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => candidates.Contains(p.Id), cancellationToken);
        if (byCandidate is not null)
        {
            return byCandidate;
        }

        var allProjects = await _db.Projects.AsNoTracking().ToListAsync(cancellationToken);
        return allProjects.FirstOrDefault(p => DbIdCodec.ToGuid(p.Id) == projectGuid);
    }

    private async Task ResolveRelationalForeignKeysAsync(
        AiJobRun job,
        AiGeneratedOutput? output,
        AiVoiceTranscript? transcript,
        CancellationToken cancellationToken)
    {
        if (!_db.Database.IsRelational())
        {
            return;
        }

        var dbProject = await FindDatabaseProjectAsync(job.ProjectId, cancellationToken);
        if (dbProject is not null)
        {
            job.ProjectId = dbProject.Id;
            if (output is not null) output.ProjectId = dbProject.Id;
            if (transcript is not null) transcript.ProjectId = dbProject.Id;
        }
        else if (!IsSyntheticEnabled() && !string.IsNullOrWhiteSpace(job.ProjectId))
        {
            throw new InvalidOperationException($"Project '{job.ProjectId}' was not found for relational AI persistence.");
        }

        var resolvedUserId = await ResolveUserIdAsync(job.RequestedByUserId, cancellationToken);
        if (resolvedUserId is not null)
        {
            job.RequestedByUserId = resolvedUserId;
            if (output is not null) output.RequestedByUserId = resolvedUserId;
            if (transcript is not null) transcript.SpeakerUserId = resolvedUserId;
        }

        var resolvedOrgId = await ResolveOrganisationIdAsync(job.OrgId, cancellationToken);
        if (resolvedOrgId is not null)
        {
            job.OrgId = resolvedOrgId;
            if (output is not null) output.OrgId = resolvedOrgId;
            if (transcript is not null) transcript.OrgId = resolvedOrgId;
        }
        else
        {
            job.OrgId = null;
            if (output is not null) output.OrgId = null;
            if (transcript is not null && dbProject?.AwardedContractorOrgId is not null)
            {
                transcript.OrgId = dbProject.AwardedContractorOrgId;
            }
        }
    }

    private async Task<string?> ResolveUserIdAsync(string? rawUserId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawUserId))
        {
            return null;
        }

        var direct = await _db.Users.AsNoTracking()
            .Where(u => u.Id == rawUserId)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (direct is not null)
        {
            return direct;
        }

        if (!Guid.TryParse(rawUserId, out var userGuid))
        {
            return null;
        }

        var candidates = DbIdCodec.CandidateIds(userGuid, "usr");
        var byCandidate = await _db.Users.AsNoTracking()
            .Where(u => candidates.Contains(u.Id))
            .Select(u => u.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (byCandidate is not null)
        {
            return byCandidate;
        }

        var allUserIds = await _db.Users.AsNoTracking().Select(u => u.Id).ToListAsync(cancellationToken);
        return allUserIds.FirstOrDefault(id => DbIdCodec.ToGuid(id) == userGuid);
    }

    private async Task<string?> ResolveOrganisationIdAsync(string? rawOrgId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawOrgId))
        {
            return null;
        }

        var direct = await _db.Organisations.AsNoTracking()
            .Where(o => o.Id == rawOrgId)
            .Select(o => o.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (direct is not null)
        {
            return direct;
        }

        if (!Guid.TryParse(rawOrgId, out var orgGuid))
        {
            return null;
        }

        var candidates = DbIdCodec.CandidateIds(orgGuid, "org");
        var byCandidate = await _db.Organisations.AsNoTracking()
            .Where(o => candidates.Contains(o.Id))
            .Select(o => o.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (byCandidate is not null)
        {
            return byCandidate;
        }

        var allOrgIds = await _db.Organisations.AsNoTracking().Select(o => o.Id).ToListAsync(cancellationToken);
        return allOrgIds.FirstOrDefault(id => DbIdCodec.ToGuid(id) == orgGuid);
    }
}

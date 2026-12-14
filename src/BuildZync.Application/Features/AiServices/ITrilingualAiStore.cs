using BuildZync.Contracts.Modules.AiServices;
using BuildZync.Domain.Common;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Projects;

namespace BuildZync.Application.Features.AiServices;

public sealed record MilestoneEvidenceSummary(
    string MilestoneId,
    string MilestoneTitle,
    string StagePhase,
    int PhotoCount,
    IReadOnlyList<string> PhotoAssetIds);

public sealed record ScopedChatMessageResult(
    bool Found,
    bool Forbidden,
    string? BodyText);

public interface ITrilingualAiStore
{
    Task<Project?> FindProjectAsync(string projectId, CancellationToken cancellationToken);

    Task<bool> CanActorAccessProjectAsync(ActorContext actor, Project project, CancellationToken cancellationToken)
    {
        if (actor.Role == ActorRole.PlatformAdmin)
        {
            return Task.FromResult(true);
        }

        if (actor.Role == ActorRole.ProjectOwner)
        {
            var isOwner = string.Equals(project.OwnerUserId, actor.UserId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                || string.Equals(project.OwnerUserId, actor.UserId.ToString("N"), StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(isOwner);
        }

        if ((actor.Role == ActorRole.ContractorPm || actor.Role == ActorRole.SiteSupervisor)
            && actor.OrganisationId is Guid actorOrgGuid
            && !string.IsNullOrWhiteSpace(project.AwardedContractorOrgId))
        {
            var isSameOrg = string.Equals(project.AwardedContractorOrgId, actorOrgGuid.ToString("D"), StringComparison.OrdinalIgnoreCase)
                || string.Equals(project.AwardedContractorOrgId, actorOrgGuid.ToString("N"), StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(isSameOrg);
        }

        return Task.FromResult(false);
    }

    Task<string?> FindChatMessageBodyAsync(Guid messageId, CancellationToken cancellationToken);

    Task<string?> FindChatMessageBodyByIdAsync(string messageId, CancellationToken cancellationToken) =>
        Guid.TryParse(messageId, out var messageGuid)
            ? FindChatMessageBodyAsync(messageGuid, cancellationToken)
            : Task.FromResult<string?>(null);

    async Task<ScopedChatMessageResult> FindScopedChatMessageAsync(
        string projectId,
        ActorContext actor,
        string? threadId,
        string messageId,
        CancellationToken cancellationToken)
    {
        var body = await FindChatMessageBodyByIdAsync(messageId, cancellationToken);
        return body is null
            ? new ScopedChatMessageResult(Found: false, Forbidden: false, BodyText: null)
            : new ScopedChatMessageResult(Found: true, Forbidden: false, BodyText: body);
    }

    Task<MilestoneEvidenceSummary?> FindMilestoneEvidenceAsync(string projectId, string milestoneId, bool publishedOnly, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> FindTaskEvidenceRefsAsync(string projectId, string taskId, bool publishedOnly, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    Task<IReadOnlyList<GeminiInlineMedia>> ResolveEvidenceImagesAsync(string projectId, IReadOnlyList<string> photoRefs, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<GeminiInlineMedia>>([]);

    Task<VisualMilestonePrecheckResponse?> FindSavedTaskVisualPrecheckAsync(string projectId, string taskId, CancellationToken cancellationToken) =>
        Task.FromResult<VisualMilestonePrecheckResponse?>(null);

    Task<string?> FindCachedOutputJsonAsync(
        string projectId,
        string outputKind,
        string promptVersion,
        string cacheKey,
        CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);

    Task SaveVoiceTranscriptAsync(AiJobRun job, AiVoiceTranscript transcript, CancellationToken cancellationToken);

    Task SaveGeneratedOutputAsync(AiJobRun job, AiGeneratedOutput output, CancellationToken cancellationToken);
}

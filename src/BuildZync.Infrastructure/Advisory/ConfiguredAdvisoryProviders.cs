using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BuildZync.Application.Features.CompanyVault;
using BuildZync.Application.Features.OwnerAdvisory;
using BuildZync.Domain.Modules.Administration;
using BuildZync.Domain.Modules.Advisory;
using BuildZync.Infrastructure.Persistence;
using BuildZync.Infrastructure.Persistence.CompanyVault;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace BuildZync.Infrastructure.Advisory;

/// <summary>
/// Configuration-backed OpenAI-compatible (and Gemini OpenAI-compatible) HTTP advisory model provider.
/// Fails closed with Unavailable when neither BuildZync:Ai:ApiKey nor Gemini:ApiKey is configured.
/// </summary>
public sealed class ConfiguredHttpAdvisoryModelProvider(
    IConfiguration configuration,
    HttpClient? httpClient = null) : IAdvisoryModelProvider
{
    private const string GeminiOpenAiCompatibleEndpoint =
        "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";

    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(35),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    public string ProviderId => configuration["BuildZync:Ai:ProviderId"]
        ?? (string.IsNullOrWhiteSpace(configuration["BuildZync:Ai:Endpoint"])
            && (!string.IsNullOrWhiteSpace(configuration["BuildZync:Gemini:ApiKey"]) || !string.IsNullOrWhiteSpace(configuration["Gemini:ApiKey"]))
            ? "gemini-openai-compatible"
            : "configured-http");

    public Task<AdvisoryProviderResult> CompleteAsync(string featureCode, CancellationToken cancellationToken) =>
        CompleteAsync(featureCode, promptContext: null, cancellationToken);

    public async Task<AdvisoryProviderResult> CompleteAsync(
        string featureCode,
        string? promptContext,
        CancellationToken cancellationToken)
    {
        var configuredEndpoint = configuration["BuildZync:Ai:Endpoint"]?.Trim();
        var configuredKey = configuration["BuildZync:Ai:ApiKey"]?.Trim();
        var buildZyncGeminiKey = configuration["BuildZync:Gemini:ApiKey"]?.Trim();
        var geminiKey = !string.IsNullOrWhiteSpace(buildZyncGeminiKey)
            ? buildZyncGeminiKey
            : configuration["Gemini:ApiKey"]?.Trim();

        var apiKey = !string.IsNullOrWhiteSpace(configuredKey) ? configuredKey : geminiKey;
        var endpoint = !string.IsNullOrWhiteSpace(configuredEndpoint)
            ? configuredEndpoint
            : (!string.IsNullOrWhiteSpace(geminiKey) ? GeminiOpenAiCompatibleEndpoint : null);

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey))
        {
            return AdvisoryProviderResult.Unavailable();
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return new AdvisoryProviderResult(AdvisoryProviderStatus.Failed, null);
        }

        var defaultModel = string.Equals(endpoint, GeminiOpenAiCompatibleEndpoint, StringComparison.OrdinalIgnoreCase)
            ? "gemini-3.5-flash-lite"
            : "gpt-4o-mini";
        var configuredModel = configuration["BuildZync:Ai:Model"]?.Trim();
        if (string.IsNullOrWhiteSpace(configuredModel))
        {
            configuredModel = configuration["BuildZync:Gemini:Model"]?.Trim();
        }
        var model = string.IsNullOrWhiteSpace(configuredModel)
            ? defaultModel
            : configuredModel;
        var client = httpClient ?? SharedHttpClient;

        var safeContext = string.IsNullOrWhiteSpace(promptContext)
            ? $"Provide grounded advisory narrative for feature {featureCode}."
            : promptContext.Trim();
        if (safeContext.Length > 6000)
        {
            safeContext = safeContext[..6000];
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var payload = new
        {
            model,
            messages = new[]
            {
                new
                {
                    role = "system",
                    content = $"You are BuildZync construction advisory helper for {featureCode}. Rely ONLY on the supplied facts, never invent prices or select a contractor, and respond concisely in plain text under 1500 characters."
                },
                new { role = "user", content = safeContext }
            },
            temperature = 0.2
        };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new AdvisoryProviderResult(AdvisoryProviderStatus.Failed, null);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0)
            {
                var content = choices[0].GetProperty("message").GetProperty("content").GetString();
                if (!string.IsNullOrWhiteSpace(content))
                {
                    var normalized = NormalizeModelNarrative(content);
                    if (!string.IsNullOrWhiteSpace(normalized))
                    {
                        var wrapped = JsonSerializer.Serialize(new
                        {
                            schema = AdvisoryNarrative.Schema,
                            narrative = normalized
                        });
                        return new AdvisoryProviderResult(AdvisoryProviderStatus.Completed, wrapped);
                    }
                }
            }

            return new AdvisoryProviderResult(AdvisoryProviderStatus.Malformed, null);
        }
        catch (TaskCanceledException)
        {
            return new AdvisoryProviderResult(AdvisoryProviderStatus.TimedOut, null);
        }
        catch (HttpRequestException)
        {
            return new AdvisoryProviderResult(AdvisoryProviderStatus.Failed, null);
        }
    }

    private static string NormalizeModelNarrative(string rawContent)
    {
        var text = rawContent.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0)
            {
                text = text[(firstNewline + 1)..];
            }
            if (text.EndsWith("```", StringComparison.Ordinal))
            {
                text = text[..^3];
            }
            text = text.Trim();
        }

        if (text.StartsWith('{'))
        {
            try
            {
                using var parsed = JsonDocument.Parse(text);
                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (parsed.RootElement.TryGetProperty("narrative", out var n) && n.ValueKind == JsonValueKind.String)
                    {
                        text = n.GetString()?.Trim() ?? text;
                    }
                    else if (parsed.RootElement.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String)
                    {
                        text = s.GetString()?.Trim() ?? text;
                    }
                }
            }
            catch (JsonException)
            {
                // Keep plain text when model response is not JSON.
            }
        }

        return text.Length <= 8000 ? text : text[..8000].TrimEnd() + "...";
    }
}

/// <summary>
/// Strictly org-scoped retriever reading persisted company knowledge chunks (pgvector cosine similarity
/// when embedded chunks &amp; embedding provider are available) or indexed document metadata from PostgreSQL.
/// Never queries or returns records belonging to another organisation.
/// </summary>
public sealed class EfVaultChunkRetriever(
    BuildZyncDbContext dbContext,
    EfVaultChunkStore? chunkStore = null,
    IVaultEmbeddingProvider? embeddingProvider = null) : IVaultChunkRetriever
{
    public string Mode => embeddingProvider?.IsConfigured == true
        ? "postgres-pgvector-cosine"
        : "postgres-org-scoped";

    public async Task<VaultRetrievalBatch> RetrieveAsync(
        VaultRetrievalScope scope,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(scope.OrgId) || string.IsNullOrWhiteSpace(scope.VaultId))
        {
            return new VaultRetrievalBatch(scope.OrgId ?? string.Empty, [], Mode);
        }

        if (scope.DocumentIds is not null && scope.DocumentIds.Count == 0)
        {
            return new VaultRetrievalBatch(scope.OrgId, [], Mode);
        }

        // 1. Prefer persisted B13 company_ai_doc_chunks with strict org_id + vault_id scoping
        var store = chunkStore ?? new EfVaultChunkStore(dbContext);
        var hasChunks = await dbContext.Set<CompanyAiDocChunk>()
            .AsNoTracking()
            .AnyAsync(c => c.OrgId == scope.OrgId && c.VaultId == scope.VaultId, cancellationToken);

        if (hasChunks)
        {
            IReadOnlyList<VaultPersistedChunk> chunks;
            var retrievalMode = "postgres-chunk-org-scoped";

            if (embeddingProvider?.IsConfigured == true && !string.IsNullOrWhiteSpace(scope.QueryText))
            {
                var queryEmb = await embeddingProvider.EmbedAsync(scope.QueryText, cancellationToken);
                if (queryEmb.Succeeded && queryEmb.Vector is { Length: EfVaultChunkStore.VectorDimension })
                {
                    chunks = await store.SearchByCosineSimilarityAsync(
                        scope.OrgId,
                        scope.VaultId,
                        queryEmb.Vector,
                        topK: 10,
                        scope.DocumentIds,
                        cancellationToken);
                    retrievalMode = "postgres-pgvector-cosine";
                }
                else
                {
                    chunks = await store.ListChunksAsync(scope.OrgId, scope.VaultId, scope.DocumentIds, cancellationToken);
                }
            }
            else
            {
                chunks = await store.ListChunksAsync(scope.OrgId, scope.VaultId, scope.DocumentIds, cancellationToken);
            }

            var chunkEvidence = chunks
                .Select(c => new VaultChunkEvidence(
                    c.ChunkId,
                    c.DocumentId,
                    c.VaultId,
                    c.OrgId,
                    c.ChunkIndex,
                    c.Text,
                    c.DocumentVersion))
                .ToArray();

            return new VaultRetrievalBatch(scope.OrgId, chunkEvidence, retrievalMode);
        }

        // 2. Fallback to indexed CompanyAiKnowledgeDoc metadata (strictly org-scoped)
        var query = dbContext.Set<CompanyAiKnowledgeDoc>()
            .AsNoTracking()
            .Where(doc => doc.OrgId == scope.OrgId
                && doc.VaultId == scope.VaultId
                && doc.Status == VaultDocumentStates.Indexed);

        if (scope.DocumentIds is not null)
        {
            query = query.Where(doc => scope.DocumentIds.Contains(doc.Id));
        }

        var docs = await query
            .OrderByDescending(doc => doc.CreatedAt)
            .Take(20)
            .ToListAsync(cancellationToken);

        var evidence = docs
            .Select((doc, idx) => new VaultChunkEvidence(
                $"chk_{doc.Id}_{idx + 1}",
                doc.Id,
                doc.VaultId,
                doc.OrgId,
                idx,
                $"{doc.DocumentTitle} ({doc.DocType})",
                CompanyVaultRules.VersionOf(doc)))
            .ToArray();

        return new VaultRetrievalBatch(scope.OrgId, evidence, "postgres-org-scoped");
    }
}

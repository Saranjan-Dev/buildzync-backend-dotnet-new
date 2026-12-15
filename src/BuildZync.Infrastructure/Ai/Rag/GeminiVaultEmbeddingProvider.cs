using System.Text;
using System.Text.Json;
using BuildZync.Application.Features.CompanyVault;
using Microsoft.Extensions.Configuration;

namespace BuildZync.Infrastructure.Ai.Rag;

/// <summary>
/// Configuration-backed Gemini embedding provider (gemini-embedding-001, 1536-dim) for M2-12 / AI-07.
/// Fails closed (IsConfigured = false, status = Unavailable) whenever no API key is configured.
/// </summary>
public sealed class GeminiVaultEmbeddingProvider(
    IConfiguration configuration,
    HttpClient? httpClient = null) : IVaultEmbeddingProvider
{
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    private string? ResolveApiKey()
    {
        var key = configuration["BuildZync:Ai:EmbeddingApiKey"]
            ?? configuration["BuildZync:Ai:ApiKey"]
            ?? configuration["BuildZync:Gemini:ApiKey"]
            ?? configuration["Gemini:ApiKey"];
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    public bool IsConfigured => ResolveApiKey() is not null;

    public int ExpectedDimension => 1536;

    public string ModelKey =>
        string.IsNullOrWhiteSpace(configuration["BuildZync:Ai:EmbeddingModel"])
            ? "gemini-embedding-001"
            : configuration["BuildZync:Ai:EmbeddingModel"]!.Trim();

    public async Task<VaultEmbeddingResult> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        var apiKey = ResolveApiKey();
        if (apiKey is null)
        {
            return VaultEmbeddingResult.Unavailable(ModelKey);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return new VaultEmbeddingResult(EmbeddingProviderStatus.Failed, null, ModelKey, "Input text is blank.");
        }

        var customEndpoint = configuration["BuildZync:Ai:EmbeddingEndpoint"]?.Trim();
        var endpoint = !string.IsNullOrWhiteSpace(customEndpoint)
            ? customEndpoint
            : $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(ModelKey)}:embedContent";

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return new VaultEmbeddingResult(EmbeddingProviderStatus.Failed, null, ModelKey, "Embedding endpoint must be HTTPS.");
        }

        var payload = new
        {
            model = $"models/{ModelKey}",
            content = new
            {
                parts = new[] { new { text = text.Trim() } }
            },
            outputDimensionality = ExpectedDimension
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("x-goog-api-key", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            var client = httpClient ?? SharedHttpClient;
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new VaultEmbeddingResult(
                    EmbeddingProviderStatus.Failed,
                    null,
                    ModelKey,
                    $"Embedding provider returned HTTP {(int)response.StatusCode}.");
            }

            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("embedding", out var embEl)
                && embEl.TryGetProperty("values", out var valuesEl)
                && valuesEl.ValueKind == JsonValueKind.Array)
            {
                var vec = new float[valuesEl.GetArrayLength()];
                var i = 0;
                foreach (var item in valuesEl.EnumerateArray())
                {
                    vec[i++] = item.GetSingle();
                }

                if (vec.Length != ExpectedDimension)
                {
                    return new VaultEmbeddingResult(
                        EmbeddingProviderStatus.DimensionMismatch,
                        null,
                        ModelKey,
                        $"Expected {ExpectedDimension}-dim embedding, received {vec.Length}.");
                }

                return new VaultEmbeddingResult(EmbeddingProviderStatus.Succeeded, vec, ModelKey, null);
            }

            return new VaultEmbeddingResult(EmbeddingProviderStatus.Failed, null, ModelKey, "Malformed embedding response.");
        }
        catch (TaskCanceledException)
        {
            return new VaultEmbeddingResult(EmbeddingProviderStatus.TimedOut, null, ModelKey, "Embedding request timed out.");
        }
        catch (HttpRequestException ex)
        {
            return new VaultEmbeddingResult(EmbeddingProviderStatus.Failed, null, ModelKey, ex.Message);
        }
    }
}

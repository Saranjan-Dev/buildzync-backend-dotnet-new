using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BuildZync.Application.Features.AiServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildZync.Infrastructure.Ai.Providers;

public class GeminiOptions
{
    public const string SectionName = "BuildZync:Gemini";

    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = "gemini-3.5-flash-lite";

    public string[] FallbackModels { get; set; } = [];

    public int MaxTransientRetries { get; set; } = 2;

    public string Endpoint { get; set; } = "https://generativelanguage.googleapis.com/v1beta";

    public int TimeoutSeconds { get; set; } = 30;

    public int DefaultMaxOutputTokens { get; set; } = 5000;

    public int MinOutputTokensFloor { get; set; } = 5000;

    public bool Enabled { get; set; } = true;
}

public class GeminiApiClient : IGeminiApiClient
{
    private readonly HttpClient _httpClient;
    private readonly GeminiOptions _options;
    private readonly ILogger<GeminiApiClient> _logger;
    private string? _lastErrorMessage;

    public GeminiApiClient(
        HttpClient httpClient,
        IOptions<GeminiOptions> options,
        ILogger<GeminiApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
        if (_options.TimeoutSeconds > 0)
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);
        }
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.ApiKey) && _options.Enabled;

    public string ModelId => _options.Model;

    public string? LastErrorMessage => _lastErrorMessage;

    public Task<string?> GenerateContentAsync(
        string prompt,
        string? systemInstruction = null,
        string? audioBase64 = null,
        string? audioMimeType = null,
        CancellationToken cancellationToken = default) =>
        GenerateContentAsync(
            prompt,
            systemInstruction,
            audioBase64,
            audioMimeType,
            mediaAttachments: null,
            maxOutputTokens: null,
            cancellationToken);

    public Task<string?> GenerateContentAsync(
        string prompt,
        string? systemInstruction,
        string? audioBase64,
        string? audioMimeType,
        IReadOnlyList<GeminiInlineMedia>? mediaAttachments,
        CancellationToken cancellationToken = default) =>
        GenerateContentAsync(
            prompt,
            systemInstruction,
            audioBase64,
            audioMimeType,
            mediaAttachments,
            maxOutputTokens: null,
            cancellationToken);

    public async Task<string?> GenerateContentAsync(
        string prompt,
        string? systemInstruction,
        string? audioBase64,
        string? audioMimeType,
        IReadOnlyList<GeminiInlineMedia>? mediaAttachments,
        int? maxOutputTokens,
        CancellationToken cancellationToken = default)
    {
        _lastErrorMessage = null;
        if (!IsConfigured)
        {
            _lastErrorMessage = "Gemini API key is not configured or disabled.";
            _logger.LogDebug("Gemini API key is not configured or disabled; proceeding with fallback provider.");
            return null;
        }

        try
        {
            var parts = new List<object>();

            if (mediaAttachments is { Count: > 0 })
            {
                foreach (var media in mediaAttachments)
                {
                    if (string.IsNullOrWhiteSpace(media.Base64Data)) continue;
                    parts.Add(new
                    {
                        inlineData = new
                        {
                            mimeType = string.IsNullOrWhiteSpace(media.MimeType) ? "image/jpeg" : media.MimeType,
                            data = media.Base64Data
                        }
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(audioBase64))
            {
                parts.Add(new
                {
                    inlineData = new
                    {
                        mimeType = string.IsNullOrWhiteSpace(audioMimeType) ? "audio/webm" : audioMimeType,
                        data = audioBase64
                    }
                });
            }

            parts.Add(new { text = prompt });

            var configuredDefault = _options.DefaultMaxOutputTokens > 0 ? _options.DefaultMaxOutputTokens : 5000;
            var configuredFloor = _options.MinOutputTokensFloor > 0 ? _options.MinOutputTokensFloor : 5000;
            var requestedTokens = maxOutputTokens is > 0 ? maxOutputTokens.Value : configuredDefault;
            var effectiveMaxOutputTokens = Math.Max(requestedTokens, configuredFloor);

            object payload;
            if (!string.IsNullOrWhiteSpace(systemInstruction))
            {
                payload = new
                {
                    contents = new[]
                    {
                        new { parts }
                    },
                    systemInstruction = new
                    {
                        parts = new[]
                        {
                            new { text = systemInstruction }
                        }
                    },
                    generationConfig = new
                    {
                        temperature = 0.2,
                        maxOutputTokens = effectiveMaxOutputTokens
                    }
                };
            }
            else
            {
                payload = new
                {
                    contents = new[]
                    {
                        new { parts }
                    },
                    generationConfig = new
                    {
                        temperature = 0.2,
                        maxOutputTokens = effectiveMaxOutputTokens
                    }
                };
            }

            var configuredFallbacks = _options.FallbackModels ?? [];
            var candidateModels = new[] { _options.Model }
                .Concat(configuredFallbacks)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var maxRetries = Math.Clamp(_options.MaxTransientRetries, 0, 3);
            var attemptErrors = new List<string>(candidateModels.Length);

            for (var i = 0; i < candidateModels.Length; i++)
            {
                var model = candidateModels[i];
                var url = $"{_options.Endpoint.TrimEnd('/')}/models/{model}:generateContent";

                for (var attempt = 0; attempt <= maxRetries; attempt++)
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(i == 0 ? 28 : 18));

                    using var request = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = JsonContent.Create(payload)
                    };
                    request.Headers.Add("x-goog-api-key", _options.ApiKey);

                    try
                    {
                        using var response = await _httpClient.SendAsync(request, attemptCts.Token);
                        if (!response.IsSuccessStatusCode)
                        {
                            var statusCode = (int)response.StatusCode;
                            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                            _logger.LogWarning(
                                "Gemini model {Model} (attempt {Attempt}/{TotalAttempts}) returned status code {StatusCode}: {ErrorBody}",
                                model,
                                attempt + 1,
                                maxRetries + 1,
                                response.StatusCode,
                                errorBody);
                            var detail = ExtractGoogleErrorDetail(errorBody);
                            var attemptMsg = string.IsNullOrWhiteSpace(detail)
                                ? $"{model}: {statusCode} ({response.StatusCode})"
                                : $"{model}: {statusCode} - {detail}";

                            var isTransient = statusCode is 429 or 500 or 502 or 503 or 504;
                            if (isTransient && attempt < maxRetries)
                            {
                                var delayMs = 1000 * (attempt + 1);
                                await Task.Delay(delayMs, cancellationToken);
                                continue;
                            }

                            attemptErrors.Add(attemptMsg);
                            _lastErrorMessage = attemptErrors.Count == 1
                                ? $"Gemini API ({model}) returned {statusCode}: {detail ?? response.StatusCode.ToString()}."
                                : string.Join(" | ", attemptErrors);

                            var canFallback = (isTransient || statusCode == 404) && i < candidateModels.Length - 1;
                            if (canFallback)
                            {
                                await Task.Delay(250, cancellationToken);
                                break;
                            }
                            return null;
                        }

                        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
                        using var doc = JsonDocument.Parse(responseJson);

                        if (doc.RootElement.TryGetProperty("candidates", out var candidates) &&
                            candidates.GetArrayLength() > 0 &&
                            candidates[0].TryGetProperty("content", out var content) &&
                            content.TryGetProperty("parts", out var respParts) &&
                            respParts.ValueKind == JsonValueKind.Array &&
                            respParts.GetArrayLength() > 0)
                        {
                            var sb = new System.Text.StringBuilder();
                            foreach (var part in respParts.EnumerateArray())
                            {
                                if (part.TryGetProperty("thought", out var thoughtProp) &&
                                    thoughtProp.ValueKind == JsonValueKind.True)
                                {
                                    continue;
                                }

                                if (part.TryGetProperty("text", out var textProp) &&
                                    textProp.ValueKind == JsonValueKind.String)
                                {
                                    var piece = textProp.GetString();
                                    if (!string.IsNullOrEmpty(piece))
                                    {
                                        sb.Append(piece);
                                    }
                                }
                            }

                            var combined = sb.ToString();
                            if (!string.IsNullOrWhiteSpace(combined))
                            {
                                return combined;
                            }
                        }

                        _lastErrorMessage = $"Gemini API ({model}) returned an empty or unsupported response.";
                        _logger.LogWarning("Gemini API ({Model}) returned response without text candidate: {ResponseJson}", model, responseJson);
                        return null;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogWarning("Gemini model {Model} timed out (attempt {Attempt}/{TotalAttempts}).", model, attempt + 1, maxRetries + 1);
                        if (attempt < maxRetries)
                        {
                            await Task.Delay(1000 * (attempt + 1), cancellationToken);
                            continue;
                        }

                        attemptErrors.Add($"{model}: timed out");
                        _lastErrorMessage = string.Join(" | ", attemptErrors);
                        if (i >= candidateModels.Length - 1)
                        {
                            return null;
                        }
                        break;
                    }
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastErrorMessage = "Failed to reach Gemini API (" + ex.GetType().Name + ").";
            _logger.LogWarning(ex, "Failed to call Gemini API; falling back to deterministic local engine.");
            return null;
        }
    }

    private static string? ExtractGoogleErrorDetail(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out var errEl)
                && errEl.ValueKind == JsonValueKind.Object
                && errEl.TryGetProperty("message", out var msgEl)
                && msgEl.ValueKind == JsonValueKind.String)
            {
                var msg = msgEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    return msg.Length <= 220 ? msg : msg[..220] + "...";
                }
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON error bodies
        }
        return null;
    }
}

namespace BuildZync.Application.Features.AiServices;

public sealed record GeminiInlineMedia(string MimeType, string Base64Data);

public interface IGeminiApiClient
{
    bool IsConfigured { get; }

    string ModelId { get; }

    string? LastErrorMessage => null;

    Task<string?> GenerateContentAsync(
        string prompt,
        string? systemInstruction = null,
        string? audioBase64 = null,
        string? audioMimeType = null,
        CancellationToken cancellationToken = default);

    Task<string?> GenerateContentAsync(
        string prompt,
        string? systemInstruction,
        string? audioBase64,
        string? audioMimeType,
        IReadOnlyList<GeminiInlineMedia>? mediaAttachments,
        CancellationToken cancellationToken = default) =>
        GenerateContentAsync(prompt, systemInstruction, audioBase64, audioMimeType, cancellationToken);

    Task<string?> GenerateContentAsync(
        string prompt,
        string? systemInstruction,
        string? audioBase64,
        string? audioMimeType,
        IReadOnlyList<GeminiInlineMedia>? mediaAttachments,
        int? maxOutputTokens,
        CancellationToken cancellationToken = default) =>
        GenerateContentAsync(prompt, systemInstruction, audioBase64, audioMimeType, mediaAttachments, cancellationToken);
}

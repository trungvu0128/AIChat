using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace AIChat;

public sealed record SpeechSynthesisRequest(
    string Input,
    string? Model = null,
    string? Language = null);

public sealed record SpeechSynthesisResult(
    byte[] AudioBytes,
    string ContentType,
    string Model);

public interface ITextToSpeechClient
{
    Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken);
}

public sealed class GatewayTextToSpeechClient(
    HttpClient httpClient,
    Uri endpoint,
    string apiKey,
    string model = "edge-tts/vi-VN-HoaiMyNeural",
    TimeSpan? timeout = null,
    string? fallbackModel = "edge-tts/vi-VN-HoaiMyNeural") : ITextToSpeechClient
{
    private readonly TimeSpan requestTimeout = timeout ?? TimeSpan.FromSeconds(30);

    public string Model => model;
    public string? FallbackModel => fallbackModel;
    public Uri Endpoint => endpoint;

    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        SpeechSynthesisRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string input = CatalogData.Clean(request.Input)
            ?? throw new ArgumentException("Input text is required.", nameof(request));
        string effectiveModel = CatalogData.Clean(request.Model) ?? model;

        try
        {
            return await SendSynthesizeAsync(input, effectiveModel, request.Language, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && (ex is HttpRequestException or InvalidDataException)
            && CatalogData.Clean(fallbackModel) is { } fallback
            && !string.Equals(fallback, effectiveModel, StringComparison.OrdinalIgnoreCase))
        {
            return await SendSynthesizeAsync(input, fallback, request.Language, cancellationToken);
        }
    }

    private async Task<SpeechSynthesisResult> SendSynthesizeAsync(
        string input, string effectiveModel, string? language, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(requestTimeout);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new SpeechPayload(
                effectiveModel,
                input,
                CatalogData.Clean(language)))
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        response.EnsureSuccessStatusCode();

        byte[] audioBytes = await response.Content.ReadAsByteArrayAsync(linked.Token);
        if (audioBytes.Length == 0)
            throw new InvalidDataException("Gateway returned an empty audio payload.");

        string contentType = response.Content.Headers.ContentType?.MediaType ?? "audio/mpeg";
        return new SpeechSynthesisResult(audioBytes, contentType, effectiveModel);
    }

    public static GatewayTextToSpeechClient? TryCreate(HttpClient httpClient)
    {
        if (string.Equals(AppSettings.Get("Tts:Enabled", "AICHAT_TTS_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
            return null;

        string? configuredEndpoint = AppSettings.Get("Tts:Endpoint", "AICHAT_TTS_ENDPOINT");
        Uri endpoint = !string.IsNullOrWhiteSpace(configuredEndpoint)
            ? new Uri(configuredEndpoint.Trim())
            : new Uri(ChatClientFactory.Endpoint.ToString().TrimEnd('/') + "/audio/speech");

        string model = CatalogData.Clean(AppSettings.Get("Tts:Model", "AICHAT_TTS_MODEL")) ?? "edge-tts/vi-VN-HoaiMyNeural";
        string? rawFallback = AppSettings.Get("Tts:FallbackModel", "AICHAT_TTS_FALLBACK_MODEL");
        string? fallbackModel = string.Equals(rawFallback?.Trim(), "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : CatalogData.Clean(rawFallback) ?? "edge-tts/vi-VN-HoaiMyNeural";
        string apiKey = AppSettings.Get("Tts:ApiKey", "AICHAT_TTS_API_KEY")
            ?? AppSettings.Get("Stt:ApiKey", "AICHAT_STT_API_KEY")
            ?? AppSettings.Get("Chat:ApiKey", "AICHAT_API_KEY", "OpenAIKey")
            ?? "local";

        string timeoutRaw = AppSettings.Get("Tts:TimeoutSeconds", "AICHAT_TTS_TIMEOUT_SECONDS") ?? "30";
        if (!int.TryParse(timeoutRaw, out int timeoutSeconds) || timeoutSeconds is < 1 or > 120)
            throw new InvalidOperationException("Tts:TimeoutSeconds must be between 1 and 120.");

        return new GatewayTextToSpeechClient(
            httpClient,
            endpoint,
            apiKey.Trim(),
            model,
            TimeSpan.FromSeconds(timeoutSeconds),
            fallbackModel);
    }

    private sealed record SpeechPayload(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("language"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language);
}

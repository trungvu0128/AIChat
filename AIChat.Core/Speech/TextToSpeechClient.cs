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
    string? fallbackModel = "edge-tts/vi-VN-HoaiMyNeural",
    string? englishModel = null) : ITextToSpeechClient
{
    private readonly TimeSpan requestTimeout = timeout ?? TimeSpan.FromSeconds(30);

    public string Model => model;
    public string? FallbackModel => fallbackModel;
    public string? EnglishModel => englishModel;
    public Uri Endpoint => endpoint;

    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        SpeechSynthesisRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string input = CatalogData.Clean(request.Input)
            ?? throw new ArgumentException("Input text is required.", nameof(request));
        string effectiveModel = CatalogData.Clean(request.Model) ?? model;
        string? requestLanguage = CatalogData.Clean(request.Language);
        if (string.Equals(requestLanguage, "auto", StringComparison.OrdinalIgnoreCase))
            requestLanguage = null;

        string? effectiveLanguage = requestLanguage;
        bool isVietnamese = ContainsVietnameseDiacritics(input);
        bool isAutoEnglish = false;

        if (isVietnamese)
        {
            effectiveLanguage = "vi";
            if (IsEnglishVoiceModel(effectiveModel))
            {
                effectiveModel = !IsEnglishVoiceModel(model)
                    ? model
                    : (CatalogData.Clean(fallbackModel) is { } fb && !IsEnglishVoiceModel(fb)
                        ? fb
                        : "edge-tts/vi-VN-HoaiMyNeural");
            }
        }
        else if (!string.Equals(effectiveLanguage, "vi", StringComparison.OrdinalIgnoreCase)
            && CatalogData.Clean(englishModel) is { } enModel
            && !IsEnglishVoiceModel(effectiveModel)
            && IsLikelyEnglish(input))
        {
            effectiveModel = enModel;
            isAutoEnglish = true;
            effectiveLanguage ??= "en";
        }

        try
        {
            return await SendSynthesizeAsync(input, effectiveModel, effectiveLanguage, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && (ex is HttpRequestException or InvalidDataException)
            && ResolveFallbackModel(isAutoEnglish, isVietnamese, effectiveModel) is { } fallback)
        {
            return await SendSynthesizeAsync(input, fallback, effectiveLanguage, cancellationToken);
        }
    }

    private string? ResolveFallbackModel(bool isAutoEnglish, bool isVietnamese, string failedModel)
    {
        if (isAutoEnglish && !string.Equals(failedModel, "edge-tts/en-US-AriaNeural", StringComparison.OrdinalIgnoreCase))
            return "edge-tts/en-US-AriaNeural";
        if (CatalogData.Clean(fallbackModel) is { } fallback
            && !string.Equals(fallback, failedModel, StringComparison.OrdinalIgnoreCase)
            && !(isVietnamese && IsEnglishVoiceModel(fallback)))
            return fallback;
        if (isVietnamese && !string.Equals(failedModel, "edge-tts/vi-VN-HoaiMyNeural", StringComparison.OrdinalIgnoreCase))
            return "edge-tts/vi-VN-HoaiMyNeural";
        return null;
    }

    private static bool IsEnglishVoiceModel(string voiceModel) =>
        voiceModel.Contains("kokoro", StringComparison.OrdinalIgnoreCase)
        || voiceModel.Contains("/en-", StringComparison.OrdinalIgnoreCase);

    public static bool ContainsVietnameseDiacritics(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (char c in text)
        {
            if ((c >= '\u00C0' && c <= '\u024F') || (c >= '\u1E00' && c <= '\u1EFF'))
                return true;
        }
        return false;
    }

    public static bool IsLikelyEnglish(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int asciiLetters = 0;
        foreach (char c in text)
        {
            // Any Vietnamese diacritic or non-ASCII letter immediately means non-pure-English.
            if (c > 127 && char.IsLetter(c)) return false;
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) asciiLetters++;
        }
        return asciiLetters >= 3;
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

        string? rawEnglish = AppSettings.Get("Tts:EnglishModel", "AICHAT_TTS_ENGLISH_MODEL");
        string? englishModel = string.Equals(rawEnglish?.Trim(), "none", StringComparison.OrdinalIgnoreCase)
            ? null
            : CatalogData.Clean(rawEnglish)
                ?? (model.Contains("vieneu", StringComparison.OrdinalIgnoreCase) ? "edge-tts/en-US-AriaNeural" : null);

        return new GatewayTextToSpeechClient(
            httpClient,
            endpoint,
            apiKey.Trim(),
            model,
            TimeSpan.FromSeconds(timeoutSeconds),
            fallbackModel,
            englishModel);
    }

    private sealed record SpeechPayload(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("language"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language);
}

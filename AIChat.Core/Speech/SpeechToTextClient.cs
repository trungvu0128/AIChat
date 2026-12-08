using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIChat;

public sealed record SpeechTranscriptionRequest(
    Stream AudioStream,
    string FileName,
    string? ContentType = null,
    string? Language = null,
    string? Prompt = null);

public sealed record SpeechTranscriptionResult(string Text, string? Model = null, string? Language = null);

public interface ISpeechToTextClient
{
    Task<SpeechTranscriptionResult> TranscribeAsync(SpeechTranscriptionRequest request, CancellationToken cancellationToken);
}

public static class SpeechAudioValidation
{
    public const long MaxBytes = 25 * 1024 * 1024;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".mp4", ".mpeg", ".mpga", ".m4a", ".wav", ".webm", ".ogg", ".flac", ".opus"
    };

    public static bool IsSupported(string? fileName, string? contentType, long length)
    {
        if (length is <= 0 or > MaxBytes) return false;

        string ext = Path.GetExtension(fileName?.Trim() ?? "");
        bool validExtension = SupportedExtensions.Contains(ext);
        if (string.IsNullOrWhiteSpace(contentType))
            return validExtension;

        string mime = contentType.Split(';', 2)[0].Trim();
        if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("video/webm", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("video/mp4", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("application/ogg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return mime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) && validExtension;
    }
}

public sealed class GatewaySpeechToTextClient(
    HttpClient httpClient,
    Uri endpoint,
    string apiKey,
    string model = "deepgram/nova-3",
    string? defaultLanguage = "vi",
    TimeSpan? timeout = null,
    Uri? fallbackEndpoint = null,
    string? fallbackApiKey = null,
    string? fallbackModel = null) : ISpeechToTextClient
{
    private readonly TimeSpan requestTimeout = timeout ?? TimeSpan.FromSeconds(45);

    public string Model => model;
    public Uri Endpoint => endpoint;
    public string? DefaultLanguage => defaultLanguage;

    public async Task<SpeechTranscriptionResult> TranscribeAsync(
        SpeechTranscriptionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.AudioStream);

        string fileName = string.IsNullOrWhiteSpace(request.FileName) ? "audio.webm" : Path.GetFileName(request.FileName.Trim());
        string? language = CatalogData.Clean(request.Language) ?? defaultLanguage;
        if (string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            language = null;

        using var buffer = new MemoryStream();
        await request.AudioStream.CopyToAsync(buffer, cancellationToken);
        byte[] audioBytes = buffer.ToArray();

        try
        {
            return await SendTranscribeAsync(
                endpoint, apiKey, model, audioBytes, fileName, request.ContentType, language, request.Prompt, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && (ex is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
            && fallbackEndpoint is not null
            && (fallbackEndpoint != endpoint
                || !string.Equals(CatalogData.Clean(fallbackModel) ?? "groq/whisper-large-v3-turbo", model, StringComparison.OrdinalIgnoreCase)))
        {
            string resolvedFallbackModel = CatalogData.Clean(fallbackModel) ?? "groq/whisper-large-v3-turbo";
            return await SendTranscribeAsync(
                fallbackEndpoint,
                fallbackApiKey ?? apiKey,
                resolvedFallbackModel,
                audioBytes,
                fileName,
                request.ContentType,
                language,
                request.Prompt,
                cancellationToken);
        }
    }

    private async Task<SpeechTranscriptionResult> SendTranscribeAsync(
        Uri targetEndpoint,
        string targetApiKey,
        string targetModel,
        byte[] audioBytes,
        string fileName,
        string? contentType,
        string? language,
        string? rawPrompt,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(requestTimeout);

        string boundary = Guid.NewGuid().ToString("N");
        using var form = new MultipartFormDataContent(boundary);
        form.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

        var fileContent = new ByteArrayContent(audioBytes);
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            string mime = contentType.Split(';', 2)[0].Trim();
            if (MediaTypeHeaderValue.TryParse(mime, out var parsedType))
                fileContent.Headers.ContentType = parsedType;
        }
        string safeFileName = fileName.Replace("\"", "", StringComparison.Ordinal);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"file\"",
            FileName = $"\"{safeFileName}\""
        };
        form.Add(fileContent);

        AddTextField(form, "model", targetModel);
        AddTextField(form, "response_format", "json");

        if (!string.IsNullOrWhiteSpace(language))
            AddTextField(form, "language", language);

        if (CatalogData.Clean(rawPrompt) is { } prompt)
            AddTextField(form, "prompt", prompt);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, targetEndpoint) { Content = form };
        if (!string.IsNullOrWhiteSpace(targetApiKey))
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetApiKey);

        using var response = await httpClient.SendAsync(httpRequest, linked.Token);
        if (!response.IsSuccessStatusCode)
        {
            string body = "";
            try { body = await response.Content.ReadAsStringAsync(linked.Token); } catch { }
            string snippet = body.Length > 240 ? body[..240] : body;
            throw new HttpRequestException(
                $"STT gateway returned {(int)response.StatusCode} for {targetModel}: {snippet}",
                null,
                response.StatusCode);
        }

        var payload = await response.Content.ReadFromJsonAsync<TranscriptionPayload>(linked.Token)
            ?? throw new InvalidDataException("Gateway returned an empty transcription payload.");

        string text = payload.Text?.Trim() ?? "";
        if (IsKnownSilenceHallucination(text))
            text = "";

        return new SpeechTranscriptionResult(
            text,
            targetModel,
            CatalogData.Clean(payload.Language) ?? language);
    }

    private static bool IsKnownSilenceHallucination(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string lower = text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        return lower.Contains("ghiền mì gõ", StringComparison.Ordinal)
            || lower.Contains("subscribe cho kênh", StringComparison.Ordinal)
            || lower.Contains("để không bỏ lỡ những video", StringComparison.Ordinal)
            || lower is "thank you" or "thank you for watching" or "thanks for watching" or "bye";
    }

    private static void AddTextField(MultipartFormDataContent form, string name, string value)
    {
        var content = new StringContent(value);
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\""
        };
        form.Add(content);
    }

    public static GatewaySpeechToTextClient? TryCreate(HttpClient httpClient)
    {
        if (string.Equals(AppSettings.Get("Stt:Enabled", "AICHAT_STT_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
            return null;

        string? configuredEndpoint = AppSettings.Get("Stt:Endpoint", "AICHAT_STT_ENDPOINT");
        Uri gatewaySttEndpoint = new(ChatClientFactory.Endpoint.ToString().TrimEnd('/') + "/audio/transcriptions");
        Uri endpoint = !string.IsNullOrWhiteSpace(configuredEndpoint)
            ? new Uri(configuredEndpoint.Trim())
            : gatewaySttEndpoint;

        string model = CatalogData.Clean(AppSettings.Get("Stt:Model", "AICHAT_STT_MODEL")) ?? "deepgram/nova-3";
        string? defaultLanguage = CatalogData.Clean(AppSettings.Get("Stt:Language", "AICHAT_STT_LANGUAGE")) ?? "vi";
        string gatewayApiKey = AppSettings.Get("Chat:ApiKey", "AICHAT_API_KEY", "OpenAIKey") ?? "local";
        bool usingCustomEndpoint = endpoint != gatewaySttEndpoint;
        string apiKey = usingCustomEndpoint
            ? (AppSettings.Get("Stt:ApiKey", "AICHAT_STT_API_KEY", "AICHAT_STT_KEY")
                ?? AppSettings.Get("WebSearch:ApiKey", "AICHAT_WEB_SEARCH_API_KEY")
                ?? gatewayApiKey)
            : gatewayApiKey;

        string? rawFallback = AppSettings.Get("Stt:FallbackModel", "AICHAT_STT_FALLBACK_MODEL");
        string fallbackModel = CatalogData.Clean(rawFallback) ?? "groq/whisper-large-v3-turbo";
        bool fallbackDisabled = string.Equals(rawFallback?.Trim(), "none", StringComparison.OrdinalIgnoreCase);
        Uri? fallbackEndpoint = !fallbackDisabled
            && (usingCustomEndpoint || !string.Equals(fallbackModel, model, StringComparison.OrdinalIgnoreCase))
            ? gatewaySttEndpoint
            : null;

        string timeoutRaw = AppSettings.Get("Stt:TimeoutSeconds", "AICHAT_STT_TIMEOUT_SECONDS") ?? "45";
        if (!int.TryParse(timeoutRaw, out int timeoutSeconds) || timeoutSeconds is < 1 or > 120)
            throw new InvalidOperationException("Stt:TimeoutSeconds must be between 1 and 120.");

        return new GatewaySpeechToTextClient(
            httpClient,
            endpoint,
            apiKey.Trim(),
            model,
            defaultLanguage,
            TimeSpan.FromSeconds(timeoutSeconds),
            fallbackEndpoint,
            gatewayApiKey.Trim(),
            fallbackModel);
    }

    private sealed record TranscriptionPayload(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("language")] string? Language = null);
}

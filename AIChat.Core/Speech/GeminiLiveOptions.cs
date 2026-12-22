using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIChat;

public sealed record GeminiLiveModelOption(
    string Id,
    string DisplayName,
    string Description,
    bool IsPreset = false,
    bool SupportsBidi = true);

public sealed record GeminiLiveVoiceOption(
    string Name,
    string Label,
    string Description);

public sealed record GeminiLiveStartConfig(
    string? Model = null,
    string? Voice = null,
    string? Language = null,
    double? Temperature = null,
    string? VadSensitivity = null,
    bool InputTranscription = true,
    bool OutputTranscription = true,
    string? SystemInstruction = null,
    bool UseShopPrompt = false,
    string? Channel = null,
    string? SiteKey = null);

public sealed partial class GeminiLiveOptions
{
    public const string DefaultLiveEndpoint =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    public const string DefaultModelsEndpoint =
        "https://generativelanguage.googleapis.com/v1beta/models";

    public const string FallbackDefaultModel = "gemini-live-1";
    public const string FallbackDefaultVoice = "Puck";
    public const int FallbackMaxSessionMinutes = 15;
    public const int MaxSystemInstructionChars = 6000;

    public static readonly IReadOnlyList<GeminiLiveModelOption> PresetModels =
    [
        new("gemini-live-1", "Gemini Live 1", "Khuyên dùng · Hội thoại giọng nói thời gian thực, hỗ trợ 70+ ngôn ngữ (gồm VI/EN)", IsPreset: true),
        new("gemini-4-live", "Gemini 4 Live", "Model audio thời gian thực hợp nhất mới nhất, phản hồi nhanh & thông minh", IsPreset: true),
        new("gemini-2.5-flash-native-audio-preview-12-2025", "Gemini 2.5 Flash Native Audio", "Native audio độ trễ thấp, phù hợp giọng nói tự nhiên", IsPreset: true)
    ];

    public static readonly IReadOnlyList<GeminiLiveVoiceOption> PrebuiltVoices =
    [
        new("Puck", "Puck", "Tự nhiên, năng động (mặc định)"),
        new("Aoede", "Aoede", "Nữ, nhẹ nhàng, dễ nghe"),
        new("Kore", "Kore", "Nữ, rõ ràng, chuyên nghiệp"),
        new("Charon", "Charon", "Nam, trầm ấm, điềm tĩnh"),
        new("Fenrir", "Fenrir", "Nam, khỏe khoắn, dứt khoát"),
        new("Fola", "Fola", "Cân bằng, tự nhiên (Gemini Live)"),
        new("Orus", "Orus", "Nam, ấm, chững chạc"),
        new("Zephyr", "Zephyr", "Tươi sáng, thân thiện")
    ];

    private static readonly HashSet<string> KnownVoices = new(
        PrebuiltVoices.Select(v => v.Name),
        StringComparer.OrdinalIgnoreCase);

    public string? ApiKey { get; init; }
    public string LiveEndpoint { get; init; } = DefaultLiveEndpoint;
    public string ModelsEndpoint { get; init; } = DefaultModelsEndpoint;
    public string DefaultModel { get; init; } = FallbackDefaultModel;
    public string DefaultVoice { get; init; } = FallbackDefaultVoice;
    public int MaxSessionMinutes { get; init; } = FallbackMaxSessionMinutes;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    public static GeminiLiveOptions FromSettings()
    {
        string? apiKey = CatalogData.Clean(AppSettings.Get("GeminiLive:ApiKey", "AICHAT_GEMINI_API_KEY", "GEMINI_API_KEY"));
        string? liveEndpoint = CatalogData.Clean(AppSettings.Get("GeminiLive:Endpoint", "AICHAT_GEMINI_LIVE_ENDPOINT"));
        string? modelsEndpoint = CatalogData.Clean(AppSettings.Get("GeminiLive:ModelsEndpoint", "AICHAT_GEMINI_MODELS_ENDPOINT"));
        string? defaultModel = NormalizeModelId(AppSettings.Get("GeminiLive:DefaultModel", "AICHAT_GEMINI_LIVE_MODEL"));
        string? defaultVoice = AppSettings.Get("GeminiLive:DefaultVoice", "AICHAT_GEMINI_LIVE_VOICE");

        int maxMinutes = FallbackMaxSessionMinutes;
        if (int.TryParse(AppSettings.Get("GeminiLive:MaxSessionMinutes", "AICHAT_GEMINI_LIVE_MAX_SESSION_MINUTES"), out int parsed) && parsed > 0)
            maxMinutes = Math.Clamp(parsed, 1, 60);

        return new GeminiLiveOptions
        {
            ApiKey = apiKey,
            LiveEndpoint = liveEndpoint ?? DefaultLiveEndpoint,
            ModelsEndpoint = (modelsEndpoint ?? DefaultModelsEndpoint).TrimEnd('/'),
            DefaultModel = IsValidModelId(defaultModel) ? defaultModel! : FallbackDefaultModel,
            DefaultVoice = NormalizeVoice(defaultVoice, FallbackDefaultVoice),
            MaxSessionMinutes = maxMinutes
        };
    }

    public static string? NormalizeModelId(string? raw)
    {
        string? clean = CatalogData.Clean(raw);
        if (clean is null) return null;
        if (clean.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            clean = clean["models/".Length..].Trim();
        return clean.Length == 0 ? null : clean;
    }

    public static bool IsValidModelId(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId)
        && modelId.Length <= 120
        && ModelIdRegex().IsMatch(modelId);

    public static string NormalizeVoice(string? raw, string fallback = FallbackDefaultVoice)
    {
        string? clean = CatalogData.Clean(raw);
        if (clean is null) return fallback;
        foreach (string v in KnownVoices)
        {
            if (string.Equals(v, clean, StringComparison.OrdinalIgnoreCase))
                return v;
        }
        return VoiceNameRegex().IsMatch(clean) && clean.Length <= 64 ? clean : fallback;
    }

    public static double NormalizeTemperature(double? raw)
    {
        if (raw is not { } value || double.IsNaN(value) || double.IsInfinity(value))
            return 0.7;
        return Math.Round(Math.Clamp(value, 0.0, 2.0), 2);
    }

    public static string NormalizeLanguage(string? raw)
    {
        string key = (raw ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "vi" or "vi-vn" => "vi",
            "en" or "en-us" or "en-gb" => "en",
            _ => "auto"
        };
    }

    public static string NormalizeVadSensitivity(string? raw)
    {
        string key = (raw ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            "low" => "low",
            "high" => "high",
            _ => "medium"
        };
    }

    public Uri BuildWebSocketUri()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Chưa cấu hình AICHAT_GEMINI_API_KEY.");

        string separator = LiveEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return new Uri($"{LiveEndpoint}{separator}key={Uri.EscapeDataString(ApiKey)}");
    }

    public string BuildSetupPayload(
        GeminiLiveStartConfig config,
        string? resolvedBasePrompt = null)
    {
        string? requestedModel = NormalizeModelId(config.Model);
        string modelId = IsValidModelId(requestedModel) ? requestedModel! : DefaultModel;
        string voice = NormalizeVoice(config.Voice, DefaultVoice);
        double temperature = NormalizeTemperature(config.Temperature);
        string language = NormalizeLanguage(config.Language);
        string vad = NormalizeVadSensitivity(config.VadSensitivity);

        var generationConfig = new JsonObject
        {
            ["responseModalities"] = new JsonArray("AUDIO"),
            ["temperature"] = temperature,
            ["speechConfig"] = new JsonObject
            {
                ["voiceConfig"] = new JsonObject
                {
                    ["prebuiltVoiceConfig"] = new JsonObject
                    {
                        ["voiceName"] = voice
                    }
                }
            }
        };

        var setup = new JsonObject
        {
            ["model"] = $"models/{modelId}",
            ["generationConfig"] = generationConfig
        };

        if (config.InputTranscription)
            setup["inputAudioTranscription"] = new JsonObject();

        if (config.OutputTranscription)
            setup["outputAudioTranscription"] = new JsonObject();

        if (vad is "low" or "high")
        {
            string startSens = vad == "high" ? "START_SENSITIVITY_HIGH" : "START_SENSITIVITY_LOW";
            string endSens = vad == "high" ? "END_SENSITIVITY_HIGH" : "END_SENSITIVITY_LOW";
            setup["realtimeInputConfig"] = new JsonObject
            {
                ["automaticActivityDetection"] = new JsonObject
                {
                    ["startOfSpeechSensitivity"] = startSens,
                    ["endOfSpeechSensitivity"] = endSens
                }
            };
        }

        string instruction = BuildSystemInstruction(resolvedBasePrompt, config.SystemInstruction, language);
        if (!string.IsNullOrWhiteSpace(instruction))
        {
            setup["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = instruction }
                }
            };
        }

        var root = new JsonObject
        {
            ["setup"] = setup
        };
        return root.ToJsonString();
    }

    internal static string BuildSystemInstruction(string? basePrompt, string? userInstruction, string language)
    {
        var parts = new List<string>(3);

        string langDirective = language switch
        {
            "vi" => "Hãy luôn trò chuyện tự nhiên, ngắn gọn, dễ nghe bằng tiếng Việt trừ khi người dùng chủ động chuyển ngôn ngữ.",
            "en" => "Respond naturally and concisely in spoken English unless the user switches languages.",
            _ => "Tự động trả lời cùng ngôn ngữ người dùng đang nói (ưu tiên tiếng Việt hoặc tiếng Anh), giữ câu trả lời ngắn gọn, tự nhiên như hội thoại giọng nói."
        };
        parts.Add(langDirective);

        string? cleanBase = CatalogData.Clean(basePrompt);
        if (cleanBase is not null)
            parts.Add(cleanBase);

        string? cleanUser = CatalogData.Clean(userInstruction);
        if (cleanUser is not null)
            parts.Add(cleanUser);

        string combined = string.Join("\n\n", parts);
        return combined.Length <= MaxSystemInstructionChars
            ? combined
            : combined[..MaxSystemInstructionChars];
    }

    public static string SanitizeErrorMessage(string? message, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Lỗi kết nối Google Gemini Live.";

        string sanitized = message;
        if (!string.IsNullOrWhiteSpace(apiKey))
            sanitized = sanitized.Replace(apiKey, "***", StringComparison.Ordinal);

        sanitized = ApiKeyQueryRegex().Replace(sanitized, "key=***");
        return sanitized.Length <= 300 ? sanitized : sanitized[..300];
    }

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,119}$")]
    private static partial Regex ModelIdRegex();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_-]{0,63}$")]
    private static partial Regex VoiceNameRegex();

    [GeneratedRegex(@"key=[^&\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKeyQueryRegex();
}

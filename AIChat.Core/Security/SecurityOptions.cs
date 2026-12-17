namespace AIChat;

/// <summary>
/// Centralized security and rate-limit settings read from appsettings, user secrets and environment variables.
/// </summary>
public sealed class SecurityOptions
{
    public string? AdminKey { get; init; }
    public string[] ServerOrigins { get; init; } = ["http://localhost:5074", "http://localhost:5173"];
    public bool TrustProxyHeaders { get; init; }
    public bool RateLimitEnabled { get; init; } = true;
    public int ChatPerMinutePerIp { get; init; } = 20;
    public int ChatPerMinutePerShop { get; init; } = 120;
    public int ExpensivePerMinutePerIp { get; init; } = 10;
    public int SttPerMinutePerIp { get; init; } = 30;
    public int TtsPerMinutePerIp { get; init; } = 60;
    public int AdminLoginPerWindow { get; init; } = 5;

    public bool AdminAuthEnabled => !string.IsNullOrWhiteSpace(AdminKey);

    public static SecurityOptions FromSettings()
    {
        string? origins = AppSettings.Get("Server:AllowedOrigins", "AICHAT_ALLOWED_ORIGINS");
        string[] serverOrigins = string.IsNullOrWhiteSpace(origins)
            ? ["http://localhost:5074", "http://localhost:5173"]
            : origins.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(OriginValidator.NormalizePattern)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        if (serverOrigins.Length == 0) serverOrigins = ["http://localhost:5074", "http://localhost:5173"];

        return new SecurityOptions
        {
            AdminKey = AppSettings.Get("Admin:Key", "AICHAT_ADMIN_KEY") is { } key && !string.IsNullOrWhiteSpace(key) ? key : null,
            ServerOrigins = serverOrigins,
            TrustProxyHeaders = ReadBool("Security:TrustProxyHeaders", "AICHAT_TRUST_PROXY_HEADERS", false),
            RateLimitEnabled = ReadBool("RateLimit:Enabled", "AICHAT_RATE_LIMIT_ENABLED", true),
            ChatPerMinutePerIp = ReadInt("RateLimit:ChatPerMinutePerIp", "AICHAT_RATE_LIMIT_CHAT_IP", 20),
            ChatPerMinutePerShop = ReadInt("RateLimit:ChatPerMinutePerShop", "AICHAT_RATE_LIMIT_CHAT_SHOP", 120),
            ExpensivePerMinutePerIp = ReadInt("RateLimit:ExpensivePerMinutePerIp", "AICHAT_RATE_LIMIT_EXPENSIVE_IP", 10),
            SttPerMinutePerIp = ReadInt("RateLimit:SttPerMinutePerIp", "AICHAT_RATE_LIMIT_STT_IP", 30),
            TtsPerMinutePerIp = ReadInt("RateLimit:TtsPerMinutePerIp", "AICHAT_RATE_LIMIT_TTS_IP", 60),
            AdminLoginPerWindow = ReadInt("RateLimit:AdminLoginPer5Min", "AICHAT_RATE_LIMIT_ADMIN_LOGIN", 5)
        };
    }

    private static bool ReadBool(string key, string alias, bool fallback)
    {
        string? value = AppSettings.Get(key, alias);
        return bool.TryParse(value, out bool parsed) ? parsed : fallback;
    }

    private static int ReadInt(string key, string alias, int fallback)
    {
        string? value = AppSettings.Get(key, alias);
        return int.TryParse(value, out int parsed) && parsed is >= 1 and <= 100_000 ? parsed : fallback;
    }
}

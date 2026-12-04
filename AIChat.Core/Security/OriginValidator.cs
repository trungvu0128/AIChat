using System.Text;

namespace AIChat;

/// <summary>
/// Validates request origins against server-wide and per-shop allow lists (exact or one-level wildcard subdomain).
/// </summary>
public static class OriginValidator
{
    /// <summary>Normalizes a concrete origin such as https://Shop.Knott.vn/path to https://shop.knott.vn.</summary>
    public static string? NormalizeOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        string host = uri.IdnHost.ToLowerInvariant();
        return uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : $"{uri.Scheme}://{host}:{uri.Port}";
    }

    /// <summary>Normalizes an allow-list pattern; supports https://*.example.com wildcard.</summary>
    public static string? NormalizePattern(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim();
        int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0) return null;
        string scheme = value[..schemeEnd].ToLowerInvariant();
        if (scheme is not ("http" or "https")) return null;

        string rest = value[(schemeEnd + 3)..];
        int slash = rest.IndexOfAny(['/', '?', '#']);
        if (slash >= 0) rest = rest[..slash];
        if (rest.Length == 0) return null;

        if (rest.StartsWith("*.", StringComparison.Ordinal))
        {
            string hostPort = rest[2..].ToLowerInvariant();
            if (hostPort.Length == 0 || hostPort.Contains('*') || hostPort.Contains('@')) return null;
            if (!Uri.TryCreate($"{scheme}://{hostPort}", UriKind.Absolute, out var wildcardUri)) return null;
            string host = wildcardUri.IdnHost.ToLowerInvariant();
            return wildcardUri.IsDefaultPort ? $"{scheme}://*.{host}" : $"{scheme}://*.{host}:{wildcardUri.Port}";
        }

        if (rest.Contains('*') || rest.Contains('@')) return null;
        return NormalizeOrigin($"{scheme}://{rest}");
    }

    public static bool MatchesPattern(string origin, string pattern)
    {
        string? normalizedOrigin = NormalizeOrigin(origin);
        string? normalizedPattern = NormalizePattern(pattern);
        if (normalizedOrigin is null || normalizedPattern is null) return false;

        int patternStar = normalizedPattern.IndexOf("://*.", StringComparison.Ordinal);
        if (patternStar < 0)
            return string.Equals(normalizedOrigin, normalizedPattern, StringComparison.OrdinalIgnoreCase);

        string patternScheme = normalizedPattern[..patternStar];
        string patternHostPort = normalizedPattern[(patternStar + 5)..];
        int schemeEnd = normalizedOrigin.IndexOf("://", StringComparison.Ordinal);
        string originScheme = normalizedOrigin[..schemeEnd];
        string originHostPort = normalizedOrigin[(schemeEnd + 3)..];
        if (!string.Equals(originScheme, patternScheme, StringComparison.OrdinalIgnoreCase)) return false;

        string suffix = "." + patternHostPort;
        if (!originHostPort.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
        string label = originHostPort[..^suffix.Length];
        return label.Length > 0 && !label.Contains('.') && !label.Contains(':');
    }

    /// <summary>
    /// Requests without an Origin header (same-origin GET, curl, server-to-server) are allowed.
    /// A shop with an empty allow list is open; otherwise only listed origins or server origins pass.
    /// </summary>
    public static bool IsOriginAllowed(string? origin, IReadOnlyList<string> serverOrigins, IReadOnlyList<string>? shopAllowedOrigins)
    {
        if (string.IsNullOrWhiteSpace(origin)) return true;
        string? normalized = NormalizeOrigin(origin);
        if (normalized is null) return false;

        foreach (string serverOrigin in serverOrigins)
        {
            if (MatchesPattern(normalized, serverOrigin)) return true;
        }

        if (shopAllowedOrigins is null || shopAllowedOrigins.Count == 0) return true;
        return shopAllowedOrigins.Any(pattern => MatchesPattern(normalized, pattern));
    }

    public static bool IsServerOrigin(string? origin, IReadOnlyList<string> serverOrigins)
    {
        if (string.IsNullOrWhiteSpace(origin)) return true;
        string? normalized = NormalizeOrigin(origin);
        return normalized is not null && serverOrigins.Any(pattern => MatchesPattern(normalized, pattern));
    }

    public static string BuildFrameAncestors(IReadOnlyList<string> serverOrigins, IReadOnlyList<string>? shopAllowedOrigins)
    {
        if (shopAllowedOrigins is null || shopAllowedOrigins.Count == 0)
            return "frame-ancestors *";

        var builder = new StringBuilder("frame-ancestors 'self'");
        foreach (string origin in serverOrigins.Concat(shopAllowedOrigins).Distinct(StringComparer.OrdinalIgnoreCase))
            builder.Append(' ').Append(origin);
        return builder.ToString();
    }
}

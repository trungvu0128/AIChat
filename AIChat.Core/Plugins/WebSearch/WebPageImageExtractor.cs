using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AIChat;

public interface IWebImageExtractor
{
    Task<string?> ExtractAsync(string pageUrl, CancellationToken cancellationToken);
}

public sealed partial class WebPageImageExtractor : IWebImageExtractor, IDisposable
{
    private const int MaxHtmlBytes = 65_536;
    private static readonly TimeSpan PerPageTimeout = TimeSpan.FromSeconds(3);
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;

    public WebPageImageExtractor()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All
        };
        httpClient = new HttpClient(handler);
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; AIChatStudio/1.0)");
        ownsClient = true;
    }

    internal WebPageImageExtractor(HttpClient httpClient)
    {
        this.httpClient = httpClient;
        ownsClient = false;
    }

    public async Task<string?> ExtractAsync(string pageUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var currentUri)) return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(PerPageTimeout);
        var token = linked.Token;

        for (int redirect = 0; redirect <= 2; redirect++)
        {
            if (!await IsSafePublicUriAsync(currentUri, token)) return null;

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308
                && response.Headers.Location is { } location)
            {
                if (!Uri.TryCreate(currentUri, location, out var nextUri)) return null;
                currentUri = nextUri;
                continue;
            }

            if (!response.IsSuccessStatusCode) return null;
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null
                && !mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
                && !mediaType.StartsWith("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            byte[] buffer = new byte[MaxHtmlBytes];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), token);
                if (read == 0) break;
                totalRead += read;
            }
            if (totalRead == 0) return null;

            string html = Encoding.UTF8.GetString(buffer, 0, totalRead);
            return ExtractImageUrlFromHtml(html, currentUri);
        }

        return null;
    }

    public static string? ExtractImageUrlFromHtml(string html, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        string? ogSecure = null;
        string? ogImage = null;
        string? twitterImage = null;
        string? twitterImageSrc = null;
        string? linkImage = null;

        foreach (Match match in MetaTagRegex().Matches(html))
        {
            string tag = match.Value;
            string? key = ExtractAttribute(tag, "property") ?? ExtractAttribute(tag, "name");
            string? content = ExtractAttribute(tag, "content");
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(content)) continue;

            if (key.Equals("og:image:secure_url", StringComparison.OrdinalIgnoreCase))
                ogSecure ??= ResolveValidImageUrl(content, baseUri);
            else if (key.Equals("og:image", StringComparison.OrdinalIgnoreCase))
                ogImage ??= ResolveValidImageUrl(content, baseUri);
            else if (key.Equals("twitter:image", StringComparison.OrdinalIgnoreCase))
                twitterImage ??= ResolveValidImageUrl(content, baseUri);
            else if (key.Equals("twitter:image:src", StringComparison.OrdinalIgnoreCase))
                twitterImageSrc ??= ResolveValidImageUrl(content, baseUri);
        }

        if (ogSecure is not null) return ogSecure;
        if (ogImage is not null) return ogImage;
        if (twitterImage is not null) return twitterImage;
        if (twitterImageSrc is not null) return twitterImageSrc;

        foreach (Match match in LinkTagRegex().Matches(html))
        {
            string tag = match.Value;
            string? rel = ExtractAttribute(tag, "rel");
            string? href = ExtractAttribute(tag, "href");
            if (rel is not null && rel.Equals("image_src", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(href))
            {
                linkImage ??= ResolveValidImageUrl(href, baseUri);
                if (linkImage is not null) return linkImage;
            }
        }

        return null;
    }

    private static string? ResolveValidImageUrl(string rawValue, Uri baseUri)
    {
        string decoded = WebUtility.HtmlDecode(rawValue).Trim();
        if (string.IsNullOrWhiteSpace(decoded)) return null;
        if (!Uri.TryCreate(baseUri, decoded, out var resolved)) return null;
        string url = resolved.ToString();
        if (!CatalogData.IsHttpUrl(url)) return null;
        if (IsLikelyTrackingOrIcon(resolved.AbsolutePath)) return null;
        return url;
    }

    private static bool IsLikelyTrackingOrIcon(string path) =>
        path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
        || path.Contains("favicon", StringComparison.OrdinalIgnoreCase)
        || path.Contains("1x1", StringComparison.OrdinalIgnoreCase)
        || path.Contains("spacer", StringComparison.OrdinalIgnoreCase)
        || path.Contains("pixel", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractAttribute(string tag, string attributeName)
    {
        var match = Regex.Match(
            tag,
            $@"\b{Regex.Escape(attributeName)}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        for (int i = 1; i <= 3; i++)
        {
            if (match.Groups[i].Success) return match.Groups[i].Value;
        }
        return null;
    }

    internal static async Task<bool> IsSafePublicUriAsync(Uri uri, CancellationToken token)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host))
            return false;

        string host = uri.DnsSafeHost;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var literalIp))
            return IsPublicIpAddress(literalIp);

        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, token);
            return addresses.Length > 0 && addresses.All(IsPublicIpAddress);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPublicIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address)) return false;

        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            if (bytes[0] == 0) return false;
            if (bytes[0] == 10) return false;
            if (bytes[0] == 127) return false;
            if (bytes[0] == 169 && bytes[1] == 254) return false;
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return false;
            if (bytes[0] == 192 && bytes[1] == 168) return false;
            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return false;
            if (bytes[0] >= 224) return false;
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
            if ((bytes[0] & 0xFE) == 0xFC) return false; // fc00::/7 ULA
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (ownsClient) httpClient.Dispose();
    }

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkTagRegex();
}

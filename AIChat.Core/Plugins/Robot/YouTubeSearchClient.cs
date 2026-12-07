using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed record YouTubeVideoMatch(string VideoId, string Title, string WatchUrl, string EmbedUrl);
public sealed record YouTubeAudioStreamInfo(string Url, string? UserAgent, IReadOnlyDictionary<string, string>? Headers = null);

public interface IYouTubeSearchClient
{
    Task<YouTubeVideoMatch?> SearchFirstAsync(string query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<YouTubeVideoMatch>> SearchMatchesAsync(string query, int limit = 5, CancellationToken cancellationToken = default);
    Task<YouTubeAudioStreamInfo?> ResolveAudioStreamAsync(string videoId, CancellationToken cancellationToken = default);
    void InvalidateAudioUrl(string videoId);
}

public sealed partial class YouTubeSearchClient(HttpClient httpClient, ILogger<YouTubeSearchClient>? logger = null) : IYouTubeSearchClient
{
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan YtDlpTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan AudioUrlCacheTtl = TimeSpan.FromMinutes(20);

    private readonly ConcurrentDictionary<string, (YouTubeAudioStreamInfo Info, DateTimeOffset ExpiresAt)> audioUrlCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<YouTubeAudioStreamInfo?>> inflightResolutions = new(StringComparer.Ordinal);

    public async Task<YouTubeVideoMatch?> SearchFirstAsync(string query, CancellationToken cancellationToken = default)
    {
        var matches = await SearchMatchesAsync(query, 1, cancellationToken);
        return matches.Count > 0 ? matches[0] : null;
    }

    public async Task<IReadOnlyList<YouTubeVideoMatch>> SearchMatchesAsync(string query, int limit = 5, CancellationToken cancellationToken = default)
    {
        string cleanQuery = CatalogData.Clean(query) ?? "";
        if (cleanQuery.Length == 0) return [];
        int maxCount = Math.Clamp(limit, 1, 8);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(SearchTimeout);

        try
        {
            var url = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(cleanQuery)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            request.Headers.TryAddWithoutValidation("Accept-Language", "vi-VN,vi;q=0.9,en-US;q=0.8,en;q=0.7");

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token);
            if (!response.IsSuccessStatusCode) return [];

            string html = await response.Content.ReadAsStringAsync(linked.Token);
            if (string.IsNullOrWhiteSpace(html)) return [];

            var results = new List<YouTubeVideoMatch>(maxCount);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (Match match in VideoRendererRegex().Matches(html))
            {
                string vid = match.Groups[1].Value;
                if (!seen.Add(vid)) continue;
                string title = CatalogData.Clean(DecodeJsonString(match.Groups[2].Value)) ?? cleanQuery;
                results.Add(new YouTubeVideoMatch(
                    vid,
                    title,
                    $"https://www.youtube.com/watch?v={vid}",
                    $"https://www.youtube.com/embed/{vid}?autoplay=1&rel=0&enablejsapi=1"));
                if (results.Count >= maxCount) break;
            }

            if (results.Count == 0)
            {
                var fallbackMatch = VideoIdFallbackRegex().Match(html);
                if (fallbackMatch.Success)
                {
                    string vid = fallbackMatch.Groups[1].Value;
                    results.Add(new YouTubeVideoMatch(
                        vid,
                        cleanQuery,
                        $"https://www.youtube.com/watch?v={vid}",
                        $"https://www.youtube.com/embed/{vid}?autoplay=1&rel=0&enablejsapi=1"));
                }
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    public Task<YouTubeAudioStreamInfo?> ResolveAudioStreamAsync(string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !VideoIdExactRegex().IsMatch(videoId))
            return Task.FromResult<YouTubeAudioStreamInfo?>(null);

        var now = DateTimeOffset.UtcNow;
        if (audioUrlCache.TryGetValue(videoId, out var cached) && cached.ExpiresAt > now)
            return Task.FromResult<YouTubeAudioStreamInfo?>(cached.Info);

        Task<YouTubeAudioStreamInfo?> inflight = inflightResolutions.GetOrAdd(videoId, ResolveCoreAsync);
        return cancellationToken.CanBeCanceled ? inflight.WaitAsync(cancellationToken) : inflight;
    }

    private async Task<YouTubeAudioStreamInfo?> ResolveCoreAsync(string videoId)
    {
        using var timeoutCts = new CancellationTokenSource(YtDlpTimeout);

        try
        {
            string tempRoot = Path.GetTempPath();
            string cacheDir = Path.Combine(tempRoot, "yt-dlp-cache");
            string denoDir = Environment.GetEnvironmentVariable("DENO_DIR") is { Length: > 0 } existingDeno
                ? existingDeno
                : Path.Combine(tempRoot, "deno-cache");

            var psi = new ProcessStartInfo("yt-dlp")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["DENO_DIR"] = denoDir;
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("-4");
            psi.ArgumentList.Add("--socket-timeout");
            psi.ArgumentList.Add("8");
            psi.ArgumentList.Add("--cache-dir");
            psi.ArgumentList.Add(cacheDir);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("bestaudio[ext=m4a]/bestaudio[ext=webm]/bestaudio");

            string? potUrl = CatalogData.Clean(AppSettings.Get("YouTube:PotUrl", "AICHAT_YTDLP_POT_URL"));
            if (!string.IsNullOrWhiteSpace(potUrl))
            {
                psi.ArgumentList.Add("--extractor-args");
                psi.ArgumentList.Add($"youtubepot-bgutilhttp:base_url={potUrl}");
            }

            string? cookiesPath = ResolveCookiesPath(tempRoot);
            if (!string.IsNullOrWhiteSpace(cookiesPath))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(cookiesPath);
            }

            string? proxy = CatalogData.Clean(AppSettings.Get("YouTube:Proxy", "AICHAT_YTDLP_PROXY"));
            if (!string.IsNullOrWhiteSpace(proxy))
            {
                psi.ArgumentList.Add("--proxy");
                psi.ArgumentList.Add(proxy);
            }

            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(http_headers)j");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(url)s");
            psi.ArgumentList.Add($"https://www.youtube.com/watch?v={videoId}");

            using var process = Process.Start(psi);
            if (process is null) return null;

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                logger?.LogWarning("yt-dlp failed for {VideoId} (exit {Code}): {Error}",
                    videoId, process.ExitCode, stderr.Trim());
                return null;
            }

            YouTubeAudioStreamInfo? info = ParseYtDlpOutput(stdout);
            if (info is null)
            {
                logger?.LogWarning("yt-dlp returned no stream URL for {VideoId}. stderr={Error}", videoId, stderr.Trim());
                return null;
            }

            audioUrlCache[videoId] = (info, DateTimeOffset.UtcNow.Add(AudioUrlCacheTtl));
            return info;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("yt-dlp exception for {VideoId}: {Message}", videoId, ex.Message);
            return null;
        }
        finally
        {
            inflightResolutions.TryRemove(videoId, out _);
        }
    }

    private string? ResolveCookiesPath(string tempRoot)
    {
        string? configuredPath = CatalogData.Clean(AppSettings.Get("YouTube:CookiesPath", "AICHAT_YTDLP_COOKIES_PATH"));
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return File.Exists(configuredPath) ? configuredPath : null;

        string? b64 = CatalogData.Clean(AppSettings.Get("YouTube:CookiesBase64", "AICHAT_YTDLP_COOKIES_B64"));
        if (string.IsNullOrWhiteSpace(b64))
            return null;

        string decodedPath = Path.Combine(tempRoot, "yt-dlp-cookies.txt");
        if (File.Exists(decodedPath) && new FileInfo(decodedPath).Length > 0)
            return decodedPath;

        try
        {
            byte[] bytes = Convert.FromBase64String(b64);
            if (bytes.Length == 0) return null;
            File.WriteAllBytes(decodedPath, bytes);
            return decodedPath;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Invalid AICHAT_YTDLP_COOKIES_B64 value: {Message}", ex.Message);
            return null;
        }
    }

    internal static YouTubeAudioStreamInfo? ParseYtDlpOutput(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;

        string[] lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? resolvedUrl = lines.FirstOrDefault(line => line.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("http://", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(resolvedUrl))
            return null;

        Dictionary<string, string>? headers = null;
        string? userAgent = null;

        string? jsonLine = lines.FirstOrDefault(line => line.StartsWith('{'));
        if (!string.IsNullOrWhiteSpace(jsonLine))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonLine);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String) continue;
                        string? value = CatalogData.Clean(prop.Value.GetString());
                        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, "NA", StringComparison.OrdinalIgnoreCase))
                            continue;
                        headers[prop.Name] = value;
                    }
                    if (headers.TryGetValue("User-Agent", out var ua))
                        userAgent = ua;
                }
            }
            catch (JsonException) { /* Fall back to plain line parsing. */ }
        }

        if (userAgent is null && jsonLine is null && lines.Length >= 2
            && !lines[0].StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(lines[0], "NA", StringComparison.OrdinalIgnoreCase))
        {
            userAgent = lines[0];
        }

        return new YouTubeAudioStreamInfo(resolvedUrl, userAgent, headers);
    }

    public void InvalidateAudioUrl(string videoId)
    {
        if (!string.IsNullOrWhiteSpace(videoId))
            audioUrlCache.TryRemove(videoId, out _);
    }

    private static string? DecodeJsonString(string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<string>($"\"{raw}\"");
        }
        catch
        {
            return raw;
        }
    }

    [GeneratedRegex("\"videoRenderer\":\\{\"videoId\":\"([a-zA-Z0-9_-]{11})\".*?\"title\":\\{\"runs\":\\[\\{\"text\":\"((?:[^\"\\\\]|\\\\.)+)\"\\}", RegexOptions.Singleline)]
    private static partial Regex VideoRendererRegex();

    [GeneratedRegex("\"videoId\":\"([a-zA-Z0-9_-]{11})\"")]
    private static partial Regex VideoIdFallbackRegex();

    [GeneratedRegex("^[a-zA-Z0-9_-]{11}$")]
    private static partial Regex VideoIdExactRegex();
}

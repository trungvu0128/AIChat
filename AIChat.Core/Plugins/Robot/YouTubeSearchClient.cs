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
    private const int MaxAudioUrlCacheEntries = 200;
    private const int MaxConcurrentYtDlpProcesses = 3;

    private readonly ConcurrentDictionary<string, (YouTubeAudioStreamInfo Info, DateTimeOffset ExpiresAt)> audioUrlCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<YouTubeAudioStreamInfo?>> inflightResolutions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim ytDlpGate = new(MaxConcurrentYtDlpProcesses, MaxConcurrentYtDlpProcesses);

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

            return ParseSearchResults(html, cleanQuery, maxCount);
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<YouTubeVideoMatch> ParseSearchResults(string html, string fallbackTitle, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];
        int limit = Math.Clamp(maxCount, 1, 8);
        var results = new List<YouTubeVideoMatch>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string? initialDataJson = ExtractYtInitialDataJson(html);
        if (!string.IsNullOrWhiteSpace(initialDataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(initialDataJson);
                CollectVideoMatches(doc.RootElement, fallbackTitle, limit, seen, results);
            }
            catch (JsonException)
            {
                /* Fall back to regex parsing when ytInitialData layout changes. */
            }
        }

        if (results.Count == 0)
        {
            foreach (Match match in VideoRendererRegex().Matches(html))
            {
                string vid = match.Groups[1].Value;
                if (!seen.Add(vid)) continue;
                string title = CatalogData.Clean(DecodeJsonString(match.Groups[2].Value)) ?? fallbackTitle;
                results.Add(CreateVideoMatch(vid, title));
                if (results.Count >= limit) break;
            }
        }

        if (results.Count == 0)
        {
            var fallbackMatch = VideoIdFallbackRegex().Match(html);
            if (fallbackMatch.Success)
            {
                results.Add(CreateVideoMatch(fallbackMatch.Groups[1].Value, fallbackTitle));
            }
        }

        return results;
    }

    private static YouTubeVideoMatch CreateVideoMatch(string videoId, string title) =>
        new(
            videoId,
            title,
            $"https://www.youtube.com/watch?v={videoId}",
            $"https://www.youtube.com/embed/{videoId}?autoplay=1&rel=0&enablejsapi=1");

    private static string? ExtractYtInitialDataJson(string html)
    {
        foreach (string marker in new[] { "var ytInitialData =", "window[\"ytInitialData\"] =", "ytInitialData =" })
        {
            int idx = html.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0) continue;

            int braceStart = html.IndexOf('{', idx + marker.Length);
            if (braceStart < 0 || braceStart - (idx + marker.Length) > 32) continue;

            int depth = 0;
            bool inString = false;
            bool escaped = false;
            for (int i = braceStart; i < html.Length; i++)
            {
                char ch = html[i];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inString = false;
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                }
                else if (ch == '{')
                {
                    depth++;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                        return html[braceStart..(i + 1)];
                }
            }
        }
        return null;
    }

    private static void CollectVideoMatches(
        JsonElement element,
        string fallbackTitle,
        int limit,
        HashSet<string> seen,
        List<YouTubeVideoMatch> results)
    {
        if (results.Count >= limit) return;

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (results.Count >= limit) return;
                if (prop.NameEquals("videoRenderer") && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (TryReadPlayableVideoRenderer(prop.Value, fallbackTitle, out var match)
                        && seen.Add(match.VideoId))
                    {
                        results.Add(match);
                    }
                    continue;
                }

                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    CollectVideoMatches(prop.Value, fallbackTitle, limit, seen, results);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (results.Count >= limit) return;
                if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    CollectVideoMatches(item, fallbackTitle, limit, seen, results);
            }
        }
    }

    private static bool TryReadPlayableVideoRenderer(JsonElement renderer, string fallbackTitle, out YouTubeVideoMatch match)
    {
        match = null!;
        if (!renderer.TryGetProperty("videoId", out var vidProp) || vidProp.ValueKind != JsonValueKind.String)
            return false;

        string vid = vidProp.GetString() ?? "";
        if (!VideoIdExactRegex().IsMatch(vid))
            return false;

        if (IsLiveOrUpcomingRenderer(renderer))
            return false;

        string? title = ReadYouTubeTitle(renderer);
        match = CreateVideoMatch(vid, CatalogData.Clean(title) ?? fallbackTitle);
        return true;
    }

    private static bool IsLiveOrUpcomingRenderer(JsonElement renderer)
    {
        if (renderer.TryGetProperty("upcomingEventData", out _))
            return true;

        if (renderer.TryGetProperty("badges", out var badges) && badges.ValueKind == JsonValueKind.Array)
        {
            foreach (var badge in badges.EnumerateArray())
            {
                if (!badge.TryGetProperty("metadataBadgeRenderer", out var mbr) || mbr.ValueKind != JsonValueKind.Object)
                    continue;
                if (mbr.TryGetProperty("style", out var styleProp)
                    && styleProp.ValueKind == JsonValueKind.String
                    && (styleProp.GetString()?.Contains("LIVE", StringComparison.OrdinalIgnoreCase) == true))
                    return true;
                if (mbr.TryGetProperty("label", out var labelProp)
                    && labelProp.ValueKind == JsonValueKind.String)
                {
                    string label = labelProp.GetString() ?? "";
                    if (label.Equals("LIVE", StringComparison.OrdinalIgnoreCase)
                        || label.Equals("TRỰC TIẾP", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        if (renderer.TryGetProperty("thumbnailOverlays", out var overlays) && overlays.ValueKind == JsonValueKind.Array)
        {
            foreach (var overlay in overlays.EnumerateArray())
            {
                if (!overlay.TryGetProperty("thumbnailOverlayTimeStatusRenderer", out var ts) || ts.ValueKind != JsonValueKind.Object)
                    continue;
                if (ts.TryGetProperty("style", out var styleProp) && styleProp.ValueKind == JsonValueKind.String)
                {
                    string style = styleProp.GetString() ?? "";
                    if (style.Equals("LIVE", StringComparison.OrdinalIgnoreCase)
                        || style.Equals("UPCOMING", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        // Ordinary VOD videos include lengthText; active livestreams and premieres omit it.
        if (!renderer.TryGetProperty("lengthText", out var lengthProp) || lengthProp.ValueKind != JsonValueKind.Object)
            return true;

        return false;
    }

    private static string? ReadYouTubeTitle(JsonElement renderer)
    {
        if (!renderer.TryGetProperty("title", out var titleProp) || titleProp.ValueKind != JsonValueKind.Object)
            return null;
        if (titleProp.TryGetProperty("simpleText", out var simple) && simple.ValueKind == JsonValueKind.String)
            return simple.GetString();
        if (titleProp.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var run in runs.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    sb.Append(txt.GetString());
            }
            if (sb.Length > 0) return sb.ToString();
        }
        return null;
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
        bool gateAcquired = false;

        try
        {
            await ytDlpGate.WaitAsync(timeoutCts.Token);
            gateAcquired = true;

            var now = DateTimeOffset.UtcNow;
            if (audioUrlCache.TryGetValue(videoId, out var cachedAfterWait) && cachedAfterWait.ExpiresAt > now)
                return cachedAfterWait.Info;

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
            psi.ArgumentList.Add("bestaudio[protocol^=http][protocol!*=m3u8][ext=m4a][abr<=160]/bestaudio[protocol^=http][protocol!*=m3u8][ext=webm][abr<=160]/bestaudio[protocol^=http][protocol!*=m3u8][ext=m4a]/bestaudio[protocol^=http][protocol!*=m3u8][ext=webm]/bestaudio[protocol^=http][protocol!*=m3u8]");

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

            CacheAudioUrl(videoId, info);
            return info;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("yt-dlp exception for {VideoId}: {Message}", videoId, ex.Message);
            return null;
        }
        finally
        {
            if (gateAcquired) ytDlpGate.Release();
            inflightResolutions.TryRemove(videoId, out _);
        }
    }

    private void CacheAudioUrl(string videoId, YouTubeAudioStreamInfo info)
    {
        var now = DateTimeOffset.UtcNow;
        if (audioUrlCache.Count >= MaxAudioUrlCacheEntries)
        {
            foreach (var kv in audioUrlCache)
            {
                if (kv.Value.ExpiresAt <= now)
                    audioUrlCache.TryRemove(kv.Key, out _);
            }
            if (audioUrlCache.Count >= MaxAudioUrlCacheEntries)
            {
                foreach (var oldest in audioUrlCache.OrderBy(kv => kv.Value.ExpiresAt).Take(audioUrlCache.Count - MaxAudioUrlCacheEntries + 1))
                {
                    audioUrlCache.TryRemove(oldest.Key, out _);
                }
            }
        }
        audioUrlCache[videoId] = (info, now.Add(AudioUrlCacheTtl));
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

        if (string.IsNullOrWhiteSpace(resolvedUrl) || IsUnsupportedManifestUrl(resolvedUrl))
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

    private static bool IsUnsupportedManifestUrl(string url) =>
        url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
        || url.Contains("manifest.googlevideo.com", StringComparison.OrdinalIgnoreCase);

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

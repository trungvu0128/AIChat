using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed record YouTubeVideoMatch(string VideoId, string Title, string WatchUrl, string EmbedUrl);
public sealed record YouTubeAudioStreamInfo(string Url, string? UserAgent);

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
    private static readonly TimeSpan YtDlpTimeout = TimeSpan.FromSeconds(15);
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

        return inflightResolutions.GetOrAdd(videoId, id => ResolveCoreAsync(id, cancellationToken));
    }

    private async Task<YouTubeAudioStreamInfo?> ResolveCoreAsync(string videoId, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(YtDlpTimeout);

        try
        {
            var psi = new ProcessStartInfo("yt-dlp")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--socket-timeout");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("bestaudio[ext=webm]/bestaudio[ext=m4a]/bestaudio");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(http_headers.User-Agent)s");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("%(url)s");
            psi.ArgumentList.Add($"https://www.youtube.com/watch?v={videoId}");

            using var process = Process.Start(psi);
            if (process is null) return null;

            var stdoutTask = process.StandardOutput.ReadToEndAsync(linked.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token);

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                logger?.LogWarning("yt-dlp failed for {VideoId} (exit {Code}): {Error}",
                    videoId, process.ExitCode, stderr.Trim());
                return null;
            }

            string[] lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string? resolvedUrl = lines.FirstOrDefault(line => line.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("http://", StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrWhiteSpace(resolvedUrl))
            {
                logger?.LogWarning("yt-dlp returned no stream URL for {VideoId}. stderr={Error}", videoId, stderr.Trim());
                return null;
            }

            string? userAgent = lines.Length >= 2 && !lines[0].StartsWith("http", StringComparison.OrdinalIgnoreCase) && lines[0] != "NA"
                ? lines[0]
                : null;

            var info = new YouTubeAudioStreamInfo(resolvedUrl, userAgent);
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

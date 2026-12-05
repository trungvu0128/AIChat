using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIChat;

public sealed record YouTubeVideoMatch(string VideoId, string Title, string WatchUrl, string EmbedUrl);

public interface IYouTubeSearchClient
{
    Task<YouTubeVideoMatch?> SearchFirstAsync(string query, CancellationToken cancellationToken = default);
}

public sealed partial class YouTubeSearchClient(HttpClient httpClient) : IYouTubeSearchClient
{
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(5);

    public async Task<YouTubeVideoMatch?> SearchFirstAsync(string query, CancellationToken cancellationToken = default)
    {
        string cleanQuery = CatalogData.Clean(query) ?? "";
        if (cleanQuery.Length == 0) return null;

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
            if (!response.IsSuccessStatusCode) return null;

            string html = await response.Content.ReadAsStringAsync(linked.Token);
            if (string.IsNullOrWhiteSpace(html)) return null;

            string? videoId = null;
            string? title = null;

            var rendererMatch = VideoRendererRegex().Match(html);
            if (rendererMatch.Success)
            {
                videoId = rendererMatch.Groups[1].Value;
                title = DecodeJsonString(rendererMatch.Groups[2].Value);
            }
            else
            {
                var fallbackMatch = VideoIdFallbackRegex().Match(html);
                if (fallbackMatch.Success)
                    videoId = fallbackMatch.Groups[1].Value;
            }

            if (string.IsNullOrWhiteSpace(videoId)) return null;

            string resolvedTitle = CatalogData.Clean(title) ?? cleanQuery;
            return new YouTubeVideoMatch(
                videoId,
                resolvedTitle,
                $"https://www.youtube.com/watch?v={videoId}",
                $"https://www.youtube.com/embed/{videoId}?autoplay=1&rel=0&enablejsapi=1");
        }
        catch
        {
            return null;
        }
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
}

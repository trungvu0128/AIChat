using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace AIChat;

/// <summary>
/// Delegates YouTube searches to a standalone MediaAudioService instance so the main API container
/// never spawns yt-dlp or deno processes directly.
/// </summary>
public sealed class RemoteYouTubeSearchClient(
    HttpClient httpClient,
    Uri baseUri,
    string? internalToken = null,
    ILogger<RemoteYouTubeSearchClient>? logger = null) : IYouTubeSearchClient
{
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(6);

    public Uri BaseUri { get; } = baseUri;
    public string? InternalToken { get; } = string.IsNullOrWhiteSpace(internalToken) ? null : internalToken.Trim();

    public static RemoteYouTubeSearchClient? TryCreate(HttpClient httpClient, ILoggerFactory? loggerFactory = null)
    {
        string? rawUrl = CatalogData.Clean(AppSettings.Get("MediaAudio:BaseUrl", "AICHAT_MEDIA_AUDIO_URL"));
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (!Uri.TryCreate(rawUrl.TrimEnd('/') + "/", UriKind.Absolute, out Uri? uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        string? token = CatalogData.Clean(AppSettings.Get("MediaAudio:InternalToken", "AICHAT_MEDIA_AUDIO_TOKEN", "AICHAT_INTERNAL_TOKEN"));
        return new RemoteYouTubeSearchClient(
            httpClient,
            uri,
            token,
            loggerFactory?.CreateLogger<RemoteYouTubeSearchClient>());
    }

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
            var target = new Uri(BaseUri, $"internal/search?q={Uri.EscapeDataString(cleanQuery)}&limit={maxCount}");
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (InternalToken is not null)
                request.Headers.TryAddWithoutValidation("X-Internal-Token", InternalToken);

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Remote MediaAudioService search failed: HTTP {Status}", (int)response.StatusCode);
                return [];
            }

            var matches = await response.Content.ReadFromJsonAsync<YouTubeVideoMatch[]>(cancellationToken: linked.Token);
            return matches ?? [];
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning("Remote MediaAudioService search exception: {Message}", ex.Message);
            return [];
        }
    }

    public Task<YouTubeAudioStreamInfo?> ResolveAudioStreamAsync(string videoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<YouTubeAudioStreamInfo?>(null);

    public void InvalidateAudioUrl(string videoId, TimeSpan? minAge = null)
    {
        // Stream URL cache lives inside the remote MediaAudioService container.
    }
}

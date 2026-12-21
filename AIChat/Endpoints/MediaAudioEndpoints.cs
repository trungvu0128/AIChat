using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class MediaAudioEndpoints
{
    public static void Map(WebApplication app, SecurityOptions security)
    {
        var ytAudioEndpoint = app.MapGet("/api/robot/youtube-audio/{videoId}", RobotYouTubeAudioAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);
        var ytPrefetchEndpoint = app.MapPost("/api/robot/youtube-audio/{videoId}/prefetch", PrefetchRobotYouTubeAudioAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);
        if (security.RateLimitEnabled)
        {
            ytAudioEndpoint.RequireRateLimiting("youtube_audio");
            ytPrefetchEndpoint.RequireRateLimiting("youtube_prefetch");
        }
    }

    private static readonly Lazy<HttpClient> YouTubeUpstreamHttpClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        string? proxy = CatalogData.Clean(AppSettings.Get("YouTube:Proxy", "AICHAT_YTDLP_PROXY"));
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }
        else
        {
            handler.ConnectCallback = async (context, ct) =>
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, ct);
                if (addresses.Length == 0)
                    addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    });

    private static bool IsValidYouTubeVideoId(string? videoId) =>
        !string.IsNullOrWhiteSpace(videoId)
        && videoId.Length == 11
        && videoId.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');

    private static IResult PrefetchRobotYouTubeAudioAsync(
        string videoId,
        HttpContext http,
        IYouTubeSearchClient youtube,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime)
    {
        if (!IsValidYouTubeVideoId(videoId))
            return Results.BadRequest(new { error = "Mã video YouTube không hợp lệ." });

        if (youtube is RemoteYouTubeSearchClient remote)
        {
            CancellationToken stoppingRemote = lifetime.ApplicationStopping;
            _ = Task.Run(() => ForwardRemotePrefetchAsync(remote, videoId, stoppingRemote), stoppingRemote);
            return Results.Accepted(value: new { videoId, status = "prefetching" });
        }

        CancellationToken stopping = lifetime.ApplicationStopping;
        _ = Task.Run(() => youtube.ResolveAudioStreamAsync(videoId, stopping), stopping);
        return Results.Accepted(value: new { videoId, status = "prefetching" });
    }

    private static async Task ForwardRemotePrefetchAsync(RemoteYouTubeSearchClient remote, string videoId, CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var target = new Uri(remote.BaseUri, $"api/robot/youtube-audio/{Uri.EscapeDataString(videoId)}/prefetch");
            using var req = new HttpRequestMessage(HttpMethod.Post, target);
            if (remote.InternalToken is not null)
                req.Headers.TryAddWithoutValidation("X-Internal-Token", remote.InternalToken);
            using var _ = await YouTubeUpstreamHttpClient.Value.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch
        {
            /* Best-effort remote prefetch. */
        }
    }

    private static async Task<IResult> ProxyRemoteYouTubeAudioAsync(
        RemoteYouTubeSearchClient remote,
        string videoId,
        HttpContext http,
        ILogger log,
        CancellationToken token)
    {
        try
        {
            string retry = http.Request.Query["retry"].ToString();
            string relative = $"api/robot/youtube-audio/{Uri.EscapeDataString(videoId)}"
                + (string.IsNullOrWhiteSpace(retry) ? "" : $"?retry={Uri.EscapeDataString(retry)}");
            var target = new Uri(remote.BaseUri, relative);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (remote.InternalToken is not null)
                request.Headers.TryAddWithoutValidation("X-Internal-Token", remote.InternalToken);
            if (http.Request.Headers.TryGetValue("Range", out var rangeVal) && !string.IsNullOrWhiteSpace(rangeVal.ToString()))
                request.Headers.TryAddWithoutValidation("Range", rangeVal.ToString());
            if (http.Request.Headers.TryGetValue("X-Forwarded-For", out var xff) && !string.IsNullOrWhiteSpace(xff.ToString()))
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", xff.ToString());

            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            sendCts.CancelAfter(TimeSpan.FromSeconds(30));

            using HttpResponseMessage upstream = await YouTubeUpstreamHttpClient.Value.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token);
            if (!upstream.IsSuccessStatusCode)
            {
                return Results.Json(
                    new { error = "Không tải được luồng âm thanh từ media-audio service." },
                    statusCode: (int)upstream.StatusCode is 400 or 404 or 429 or 502 or 503
                        ? (int)upstream.StatusCode
                        : StatusCodes.Status502BadGateway);
            }

            http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            http.Response.StatusCode = (int)upstream.StatusCode;
            if (upstream.Content.Headers.ContentType is { } ct)
                http.Response.ContentType = ct.ToString();
            if (upstream.Content.Headers.ContentLength is { } len)
                http.Response.ContentLength = len;
            if (upstream.Content.Headers.ContentRange is { } range)
                http.Response.Headers.ContentRange = range.ToString();
            http.Response.Headers.AcceptRanges = "bytes";
            http.Response.Headers.CacheControl = "private, max-age=300";

            await using var stream = await upstream.Content.ReadAsStreamAsync(token);
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                bool flushedFirstChunk = false;
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
                {
                    await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), token);
                    if (!flushedFirstChunk)
                    {
                        await http.Response.Body.FlushAsync(token);
                        flushedFirstChunk = true;
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
            return Results.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            log.LogWarning("Remote media-audio proxy error for {VideoId}: {Message}", videoId, ex.Message);
            if (!http.Response.HasStarted)
            {
                return Results.Json(new { error = "Không kết nối được media-audio service." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            return Results.Empty;
        }
    }

    private static async Task<IResult> RobotYouTubeAudioAsync(string videoId, HttpContext http,
        IYouTubeSearchClient youtube, ILoggerFactory loggers, CancellationToken token)
    {
        if (!IsValidYouTubeVideoId(videoId))
        {
            return Results.BadRequest(new { error = "Mã video YouTube không hợp lệ." });
        }

        var log = loggers.CreateLogger("AIChat.YouTubeAudio");
        if (youtube is RemoteYouTubeSearchClient remote)
            return await ProxyRemoteYouTubeAudioAsync(remote, videoId, http, log, token);

        if (!string.IsNullOrWhiteSpace(http.Request.Query["retry"].ToString()))
            youtube.InvalidateAudioUrl(videoId, TimeSpan.FromSeconds(5));
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                YouTubeAudioStreamInfo? streamInfo = await youtube.ResolveAudioStreamAsync(videoId, token);
                if (streamInfo is null || string.IsNullOrWhiteSpace(streamInfo.Url))
                {
                    return Results.Json(new { error = "yt-dlp chưa lấy được luồng âm thanh cho video này." },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, streamInfo.Url);
                request.Headers.TryAddWithoutValidation("User-Agent",
                    streamInfo.UserAgent ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                if (streamInfo.Headers is not null)
                {
                    foreach (string name in new[] { "Accept-Language", "Referer", "Origin", "Cookie" })
                    {
                        if (streamInfo.Headers.TryGetValue(name, out string? val) && !string.IsNullOrWhiteSpace(val))
                            request.Headers.TryAddWithoutValidation(name, val);
                    }
                }
                if (http.Request.Headers.TryGetValue("Range", out var rangeVal) && !string.IsNullOrWhiteSpace(rangeVal.ToString()))
                    request.Headers.TryAddWithoutValidation("Range", rangeVal.ToString());

                using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                sendCts.CancelAfter(TimeSpan.FromSeconds(20));

                HttpResponseMessage upstream = await YouTubeUpstreamHttpClient.Value.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token);
                if (!upstream.IsSuccessStatusCode)
                {
                    int statusCode = (int)upstream.StatusCode;
                    upstream.Dispose();
                    log.LogWarning(
                        "YouTube audio upstream failed for {VideoId} (attempt {Attempt}): HTTP {Status}",
                        videoId, attempt + 1, statusCode);
                    youtube.InvalidateAudioUrl(videoId);
                    if (attempt == 0)
                        continue;
                    return Results.Json(new { error = "Không tải được luồng âm thanh YouTube." },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                using (upstream)
                {
                    string contentType = upstream.Content.Headers.ContentType?.ToString() ?? "audio/mp4";
                    if (contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
                        || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                    {
                        log.LogWarning(
                            "YouTube audio upstream returned non-audio Content-Type '{ContentType}' for {VideoId} (attempt {Attempt}).",
                            contentType, videoId, attempt + 1);
                        youtube.InvalidateAudioUrl(videoId);
                        if (attempt == 0)
                            continue;
                        return Results.Json(new { error = "Nguồn phát này là livestream/playlist không hỗ trợ phát trực tiếp." },
                            statusCode: StatusCodes.Status502BadGateway);
                    }

                    http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
                    http.Response.StatusCode = (int)upstream.StatusCode;
                    http.Response.ContentType = contentType;
                    if (upstream.Content.Headers.ContentLength is { } len)
                        http.Response.ContentLength = len;
                    if (upstream.Content.Headers.ContentRange is { } range)
                        http.Response.Headers.ContentRange = range.ToString();
                    http.Response.Headers.AcceptRanges = "bytes";
                    http.Response.Headers.CacheControl = "private, max-age=300";

                    await using var stream = await upstream.Content.ReadAsStreamAsync(token);
                    byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
                    try
                    {
                        bool flushedFirstChunk = false;
                        int read;
                        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
                        {
                            await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), token);
                            if (!flushedFirstChunk)
                            {
                                await http.Response.Body.FlushAsync(token);
                                flushedFirstChunk = true;
                            }
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                    }
                    return Results.Empty;
                }
            }
            return Results.Json(new { error = "Không tải được luồng âm thanh YouTube." },
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            log.LogWarning("YouTube audio proxy error for {VideoId}: {Message}", videoId, ex.Message);
            if (!http.Response.HasStarted)
            {
                return Results.Json(new { error = "Không tải được luồng âm thanh YouTube." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            return Results.Empty;
        }
    }
}
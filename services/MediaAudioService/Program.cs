using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using AIChat;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("media-audio");

var security = SecurityOptions.FromSettings();
string? internalToken = AppSettings.Get("MediaAudio:InternalToken", "AICHAT_MEDIA_AUDIO_TOKEN", "AICHAT_INTERNAL_TOKEN");
if (string.IsNullOrWhiteSpace(internalToken)) internalToken = null;

builder.Services.AddSingleton(security);
builder.Services.AddSingleton<HttpClient>();
builder.Services.AddSingleton<IYouTubeSearchClient>(sp => new YouTubeSearchClient(
    sp.GetRequiredService<HttpClient>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<YouTubeSearchClient>()));

if (security.RateLimitEnabled)
{
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, token) =>
        {
            int retrySeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                : 15;
            context.HttpContext.Response.Headers.RetryAfter = retrySeconds.ToString(CultureInfo.InvariantCulture);
            await context.HttpContext.Response.WriteAsJsonAsync(
                new { error = "Bạn gửi yêu cầu quá nhanh. Vui lòng chờ một lát rồi thử lại." },
                token);
        };

        options.AddPolicy("youtube_audio", http =>
            RateLimitPartition.GetSlidingWindowLimiter(ClientIp(http), _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 45,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 4,
                QueueLimit = 0
            }));

        options.AddPolicy("youtube_prefetch", http =>
            RateLimitPartition.GetFixedWindowLimiter(ClientIp(http), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 15,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    });
}

var app = builder.Build();

if (security.TrustProxyHeaders)
{
    var forwardedOptions = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        ForwardLimit = 2
    };
    forwardedOptions.KnownIPNetworks.Clear();
    forwardedOptions.KnownProxies.Clear();
    app.UseForwardedHeaders(forwardedOptions);
}

if (security.RateLimitEnabled)
    app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "media-audio" }));

app.MapGet("/internal/search", async (string? q, int? limit, HttpContext http, IYouTubeSearchClient youtube, CancellationToken token) =>
{
    if (!IsInternalAuthorized(http, internalToken))
        return Results.Json(new { error = "Internal token không hợp lệ." }, statusCode: StatusCodes.Status401Unauthorized);

    string cleanQuery = Clean(q) ?? "";
    if (cleanQuery.Length == 0)
        return Results.Ok(Array.Empty<YouTubeVideoMatch>());

    var matches = await youtube.SearchMatchesAsync(cleanQuery, Math.Clamp(limit ?? 5, 1, 8), token);
    return Results.Ok(matches);
});

var ytAudioEndpoint = app.MapGet("/api/robot/youtube-audio/{videoId}", StreamYouTubeAudioAsync)
    .AddEndpointFilter((ctx, next) => RequireAllowedCallerAsync(ctx, next, security, internalToken));
var ytPrefetchEndpoint = app.MapPost("/api/robot/youtube-audio/{videoId}/prefetch", PrefetchYouTubeAudioAsync)
    .AddEndpointFilter((ctx, next) => RequireAllowedCallerAsync(ctx, next, security, internalToken));

if (security.RateLimitEnabled)
{
    ytAudioEndpoint.RequireRateLimiting("youtube_audio");
    ytPrefetchEndpoint.RequireRateLimiting("youtube_prefetch");
}

string? listenUrl = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
    ? "http://+:5080"
    : null;
await app.RunAsync(listenUrl);

static string? Clean(string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : value.Trim();

static string ClientIp(HttpContext http) =>
    http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

static bool IsInternalAuthorized(HttpContext http, string? expectedToken)
{
    if (string.IsNullOrWhiteSpace(expectedToken)) return true;
    string provided = http.Request.Headers["X-Internal-Token"].ToString();
    if (string.IsNullOrWhiteSpace(provided)) return false;
    byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
    byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(expectedToken));
    return CryptographicOperations.FixedTimeEquals(a, b);
}

static async ValueTask<object?> RequireAllowedCallerAsync(
    EndpointFilterInvocationContext invocation,
    EndpointFilterDelegate next,
    SecurityOptions security,
    string? expectedToken)
{
    var http = invocation.HttpContext;
    if (!string.IsNullOrWhiteSpace(expectedToken))
    {
        if (http.Request.Headers.ContainsKey("X-Internal-Token"))
        {
            return IsInternalAuthorized(http, expectedToken)
                ? await next(invocation)
                : Results.Json(new { error = "Internal token không hợp lệ." }, statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    if (!OriginValidator.IsServerOrigin(http.Request.Headers.Origin.ToString(), security.ServerOrigins))
        return Results.Json(new { error = "Origin không được phép truy cập." }, statusCode: StatusCodes.Status403Forbidden);

    return await next(invocation);
}

static bool IsValidYouTubeVideoId(string? videoId) =>
    !string.IsNullOrWhiteSpace(videoId)
    && videoId.Length == 11
    && videoId.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');

static IResult PrefetchYouTubeAudioAsync(
    string videoId,
    IYouTubeSearchClient youtube,
    IHostApplicationLifetime lifetime)
{
    if (!IsValidYouTubeVideoId(videoId))
        return Results.BadRequest(new { error = "Mã video YouTube không hợp lệ." });

    CancellationToken stopping = lifetime.ApplicationStopping;
    _ = Task.Run(() => youtube.ResolveAudioStreamAsync(videoId, stopping), stopping);
    return Results.Accepted(value: new { videoId, status = "prefetching" });
}

static async Task<IResult> StreamYouTubeAudioAsync(
    string videoId,
    HttpContext http,
    IYouTubeSearchClient youtube,
    ILoggerFactory loggers,
    CancellationToken token)
{
    if (!IsValidYouTubeVideoId(videoId))
        return Results.BadRequest(new { error = "Mã video YouTube không hợp lệ." });

    if (!string.IsNullOrWhiteSpace(http.Request.Query["retry"].ToString()))
        youtube.InvalidateAudioUrl(videoId, TimeSpan.FromSeconds(5));

    var log = loggers.CreateLogger("MediaAudioService.YouTubeAudio");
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

            HttpResponseMessage upstream = await MediaAudioUpstream.Client.Value.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token);
            if (!upstream.IsSuccessStatusCode)
            {
                int statusCode = (int)upstream.StatusCode;
                upstream.Dispose();
                log.LogWarning(
                    "YouTube audio upstream failed for {VideoId} (attempt {Attempt}): HTTP {Status}",
                    videoId, attempt + 1, statusCode);
                youtube.InvalidateAudioUrl(videoId);
                if (attempt == 0) continue;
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
                    if (attempt == 0) continue;
                    return Results.Json(new { error = "Nguồn phát này là livestream/playlist không hỗ trợ phát trực tiếp." },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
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

static class MediaAudioUpstream
{
    public static readonly Lazy<HttpClient> Client = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        string? rawProxy = AppSettings.Get("YouTube:Proxy", "AICHAT_YTDLP_PROXY");
        string? proxy = string.IsNullOrWhiteSpace(rawProxy) ? null : rawProxy.Trim();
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
}

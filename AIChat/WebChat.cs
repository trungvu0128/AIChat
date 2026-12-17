using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace AIChat;

internal static class WebChat
{
    public static async Task RunAsync()
    {
        var builder = WebApplication.CreateBuilder();
        if (OperatingSystem.IsWindows())
            builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.None);
        var security = SecurityOptions.FromSettings();
        PartitionedRateLimiter<HttpContext>? chatLimiter = null;
        if (security.RateLimitEnabled)
        {
            chatLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(http =>
                    RateLimitPartition.GetSlidingWindowLimiter(ClientIp(http), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = security.ChatPerMinutePerIp,
                        Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 4, QueueLimit = 0
                    })),
                PartitionedRateLimiter.Create<HttpContext, string>(http =>
                {
                    string? siteKey = ChatSiteKey(http);
                    return siteKey is null
                        ? RateLimitPartition.GetNoLimiter("no-site")
                        : RateLimitPartition.GetSlidingWindowLimiter(siteKey, _ => new SlidingWindowRateLimiterOptions
                        {
                            PermitLimit = security.ChatPerMinutePerShop,
                            Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 4, QueueLimit = 0
                        });
                }));
        }
        builder.Services.AddSingleton(security);
        builder.Services.AddSingleton<AdminAuthService>();
        builder.Services.AddMemoryCache();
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

                options.AddPolicy("expensive", http =>
                    RateLimitPartition.GetFixedWindowLimiter(ClientIp(http), _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = security.ExpensivePerMinutePerIp,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));

                options.AddPolicy("speech_stt", http =>
                    RateLimitPartition.GetSlidingWindowLimiter(ClientIp(http), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = security.SttPerMinutePerIp,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 4,
                        QueueLimit = 0
                    }));

                options.AddPolicy("speech_tts", http =>
                    RateLimitPartition.GetSlidingWindowLimiter(ClientIp(http), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = security.TtsPerMinutePerIp,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 4,
                        QueueLimit = 0
                    }));

                options.AddPolicy("admin_login", http =>
                    RateLimitPartition.GetFixedWindowLimiter(ClientIp(http), _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = security.AdminLoginPerWindow,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0
                    }));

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
        if (PostgresDatabase.ConfiguredConnectionString() is { } postgresConnection)
        {
            builder.Services.AddSingleton(sp => new PostgresDatabase(
                postgresConnection,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<PostgresDatabase>()));
            builder.Services.AddSingleton<PostgresConversationStore>();
            builder.Services.AddSingleton<PostgresShopStore>();
            builder.Services.AddSingleton<PostgresAdminStore>();
            builder.Services.AddSingleton<IQuoteInbox>(sp => new PostgresQuoteInbox(sp.GetRequiredService<PostgresDatabase>()));
        }
        else
        {
            builder.Services.AddSingleton<IQuoteInbox, QuoteInbox>();
        }
        builder.Services.AddSingleton<CatalogStore>();
        if (AppSettings.Get("Catalog:ApiKey", "ARK_API_KEY") is { } key && !string.IsNullOrWhiteSpace(key))
        {
            builder.Services.TryAddSingleton<HttpClient>();
            builder.Services.AddSingleton(sp => CatalogSearch.Create(
                sp.GetRequiredService<HttpClient>(),
                key,
                sp.GetService<PostgresDatabase>()));
        }
        if (!string.Equals(AppSettings.Get("WebSearch:Enabled", "AICHAT_WEB_SEARCH_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.TryAddSingleton<HttpClient>();
            builder.Services.AddSingleton<IWebSearchClient>(sp => GatewayWebSearchClient.TryCreate(sp.GetRequiredService<HttpClient>())!);
        }
        if (!string.Equals(AppSettings.Get("Stt:Enabled", "AICHAT_STT_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.TryAddSingleton<HttpClient>();
            builder.Services.AddSingleton<ISpeechToTextClient>(sp => GatewaySpeechToTextClient.TryCreate(sp.GetRequiredService<HttpClient>())!);
        }
        if (!string.Equals(AppSettings.Get("Tts:Enabled", "AICHAT_TTS_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.TryAddSingleton<HttpClient>();
            builder.Services.AddSingleton<ITextToSpeechClient>(sp => GatewayTextToSpeechClient.TryCreate(sp.GetRequiredService<HttpClient>())!);
        }
        builder.Services.AddSingleton<IChatClient>(_ => new FunctionInvokingChatClient(ChatClientFactory.Create())
        {
            MaximumIterationsPerRequest = 8, AllowConcurrentInvocation = false
        });
        builder.Services.TryAddSingleton<HttpClient>();
        builder.Services.AddSingleton<IYouTubeSearchClient>(sp => new YouTubeSearchClient(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<YouTubeSearchClient>()));
        builder.Services.AddSingleton<ChatContext>();
        builder.Services.AddSingleton(_ => PromptComposer.CreateDefault());
        builder.Services.AddTransient<ChatReplyService>();

        await using var app = builder.Build();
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
        if (app.Services.GetService<PostgresDatabase>() is { } postgres)
        {
            await postgres.TryInitializeAsync(app.Lifetime.ApplicationStopping);
        }

        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api") && http.Request.Headers.TryGetValue("Origin", out var originHeader))
            {
                string origin = originHeader.ToString();
                bool isPublicWidget = IsPublicWidgetPath(http.Request.Path, http.Request.Method);
                bool allowed = isPublicWidget
                    ? await IsWidgetOriginAllowedAsync(http, siteKeyOverride: null, http.RequestAborted)
                    : OriginValidator.IsServerOrigin(origin, security.ServerOrigins);

                if (allowed)
                {
                    http.Response.Headers.AccessControlAllowOrigin = origin;
                    http.Response.Headers.AccessControlAllowCredentials = "true";
                    http.Response.Headers.AccessControlAllowHeaders = "Content-Type, Authorization, X-Embed-Origin, X-Site-Key";
                    http.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
                    http.Response.Headers.Append("Vary", "Origin");
                }

                if (HttpMethods.IsOptions(http.Request.Method))
                {
                    http.Response.StatusCode = allowed ? StatusCodes.Status204NoContent : StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next();
        });

        if (security.RateLimitEnabled)
        {
            app.UseRateLimiter();
        }

        if (chatLimiter is not null)
        {
            app.Use(async (http, next) =>
            {
                bool isChat = HttpMethods.IsPost(http.Request.Method)
                    && (http.Request.Path.Equals("/api/chat", StringComparison.OrdinalIgnoreCase)
                        || http.Request.Path.Equals("/api/robot/chat", StringComparison.OrdinalIgnoreCase));
                if (isChat)
                {
                    using var lease = await chatLimiter.AcquireAsync(http, 1, http.RequestAborted);
                    if (!lease.IsAcquired)
                    {
                        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        http.Response.Headers.RetryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture)
                            : "15";
                        await http.Response.WriteAsJsonAsync(
                            new { error = "Bạn gửi yêu cầu quá nhanh. Vui lòng chờ một lát rồi thử lại." },
                            http.RequestAborted);
                        return;
                    }
                }
                await next();
            });
        }

        if (string.Equals(AppSettings.Get("Server:ServeStatic", "AICHAT_SERVE_STATIC"), "true", StringComparison.OrdinalIgnoreCase))
        {
            string? staticRoot = ResolveStaticWebRoot();
            if (staticRoot is not null)
            {
                var fileProvider = new PhysicalFileProvider(staticRoot);
                var contentTypes = new FileExtensionContentTypeProvider();
                contentTypes.Mappings[".onnx"] = "application/octet-stream";
                contentTypes.Mappings[".wasm"] = "application/wasm";
                contentTypes.Mappings[".mjs"] = "text/javascript";
                app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
                app.Use(async (http, next) =>
                {
                    if (string.Equals(http.Request.Path.Value, "/widget.html", StringComparison.OrdinalIgnoreCase))
                    {
                        string? siteKey = CatalogData.Clean(http.Request.Query["siteKey"].ToString());
                        string[]? shopOrigins = null;
                        if (siteKey is not null && http.RequestServices.GetService<PostgresShopStore>() is { } shopStore)
                        {
                            var shop = await shopStore.GetBySiteKeyAsync(siteKey, http.RequestAborted);
                            shopOrigins = shop?.AllowedOrigins;
                        }
                        http.Response.Headers["Content-Security-Policy"] = OriginValidator.BuildFrameAncestors(security.ServerOrigins, shopOrigins);
                    }
                    await next();
                });
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = fileProvider,
                    ContentTypeProvider = contentTypes,
                    OnPrepareResponse = ctx =>
                    {
                        if (ctx.Context.Request.Path.StartsWithSegments("/vad", StringComparison.OrdinalIgnoreCase))
                        {
                            ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=604800, immutable";
                        }
                    }
                });
            }
        }

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        ShowroomEndpoints.Map(app);
        app.Logger.LogInformation("WebChat model: {Model}", ChatClientFactory.Model);

        app.MapGet("/api/admin/session", AdminSessionAsync);
        var bootstrapEndpoint = app.MapPost("/api/admin/bootstrap", AdminBootstrapAsync)
            .AddEndpointFilter(RequireServerOriginAsync);
        var loginEndpoint = app.MapPost("/api/admin/login", AdminLoginAsync)
            .AddEndpointFilter(RequireServerOriginAsync);
        if (security.RateLimitEnabled)
        {
            bootstrapEndpoint.RequireRateLimiting("admin_login");
            loginEndpoint.RequireRateLimiting("admin_login");
        }
        app.MapPost("/api/admin/logout", AdminLogoutAsync)
            .AddEndpointFilter(RequireServerOriginAsync);
        app.MapGet("/api/admin/users", ListAdminUsersAsync)
            .AddEndpointFilter(RequireSuperAdminAsync);
        app.MapPost("/api/admin/users", CreateAdminUserAsync)
            .AddEndpointFilter(RequireSuperAdminAsync);
        app.MapPut("/api/admin/users/{id:guid}", UpdateAdminUserAsync)
            .AddEndpointFilter(RequireSuperAdminAsync);
        app.MapDelete("/api/admin/users/{id:guid}", DeleteAdminUserAsync)
            .AddEndpointFilter(RequireSuperAdminAsync);

        app.MapGet("/api/chat/capabilities", CapabilitiesAsync);
        app.MapGet("/api/chats", ListChatsAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPost("/api/chats/import", ImportChatsAsync)
            .WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024))
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPut("/api/chats/{id:guid}", UpsertChatAsync)
            .WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024))
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPatch("/api/chats/{id:guid}", PatchChatAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapDelete("/api/chats/{id:guid}", DeleteChatAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapGet("/api/shops", ListShopsAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPost("/api/shops", UpsertShopAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPost("/api/shops/seed-demos", SeedDemoShopsAsync)
            .AddEndpointFilter(RequireSuperAdminAsync);
        app.MapGet("/api/shops/{siteKey}/widget", GetShopWidgetConfigAsync)
            .AddEndpointFilter(RequireWidgetOriginAsync);
        app.MapPut("/api/shops/{siteKey}/widget", SaveShopWidgetConfigAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapGet("/api/shops/{siteKey}/catalog", ListShopCatalogAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapDelete("/api/shops/{siteKey}", DeleteShopAsync)
            .AddEndpointFilter(RequireSuperAdminAsync);
        app.MapPost("/api/shops/{siteKey}/catalog/import", ImportShopCatalogAsync)
            .WithMetadata(new RequestSizeLimitAttribute(10 * 1024 * 1024))
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPost("/api/chat/prompt-preview", PromptPreviewAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPost("/api/chat/playground/catalog", CatalogPlaygroundAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        app.MapPost("/api/chat/playground/web-search", WebSearchPlaygroundAsync)
            .AddEndpointFilter(RequireAdminAuthAsync);
        var sttEndpoint = app.MapPost("/api/chat/stt", TranscribeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(26 * 1024 * 1024))
            .AddEndpointFilter(RequireWidgetOriginAsync);
        var ttsEndpoint = app.MapPost("/api/chat/tts", SynthesizeSpeechAsync)
            .AddEndpointFilter(RequireWidgetOriginAsync);
        app.MapGet("/api/chat/tts/voices", ListTtsVoicesAsync)
            .AddEndpointFilter(RequireWidgetOriginAsync);
        app.MapPost("/api/chat/tts/warmup", WarmupVoiceEngineAsync)
            .AddEndpointFilter(RequireWidgetOriginAsync);
        app.MapPost("/api/chat/tts/clone", CloneTtsVoiceAsync)
            .WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024))
            .AddEndpointFilter(RequireAdminAuthAsync);
        var chatEndpoint = app.MapPost("/api/chat", (ChatRequest request, HttpContext http, ChatReplyService replies) =>
                ReplyAsync(request, http, replies, robotProfile: false))
            .AddEndpointFilter(RequireWidgetOriginAsync);
        var robotEndpoint = app.MapPost("/api/robot/chat", (ChatRequest request, HttpContext http, ChatReplyService replies) =>
                ReplyAsync(request, http, replies, robotProfile: true))
            .AddEndpointFilter(RequireWidgetOriginAsync);
        app.Map("/api/robot/ws", (HttpContext http, ChatReplyService replies) =>
                RobotWebSocket.HandleAsync(http, replies, chatLimiter))
            .AddEndpointFilter(RequireWidgetOriginAsync);
        var ytAudioEndpoint = app.MapGet("/api/robot/youtube-audio/{videoId}", RobotYouTubeAudioAsync)
            .AddEndpointFilter(RequireServerOriginAsync);
        var ytPrefetchEndpoint = app.MapPost("/api/robot/youtube-audio/{videoId}/prefetch", PrefetchRobotYouTubeAudioAsync)
            .AddEndpointFilter(RequireServerOriginAsync);
        if (security.RateLimitEnabled)
        {
            sttEndpoint.RequireRateLimiting("speech_stt");
            ttsEndpoint.RequireRateLimiting("speech_tts");
            ytAudioEndpoint.RequireRateLimiting("youtube_audio");
            ytPrefetchEndpoint.RequireRateLimiting("youtube_prefetch");
        }

        if (app.Services.GetService<ITextToSpeechClient>() is not null && app.Services.GetService<HttpClient>() is { } startupHttp)
        {
            var stopping = app.Lifetime.ApplicationStopping;
            app.Lifetime.ApplicationStarted.Register(() =>
                _ = Task.Run(() => RefreshTtsVoicesCacheAsync(startupHttp, stopping), stopping));
        }

        string? listenUrl = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
            ? "http://localhost:5074"
            : null;
        await app.RunAsync(listenUrl);
    }

    private static string ClientIp(HttpContext http) =>
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string? ChatSiteKey(HttpContext http)
    {
        string raw = http.Request.Query["siteKey"].ToString();
        if (string.IsNullOrWhiteSpace(raw)) raw = http.Request.Headers["X-Site-Key"].ToString();
        return PostgresShopStore.TryNormalizeSiteKey(raw, out string normalized) ? normalized : null;
    }

    private static bool IsPublicWidgetPath(PathString path, string method) =>
        path.StartsWithSegments("/api/chat") && !path.StartsWithSegments("/api/chat/playground") && !path.StartsWithSegments("/api/chat/prompt-preview")
        || path.StartsWithSegments("/api/robot/chat")
        || path.StartsWithSegments("/api/robot/ws")
        || path.StartsWithSegments("/api/showroom/quotes") && HttpMethods.IsPost(method)
        || HttpMethods.IsGet(method) && path.Value?.StartsWith("/api/shops/", StringComparison.OrdinalIgnoreCase) == true
            && path.Value.EndsWith("/widget", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveStaticWebRoot()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "AIChat.Web", "dist")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AIChat.Web", "dist"))
        ];
        return candidates.FirstOrDefault(dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "index.html")));
    }

    private static async ValueTask<object?> RequireServerOriginAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        var security = http.RequestServices.GetRequiredService<SecurityOptions>();
        if (!OriginValidator.IsServerOrigin(http.Request.Headers.Origin.ToString(), security.ServerOrigins))
            return Results.Json(new { error = "Origin không được phép truy cập." }, statusCode: StatusCodes.Status403Forbidden);
        return await next(invocation);
    }

    private static async ValueTask<object?> RequireAdminAuthAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        var security = http.RequestServices.GetRequiredService<SecurityOptions>();
        if (!OriginValidator.IsServerOrigin(http.Request.Headers.Origin.ToString(), security.ServerOrigins))
            return Results.Json(new { error = "Origin không được phép truy cập." }, statusCode: StatusCodes.Status403Forbidden);

        var auth = http.RequestServices.GetRequiredService<AdminAuthService>();
        var session = await auth.ResolveSessionAsync(http, http.RequestAborted);
        if (!session.Authenticated)
            return Results.Json(new { error = "Cần đăng nhập Admin để thực hiện thao tác này." }, statusCode: StatusCodes.Status401Unauthorized);

        http.Items["AdminSession"] = session;
        return await next(invocation);
    }

    private static async ValueTask<object?> RequireSuperAdminAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        var security = http.RequestServices.GetRequiredService<SecurityOptions>();
        if (!OriginValidator.IsServerOrigin(http.Request.Headers.Origin.ToString(), security.ServerOrigins))
            return Results.Json(new { error = "Origin không được phép truy cập." }, statusCode: StatusCodes.Status403Forbidden);

        var auth = http.RequestServices.GetRequiredService<AdminAuthService>();
        var session = await auth.ResolveSessionAsync(http, http.RequestAborted);
        if (!session.Authenticated)
            return Results.Json(new { error = "Cần đăng nhập Admin để thực hiện thao tác này." }, statusCode: StatusCodes.Status401Unauthorized);
        if (!AdminAuthService.IsSuperAdmin(session))
            return Results.Json(new { error = "Chỉ Super Admin mới có quyền thực hiện thao tác này." }, statusCode: StatusCodes.Status403Forbidden);

        http.Items["AdminSession"] = session;
        return await next(invocation);
    }

    private static AdminSessionState GetSession(HttpContext http) =>
        http.Items["AdminSession"] as AdminSessionState ?? new(false, true, false, false, null);

    private static async ValueTask<object?> RequireWidgetOriginAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        if (!await IsWidgetOriginAllowedAsync(http, siteKeyOverride: null, http.RequestAborted))
            return Results.Json(new { error = "Tên miền hiện tại chưa được cấp phép nhúng widget cho shop này." }, statusCode: StatusCodes.Status403Forbidden);
        return await next(invocation);
    }

    internal static async Task<bool> IsWidgetOriginAllowedAsync(HttpContext http, string? siteKeyOverride, CancellationToken token)
    {
        var security = http.RequestServices.GetRequiredService<SecurityOptions>();
        string requestOrigin = http.Request.Headers.Origin.ToString();
        string embedOrigin = http.Request.Headers["X-Embed-Origin"].ToString();
        string effectiveOrigin = !string.IsNullOrWhiteSpace(embedOrigin) ? embedOrigin : requestOrigin;

        if (string.IsNullOrWhiteSpace(effectiveOrigin))
            return true;

        string? siteKey = siteKeyOverride
            ?? CatalogData.Clean(http.Request.Query["siteKey"].ToString())
            ?? CatalogData.Clean(http.Request.RouteValues.TryGetValue("siteKey", out var rv) ? rv?.ToString() : null);

        string[]? shopOrigins = null;
        if (siteKey is not null
            && PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized)
            && http.RequestServices.GetService<PostgresShopStore>() is { } shopStore)
        {
            var shop = await shopStore.GetBySiteKeyAsync(normalized, token);
            shopOrigins = shop?.AllowedOrigins;
        }

        // If the request came directly with a non-empty Origin and no X-Embed-Origin, also allow when shopOrigins is empty
        // and Origin matches serverOrigins; otherwise require OriginValidator approval.
        return OriginValidator.IsOriginAllowed(effectiveOrigin, security.ServerOrigins, shopOrigins);
    }

    internal static bool HasAllowedOrigin(HttpContext http)
    {
        var security = http.RequestServices.GetService<SecurityOptions>() ?? SecurityOptions.FromSettings();
        return OriginValidator.IsServerOrigin(http.Request.Headers.Origin.ToString(), security.ServerOrigins);
    }

    private static async Task<IResult> AdminSessionAsync(HttpContext http, AdminAuthService auth, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        var session = await auth.ResolveSessionAsync(http, token);
        return Results.Ok(new
        {
            enabled = session.Enabled,
            authenticated = session.Authenticated,
            hasUsers = session.HasUsers,
            hasAdminKey = session.HasAdminKey,
            user = session.User
        });
    }

    private static async Task<IResult> AdminBootstrapAsync(AdminBootstrapRequest request, HttpContext http,
        AdminAuthService auth, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresAdminStore>() is not { } adminStore)
            return PostgresUnavailable();

        try
        {
            if (await adminStore.HasAnyUsersAsync(token))
                return Results.Conflict(new { error = "Hệ thống đã có tài khoản Admin. Hãy đăng nhập bằng tài khoản hiện có." });

            var created = await adminStore.CreateUserAsync(
                new CreateAdminUserRequest(
                    request.Username ?? "",
                    request.Password ?? "",
                    request.DisplayName,
                    PostgresAdminStore.SuperAdminRole),
                token);
            auth.SignInUser(http, created);
            return Results.Ok(new
            {
                ok = true,
                user = new AdminPrincipal(created.Id, created.Username, created.DisplayName, created.Role, created.SiteKeys)
            });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to bootstrap admin ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> AdminLoginAsync(AdminLoginRequest request, HttpContext http,
        AdminAuthService auth, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(request.Username) || !string.IsNullOrWhiteSpace(request.Password))
        {
            if (http.RequestServices.GetService<PostgresAdminStore>() is not { } adminStore)
                return Results.Json(new { error = "PostgreSQL chưa sẵn sàng để xác thực tài khoản." }, statusCode: StatusCodes.Status503ServiceUnavailable);

            var dbUser = await adminStore.AuthenticateAsync(request.Username, request.Password, token);
            if (dbUser is null)
                return Results.Json(new { error = "Tên đăng nhập hoặc mật khẩu không đúng (hoặc tài khoản đã bị khóa)." }, statusCode: StatusCodes.Status401Unauthorized);

            auth.SignInUser(http, dbUser);
            return Results.Ok(new
            {
                ok = true,
                enabled = true,
                user = new AdminPrincipal(dbUser.Id, dbUser.Username, dbUser.DisplayName, dbUser.Role, dbUser.SiteKeys)
            });
        }

        if (auth.HasAdminKey && auth.VerifyKey(request.Key))
        {
            auth.SignInKey(http);
            return Results.Ok(new
            {
                ok = true,
                enabled = true,
                user = new AdminPrincipal(null, "admin-key", "Admin Key", PostgresAdminStore.SuperAdminRole, [])
            });
        }

        return Results.Json(new { error = "Thông tin đăng nhập không hợp lệ." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    private static IResult AdminLogoutAsync(HttpContext http, AdminAuthService auth)
    {
        auth.SignOut(http);
        return Results.Ok(new { ok = true });
    }

    private static async Task<IResult> ListAdminUsersAsync(HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.RequestServices.GetService<PostgresAdminStore>() is not { } store)
            return PostgresUnavailable();
        return Results.Ok(new { users = await store.ListAsync(token) });
    }

    private static async Task<IResult> CreateAdminUserAsync(CreateAdminUserRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresAdminStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            var user = await store.CreateUserAsync(request, token);
            return Results.Ok(new { user });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> UpdateAdminUserAsync(Guid id, UpdateAdminUserRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresAdminStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            var user = await store.UpdateUserAsync(id, request, token);
            return user is null
                ? Results.NotFound(new { error = "Không tìm thấy tài khoản Admin." })
                : Results.Ok(new { user });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> DeleteAdminUserAsync(Guid id, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresAdminStore>() is not { } store)
            return PostgresUnavailable();

        var session = GetSession(http);
        if (session.User?.Id == id)
            return Results.BadRequest(new { error = "Không thể tự xóa tài khoản đang đăng nhập." });

        try
        {
            bool deleted = await store.DeleteUserAsync(id, token);
            return deleted ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Không tìm thấy tài khoản Admin." });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> CapabilitiesAsync(HttpContext http, ChatReplyService replies, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        var snapshot = await replies.LoadCatalogAsync(useCatalog: true, catalogKinds: null, token);
        var records = snapshot.Records ?? [];
        bool visionEnabled = !string.Equals(AppSettings.Get("Chat:VisionEnabled", "AICHAT_VISION_ENABLED"),
            "false", StringComparison.OrdinalIgnoreCase);
        bool thinkingEnabled = !string.Equals(AppSettings.Get("Chat:ThinkingEnabled", "AICHAT_THINKING_ENABLED"),
            "false", StringComparison.OrdinalIgnoreCase);
        string reasoningEffort = ChatReplyService.TryValidateReasoningEffort(
            AppSettings.Get("Chat:ReasoningEffort", "AICHAT_REASONING_EFFORT"), out string? cfgEffort)
            && cfgEffort is not null && cfgEffort != "none"
            ? cfgEffort
            : "medium";
        bool imageSearchAvailable = http.RequestServices.GetService<CatalogSearch>() is not null
            && records.Any(item => !string.IsNullOrWhiteSpace(item.ImageUrl));
        var webSearchClient = http.RequestServices.GetService<IWebSearchClient>();
        var sttClient = http.RequestServices.GetService<ISpeechToTextClient>();
        var ttsClient = http.RequestServices.GetService<ITextToSpeechClient>();
        var postgres = http.RequestServices.GetService<PostgresDatabase>();
        bool postgresConnected = postgres is not null && (postgres.SchemaReady || await postgres.TryInitializeAsync(token));
        string[] categories = records.Select(item => item.Category)
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Select(category => category!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var security = http.RequestServices.GetRequiredService<SecurityOptions>();
        var adminAuth = http.RequestServices.GetRequiredService<AdminAuthService>();
        var session = await adminAuth.ResolveSessionAsync(http, token);
        return Results.Ok(new
        {
            model = ChatClientFactory.Model,
            visionEnabled,
            thinkingEnabled,
            reasoningEffort,
            reasoningEfforts = new[] { "low", "medium", "high", "xhigh" },
            imageSearchAvailable,
            webSearchAvailable = webSearchClient is not null,
            webSearchModel = (webSearchClient as GatewayWebSearchClient)?.Model,
            sttAvailable = sttClient is not null,
            sttModel = (sttClient as GatewaySpeechToTextClient)?.Model,
            sttLanguage = (sttClient as GatewaySpeechToTextClient)?.DefaultLanguage,
            ttsAvailable = ttsClient is not null,
            ttsModel = (ttsClient as GatewayTextToSpeechClient)?.Model,
            ttsFallbackModel = (ttsClient as GatewayTextToSpeechClient)?.FallbackModel,
            security = new
            {
                adminAuthEnabled = session.Enabled,
                adminUsersCounted = session.HasUsers,
                adminKeyConfigured = session.HasAdminKey,
                rateLimitEnabled = security.RateLimitEnabled,
                chatPerMinutePerIp = security.ChatPerMinutePerIp,
                chatPerMinutePerShop = security.ChatPerMinutePerShop,
                expensivePerMinutePerIp = security.ExpensivePerMinutePerIp,
                sttPerMinutePerIp = security.SttPerMinutePerIp,
                ttsPerMinutePerIp = security.TtsPerMinutePerIp
            },
            postgres = new
            {
                configured = postgres is not null,
                connected = postgresConnected,
                error = postgres is { SchemaReady: false } ? postgres.LastError : null
            },
            catalog = new
            {
                available = snapshot.Records is not null,
                demo = snapshot.HasDemoProducts,
                versioned = snapshot.Versioned,
                total = records.Length,
                products = records.Count(item => item.RecordKind == CatalogData.Product),
                services = records.Count(item => item.RecordKind == CatalogData.Service),
                knowledge = records.Count(item => item.RecordKind == CatalogData.Knowledge),
                categories
            },
            channels = new[] { "web", "robot", "api" },
            catalogKinds = new[] { CatalogData.Product, CatalogData.Service, CatalogData.Knowledge },
            plugins = new[] { "sales", "robot", "web_search" }
        });
    }

    private static IResult PostgresUnavailable() => Results.Json(
        new { error = "PostgreSQL chưa được cấu hình hoặc chưa sẵn sàng." },
        statusCode: StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> ListChatsAsync(HttpContext http, string? q, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            var session = GetSession(http);
            var chats = await store.ListAsync(q, token,
                AdminAuthService.IsSuperAdmin(session) ? null : session.User?.SiteKeys ?? []);
            return Results.Ok(new { chats });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to list chats from PostgreSQL ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> ImportChatsAsync(ImportChatsRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return PostgresUnavailable();
        ConversationDto[]? chatsToImport = request.Chats;
        if (chatsToImport is null || chatsToImport.Length > 200)
            return Results.BadRequest(new { error = "Danh sách import không hợp lệ (tối đa 200 cuộc trò chuyện)." });

        var session = GetSession(http);
        if (!AdminAuthService.IsSuperAdmin(session)
            && chatsToImport.Any(chat => !AdminAuthService.CanAccessShop(session, PostgresConversationStore.ConversationSiteKey(chat))))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        try
        {
            int imported = await store.ImportMissingAsync(chatsToImport, token);
            return Results.Ok(new { imported });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to import chats to PostgreSQL ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> UpsertChatAsync(Guid id, ConversationDto chat, HttpContext http, CancellationToken token)
    {
        if (id == Guid.Empty) return Results.BadRequest(new { error = "ID cuộc trò chuyện không hợp lệ." });
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return PostgresUnavailable();

        var session = GetSession(http);
        try
        {
            var existingChat = await store.GetAsync(id, token);
            if (!AdminAuthService.IsSuperAdmin(session)
                && ((existingChat is not null && !AdminAuthService.CanAccessShop(session, PostgresConversationStore.ConversationSiteKey(existingChat)))
                    || !AdminAuthService.CanAccessShop(session, PostgresConversationStore.ConversationSiteKey(chat))))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var saved = await store.UpsertAsync(chat with { Id = id }, token);
            return Results.Ok(new { chat = saved });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to upsert chat {ChatId} ({Type}): {Message}", id, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> PatchChatAsync(Guid id, ConversationPatchDto patch, HttpContext http, CancellationToken token)
    {
        if (id == Guid.Empty) return Results.BadRequest(new { error = "ID cuộc trò chuyện không hợp lệ." });
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return PostgresUnavailable();

        var session = GetSession(http);
        try
        {
            var existingChat = await store.GetAsync(id, token);
            if (existingChat is not null && !AdminAuthService.IsSuperAdmin(session))
            {
                string? oldSite = PostgresConversationStore.ConversationSiteKey(existingChat);
                string? newSite = patch.Settings is { } settings
                    ? PostgresConversationStore.SiteKeyFromSettings(settings)
                    : oldSite;
                if (!AdminAuthService.CanAccessShop(session, oldSite) || !AdminAuthService.CanAccessShop(session, newSite))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            bool found = await store.PatchAsync(id, patch, token);
            return found ? Results.Ok(new { ok = true }) : Results.NotFound();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to patch chat {ChatId} ({Type}): {Message}", id, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> DeleteChatAsync(Guid id, HttpContext http, CancellationToken token)
    {
        if (id == Guid.Empty) return Results.BadRequest(new { error = "ID cuộc trò chuyện không hợp lệ." });
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return PostgresUnavailable();

        var session = GetSession(http);
        try
        {
            var existingChat = await store.GetAsync(id, token);
            if (existingChat is not null && !AdminAuthService.IsSuperAdmin(session)
                && !AdminAuthService.CanAccessShop(session, PostgresConversationStore.ConversationSiteKey(existingChat)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            await store.DeleteAsync(id, token);
            return Results.Ok(new { ok = true });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to delete chat {ChatId} ({Type}): {Message}", id, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> ListShopsAsync(HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            var shops = await store.ListAsync(token);
            var session = GetSession(http);
            if (!AdminAuthService.IsSuperAdmin(session))
                shops = shops.Where(s => AdminAuthService.CanAccessShop(session, s.SiteKey)).ToList();
            return Results.Ok(new { shops });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to list shops ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> UpsertShopAsync(UpsertShopRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();

        var session = GetSession(http);
        if (!AdminAuthService.IsSuperAdmin(session))
        {
            if (!PostgresShopStore.TryNormalizeSiteKey(request.SiteKey, out string targetKey)
                || !AdminAuthService.CanAccessShop(session, targetKey)
                || await store.GetBySiteKeyAsync(targetKey, token) is null)
            {
                return Results.Json(new { error = "Bạn không có quyền tạo mới hoặc sửa shop này." }, statusCode: StatusCodes.Status403Forbidden);
            }
        }

        try
        {
            var shop = await store.UpsertShopAsync(request, token);
            return Results.Ok(new { shop });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to upsert shop ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> SeedDemoShopsAsync(HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            var shops = await store.SeedDemoShopsAsync(token);
            return Results.Ok(new { shops });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to seed demo shops ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> DeleteShopAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            bool deleted = await store.DeleteShopAsync(normalized, token);
            return deleted ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = $"Không tìm thấy shop '{normalized}'." });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to delete shop {SiteKey} ({Type}): {Message}", normalized, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> GetShopWidgetConfigAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();

        try
        {
            var shop = await store.GetBySiteKeyAsync(normalized, token);
            if (shop is null)
                return Results.NotFound(new { error = $"Không tìm thấy shop '{normalized}'." });
            return Results.Ok(new
            {
                siteKey = shop.SiteKey,
                name = shop.Name,
                industry = shop.Industry,
                widgetConfig = shop.WidgetConfig,
                allowedOrigins = shop.AllowedOrigins ?? []
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to load widget config for {SiteKey} ({Type}): {Message}", normalized, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> SaveShopWidgetConfigAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();
        if (!AdminAuthService.CanAccessShop(GetSession(http), normalized))
            return Results.Json(new { error = "Bạn không có quyền chỉnh sửa widget của shop này." }, statusCode: StatusCodes.Status403Forbidden);

        JsonElement payload;
        try
        {
            payload = await http.Request.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, token);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Payload cấu hình widget không hợp lệ." });
        }

        try
        {
            var shop = await store.UpdateWidgetConfigAsync(normalized, payload, token);
            return shop is null
                ? Results.NotFound(new { error = $"Không tìm thấy shop '{normalized}'." })
                : Results.Ok(new { shop });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to save widget config for {SiteKey} ({Type}): {Message}", normalized, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> ListShopCatalogAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();
        if (!AdminAuthService.CanAccessShop(GetSession(http), normalized))
            return Results.Json(new { error = "Bạn không có quyền xem catalog của shop này." }, statusCode: StatusCodes.Status403Forbidden);

        string? kindFilter = CatalogData.Clean(http.Request.Query["kind"].ToString())?.ToLowerInvariant();
        if (kindFilter is not null && kindFilter is not (CatalogData.Product or CatalogData.Service or CatalogData.Knowledge))
            return Results.BadRequest(new { error = "Loại bản ghi chỉ nhận product, service hoặc knowledge." });
        string searchQuery = http.Request.Query["q"].ToString().Trim();
        string foldedQuery = string.IsNullOrWhiteSpace(searchQuery) ? "" : CatalogText.Fold(searchQuery);

        try
        {
            var items = await store.LoadCatalogAsync(normalized, token);
            IEnumerable<CatalogItem> filtered = items;
            if (kindFilter is not null)
                filtered = filtered.Where(item => string.Equals(item.RecordKind, kindFilter, StringComparison.OrdinalIgnoreCase));
            if (foldedQuery.Length > 0)
            {
                string[] terms = foldedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                filtered = filtered.Where(item =>
                {
                    string haystack = CatalogText.Fold(CatalogText.For(item));
                    return terms.All(term => haystack.Contains(term, StringComparison.Ordinal));
                });
            }

            var matched = filtered.ToArray();
            return Results.Ok(new
            {
                siteKey = normalized,
                total = matched.Length,
                items = matched.Take(200).Select(item => new
                {
                    id = item.RecordId,
                    kind = item.RecordKind,
                    sku = item.Sku,
                    title = item.Title,
                    text = item.Text,
                    category = item.Category,
                    price = item.Price,
                    availability = item.Availability,
                    dimensions = item.Dimensions,
                    imageUrl = item.ImageUrl,
                    productUrl = item.ProductUrl,
                    attributes = item.Attributes
                })
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to list catalog for {SiteKey} ({Type}): {Message}", normalized, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> ImportShopCatalogAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return PostgresUnavailable();
        if (!AdminAuthService.CanAccessShop(GetSession(http), normalized))
            return Results.Json(new { error = "Bạn không có quyền import catalog cho shop này." }, statusCode: StatusCodes.Status403Forbidden);

        bool replaceAll = false;
        bool isCsv = false;
        string content;

        if (http.Request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await http.Request.ReadFormAsync(token);
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest(new { error = "Tệp dataset tải lên không hợp lệ." });
            }

            var file = form.Files["file"] ?? form.Files.FirstOrDefault();
            if (file is null || file.Length is 0 or > 8 * 1024 * 1024)
                return Results.BadRequest(new { error = "Chọn tệp .csv hoặc .json hợp lệ (tối đa 8 MB)." });

            if (bool.TryParse(form["replaceAll"].ToString(), out bool parsedReplace))
                replaceAll = parsedReplace;

            string ext = Path.GetExtension(file.FileName ?? "").ToLowerInvariant();
            string formatHint = form["format"].ToString().Trim().ToLowerInvariant();
            isCsv = formatHint == "csv"
                || ext == ".csv"
                || (ext != ".json" && (file.ContentType?.Contains("csv", StringComparison.OrdinalIgnoreCase) ?? false));

            await using var stream = file.OpenReadStream();
            using var reader = new StreamReader(stream);
            content = await reader.ReadToEndAsync(token);
        }
        else
        {
            ShopCatalogImportBody? body;
            try
            {
                body = await http.Request.ReadFromJsonAsync<ShopCatalogImportBody>(JsonSerializerOptions.Web, token);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Payload JSON import không hợp lệ." });
            }

            if (body is null || string.IsNullOrWhiteSpace(body.Content))
                return Results.BadRequest(new { error = "Nội dung dataset (content) không được để trống." });

            content = body.Content;
            replaceAll = body.ReplaceAll == true;
            isCsv = string.Equals(body.Format?.Trim(), "csv", StringComparison.OrdinalIgnoreCase);
        }

        CatalogData parsed;
        try
        {
            parsed = isCsv ? CatalogData.ParseCsv(content) : CatalogData.ParseJson(content);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        try
        {
            var result = await store.ImportCatalogAsync(normalized, parsed.Records, replaceAll, token);
            return Results.Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to import catalog for shop {SiteKey} ({Type}): {Message}", normalized, ex.GetType().Name, ex.Message);
            return PostgresUnavailable();
        }
    }

    private static async Task<IResult> PromptPreviewAsync(PromptPreviewRequest request, HttpContext http,
        ChatReplyService replies, CancellationToken token)
    {
        if (!TryParseOverrides(http.Request.Query, request.Channel, request.Domain, request.UseCatalog,
                bodyVisionEnabled: null, request.CatalogKinds, request.UseWebSearch, request.UseRobot, request.SiteKey, out var options, out string? queryError))
        {
            return Results.BadRequest(new { error = queryError });
        }

        if (ValidateCustomization(request.Context, options.Channel, options.Domain, request.AddOns, options.CatalogKinds, options.SiteKey) is { } validationError)
        {
            return Results.BadRequest(new { error = validationError });
        }

        string prompt = await replies.PreviewPromptAsync(request.Context, options.Channel, options.Domain,
            request.AddOns, options.UseCatalog, options.CatalogKinds, options.UseWebSearch, options.UseRobot, options.SiteKey, token);
        return Results.Ok(new
        {
            prompt,
            channel = PromptComposer.ParseChannel(options.Channel).ToString().ToLowerInvariant(),
            domain = CatalogData.Clean(options.Domain),
            useCatalog = options.UseCatalog != false,
            useWebSearch = options.UseWebSearch == true,
            useRobot = options.UseRobot == true,
            siteKey = options.SiteKey,
            catalogKinds = ChatReplyService.NormalizeCatalogKinds(options.CatalogKinds)
        });
    }

    private static async Task<IResult> CatalogPlaygroundAsync(CatalogPlaygroundRequest request, HttpContext http,
        ChatReplyService replies, ILoggerFactory loggers, CancellationToken token)
    {
        var query = http.Request.Query;
        string? searchQuery = query.TryGetValue("query", out var qVal) ? qVal.ToString() : request.Query;
        string? category = query.TryGetValue("category", out var cVal) ? cVal.ToString() : request.Category;
        string? currency = query.TryGetValue("currency", out var curVal) ? curVal.ToString() : request.Currency;
        string? availability = query.TryGetValue("availability", out var aVal) ? aVal.ToString() : request.Availability;

        decimal? maxPrice = request.MaxPrice;
        if (query.TryGetValue("maxPrice", out var mpVal) && !string.IsNullOrWhiteSpace(mpVal.ToString()))
        {
            if (!decimal.TryParse(mpVal.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedPrice) || parsedPrice < 0)
                return Results.BadRequest(new { error = "Tham số maxPrice không hợp lệ." });
            maxPrice = parsedPrice;
        }

        int offset = request.Offset;
        if (query.TryGetValue("offset", out var offVal) && !string.IsNullOrWhiteSpace(offVal.ToString()))
        {
            if (!int.TryParse(offVal.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out offset) || offset < 0)
                return Results.BadRequest(new { error = "Tham số offset không hợp lệ." });
        }

        if (!TryReadCatalogKindsQuery(query, out var queryKinds, out bool hasKindsQuery))
            return Results.BadRequest(new { error = "Tham số catalogKinds chỉ nhận product, service hoặc knowledge." });
        string[]? rawKinds = hasKindsQuery ? queryKinds : request.CatalogKinds;
        if (!ChatReplyService.TryValidateCatalogKinds(rawKinds, out var kinds))
            return Results.BadRequest(new { error = "Loại bản ghi catalog chỉ nhận product, service hoặc knowledge." });

        string? siteKey = CatalogData.Clean(query.TryGetValue("siteKey", out var skVal) ? skVal.ToString() : request.SiteKey);
        if (siteKey is not null && !PostgresShopStore.TryNormalizeSiteKey(siteKey, out siteKey))
            return Results.BadRequest(new { error = "Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'." });

        var snapshot = await replies.LoadCatalogAsync(useCatalog: true, kinds, siteKey, token);
        if (snapshot.Records is null)
        {
            return Results.Ok(new
            {
                available = false,
                demo = false,
                shop = snapshot.Shop,
                status = "unavailable",
                total = 0,
                products = Array.Empty<CatalogProduct>(),
                sources = Array.Empty<CatalogSource>()
            });
        }

        var search = http.RequestServices.GetService<CatalogSearch>();
        string? shopSourceKey = snapshot.Shop is { } activeShop ? PostgresShopStore.SourceKeyFor(activeShop.SiteKey) : null;
        var plugin = new CatalogPlugin(snapshot.Records, search, null, loggers.CreateLogger("AIChat.Playground"), snapshot.Versioned, sourceKey: shopSourceKey);
        bool hasSearchCriteria = !string.IsNullOrWhiteSpace(searchQuery)
            || !string.IsNullOrWhiteSpace(category)
            || maxPrice is not null
            || !string.IsNullOrWhiteSpace(availability);

        JsonElement result = hasSearchCriteria
            ? await plugin.SearchCatalog(searchQuery, token, includeNonProducts: true, category: category,
                maxPrice: maxPrice, currency: currency, availability: availability)
            : plugin.ReadCatalog(offset: offset, showImages: false, includeNonProducts: true);

        return Results.Ok(new
        {
            available = true,
            demo = snapshot.HasDemoProducts,
            shop = snapshot.Shop,
            result,
            products = plugin.Products,
            sources = plugin.Sources
        });
    }

    private static async Task<IResult> WebSearchPlaygroundAsync(WebSearchPlaygroundRequest request, HttpContext http,
        ILoggerFactory loggers, CancellationToken token)
    {
        if (http.RequestServices.GetService<IWebSearchClient>() is not { } client)
        {
            return Results.Json(new { error = "Chưa bật dịch vụ tìm kiếm web trên backend." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var query = http.Request.Query;
        string? searchQuery = CatalogData.Clean(query.TryGetValue("query", out var qVal) ? qVal.ToString() : request.Query);
        if (searchQuery is null || searchQuery.Length > 300)
            return Results.BadRequest(new { error = "Nhập từ khóa tìm kiếm web (1 đến 300 ký tự)." });

        int maxResults = request.MaxResults;
        if (query.TryGetValue("maxResults", out var mrVal) && !string.IsNullOrWhiteSpace(mrVal.ToString()))
        {
            if (!int.TryParse(mrVal.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out maxResults))
                return Results.BadRequest(new { error = "Tham số maxResults không hợp lệ." });
        }

        string searchType = query.TryGetValue("searchType", out var stVal) && !string.IsNullOrWhiteSpace(stVal.ToString())
            ? stVal.ToString() : (request.SearchType ?? "web");

        var plugin = new WebSearchPlugin(client, loggers.CreateLogger("AIChat.Playground.WebSearch"));
        var result = await plugin.SearchWeb(searchQuery, maxResults, searchType, token);
        return Results.Ok(new
        {
            available = true,
            result,
            images = plugin.Images,
            sources = plugin.Sources
        });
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
        IYouTubeSearchClient youtube,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime)
    {
        if (!IsValidYouTubeVideoId(videoId))
            return Results.BadRequest(new { error = "Mã video YouTube không hợp lệ." });

        CancellationToken stopping = lifetime.ApplicationStopping;
        _ = Task.Run(() => youtube.ResolveAudioStreamAsync(videoId, stopping), stopping);
        return Results.Accepted(value: new { videoId, status = "prefetching" });
    }

    private static async Task<IResult> RobotYouTubeAudioAsync(string videoId, HttpContext http,
        IYouTubeSearchClient youtube, ILoggerFactory loggers, CancellationToken token)
    {
        if (!IsValidYouTubeVideoId(videoId))
        {
            return Results.BadRequest(new { error = "Mã video YouTube không hợp lệ." });
        }

        if (!string.IsNullOrWhiteSpace(http.Request.Query["retry"].ToString()))
            youtube.InvalidateAudioUrl(videoId, TimeSpan.FromSeconds(5));

        var log = loggers.CreateLogger("AIChat.YouTubeAudio");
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

    private static async Task<IResult> TranscribeAsync(HttpContext http, ILoggerFactory loggers, CancellationToken token)
    {
        if (http.RequestServices.GetService<ISpeechToTextClient>() is not { } stt)
        {
            return Results.Json(new { error = "Chưa bật dịch vụ chuyển giọng nói thành văn bản (STT) trên backend." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!http.Request.HasFormContentType)
            return Results.BadRequest(new { error = "Yêu cầu STT phải gửi dạng multipart/form-data kèm tệp âm thanh." });

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(token);
        }
        catch (InvalidDataException)
        {
            return Results.BadRequest(new { error = "Tệp âm thanh hoặc dữ liệu tải lên không hợp lệ." });
        }

        var file = form.Files["file"] ?? form.Files.FirstOrDefault();
        if (file is null || !SpeechAudioValidation.IsSupported(file.FileName, file.ContentType, file.Length))
        {
            return Results.BadRequest(new { error = "Chọn tệp âm thanh hợp lệ (MP3, WAV, M4A, WebM, OGG, FLAC) tối đa 25 MB." });
        }

        string? language = CatalogData.Clean(http.Request.Query.TryGetValue("language", out var qLang)
            ? qLang.ToString()
            : form["language"].ToString());
        if (language?.Length > 16)
            return Results.BadRequest(new { error = "Mã ngôn ngữ không hợp lệ." });

        string? prompt = CatalogData.Clean(form["prompt"].ToString());
        if (prompt?.Length > 500)
            return Results.BadRequest(new { error = "Gợi ý nhận diện không được vượt quá 500 ký tự." });

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await stt.TranscribeAsync(
                new SpeechTranscriptionRequest(stream, file.FileName, file.ContentType, language, prompt),
                token);
            return Results.Ok(new
            {
                text = result.Text,
                model = result.Model,
                language = result.Language
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested
            && ex is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
        {
            var cause = ex.GetBaseException();
            loggers.CreateLogger("AIChat.STT").LogWarning(
                "Speech transcription failed. HTTP={Status} Cause={Cause} Message={Message}",
                (ex as HttpRequestException)?.StatusCode,
                cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name,
                ex.Message);
            return Results.Json(new { error = "Dịch vụ nhận diện giọng nói (STT) chưa trả kết quả. Hãy thử lại." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> SynthesizeSpeechAsync(TtsRequest request, HttpContext http, ILoggerFactory loggers, CancellationToken token)
    {
        if (http.RequestServices.GetService<ITextToSpeechClient>() is not { } tts)
        {
            return Results.Json(new { error = "Chưa bật dịch vụ đọc giọng nói (TTS) trên backend." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        string? input = CatalogData.Clean(request.Input);
        if (string.IsNullOrWhiteSpace(input))
            return Results.BadRequest(new { error = "Nội dung cần đọc không được để trống." });
        if (input.Length > 2000)
            return Results.BadRequest(new { error = "Nội dung cần đọc tối đa 2000 ký tự." });

        try
        {
            var result = await tts.SynthesizeStreamAsync(
                new SpeechSynthesisRequest(input, request.Model, request.Language),
                token);
            http.Response.RegisterForDisposeAsync(result);
            return Results.Stream(result.AudioStream, result.ContentType);
        }
        catch (Exception ex) when (!token.IsCancellationRequested
            && ex is HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            var cause = ex.GetBaseException();
            loggers.CreateLogger("AIChat.TTS").LogWarning(
                "Speech synthesis failed. HTTP={Status} Cause={Cause}",
                (ex as HttpRequestException)?.StatusCode,
                cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name);
            return Results.Json(new { error = "Dịch vụ đọc giọng nói (TTS) chưa trả kết quả. Hãy thử lại." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    public sealed record TtsRequest(string? Input, string? Model = null, string? Language = null);

    private static List<object>? cachedTtsVoices;
    private static DateTimeOffset cachedTtsVoicesAt;

    private static string ResolveTtsVoicesUrl() =>
        CatalogData.Clean(AppSettings.Get("Tts:VoicesUrl", "AICHAT_TTS_VOICES_URL"))
        ?? CatalogData.Clean(AppSettings.Get("Tts:ColabVoicesUrl", "AICHAT_TTS_COLAB_VOICES_URL"))
        ?? "https://bonthaitu2022--vieneu-tts-vieneuservice-web.modal.run/v1/audio/voices";

    private static async Task<List<object>?> RefreshTtsVoicesCacheAsync(HttpClient client, CancellationToken token)
    {
        string? voicesUrl = ResolveTtsVoicesUrl();
        if (string.IsNullOrWhiteSpace(voicesUrl))
            return [];

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            using var res = await client.GetAsync(voicesUrl, linked.Token);
            if (!res.IsSuccessStatusCode)
                return cachedTtsVoices;

            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(linked.Token), cancellationToken: linked.Token);
            if (doc.RootElement.TryGetProperty("voices", out var voicesEl) && voicesEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<object>();
                foreach (var item in voicesEl.EnumerateArray())
                {
                    string? id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    string? desc = item.TryGetProperty("description", out var descEl) ? descEl.GetString() : null;
                    string? model = item.TryGetProperty("model", out var modelEl) ? modelEl.GetString() : null;
                    bool cloned = item.TryGetProperty("cloned", out var clonedEl) && clonedEl.ValueKind == JsonValueKind.True;
                    if (!string.IsNullOrWhiteSpace(model))
                        list.Add(new { id = id ?? model, description = desc ?? id ?? model, model, cloned });
                }
                if (list.Count > 0)
                {
                    cachedTtsVoices = list;
                    cachedTtsVoicesAt = DateTimeOffset.UtcNow;
                }
                return list;
            }
        }
        catch { /* Return cached/empty when external TTS endpoint is asleep or unreachable. */ }
        return cachedTtsVoices;
    }

    private static async Task<IResult> ListTtsVoicesAsync(HttpContext http, CancellationToken token)
    {
        bool refresh = string.Equals(http.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);
        if (!refresh && cachedTtsVoices is { Count: > 0 } && DateTimeOffset.UtcNow - cachedTtsVoicesAt < TimeSpan.FromHours(6))
            return Results.Ok(new { voices = cachedTtsVoices });

        var client = http.RequestServices.GetRequiredService<HttpClient>();
        var list = await RefreshTtsVoicesCacheAsync(client, token);
        return Results.Ok(new { voices = list ?? cachedTtsVoices ?? [] });
    }

    private static string ResolveModalBaseUrl()
    {
        string voicesUrl = ResolveTtsVoicesUrl();
        return voicesUrl.EndsWith("/v1/audio/voices", StringComparison.OrdinalIgnoreCase)
            ? voicesUrl[..^"/v1/audio/voices".Length]
            : voicesUrl.TrimEnd('/');
    }

    private static IResult WarmupVoiceEngineAsync(HttpContext http)
    {
        string healthUrl = ResolveModalBaseUrl() + "/health";
        var client = http.RequestServices.GetRequiredService<HttpClient>();
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                Task healthTask = Task.Run(async () =>
                {
                    try
                    {
                        using var _ = await client.GetAsync(healthUrl, cts.Token);
                    }
                    catch { /* Best-effort health ping. */ }
                }, cts.Token);
                if (cachedTtsVoices is not { Count: > 0 })
                {
                    await Task.WhenAll(healthTask, RefreshTtsVoicesCacheAsync(client, cts.Token));
                }
                else
                {
                    await healthTask;
                }
            }
            catch { /* Best-effort background warmup. */ }
        });
        return Results.Accepted();
    }

    private static async Task<IResult> CloneTtsVoiceAsync(HttpContext http, CancellationToken token)
    {
        if (!http.Request.HasFormContentType)
            return Results.BadRequest(new { error = "Yêu cầu clone giọng phải gửi dạng multipart/form-data." });

        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(token); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "Dữ liệu tải lên không hợp lệ." }); }

        string? name = CatalogData.Clean(form["name"].ToString());
        if (string.IsNullOrWhiteSpace(name))
            return Results.BadRequest(new { error = "Nhập tên giọng đọc muốn tạo." });

        var file = form.Files["file"] ?? form.Files.FirstOrDefault();
        if (file is null || !SpeechAudioValidation.IsSupported(file.FileName, file.ContentType, file.Length))
            return Results.BadRequest(new { error = "Chọn tệp âm thanh hợp lệ (MP3, WAV, M4A, WebM, OGG) tối đa 15 MB." });

        string? refText = CatalogData.Clean(form["refText"].ToString());
        string cloneUrl = ResolveModalBaseUrl() + "/v1/audio/voices/clone";
        var client = http.RequestServices.GetRequiredService<HttpClient>();

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(TimeSpan.FromSeconds(45));

            using var outbound = new MultipartFormDataContent();
            var nameContent = new StringContent(name);
            nameContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = "\"name\"" };
            outbound.Add(nameContent);

            if (!string.IsNullOrWhiteSpace(refText))
            {
                var refContent = new StringContent(refText);
                refContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = "\"ref_text\"" };
                outbound.Add(refContent);
            }

            await using var stream = file.OpenReadStream();
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms, linked.Token);
            var fileContent = new ByteArrayContent(ms.ToArray());
            string safeFileName = Path.GetFileName(file.FileName).Replace("\"", "", StringComparison.Ordinal);
            fileContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data")
            {
                Name = "\"file\"",
                FileName = $"\"{safeFileName}\""
            };
            outbound.Add(fileContent);

            using var res = await client.PostAsync(cloneUrl, outbound, linked.Token);
            string body = await res.Content.ReadAsStringAsync(linked.Token);
            if (!res.IsSuccessStatusCode)
                return Results.Json(new { error = $"Không clone được giọng (HTTP {(int)res.StatusCode})." }, statusCode: StatusCodes.Status502BadGateway);

            cachedTtsVoices = null;
            return Results.Content(body, "application/json");
        }
        catch
        {
            return Results.Json(new { error = "Không kết nối được dịch vụ clone giọng trên Modal." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task ReplyAsync(ChatRequest request, HttpContext http, ChatReplyService replies, bool robotProfile)
    {
        if (!TryParseOverrides(http.Request.Query, request.Channel, request.Domain, request.UseCatalog,
                request.VisionEnabled, request.CatalogKinds, request.UseWebSearch, request.UseRobot, request.SiteKey,
                request.ThinkingEnabled, request.ReasoningEffort, out var options, out string? queryError))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync(queryError!);
            return;
        }

        string? effectiveChannel = robotProfile ? (options.Channel ?? "robot") : options.Channel;
        bool isRobotRequest = robotProfile
            || options.UseRobot == true
            || string.Equals(effectiveChannel, "robot", StringComparison.OrdinalIgnoreCase);
        var effectiveRequest = request with
        {
            Channel = effectiveChannel,
            Domain = options.Domain,
            UseCatalog = robotProfile ? (options.UseCatalog ?? false) : options.UseCatalog,
            VisionEnabled = options.VisionEnabled,
            CatalogKinds = options.CatalogKinds,
            UseWebSearch = options.UseWebSearch,
            UseRobot = robotProfile ? (options.UseRobot ?? true) : options.UseRobot,
            SiteKey = options.SiteKey,
            ThinkingEnabled = isRobotRequest ? false : options.ThinkingEnabled,
            ReasoningEffort = isRobotRequest ? "none" : options.ReasoningEffort
        };

        if (ValidateCustomization(effectiveRequest.Context, effectiveRequest.Channel, effectiveRequest.Domain,
                effectiveRequest.AddOns, effectiveRequest.CatalogKinds, effectiveRequest.SiteKey,
                effectiveRequest.ReasoningEffort) is { } customizationError)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync(customizationError);
            return;
        }

        if (effectiveRequest.SiteKey is not null
            && !await IsWidgetOriginAllowedAsync(http, effectiveRequest.SiteKey, http.RequestAborted))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(
                new { error = "Tên miền hiện tại chưa được cấp phép nhúng widget cho shop này." },
                http.RequestAborted);
            return;
        }

        if (effectiveRequest.Messages is not { Length: > 0 } messages
            || !ChatContext.IsValidSummary(effectiveRequest.Summary) || messages.Length % 2 == 0
            || messages.Where((message, index) => message is null || message.Role != (index % 2 == 0 ? "user" : "assistant")
                || string.IsNullOrWhiteSpace(message.Text) && !(effectiveRequest.ImageData is not null && index == messages.Length - 1)).Any())
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync("Lịch sử tin nhắn hoặc ngữ cảnh không hợp lệ.");
            return;
        }

        http.Response.ContentType = "application/x-ndjson";
        http.Response.Headers.CacheControl = "no-store";
        if (effectiveRequest.ImageData is { } data && !CatalogQueryImage.IsValid(data))
        {
            await WriteAsync(http, new { error = "Ảnh phải là PNG, JPEG hoặc WebP và không quá 4 MB." });
            return;
        }

        using var writeLock = new SemaphoreSlim(1, 1);
        try
        {
            ChatCompletion reply = await replies.ReplyAsync(effectiveRequest, messages,
                delta => WriteAsync(http, new { delta }, writeLock),
                status => WriteAsync(http, new { status }, writeLock),
                isRobotRequest ? null : reasoning => WriteAsync(http, new { reasoning }, writeLock),
                http.TraceIdentifier, http.RequestAborted);
            await WriteAsync(http, new
            {
                done = true, summary = reply.Summary, summarizedMessages = reply.Covered,
                images = reply.Images, products = reply.Products, sources = reply.Sources,
                actions = reply.Actions ?? [],
                elapsedMs = reply.ElapsedMs
            }, writeLock);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
        catch (ChatReplyException ex) { await WriteAsync(http, new { error = ex.Message }, writeLock); }
    }

    private static bool TryParseOverrides(IQueryCollection query, string? bodyChannel, string? bodyDomain,
        bool? bodyUseCatalog, bool? bodyVisionEnabled, string[]? bodyCatalogKinds, bool? bodyUseWebSearch,
        bool? bodyUseRobot, string? bodySiteKey, out ParsedOptions options, out string? error) =>
        TryParseOverrides(query, bodyChannel, bodyDomain, bodyUseCatalog, bodyVisionEnabled, bodyCatalogKinds,
            bodyUseWebSearch, bodyUseRobot, bodySiteKey, null, null, out options, out error);

    private static bool TryParseOverrides(IQueryCollection query, string? bodyChannel, string? bodyDomain,
        bool? bodyUseCatalog, bool? bodyVisionEnabled, string[]? bodyCatalogKinds, bool? bodyUseWebSearch,
        bool? bodyUseRobot, string? bodySiteKey, bool? bodyThinkingEnabled, string? bodyReasoningEffort,
        out ParsedOptions options, out string? error)
    {
        string? channel = query.TryGetValue("channel", out var chVal) && !string.IsNullOrWhiteSpace(chVal.ToString())
            ? chVal.ToString().Trim() : bodyChannel;
        string? domain = query.TryGetValue("domain", out var domVal)
            ? domVal.ToString() : bodyDomain;

        bool? useCatalog = bodyUseCatalog;
        if (query.TryGetValue("useCatalog", out var ucVal) && !string.IsNullOrWhiteSpace(ucVal.ToString()))
        {
            if (!bool.TryParse(ucVal.ToString(), out bool parsed))
            {
                options = default;
                error = "Tham số useCatalog phải là true hoặc false.";
                return false;
            }
            useCatalog = parsed;
        }

        bool? visionEnabled = bodyVisionEnabled;
        if ((query.TryGetValue("visionEnabled", out var visVal) || query.TryGetValue("vision", out visVal))
            && !string.IsNullOrWhiteSpace(visVal.ToString()))
        {
            if (!bool.TryParse(visVal.ToString(), out bool parsed))
            {
                options = default;
                error = "Tham số vision/visionEnabled phải là true hoặc false.";
                return false;
            }
            visionEnabled = parsed;
        }

        bool? useWebSearch = bodyUseWebSearch;
        if ((query.TryGetValue("useWebSearch", out var wsVal) || query.TryGetValue("webSearch", out wsVal))
            && !string.IsNullOrWhiteSpace(wsVal.ToString()))
        {
            if (!bool.TryParse(wsVal.ToString(), out bool parsed))
            {
                options = default;
                error = "Tham số useWebSearch/webSearch phải là true hoặc false.";
                return false;
            }
            useWebSearch = parsed;
        }

        bool? useRobot = bodyUseRobot;
        if ((query.TryGetValue("useRobot", out var rbVal) || query.TryGetValue("robot", out rbVal))
            && !string.IsNullOrWhiteSpace(rbVal.ToString()))
        {
            if (!bool.TryParse(rbVal.ToString(), out bool parsed))
            {
                options = default;
                error = "Tham số useRobot/robot phải là true hoặc false.";
                return false;
            }
            useRobot = parsed;
        }

        if (!TryReadCatalogKindsQuery(query, out var queryKinds, out bool hasKindsQuery))
        {
            options = default;
            error = "Tham số catalogKinds chỉ nhận product, service hoặc knowledge.";
            return false;
        }

        string? siteKey = CatalogData.Clean(query.TryGetValue("siteKey", out var skVal) ? skVal.ToString() : bodySiteKey);
        if (siteKey is not null && !PostgresShopStore.TryNormalizeSiteKey(siteKey, out siteKey))
        {
            options = default;
            error = "Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'.";
            return false;
        }

        bool? thinkingEnabled = bodyThinkingEnabled;
        if ((query.TryGetValue("thinkingEnabled", out var thVal) || query.TryGetValue("thinking", out thVal))
            && !string.IsNullOrWhiteSpace(thVal.ToString()))
        {
            if (!bool.TryParse(thVal.ToString(), out bool parsed))
            {
                options = default;
                error = "Tham số thinking/thinkingEnabled phải là true hoặc false.";
                return false;
            }
            thinkingEnabled = parsed;
        }

        string? rawEffort = (query.TryGetValue("reasoningEffort", out var reVal) || query.TryGetValue("effort", out reVal))
            && !string.IsNullOrWhiteSpace(reVal.ToString())
            ? reVal.ToString()
            : bodyReasoningEffort;
        if (!ChatReplyService.TryValidateReasoningEffort(rawEffort, out string? reasoningEffort))
        {
            options = default;
            error = "Tham số reasoningEffort chỉ nhận none, low, medium, high hoặc xhigh.";
            return false;
        }

        options = new(channel, domain, useCatalog, visionEnabled, hasKindsQuery ? queryKinds : bodyCatalogKinds,
            useWebSearch, useRobot, siteKey, thinkingEnabled, reasoningEffort);
        error = null;
        return true;
    }

    private static bool TryReadCatalogKindsQuery(IQueryCollection query, out string[]? kinds, out bool present)
    {
        if (!query.TryGetValue("catalogKinds", out var values))
        {
            kinds = null;
            present = false;
            return true;
        }

        present = true;
        var split = values
            .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
        return ChatReplyService.TryValidateCatalogKinds(split, out kinds);
    }

    internal static string? ValidateCustomization(string? context, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, string[]? catalogKinds, string? siteKey = null, string? reasoningEffort = null)
    {
        if (context?.Length > 8_000)
            return "Ngữ cảnh hướng dẫn không được vượt quá 8.000 ký tự.";
        if (channel?.Length > 32)
            return "Tên kênh phản hồi không hợp lệ.";
        if (domain?.Length > 80)
            return "Tên lĩnh vực không được vượt quá 80 ký tự.";
        if (siteKey is not null && !PostgresShopStore.TryNormalizeSiteKey(siteKey, out _))
            return "Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'.";
        if (!ChatReplyService.TryValidateReasoningEffort(reasoningEffort, out _))
            return "Mức suy nghĩ (reasoningEffort) chỉ nhận none, low, medium, high hoặc xhigh.";
        if (!ChatReplyService.TryValidateCatalogKinds(catalogKinds, out _))
            return "Loại bản ghi catalog chỉ nhận product, service hoặc knowledge.";

        if (addOns is not null)
        {
            if (addOns.Count > 10)
                return "Chỉ hỗ trợ tối đa 10 instruction add-on mỗi lượt chat.";
            int totalChars = 0;
            foreach (var addOn in addOns)
            {
                if (addOn is null || string.IsNullOrWhiteSpace(addOn.Name) || addOn.Name.Trim().Length > 64)
                    return "Mỗi add-on phải có tên hợp lệ (tối đa 64 ký tự).";
                if (addOn.Content is null || addOn.Content.Length > 4_000)
                    return "Nội dung mỗi add-on không được vượt quá 4.000 ký tự.";
                if (addOn.Priority is < -100 or > 1_000)
                    return "Độ ưu tiên của add-on phải nằm trong khoảng -100 đến 1000.";
                totalChars += addOn.Content.Length;
            }
            if (totalChars > 8_000)
                return "Tổng nội dung các add-on không được vượt quá 8.000 ký tự.";
        }

        return null;
    }

    private static async Task WriteAsync(HttpContext http, object value, SemaphoreSlim? writeLock = null)
    {
        if (writeLock is not null) await writeLock.WaitAsync(http.RequestAborted);
        try
        {
            await http.Response.WriteAsync(JsonSerializer.Serialize(value, JsonSerializerOptions.Web) + "\n", http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
        }
        finally
        {
            writeLock?.Release();
        }
    }

    private readonly record struct ParsedOptions(string? Channel, string? Domain, bool? UseCatalog, bool? VisionEnabled,
        string[]? CatalogKinds, bool? UseWebSearch, bool? UseRobot, string? SiteKey,
        bool? ThinkingEnabled = null, string? ReasoningEffort = null);
}

internal sealed record PromptPreviewRequest(string? Context, string? Channel, string? Domain,
    IReadOnlyList<PromptSection>? AddOns, bool? UseCatalog, string[]? CatalogKinds, bool? UseWebSearch = null,
    bool? UseRobot = null, string? SiteKey = null);

internal sealed record CatalogPlaygroundRequest(string? Query = null, string[]? CatalogKinds = null,
    string? Category = null, decimal? MaxPrice = null, string? Currency = null, string? Availability = null,
    int Offset = 0, string? SiteKey = null);

internal sealed record ShopCatalogImportBody(string? Format, string? Content, bool? ReplaceAll = null);

internal sealed record WebSearchPlaygroundRequest(string? Query = null, int MaxResults = 2, string? SearchType = null);

internal sealed record ImportChatsRequest(ConversationDto[]? Chats);

internal sealed record AdminLoginRequest(string? Key = null, string? Username = null, string? Password = null);

internal sealed record AdminBootstrapRequest(string? Username, string? Password, string? DisplayName = null);

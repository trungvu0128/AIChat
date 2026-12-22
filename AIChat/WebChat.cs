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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace AIChat;

internal static class WebChat
{
    public static async Task RunAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddServiceDefaults("aichat");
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

                options.AddPolicy("gemini_live", http =>
                    RateLimitPartition.GetSlidingWindowLimiter(ClientIp(http), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = 15,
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
        builder.Services.AddSingleton(_ => GeminiLiveOptions.FromSettings());
        builder.Services.AddSingleton(sp => new GeminiLiveModelsClient(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<GeminiLiveOptions>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<GeminiLiveModelsClient>()));
        builder.Services.AddSingleton<IYouTubeSearchClient>(sp =>
        {
            var http = sp.GetRequiredService<HttpClient>();
            var loggers = sp.GetRequiredService<ILoggerFactory>();
            if (RemoteYouTubeSearchClient.TryCreate(http, loggers) is { } remote)
                return remote;
            return new YouTubeSearchClient(http, loggers.CreateLogger<YouTubeSearchClient>());
        });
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
                    ? await EndpointFilters.IsWidgetOriginAllowedAsync(http, siteKeyOverride: null, http.RequestAborted)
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
        app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "aichat" }));
        ShowroomEndpoints.Map(app);
        AdminEndpoints.Map(app, security);
        CapabilitiesEndpoints.Map(app);
        ConversationEndpoints.Map(app);
        ShopEndpoints.Map(app);
        SpeechEndpoints.Map(app, security);
        GeminiLiveEndpoints.Map(app, security);
        MediaAudioEndpoints.Map(app, security);
        ChatEndpoints.Map(app, chatLimiter);
        app.Logger.LogInformation("WebChat model: {Model}", ChatClientFactory.Model);

        // Temporarily disabled startup warmup/voices fetch to modal.com:
        // if (app.Services.GetService<ITextToSpeechClient>() is not null && app.Services.GetService<HttpClient>() is { } startupHttp)
        // {
        //     var stopping = app.Lifetime.ApplicationStopping;
        //     app.Lifetime.ApplicationStarted.Register(() =>
        //         _ = Task.Run(() => SpeechEndpoints.RefreshTtsVoicesCacheAsync(startupHttp, stopping), stopping));
        // }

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

}
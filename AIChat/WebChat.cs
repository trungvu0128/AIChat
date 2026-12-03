using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace AIChat;

internal static class WebChat
{
    public static async Task RunAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<QuoteInbox>();
        builder.Services.AddSingleton<CatalogStore>();
        if (OperatingSystem.IsWindows())
            builder.Logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.None);
        if (AppSettings.Get("Catalog:ApiKey", "ARK_API_KEY") is { } key && !string.IsNullOrWhiteSpace(key))
        {
            builder.Services.TryAddSingleton<HttpClient>();
            builder.Services.AddSingleton(sp => CatalogSearch.Create(sp.GetRequiredService<HttpClient>(), key));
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
        builder.Services.AddSingleton<IChatClient>(_ => new FunctionInvokingChatClient(ChatClientFactory.Create())
        {
            MaximumIterationsPerRequest = 8, AllowConcurrentInvocation = false
        });
        builder.Services.AddSingleton<ChatContext>();
        builder.Services.AddSingleton(_ => PromptComposer.CreateDefault());
        builder.Services.AddTransient<ChatReplyService>();

        await using var app = builder.Build();
        ShowroomEndpoints.Map(app);
        app.Logger.LogInformation("WebChat model: {Model}", ChatClientFactory.Model);

        app.MapGet("/api/chat/capabilities", CapabilitiesAsync);
        app.MapPost("/api/chat/prompt-preview", PromptPreviewAsync)
            .AddEndpointFilter(RequireAllowedOriginAsync);
        app.MapPost("/api/chat/playground/catalog", CatalogPlaygroundAsync)
            .AddEndpointFilter(RequireAllowedOriginAsync);
        app.MapPost("/api/chat/playground/web-search", WebSearchPlaygroundAsync)
            .AddEndpointFilter(RequireAllowedOriginAsync);
        app.MapPost("/api/chat/stt", TranscribeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(26 * 1024 * 1024))
            .AddEndpointFilter(RequireAllowedOriginAsync);
        app.MapPost("/api/chat", ReplyAsync)
            .AddEndpointFilter(RequireAllowedOriginAsync);

        await app.RunAsync("http://localhost:5074");
    }

    private static async ValueTask<object?> RequireAllowedOriginAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        if (!HasAllowedOrigin(invocation.HttpContext))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        return await next(invocation);
    }

    internal static bool HasAllowedOrigin(HttpContext http) => !http.Request.Headers.ContainsKey("Origin")
        || string.Equals(http.Request.Headers.Origin.ToString(), "http://localhost:5074", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> CapabilitiesAsync(HttpContext http, ChatReplyService replies, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        var snapshot = await replies.LoadCatalogAsync(useCatalog: true, catalogKinds: null, token);
        var records = snapshot.Records ?? [];
        bool visionEnabled = !string.Equals(AppSettings.Get("Chat:VisionEnabled", "AICHAT_VISION_ENABLED"),
            "false", StringComparison.OrdinalIgnoreCase);
        bool imageSearchAvailable = http.RequestServices.GetService<CatalogSearch>() is not null
            && records.Any(item => !string.IsNullOrWhiteSpace(item.ImageUrl));
        var webSearchClient = http.RequestServices.GetService<IWebSearchClient>();
        var sttClient = http.RequestServices.GetService<ISpeechToTextClient>();
        string[] categories = records.Select(item => item.Category)
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Select(category => category!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Results.Ok(new
        {
            model = ChatClientFactory.Model,
            visionEnabled,
            imageSearchAvailable,
            webSearchAvailable = webSearchClient is not null,
            webSearchModel = (webSearchClient as GatewayWebSearchClient)?.Model,
            sttAvailable = sttClient is not null,
            sttModel = (sttClient as GatewaySpeechToTextClient)?.Model,
            sttLanguage = (sttClient as GatewaySpeechToTextClient)?.DefaultLanguage,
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
            catalogKinds = new[] { CatalogData.Product, CatalogData.Service, CatalogData.Knowledge }
        });
    }

    private static async Task<IResult> PromptPreviewAsync(PromptPreviewRequest request, HttpContext http,
        ChatReplyService replies, CancellationToken token)
    {
        if (!TryParseOverrides(http.Request.Query, request.Channel, request.Domain, request.UseCatalog,
                bodyVisionEnabled: null, request.CatalogKinds, request.UseWebSearch, out var options, out string? queryError))
        {
            return Results.BadRequest(new { error = queryError });
        }

        if (ValidateCustomization(request.Context, options.Channel, options.Domain, request.AddOns, options.CatalogKinds) is { } validationError)
        {
            return Results.BadRequest(new { error = validationError });
        }

        string prompt = await replies.PreviewPromptAsync(request.Context, options.Channel, options.Domain,
            request.AddOns, options.UseCatalog, options.CatalogKinds, options.UseWebSearch, token);
        return Results.Ok(new
        {
            prompt,
            channel = PromptComposer.ParseChannel(options.Channel).ToString().ToLowerInvariant(),
            domain = CatalogData.Clean(options.Domain),
            useCatalog = options.UseCatalog != false,
            useWebSearch = options.UseWebSearch == true,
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

        var snapshot = await replies.LoadCatalogAsync(useCatalog: true, kinds, token);
        if (snapshot.Records is null)
        {
            return Results.Ok(new
            {
                available = false,
                demo = false,
                status = "unavailable",
                total = 0,
                products = Array.Empty<CatalogProduct>(),
                sources = Array.Empty<CatalogSource>()
            });
        }

        var search = http.RequestServices.GetService<CatalogSearch>();
        var plugin = new CatalogPlugin(snapshot.Records, search, null, loggers.CreateLogger("AIChat.Playground"), snapshot.Versioned);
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
                "Speech transcription failed. HTTP={Status} Cause={Cause}",
                (ex as HttpRequestException)?.StatusCode,
                cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name);
            return Results.Json(new { error = "Dịch vụ nhận diện giọng nói (STT) chưa trả kết quả. Hãy thử lại." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task ReplyAsync(ChatRequest request, HttpContext http, ChatReplyService replies)
    {
        if (!TryParseOverrides(http.Request.Query, request.Channel, request.Domain, request.UseCatalog,
                request.VisionEnabled, request.CatalogKinds, request.UseWebSearch, out var options, out string? queryError))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync(queryError!);
            return;
        }

        var effectiveRequest = request with
        {
            Channel = options.Channel,
            Domain = options.Domain,
            UseCatalog = options.UseCatalog,
            VisionEnabled = options.VisionEnabled,
            CatalogKinds = options.CatalogKinds,
            UseWebSearch = options.UseWebSearch
        };

        if (ValidateCustomization(effectiveRequest.Context, effectiveRequest.Channel, effectiveRequest.Domain,
                effectiveRequest.AddOns, effectiveRequest.CatalogKinds) is { } customizationError)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync(customizationError);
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
                http.TraceIdentifier, http.RequestAborted);
            await WriteAsync(http, new
            {
                done = true, summary = reply.Summary, summarizedMessages = reply.Covered,
                images = reply.Images, products = reply.Products, sources = reply.Sources,
                elapsedMs = reply.ElapsedMs
            }, writeLock);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
        catch (ChatReplyException ex) { await WriteAsync(http, new { error = ex.Message }, writeLock); }
    }

    private static bool TryParseOverrides(IQueryCollection query, string? bodyChannel, string? bodyDomain,
        bool? bodyUseCatalog, bool? bodyVisionEnabled, string[]? bodyCatalogKinds, bool? bodyUseWebSearch,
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

        if (!TryReadCatalogKindsQuery(query, out var queryKinds, out bool hasKindsQuery))
        {
            options = default;
            error = "Tham số catalogKinds chỉ nhận product, service hoặc knowledge.";
            return false;
        }

        options = new(channel, domain, useCatalog, visionEnabled, hasKindsQuery ? queryKinds : bodyCatalogKinds, useWebSearch);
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

    private static string? ValidateCustomization(string? context, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, string[]? catalogKinds)
    {
        if (context?.Length > 8_000)
            return "Ngữ cảnh hướng dẫn không được vượt quá 8.000 ký tự.";
        if (channel?.Length > 32)
            return "Tên kênh phản hồi không hợp lệ.";
        if (domain?.Length > 80)
            return "Tên lĩnh vực không được vượt quá 80 ký tự.";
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

    private readonly record struct ParsedOptions(string? Channel, string? Domain, bool? UseCatalog, bool? VisionEnabled, string[]? CatalogKinds, bool? UseWebSearch);
}

internal sealed record PromptPreviewRequest(string? Context, string? Channel, string? Domain,
    IReadOnlyList<PromptSection>? AddOns, bool? UseCatalog, string[]? CatalogKinds, bool? UseWebSearch = null);

internal sealed record CatalogPlaygroundRequest(string? Query = null, string[]? CatalogKinds = null,
    string? Category = null, decimal? MaxPrice = null, string? Currency = null, string? Availability = null, int Offset = 0);

internal sealed record WebSearchPlaygroundRequest(string? Query = null, int MaxResults = 5, string? SearchType = null);

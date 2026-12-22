using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class CapabilitiesEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/chat/capabilities", CapabilitiesAsync);
        app.MapPost("/api/chat/prompt-preview", PromptPreviewAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPost("/api/chat/playground/catalog", CatalogPlaygroundAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPost("/api/chat/playground/web-search", WebSearchPlaygroundAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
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
        var geminiLive = http.RequestServices.GetRequiredService<GeminiLiveOptions>();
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
            geminiLive = new
            {
                available = geminiLive.IsConfigured,
                defaultModel = geminiLive.DefaultModel,
                defaultVoice = geminiLive.DefaultVoice,
                maxSessionMinutes = geminiLive.MaxSessionMinutes
            },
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

    private static async Task<IResult> PromptPreviewAsync(PromptPreviewRequest request, HttpContext http,
        ChatReplyService replies, CancellationToken token)
    {
        if (!ChatEndpoints.TryParseOverrides(http.Request.Query, request.Channel, request.Domain, request.UseCatalog,
                bodyVisionEnabled: null, request.CatalogKinds, request.UseWebSearch, request.UseRobot, request.SiteKey, out var options, out string? queryError))
        {
            return Results.BadRequest(new { error = queryError });
        }

        if (ChatEndpoints.ValidateCustomization(request.Context, options.Channel, options.Domain, request.AddOns, options.CatalogKinds, options.SiteKey) is { } validationError)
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

        if (!ChatEndpoints.TryReadCatalogKindsQuery(query, out var queryKinds, out bool hasKindsQuery))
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
}

internal sealed record PromptPreviewRequest(string? Context, string? Channel, string? Domain,
    IReadOnlyList<PromptSection>? AddOns, bool? UseCatalog, string[]? CatalogKinds, bool? UseWebSearch = null,
    bool? UseRobot = null, string? SiteKey = null);

internal sealed record CatalogPlaygroundRequest(string? Query = null, string[]? CatalogKinds = null,
    string? Category = null, decimal? MaxPrice = null, string? Currency = null, string? Availability = null,
    int Offset = 0, string? SiteKey = null);

internal sealed record WebSearchPlaygroundRequest(string? Query = null, int MaxResults = 2, string? SearchType = null);
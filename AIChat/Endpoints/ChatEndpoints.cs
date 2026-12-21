using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class ChatEndpoints
{
    public static void Map(WebApplication app, PartitionedRateLimiter<HttpContext>? chatLimiter)
    {
        app.MapPost("/api/chat", (ChatRequest request, HttpContext http, ChatReplyService replies) =>
                ReplyAsync(request, http, replies, robotProfile: false))
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        app.MapPost("/api/robot/chat", (ChatRequest request, HttpContext http, ChatReplyService replies) =>
                ReplyAsync(request, http, replies, robotProfile: true))
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        app.Map("/api/robot/ws", (HttpContext http, ChatReplyService replies) =>
                RobotWebSocket.HandleAsync(http, replies, chatLimiter))
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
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
            && !await EndpointFilters.IsWidgetOriginAllowedAsync(http, effectiveRequest.SiteKey, http.RequestAborted))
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

    internal static bool TryParseOverrides(IQueryCollection query, string? bodyChannel, string? bodyDomain,
        bool? bodyUseCatalog, bool? bodyVisionEnabled, string[]? bodyCatalogKinds, bool? bodyUseWebSearch,
        bool? bodyUseRobot, string? bodySiteKey, out ParsedOptions options, out string? error) =>
        TryParseOverrides(query, bodyChannel, bodyDomain, bodyUseCatalog, bodyVisionEnabled, bodyCatalogKinds,
            bodyUseWebSearch, bodyUseRobot, bodySiteKey, null, null, out options, out error);

    internal static bool TryParseOverrides(IQueryCollection query, string? bodyChannel, string? bodyDomain,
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

    internal static bool TryReadCatalogKindsQuery(IQueryCollection query, out string[]? kinds, out bool present)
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

    internal readonly record struct ParsedOptions(string? Channel, string? Domain, bool? UseCatalog, bool? VisionEnabled,
        string[]? CatalogKinds, bool? UseWebSearch, bool? UseRobot, string? SiteKey,
        bool? ThinkingEnabled = null, string? ReasoningEffort = null);
}
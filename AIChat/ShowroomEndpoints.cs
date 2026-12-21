using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class ShowroomEndpoints
{
    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/showroom");
        var security = app.Services.GetRequiredService<SecurityOptions>();
        routes.MapGet("/catalog", CatalogAsync);
        var imageSearch = routes.MapPost("/image-search", ImageSearchAsync)
            .WithMetadata(new RequestSizeLimitAttribute(6 * 1024 * 1024));
        var createQuote = routes.MapPost("/quotes", CreateQuoteAsync)
            .WithMetadata(new RequestSizeLimitAttribute(6 * 1024 * 1024));
        if (security.RateLimitEnabled)
        {
            imageSearch.RequireRateLimiting("expensive");
            createQuote.RequireRateLimiting("expensive");
        }
        routes.MapGet("/quotes", ListQuotesAsync);
        routes.MapGet("/quotes/{id:guid}", ReadQuoteAsync);
    }

    private static async Task<IResult> CatalogAsync(HttpContext http, CatalogStore catalog, CancellationToken token)
    {
        var (records, demo) = await ReadShowroomCatalogAsync(catalog, token);
        return Results.Ok(new
        {
            demo,
            imageSearchAvailable = http.RequestServices.GetService<CatalogSearch>() is not null
                && records.Any(item => !string.IsNullOrWhiteSpace(item.ImageUrl)),
            products = records.Select(item => item.ToProduct()).OfType<CatalogProduct>()
        });
    }

    private static async Task<IResult> ImageSearchAsync(ImageSearchRequest request, HttpContext http, CatalogStore catalog, CancellationToken token)
    {
        if (!EndpointFilters.HasAllowedOrigin(http)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request.ImageData is not { } image || !CatalogQueryImage.IsValid(image) || request.MaxPriceVnd is <= 0)
            return Results.BadRequest(new { error = "Chọn ảnh PNG, JPEG hoặc WebP tối đa 4 MB và ngân sách hợp lệ." });
        if (http.RequestServices.GetService<CatalogSearch>() is not { } search)
            return Results.Json(new { error = "Chưa cấu hình dịch vụ tìm theo ảnh." }, statusCode: StatusCodes.Status503ServiceUnavailable);

        var (records, _) = await ReadShowroomCatalogAsync(catalog, token);
        if (!records.Any(item => !string.IsNullOrWhiteSpace(item.ImageUrl))) return Results.Ok(Array.Empty<CatalogProduct>());
        var threshold = CatalogSearch.ImageThreshold();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(80));
        try
        {
            var hits = await search.FindAsync(records, new(null, image), records.Length, true, deadline.Token);
            return Results.Ok(hits.Where(hit => hit.Score >= threshold).Select(hit => hit.Record.ToProduct())
                .OfType<CatalogProduct>().Where(product => request.MaxPriceVnd is null || product.PriceVnd <= request.MaxPriceVnd).Take(3));
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
        {
            var cause = ex.GetBaseException();
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Showroom")
                .LogWarning("Showroom image search failed. HTTP={Status} Cause={Cause}",
                    (ex as HttpRequestException)?.StatusCode, cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name);
            return Results.Json(new { error = "Dịch vụ tìm theo ảnh chưa trả kết quả. Hãy thử lại hoặc chọn mẫu trong catalog." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> CreateQuoteAsync(QuoteRequest request, IQuoteInbox inbox, CatalogStore store,
        HttpContext http, CancellationToken token)
    {
        if (!await EndpointFilters.IsWidgetOriginAllowedAsync(http, request.SiteKey, token))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        string? siteKey = null;
        if (!string.IsNullOrWhiteSpace(request.SiteKey))
        {
            if (!PostgresShopStore.TryNormalizeSiteKey(request.SiteKey, out string normalizedSiteKey))
                return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
            siteKey = normalizedSiteKey;
        }
        var name = request.Name?.Trim();
        var contact = request.Contact?.Trim();
        var notes = request.Notes?.Trim() ?? "";
        if (request.RequestId == Guid.Empty || request.Skus is not { Length: >= 1 and <= 3 } skus
            || skus.Any(sku => string.IsNullOrWhiteSpace(sku) || sku.Length > 64)
            || skus.Distinct(StringComparer.OrdinalIgnoreCase).Count() != skus.Length
            || name is not { Length: >= 1 and <= 80 } || contact is not { Length: >= 5 and <= 120 } || !IsValidContact(contact)
            || request.BudgetVnd is <= 0 || notes.Length > 1000
            || (request.ImageData is { } image && !CatalogQueryImage.IsValid(image)))
            return Results.BadRequest(new { error = "Kiểm tra mẫu đã chọn, thông tin liên hệ, ngân sách và ảnh đính kèm." });

        if (await inbox.ReadAsync(request.RequestId, token) is { } existing) return Accepted(existing);

        CatalogItem[] records;
        if (siteKey is not null
            && http.RequestServices.GetService<PostgresShopStore>() is { } shopStore)
        {
            records = await shopStore.LoadCatalogAsync(siteKey, token);
        }
        else
        {
            (records, _) = await ReadShowroomCatalogAsync(store, token);
        }
        var catalog = records.Select(item => item.ToProduct()).OfType<CatalogProduct>()
            .ToDictionary(product => product.Sku, StringComparer.OrdinalIgnoreCase);
        if (skus.Any(sku => !catalog.ContainsKey(sku)))
            return Results.BadRequest(new { error = "Mẫu đã chọn không còn trong catalog. Hãy tải lại trang." });

        var quote = new SavedQuote(request.RequestId, DateTimeOffset.UtcNow, name, contact, request.BudgetVnd,
            notes, skus.Select(sku => catalog[sku]).ToArray(), request.ImageData, siteKey);
        return Accepted(await inbox.SaveAsync(quote, token));

        IResult Accepted(SavedQuote saved) => saved.Matches(name, contact, request.BudgetVnd, notes, skus, request.ImageData, siteKey)
            ? Results.Ok(new { id = saved.Id })
            : Results.Conflict(new { error = "Mã này đã dùng cho một yêu cầu khác. Hãy mở lại biểu mẫu." });
    }

    private static bool IsValidContact(string value) => value.Contains('@')
        ? MailAddress.TryCreate(value, out var address) && address.Address == value
        : value.Count(char.IsAsciiDigit) is >= 8 and <= 16 && value.All(ch => char.IsAsciiDigit(ch) || "+ -().".Contains(ch));

    private static async Task<IResult> ListQuotesAsync(IQuoteInbox inbox, HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await CheckStaffAsync(http, token) is { } error) return error;
        var session = http.Items["AdminSession"] as AdminSessionState;
        string[]? allowedSiteKeys = session is { } admin && !AdminAuthService.IsSuperAdmin(admin)
            ? admin.User?.SiteKeys ?? []
            : null;
        var quotes = await inbox.ListAsync(token, allowedSiteKeys);
        return Results.Ok(quotes);
    }

    private static async Task<IResult> ReadQuoteAsync(Guid id, IQuoteInbox inbox, HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await CheckStaffAsync(http, token) is { } error) return error;
        if (await inbox.ReadAsync(id, token) is not { } quote) return Results.NotFound();
        if (http.Items["AdminSession"] is AdminSessionState session && !AdminAuthService.CanAccessShop(session, quote.SiteKey))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(quote);
    }

    private static async Task<IResult?> CheckStaffAsync(HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<AdminAuthService>() is { } adminAuth)
        {
            var session = await adminAuth.ResolveSessionAsync(http, token);
            if (session is { Enabled: true, Authenticated: true })
            {
                http.Items["AdminSession"] = session;
                return null;
            }
        }

        var key = AppSettings.Get("Showroom:StaffKey", "AICHAT_SHOWROOM_STAFF_KEY");
        if (string.IsNullOrWhiteSpace(key))
            return Results.Json(new { error = "Hộp thư chưa được cấu hình khóa nhân viên." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var expected = Encoding.UTF8.GetBytes($"Bearer {key}");
        var actual = Encoding.UTF8.GetBytes(http.Request.Headers.Authorization.ToString());
        return CryptographicOperations.FixedTimeEquals(expected, actual)
            ? null : Results.Json(new { error = "Khóa nhân viên không đúng." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    private static async Task<(CatalogItem[] Records, bool Demo)> ReadShowroomCatalogAsync(CatalogStore catalog, CancellationToken token)
    {
        var demoPath = AppSettings.ShowroomDemoCatalogPath;
        if (AppSettings.CatalogPath is { } path && !string.Equals(path, demoPath, StringComparison.OrdinalIgnoreCase))
        {
            var data = await catalog.ReadAsync(path, token);
            var products = data.Records.Where(item => item.RecordKind == CatalogData.Product).ToArray();
            if (data.Versioned || products.Length > 0) return (products, false);
        }

        return ((await catalog.ReadAsync(demoPath, token)).Records, true);
    }

    internal sealed record ImageSearchRequest(string? ImageData, int? MaxPriceVnd);
    internal sealed record QuoteRequest(Guid RequestId, string[]? Skus, string? Name, string? Contact,
        int? BudgetVnd, string? Notes, string? ImageData, string? SiteKey = null);
}

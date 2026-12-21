using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class ShopEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/shops", ListShopsAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPost("/api/shops", UpsertShopAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPost("/api/shops/seed-demos", SeedDemoShopsAsync)
            .AddEndpointFilter(EndpointFilters.RequireSuperAdminAsync);
        app.MapGet("/api/shops/{siteKey}/widget", GetShopWidgetConfigAsync)
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        app.MapPut("/api/shops/{siteKey}/widget", SaveShopWidgetConfigAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapGet("/api/shops/{siteKey}/catalog", ListShopCatalogAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapDelete("/api/shops/{siteKey}", DeleteShopAsync)
            .AddEndpointFilter(EndpointFilters.RequireSuperAdminAsync);
        app.MapPost("/api/shops/{siteKey}/catalog/import", ImportShopCatalogAsync)
            .WithMetadata(new RequestSizeLimitAttribute(10 * 1024 * 1024))
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
    }

    private static async Task<IResult> ListShopsAsync(HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        try
        {
            var shops = await store.ListAsync(token);
            var session = EndpointFilters.GetSession(http);
            if (!AdminAuthService.IsSuperAdmin(session))
                shops = shops.Where(s => AdminAuthService.CanAccessShop(session, s.SiteKey)).ToList();
            return Results.Ok(new { shops });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to list shops ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> UpsertShopAsync(UpsertShopRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        var session = EndpointFilters.GetSession(http);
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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> SeedDemoShopsAsync(HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        try
        {
            var shops = await store.SeedDemoShopsAsync(token);
            return Results.Ok(new { shops });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to seed demo shops ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> DeleteShopAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        try
        {
            bool deleted = await store.DeleteShopAsync(normalized, token);
            return deleted ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = $"Không tìm thấy shop '{normalized}'." });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to delete shop {SiteKey} ({Type}): {Message}", normalized, ex.GetType().Name, ex.Message);
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> GetShopWidgetConfigAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> SaveShopWidgetConfigAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();
        if (!AdminAuthService.CanAccessShop(EndpointFilters.GetSession(http), normalized))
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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> ListShopCatalogAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();
        if (!AdminAuthService.CanAccessShop(EndpointFilters.GetSession(http), normalized))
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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> ImportShopCatalogAsync(string siteKey, HttpContext http, CancellationToken token)
    {
        if (!PostgresShopStore.TryNormalizeSiteKey(siteKey, out string normalized))
            return Results.BadRequest(new { error = "Mã shop (siteKey) không hợp lệ." });
        if (http.RequestServices.GetService<PostgresShopStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();
        if (!AdminAuthService.CanAccessShop(EndpointFilters.GetSession(http), normalized))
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
            return EndpointFilters.PostgresUnavailable();
        }
    }
}

internal sealed record ShopCatalogImportBody(string? Format, string? Content, bool? ReplaceAll = null);
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AIChat;

internal static class EndpointFilters
{
    public static async ValueTask<object?> RequireServerOriginAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        var security = http.RequestServices.GetRequiredService<SecurityOptions>();
        if (!OriginValidator.IsServerOrigin(http.Request.Headers.Origin.ToString(), security.ServerOrigins))
            return Results.Json(new { error = "Origin không được phép truy cập." }, statusCode: StatusCodes.Status403Forbidden);
        return await next(invocation);
    }

    public static async ValueTask<object?> RequireAdminAuthAsync(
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

    public static async ValueTask<object?> RequireSuperAdminAsync(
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

    public static AdminSessionState GetSession(HttpContext http) =>
        http.Items["AdminSession"] as AdminSessionState ?? new(false, true, false, false, null);

    public static async ValueTask<object?> RequireWidgetOriginAsync(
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

    public static IResult PostgresUnavailable() => Results.Json(
        new { error = "PostgreSQL chưa được cấu hình hoặc chưa sẵn sàng." },
        statusCode: StatusCodes.Status503ServiceUnavailable);

}
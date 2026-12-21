using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class AdminEndpoints
{
    public static void Map(WebApplication app, SecurityOptions security)
    {
        app.MapGet("/api/admin/session", AdminSessionAsync);
        var bootstrapEndpoint = app.MapPost("/api/admin/bootstrap", AdminBootstrapAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);
        var loginEndpoint = app.MapPost("/api/admin/login", AdminLoginAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);
        if (security.RateLimitEnabled)
        {
            bootstrapEndpoint.RequireRateLimiting("admin_login");
            loginEndpoint.RequireRateLimiting("admin_login");
        }
        app.MapPost("/api/admin/logout", AdminLogoutAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);
        app.MapGet("/api/admin/users", ListAdminUsersAsync)
            .AddEndpointFilter(EndpointFilters.RequireSuperAdminAsync);
        app.MapPost("/api/admin/users", CreateAdminUserAsync)
            .AddEndpointFilter(EndpointFilters.RequireSuperAdminAsync);
        app.MapPut("/api/admin/users/{id:guid}", UpdateAdminUserAsync)
            .AddEndpointFilter(EndpointFilters.RequireSuperAdminAsync);
        app.MapDelete("/api/admin/users/{id:guid}", DeleteAdminUserAsync)
            .AddEndpointFilter(EndpointFilters.RequireSuperAdminAsync);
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
            return EndpointFilters.PostgresUnavailable();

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
            return EndpointFilters.PostgresUnavailable();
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
            return EndpointFilters.PostgresUnavailable();
        return Results.Ok(new { users = await store.ListAsync(token) });
    }

    private static async Task<IResult> CreateAdminUserAsync(CreateAdminUserRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresAdminStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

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
            return EndpointFilters.PostgresUnavailable();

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
            return EndpointFilters.PostgresUnavailable();

        var session = EndpointFilters.GetSession(http);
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
}

internal sealed record AdminLoginRequest(string? Key = null, string? Username = null, string? Password = null);

internal sealed record AdminBootstrapRequest(string? Username, string? Password, string? DisplayName = null);
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class ConversationEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/chats", ListChatsAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPost("/api/chats/import", ImportChatsAsync)
            .WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024))
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPut("/api/chats/{id:guid}", UpsertChatAsync)
            .WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024))
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapPatch("/api/chats/{id:guid}", PatchChatAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        app.MapDelete("/api/chats/{id:guid}", DeleteChatAsync)
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
    }

    private static async Task<IResult> ListChatsAsync(HttpContext http, string? q, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        try
        {
            var session = EndpointFilters.GetSession(http);
            var chats = await store.ListAsync(q, token,
                AdminAuthService.IsSuperAdmin(session) ? null : session.User?.SiteKeys ?? []);
            return Results.Ok(new { chats });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.Postgres")
                .LogWarning("Failed to list chats from PostgreSQL ({Type}): {Message}", ex.GetType().Name, ex.Message);
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> ImportChatsAsync(ImportChatsRequest request, HttpContext http, CancellationToken token)
    {
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();
        ConversationDto[]? chatsToImport = request.Chats;
        if (chatsToImport is null || chatsToImport.Length > 200)
            return Results.BadRequest(new { error = "Danh sách import không hợp lệ (tối đa 200 cuộc trò chuyện)." });

        var session = EndpointFilters.GetSession(http);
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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> UpsertChatAsync(Guid id, ConversationDto chat, HttpContext http, CancellationToken token)
    {
        if (id == Guid.Empty) return Results.BadRequest(new { error = "ID cuộc trò chuyện không hợp lệ." });
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        var session = EndpointFilters.GetSession(http);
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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> PatchChatAsync(Guid id, ConversationPatchDto patch, HttpContext http, CancellationToken token)
    {
        if (id == Guid.Empty) return Results.BadRequest(new { error = "ID cuộc trò chuyện không hợp lệ." });
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        var session = EndpointFilters.GetSession(http);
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
            return EndpointFilters.PostgresUnavailable();
        }
    }

    private static async Task<IResult> DeleteChatAsync(Guid id, HttpContext http, CancellationToken token)
    {
        if (id == Guid.Empty) return Results.BadRequest(new { error = "ID cuộc trò chuyện không hợp lệ." });
        if (http.RequestServices.GetService<PostgresConversationStore>() is not { } store)
            return EndpointFilters.PostgresUnavailable();

        var session = EndpointFilters.GetSession(http);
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
            return EndpointFilters.PostgresUnavailable();
        }
    }
}

internal sealed record ImportChatsRequest(ConversationDto[]? Chats);
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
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
        if (AppSettings.Get("Catalog:ApiKey", "ARK_API_KEY") is { } key && !string.IsNullOrWhiteSpace(key))
        {
            builder.Services.AddSingleton<HttpClient>();
            builder.Services.AddSingleton(sp => CatalogSearch.Create(sp.GetRequiredService<HttpClient>(), key));
        }
        builder.Services.AddSingleton<IChatClient>(_ => new FunctionInvokingChatClient(ChatClientFactory.Create())
        {
            MaximumIterationsPerRequest = 4, AllowConcurrentInvocation = false
        });
        builder.Services.AddSingleton<ChatContext>();
        builder.Services.AddTransient<ChatReplyService>();

        await using var app = builder.Build();
        app.Logger.LogInformation("WebChat model: {Model}", ChatClientFactory.Model);
        app.MapPost("/api/chat", ReplyAsync)
            .AddEndpointFilter(async (invocation, next) =>
            {
                string? origin = invocation.HttpContext.Request.Headers.Origin;
                if (origin is not null && !string.Equals(origin, "http://localhost:5074", StringComparison.OrdinalIgnoreCase))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await next(invocation);
            });
        await app.RunAsync("http://localhost:5074");
    }

    private static async Task ReplyAsync(ChatRequest request, HttpContext http, ChatReplyService replies)
    {
        if (request.Context?.Length > 8_000 || request.Messages is not { Length: > 0 } messages
            || !ChatContext.IsValidSummary(request.Summary) || messages.Length % 2 == 0
            || messages.Where((message, index) => message is null || message.Role != (index % 2 == 0 ? "user" : "assistant")
                || string.IsNullOrWhiteSpace(message.Text) && !(request.ImageData is not null && index == messages.Length - 1)).Any())
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync("Lịch sử tin nhắn hoặc ngữ cảnh không hợp lệ.");
            return;
        }

        http.Response.ContentType = "application/x-ndjson";
        http.Response.Headers.CacheControl = "no-store";
        if (request.ImageData is { } data && !CatalogQueryImage.IsValid(data))
        {
            await WriteAsync(http, new { error = "Ảnh phải là PNG, JPEG hoặc WebP và không quá 4 MB." });
            return;
        }

        try
        {
            ChatCompletion reply = await replies.ReplyAsync(request, messages,
                delta => WriteAsync(http, new { delta }), http.TraceIdentifier, http.RequestAborted);
            await WriteAsync(http, new { done = true, summary = reply.Summary, summarizedMessages = reply.Covered, images = reply.Images });
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
        catch (ChatReplyException ex) { await WriteAsync(http, new { error = ex.Message }); }
    }

    private static async Task WriteAsync(HttpContext http, object value)
    {
        await http.Response.WriteAsync(JsonSerializer.Serialize(value, JsonSerializerOptions.Web) + "\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }
}

internal sealed record ChatRequest(string? Context, ChatTurn[]? Messages, string? Summary, string? ImageData, ChatImageReference? ImageReference);
internal sealed record ChatTurn(string Role, string? Text);

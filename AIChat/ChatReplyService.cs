using System.ClientModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal sealed class ChatReplyService(ChatContext context, IChatClient client, ILogger<ChatReplyService> log, CatalogSearch? search = null)
{
    public async Task<ChatCompletion> ReplyAsync(ChatRequest request, ChatTurn[] messages, Func<string, Task> onDelta,
        string requestId, CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        var token = deadline.Token;

        var elapsed = Stopwatch.StartNew();
        string stage = "catalog";
        CatalogPlugin? plugin = null;
        PreparedChat? prepared = null;
        bool wroteText = false;
        try
        {
            CatalogItem[]? records = null;
            if (AppSettings.CatalogPath is { } path)
            {
                try { records = await CatalogSearch.ReadCatalogAsync(path, token); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                {
                    log.LogWarning("Catalog unavailable ({Type}).", ex.GetType().Name);
                }
            }

            var turns = messages.Select(m => new ChatMessage(m.Role == "user" ? ChatRole.User : ChatRole.Assistant, m.Text ?? "")).ToArray();
            var reference = request.ImageData is { } pasted
                ? new ReferencedImage(new DataContent(pasted), "Image attached to this message.", pasted)
                : request.ImageReference?.Resolve(records ?? []);
            if (records is not null)
                plugin = new(records, search, reference?.Source, log);

            if (request.ImageData is null && plugin?.Named(turns[^1].Text) is { Length: > 0 } named)
            {
                await onDelta(string.Join("\n\n", named.Select(i => $"**{i.Title}**\n\n{i.Text}".TrimEnd())));
                return new(null, 0, named.Where(i => !string.IsNullOrWhiteSpace(i.ImageUrl))
                    .Select(i => new CatalogImage(i.Title!, i.ImageUrl!)).DistinctBy(i => i.Url).ToArray());
            }

            bool vision = reference is not null && !string.Equals(AppSettings.Get("Chat:VisionEnabled", "AICHAT_VISION_ENABLED"),
                "false", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(turns[^1].Text)) turns[^1] = new(ChatRole.User, "Hãy phản hồi về ảnh mình vừa gửi.");
            int reserve = (plugin is null ? 0 : CatalogPlugin.ContextReserve) + (reference is null ? 0 : ReferencedImage.ContextReserve);
            var instructions = (plugin is null ? "Catalog is unavailable. If the user asks about its contents, say so." : CatalogPlugin.Instructions)
                + "\n" + request.Context;
            stage = "context";
            prepared = await context.PrepareAsync(instructions, request.Summary, turns, client, token, reserve, plugin?.InventoryPreview);
            var options = context.ReplyOptions;
            options.Tools = plugin?.Tools();
            options.AllowMultipleToolCalls = false;

            ChatMessage? owner = reference?.Attach(prepared, turns, options, request.ImageData is not null,
                request.ImageReference?.MessageIndex, vision);

            stage = "model";
            async Task StreamAsync()
            {
                await foreach (var chunk in AssistantText.StreamAsync(client, prepared.Messages, options, token))
                {
                    await onDelta(chunk);
                    wroteText = true;
                }
            }

            try { await StreamAsync(); }
            catch (ClientResultException ex) when (owner is not null && reference is not null && owner.Contents.Contains(reference.Content)
                && !wroteText && ex.Status is 400 or 415 or 422 && !token.IsCancellationRequested)
            {
                owner.Contents.Remove(reference.Content);
                options.Tools = options.Tools?.Where(tool => tool.Name != "ViewPreviousImage").ToList();
                owner.Contents.Add(new TextContent("The model endpoint rejected the pixels. Only image metadata is available for description."));
                log.LogInformation("Retrying without image pixels after HTTP {Status}.", ex.Status);
                await StreamAsync();
            }
            if (!wroteText)
            {
                if (plugin?.Fallback is not { } result) throw new InvalidDataException("Empty model reply.");
                await onDelta(result);
            }
            return Complete();
        }
        catch (Exception ex) when (!requestAborted.IsCancellationRequested)
        {
            var cause = ex.GetBaseException();
            int? status = ex is ClientResultException { Status: >= 100 } sdk ? sdk.Status : null;
            string gateway = ChatClientFactory.Endpoint.Authority;
            string reason = cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name;
            log.LogWarning("Chat {RequestId} failed during {Stage} after {Elapsed} ms. Model={Model} Gateway={Gateway} HTTP={Status} Cause={Reason}",
                requestId, stage, elapsed.ElapsedMilliseconds, ChatClientFactory.Model, gateway, status?.ToString() ?? "none", reason);
            string error = status switch
            {
                401 or 403 => $"Gateway trả HTTP {status}. Kiểm tra khóa API và quyền dùng model.",
                404 => $"Gateway trả HTTP 404. Kiểm tra đường dẫn API và tên model {ChatClientFactory.Model}.",
                429 => "Gateway trả HTTP 429. Kiểm tra hạn mức hoặc thử lại sau.",
                408 or 504 => $"Gateway báo hết thời gian chờ (HTTP {status}).",
                not null => $"Gateway {gateway} trả lỗi HTTP {status} khi gọi model.",
                _ when ex is ChatContextLimitException => "Ngữ cảnh và câu hỏi vượt giới hạn của model. Hãy rút ngắn hướng dẫn hoặc chia câu hỏi.",
                _ when token.IsCancellationRequested || ex is OperationCanceledException or TimeoutException
                    || cause is OperationCanceledException or TimeoutException => "Đã hết thời gian chờ phản hồi. Bạn có thể thử lại.",
                _ when cause is SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                    $"Gateway {gateway} từ chối kết nối. Kiểm tra dịch vụ model đang chạy và lắng nghe đúng cổng.",
                _ when ex is ClientResultException or HttpRequestException || cause is SocketException =>
                    $"Không nhận được phản hồi HTTP từ gateway {gateway}. Kiểm tra kết nối và cấu hình endpoint.",
                _ => "Không nhận được phản hồi từ model. Kiểm tra máy chủ và tên model trong cấu hình .NET."
            };
            if (plugin?.Fallback is { } result)
            {
                await onDelta((wroteText ? "\n\n" : "") + result + "\n\n" + error);
                return Complete();
            }
            throw new ChatReplyException(error, ex);
        }

        ChatCompletion Complete() => new(prepared?.Summary, prepared?.CoveredMessages ?? 0, plugin?.Images ?? []);
    }
}

internal sealed record ChatCompletion(string? Summary, int Covered, IReadOnlyList<CatalogImage> Images);
internal sealed class ChatReplyException(string message, Exception inner) : Exception(message, inner);

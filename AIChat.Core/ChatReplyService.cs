using System.ClientModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed class ChatReplyService(ChatContext context, IChatClient client, ILogger<ChatReplyService> log,
    CatalogStore catalog, CatalogSearch? search = null, PromptComposer? promptComposer = null, IWebSearchClient? webSearch = null)
{
    private readonly PromptComposer composer = promptComposer ?? PromptComposer.CreateDefault();
    public Task<ChatCompletion> ReplyAsync(ChatRequest request, ChatTurn[] messages, Func<string, Task> onDelta,
        string requestId, CancellationToken requestAborted) =>
        ReplyAsync(request, messages, onDelta, onStatus: null, requestId, requestAborted);

    public async Task<ChatCompletion> ReplyAsync(ChatRequest request, ChatTurn[] messages, Func<string, Task> onDelta,
        Func<string, Task>? onStatus, string requestId, CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        var token = deadline.Token;

        var elapsed = Stopwatch.StartNew();
        string stage = "catalog";
        CatalogPlugin? plugin = null;
        WebSearchPlugin? webSearchPlugin = null;
        PreparedChat? prepared = null;
        bool hasDemoProducts = false;
        bool wroteText = false;
        var replyText = new StringBuilder();
        try
        {
            var snapshot = await LoadCatalogAsync(request.UseCatalog != false, request.CatalogKinds, token);
            var records = snapshot.Records;
            bool versioned = snapshot.Versioned;
            hasDemoProducts = snapshot.HasDemoProducts;

            var turns = messages.Select(m => new ChatMessage(m.Role == "user" ? ChatRole.User : ChatRole.Assistant, m.Text ?? "")).ToArray();
            var reference = request.ImageData is { } pasted
                ? new ReferencedImage(new DataContent(pasted), "Image attached to this message.", pasted)
                : request.ImageReference?.Resolve(records ?? []);
            if (records is not null)
                plugin = new(records, search, reference?.Source, log, versioned, onStatus);

            bool useWebSearch = request.UseWebSearch == true;
            if (useWebSearch && webSearch is not null)
                webSearchPlugin = new(webSearch, log, onStatus);

            if (reference is null && plugin is not null && plugin.Named(turns[^1].Text) is { Length: 1 } named)
            {
                var description = string.Join("\n\n", named.Select(i => $"**{i.Title}**\n\n{i.Text}".TrimEnd()));
                if (hasDemoProducts && named[0].RecordKind == CatalogData.Product)
                    description += "\n\nMẫu showroom, giá minh họa.";
                await onDelta(description);
                plugin.RecordResults(named, includeImages: true);
                return Complete();
            }

            bool serverVision = !string.Equals(AppSettings.Get("Chat:VisionEnabled", "AICHAT_VISION_ENABLED"),
                "false", StringComparison.OrdinalIgnoreCase);
            bool vision = reference is not null && serverVision && request.VisionEnabled != false;
            if (string.IsNullOrWhiteSpace(turns[^1].Text)) turns[^1] = new(ChatRole.User, "Hãy phản hồi về ảnh mình vừa gửi.");
            int reserve = (plugin is null ? 0 : CatalogPlugin.ContextReserve)
                + (webSearchPlugin is null ? 0 : WebSearchPlugin.ContextReserve)
                + (reference is null ? 0 : ReferencedImage.ContextReserve);
            var promptContext = BuildPromptContext(
                request.Context,
                request.Channel,
                request.Domain,
                request.UseCatalog != false,
                plugin is not null,
                hasDemoProducts,
                reference is not null,
                request.CatalogKinds,
                useWebSearch,
                webSearchPlugin is not null);
            var instructions = composer.Compose(promptContext, request.AddOns);
            stage = "context";
            prepared = await context.PrepareAsync(instructions, request.Summary, turns, client, token, reserve, plugin?.InventoryPreview);
            if (prepared.SkippedMessages > prepared.SummarizedMessages)
                log.LogWarning("Chat {RequestId} received an empty summary. Replying with recent turns.", requestId);
            var options = context.ReplyOptions;
            var tools = new List<AITool>();
            if (plugin is not null) tools.AddRange(plugin.Tools());
            if (webSearchPlugin is not null) tools.AddRange(webSearchPlugin.Tools());
            options.Tools = tools.Count > 0 ? tools : null;
            options.AllowMultipleToolCalls = false;

            ChatMessage? owner = reference?.Attach(prepared, turns, options, request.ImageData is not null,
                request.ImageReference?.MessageIndex, vision, onStatus);

            stage = "model";
            async Task StreamAsync()
            {
                await foreach (var chunk in AssistantText.StreamAsync(client, prepared.Messages, options, token))
                {
                    await onDelta(chunk);
                    replyText.Append(chunk);
                    wroteText = true;
                }
            }

            try { await StreamAsync(); }
            catch (ClientResultException ex) when (owner is not null && reference is not null && owner.Contents.Contains(reference.Content)
                && !wroteText && ex.Status is 400 or 415 or 422 && !token.IsCancellationRequested)
            {
                if (onStatus is not null) await onStatus("Đang thử lại không kèm dữ liệu ảnh…");
                owner.Contents.Remove(reference.Content);
                options.Tools = options.Tools?.Where(tool => tool.Name != "ViewPreviousImage").ToList();
                owner.Contents.Add(new TextContent("The model endpoint rejected the pixels. Only image metadata is available for description."));
                log.LogInformation("Retrying without image pixels after HTTP {Status}.", ex.Status);
                await StreamAsync();
            }
            if (!wroteText)
            {
                string? fallback = plugin?.Fallback ?? webSearchPlugin?.Fallback;
                if (fallback is null) throw new InvalidDataException("Empty model reply.");
                await onDelta(fallback);
                replyText.Append(fallback);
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
            if ((plugin?.Fallback ?? webSearchPlugin?.Fallback) is { } result)
            {
                await onDelta((wroteText ? "\n\n" : "") + result + "\n\n" + error);
                return Complete();
            }
            throw new ChatReplyException(error, ex);
        }

        ChatCompletion Complete()
        {
            var products = plugin?.Products ?? [];
            if (wroteText && products.Count > 1)
                products = FilterMentionedProducts(products, replyText.ToString());
            var images = new List<CatalogImage>();
            var seenImageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (plugin is not null)
            {
                foreach (var image in plugin.Images)
                {
                    if (seenImageUrls.Add(image.Url)) images.Add(image);
                }
            }
            if (webSearchPlugin is not null)
            {
                foreach (var image in webSearchPlugin.Images)
                {
                    if (seenImageUrls.Add(image.Url)) images.Add(image);
                }
            }
            var sources = new List<CatalogSource>();
            if (plugin is not null) sources.AddRange(plugin.Sources);
            if (webSearchPlugin is not null) sources.AddRange(webSearchPlugin.Sources);
            return new(prepared?.Summary, prepared?.SummarizedMessages ?? 0, images,
                products, sources, elapsed.ElapsedMilliseconds);
        }
    }

    public async Task<CatalogSnapshot> LoadCatalogAsync(bool useCatalog, string[]? catalogKinds, CancellationToken token)
    {
        if (!useCatalog) return new(null, false, false);

        CatalogItem[]? records = null;
        bool versioned = false;
        bool demoProducts = false;
        if (AppSettings.CatalogPath is { } path)
        {
            try
            {
                var data = await catalog.ReadAsync(path, token);
                records = data.Records;
                versioned = data.Versioned;
                if (string.Equals(path, AppSettings.ShowroomDemoCatalogPath, StringComparison.OrdinalIgnoreCase))
                    demoProducts = true;
                else if (!versioned && string.Equals(path, AppSettings.ExampleCatalogPath, StringComparison.OrdinalIgnoreCase)
                    && records.All(item => item.RecordKind != CatalogData.Product))
                {
                    var demo = await catalog.ReadAsync(AppSettings.ShowroomDemoCatalogPath, token);
                    records = [..records, ..demo.Records];
                    demoProducts = true;
                }
            }
            catch (InvalidDataException ex)
            {
                log.LogWarning("Catalog is invalid. {Reason}", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                log.LogWarning("Catalog unavailable ({Type}).", ex.GetType().Name);
            }
        }

        if (records is not null && NormalizeCatalogKinds(catalogKinds) is { Length: > 0 } kinds)
        {
            records = records.Where(item => kinds.Contains(item.RecordKind, StringComparer.OrdinalIgnoreCase)).ToArray();
            demoProducts = demoProducts && records.Any(item => item.RecordKind == CatalogData.Product);
        }

        return new(records, versioned, demoProducts);
    }

    public Task<string> PreviewPromptAsync(string? contextText, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, bool? useCatalog, string[]? catalogKinds, CancellationToken token) =>
        PreviewPromptAsync(contextText, channel, domain, addOns, useCatalog, catalogKinds, useWebSearch: null, token);

    public async Task<string> PreviewPromptAsync(string? contextText, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, bool? useCatalog, string[]? catalogKinds, bool? useWebSearch, CancellationToken token)
    {
        bool catalogEnabled = useCatalog != false;
        var snapshot = await LoadCatalogAsync(catalogEnabled, catalogKinds, token);
        bool webSearchEnabled = useWebSearch == true;
        var promptContext = BuildPromptContext(
            contextText,
            channel,
            domain,
            catalogEnabled,
            snapshot.Records is not null,
            snapshot.HasDemoProducts,
            hasImage: false,
            catalogKinds,
            webSearchEnabled,
            hasWebSearch: webSearchEnabled && webSearch is not null);
        return composer.Compose(promptContext, addOns);
    }

    private static PromptContext BuildPromptContext(string? contextText, string? channel, string? domain,
        bool catalogEnabled, bool hasCatalog, bool hasDemoProducts, bool hasImage, string[]? catalogKinds,
        bool webSearchEnabled, bool hasWebSearch) => new()
    {
        Channel = PromptComposer.ParseChannel(channel),
        Domain = domain,
        CatalogEnabled = catalogEnabled,
        CatalogKinds = NormalizeCatalogKinds(catalogKinds),
        HasCatalog = hasCatalog,
        HasDemoProducts = hasDemoProducts,
        HasImage = hasImage,
        WebSearchEnabled = webSearchEnabled,
        HasWebSearch = hasWebSearch,
        UserContext = contextText
    };

    public static string[]? NormalizeCatalogKinds(string[]? kinds)
    {
        if (kinds is null || kinds.Length == 0) return null;
        var result = new List<string>(3);
        foreach (string? raw in kinds)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string kind = raw.Trim().ToLowerInvariant();
            if (kind is CatalogData.Product or CatalogData.Service or CatalogData.Knowledge
                && !result.Contains(kind, StringComparer.Ordinal))
            {
                result.Add(kind);
            }
        }
        return result.Count > 0 ? result.ToArray() : null;
    }

    public static bool TryValidateCatalogKinds(string[]? kinds, out string[]? normalized)
    {
        if (kinds is null || kinds.Length == 0)
        {
            normalized = null;
            return true;
        }
        var result = new List<string>(3);
        foreach (string? raw in kinds)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string kind = raw.Trim().ToLowerInvariant();
            if (kind is not (CatalogData.Product or CatalogData.Service or CatalogData.Knowledge))
            {
                normalized = null;
                return false;
            }
            if (!result.Contains(kind, StringComparer.Ordinal))
            {
                result.Add(kind);
            }
        }
        normalized = result.Count > 0 ? result.ToArray() : null;
        return true;
    }

    internal static IReadOnlyList<CatalogProduct> FilterMentionedProducts(IReadOnlyList<CatalogProduct> products, string replyText)
    {
        if (products.Count <= 1 || string.IsNullOrWhiteSpace(replyText)) return products;
        string foldedReply = CatalogText.Fold(replyText);
        var mentioned = products.Where(product =>
            replyText.Contains(product.Sku, StringComparison.OrdinalIgnoreCase)
            || replyText.Contains(product.Title, StringComparison.OrdinalIgnoreCase)
            || (CatalogText.Fold(product.Title) is { Length: > 0 } foldedTitle
                && foldedReply.Contains(foldedTitle, StringComparison.Ordinal))).ToArray();
        return mentioned.Length > 0 ? mentioned : products;
    }
}

public sealed record CatalogSnapshot(CatalogItem[]? Records, bool Versioned, bool HasDemoProducts);
public sealed record ChatRequest(string? Context, ChatTurn[]? Messages, string? Summary, string? ImageData, ChatImageReference? ImageReference,
    string? Channel = null, string? Domain = null, IReadOnlyList<PromptSection>? AddOns = null,
    bool? UseCatalog = null, bool? VisionEnabled = null, string[]? CatalogKinds = null, bool? UseWebSearch = null);
public sealed record ChatTurn(string Role, string? Text);
public sealed record ChatCompletion(string? Summary, int Covered, IReadOnlyList<CatalogImage> Images,
    IReadOnlyList<CatalogProduct> Products, IReadOnlyCollection<CatalogSource> Sources, long? ElapsedMs = null);
public sealed class ChatReplyException(string message, Exception inner) : Exception(message, inner);

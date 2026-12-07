using System.ClientModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed class ChatReplyService(ChatContext context, IChatClient client, ILogger<ChatReplyService> log,
    CatalogStore catalog, CatalogSearch? search = null, PromptComposer? promptComposer = null, IWebSearchClient? webSearch = null,
    PostgresShopStore? shopStore = null, IYouTubeSearchClient? youtubeSearch = null)
{
    private readonly PromptComposer composer = promptComposer ?? PromptComposer.CreateDefault();
    private readonly PipelineGuardRegistry guards = PipelineGuardRegistry.CreateDefault();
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
        CatalogPlugin? salesPlugin = null;
        var plugins = new List<IChatPlugin>(3);
        PreparedChat? prepared = null;
        bool hasDemoProducts = false;
        bool wroteText = false;
        var replyText = new StringBuilder();
        try
        {
            bool catalogEnabled = request.UseCatalog != false;
            var snapshot = await LoadCatalogAsync(catalogEnabled, request.CatalogKinds, request.SiteKey, token);
            var records = snapshot.Records;
            bool versioned = snapshot.Versioned;
            hasDemoProducts = snapshot.HasDemoProducts;

            var turns = messages.Select(m => new ChatMessage(m.Role == "user" ? ChatRole.User : ChatRole.Assistant, m.Text ?? "")).ToArray();
            var reference = request.ImageData is { } pasted
                ? new ReferencedImage(new DataContent(pasted), "Image attached to this message.", pasted)
                : request.ImageReference?.Resolve(records ?? []);
            if (records is not null)
            {
                string? shopSourceKey = snapshot.Shop is { } activeShop ? PostgresShopStore.SourceKeyFor(activeShop.SiteKey) : null;
                salesPlugin = new(records, search, reference?.Source, log, versioned, onStatus, shopSourceKey);
                plugins.Add(salesPlugin);
            }

            bool useRobot = request.UseRobot == true;
            if (useRobot)
                plugins.Add(new RobotPlugin(log, onStatus, youtubeSearch));
            else if (request.UseMusic == true)
                plugins.Add(new RobotPlugin(log, onStatus, youtubeSearch, mediaOnly: true));

            bool useWebSearch = request.UseWebSearch == true;
            bool hasWebSearch = useWebSearch && webSearch is not null;
            if (hasWebSearch)
                plugins.Add(new WebSearchPlugin(webSearch!, log, onStatus));

            var pipeline = PipelineResolver.Resolve(useRobot, catalogEnabled, salesPlugin is not null, request.SiteKey);
            var guardDecision = guards.InspectInput(new(
                pipeline,
                turns[^1].Text ?? "",
                reference is not null,
                useWebSearch,
                snapshot.Shop));
            if (!guardDecision.Allowed)
            {
                log.LogWarning("Chat {RequestId} blocked by {Pipeline} guard ({Category}: {Reason}).",
                    requestId, pipeline, guardDecision.Category, guardDecision.Reason);
                string reply = guardDecision.ReplyMessage ?? "Xin lỗi, yêu cầu này nằm ngoài phạm vi hỗ trợ.";
                await onDelta(reply);
                replyText.Append(reply);
                return Complete();
            }

            if (reference is null && salesPlugin is not null && salesPlugin.Named(turns[^1].Text) is { Length: 1 } named)
            {
                var description = string.Join("\n\n", named.Select(i => $"**{i.Title}**\n\n{i.Text}".TrimEnd()));
                if (hasDemoProducts && named[0].RecordKind == CatalogData.Product)
                    description += "\n\nMẫu showroom, giá minh họa.";
                await onDelta(description);
                salesPlugin.RecordResults(named, includeImages: true);
                return Complete();
            }

            bool serverVision = !string.Equals(AppSettings.Get("Chat:VisionEnabled", "AICHAT_VISION_ENABLED"),
                "false", StringComparison.OrdinalIgnoreCase);
            bool vision = reference is not null && serverVision && request.VisionEnabled != false;
            if (string.IsNullOrWhiteSpace(turns[^1].Text)) turns[^1] = new(ChatRole.User, "Hãy phản hồi về ảnh mình vừa gửi.");
            int reserve = plugins.Sum(plugin => plugin.ContextReserve)
                + (reference is null ? 0 : ReferencedImage.ContextReserve);
            var promptContext = BuildPromptContext(
                pipeline,
                request.Context,
                request.Channel,
                request.Domain,
                catalogEnabled,
                salesPlugin is not null,
                hasDemoProducts,
                reference is not null,
                request.CatalogKinds,
                useWebSearch,
                hasWebSearch,
                useRobot,
                snapshot.Shop);
            var instructions = composer.Compose(promptContext, request.AddOns);
            stage = "context";
            prepared = await context.PrepareAsync(instructions, request.Summary, turns, client, token, reserve, salesPlugin?.InventoryPreview);
            if (prepared.SkippedMessages > prepared.SummarizedMessages)
                log.LogWarning("Chat {RequestId} received an empty summary. Replying with recent turns.", requestId);
            var options = context.ReplyOptions;
            var tools = new List<AITool>();
            foreach (var activePlugin in plugins)
                tools.AddRange(activePlugin.Tools());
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
                string? fallback = plugins.Select(plugin => plugin.Fallback).FirstOrDefault(text => text is not null);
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
            if (plugins.Select(plugin => plugin.Fallback).FirstOrDefault(text => text is not null) is { } result)
            {
                await onDelta((wroteText ? "\n\n" : "") + result + "\n\n" + error);
                return Complete();
            }
            throw new ChatReplyException(error, ex);
        }

        ChatCompletion Complete()
        {
            var products = new List<CatalogProduct>();
            var images = new List<CatalogImage>();
            var seenImageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sources = new List<CatalogSource>();
            var actions = new List<RobotAction>();
            foreach (var activePlugin in plugins)
            {
                products.AddRange(activePlugin.Products);
                foreach (var image in activePlugin.Images)
                {
                    if (seenImageUrls.Add(image.Url)) images.Add(image);
                }
                sources.AddRange(activePlugin.Sources);
                actions.AddRange(activePlugin.Actions);
            }

            IReadOnlyList<CatalogProduct> filteredProducts = wroteText && products.Count > 1
                ? FilterMentionedProducts(products, replyText.ToString())
                : products;
            return new(prepared?.Summary, prepared?.SummarizedMessages ?? 0, images,
                filteredProducts, sources, elapsed.ElapsedMilliseconds, actions);
        }
    }

    public Task<CatalogSnapshot> LoadCatalogAsync(bool useCatalog, string[]? catalogKinds, CancellationToken token) =>
        LoadCatalogAsync(useCatalog, catalogKinds, siteKey: null, token);

    public async Task<CatalogSnapshot> LoadCatalogAsync(bool useCatalog, string[]? catalogKinds, string? siteKey, CancellationToken token)
    {
        if (!useCatalog) return new(null, false, false);

        CatalogItem[]? records = null;
        bool versioned = false;
        bool demoProducts = false;
        ShopDto? shop = null;

        if (!string.IsNullOrWhiteSpace(siteKey))
        {
            if (shopStore is null)
                return new(null, false, false);

            shop = await shopStore.GetBySiteKeyAsync(siteKey, token);
            if (shop is null)
                return new(null, false, false);

            records = await shopStore.LoadCatalogAsync(shop.SiteKey, token);
            versioned = true;
        }
        else if (AppSettings.CatalogPath is { } path)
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

        return new(records, versioned, demoProducts, shop);
    }

    public Task<string> PreviewPromptAsync(string? contextText, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, bool? useCatalog, string[]? catalogKinds, CancellationToken token) =>
        PreviewPromptAsync(contextText, channel, domain, addOns, useCatalog, catalogKinds, useWebSearch: null, token);

    public Task<string> PreviewPromptAsync(string? contextText, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, bool? useCatalog, string[]? catalogKinds, bool? useWebSearch, CancellationToken token) =>
        PreviewPromptAsync(contextText, channel, domain, addOns, useCatalog, catalogKinds, useWebSearch, useRobot: null, siteKey: null, token);

    public Task<string> PreviewPromptAsync(string? contextText, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, bool? useCatalog, string[]? catalogKinds, bool? useWebSearch, bool? useRobot, CancellationToken token) =>
        PreviewPromptAsync(contextText, channel, domain, addOns, useCatalog, catalogKinds, useWebSearch, useRobot, siteKey: null, token);

    public async Task<string> PreviewPromptAsync(string? contextText, string? channel, string? domain,
        IReadOnlyList<PromptSection>? addOns, bool? useCatalog, string[]? catalogKinds, bool? useWebSearch, bool? useRobot,
        string? siteKey, CancellationToken token)
    {
        bool catalogEnabled = useCatalog != false;
        var snapshot = await LoadCatalogAsync(catalogEnabled, catalogKinds, siteKey, token);
        bool webSearchEnabled = useWebSearch == true;
        bool useRobotEnabled = useRobot == true;
        var pipeline = PipelineResolver.Resolve(useRobotEnabled, catalogEnabled, snapshot.Records is not null, siteKey);
        var promptContext = BuildPromptContext(
            pipeline,
            contextText,
            channel,
            domain,
            catalogEnabled,
            snapshot.Records is not null,
            snapshot.HasDemoProducts,
            hasImage: false,
            catalogKinds,
            webSearchEnabled,
            hasWebSearch: webSearchEnabled && webSearch is not null,
            robotEnabled: useRobotEnabled,
            shop: snapshot.Shop);
        return composer.Compose(promptContext, addOns);
    }

    private static PromptContext BuildPromptContext(ChatPipeline pipeline, string? contextText, string? channel, string? domain,
        bool catalogEnabled, bool hasCatalog, bool hasDemoProducts, bool hasImage, string[]? catalogKinds,
        bool webSearchEnabled, bool hasWebSearch, bool robotEnabled, ShopDto? shop = null) => new()
    {
        Pipeline = pipeline,
        Channel = PromptComposer.ParseChannel(channel),
        Domain = domain,
        CatalogEnabled = catalogEnabled,
        CatalogKinds = NormalizeCatalogKinds(catalogKinds),
        HasCatalog = hasCatalog,
        HasDemoProducts = hasDemoProducts,
        HasImage = hasImage,
        RobotEnabled = robotEnabled,
        WebSearchEnabled = webSearchEnabled,
        HasWebSearch = hasWebSearch,
        ShopName = shop?.Name,
        ShopIndustry = shop?.Industry,
        ShopDomainPrompt = shop?.DomainPrompt,
        ShopAttributeKeys = shop?.AttributeKeys,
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
        if (mentioned.Length > 0) return mentioned;
        return IndicatesNoCatalogMatch(foldedReply) ? [] : products;
    }

    private static bool IndicatesNoCatalogMatch(string foldedReply) =>
        foldedReply.Contains("currently no ", StringComparison.Ordinal)
        || foldedReply.Contains("no matching ", StringComparison.Ordinal)
        || foldedReply.Contains("not in the showroom", StringComparison.Ordinal)
        || foldedReply.Contains("not in the catalog", StringComparison.Ordinal)
        || foldedReply.Contains("chua tim thay ", StringComparison.Ordinal)
        || foldedReply.Contains("khong tim thay ", StringComparison.Ordinal)
        || foldedReply.Contains("khong co san pham", StringComparison.Ordinal)
        || foldedReply.Contains("chua co san pham", StringComparison.Ordinal)
        || foldedReply.Contains("hien khong co ", StringComparison.Ordinal)
        || foldedReply.Contains("hien chua co ", StringComparison.Ordinal);
}

public sealed record CatalogSnapshot(CatalogItem[]? Records, bool Versioned, bool HasDemoProducts, ShopDto? Shop = null);
public sealed record ChatRequest(string? Context, ChatTurn[]? Messages, string? Summary, string? ImageData, ChatImageReference? ImageReference,
    string? Channel = null, string? Domain = null, IReadOnlyList<PromptSection>? AddOns = null,
    bool? UseCatalog = null, bool? VisionEnabled = null, string[]? CatalogKinds = null, bool? UseWebSearch = null,
    bool? UseRobot = null, string? SiteKey = null, bool? UseMusic = null);
public sealed record ChatTurn(string Role, string? Text);
public sealed record ChatCompletion(string? Summary, int Covered, IReadOnlyList<CatalogImage> Images,
    IReadOnlyList<CatalogProduct> Products, IReadOnlyCollection<CatalogSource> Sources, long? ElapsedMs = null,
    IReadOnlyList<RobotAction>? Actions = null);
public sealed class ChatReplyException(string message, Exception inner) : Exception(message, inner);

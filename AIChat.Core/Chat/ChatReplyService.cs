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
        ReplyAsync(request, messages, onDelta, onStatus: null, onReasoning: null, requestId, requestAborted);

    public Task<ChatCompletion> ReplyAsync(ChatRequest request, ChatTurn[] messages, Func<string, Task> onDelta,
        Func<string, Task>? onStatus, string requestId, CancellationToken requestAborted) =>
        ReplyAsync(request, messages, onDelta, onStatus, onReasoning: null, requestId, requestAborted);

    public async Task<ChatCompletion> ReplyAsync(ChatRequest request, ChatTurn[] messages, Func<string, Task> onDelta,
        Func<string, Task>? onStatus, Func<string, Task>? onReasoning, string requestId, CancellationToken requestAborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        var token = deadline.Token;

        var state = new ReplyState();
        try
        {
            // Step 1: Nạp catalog (theo siteKey hoặc file local), chuẩn hóa lịch sử chat và ảnh đính kèm
            var input = await LoadTurnInputAsync(request, messages, token);

            // Step 2: Chọn plugins (Sales / Robot / Music / WebSearch) và xác định pipeline chạy
            var selection = SelectPluginsAndPipeline(request, input, onStatus, state.Plugins);

            // Step 3: Rẽ nhánh Guardrail — chặn prompt injection / câu hỏi off-topic trước khi gọi LLM
            if (TryBlockByGuard(selection.Pipeline, input, selection.UseWebSearch, requestId, out string blockedReply))
            {
                await onDelta(blockedReply);
                state.ReplyText.Append(blockedReply);
                return BuildCompletion(state);
            }

            // Step 4a: Rẽ nhánh trả nhanh Sales — nếu hỏi khớp chính xác 1 mục (tên/SKU/ID) thì trả thẳng không gọi LLM
            if (TryBuildExactCatalogReply(input, selection.SalesPlugin, out string exactReply))
            {
                await onDelta(exactReply);
                return BuildCompletion(state);
            }

            // Step 4b: Rẽ nhánh trả nhanh Robot/Media (System 1) — lệnh điều khiển nhạc ngắn/rõ chạy tức thì không gọi LLM
            if (await TryExecuteRobotFastPathAsync(input, selection.RobotPlugin, onDelta, state, token))
                return BuildCompletion(state);

            // Step 5: Soạn system prompt theo pipeline/shop và nén ngữ cảnh (summary + trừ quota token cho tool/ảnh)
            state.Stage = "context";
            state.Prepared = await PrepareContextAsync(request, input, selection, state.Plugins, requestId, token);

            // Step 6: Gom toàn bộ AITool từ các plugin đã chọn, gắn ảnh (vision) và cấu hình Thinking/Reasoning
            var (options, imageOwner, thinkingActive) = ConfigureToolsVisionAndThinking(
                request, selection, input, state.Prepared, state.Plugins, onStatus);

            // Step 7: Gọi LLM stream câu trả lời (tự retry không kèm reasoning/pixel nếu gateway từ chối + fallback nếu rỗng)
            state.Stage = "model";
            await StreamReplyWithFallbackAsync(
                state, options, input.Image, imageOwner, onDelta, onStatus,
                thinkingActive ? onReasoning : null, token);

            // Step 8: Tổng hợp products, images, sources, actions từ các plugin đã chạy
            return BuildCompletion(state);
        }
        catch (Exception ex) when (!requestAborted.IsCancellationRequested)
        {
            return await HandleReplyErrorAsync(ex, state, requestId, onDelta, token);
        }
    }

    private async Task<TurnInput> LoadTurnInputAsync(ChatRequest request, ChatTurn[] messages, CancellationToken token)
    {
        bool catalogEnabled = request.UseCatalog != false;
        var snapshot = await LoadCatalogAsync(catalogEnabled, request.CatalogKinds, request.SiteKey, token);
        var turns = messages
            .Select(m => new ChatMessage(m.Role == "user" ? ChatRole.User : ChatRole.Assistant, m.Text ?? ""))
            .ToArray();
        var image = request.ImageData is { } pasted
            ? new ReferencedImage(new DataContent(pasted), "Image attached to this message.", pasted)
            : request.ImageReference?.Resolve(snapshot.Records ?? []);
        return new(catalogEnabled, snapshot, turns, image);
    }

    private PluginSelection SelectPluginsAndPipeline(
        ChatRequest request,
        TurnInput input,
        Func<string, Task>? onStatus,
        List<IChatPlugin> plugins)
    {
        CatalogPlugin? salesPlugin = null;
        if (input.Snapshot.Records is { } records)
        {
            string? shopSourceKey = input.Snapshot.Shop is { } activeShop
                ? PostgresShopStore.SourceKeyFor(activeShop.SiteKey)
                : null;
            salesPlugin = new(records, search, input.Image?.Source, log, input.Snapshot.Versioned, onStatus, shopSourceKey, input.Turns[^1].Text);
            plugins.Add(salesPlugin);
        }

        RobotPlugin? robotPlugin = null;
        bool useRobot = request.UseRobot == true;
        if (useRobot)
        {
            robotPlugin = new RobotPlugin(log, onStatus, youtubeSearch);
            plugins.Add(robotPlugin);
        }
        else if (request.UseMusic == true)
        {
            robotPlugin = new RobotPlugin(log, onStatus, youtubeSearch, mediaOnly: true);
            plugins.Add(robotPlugin);
        }

        bool useWebSearch = request.UseWebSearch == true;
        bool hasWebSearch = useWebSearch && webSearch is not null;
        if (hasWebSearch)
            plugins.Add(new WebSearchPlugin(webSearch!, log, onStatus));

        var pipeline = PipelineResolver.Resolve(useRobot, input.CatalogEnabled, salesPlugin is not null, request.SiteKey);
        return new(pipeline, salesPlugin, robotPlugin, useRobot, useWebSearch, hasWebSearch);
    }

    private bool TryBlockByGuard(
        ChatPipeline pipeline,
        TurnInput input,
        bool useWebSearch,
        string requestId,
        out string reply)
    {
        var decision = guards.InspectInput(new(
            pipeline,
            input.Turns[^1].Text ?? "",
            input.Image is not null,
            useWebSearch,
            input.Snapshot.Shop));
        if (decision.Allowed)
        {
            reply = "";
            return false;
        }

        log.LogWarning("Chat {RequestId} blocked by {Pipeline} guard ({Category}: {Reason}).",
            requestId, pipeline, decision.Category, decision.Reason);
        reply = decision.ReplyMessage ?? "Xin lỗi, yêu cầu này nằm ngoài phạm vi hỗ trợ.";
        return true;
    }

    private static bool TryBuildExactCatalogReply(TurnInput input, CatalogPlugin? salesPlugin, out string description)
    {
        if (input.Image is not null || salesPlugin is null || salesPlugin.Named(input.Turns[^1].Text) is not { Length: 1 } named)
        {
            description = "";
            return false;
        }

        description = string.Join("\n\n", named.Select(i => $"**{i.Title}**\n\n{i.Text}".TrimEnd()));
        if (input.Snapshot.HasDemoProducts && named[0].RecordKind == CatalogData.Product)
            description += "\n\nMẫu showroom, giá minh họa.";
        salesPlugin.RecordResults(named, includeImages: true);
        return true;
    }

    private static async Task<bool> TryExecuteRobotFastPathAsync(
        TurnInput input,
        RobotPlugin? robotPlugin,
        Func<string, Task> onDelta,
        ReplyState state,
        CancellationToken token)
    {
        if (input.Image is not null || robotPlugin is null)
            return false;
        if (!RobotCommandFastPath.TryMatch(input.Turns[^1].Text, out var command))
            return false;

        string replyMessage = command.ReplyMessage;
        switch (command.Action)
        {
            case RobotFastAction.StopMedia:
                await robotPlugin.StopMediaAsync();
                break;
            case RobotFastAction.PauseMusic:
                await robotPlugin.PauseMusicAsync();
                break;
            case RobotFastAction.ResumeMusic:
                await robotPlugin.ResumeMusicAsync();
                break;
            case RobotFastAction.NextTrack:
                await robotPlugin.NextTrackAsync();
                break;
            case RobotFastAction.PrevTrack:
                await robotPlugin.PrevTrackAsync();
                break;
            case RobotFastAction.PlayMusic:
                if (string.IsNullOrWhiteSpace(command.Query))
                    return false;
                var playResult = await robotPlugin.PlayMusicAsync(command.Query, cancellationToken: token);
                string? videoId = playResult.TryGetProperty("videoId", out var vidEl) && vidEl.ValueKind == JsonValueKind.String
                    ? vidEl.GetString()
                    : null;
                string title = playResult.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(titleEl.GetString())
                    ? titleEl.GetString()!
                    : command.Query;
                if (!string.IsNullOrWhiteSpace(videoId))
                {
                    replyMessage = command.IsEnglish
                        ? $"Playing “{title}” now."
                        : $"Đang mở “{title}” cho bạn nhé.";
                }
                else
                {
                    replyMessage = command.IsEnglish
                        ? $"I couldn't find a direct stream for “{command.Query}” on YouTube right now."
                        : $"Mình chưa tìm thấy luồng phát trực tiếp cho “{command.Query}” trên YouTube, bạn thử bấm mở YouTube hoặc nói rõ tên bài hơn nhé.";
                }
                break;
            default:
                return false;
        }

        await onDelta(replyMessage);
        state.ReplyText.Append(replyMessage);
        return true;
    }

    private async Task<PreparedChat> PrepareContextAsync(
        ChatRequest request,
        TurnInput input,
        PluginSelection selection,
        List<IChatPlugin> plugins,
        string requestId,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input.Turns[^1].Text))
            input.Turns[^1] = new(ChatRole.User, "Hãy phản hồi về ảnh mình vừa gửi.");

        int reserve = plugins.Sum(plugin => plugin.ContextReserve)
            + (input.Image is null ? 0 : ReferencedImage.ContextReserve);
        var promptContext = BuildPromptContext(
            selection.Pipeline,
            request.Context,
            request.Channel,
            request.Domain,
            input.CatalogEnabled,
            selection.SalesPlugin is not null,
            input.Snapshot.HasDemoProducts,
            input.Image is not null,
            request.CatalogKinds,
            selection.UseWebSearch,
            selection.HasWebSearch,
            selection.UseRobot,
            input.Snapshot.Shop);
        var instructions = composer.Compose(promptContext, request.AddOns);

        var prepared = await context.PrepareAsync(
            instructions, request.Summary, input.Turns, client, token, reserve, selection.SalesPlugin?.InventoryPreview);
        if (prepared.SkippedMessages > prepared.SummarizedMessages)
            log.LogWarning("Chat {RequestId} received an empty summary. Replying with recent turns.", requestId);
        return prepared;
    }

    public static bool TryValidateReasoningEffort(string? raw, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;

        string key = raw.Trim().ToLowerInvariant();
        normalized = key switch
        {
            "none" or "off" or "false" or "0" => "none",
            "low" => "low",
            "medium" or "med" => "medium",
            "high" => "high",
            "xhigh" or "extra_high" or "extra-high" or "extrahigh" => "xhigh",
            _ => null
        };
        return normalized is not null;
    }

    internal static (bool Enabled, ReasoningEffort Effort, string EffortCode) ResolveReasoning(ChatRequest request, bool isRobot)
    {
        // Chế độ Robot & Voice luôn tắt hẳn Thinking để ưu tiên phản hồi nhanh và đọc loa tự nhiên.
        if (isRobot || string.Equals(request.Channel, "robot", StringComparison.OrdinalIgnoreCase))
            return (false, ReasoningEffort.None, "none");

        bool serverDefaultEnabled = !string.Equals(AppSettings.Get("Chat:ThinkingEnabled", "AICHAT_THINKING_ENABLED"),
            "false", StringComparison.OrdinalIgnoreCase);
        string serverDefaultEffort = TryValidateReasoningEffort(
            AppSettings.Get("Chat:ReasoningEffort", "AICHAT_REASONING_EFFORT"), out string? cfgEffort) && cfgEffort is not null
            ? cfgEffort
            : "medium";
        if (serverDefaultEffort == "none") serverDefaultEffort = "medium";

        string? requestedEffort = TryValidateReasoningEffort(request.ReasoningEffort, out string? reqEffort)
            ? reqEffort
            : null;
        bool enabled = request.ThinkingEnabled ?? (requestedEffort is not null ? requestedEffort != "none" : serverDefaultEnabled);
        if (!enabled)
            return (false, ReasoningEffort.None, "none");

        string effectiveCode = requestedEffort is null or "none" ? serverDefaultEffort : requestedEffort;
        ReasoningEffort effort = effectiveCode switch
        {
            "low" => ReasoningEffort.Low,
            "high" => ReasoningEffort.High,
            "xhigh" => ReasoningEffort.ExtraHigh,
            _ => ReasoningEffort.Medium
        };
        return (true, effort, effectiveCode);
    }

    private (ChatOptions Options, ChatMessage? ImageOwner, bool ThinkingActive) ConfigureToolsVisionAndThinking(
        ChatRequest request,
        PluginSelection selection,
        TurnInput input,
        PreparedChat prepared,
        List<IChatPlugin> plugins,
        Func<string, Task>? onStatus)
    {
        bool serverVision = !string.Equals(AppSettings.Get("Chat:VisionEnabled", "AICHAT_VISION_ENABLED"),
            "false", StringComparison.OrdinalIgnoreCase);
        bool vision = input.Image is not null && serverVision && request.VisionEnabled != false;

        var options = context.ReplyOptions;
        var tools = new List<AITool>();
        foreach (var activePlugin in plugins)
            tools.AddRange(activePlugin.Tools());
        options.Tools = tools.Count > 0 ? tools : null;
        options.AllowMultipleToolCalls = false;

        var (thinkingEnabled, reasoningEffort, _) = ResolveReasoning(request, selection.UseRobot);
        options.Reasoning = new ReasoningOptions
        {
            Effort = reasoningEffort,
            Output = thinkingEnabled ? ReasoningOutput.Full : ReasoningOutput.None
        };
        if (thinkingEnabled)
            options.MaxOutputTokens = context.ResolveReplyTokensForThinking(prepared.Messages, reasoningEffort);

        ChatMessage? imageOwner = input.Image?.Attach(
            prepared, input.Turns, options, request.ImageData is not null,
            request.ImageReference?.MessageIndex, vision, onStatus);
        return (options, imageOwner, thinkingEnabled);
    }

    private async Task StreamReplyWithFallbackAsync(
        ReplyState state,
        ChatOptions options,
        ReferencedImage? image,
        ChatMessage? imageOwner,
        Func<string, Task> onDelta,
        Func<string, Task>? onStatus,
        Func<string, Task>? onReasoning,
        CancellationToken token)
    {
        int? baseMaxTokens = context.ReplyOptions.MaxOutputTokens;
        async Task StreamAsync()
        {
            Func<string, Task>? reasoningHandler = onReasoning is null
                ? null
                : async chunk =>
                {
                    if (string.IsNullOrEmpty(chunk)) return;
                    state.WroteReasoning = true;
                    await onReasoning(chunk);
                };

            await foreach (var chunk in AssistantText.StreamAsync(client, state.Prepared!.Messages, options, reasoningHandler, token))
            {
                await onDelta(chunk);
                state.ReplyText.Append(chunk);
                state.WroteText = true;
            }
        }

        try
        {
            await StreamAsync();
        }
        catch (ClientResultException ex) when (ex.Status is 400 or 422
            && options.Reasoning is not null && !state.WroteText && !state.WroteReasoning && !token.IsCancellationRequested)
        {
            log.LogInformation("Retrying without reasoning_effort after HTTP {Status}.", ex.Status);
            options.Reasoning = null;
            options.MaxOutputTokens = baseMaxTokens;
            try
            {
                await StreamAsync();
            }
            catch (ClientResultException ex2) when (imageOwner is not null && image is not null
                && imageOwner.Contents.Contains(image.Content)
                && !state.WroteText && ex2.Status is 400 or 415 or 422 && !token.IsCancellationRequested)
            {
                if (onStatus is not null) await onStatus("Đang thử lại không kèm dữ liệu ảnh…");
                imageOwner.Contents.Remove(image.Content);
                options.Tools = options.Tools?.Where(tool => tool.Name != "ViewPreviousImage").ToList();
                imageOwner.Contents.Add(new TextContent("The model endpoint rejected the pixels. Only image metadata is available for description."));
                log.LogInformation("Retrying without image pixels after HTTP {Status}.", ex2.Status);
                await StreamAsync();
            }
        }
        catch (ClientResultException ex) when (imageOwner is not null && image is not null
            && imageOwner.Contents.Contains(image.Content)
            && !state.WroteText && ex.Status is 400 or 415 or 422 && !token.IsCancellationRequested)
        {
            if (onStatus is not null) await onStatus("Đang thử lại không kèm dữ liệu ảnh…");
            imageOwner.Contents.Remove(image.Content);
            options.Tools = options.Tools?.Where(tool => tool.Name != "ViewPreviousImage").ToList();
            imageOwner.Contents.Add(new TextContent("The model endpoint rejected the pixels. Only image metadata is available for description."));
            log.LogInformation("Retrying without image pixels after HTTP {Status}.", ex.Status);
            await StreamAsync();
        }

        if (!state.WroteText)
        {
            string? fallback = state.Plugins.Select(plugin => plugin.Fallback).FirstOrDefault(text => text is not null);
            if (fallback is null) throw new InvalidDataException("Empty model reply.");
            await onDelta(fallback);
            state.ReplyText.Append(fallback);
        }
    }

    private async Task<ChatCompletion> HandleReplyErrorAsync(
        Exception ex,
        ReplyState state,
        string requestId,
        Func<string, Task> onDelta,
        CancellationToken token)
    {
        var cause = ex.GetBaseException();
        int? status = ex is ClientResultException { Status: >= 100 } sdk ? sdk.Status : null;
        string gateway = ChatClientFactory.Endpoint.Authority;
        string reason = cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name;
        log.LogWarning("Chat {RequestId} failed during {Stage} after {Elapsed} ms. Model={Model} Gateway={Gateway} HTTP={Status} Cause={Reason}",
            requestId, state.Stage, state.Elapsed.ElapsedMilliseconds, ChatClientFactory.Model, gateway, status?.ToString() ?? "none", reason);

        string error = FormatReplyError(ex, cause, status, gateway, token);
        if (state.Plugins.Select(plugin => plugin.Fallback).FirstOrDefault(text => text is not null) is { } result)
        {
            await onDelta((state.WroteText ? "\n\n" : "") + result + "\n\n" + error);
            return BuildCompletion(state);
        }
        throw new ChatReplyException(error, ex);
    }

    private static string FormatReplyError(Exception ex, Exception cause, int? status, string gateway, CancellationToken token) => status switch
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

    private static ChatCompletion BuildCompletion(ReplyState state)
    {
        var products = new List<CatalogProduct>();
        var images = new List<CatalogImage>();
        var seenImageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<CatalogSource>();
        var actions = new List<RobotAction>();
        foreach (var activePlugin in state.Plugins)
        {
            products.AddRange(activePlugin.Products);
            foreach (var image in activePlugin.Images)
            {
                if (seenImageUrls.Add(image.Url)) images.Add(image);
            }
            sources.AddRange(activePlugin.Sources);
            actions.AddRange(activePlugin.Actions);
        }

        IReadOnlyList<CatalogProduct> filteredProducts = state.WroteText && products.Count > 1
            ? FilterMentionedProducts(products, state.ReplyText.ToString())
            : products;
        return new(state.Prepared?.Summary, state.Prepared?.SummarizedMessages ?? 0, images,
            filteredProducts, sources, state.Elapsed.ElapsedMilliseconds, actions);
    }

    private sealed record TurnInput(bool CatalogEnabled, CatalogSnapshot Snapshot, ChatMessage[] Turns, ReferencedImage? Image);
    private sealed record PluginSelection(ChatPipeline Pipeline, CatalogPlugin? SalesPlugin, RobotPlugin? RobotPlugin, bool UseRobot, bool UseWebSearch, bool HasWebSearch);
    private sealed class ReplyState
    {
        public Stopwatch Elapsed { get; } = Stopwatch.StartNew();
        public string Stage { get; set; } = "catalog";
        public List<IChatPlugin> Plugins { get; } = new(3);
        public PreparedChat? Prepared { get; set; }
        public bool WroteText { get; set; }
        public bool WroteReasoning { get; set; }
        public StringBuilder ReplyText { get; } = new();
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
        {
            if (replyText.Contains(product.Sku, StringComparison.OrdinalIgnoreCase)
                || replyText.Contains(product.Title, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string foldedTitle = CatalogText.Fold(product.Title);
            if (foldedTitle.Length > 0 && foldedReply.Contains(foldedTitle, StringComparison.Ordinal))
                return true;

            int dashIdx = product.Title.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 2)
            {
                string foldedBase = CatalogText.Fold(product.Title[..dashIdx]);
                if (foldedBase.Length >= 4 && foldedReply.Contains(foldedBase, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }).ToArray();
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
    bool? UseRobot = null, string? SiteKey = null, bool? UseMusic = null,
    bool? ThinkingEnabled = null, string? ReasoningEffort = null);
public sealed record ChatTurn(string Role, string? Text);
public sealed record ChatCompletion(string? Summary, int Covered, IReadOnlyList<CatalogImage> Images,
    IReadOnlyList<CatalogProduct> Products, IReadOnlyCollection<CatalogSource> Sources, long? ElapsedMs = null,
    IReadOnlyList<RobotAction>? Actions = null);
public sealed class ChatReplyException(string message, Exception inner) : Exception(message, inner);

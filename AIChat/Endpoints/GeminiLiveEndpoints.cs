using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class GeminiLiveEndpoints
{
    private const int MaxClientBinaryFrameBytes = 256 * 1024;
    private const int MaxClientTextFrameBytes = 64 * 1024;
    private const int MaxUpstreamMessageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan StartMessageTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(15);

    public static void Map(WebApplication app, SecurityOptions security)
    {
        app.MapGet("/api/gemini-live/models", ListModelsAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);

        var wsEndpoint = app.Map("/api/gemini-live/ws", HandleWebSocketAsync)
            .AddEndpointFilter(EndpointFilters.RequireServerOriginAsync);
        if (security.RateLimitEnabled)
            wsEndpoint.RequireRateLimiting("gemini_live");
    }

    private static async Task<IResult> ListModelsAsync(
        HttpContext http,
        GeminiLiveOptions options,
        GeminiLiveModelsClient modelsClient,
        CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        bool refresh = string.Equals(http.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);
        var models = await modelsClient.ListModelsAsync(forceRefresh: refresh, token);
        return Results.Ok(new
        {
            available = options.IsConfigured,
            defaultModel = options.DefaultModel,
            defaultVoice = options.DefaultVoice,
            maxSessionMinutes = options.MaxSessionMinutes,
            models,
            voices = GeminiLiveOptions.PrebuiltVoices
        });
    }

    private static async Task HandleWebSocketAsync(
        HttpContext http,
        GeminiLiveOptions options,
        ChatReplyService replies)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync("Yêu cầu phải sử dụng giao thức WebSocket.", http.RequestAborted);
            return;
        }

        if (!options.IsConfigured)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await http.Response.WriteAsJsonAsync(
                new { error = "Chưa cấu hình AICHAT_GEMINI_API_KEY trên server." },
                http.RequestAborted);
            return;
        }

        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.GeminiLive");
        using var clientWs = await http.WebSockets.AcceptWebSocketAsync();
        using var clientSendLock = new SemaphoreSlim(1, 1);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        sessionCts.CancelAfter(TimeSpan.FromMinutes(options.MaxSessionMinutes));

        GeminiLiveStartConfig startConfig;
        try
        {
            using var startCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
            startCts.CancelAfter(StartMessageTimeout);
            var startPayload = await ReceiveStartMessageAsync(clientWs, startCts.Token);
            if (startPayload is null)
            {
                await SendJsonSafeAsync(clientWs, clientSendLock, new
                {
                    type = "error",
                    error = "Thiếu cấu hình khởi tạo phiên Gemini Live (start)."
                }, CancellationToken.None);
                await CloseSafeAsync(clientWs, WebSocketCloseStatus.PolicyViolation, "Missing start config");
                return;
            }
            startConfig = startPayload;
        }
        catch (OperationCanceledException)
        {
            await CloseSafeAsync(clientWs, WebSocketCloseStatus.NormalClosure, "Start timeout");
            return;
        }
        catch (Exception ex) when (ex is WebSocketException or JsonException or InvalidOperationException)
        {
            await SendJsonSafeAsync(clientWs, clientSendLock, new
            {
                type = "error",
                error = GeminiLiveOptions.SanitizeErrorMessage(ex.Message, options.ApiKey)
            }, CancellationToken.None);
            await CloseSafeAsync(clientWs, WebSocketCloseStatus.InvalidPayloadData, "Invalid start payload");
            return;
        }

        string? normalizedModel = GeminiLiveOptions.NormalizeModelId(startConfig.Model);
        if (normalizedModel is not null && !GeminiLiveOptions.IsValidModelId(normalizedModel))
        {
            await SendJsonSafeAsync(clientWs, clientSendLock, new
            {
                type = "error",
                error = "Mã model Gemini Live không hợp lệ."
            }, CancellationToken.None);
            await CloseSafeAsync(clientWs, WebSocketCloseStatus.InvalidPayloadData, "Invalid model ID");
            return;
        }

        string activeModel = normalizedModel ?? options.DefaultModel;
        string activeVoice = GeminiLiveOptions.NormalizeVoice(startConfig.Voice, options.DefaultVoice);

        string? basePrompt = null;
        if (startConfig.UseShopPrompt)
        {
            try
            {
                string? siteKey = null;
                if (!string.IsNullOrWhiteSpace(startConfig.SiteKey)
                    && PostgresShopStore.TryNormalizeSiteKey(startConfig.SiteKey, out string normalizedSite))
                {
                    siteKey = normalizedSite;
                }
                bool isRobot = string.Equals(startConfig.Channel, "robot", StringComparison.OrdinalIgnoreCase);
                basePrompt = await replies.PreviewPromptAsync(
                    contextText: null,
                    channel: startConfig.Channel ?? "web",
                    domain: null,
                    addOns: null,
                    useCatalog: !isRobot,
                    catalogKinds: null,
                    useWebSearch: false,
                    useRobot: isRobot,
                    siteKey: siteKey,
                    sessionCts.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Gemini Live could not load shop prompt: {Message}", ex.Message);
            }
        }

        using var upstreamWs = new ClientWebSocket();
        upstreamWs.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        using var upstreamSendLock = new SemaphoreSlim(1, 1);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
            connectCts.CancelAfter(UpstreamConnectTimeout);
            Uri wsUri = options.BuildWebSocketUri();
            await upstreamWs.ConnectAsync(wsUri, connectCts.Token);

            string setupJson = options.BuildSetupPayload(startConfig with { Model = activeModel, Voice = activeVoice }, basePrompt);
            await SendTextSafeAsync(upstreamWs, upstreamSendLock, setupJson, connectCts.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException or UriFormatException)
        {
            logger.LogWarning("Failed to connect to Gemini Live ({Model}): {Message}",
                activeModel, GeminiLiveOptions.SanitizeErrorMessage(ex.Message, options.ApiKey));
            await SendJsonSafeAsync(clientWs, clientSendLock, new
            {
                type = "error",
                error = $"Không kết nối được Google Gemini Live ({activeModel}): {GeminiLiveOptions.SanitizeErrorMessage(ex.Message, options.ApiKey)}"
            }, CancellationToken.None);
            await CloseSafeAsync(clientWs, WebSocketCloseStatus.EndpointUnavailable, "Upstream connect failed");
            return;
        }

        logger.LogInformation("Gemini Live session started (model={Model}, voice={Voice}).", activeModel, activeVoice);

        Task clientToUpstream = PumpClientToUpstreamAsync(
            clientWs, upstreamWs, upstreamSendLock, sessionCts);
        Task upstreamToClient = PumpUpstreamToClientAsync(
            upstreamWs, clientWs, clientSendLock, options, activeModel, activeVoice, logger, sessionCts);

        await Task.WhenAny(clientToUpstream, upstreamToClient);
        try { sessionCts.Cancel(); } catch { }
        try { await Task.WhenAll(clientToUpstream, upstreamToClient); } catch { }

        await CloseSafeAsync(upstreamWs, WebSocketCloseStatus.NormalClosure, "Session ended");
        await CloseSafeAsync(clientWs, WebSocketCloseStatus.NormalClosure, "Session ended");
    }

    private static async Task<GeminiLiveStartConfig?> ReceiveStartMessageAsync(
        WebSocket clientWs,
        CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();

        WebSocketReceiveResult result;
        do
        {
            result = await clientWs.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (stream.Length + result.Count > MaxClientTextFrameBytes)
                throw new InvalidOperationException("Gói cấu hình khởi tạo quá lớn.");
            stream.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        if (result.MessageType != WebSocketMessageType.Text || stream.Length == 0)
            return null;

        using var doc = JsonDocument.Parse(stream.ToArray());
        var root = doc.RootElement;
        string? type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString()
            : null;
        if (!string.Equals(type, "start", StringComparison.OrdinalIgnoreCase))
            return null;

        string? GetString(string name) =>
            root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        bool GetBool(string name, bool fallback) =>
            root.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? el.GetBoolean()
                : fallback;
        double? GetDouble(string name) =>
            root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d)
                ? d
                : null;

        return new GeminiLiveStartConfig(
            Model: GetString("model"),
            Voice: GetString("voice"),
            Language: GetString("language"),
            Temperature: GetDouble("temperature"),
            VadSensitivity: GetString("vadSensitivity"),
            InputTranscription: GetBool("inputTranscription", true),
            OutputTranscription: GetBool("outputTranscription", true),
            SystemInstruction: GetString("systemInstruction"),
            UseShopPrompt: GetBool("useShopPrompt", false),
            Channel: GetString("channel"),
            SiteKey: GetString("siteKey"));
    }

    private static async Task PumpClientToUpstreamAsync(
        WebSocket clientWs,
        ClientWebSocket upstreamWs,
        SemaphoreSlim upstreamSendLock,
        CancellationTokenSource sessionCts)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();
        CancellationToken token = sessionCts.Token;

        try
        {
            while (clientWs.State == WebSocketState.Open && upstreamWs.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                stream.SetLength(0);
                int maxBytes = MaxClientBinaryFrameBytes;
                WebSocketReceiveResult result;
                do
                {
                    result = await clientWs.ReceiveAsync(buffer, token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    maxBytes = result.MessageType == WebSocketMessageType.Text
                        ? MaxClientTextFrameBytes
                        : MaxClientBinaryFrameBytes;

                    if (stream.Length + result.Count > maxBytes)
                        return;

                    stream.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (stream.Length == 0) continue;

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    string base64 = Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
                    string payload = JsonSerializer.Serialize(new
                    {
                        realtimeInput = new
                        {
                            audio = new
                            {
                                mimeType = "audio/pcm;rate=16000",
                                data = base64
                            }
                        }
                    });
                    await SendTextSafeAsync(upstreamWs, upstreamSendLock, payload, token);
                    continue;
                }

                using var doc = JsonDocument.Parse(stream.ToArray());
                var root = doc.RootElement;
                string? type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString()
                    : null;

                switch (type)
                {
                    case "stop":
                        return;
                    case "audio_stream_end":
                        await SendTextSafeAsync(upstreamWs, upstreamSendLock,
                            """{"realtimeInput":{"audioStreamEnd":true}}""", token);
                        break;
                    case "text":
                        string? text = root.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String
                            ? CatalogData.Clean(txtEl.GetString())
                            : null;
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            if (text.Length > 4000) text = text[..4000];
                            string payload = JsonSerializer.Serialize(new
                            {
                                clientContent = new
                                {
                                    turns = new[]
                                    {
                                        new
                                        {
                                            role = "user",
                                            parts = new[] { new { text } }
                                        }
                                    },
                                    turnComplete = true
                                }
                            });
                            await SendTextSafeAsync(upstreamWs, upstreamSendLock, payload, token);
                        }
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or JsonException or IOException)
        {
            /* Normal shutdown or client disconnect. */
        }
    }

    private static async Task PumpUpstreamToClientAsync(
        ClientWebSocket upstreamWs,
        WebSocket clientWs,
        SemaphoreSlim clientSendLock,
        GeminiLiveOptions options,
        string activeModel,
        string activeVoice,
        ILogger logger,
        CancellationTokenSource sessionCts)
    {
        var buffer = new byte[32 * 1024];
        using var stream = new MemoryStream();
        CancellationToken token = sessionCts.Token;

        try
        {
            while (upstreamWs.State == WebSocketState.Open && clientWs.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                stream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await upstreamWs.ReceiveAsync(buffer, token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        string reason = GeminiLiveOptions.SanitizeErrorMessage(result.CloseStatusDescription, options.ApiKey);
                        if (result.CloseStatus is not null && result.CloseStatus != WebSocketCloseStatus.NormalClosure)
                        {
                            logger.LogWarning("Gemini Live upstream closed ({Code}): {Reason}", (int)result.CloseStatus.Value, reason);
                            await SendJsonSafeAsync(clientWs, clientSendLock, new
                            {
                                type = "error",
                                error = $"Gemini Live ngắt kết nối (mã {(int)result.CloseStatus.Value}): {reason}"
                            }, CancellationToken.None);
                        }
                        return;
                    }
                    if (stream.Length + result.Count > MaxUpstreamMessageBytes)
                    {
                        await SendJsonSafeAsync(clientWs, clientSendLock, new
                        {
                            type = "error",
                            error = "Gói dữ liệu từ Gemini Live vượt quá giới hạn."
                        }, CancellationToken.None);
                        return;
                    }
                    stream.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (stream.Length == 0 || result.MessageType != WebSocketMessageType.Text)
                    continue;

                using var doc = JsonDocument.Parse(stream.ToArray());
                var root = doc.RootElement;

                if (root.TryGetProperty("setupComplete", out _))
                {
                    await SendJsonSafeAsync(clientWs, clientSendLock, new
                    {
                        type = "ready",
                        model = activeModel,
                        voice = activeVoice,
                        maxSessionMinutes = options.MaxSessionMinutes
                    }, token);
                    continue;
                }

                if (root.TryGetProperty("error", out var errEl))
                {
                    string errText = errEl.ValueKind == JsonValueKind.Object
                        && errEl.TryGetProperty("message", out var msgEl)
                        && msgEl.ValueKind == JsonValueKind.String
                            ? msgEl.GetString()!
                            : errEl.ToString();
                    await SendJsonSafeAsync(clientWs, clientSendLock, new
                    {
                        type = "error",
                        error = GeminiLiveOptions.SanitizeErrorMessage(errText, options.ApiKey)
                    }, token);
                    continue;
                }

                if (root.TryGetProperty("goAway", out var goAwayEl))
                {
                    string? timeLeft = goAwayEl.ValueKind == JsonValueKind.Object
                        && goAwayEl.TryGetProperty("timeLeft", out var tlEl)
                        && tlEl.ValueKind == JsonValueKind.String
                            ? tlEl.GetString()
                            : null;
                    await SendJsonSafeAsync(clientWs, clientSendLock, new
                    {
                        type = "go_away",
                        timeLeft
                    }, token);
                    continue;
                }

                if (!root.TryGetProperty("serverContent", out var content) || content.ValueKind != JsonValueKind.Object)
                    continue;

                if (content.TryGetProperty("interrupted", out var intEl) && intEl.ValueKind == JsonValueKind.True)
                {
                    await SendJsonSafeAsync(clientWs, clientSendLock, new { type = "interrupted" }, token);
                }

                if (content.TryGetProperty("interimInputTranscription", out var interimEl)
                    && interimEl.ValueKind == JsonValueKind.Object
                    && interimEl.TryGetProperty("text", out var interimTextEl)
                    && interimTextEl.ValueKind == JsonValueKind.String)
                {
                    string? txt = interimTextEl.GetString();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        await SendJsonSafeAsync(clientWs, clientSendLock, new
                        {
                            type = "input_transcript_interim",
                            text = txt
                        }, token);
                    }
                }

                if (content.TryGetProperty("inputTranscription", out var inEl)
                    && inEl.ValueKind == JsonValueKind.Object
                    && inEl.TryGetProperty("text", out var inTextEl)
                    && inTextEl.ValueKind == JsonValueKind.String)
                {
                    string? txt = inTextEl.GetString();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        await SendJsonSafeAsync(clientWs, clientSendLock, new
                        {
                            type = "input_transcript",
                            text = txt
                        }, token);
                    }
                }

                if (content.TryGetProperty("outputTranscription", out var outEl)
                    && outEl.ValueKind == JsonValueKind.Object
                    && outEl.TryGetProperty("text", out var outTextEl)
                    && outTextEl.ValueKind == JsonValueKind.String)
                {
                    string? txt = outTextEl.GetString();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        await SendJsonSafeAsync(clientWs, clientSendLock, new
                        {
                            type = "output_transcript",
                            text = txt
                        }, token);
                    }
                }

                if (content.TryGetProperty("modelTurn", out var turnEl)
                    && turnEl.ValueKind == JsonValueKind.Object
                    && turnEl.TryGetProperty("parts", out var partsEl)
                    && partsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in partsEl.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object) continue;
                        if (!part.TryGetProperty("inlineData", out var inlineEl) || inlineEl.ValueKind != JsonValueKind.Object)
                            continue;

                        string? mimeType = inlineEl.TryGetProperty("mimeType", out var mimeEl) && mimeEl.ValueKind == JsonValueKind.String
                            ? mimeEl.GetString()
                            : null;
                        string? data = inlineEl.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.String
                            ? dataEl.GetString()
                            : null;

                        if (string.IsNullOrWhiteSpace(data)
                            || mimeType is null
                            || !mimeType.StartsWith("audio/pcm", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        byte[] pcmBytes = Convert.FromBase64String(data);
                        if (pcmBytes.Length > 0)
                            await SendBinarySafeAsync(clientWs, clientSendLock, pcmBytes, token);
                    }
                }

                if (content.TryGetProperty("turnComplete", out var tcEl) && tcEl.ValueKind == JsonValueKind.True)
                {
                    await SendJsonSafeAsync(clientWs, clientSendLock, new { type = "turn_complete" }, token);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or JsonException or FormatException or IOException)
        {
            /* Normal shutdown or upstream disconnect. */
        }
    }

    private static async Task SendJsonSafeAsync(WebSocket ws, SemaphoreSlim sendLock, object payload, CancellationToken token)
    {
        string json = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
        await SendTextSafeAsync(ws, sendLock, json, token);
    }

    private static async Task SendTextSafeAsync(WebSocket ws, SemaphoreSlim sendLock, string text, CancellationToken token)
    {
        if (ws.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await sendLock.WaitAsync(token);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task SendBinarySafeAsync(WebSocket ws, SemaphoreSlim sendLock, byte[] bytes, CancellationToken token)
    {
        if (ws.State != WebSocketState.Open) return;
        await sendLock.WaitAsync(token);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task CloseSafeAsync(WebSocket ws, WebSocketCloseStatus status, string description)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(status, description, cts.Token);
            }
        }
        catch { /* Best-effort WebSocket closure. */ }
    }
}

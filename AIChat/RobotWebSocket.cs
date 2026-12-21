using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static partial class RobotWebSocket
{
    private const int MaxAudioBufferBytes = 8 * 1024 * 1024;
    private const int MaxControlMessageBytes = 512 * 1024;
    private const int TtsStreamChunkBytes = 8192;

    public static async Task HandleAsync(
        HttpContext http,
        ChatReplyService replies,
        PartitionedRateLimiter<HttpContext>? chatLimiter)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync("Yêu cầu phải sử dụng giao thức WebSocket.", http.RequestAborted);
            return;
        }

        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIChat.RobotWS");
        var stt = http.RequestServices.GetService<ISpeechToTextClient>();
        var tts = http.RequestServices.GetService<ITextToSpeechClient>();
        using var sendLock = new SemaphoreSlim(1, 1);
        var state = new SessionState();
        using var audioBuffer = new MemoryStream();
        var receiveBuffer = new byte[16 * 1024];
        var receiveSegment = new ArraySegment<byte>(receiveBuffer);
        CancellationTokenSource? turnCts = null;
        Task? activeTurnTask = null;

        async Task CancelActiveTurnAsync()
        {
            if (turnCts is not null)
            {
                try { turnCts.Cancel(); } catch { }
            }
            if (activeTurnTask is not null)
            {
                try { await activeTurnTask; } catch { }
                activeTurnTask = null;
            }
            turnCts?.Dispose();
            turnCts = null;
        }

        try
        {
            while (socket.State == WebSocketState.Open && !http.RequestAborted.IsCancellationRequested)
            {
                using var messageStream = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(receiveSegment, http.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await CancelActiveTurnAsync();
                        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        {
                            await socket.CloseAsync(
                                result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                                result.CloseStatusDescription ?? "Closed",
                                CancellationToken.None);
                        }
                        return;
                    }

                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        if (audioBuffer.Length + result.Count > MaxAudioBufferBytes)
                        {
                            await SendJsonAsync(socket, sendLock, new
                            {
                                type = "error",
                                error = "Đoạn âm thanh vượt quá giới hạn cho phép (8 MB)."
                            }, http.RequestAborted);
                            audioBuffer.SetLength(0);
                            break;
                        }
                        audioBuffer.Write(receiveBuffer, 0, result.Count);
                    }
                    else
                    {
                        if (messageStream.Length + result.Count > MaxControlMessageBytes)
                        {
                            await SendJsonAsync(socket, sendLock, new
                            {
                                type = "error",
                                error = "Thông điệp điều khiển quá lớn."
                            }, http.RequestAborted);
                            break;
                        }
                        messageStream.Write(receiveBuffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || messageStream.Length == 0)
                    continue;

                WsClientMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<WsClientMessage>(messageStream.ToArray(), JsonSerializerOptions.Web);
                }
                catch (JsonException)
                {
                    await SendJsonAsync(socket, sendLock, new { type = "error", error = "JSON không hợp lệ." }, http.RequestAborted);
                    continue;
                }
                if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
                    continue;

                switch (msg.Type.Trim().ToLowerInvariant())
                {
                    case "ping":
                        await SendJsonAsync(socket, sendLock, new { type = "pong" }, http.RequestAborted);
                        break;
                    case "config":
                        if (!await ApplyConfigAsync(http, socket, sendLock, state, msg, http.RequestAborted))
                            return;
                        break;
                    case "speech_start":
                        audioBuffer.SetLength(0);
                        break;
                    case "cancel":
                        await CancelActiveTurnAsync();
                        await SendJsonAsync(socket, sendLock, new { type = "cancelled" }, http.RequestAborted);
                        break;
                    case "speech_end":
                    {
                        byte[] capturedAudio = audioBuffer.ToArray();
                        audioBuffer.SetLength(0);
                        await CancelActiveTurnAsync();
                        if (chatLimiter is not null)
                        {
                            using var lease = await chatLimiter.AcquireAsync(http, 1, http.RequestAborted);
                            if (!lease.IsAcquired)
                            {
                                await SendJsonAsync(socket, sendLock, new
                                {
                                    type = "error",
                                    code = 429,
                                    error = "Bạn gửi yêu cầu quá nhanh. Vui lòng chờ một lát rồi thử lại."
                                }, http.RequestAborted);
                                break;
                            }
                        }
                        var snapshot = state.Snapshot();
                        var history = msg.Messages;
                        turnCts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                        var turnToken = turnCts.Token;
                        activeTurnTask = RunVoiceTurnAsync(
                            socket, sendLock, replies, stt, tts, logger,
                            snapshot, capturedAudio, history, msg.Prompt,
                            http.TraceIdentifier, turnToken);
                        break;
                    }
                    case "chat":
                    {
                        await CancelActiveTurnAsync();
                        if (chatLimiter is not null)
                        {
                            using var lease = await chatLimiter.AcquireAsync(http, 1, http.RequestAborted);
                            if (!lease.IsAcquired)
                            {
                                await SendJsonAsync(socket, sendLock, new
                                {
                                    type = "error",
                                    code = 429,
                                    error = "Bạn gửi yêu cầu quá nhanh. Vui lòng chờ một lát rồi thử lại."
                                }, http.RequestAborted);
                                break;
                            }
                        }
                        var snapshot = state.Snapshot();
                        var history = msg.Messages;
                        string? userText = CatalogData.Clean(msg.Text);
                        turnCts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                        var turnToken = turnCts.Token;
                        activeTurnTask = RunChatTurnAsync(
                            socket, sendLock, replies, tts, logger,
                            snapshot, userText, history, http.TraceIdentifier, turnToken);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
        catch (WebSocketException) { }
        finally
        {
            await CancelActiveTurnAsync();
        }
    }

    private static async Task<bool> ApplyConfigAsync(
        HttpContext http,
        WebSocket socket,
        SemaphoreSlim sendLock,
        SessionState state,
        WsClientMessage msg,
        CancellationToken token)
    {
        string? siteKey = CatalogData.Clean(msg.SiteKey);
        if (siteKey is not null && !PostgresShopStore.TryNormalizeSiteKey(siteKey, out siteKey))
        {
            await SendJsonAsync(socket, sendLock, new
            {
                type = "error",
                error = "Mã shop (siteKey) chỉ gồm 2-63 ký tự thường a-z, 0-9, '-' hoặc '_'."
            }, token);
            return true;
        }
        if (siteKey is not null && !await EndpointFilters.IsWidgetOriginAllowedAsync(http, siteKey, token))
        {
            await SendJsonAsync(socket, sendLock, new
            {
                type = "error",
                code = 403,
                error = "Tên miền hiện tại chưa được cấp phép nhúng widget cho shop này."
            }, token);
            return false;
        }

        string? channel = CatalogData.Clean(msg.Channel) ?? state.Channel;
        string? domain = msg.Domain is not null ? CatalogData.Clean(msg.Domain) : state.Domain;
        string? context = msg.Context ?? state.Context;
        if (ChatEndpoints.ValidateCustomization(context, channel, domain, msg.AddOns, msg.CatalogKinds, siteKey) is { } err)
        {
            await SendJsonAsync(socket, sendLock, new { type = "error", error = err }, token);
            return true;
        }

        state.Update(msg, siteKey);
        await SendJsonAsync(socket, sendLock, new { type = "configured" }, token);
        return true;
    }

    private static async Task RunVoiceTurnAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        ChatReplyService replies,
        ISpeechToTextClient? stt,
        ITextToSpeechClient? tts,
        ILogger logger,
        SessionSnapshot config,
        byte[] audioBytes,
        ChatTurn[]? messages,
        string? sttPrompt,
        string traceId,
        CancellationToken token)
    {
        try
        {
            if (stt is null)
            {
                await SendJsonAsync(socket, sendLock, new
                {
                    type = "error",
                    error = "Chưa bật dịch vụ chuyển giọng nói thành văn bản (STT) trên backend."
                }, token);
                return;
            }
            if (audioBytes.Length == 0)
            {
                await SendJsonAsync(socket, sendLock, new { type = "done", skipped = true }, token);
                return;
            }

            (Stream stream, string fileName, string contentType) = PrepareAudioForStt(audioBytes, config.AudioFormat, config.SampleRate);
            await using (stream)
            {
                var sttResult = await stt.TranscribeAsync(
                    new SpeechTranscriptionRequest(stream, fileName, contentType, config.Language, sttPrompt),
                    token);
                await SendJsonAsync(socket, sendLock, new
                {
                    type = "stt",
                    text = sttResult.Text,
                    model = sttResult.Model,
                    language = sttResult.Language
                }, token);
                if (string.IsNullOrWhiteSpace(sttResult.Text))
                {
                    await SendJsonAsync(socket, sendLock, new { type = "done", skipped = true }, token);
                    return;
                }
                await ExecuteChatAndTtsAsync(
                    socket, sendLock, replies, tts, logger,
                    config, sttResult.Text, messages, traceId, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Robot WebSocket voice turn failed.");
            await TrySendErrorAsync(socket, sendLock, "Không xử lý được lượt thoại. Hãy thử lại.");
        }
    }

    private static async Task RunChatTurnAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        ChatReplyService replies,
        ITextToSpeechClient? tts,
        ILogger logger,
        SessionSnapshot config,
        string? userText,
        ChatTurn[]? messages,
        string traceId,
        CancellationToken token)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(userText) && (messages is null || messages.Length == 0))
            {
                await SendJsonAsync(socket, sendLock, new { type = "error", error = "Tin nhắn không được để trống." }, token);
                return;
            }
            await ExecuteChatAndTtsAsync(
                socket, sendLock, replies, tts, logger,
                config, userText, messages, traceId, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Robot WebSocket chat turn failed.");
            await TrySendErrorAsync(socket, sendLock, "Không xử lý được yêu cầu chat. Hãy thử lại.");
        }
    }

    private static async Task ExecuteChatAndTtsAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        ChatReplyService replies,
        ITextToSpeechClient? tts,
        ILogger logger,
        SessionSnapshot config,
        string? userText,
        ChatTurn[]? clientMessages,
        string traceId,
        CancellationToken token)
    {
        ChatTurn[] turns = BuildTurns(clientMessages, userText);
        if (turns.Length == 0 || turns.Length % 2 == 0)
        {
            await SendJsonAsync(socket, sendLock, new { type = "error", error = "Lịch sử tin nhắn không hợp lệ." }, token);
            return;
        }

        var request = new ChatRequest(
            Context: config.Context,
            Messages: turns,
            Summary: config.Summary,
            ImageData: null,
            ImageReference: null,
            Channel: config.Channel,
            Domain: config.Domain,
            AddOns: config.AddOns,
            UseCatalog: config.UseCatalog,
            VisionEnabled: config.VisionEnabled,
            CatalogKinds: config.CatalogKinds,
            UseWebSearch: config.UseWebSearch,
            UseRobot: config.UseRobot,
            SiteKey: config.SiteKey,
            UseMusic: true,
            ThinkingEnabled: false,
            ReasoningEffort: "none");
        bool streamTts = config.TtsEnabled && tts is not null;
        Channel<string>? ttsChannel = streamTts
            ? Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true })
            : null;
        Task? ttsTask = streamTts
            ? StreamTtsChunksAsync(socket, sendLock, tts!, ttsChannel!.Reader, config.TtsModel, config.Language, logger, token)
            : null;
        var replyBuffer = new StringBuilder();
        int spokenOffset = 0;
        try
        {
            ChatCompletion reply = await replies.ReplyAsync(
                request,
                turns,
                async delta =>
                {
                    await SendJsonAsync(socket, sendLock, new { type = "delta", delta }, token);
                    if (ttsChannel is not null)
                    {
                        replyBuffer.Append(delta);
                        var ready = ExtractSpeechChunks(
                            replyBuffer.ToString(), spokenOffset, flush: false, earlyFirstChunk: spokenOffset == 0);
                        spokenOffset = ready.NextOffset;
                        foreach (string chunk in ready.Chunks)
                            await ttsChannel.Writer.WriteAsync(chunk, token);
                    }
                },
                status => SendJsonAsync(socket, sendLock, new { type = "status", status }, token),
                traceId,
                token);
            if (ttsChannel is not null)
            {
                var remaining = ExtractSpeechChunks(replyBuffer.ToString(), spokenOffset, flush: true, earlyFirstChunk: false);
                foreach (string chunk in remaining.Chunks)
                    await ttsChannel.Writer.WriteAsync(chunk, token);
                ttsChannel.Writer.TryComplete();
                if (ttsTask is not null)
                    await ttsTask;
            }
            await SendJsonAsync(socket, sendLock, new
            {
                type = "done",
                summary = reply.Summary,
                summarizedMessages = reply.Covered,
                images = reply.Images,
                products = reply.Products,
                sources = reply.Sources,
                actions = reply.Actions ?? [],
                elapsedMs = reply.ElapsedMs
            }, token);
        }
        catch
        {
            ttsChannel?.Writer.TryComplete();
            if (ttsTask is not null)
            {
                try { await ttsTask; } catch { }
            }
            throw;
        }
    }

    private static async Task StreamTtsChunksAsync(
        WebSocket socket,
        SemaphoreSlim sendLock,
        ITextToSpeechClient tts,
        ChannelReader<string> reader,
        string? model,
        string? language,
        ILogger logger,
        CancellationToken token)
    {
        byte[] buffer = new byte[TtsStreamChunkBytes];
        await foreach (string textChunk in reader.ReadAllAsync(token))
        {
            string clean = StripMarkdownForSpeech(textChunk);
            if (string.IsNullOrWhiteSpace(clean))
                continue;
            try
            {
                await using var result = await tts.SynthesizeStreamAsync(
                    new SpeechSynthesisRequest(clean, model, language),
                    token);
                await SendJsonAsync(socket, sendLock, new
                {
                    type = "tts_start",
                    contentType = result.ContentType,
                    model = result.Model
                }, token);
                while (true)
                {
                    int read = await result.AudioStream.ReadAsync(buffer, token);
                    if (read <= 0) break;
                    await SendBinaryAsync(socket, sendLock, buffer.AsMemory(0, read), token);
                }
                await SendJsonAsync(socket, sendLock, new { type = "tts_end" }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Robot WebSocket TTS chunk synthesis failed.");
            }
        }
    }

    private static ChatTurn[] BuildTurns(ChatTurn[]? clientMessages, string? userText)
    {
        if (clientMessages is { Length: > 0 })
        {
            if (string.IsNullOrWhiteSpace(userText))
                return clientMessages;
            return [.. clientMessages, new ChatTurn("user", userText)];
        }
        return string.IsNullOrWhiteSpace(userText) ? [] : [new ChatTurn("user", userText)];
    }

    private static (Stream Stream, string FileName, string ContentType) PrepareAudioForStt(
        byte[] audioBytes, string audioFormat, int sampleRate)
    {
        string fmt = (audioFormat ?? "pcm16").Trim().ToLowerInvariant();
        if (fmt is "pcm" or "pcm16" or "raw")
        {
            byte[] wav = WrapPcm16AsWav(audioBytes, sampleRate is >= 8000 and <= 48000 ? sampleRate : 16000);
            return (new MemoryStream(wav), "voice.wav", "audio/wav");
        }
        if (fmt == "wav")
            return (new MemoryStream(audioBytes), "voice.wav", "audio/wav");
        if (fmt is "opus" or "ogg")
            return (new MemoryStream(audioBytes), "voice.ogg", "audio/ogg");
        return (new MemoryStream(audioBytes), "voice.webm", "audio/webm");
    }

    internal static byte[] WrapPcm16AsWav(byte[] pcmBytes, int sampleRate = 16000, short channels = 1, short bitsPerSample = 16)
    {
        byte[] wav = new byte[44 + pcmBytes.Length];
        Encoding.ASCII.GetBytes("RIFF", wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + pcmBytes.Length);
        Encoding.ASCII.GetBytes("WAVEfmt ", wav.AsSpan(8, 8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * (bitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * (bitsPerSample / 8)));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), bitsPerSample);
        Encoding.ASCII.GetBytes("data", wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), pcmBytes.Length);
        Buffer.BlockCopy(pcmBytes, 0, wav, 44, pcmBytes.Length);
        return wav;
    }

    private static (List<string> Chunks, int NextOffset) ExtractSpeechChunks(
        string fullText, int startOffset, bool flush, bool earlyFirstChunk, int minEarlyChars = 36)
    {
        var chunks = new List<string>();
        int cursor = startOffset;
        while (cursor < fullText.Length)
        {
            ReadOnlySpan<char> remaining = fullText.AsSpan(cursor);
            if (remaining.IsWhiteSpace())
            {
                cursor = fullText.Length;
                break;
            }

            int cut = -1;
            int newlinePos = remaining.IndexOf('\n');
            if (newlinePos >= 8)
            {
                int end = newlinePos + 1;
                while (end < remaining.Length && (remaining[end] == '\n' || remaining[end] == ' '))
                    end++;
                cut = end;
            }
            else
            {
                for (int i = 8; i < remaining.Length; i++)
                {
                    char ch = remaining[i];
                    if (ch is not ('.' or '!' or '?')) continue;
                    char next = i + 1 < remaining.Length ? remaining[i + 1] : '\0';
                    if (ch == '.' && next != '\0' && char.IsDigit(next) && char.IsDigit(remaining[i - 1])) continue;
                    if (next != '\0' && !char.IsWhiteSpace(next)) continue;
                    if (next == '\0' && !flush) continue;
                    int end = i + 1;
                    while (end < remaining.Length && remaining[end] is '.' or '!' or '?') end++;
                    string candidate = remaining[..end].ToString().TrimEnd();
                    if (ch == '.' && AbbrevRegex().IsMatch(candidate)) continue;
                    while (end < remaining.Length && char.IsWhiteSpace(remaining[end])) end++;
                    cut = end;
                    break;
                }
            }

            if (cut == -1 && earlyFirstChunk && cursor == 0 && !flush && remaining.Length >= minEarlyChars)
            {
                for (int i = Math.Max(8, minEarlyChars - 1); i < remaining.Length; i++)
                {
                    char ch = remaining[i];
                    if (ch is not (',' or ';' or ':' or '—' or '–')) continue;
                    char next = i + 1 < remaining.Length ? remaining[i + 1] : '\0';
                    if (ch == ',' && next != '\0' && char.IsDigit(next) && char.IsDigit(remaining[i - 1])) continue;
                    if (next == '\0' || !char.IsWhiteSpace(next)) continue;
                    int end = i + 1;
                    while (end < remaining.Length && char.IsWhiteSpace(remaining[end])) end++;
                    cut = end;
                    break;
                }
            }
            if (cut == -1 && flush)
                cut = remaining.Length;
            if (cut == -1)
                break;
            string slice = remaining[..cut].ToString().Trim();
            cursor += cut;
            if (!string.IsNullOrEmpty(slice))
                chunks.Add(slice);
        }
        return (chunks, cursor);
    }

    private static string StripMarkdownForSpeech(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = CodeBlockRegex().Replace(text, " ");
        s = InlineCodeRegex().Replace(s, "$1");
        s = MarkdownImageRegex().Replace(s, " ");
        s = MarkdownLinkRegex().Replace(s, "$1");
        s = UrlRegex().Replace(s, " ");
        s = ListPrefixRegex().Replace(s, "$1");
        s = MarkdownPunctRegex().Replace(s, " ");
        return MultiSpaceRegex().Replace(s, " ").Trim();
    }

    private static async Task SendJsonAsync(WebSocket socket, SemaphoreSlim sendLock, object payload, CancellationToken token)
    {
        if (socket.State != WebSocketState.Open) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonSerializerOptions.Web);
        await sendLock.WaitAsync(token);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task SendBinaryAsync(WebSocket socket, SemaphoreSlim sendLock, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (socket.State != WebSocketState.Open) return;
        await sendLock.WaitAsync(token);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task TrySendErrorAsync(WebSocket socket, SemaphoreSlim sendLock, string message)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
                await SendJsonAsync(socket, sendLock, new { type = "error", error = message }, CancellationToken.None);
        }
        catch { }
    }

    [GeneratedRegex(@"(?:^|\s)(?:Mr|Mrs|Ms|Dr|Prof|Sr|Jr|St|vs|etc|e.g|i.e|Tp|TP|U.S|No|\d{1,2})\.$")]
    private static partial Regex AbbrevRegex();

    [GeneratedRegex(@"```[\s\S]*?```")]
    private static partial Regex CodeBlockRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]+\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(^|\n)\s*(?:[-+*•]+|\d+[.)])\s+")]
    private static partial Regex ListPrefixRegex();

    [GeneratedRegex(@"[*_~>#|]")]
    private static partial Regex MarkdownPunctRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    private sealed class SessionState
    {
        public string Channel { get; private set; } = "robot";
        public string? Domain { get; private set; }
        public string? SiteKey { get; private set; }
        public string? Context { get; private set; }
        public string? Summary { get; private set; }
        public string? Language { get; private set; } = "auto";
        public string? TtsModel { get; private set; }
        public bool TtsEnabled { get; private set; } = true;
        public bool UseCatalog { get; private set; }
        public bool UseRobot { get; private set; } = true;
        public bool UseWebSearch { get; private set; }
        public bool VisionEnabled { get; private set; } = true;
        public string[]? CatalogKinds { get; private set; }
        public IReadOnlyList<PromptSection>? AddOns { get; private set; }
        public string AudioFormat { get; private set; } = "pcm16";
        public int SampleRate { get; private set; } = 16000;

        public void Update(WsClientMessage msg, string? normalizedSiteKey)
        {
            if (CatalogData.Clean(msg.Channel) is { } ch) Channel = ch;
            if (msg.Domain is not null) Domain = CatalogData.Clean(msg.Domain);
            if (msg.SiteKey is not null) SiteKey = normalizedSiteKey;
            if (msg.Context is not null) Context = msg.Context;
            if (msg.Summary is not null) Summary = msg.Summary;
            if (CatalogData.Clean(msg.Language) is { } lang) Language = lang;
            if (msg.TtsModel is not null) TtsModel = CatalogData.Clean(msg.TtsModel);
            if (msg.TtsEnabled is { } te) TtsEnabled = te;
            if (msg.UseCatalog is { } uc) UseCatalog = uc;
            if (msg.UseRobot is { } ur) UseRobot = ur;
            if (msg.UseWebSearch is { } uws) UseWebSearch = uws;
            if (msg.VisionEnabled is { } ve) VisionEnabled = ve;
            if (msg.CatalogKinds is not null) CatalogKinds = msg.CatalogKinds;
            if (msg.AddOns is not null) AddOns = msg.AddOns;
            if (CatalogData.Clean(msg.AudioFormat) is { } af) AudioFormat = af;
            if (msg.SampleRate is >= 8000 and <= 48000) SampleRate = msg.SampleRate.Value;
        }

        public SessionSnapshot Snapshot() => new(
            Channel, Domain, SiteKey, Context, Summary, Language, TtsModel,
            TtsEnabled, UseCatalog, UseRobot, UseWebSearch, VisionEnabled,
            CatalogKinds, AddOns, AudioFormat, SampleRate);
    }

    private sealed record SessionSnapshot(
        string Channel,
        string? Domain,
        string? SiteKey,
        string? Context,
        string? Summary,
        string? Language,
        string? TtsModel,
        bool TtsEnabled,
        bool UseCatalog,
        bool UseRobot,
        bool UseWebSearch,
        bool VisionEnabled,
        string[]? CatalogKinds,
        IReadOnlyList<PromptSection>? AddOns,
        string AudioFormat,
        int SampleRate);

    private sealed record WsClientMessage(
        string? Type,
        string? Text = null,
        ChatTurn[]? Messages = null,
        string? Prompt = null,
        string? Channel = null,
        string? Domain = null,
        string? SiteKey = null,
        string? Context = null,
        string? Summary = null,
        string? Language = null,
        string? TtsModel = null,
        bool? TtsEnabled = null,
        bool? UseCatalog = null,
        bool? UseRobot = null,
        bool? UseWebSearch = null,
        bool? VisionEnabled = null,
        string[]? CatalogKinds = null,
        IReadOnlyList<PromptSection>? AddOns = null,
        string? AudioFormat = null,
        int? SampleRate = null);
}

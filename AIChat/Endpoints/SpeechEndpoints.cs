using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIChat;

internal static class SpeechEndpoints
{
    public static void Map(WebApplication app, SecurityOptions security)
    {
        var sttEndpoint = app.MapPost("/api/chat/stt", TranscribeAsync)
            .WithMetadata(new RequestSizeLimitAttribute(26 * 1024 * 1024))
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        var ttsEndpoint = app.MapPost("/api/chat/tts", SynthesizeSpeechAsync)
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        app.MapGet("/api/chat/tts/voices", ListTtsVoicesAsync)
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        app.MapPost("/api/chat/tts/warmup", WarmupVoiceEngineAsync)
            .AddEndpointFilter(EndpointFilters.RequireWidgetOriginAsync);
        app.MapPost("/api/chat/tts/clone", CloneTtsVoiceAsync)
            .WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024))
            .AddEndpointFilter(EndpointFilters.RequireAdminAuthAsync);
        if (security.RateLimitEnabled)
        {
            sttEndpoint.RequireRateLimiting("speech_stt");
            ttsEndpoint.RequireRateLimiting("speech_tts");
        }
    }

    private static async Task<IResult> TranscribeAsync(HttpContext http, ILoggerFactory loggers, CancellationToken token)
    {
        if (http.RequestServices.GetService<ISpeechToTextClient>() is not { } stt)
        {
            return Results.Json(new { error = "Chưa bật dịch vụ chuyển giọng nói thành văn bản (STT) trên backend." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!http.Request.HasFormContentType)
            return Results.BadRequest(new { error = "Yêu cầu STT phải gửi dạng multipart/form-data kèm tệp âm thanh." });

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(token);
        }
        catch (InvalidDataException)
        {
            return Results.BadRequest(new { error = "Tệp âm thanh hoặc dữ liệu tải lên không hợp lệ." });
        }

        var file = form.Files["file"] ?? form.Files.FirstOrDefault();
        if (file is null || !SpeechAudioValidation.IsSupported(file.FileName, file.ContentType, file.Length))
        {
            return Results.BadRequest(new { error = "Chọn tệp âm thanh hợp lệ (MP3, WAV, M4A, WebM, OGG, FLAC) tối đa 25 MB." });
        }

        string? language = CatalogData.Clean(http.Request.Query.TryGetValue("language", out var qLang)
            ? qLang.ToString()
            : form["language"].ToString());
        if (language?.Length > 16)
            return Results.BadRequest(new { error = "Mã ngôn ngữ không hợp lệ." });

        string? prompt = CatalogData.Clean(form["prompt"].ToString());
        if (prompt?.Length > 500)
            return Results.BadRequest(new { error = "Gợi ý nhận diện không được vượt quá 500 ký tự." });

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await stt.TranscribeAsync(
                new SpeechTranscriptionRequest(stream, file.FileName, file.ContentType, language, prompt),
                token);
            return Results.Ok(new
            {
                text = result.Text,
                model = result.Model,
                language = result.Language
            });
        }
        catch (Exception ex) when (!token.IsCancellationRequested
            && ex is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
        {
            var cause = ex.GetBaseException();
            loggers.CreateLogger("AIChat.STT").LogWarning(
                "Speech transcription failed. HTTP={Status} Cause={Cause} Message={Message}",
                (ex as HttpRequestException)?.StatusCode,
                cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name,
                ex.Message);
            return Results.Json(new { error = "Dịch vụ nhận diện giọng nói (STT) chưa trả kết quả. Hãy thử lại." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> SynthesizeSpeechAsync(TtsRequest request, HttpContext http, ILoggerFactory loggers, CancellationToken token)
    {
        if (http.RequestServices.GetService<ITextToSpeechClient>() is not { } tts)
        {
            return Results.Json(new { error = "Chưa bật dịch vụ đọc giọng nói (TTS) trên backend." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        string? input = CatalogData.Clean(request.Input);
        if (string.IsNullOrWhiteSpace(input))
            return Results.BadRequest(new { error = "Nội dung cần đọc không được để trống." });
        if (input.Length > 2000)
            return Results.BadRequest(new { error = "Nội dung cần đọc tối đa 2000 ký tự." });

        try
        {
            var result = await tts.SynthesizeStreamAsync(
                new SpeechSynthesisRequest(input, request.Model, request.Language),
                token);
            http.Response.RegisterForDisposeAsync(result);
            return Results.Stream(result.AudioStream, result.ContentType);
        }
        catch (Exception ex) when (!token.IsCancellationRequested
            && ex is HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            var cause = ex.GetBaseException();
            loggers.CreateLogger("AIChat.TTS").LogWarning(
                "Speech synthesis failed. HTTP={Status} Cause={Cause}",
                (ex as HttpRequestException)?.StatusCode,
                cause is SocketException socket ? socket.SocketErrorCode.ToString() : cause.GetType().Name);
            return Results.Json(new { error = "Dịch vụ đọc giọng nói (TTS) chưa trả kết quả. Hãy thử lại." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    public sealed record TtsRequest(string? Input, string? Model = null, string? Language = null);

    private static List<object>? cachedTtsVoices;
    private static DateTimeOffset cachedTtsVoicesAt;

    private static string? ResolveTtsVoicesUrl() =>
        CatalogData.Clean(AppSettings.Get("Tts:VoicesUrl", "AICHAT_TTS_VOICES_URL"))
        ?? CatalogData.Clean(AppSettings.Get("Tts:ColabVoicesUrl", "AICHAT_TTS_COLAB_VOICES_URL"));
        // Temporarily disabled Modal VieNeu-TTS default endpoint:
        // ?? "https://bonthaitu2022--vieneu-tts-vieneuservice-web.modal.run/v1/audio/voices";

    internal static async Task<List<object>?> RefreshTtsVoicesCacheAsync(HttpClient client, CancellationToken token)
    {
        string? voicesUrl = ResolveTtsVoicesUrl();
        if (string.IsNullOrWhiteSpace(voicesUrl))
            return [];

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            using var res = await client.GetAsync(voicesUrl, linked.Token);
            if (!res.IsSuccessStatusCode)
                return cachedTtsVoices;

            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(linked.Token), cancellationToken: linked.Token);
            if (doc.RootElement.TryGetProperty("voices", out var voicesEl) && voicesEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<object>();
                foreach (var item in voicesEl.EnumerateArray())
                {
                    string? id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    string? desc = item.TryGetProperty("description", out var descEl) ? descEl.GetString() : null;
                    string? model = item.TryGetProperty("model", out var modelEl) ? modelEl.GetString() : null;
                    bool cloned = item.TryGetProperty("cloned", out var clonedEl) && clonedEl.ValueKind == JsonValueKind.True;
                    if (!string.IsNullOrWhiteSpace(model))
                        list.Add(new { id = id ?? model, description = desc ?? id ?? model, model, cloned });
                }
                if (list.Count > 0)
                {
                    cachedTtsVoices = list;
                    cachedTtsVoicesAt = DateTimeOffset.UtcNow;
                }
                return list;
            }
        }
        catch { /* Return cached/empty when external TTS endpoint is asleep or unreachable. */ }
        return cachedTtsVoices;
    }

    private static async Task<IResult> ListTtsVoicesAsync(HttpContext http, CancellationToken token)
    {
        bool refresh = string.Equals(http.Request.Query["refresh"], "true", StringComparison.OrdinalIgnoreCase);
        if (!refresh && cachedTtsVoices is { Count: > 0 } && DateTimeOffset.UtcNow - cachedTtsVoicesAt < TimeSpan.FromHours(6))
            return Results.Ok(new { voices = cachedTtsVoices });

        var client = http.RequestServices.GetRequiredService<HttpClient>();
        var list = await RefreshTtsVoicesCacheAsync(client, token);
        return Results.Ok(new { voices = list ?? cachedTtsVoices ?? [] });
    }

    private static string? ResolveModalBaseUrl()
    {
        string? voicesUrl = ResolveTtsVoicesUrl();
        if (string.IsNullOrWhiteSpace(voicesUrl))
            return null;
        return voicesUrl.EndsWith("/v1/audio/voices", StringComparison.OrdinalIgnoreCase)
            ? voicesUrl[..^"/v1/audio/voices".Length]
            : voicesUrl.TrimEnd('/');
    }

    private static IResult WarmupVoiceEngineAsync(HttpContext http)
    {
        string? baseUrl = ResolveModalBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return Results.Accepted();

        string healthUrl = baseUrl + "/health";
        var client = http.RequestServices.GetRequiredService<HttpClient>();
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                Task healthTask = Task.Run(async () =>
                {
                    try
                    {
                        using var _ = await client.GetAsync(healthUrl, cts.Token);
                    }
                    catch { /* Best-effort health ping. */ }
                }, cts.Token);
                if (cachedTtsVoices is not { Count: > 0 })
                {
                    await Task.WhenAll(healthTask, RefreshTtsVoicesCacheAsync(client, cts.Token));
                }
                else
                {
                    await healthTask;
                }
            }
            catch { /* Best-effort background warmup. */ }
        });
        return Results.Accepted();
    }

    private static async Task<IResult> CloneTtsVoiceAsync(HttpContext http, CancellationToken token)
    {
        if (!http.Request.HasFormContentType)
            return Results.BadRequest(new { error = "Yêu cầu clone giọng phải gửi dạng multipart/form-data." });

        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(token); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "Dữ liệu tải lên không hợp lệ." }); }

        string? name = CatalogData.Clean(form["name"].ToString());
        if (string.IsNullOrWhiteSpace(name))
            return Results.BadRequest(new { error = "Nhập tên giọng đọc muốn tạo." });

        var file = form.Files["file"] ?? form.Files.FirstOrDefault();
        if (file is null || !SpeechAudioValidation.IsSupported(file.FileName, file.ContentType, file.Length))
            return Results.BadRequest(new { error = "Chọn tệp âm thanh hợp lệ (MP3, WAV, M4A, WebM, OGG) tối đa 15 MB." });

        string? refText = CatalogData.Clean(form["refText"].ToString());
        string? baseUrl = ResolveModalBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return Results.Json(new { error = "Tính năng clone giọng (Modal VieNeu-TTS) đang tạm tắt." }, statusCode: StatusCodes.Status503ServiceUnavailable);

        string cloneUrl = baseUrl + "/v1/audio/voices/clone";
        var client = http.RequestServices.GetRequiredService<HttpClient>();

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(TimeSpan.FromSeconds(45));

            using var outbound = new MultipartFormDataContent();
            var nameContent = new StringContent(name);
            nameContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = "\"name\"" };
            outbound.Add(nameContent);

            if (!string.IsNullOrWhiteSpace(refText))
            {
                var refContent = new StringContent(refText);
                refContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = "\"ref_text\"" };
                outbound.Add(refContent);
            }

            await using var stream = file.OpenReadStream();
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms, linked.Token);
            var fileContent = new ByteArrayContent(ms.ToArray());
            string safeFileName = Path.GetFileName(file.FileName).Replace("\"", "", StringComparison.Ordinal);
            fileContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data")
            {
                Name = "\"file\"",
                FileName = $"\"{safeFileName}\""
            };
            outbound.Add(fileContent);

            using var res = await client.PostAsync(cloneUrl, outbound, linked.Token);
            string body = await res.Content.ReadAsStringAsync(linked.Token);
            if (!res.IsSuccessStatusCode)
                return Results.Json(new { error = $"Không clone được giọng (HTTP {(int)res.StatusCode})." }, statusCode: StatusCodes.Status502BadGateway);

            cachedTtsVoices = null;
            return Results.Content(body, "application/json");
        }
        catch
        {
            return Results.Json(new { error = "Không kết nối được dịch vụ clone giọng trên Modal." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
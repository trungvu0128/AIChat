using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed class RobotPlugin(ILogger logger, Func<string, Task>? onStatus = null, IYouTubeSearchClient? youtube = null, bool mediaOnly = false) : IChatPlugin
{
    public const int ContextReserve = 1_024;
    private static readonly HashSet<string> SupportedExpressions = new(StringComparer.OrdinalIgnoreCase)
    {
        "neutral", "happy", "thinking", "curious", "listening", "sleepy", "excited"
    };

    private readonly List<RobotAction> actions = [];

    string IChatPlugin.Name => "robot";
    int IChatPlugin.ContextReserve => ContextReserve;
    public IReadOnlyList<RobotAction> Actions => actions;

    public IList<AITool> Tools() => mediaOnly
        ? [
            AIFunctionFactory.Create(PlayMusicAsync, "Robot-PlayMusic"),
            AIFunctionFactory.Create(PauseMusicAsync, "Robot-PauseMusic"),
            AIFunctionFactory.Create(ResumeMusicAsync, "Robot-ResumeMusic"),
            AIFunctionFactory.Create(NextTrackAsync, "Robot-NextTrack"),
            AIFunctionFactory.Create(PrevTrackAsync, "Robot-PrevTrack"),
            AIFunctionFactory.Create(StopMediaAsync, "Robot-StopMedia"),
            AIFunctionFactory.Create(SetReminder, "Robot-SetReminder")
        ]
        : [
            AIFunctionFactory.Create(PlayMusicAsync, "Robot-PlayMusic"),
            AIFunctionFactory.Create(PauseMusicAsync, "Robot-PauseMusic"),
            AIFunctionFactory.Create(ResumeMusicAsync, "Robot-ResumeMusic"),
            AIFunctionFactory.Create(NextTrackAsync, "Robot-NextTrack"),
            AIFunctionFactory.Create(PrevTrackAsync, "Robot-PrevTrack"),
            AIFunctionFactory.Create(StopMediaAsync, "Robot-StopMedia"),
            AIFunctionFactory.Create(SetExpression, "Robot-SetExpression"),
            AIFunctionFactory.Create(SetReminder, "Robot-SetReminder")
        ];

    [Description("Find and play a song, playlist, or background music on YouTube through the robot speaker. Pass the requested track title, artist, or mood.")]
    public async Task<JsonElement> PlayMusicAsync(
        string query,
        string? artist = null,
        string? mood = null,
        CancellationToken cancellationToken = default)
    {
        string cleanQuery = CatalogData.Clean(query) ?? "";
        if (cleanQuery.Length is 0 or > 160)
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "invalid_request",
                message = "Music query must be between 1 and 160 characters."
            }, JsonSerializerOptions.Web);
        }

        string? cleanArtist = CatalogData.Clean(artist);
        string? cleanMood = CatalogData.Clean(mood);
        string searchQuery = string.IsNullOrWhiteSpace(cleanArtist)
            ? cleanQuery
            : $"{cleanQuery} {cleanArtist}";

        if (onStatus is not null)
            await onStatus($"Đang tìm trên YouTube “{cleanQuery}”…");

        IReadOnlyList<YouTubeVideoMatch> matches = youtube is not null
            ? await youtube.SearchMatchesAsync(searchQuery, 5, cancellationToken)
            : [];
        YouTubeVideoMatch? video = matches.Count > 0 ? matches[0] : null;

        if (video?.VideoId is { } vid && youtube is not null)
        {
            // Warm up yt-dlp audio URL resolution in background while the LLM/TTS response finishes.
            _ = Task.Run(() => youtube.ResolveAudioStreamAsync(vid, CancellationToken.None), CancellationToken.None);
        }

        string? queueJson = matches.Count > 1
            ? JsonSerializer.Serialize(matches.Select(m => new
            {
                videoId = m.VideoId,
                title = m.Title,
                youtubeUrl = m.WatchUrl
            }), JsonSerializerOptions.Web)
            : null;

        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["query"] = cleanQuery,
            ["artist"] = cleanArtist,
            ["mood"] = cleanMood,
            ["videoId"] = video?.VideoId,
            ["title"] = video?.Title ?? cleanQuery,
            ["youtubeUrl"] = video?.WatchUrl ?? $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(searchQuery)}",
            ["embedUrl"] = video?.EmbedUrl,
            ["queue"] = queueJson
        };
        actions.Add(new RobotAction("play_music", parameters));
        logger.LogInformation("Robot action queued: play_music Query={Query} VideoId={VideoId}", cleanQuery, video?.VideoId ?? "none");

        return JsonSerializer.SerializeToElement(new
        {
            status = "queued",
            action = "play_music",
            query = cleanQuery,
            artist = cleanArtist,
            mood = cleanMood,
            videoId = video?.VideoId,
            title = video?.Title ?? cleanQuery,
            youtubeUrl = parameters["youtubeUrl"]
        }, JsonSerializerOptions.Web);
    }

    [Description("Pause currently playing music.")]
    public async Task<JsonElement> PauseMusicAsync()
    {
        if (onStatus is not null)
            await onStatus("Đang tạm dừng nhạc…");

        actions.Add(new RobotAction("pause_music", new Dictionary<string, string?>(StringComparer.Ordinal)));
        return JsonSerializer.SerializeToElement(new { status = "queued", action = "pause_music" }, JsonSerializerOptions.Web);
    }

    [Description("Resume paused music playback.")]
    public async Task<JsonElement> ResumeMusicAsync()
    {
        if (onStatus is not null)
            await onStatus("Đang phát tiếp nhạc…");

        actions.Add(new RobotAction("resume_music", new Dictionary<string, string?>(StringComparer.Ordinal)));
        return JsonSerializer.SerializeToElement(new { status = "queued", action = "resume_music" }, JsonSerializerOptions.Web);
    }

    [Description("Skip to the next song in the current music queue.")]
    public async Task<JsonElement> NextTrackAsync()
    {
        if (onStatus is not null)
            await onStatus("Đang chuyển sang bài tiếp theo…");

        actions.Add(new RobotAction("next_track", new Dictionary<string, string?>(StringComparer.Ordinal)));
        return JsonSerializer.SerializeToElement(new { status = "queued", action = "next_track" }, JsonSerializerOptions.Web);
    }

    [Description("Go back to the previous song in the current music queue.")]
    public async Task<JsonElement> PrevTrackAsync()
    {
        if (onStatus is not null)
            await onStatus("Đang quay lại bài trước…");

        actions.Add(new RobotAction("prev_track", new Dictionary<string, string?>(StringComparer.Ordinal)));
        return JsonSerializer.SerializeToElement(new { status = "queued", action = "prev_track" }, JsonSerializerOptions.Web);
    }

    [Description("Stop or pause currently playing music or media on the robot.")]
    public async Task<JsonElement> StopMediaAsync()
    {
        if (onStatus is not null)
            await onStatus("Đang dừng phát nhạc…");

        actions.Add(new RobotAction("stop_media", new Dictionary<string, string?>(StringComparer.Ordinal)));
        return JsonSerializer.SerializeToElement(new { status = "queued", action = "stop_media" }, JsonSerializerOptions.Web);
    }

    [Description("Update the robot screen expression. Allowed values: neutral, happy, thinking, curious, listening, sleepy, excited.")]
    public JsonElement SetExpression(string expression)
    {
        string normalized = (CatalogData.Clean(expression) ?? "").ToLowerInvariant();
        if (!SupportedExpressions.Contains(normalized))
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "invalid_expression",
                allowed = SupportedExpressions.OrderBy(x => x, StringComparer.Ordinal).ToArray()
            }, JsonSerializerOptions.Web);
        }

        actions.Add(new RobotAction("set_expression", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["expression"] = normalized
        }));
        return JsonSerializer.SerializeToElement(new { status = "queued", action = "set_expression", expression = normalized }, JsonSerializerOptions.Web);
    }

    [Description("Schedule a spoken reminder or timer on the robot after afterMinutes (1 to 1440) and/or afterSeconds (5 to 86400).")]
    public JsonElement SetReminder(string label, int afterMinutes = 0, int afterSeconds = 0)
    {
        string cleanLabel = CatalogData.Clean(label) ?? "";
        if (afterMinutes < 0 || afterSeconds < 0)
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "invalid_reminder",
                message = "Provide a brief label and positive duration (at least 5 seconds, at most 24 hours)."
            }, JsonSerializerOptions.Web);
        }

        long computedSeconds = (long)afterMinutes * 60L + afterSeconds;
        if (cleanLabel.Length is 0 or > 160 || computedSeconds is < 5 or > 86_400)
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "invalid_reminder",
                message = "Provide a brief label and duration between 5 seconds and 1440 minutes (24 hours)."
            }, JsonSerializerOptions.Web);
        }

        int totalSeconds = (int)computedSeconds;
        actions.Add(new RobotAction("set_reminder", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["label"] = cleanLabel,
            ["afterMinutes"] = afterMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["afterSeconds"] = totalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }));
        return JsonSerializer.SerializeToElement(new
        {
            status = "queued",
            action = "set_reminder",
            label = cleanLabel,
            afterMinutes,
            afterSeconds = totalSeconds
        }, JsonSerializerOptions.Web);
    }
}

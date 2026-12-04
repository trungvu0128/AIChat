using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed class RobotPlugin(ILogger logger, Func<string, Task>? onStatus = null) : IChatPlugin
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

    public IList<AITool> Tools() =>
    [
        AIFunctionFactory.Create(PlayMusicAsync, "Robot-PlayMusic"),
        AIFunctionFactory.Create(StopMediaAsync, "Robot-StopMedia"),
        AIFunctionFactory.Create(SetExpression, "Robot-SetExpression"),
        AIFunctionFactory.Create(SetReminder, "Robot-SetReminder")
    ];

    [Description("Play a song, playlist, or background music on the robot speaker. Pass the requested track title, artist, or mood.")]
    public async Task<JsonElement> PlayMusicAsync(
        string query,
        string? artist = null,
        string? mood = null)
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
        if (onStatus is not null)
            await onStatus($"Đang chuẩn bị phát “{cleanQuery}”…");

        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["query"] = cleanQuery,
            ["artist"] = cleanArtist,
            ["mood"] = cleanMood
        };
        actions.Add(new RobotAction("play_music", parameters));
        logger.LogInformation("Robot action queued: play_music Query={Query}", cleanQuery);

        return JsonSerializer.SerializeToElement(new
        {
            status = "queued",
            action = "play_music",
            query = cleanQuery,
            artist = cleanArtist,
            mood = cleanMood
        }, JsonSerializerOptions.Web);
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

    [Description("Schedule a short spoken reminder on the robot after a number of minutes (1 to 1440).")]
    public JsonElement SetReminder(string label, int afterMinutes)
    {
        string cleanLabel = CatalogData.Clean(label) ?? "";
        if (cleanLabel.Length is 0 or > 160 || afterMinutes is < 1 or > 1440)
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "invalid_reminder",
                message = "Provide a brief label and afterMinutes between 1 and 1440."
            }, JsonSerializerOptions.Web);
        }

        actions.Add(new RobotAction("set_reminder", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["label"] = cleanLabel,
            ["afterMinutes"] = afterMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }));
        return JsonSerializer.SerializeToElement(new
        {
            status = "queued",
            action = "set_reminder",
            label = cleanLabel,
            afterMinutes
        }, JsonSerializerOptions.Web);
    }
}

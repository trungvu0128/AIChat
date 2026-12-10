namespace AIChat;

public enum RobotFastAction
{
    StopMedia,
    PauseMusic,
    ResumeMusic,
    NextTrack
}

public sealed record RobotFastCommand(RobotFastAction Action, string ReplyMessage);

/// <summary>
/// System 1 fast-path matcher for unambiguous, short voice/text media commands
/// so Robot mode responds instantly (~0 ms) without waiting for an LLM round-trip.
/// </summary>
public static class RobotCommandFastPath
{
    private const int MaxCommandWords = 8;

    private static readonly string[] CompoundConnectors =
    [
        " va ", " roi ", " sau do ", " xong ", " nhung ", " neu ", " thi ", " hoac ",
        " and ", " then ", " but ", " if ", " or "
    ];

    private static readonly string[] LeadingFillers =
    [
        "hey robot ", "ok robot ", "robot oi ", "robot ", "bot oi ", "bot ", "em oi ", "em ",
        "hay ", "vui long ", "lam on ", "please ", "xin "
    ];

    private static readonly string[] TrailingFillers =
    [
        " giup minh", " giup toi", " giup em", " giup anh", " giup chi", " giup voi", " giup",
        " cho minh", " cho toi", " cho anh", " cho chi", " dum minh", " dum", " ho minh", " ho",
        " nhe", " nha", " di", " voi", " ngay", " luon", " please", " now"
    ];

    private static readonly Dictionary<string, RobotFastCommand> ExactCommands = new(StringComparer.Ordinal)
    {
        ["dung nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["tat nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["ngung nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["ngung phat nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["dung phat nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["tat am nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["stop music"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["stop playing"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["stop media"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),

        ["tam dung"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["tam dung nhac"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["tam ngung nhac"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["dung tam nhac"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["pause"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["pause music"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),

        ["phat tiep"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["phat tiep nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["tiep tuc nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["tiep tuc phat nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["mo tiep nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["choi tiep"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["choi tiep nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["resume"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["resume music"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),

        ["qua bai"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["chuyen bai"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["doi bai"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["bai tiep theo"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["bai ke tiep"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["chuyen sang bai tiep theo"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["next"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["next song"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["next track"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["skip"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["skip song"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé.")
    };

    public static bool TryMatch(string? rawText, out RobotFastCommand command)
    {
        command = null!;
        if (string.IsNullOrWhiteSpace(rawText)) return false;

        // Step 1: Chuẩn hóa bỏ dấu và ký tự thừa
        string folded = CatalogText.Fold(rawText);
        if (folded.Length == 0) return false;

        // Step 2: Bỏ qua nếu là câu ghép nhiều ý hoặc quá dài (nhường cho LLM xử lý)
        if (IsCompoundOrTooLong(folded)) return false;

        // Step 3: Gỡ các từ đệm lịch sự đầu/cuối câu ("robot ơi", "giúp mình", "nhé"...)
        string core = StripPoliteFillers(folded);

        // Step 4: Đối chiếu chính xác với bảng lệnh media tức thì
        return ExactCommands.TryGetValue(core, out command!);
    }

    private static bool IsCompoundOrTooLong(string folded)
    {
        int wordCount = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount > MaxCommandWords) return true;

        string padded = $" {folded} ";
        foreach (string connector in CompoundConnectors)
        {
            if (padded.Contains(connector, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string StripPoliteFillers(string folded)
    {
        string current = folded;
        bool changed;
        do
        {
            changed = false;
            foreach (string prefix in LeadingFillers)
            {
                if (current.StartsWith(prefix, StringComparison.Ordinal))
                {
                    current = current[prefix.Length..].Trim();
                    changed = true;
                }
            }
            foreach (string suffix in TrailingFillers)
            {
                if (current.EndsWith(suffix, StringComparison.Ordinal))
                {
                    current = current[..^suffix.Length].Trim();
                    changed = true;
                }
            }
        } while (changed && current.Length > 0);

        return current;
    }
}

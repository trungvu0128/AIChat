namespace AIChat;

public enum RobotFastAction
{
    StopMedia,
    PauseMusic,
    ResumeMusic,
    NextTrack,
    PrevTrack,
    PlayMusic
}

public sealed record RobotFastCommand(
    RobotFastAction Action,
    string ReplyMessage,
    string? Query = null,
    bool IsEnglish = false);

/// <summary>
/// System 1 fast-path matcher for unambiguous, short voice/text media commands
/// so Robot mode responds instantly (~0 ms) without waiting for an LLM round-trip.
/// </summary>
public static class RobotCommandFastPath
{
    private const int MaxExactCommandWords = 8;
    private const int MaxPlayCommandWords = 12;

    private static readonly string[] CompoundConnectors =
    [
        " va ", " roi ", " sau do ", " xong ", " nhung ", " neu ", " thi ", " hoac ",
        " and ", " then ", " but ", " if ", " or "
    ];

    private static readonly string[][] LeadingFillerTokens =
    [
        ["hey", "robot"], ["ok", "robot"], ["robot", "oi"], ["robot"],
        ["bot", "oi"], ["bot"], ["em", "oi"], ["em"],
        ["hay"], ["vui", "long"], ["lam", "on"], ["please"], ["xin"]
    ];

    private static readonly string[][] TrailingFillerTokens =
    [
        ["giup", "minh"], ["giup", "toi"], ["giup", "em"], ["giup", "anh"], ["giup", "chi"], ["giup", "voi"], ["giup"],
        ["cho", "minh"], ["cho", "toi"], ["cho", "em"], ["cho", "anh"], ["cho", "chi"],
        ["dum", "minh"], ["dum"], ["ho", "minh"], ["ho"],
        ["nhe"], ["nha"], ["di"], ["voi"], ["ngay"], ["luon"], ["please"], ["now"]
    ];

    private readonly record struct PlayPrefixRule(string[] Tokens, string? PrependText, string? AppendText, bool IsEnglish);

    private static readonly PlayPrefixRule[] PlayPrefixRules =
    [
        new(["mo", "bai", "hat"], null, null, false),
        new(["phat", "bai", "hat"], null, null, false),
        new(["bat", "bai", "hat"], null, null, false),
        new(["choi", "bai", "hat"], null, null, false),
        new(["nghe", "bai", "hat"], null, null, false),
        new(["mo", "ca", "khuc"], null, null, false),
        new(["phat", "ca", "khuc"], null, null, false),
        new(["bat", "ca", "khuc"], null, null, false),
        new(["mo", "bai"], null, null, false),
        new(["phat", "bai"], null, null, false),
        new(["bat", "bai"], null, null, false),
        new(["choi", "bai"], null, null, false),
        new(["nghe", "bai"], null, null, false),
        new(["mo", "nhac"], "nhạc ", null, false),
        new(["phat", "nhac"], "nhạc ", null, false),
        new(["bat", "nhac"], "nhạc ", null, false),
        new(["choi", "nhac"], "nhạc ", null, false),
        new(["nghe", "nhac"], "nhạc ", null, false),
        new(["play", "song"], null, null, true),
        new(["play", "track"], null, null, true),
        new(["play", "music"], null, " music", true)
    ];

    private static readonly HashSet<string> VagueQueryTokens = new(StringComparer.Ordinal)
    {
        "gi", "nao", "sao", "dau", "duoc", "khong", "chua", "nua", "thu",
        "what", "which", "something", "anything", "some", "any"
    };

    private static readonly Dictionary<string, RobotFastCommand> ExactCommands = new(StringComparer.Ordinal)
    {
        ["dung nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["tat nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["ngung nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["ngung phat nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["dung phat nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["tat am nhac"] = new(RobotFastAction.StopMedia, "Đã dừng phát nhạc rồi nhé."),
        ["stop music"] = new(RobotFastAction.StopMedia, "Stopped the music.", IsEnglish: true),
        ["stop playing"] = new(RobotFastAction.StopMedia, "Stopped the music.", IsEnglish: true),
        ["stop media"] = new(RobotFastAction.StopMedia, "Stopped the music.", IsEnglish: true),

        ["tam dung"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["tam dung nhac"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["tam ngung nhac"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["dung tam nhac"] = new(RobotFastAction.PauseMusic, "Đã tạm dừng nhạc rồi nhé."),
        ["pause"] = new(RobotFastAction.PauseMusic, "Paused the music.", IsEnglish: true),
        ["pause music"] = new(RobotFastAction.PauseMusic, "Paused the music.", IsEnglish: true),

        ["phat tiep"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["phat tiep nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["tiep tuc nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["tiep tuc phat nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["mo tiep nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["choi tiep"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["choi tiep nhac"] = new(RobotFastAction.ResumeMusic, "Đã phát tiếp nhạc rồi nhé."),
        ["resume"] = new(RobotFastAction.ResumeMusic, "Resumed the music.", IsEnglish: true),
        ["resume music"] = new(RobotFastAction.ResumeMusic, "Resumed the music.", IsEnglish: true),

        ["qua bai"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["chuyen bai"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["doi bai"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["bai tiep theo"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["bai ke tiep"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["chuyen sang bai tiep theo"] = new(RobotFastAction.NextTrack, "Đang chuyển sang bài tiếp theo nhé."),
        ["next"] = new(RobotFastAction.NextTrack, "Skipping to the next track.", IsEnglish: true),
        ["next song"] = new(RobotFastAction.NextTrack, "Skipping to the next track.", IsEnglish: true),
        ["next track"] = new(RobotFastAction.NextTrack, "Skipping to the next track.", IsEnglish: true),
        ["skip"] = new(RobotFastAction.NextTrack, "Skipping to the next track.", IsEnglish: true),
        ["skip song"] = new(RobotFastAction.NextTrack, "Skipping to the next track.", IsEnglish: true),

        ["bai truoc"] = new(RobotFastAction.PrevTrack, "Đang quay lại bài trước đó nhé."),
        ["lui bai"] = new(RobotFastAction.PrevTrack, "Đang quay lại bài trước đó nhé."),
        ["quay lai bai truoc"] = new(RobotFastAction.PrevTrack, "Đang quay lại bài trước đó nhé."),
        ["ve bai truoc"] = new(RobotFastAction.PrevTrack, "Đang quay lại bài trước đó nhé."),
        ["previous"] = new(RobotFastAction.PrevTrack, "Going back to the previous track.", IsEnglish: true),
        ["previous song"] = new(RobotFastAction.PrevTrack, "Going back to the previous track.", IsEnglish: true),
        ["previous track"] = new(RobotFastAction.PrevTrack, "Going back to the previous track.", IsEnglish: true),
        ["prev track"] = new(RobotFastAction.PrevTrack, "Going back to the previous track.", IsEnglish: true),
        ["prev song"] = new(RobotFastAction.PrevTrack, "Going back to the previous track.", IsEnglish: true)
    };

    public static bool TryMatch(string? rawText, out RobotFastCommand command)
    {
        command = null!;
        if (string.IsNullOrWhiteSpace(rawText)) return false;

        string trimmed = rawText.Trim();
        string folded = CatalogText.Fold(trimmed);
        if (folded.Length == 0) return false;

        // Bỏ qua câu ghép nhiều ý hoặc quá dài (nhường cho LLM xử lý)
        int totalWords = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (totalWords > MaxPlayCommandWords || HasCompoundConnector(folded))
            return false;

        // Tách token giữ nguyên dấu tiếng Việt song song với dạng đã bỏ dấu
        var tokens = TokenizeWithFolded(trimmed);
        if (tokens.Count == 0) return false;

        StripPoliteFillers(tokens);
        if (tokens.Count == 0) return false;

        string coreFolded = string.Join(' ', tokens.Select(t => t.Folded));
        if (totalWords <= MaxExactCommandWords && ExactCommands.TryGetValue(coreFolded, out command!))
            return true;

        return TryMatchPlayMusic(trimmed, tokens, out command);
    }

    private static bool TryMatchPlayMusic(
        string rawTrimmed,
        List<(string Original, string Folded)> tokens,
        out RobotFastCommand command)
    {
        command = null!;
        if (rawTrimmed.Contains('?') || rawTrimmed.Contains('？'))
            return false;

        // Tránh câu hỏi kiểu "... được không" / "... không" / "... chưa"
        string lastFolded = tokens[^1].Folded;
        if (lastFolded is "khong" or "chua" or "khong?" || (tokens.Count >= 2 && tokens[^2].Folded == "duoc" && lastFolded == "khong"))
            return false;

        foreach (var rule in PlayPrefixRules)
        {
            if (tokens.Count <= rule.Tokens.Length) continue;
            if (!MatchesPrefix(tokens, rule.Tokens)) continue;

            var rest = tokens.GetRange(rule.Tokens.Length, tokens.Count - rule.Tokens.Length);
            // Gỡ từ đệm lịch sự thêm lần nữa nếu còn sau prefix
            StripTrailingFillers(rest);
            if (rest.Count == 0) return false;

            // Nếu phần truy vấn là từ nghi vấn/mơ hồ ("mở nhạc gì", "mở bài nào", "play something") thì nhường LLM
            if (rest.Count == 1 && VagueQueryTokens.Contains(rest[0].Folded))
                return false;
            if (rest.Any(t => t.Folded is "nao" or "gi" or "sao" or "what" or "which"))
                return false;

            string rawQuery = string.Join(' ', rest.Select(t => t.Original)).Trim();
            if (rawQuery.Length < 2 || rawQuery.Length > 140)
                return false;

            string finalQuery = rawQuery;
            if (!string.IsNullOrEmpty(rule.PrependText) && !rest[0].Folded.Equals("nhac", StringComparison.Ordinal))
                finalQuery = rule.PrependText + finalQuery;
            if (!string.IsNullOrEmpty(rule.AppendText) && !rest.Any(t => t.Folded.Equals("music", StringComparison.Ordinal)))
                finalQuery += rule.AppendText;

            command = new RobotFastCommand(
                RobotFastAction.PlayMusic,
                rule.IsEnglish ? $"Playing “{rawQuery}” now." : $"Đang mở “{rawQuery}” cho bạn nhé.",
                Query: finalQuery,
                IsEnglish: rule.IsEnglish);
            return true;
        }

        return false;
    }

    private static bool HasCompoundConnector(string folded)
    {
        string padded = $" {folded} ";
        foreach (string connector in CompoundConnectors)
        {
            if (padded.Contains(connector, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static List<(string Original, string Folded)> TokenizeWithFolded(string text)
    {
        var list = new List<(string Original, string Folded)>();
        foreach (string part in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string cleanOrig = part.Trim(',', '.', '!', ';', ':', '"', '\'', '“', '”', '(', ')');
            string folded = CatalogText.Fold(cleanOrig);
            if (folded.Length == 0) continue;

            // CatalogText.Fold có thể tách dấu gạch ngang thành nhiều từ (vd: "lo-fi" -> "lo fi")
            string[] subFolded = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (subFolded.Length == 1)
            {
                list.Add((cleanOrig, subFolded[0]));
            }
            else
            {
                foreach (string sub in subFolded)
                    list.Add((sub, sub));
            }
        }
        return list;
    }

    private static void StripPoliteFillers(List<(string Original, string Folded)> tokens)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (string[] prefix in LeadingFillerTokens)
            {
                if (tokens.Count > prefix.Length && MatchesPrefix(tokens, prefix))
                {
                    tokens.RemoveRange(0, prefix.Length);
                    changed = true;
                }
            }
            if (StripTrailingFillers(tokens))
                changed = true;
        } while (changed && tokens.Count > 0);
    }

    private static bool StripTrailingFillers(List<(string Original, string Folded)> tokens)
    {
        bool anyChanged = false;
        bool changed;
        do
        {
            changed = false;
            foreach (string[] suffix in TrailingFillerTokens)
            {
                if (tokens.Count > suffix.Length && MatchesSuffix(tokens, suffix))
                {
                    tokens.RemoveRange(tokens.Count - suffix.Length, suffix.Length);
                    changed = true;
                    anyChanged = true;
                }
            }
        } while (changed && tokens.Count > 0);
        return anyChanged;
    }

    private static bool MatchesPrefix(List<(string Original, string Folded)> tokens, string[] prefix)
    {
        for (int i = 0; i < prefix.Length; i++)
        {
            if (!tokens[i].Folded.Equals(prefix[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool MatchesSuffix(List<(string Original, string Folded)> tokens, string[] suffix)
    {
        int offset = tokens.Count - suffix.Length;
        for (int i = 0; i < suffix.Length; i++)
        {
            if (!tokens[offset + i].Folded.Equals(suffix[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace AIChat;

public static partial class AssistantText
{
    public static async IAsyncEnumerable<string> StreamAsync(IChatClient client, List<ChatMessage> messages, ChatOptions options,
        [EnumeratorCancellation] CancellationToken token)
    {
        // Some compatible gateways emit this status or raw DSML tool-call markup as assistant text, even split across chunks.
        const string status = "Tool called successfully with no output.";
        string? prefix = "";
        var filter = new ToolMarkupFilter();

        await foreach (var update in client.GetStreamingResponseAsync(messages, options, token))
        {
            if (update.Role == ChatRole.Tool || string.IsNullOrEmpty(update.Text)) continue;
            string text = update.Text;
            if (prefix is not null)
            {
                prefix += text;
                var start = prefix.TrimStart();
                while (start.StartsWith(status, StringComparison.OrdinalIgnoreCase))
                {
                    prefix = start[status.Length..].TrimStart();
                    start = prefix;
                }
                if (status.StartsWith(start, StringComparison.OrdinalIgnoreCase) && prefix.Length < 256) continue;
                text = prefix;
                prefix = null;
            }

            string clean = filter.Process(text);
            if (clean.Length > 0) yield return clean;
        }

        string tail = (prefix is not null && !string.IsNullOrWhiteSpace(prefix) ? filter.Process(prefix) : "") + filter.Flush();
        if (tail.Length > 0) yield return tail;
    }

    public static string StripLeakedToolMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var filter = new ToolMarkupFilter();
        return filter.Process(text) + filter.Flush();
    }

    [GeneratedRegex(@"^<\s*(?:(?:[|｜]\s*)+DSML\s*(?:[|｜]\s*)+|function_calls\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkupStartRegex();

    [GeneratedRegex(@"^<\/\s*(?:(?:[|｜]\s*)+DSML\s*(?:[|｜]\s*)+calls|function_calls)\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkupEndRegex();

    private sealed class ToolMarkupFilter
    {
        private readonly StringBuilder candidate = new();
        private bool inMarkup;

        public string Process(string chunk)
        {
            var output = new StringBuilder(chunk.Length);
            foreach (char ch in chunk)
            {
                if (inMarkup)
                {
                    if (ch == '<') candidate.Clear();
                    if (candidate.Length > 0 || ch == '<')
                    {
                        candidate.Append(ch);
                        string current = candidate.ToString();
                        if (MarkupEndRegex().IsMatch(current))
                        {
                            inMarkup = false;
                            candidate.Clear();
                        }
                        else if (ch == '>' || candidate.Length >= 64 || !IsPotentialEndTag(current))
                        {
                            candidate.Clear();
                        }
                    }
                    continue;
                }

                if (candidate.Length > 0)
                {
                    if (ch == '<')
                    {
                        output.Append(candidate);
                        candidate.Clear();
                        candidate.Append('<');
                        continue;
                    }

                    candidate.Append(ch);
                    string current = candidate.ToString();
                    if (MarkupStartRegex().IsMatch(current))
                    {
                        inMarkup = true;
                        candidate.Clear();
                    }
                    else if (!IsPotentialStartTag(current))
                    {
                        output.Append(current);
                        candidate.Clear();
                    }
                    continue;
                }

                if (ch == '<')
                {
                    candidate.Append('<');
                }
                else
                {
                    output.Append(ch);
                }
            }
            return output.ToString();
        }

        public string Flush()
        {
            if (inMarkup || candidate.Length == 0)
            {
                candidate.Clear();
                return "";
            }
            string remaining = candidate.ToString();
            candidate.Clear();
            return remaining;
        }

        private static bool IsPotentialStartTag(string value)
        {
            if (value.Length > 48) return false;
            var body = value.AsSpan(1).TrimStart();
            if (body.IsEmpty) return true;
            if (body[0] is '|' or '｜')
            {
                int i = 0;
                while (i < body.Length && body[i] is '|' or '｜' or ' ') i++;
                if (i == body.Length) return true;
                var rest = body[i..];
                const string dsml = "DSML";
                if (rest.Length <= dsml.Length)
                    return dsml.AsSpan(0, rest.Length).Equals(rest, StringComparison.OrdinalIgnoreCase);
                if (!rest[..dsml.Length].Equals(dsml.AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
                var after = rest[dsml.Length..].TrimStart();
                return after.IsEmpty || after[0] is '|' or '｜';
            }
            const string functionCalls = "function_calls";
            return body.Length <= functionCalls.Length
                && functionCalls.AsSpan(0, body.Length).Equals(body, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPotentialEndTag(string value)
        {
            if (value.Length > 64) return false;
            return value.StartsWith("</", StringComparison.Ordinal) || value == "<";
        }
    }
}

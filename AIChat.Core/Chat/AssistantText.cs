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
            bool hasToolContent = update.Role == ChatRole.Tool
                || update.Contents.Any(content => content is FunctionCallContent or FunctionResultContent);

            if (update.Role != ChatRole.Tool && !string.IsNullOrEmpty(update.Text))
            {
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
                    if (status.StartsWith(start, StringComparison.OrdinalIgnoreCase) && prefix.Length < 256)
                    {
                        if (hasToolContent) filter.NotifyToolBoundary();
                        continue;
                    }
                    text = prefix;
                    prefix = null;
                }

                string clean = filter.Process(text);
                if (clean.Length > 0) yield return clean;
            }

            if (hasToolContent)
                filter.NotifyToolBoundary();
        }

        string tail = (prefix is not null && !string.IsNullOrWhiteSpace(prefix) ? filter.Process(prefix) : "") + filter.Flush();
        if (tail.Length > 0) yield return tail;
    }

    public static string StripLeakedToolMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var filter = new ToolMarkupFilter();
        string cleaned = filter.Process(text) + filter.Flush();
        return LeakedInternalTagRegex().Replace(cleaned, "");
    }

    [GeneratedRegex(
        @"<\/?\s*(?:core_rules|pipeline_guard|conversation_memory_data|session_context)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeakedInternalTagRegex();

    [GeneratedRegex(@"^<\s*(?:(?:[|｜]\s*)+DSML\s*(?:[|｜]\s*)+|function_calls\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkupStartRegex();

    [GeneratedRegex(@"^<\/\s*(?:(?:[|｜]\s*)+DSML\s*(?:[|｜]\s*)+calls|function_calls)\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkupEndRegex();

    private sealed class ToolMarkupFilter
    {
        private readonly StringBuilder candidate = new();
        private bool inMarkup;
        private bool hasEmittedText;
        private bool needParagraphBreak;
        private int trailingNewlines;

        public void NotifyToolBoundary()
        {
            if (hasEmittedText) needParagraphBreak = true;
        }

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
                        AppendText(output, candidate.ToString());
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
                        AppendText(output, current);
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
                    AppendChar(output, ch);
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
            var output = new StringBuilder(remaining.Length);
            AppendText(output, remaining);
            return output.ToString();
        }

        private void AppendText(StringBuilder output, string text)
        {
            foreach (char ch in text) AppendChar(output, ch);
        }

        private void AppendChar(StringBuilder output, char ch)
        {
            if (needParagraphBreak)
            {
                if (ch is ' ' or '\t' or '\r') return;
                if (ch == '\n')
                {
                    if (trailingNewlines < 2)
                    {
                        output.Append('\n');
                        trailingNewlines++;
                    }
                    return;
                }
                while (trailingNewlines < 2)
                {
                    output.Append('\n');
                    trailingNewlines++;
                }
                needParagraphBreak = false;
            }

            output.Append(ch);
            if (ch == '\n')
            {
                trailingNewlines = Math.Min(2, trailingNewlines + 1);
            }
            else if (ch is not ('\r' or ' ' or '\t'))
            {
                trailingNewlines = 0;
                hasEmittedText = true;
            }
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

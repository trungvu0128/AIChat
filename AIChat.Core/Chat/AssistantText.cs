using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace AIChat;

public static partial class AssistantText
{
    public static IAsyncEnumerable<string> StreamAsync(IChatClient client, List<ChatMessage> messages, ChatOptions options,
        CancellationToken token) =>
        StreamAsync(client, messages, options, onReasoning: null, token);

    public static async IAsyncEnumerable<string> StreamAsync(
        IChatClient client,
        List<ChatMessage> messages,
        ChatOptions options,
        Func<string, Task>? onReasoning,
        [EnumeratorCancellation] CancellationToken token)
    {
        // Some compatible gateways emit this status or raw DSML/think markup as assistant text, even split across chunks.
        const string status = "Tool called successfully with no output.";
        string? prefix = "";
        bool emitReasoning = onReasoning is not null;
        var filter = new ToolMarkupFilter(emitReasoning);
        var reasoningChunk = emitReasoning ? new StringBuilder() : null;

        await foreach (var update in client.GetStreamingResponseAsync(messages, options, token))
        {
            if (emitReasoning)
            {
                foreach (var content in update.Contents)
                {
                    if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                        await onReasoning!(reasoning.Text);
                }
            }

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

                reasoningChunk?.Clear();
                string clean = filter.Process(text, reasoningChunk);
                if (emitReasoning && reasoningChunk is { Length: > 0 })
                    await onReasoning!(reasoningChunk.ToString());
                if (clean.Length > 0) yield return clean;
            }

            if (hasToolContent)
                filter.NotifyToolBoundary();
        }

        reasoningChunk?.Clear();
        string tail = (prefix is not null && !string.IsNullOrWhiteSpace(prefix) ? filter.Process(prefix, reasoningChunk) : "")
            + filter.Flush(reasoningChunk);
        if (emitReasoning && reasoningChunk is { Length: > 0 })
            await onReasoning!(reasoningChunk.ToString());
        if (tail.Length > 0) yield return tail;
    }

    public static string StripLeakedToolMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var filter = new ToolMarkupFilter(captureThink: false);
        string cleaned = filter.Process(text, null) + filter.Flush(null);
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

    [GeneratedRegex(@"^<\s*think(?:ing)?\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThinkStartRegex();

    [GeneratedRegex(@"^<\/\s*think(?:ing)?\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThinkEndRegex();

    private sealed class ToolMarkupFilter(bool captureThink)
    {
        private enum MarkupMode { None, Tool, Think }

        private readonly StringBuilder candidate = new();
        private MarkupMode mode = MarkupMode.None;
        private bool hasEmittedText;
        private bool trimLeadingNewlines;
        private bool needParagraphBreak;
        private int trailingNewlines;

        public void NotifyToolBoundary()
        {
            if (hasEmittedText) needParagraphBreak = true;
        }

        public string Process(string chunk, StringBuilder? thinkOutput)
        {
            var output = new StringBuilder(chunk.Length);
            foreach (char ch in chunk)
            {
                if (mode == MarkupMode.Tool)
                {
                    if (ch == '<') candidate.Clear();
                    if (candidate.Length > 0 || ch == '<')
                    {
                        candidate.Append(ch);
                        string current = candidate.ToString();
                        if (MarkupEndRegex().IsMatch(current))
                        {
                            mode = MarkupMode.None;
                            candidate.Clear();
                        }
                        else if (ch == '>' || candidate.Length >= 64 || !IsPotentialToolEndTag(current))
                        {
                            candidate.Clear();
                        }
                    }
                    continue;
                }

                if (mode == MarkupMode.Think)
                {
                    if (candidate.Length > 0)
                    {
                        if (ch == '<')
                        {
                            if (captureThink) thinkOutput?.Append(candidate);
                            candidate.Clear();
                            candidate.Append('<');
                            continue;
                        }
                        candidate.Append(ch);
                        string current = candidate.ToString();
                        if (ThinkEndRegex().IsMatch(current))
                        {
                            mode = MarkupMode.None;
                            candidate.Clear();
                            if (!hasEmittedText) trimLeadingNewlines = true;
                        }
                        else if (ch == '>' || candidate.Length >= 24 || !IsPotentialThinkEndTag(current))
                        {
                            if (captureThink) thinkOutput?.Append(current);
                            candidate.Clear();
                        }
                        continue;
                    }

                    if (ch == '<')
                    {
                        candidate.Append('<');
                    }
                    else if (captureThink)
                    {
                        thinkOutput?.Append(ch);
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
                        mode = MarkupMode.Tool;
                        candidate.Clear();
                    }
                    else if (ThinkStartRegex().IsMatch(current))
                    {
                        mode = MarkupMode.Think;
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

        public string Flush(StringBuilder? thinkOutput)
        {
            if (mode == MarkupMode.Tool || candidate.Length == 0)
            {
                candidate.Clear();
                return "";
            }
            string remaining = candidate.ToString();
            candidate.Clear();
            if (mode == MarkupMode.Think)
            {
                if (captureThink) thinkOutput?.Append(remaining);
                return "";
            }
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
            if (trimLeadingNewlines)
            {
                if (ch is '\r' or '\n') return;
                trimLeadingNewlines = false;
            }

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
            if (body.Length <= functionCalls.Length
                && functionCalls.AsSpan(0, body.Length).Equals(body, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            const string thinking = "thinking";
            if (body.Length <= thinking.Length
                && thinking.AsSpan(0, body.Length).Equals(body, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (body.Length > 5 && body[..5].Equals("think".AsSpan(), StringComparison.OrdinalIgnoreCase)
                && body[5] is ' ' or '\t' or '>')
            {
                return !body[..^1].Contains('>');
            }
            if (body.Length > thinking.Length && body[..thinking.Length].Equals(thinking.AsSpan(), StringComparison.OrdinalIgnoreCase)
                && body[thinking.Length] is ' ' or '\t' or '>')
            {
                return !body[..^1].Contains('>');
            }
            return false;
        }

        private static bool IsPotentialToolEndTag(string value)
        {
            if (value.Length > 64) return false;
            return value.StartsWith("</", StringComparison.Ordinal) || value == "<";
        }

        private static bool IsPotentialThinkEndTag(string value)
        {
            if (value.Length > 24) return false;
            if (value == "<") return true;
            if (!value.StartsWith("</", StringComparison.Ordinal)) return false;
            var body = value.AsSpan(2).TrimStart();
            if (body.IsEmpty) return true;
            const string thinking = "thinking";
            if (body.Length <= thinking.Length
                && thinking.AsSpan(0, body.Length).Equals(body, StringComparison.OrdinalIgnoreCase))
                return true;
            if (body.Length > 5 && body[..5].Equals("think".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return body[5..].TrimEnd().IsEmpty || (body[^1] == '>' && body[5..^1].IsWhiteSpace());
            if (body.Length > thinking.Length && body[..thinking.Length].Equals(thinking.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return body[thinking.Length..].TrimEnd().IsEmpty || (body[^1] == '>' && body[thinking.Length..^1].IsWhiteSpace());
            return false;
        }
    }
}

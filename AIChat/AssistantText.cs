using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AIChat;

internal static class AssistantText
{
    public static async IAsyncEnumerable<string> StreamAsync(IChatClient client, List<ChatMessage> messages, ChatOptions options,
        [EnumeratorCancellation] CancellationToken token)
    {
        // Some compatible gateways emit this status as assistant text, even split across chunks.
        const string status = "Tool called successfully with no output.";
        string? prefix = "";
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
            yield return text;
        }
        if (!string.IsNullOrWhiteSpace(prefix)) yield return prefix;
    }
}

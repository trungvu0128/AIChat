using Microsoft.Extensions.AI;
using System.Text;

namespace AIChat;

internal sealed class ConsoleChat(IChatClient chatClient)
{
    public async Task RunAsync()
    {
        List<ChatMessage> chatHistory =
        [
            new(ChatRole.System, HikingPrompt.Instructions)
        ];

        while (true)
        {
            Console.WriteLine("Your prompt:");
            string? userPrompt = Console.ReadLine();
            if (userPrompt is null || string.Equals(userPrompt.Trim(), "/menu", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            chatHistory.Add(new ChatMessage(ChatRole.User, userPrompt));

            Console.WriteLine("AI Response:");
            var response = new StringBuilder();
            await foreach (ChatResponseUpdate update in chatClient.GetStreamingResponseAsync(chatHistory))
            {
                Console.Write(update.Text);
                response.Append(update.Text);
            }

            chatHistory.Add(new ChatMessage(ChatRole.Assistant, response.ToString()));
            Console.WriteLine();
        }
    }
}

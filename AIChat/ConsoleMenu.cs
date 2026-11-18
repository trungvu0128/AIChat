namespace AIChat;

internal static class ConsoleMenu
{
    public static async Task RunAsync()
    {
        while (true)
        {
            Console.WriteLine("1. Chat");
            Console.WriteLine("2. Vector search");
            Console.WriteLine("0. Exit");

            switch (ReadInput("Choose an option"))
            {
                case null:
                case "0":
                    return;
                case "1":
                    using (var chatClient = ChatClientFactory.Create())
                    {
                        Console.WriteLine("Type /menu to return to the main menu.");
                        await new ConsoleChat(chatClient).RunAsync();
                    }
                    break;
                case "2":
                    if (!await RunVectorSearchAsync())
                    {
                        return;
                    }
                    break;
                default:
                    Console.WriteLine("Choose 1, 2, or 0.");
                    break;
            }

            Console.WriteLine();
        }
    }

    private static async Task<bool> RunVectorSearchAsync()
    {
        string? path = ReadInput("Catalog path (Enter for the example catalog)");
        if (path is null)
        {
            return false;
        }

        string? text = ReadInput("Search text (optional)");
        if (text is null)
        {
            return false;
        }

        string? image = ReadInput("Image URL (optional)");
        if (image is null)
        {
            return false;
        }

        string? top = ReadInput("Number of results (Enter for 3)");
        if (top is null)
        {
            return false;
        }

        if (text.Length == 0 && image.Length == 0)
        {
            Console.WriteLine("Enter search text, an image URL, or both.");
            return true;
        }

        string catalog = path.Length == 0 ? Path.Combine(AppContext.BaseDirectory, "catalog.example.json") : path;
        await VectorSearchCommand.RunAsync([catalog, "--text", text, "--image", image, "--top", top.Length == 0 ? "3" : top],
            showUsageOnError: false);
        return true;
    }

    private static string? ReadInput(string prompt)
    {
        Console.Write($"{prompt}: ");
        return Console.ReadLine()?.Trim();
    }
}

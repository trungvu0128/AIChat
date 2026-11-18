using System.Text.Json;

namespace AIChat;

internal static class VectorSearchCommand
{
    private const string Usage =
        "Usage: --vector-search <catalog.json> [--text <query>] [--image <url>] [--top <count>]";

    public static async Task<int> RunAsync(string[] args, bool showUsageOnError = true)
    {
        if (args is ["--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        try
        {
            return await SearchAsync(args);
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            if (showUsageOnError)
            {
                Console.Error.WriteLine(Usage);
            }
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Vector search failed: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> SearchAsync(string[] args)
    {
        if (args.Length < 3 || args.Length % 2 == 0)
        {
            throw new ArgumentException("Provide a catalog path and a text or image query.");
        }

        var options = new Dictionary<string, string>();
        for (int i = 1; i < args.Length; i += 2)
        {
            if (args[i] is not ("--text" or "--image" or "--top") || !options.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException($"Unknown or repeated option: {args[i]}");
            }
        }

        string? queryText = options.GetValueOrDefault("--text");
        string? queryImage = options.GetValueOrDefault("--image");
        if (!CatalogSearch.IsValidInput(queryText, queryImage))
        {
            throw new ArgumentException("Provide query text, an HTTP(S) image URL, or both.");
        }

        int top = 3;
        if (options.TryGetValue("--top", out string? count) && (!int.TryParse(count, out top) || top < 1))
        {
            throw new ArgumentException("--top must be a positive integer.");
        }

        string? apiKey = AppSettings.Get("Catalog:ApiKey", "ARK_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Console.Error.WriteLine("Set the ARK_API_KEY environment variable to run vector search.");
            return 1;
        }

        var results = await CatalogSearch.SearchAsync(args[0], apiKey, new EmbeddingInput(queryText, queryImage), top);
        foreach (var result in results)
        {
            CatalogItem item = result.Record;
            Console.WriteLine($"{result.Score:F4}  {item.Title}");
            if (!string.IsNullOrWhiteSpace(item.Text))
            {
                Console.WriteLine($"        {item.Text}");
            }

            if (!string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                Console.WriteLine($"        {item.ImageUrl}");
            }
        }

        return 0;
    }

}

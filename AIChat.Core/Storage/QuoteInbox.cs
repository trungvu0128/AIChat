using System.Text.Json;

namespace AIChat;

public interface IQuoteInbox
{
    Task<SavedQuote> SaveAsync(SavedQuote quote, CancellationToken token);
    Task<SavedQuote?> ReadAsync(Guid id, CancellationToken token);
    Task<List<QuotePreview>> ListAsync(CancellationToken token);
}

public sealed class QuoteInbox : IQuoteInbox
{
    private readonly string directory = Path.GetFullPath(AppSettings.Get("Showroom:QuoteDirectory", "AICHAT_SHOWROOM_QUOTE_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "showroom-quotes"));

    public async Task<SavedQuote> SaveAsync(SavedQuote quote, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var path = PathFor(quote.Id);
        var pending = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, quote, JsonSerializerOptions.Web, token);
            token.ThrowIfCancellationRequested();
            File.Move(pending, path);
            return quote;
        }
        catch (IOException) when (File.Exists(path))
        {
            return (await ReadAsync(quote.Id, token))!;
        }
        finally { File.Delete(pending); }
    }

    public async Task<SavedQuote?> ReadAsync(Guid id, CancellationToken token)
    {
        try
        {
            await using var stream = File.OpenRead(PathFor(id));
            return await JsonSerializer.DeserializeAsync<SavedQuote>(stream, JsonSerializerOptions.Web, token);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task<List<QuotePreview>> ListAsync(CancellationToken token)
    {
        var quotes = new List<QuotePreview>();
        if (!Directory.Exists(directory)) return quotes;
        var files = Directory.EnumerateFiles(directory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(50);
        foreach (string path in files)
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && await ReadAsync(id, token) is { } quote)
                quotes.Add(new(quote.Id, quote.CreatedAt, quote.Name, quote.BudgetVnd, quote.Products.Select(item => item.Title).ToArray()));
        }
        return quotes;
    }

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}.json");
}

public sealed record SavedQuote(Guid Id, DateTimeOffset CreatedAt, string Name, string Contact, int? BudgetVnd,
    string Notes, CatalogProduct[] Products, string? ImageData)
{
    public bool Matches(string name, string contact, int? budget, string notes, string[] skus, string? image) =>
        Name == name && Contact == contact && BudgetVnd == budget && Notes == notes && ImageData == image
        && Products.Select(product => product.Sku).SequenceEqual(skus, StringComparer.OrdinalIgnoreCase);
}

public sealed record QuotePreview(Guid Id, DateTimeOffset CreatedAt, string Name, int? BudgetVnd, string[] Products);

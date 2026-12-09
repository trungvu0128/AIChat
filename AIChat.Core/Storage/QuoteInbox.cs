using System.Text.Json;

namespace AIChat;

public interface IQuoteInbox
{
    Task<SavedQuote> SaveAsync(SavedQuote quote, CancellationToken token);
    Task<SavedQuote?> ReadAsync(Guid id, CancellationToken token);
    Task<List<QuotePreview>> ListAsync(CancellationToken token, string[]? allowedSiteKeys = null);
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

    public async Task<List<QuotePreview>> ListAsync(CancellationToken token, string[]? allowedSiteKeys = null)
    {
        var quotes = new List<QuotePreview>();
        if (allowedSiteKeys is { Length: 0 } || !Directory.Exists(directory)) return quotes;
        var allowed = allowedSiteKeys is { Length: > 0 }
            ? new HashSet<string>(allowedSiteKeys.Select(k => k.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;
        var files = Directory.EnumerateFiles(directory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc);
        foreach (string path in files)
        {
            if (quotes.Count >= 50) break;
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && await ReadAsync(id, token) is { } quote)
            {
                if (allowed is not null && (string.IsNullOrWhiteSpace(quote.SiteKey) || !allowed.Contains(quote.SiteKey.Trim())))
                    continue;
                quotes.Add(new(quote.Id, quote.CreatedAt, quote.Name, quote.BudgetVnd, quote.Products.Select(item => item.Title).ToArray(), quote.SiteKey, quote.Status));
            }
        }
        return quotes;
    }

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}.json");
}

public sealed record SavedQuote(Guid Id, DateTimeOffset CreatedAt, string Name, string Contact, int? BudgetVnd,
    string Notes, CatalogProduct[] Products, string? ImageData, string? SiteKey = null, string Status = "new")
{
    public bool Matches(string name, string contact, int? budget, string notes, string[] skus, string? image, string? siteKey = null) =>
        Name == name && Contact == contact && BudgetVnd == budget && Notes == notes && ImageData == image
        && string.Equals(SiteKey, siteKey, StringComparison.OrdinalIgnoreCase)
        && Products.Select(product => product.Sku).SequenceEqual(skus, StringComparer.OrdinalIgnoreCase);
}

public sealed record QuotePreview(Guid Id, DateTimeOffset CreatedAt, string Name, int? BudgetVnd, string[] Products,
    string? SiteKey = null, string Status = "new");

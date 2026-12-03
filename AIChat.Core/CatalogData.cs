using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIChat;

public sealed record CatalogData(CatalogItem[] Records, bool Versioned)
{
    public const string Product = "product";
    public const string Service = "service";
    public const string Knowledge = "knowledge";

    public static async Task<CatalogData> ReadAsync(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        var root = json.RootElement;
        bool versioned = root.ValueKind != JsonValueKind.Array;
        if (versioned)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number != 1
                || !root.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Expected a legacy array or schemaVersion 1 with a records array.");
            root = records;
        }

        var items = root.Deserialize<CatalogItem[]>(JsonSerializerOptions.Web)!;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < items.Length; index++)
        {
            var item = items[index];
            if (item is null || string.IsNullOrWhiteSpace(item.Title)
                || !CatalogSearch.IsValidContent(item.Text, item.ImageUrl))
                throw Invalid(index, "requires a title and text or a valid image.");

            item.Title = item.Title.Trim();
            item.Sku = Clean(item.Sku);
            item.SourceUrl = Clean(item.SourceUrl);
            item.ProductUrl = Clean(item.ProductUrl);
            item.Category = Clean(item.Category);
            item.Availability = Clean(item.Availability)?.ToLowerInvariant();
            item.Kind = versioned ? Clean(item.Kind)?.ToLowerInvariant() : item.Sku is null ? Knowledge : Product;
            item.Id = versioned ? Clean(item.Id) : LegacyId(item);

            if (item.Kind is not (Product or Service or Knowledge)
                || item.Id is not { Length: > 0 and <= 128 } || !ids.Add(item.Id))
                throw Invalid(index, "requires a valid kind and a unique id.");
            if (versioned && (item.Title.Length > 200 || item.Text?.Length > 3_000 || item.Category?.Length > 120))
                throw Invalid(index, "title, text or category exceeds the import limit.");
            if ((item.Kind == Product && item.Sku is null)
                || item.Sku is { } sku && (sku.Length > 64 || !skus.Add(sku)))
                throw Invalid(index, "product SKUs are required and all supplied SKUs must be unique and at most 64 characters.");
            if (item.ProductUrl is not null && !IsHttpUrl(item.ProductUrl)
                || item.SourceUrl is not null && !IsHttpUrl(item.SourceUrl))
                throw Invalid(index, "links must use HTTP(S).");
            if (versioned && item.PriceVnd is not null)
                throw Invalid(index, "use price.amount and price.currency with schemaVersion 1.");
            if (item.PriceVnd is <= 0)
                throw Invalid(index, "requires a positive legacy priceVnd.");
            if (item.Price is { } price)
            {
                string? currency = Clean(price.Currency)?.ToUpperInvariant();
                if (price.Amount < 0 || currency?.Length != 3 || !currency.All(char.IsAsciiLetter)
                    || currency == "VND" && decimal.Truncate(price.Amount) != price.Amount)
                    throw Invalid(index, "requires a nonnegative price and a three-letter currency code, with whole VND amounts.");
                item.Price = price with { Currency = currency };
            }
            if (item.Availability is not (null or "in_stock" or "out_of_stock" or "available" or "unavailable" or "on_request"))
                throw Invalid(index, "has an unsupported availability value.");
            if (item.Attributes is { } attributes)
            {
                var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (attributes.Count > 20)
                    throw Invalid(index, "supports up to 20 attributes.");
                foreach (var (key, value) in attributes)
                    if (Clean(key) is not { Length: <= 64 } name || Clean(value) is not { Length: <= 160 } label
                        || !normalized.TryAdd(name, label))
                        throw Invalid(index, "attribute keys and values must be nonempty and keys must be unique.");
                item.Attributes = normalized;
            }
        }
        return new(items, versioned);
    }

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static bool IsHttpUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.Host.Length > 0;

    private static InvalidDataException Invalid(int index, string reason) => new($"Catalog record {index + 1} {reason}");

    private static string LegacyId(CatalogItem item)
    {
        string key = item.Sku?.ToUpperInvariant() ?? $"{item.Title}\n{item.Text}\n{item.ImageUrl}";
        return $"legacy-{item.Kind}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";
    }
}

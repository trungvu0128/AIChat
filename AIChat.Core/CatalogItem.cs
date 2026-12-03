using System.Text.Json.Serialization;

namespace AIChat;

public sealed class CatalogItem
{
    public string? Title { get; set; }
    public string? Text { get; set; }
    public string? ImageUrl { get; set; }

    public string? Sku { get; set; }
    public int? PriceVnd { get; set; }
    public string? Dimensions { get; set; }
    public string? ProductUrl { get; set; }
    public string? Id { get; set; }
    public string? Kind { get; set; }
    public string? Category { get; set; }
    public CatalogPrice? Price { get; set; }
    public string? Availability { get; set; }
    public Dictionary<string, string>? Attributes { get; set; }
    public string? SourceUrl { get; set; }

    internal string RecordKind => Kind ?? (string.IsNullOrWhiteSpace(Sku) ? "knowledge" : "product");
    internal string RecordId => Id ?? Sku ?? Title!;
    internal CatalogPrice? Money => Price ?? (PriceVnd is { } vnd ? new(vnd, "VND") : null);
    internal int? VndPrice => Money is { Currency: "VND", Amount: <= int.MaxValue } value
        && decimal.Truncate(value.Amount) == value.Amount ? (int)value.Amount : null;

    public CatalogProduct? ToProduct() => RecordKind != "product" || string.IsNullOrWhiteSpace(Sku) ? null
        : new(Sku.Trim(), Title!.Trim(), Text, ImageUrl, VndPrice, Dimensions, ProductUrl, Money, Availability);

}

public sealed record CatalogProduct(string Sku, string Title, string? Description, string? ImageUrl,
    int? PriceVnd, string? Dimensions, string? ProductUrl, CatalogPrice? Price = null, string? Availability = null);

public sealed record CatalogPrice([property: JsonRequired] decimal Amount, [property: JsonRequired] string Currency);

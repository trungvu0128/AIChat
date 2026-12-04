using System.Globalization;
using System.Text;

namespace AIChat;

public static class CatalogText
{
    public static string For(CatalogItem item)
    {
        var fields = new List<string?> { item.Title, item.Text, item.Sku, item.Category, item.Dimensions };
        if (item.Attributes is { } attributes)
            fields.AddRange(attributes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}: {pair.Value}"));
        return string.Join('\n', fields.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    public static string Fold(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark) continue;
            text.Append(Rune.IsLetterOrDigit(rune)
                ? rune.Value is 'đ' or 'Đ' ? "d" : Rune.ToLowerInvariant(rune).ToString()
                : " ");
        }
        return string.Join(' ', text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static CatalogItem[] Match(IEnumerable<CatalogItem> items, string query, int limit)
    {
        var phrase = Fold(query);
        if (phrase.Length == 0) return [];
        var words = phrase.Split(' ').ToHashSet();
        return items.Select(item =>
        {
            var tokens = Fold(For(item)).Split(' ').ToHashSet();
            var title = Fold(item.Title!);
            int score = words.IsSubsetOf(tokens) ? 1 : 0;
            if (score > 0 && title.Contains(phrase, StringComparison.Ordinal)) score += 2;
            return (Item: item, Score: score);
        }).Where(match => match.Score > 0).OrderByDescending(match => match.Score)
            .Take(limit).Select(match => match.Item).ToArray();
    }
}

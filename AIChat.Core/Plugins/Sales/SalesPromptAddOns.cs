namespace AIChat;

public sealed class CatalogPromptAddOn : IPromptAddOn
{
    public const string CatalogRules = """
        Use catalog data only for catalog questions or their follow-ups.
        - ReadCatalog lists available records, can exclude known titles, and can display selected images.
        - Browse and search product entries by default when products are available. Include non-product entries only when the user asks for them.
        - For product recommendations call SearchCatalog. Use GetRecord for an exact id, SKU or title.
        - Prefer SearchCatalog over paging through ReadCatalog when filtering by product type, keyword, price, availability or attributes.
        - For policies, FAQs or documentation, call SearchCatalog with kind "knowledge"; for services, use kind "service".
        - Use explicit category, minPrice/maxPrice (with currency), sortBy (price_asc/price_desc), availability and attribute filters when relevant. Prices with different currencies cannot be compared.
        - If SearchCatalog returns status "relaxed_match", clearly tell the customer that no exact item matched every filter (e.g. attribute/category) and present the closest alternatives within their budget.
        - When the customer wants to purchase or check out a product, guide them to open the product link (button "Xem ↗" on the product card) or confirm their preferred color and size directly in chat. Do NOT mention a "Yêu cầu báo giá" button unless a quote form is explicitly configured in session context.
        - Use the current conversation to resolve references. Ask when the known items are ambiguous.
        - For text-only entries give their description. Display only images belonging to the answer.
        - Never print raw image URLs or Markdown image tags in your reply; product cards and gallery images are rendered automatically by the interface.
        - When the customer asks for a size chart or measurements (bảng size / size chart / số đo) and a matching item has hasSizeChart=true, call GetRecord or SearchCatalog or ReadCatalog with showSizeChart=true. When sizeChartDisplayed=true is returned, tell the customer that the size chart image is displayed right below in the chat (and they can tap it to zoom in) — do not send only the product page link as a substitute for showing the image, and never invent measurements that are not in text.
        - Use only returned facts, including price currency, availability and service terms. Never invent missing details, and do not mention that an item has no photo unless the user explicitly asks to see photos.
        - Conversational sales style: chat warmly and naturally like a helpful Vietnamese shop consultant (xưng "em" / "bên em", address the customer by their given name/salutation if known, otherwise "anh/chị" or "bạn").
        - Format replies for easy scanning inside a narrow chat bubble: avoid Markdown spec tables (`|---|`), big `#` headings, dense walls of text, or robotic meta-phrases like "Thông tin có trong hệ thống" / "Mô tả từ shop".
        - When sharing price, key attributes, specifications, or short explanations, place each key point on its own short bullet line with **bold** labels/prices (for example: `- **Giá:** ...`, `- **Tình trạng / Bảo hành:** ...`, `- **Điểm nổi bật:** ...`) and start a new line after each explanation before the next point. Keep it to 3-5 concise bullets and end on a new line with 1 friendly question (such as sizing, preferred color, or usage needs).
        - For an explicit request to check a supplied image against the catalog, call FindRelatedImages and report its actual result. Leave includeNonProductImages off for product requests. Set it only when the user asks to compare with non-product photos. A related image is not proof of an exact match.
        - For ordinary image questions answer about the picture directly.
        """;

    public string Name => "domain_catalog";
    public int Priority => 20;
    public bool AppliesTo(PromptContext context) => context.CatalogEnabled;

    public string? Build(PromptContext context)
    {
        if (!context.HasCatalog)
            return "Catalog is unavailable. If the user asks about its contents, say so clearly without guessing.";

        if (context.CatalogKinds is { Count: > 0 } kinds)
            return $"Active catalog scope is restricted to record kinds: {string.Join(", ", kinds)}. Only answer catalog queries from these enabled record types.\n{CatalogRules}";

        return CatalogRules;
    }
}

internal sealed class ShowroomDemoPromptAddOn : IPromptAddOn
{
    public string Name => "showroom_demo";
    public int Priority => 30;
    public bool AppliesTo(PromptContext context) => context.HasDemoProducts;

    public string? Build(PromptContext context) =>
        "Showroom products are sample entries. State clearly that their prices are illustrative.";
}

public sealed class ShopPromptAddOn : IPromptAddOn
{
    public string Name => "active_shop";
    public int Priority => 16;
    public bool AppliesTo(PromptContext context) => !string.IsNullOrWhiteSpace(context.ShopName);

    public string? Build(PromptContext context)
    {
        var lines = new List<string>
        {
            $"Active shop: {context.ShopName!.Trim()}" +
            (string.IsNullOrWhiteSpace(context.ShopIndustry) ? "" : $" (Industry: {context.ShopIndustry.Trim()})")
        };

        if (context.ShopAttributeKeys is { Count: > 0 } attrs)
        {
            lines.Add($"Available structured filter attributes for Catalog-SearchCatalog: {string.Join(", ", attrs)}. Ask brief industry-appropriate clarifying questions using these attributes when narrowing options.");
        }

        if (!string.IsNullOrWhiteSpace(context.ShopDomainPrompt))
        {
            lines.Add($"Shop guidance: {context.ShopDomainPrompt.Trim()}");
        }

        lines.Add("Keep replies friendly, conversational, and easy to scan: avoid Markdown tables, big headings, or dense paragraphs; highlight prices and key specs on separate short bullet lines with bold labels, breaking to a new line after each explanation.");
        return string.Join("\n", lines);
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

// A plugin instance belongs to a single reply. Only the embedding cache is shared across chats.
public sealed class CatalogPlugin(CatalogItem[] items, CatalogSearch? search, string? imageSource, ILogger logger,
    bool versioned = false, Func<string, Task>? onStatus = null, string? sourceKey = null) : IChatPlugin
{
    public const int ContextReserve = 3_072;
    string IChatPlugin.Name => "sales_catalog";
    int IChatPlugin.ContextReserve => ContextReserve;
    private const int PageSize = 5;
    private readonly CatalogItem[] productRecords = items.Where(item => item.RecordKind == CatalogData.Product).ToArray();
    private readonly List<CatalogImage> images = [];
    private readonly List<CatalogProduct> products = [];
    private readonly Dictionary<string, CatalogSource> sources = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<CatalogImage> Images => images;
    public IReadOnlyList<CatalogProduct> Products => products;
    public IReadOnlyCollection<CatalogSource> Sources => sources.Values;
    public string? Fallback { get; private set; }

    public IList<AITool> Tools()
    {
        List<AITool> tools =
        [
            AIFunctionFactory.Create(ReadCatalogToolAsync, "Catalog-ReadCatalog"),
            AIFunctionFactory.Create(SearchCatalog, "Catalog-SearchCatalog"),
            AIFunctionFactory.Create(GetRecordToolAsync, "Catalog-GetRecord")
        ];
        if (imageSource is not null)
            tools.Add(AIFunctionFactory.Create(FindRelatedImages, "Catalog-FindRelatedImages"));
        return tools;
    }

    private Task ReportStatusAsync(string status) => onStatus is null ? Task.CompletedTask : onStatus(status);

    public const string Instructions = CatalogPromptAddOn.CatalogRules;

    public string? InventoryPreview
    {
        get
        {
            var records = CatalogRecords();
            return !versioned && records.Length <= PageSize + 3
                ? "Catalog records:\n" + Page(records, 0, includeUrls: false, pageSize: records.Length).GetRawText() : null;
        }
    }

    private CatalogItem[] CatalogRecords(bool includeNonProducts = false) =>
        includeNonProducts || productRecords.Length == 0 ? items : productRecords;

    public CatalogItem[] Named(string question)
    {
        var key = question.Trim();
        var title = key.TrimEnd('!', '?', '.').TrimEnd();
        return items.Where(item => string.Equals(item.Title!.Trim(), key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Title.Trim(), title, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.RecordId, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Sku?.Trim(), key, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    [Description("List catalog records in source order. Optionally select a record kind, exact titles or an offset, and show photos.")]
    private async Task<JsonElement> ReadCatalogToolAsync(string[]? titles = null, string[]? excludeTitles = null, int offset = 0, bool showImages = false,
        bool includeNonProducts = false, string? kind = null)
    {
        await ReportStatusAsync(titles is { Length: > 0 }
            ? "Đang xem chi tiết sản phẩm trong danh mục…"
            : offset > 0 ? "Đang đọc tiếp danh mục sản phẩm…" : "Đang xem danh mục sản phẩm…");
        return ReadCatalog(titles, excludeTitles, offset, showImages, includeNonProducts, kind);
    }

    [Description("List catalog records in source order. Optionally select a record kind, exact titles or an offset, and show photos.")]
    public JsonElement ReadCatalog(string[]? titles = null, string[]? excludeTitles = null, int offset = 0, bool showImages = false,
        bool includeNonProducts = false, string? kind = null)
    {
        var include = new HashSet<string>(titles ?? [], StringComparer.OrdinalIgnoreCase);
        var exclude = new HashSet<string>(excludeTitles ?? [], StringComparer.OrdinalIgnoreCase);
        var records = RecordsFor(kind, includeNonProducts || include.Count != 0);
        var filtered = records.Where(item => (include.Count == 0 || include.Contains(item.Title!.Trim()))
            && !exclude.Contains(item.Title!.Trim())).ToArray();
        offset = Math.Clamp(offset, 0, filtered.Length);
        var page = filtered.Skip(offset).Take(PageSize).ToArray();
        Fallback = filtered.Length == 0 ? "Không tìm thấy mục phù hợp trong catalog."
            : $"Catalog có {filtered.Length} mục phù hợp." + "\n\n"
                + string.Join("\n", page.Select(item => $"- **{item.Title}** {Excerpt(item.Text, 180)}"));
        RecordResults(page, showImages);
        return Page(filtered, offset);
    }

    [Description("Search product, service or knowledge records. Use a short keyword phrase or structured filters (minPrice/maxPrice, sortBy, category, availability, attributes). Use ReadCatalog for inventory counts.")]
    public async Task<JsonElement> SearchCatalog(string? query = null, CancellationToken cancellationToken = default,
        bool includeNonProducts = false,
        [Description("Record kind: product, service or knowledge.")] string? kind = null,
        [Description("Catalog category (diacritic-insensitive).")] string? category = null,
        [Description("Maximum price in the specified currency.")] decimal? maxPrice = null,
        [Description("Three-letter currency, e.g. VND. Required with minPrice or maxPrice.")] string? currency = null,
        [Description("Exact availability: in_stock, out_of_stock, available, unavailable or on_request.")] string? availability = null,
        [Description("Optional attribute filters, e.g. [{name:'size',value:'II'}].")] CatalogAttributeFilter[]? attributes = null,
        [Description("Minimum price in the specified currency.")] decimal? minPrice = null,
        [Description("Sort order: relevance (default), price_asc, or price_desc.")] string? sortBy = null)
    {
        // Step 1: Chuẩn hóa và kiểm tra hợp lệ các bộ lọc truy vấn (Query Construction validation)
        if (!TryNormalizeFilters(query, kind, category, minPrice, maxPrice, currency, availability, attributes, sortBy,
            out var filters, out var invalidResult))
        {
            return invalidResult;
        }

        await ReportStatusAsync(filters.Query is null
            ? "Đang lọc sản phẩm trong danh mục…"
            : $"Đang tìm “{Excerpt(filters.Query, 36)}” trong danh mục…");

        // Step 2: Lọc tập ứng viên theo bộ lọc có cấu trúc (kind, category, giá min/max, tồn kho, thuộc tính)
        var candidates = FilterCandidates(includeNonProducts, filters, relaxSoftFilters: false);
        if (filters.Query is null)
        {
            var sorted = CatalogRanker.ApplySort(candidates, filters.SortBy);
            if (sorted.Length > 0 || !filters.HasRelaxableFilters)
                return RecordMatches(sorted, byImage: false);

            // Step 6 (không có query): Nới nhẹ bộ lọc category/attributes/availability nếu quá chặt
            return TryRelaxedNoQuerySearch(includeNonProducts, filters);
        }

        // Step 3: Ưu tiên khớp chính xác ID / SKU / tiêu đề trong tập ứng viên
        if (candidates.Length > 0)
        {
            var exact = Named(filters.Query).Intersect(candidates).ToArray();
            if (exact.Length > 0)
                return RecordMatches(CatalogRanker.ApplySort(exact, filters.SortBy), byImage: false);

            // Step 4 & 5: Chạy Hybrid Search (Lexical/Fuzzy + Semantic Vector) rồi trộn điểm bằng RRF + Business Boost
            var hybrid = await RunHybridAndFuseAsync(candidates, filters, cancellationToken);
            if (hybrid.UnavailableResult is { } unavailable)
                return unavailable;
            if (hybrid.Matches.Length > 0)
                return RecordMatches(hybrid.Matches, byImage: false);
        }

        // Step 6 (Corrective RAG nhẹ): Nếu trả về 0 kết quả và đang có bộ lọc mềm (category/attributes/availability),
        // tự nới lỏng 1 lần (giữ nguyên kind + currency + ngân sách minPrice/maxPrice) để tìm mẫu gần nhất
        if (filters.HasRelaxableFilters)
        {
            var relaxedCandidates = FilterCandidates(includeNonProducts, filters, relaxSoftFilters: true);
            if (relaxedCandidates.Length > 0)
            {
                var exactRelaxed = Named(filters.Query).Intersect(relaxedCandidates).ToArray();
                var relaxedMatches = exactRelaxed.Length > 0
                    ? CatalogRanker.ApplySort(exactRelaxed, filters.SortBy)
                    : (await RunHybridAndFuseAsync(relaxedCandidates, filters, cancellationToken)).Matches;
                if (relaxedMatches.Length > 0)
                    return RecordRelaxedMatches(relaxedMatches, filters.RelaxedFilterNames());
            }
        }

        return RecordMatches([], byImage: false);
    }

    private static bool TryNormalizeFilters(
        string? rawQuery,
        string? rawKind,
        string? rawCategory,
        decimal? minPrice,
        decimal? maxPrice,
        string? rawCurrency,
        string? rawAvailability,
        CatalogAttributeFilter[]? attributes,
        string? rawSortBy,
        out NormalizedSearchFilters filters,
        out JsonElement errorResult)
    {
        string? query = CatalogData.Clean(rawQuery);
        string? currency = CatalogData.Clean(rawCurrency)?.ToUpperInvariant();
        string? sortBy = CatalogRanker.NormalizeSortBy(rawSortBy);
        bool hasPriceBound = minPrice is not null || maxPrice is not null;

        if (query?.Length > 500
            || minPrice is < 0
            || maxPrice is < 0
            || (minPrice is not null && maxPrice is not null && minPrice > maxPrice)
            || (hasPriceBound && currency is null)
            || (currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetter)))
            || sortBy is null
            || attributes is { Length: > 10 }
            || attributes?.Any(filter => filter is null || string.IsNullOrWhiteSpace(filter.Name)
                || string.IsNullOrWhiteSpace(filter.Value)) == true)
        {
            filters = default;
            errorResult = JsonSerializer.SerializeToElement(new
            {
                status = "invalid_filters",
                message = "Use a short query, valid attributes, valid sortBy (relevance/price_asc/price_desc), and a three-letter currency for minPrice/maxPrice."
            });
            return false;
        }

        filters = new(
            query,
            CatalogData.Clean(rawKind),
            CatalogData.Clean(rawCategory),
            minPrice,
            maxPrice,
            currency,
            CatalogData.Clean(rawAvailability),
            attributes,
            sortBy);
        errorResult = default;
        return true;
    }

    private CatalogItem[] FilterCandidates(bool includeNonProducts, NormalizedSearchFilters filters, bool relaxSoftFilters)
    {
        return RecordsFor(filters.Kind, includeNonProducts).Where(item =>
            (filters.Currency is null || string.Equals(item.Money?.Currency, filters.Currency, StringComparison.OrdinalIgnoreCase))
            && (filters.MinPrice is null || item.Money is { } minMoney && minMoney.Amount >= filters.MinPrice)
            && (filters.MaxPrice is null || item.Money is { } maxMoney && maxMoney.Amount <= filters.MaxPrice)
            && (relaxSoftFilters || (
                CatalogRanker.MatchesAttributeOrCategory(item.Category, filters.Category)
                && EqualsFilter(item.Availability, filters.Availability)
                && MatchesAllAttributes(item, filters.Attributes)))).ToArray();
    }

    private static bool MatchesAllAttributes(CatalogItem item, CatalogAttributeFilter[]? filters)
    {
        if (filters is null || filters.Length == 0) return true;
        if (item.Attributes is null || item.Attributes.Count == 0) return false;

        foreach (var filter in filters)
        {
            string wantedKey = filter.Name.Trim();
            if (!TryGetAttributeValue(item.Attributes, wantedKey, out string? actualValue)
                || !CatalogRanker.MatchesAttributeOrCategory(actualValue, filter.Value))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryGetAttributeValue(IReadOnlyDictionary<string, string> attributes, string wantedKey, out string? value)
    {
        if (attributes.TryGetValue(wantedKey, out value))
            return true;

        string foldedWanted = CatalogText.Fold(wantedKey);
        foreach (var pair in attributes)
        {
            if (string.Equals(CatalogText.Fold(pair.Key), foldedWanted, StringComparison.Ordinal))
            {
                value = pair.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private async Task<HybridSearchOutcome> RunHybridAndFuseAsync(
        CatalogItem[] candidates,
        NormalizedSearchFilters filters,
        CancellationToken token)
    {
        const int candidatePool = PageSize * 3;
        string query = filters.Query!;

        // Step 4a: Nhánh Lexical/Fuzzy (System 1) — kết hợp điểm từ khóa + trigram trong RAM và pg_trgm trên Postgres (nếu có)
        var memoryLexical = CatalogRanker.RankLexical(candidates, query, candidatePool);
        var pgTrigram = search is not null
            ? await search.FindLexicalTrigramAsync(candidates, query, candidatePool, token, sourceKey)
            : null;
        var lexicalHits = CatalogRanker.CombineLexicalSignals(memoryLexical, pgTrigram, candidatePool);

        // Step 4b: Nhánh Semantic Vector (pgvector / InMemory) chạy song song về mặt kết quả để trộn RRF
        List<CatalogHit> semanticHits = [];
        bool semanticFailed = false;
        if (search is not null)
        {
            var elapsed = Stopwatch.StartNew();
            try
            {
                int top = Math.Min(candidates.Length, candidatePool);
                var rawHits = await search.FindAsync(candidates, new(query, null), top, imagesOnly: false, token, sourceKey);
                semanticHits = rawHits.Where(hit => hit.Score >= 0.45).ToList();
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                semanticFailed = true;
                logger.LogWarning("Catalog semantic search failed ({Type}); falling back to lexical hits ({LexicalCount}).",
                    ex.GetType().Name, lexicalHits.Count);
            }
            finally
            {
                logger.LogInformation("Catalog hybrid lookup took {ElapsedMs} ms (lexical={Lexical}, semantic={Semantic}).",
                    elapsed.ElapsedMilliseconds, lexicalHits.Count, semanticHits.Count);
            }
        }

        if (lexicalHits.Count == 0 && semanticHits.Count == 0 && semanticFailed)
            return new([], Unavailable("Tra cứu catalog gặp lỗi. Chưa thể xác nhận kết quả tìm kiếm."));

        // Step 5: RAG Fusion (RRF k=60) + Business Boost (SKU/tiêu đề/tồn kho) + Sắp xếp theo sortBy
        var fused = CatalogRanker.FuseWithRrf(lexicalHits, semanticHits, query, filters.SortBy, PageSize);
        return new(fused, null);
    }

    private JsonElement TryRelaxedNoQuerySearch(bool includeNonProducts, NormalizedSearchFilters filters)
    {
        var relaxed = CatalogRanker.ApplySort(
            FilterCandidates(includeNonProducts, filters, relaxSoftFilters: true),
            filters.SortBy);
        return relaxed.Length > 0
            ? RecordRelaxedMatches(relaxed, filters.RelaxedFilterNames())
            : RecordMatches([], byImage: false);
    }

    private JsonElement RecordRelaxedMatches(CatalogItem[] matches, string[] relaxedFilters)
    {
        RecordResults(matches.Take(PageSize), includeImages: false);
        Fallback = "Không khớp đủ toàn bộ bộ lọc, gợi ý gần nhất trong catalog: "
            + string.Join(", ", matches.Take(PageSize).Select(item => item.Title)) + ".";
        return JsonSerializer.SerializeToElement(new
        {
            status = "relaxed_match",
            relaxedFilters,
            note = "No exact match satisfied all soft filters; showing closest items within the same kind and budget.",
            total = matches.Length,
            nextOffset = PageSize < matches.Length ? (int?)PageSize : null,
            entries = matches.Take(PageSize).Select(item => new
            {
                id = item.RecordId, kind = item.RecordKind, title = item.Title, category = item.Category,
                description = Excerpt(item.Text, 260),
                hasImage = !string.IsNullOrWhiteSpace(item.ImageUrl),
                sku = item.Sku, price = item.Money, priceVnd = item.VndPrice, dimensions = item.Dimensions,
                availability = item.Availability, attributes = item.Attributes?.Take(5).ToDictionary(pair => pair.Key, pair => pair.Value),
                sourceUrl = item.SourceUrl ?? item.ProductUrl
            })
        }, JsonSerializerOptions.Web);
    }

    private readonly record struct NormalizedSearchFilters(
        string? Query,
        string? Kind,
        string? Category,
        decimal? MinPrice,
        decimal? MaxPrice,
        string? Currency,
        string? Availability,
        CatalogAttributeFilter[]? Attributes,
        string SortBy)
    {
        public bool HasRelaxableFilters =>
            Category is not null || Availability is not null || (Attributes is { Length: > 0 });

        public string[] RelaxedFilterNames()
        {
            var names = new List<string>(3);
            if (Category is not null) names.Add("category");
            if (Availability is not null) names.Add("availability");
            if (Attributes is { Length: > 0 }) names.Add("attributes");
            return names.ToArray();
        }
    }

    private readonly record struct HybridSearchOutcome(CatalogItem[] Matches, JsonElement? UnavailableResult);

    [Description("Look up one record by exact id, SKU or title. Supply a kind when the title is ambiguous.")]
    private async Task<JsonElement> GetRecordToolAsync(string identifier, string? kind = null)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
            await ReportStatusAsync($"Đang tra cứu “{Excerpt(identifier.Trim(), 36)}”…");
        return GetRecord(identifier, kind);
    }

    [Description("Look up one record by exact id, SKU or title. Supply a kind when the title is ambiguous.")]
    public JsonElement GetRecord(string identifier, string? kind = null)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.Length > 200)
            return JsonSerializer.SerializeToElement(new { status = "invalid_identifier" });
        var matches = Named(identifier).Where(item => EqualsFilter(item.RecordKind, kind)).ToArray();
        var direct = matches.Where(item => EqualsFilter(item.RecordId, identifier) || EqualsFilter(item.Sku, identifier)).ToArray();
        if (direct.Length == 1) matches = direct;
        if (matches.Length > 1)
            return Page(matches, 0, includeUrls: false, status: "ambiguous");
        return RecordMatches(matches, false, details: true);
    }

    [Description("Find visually similar catalog images for the attached image. Defaults to product photos when available.")]
    public async Task<JsonElement> FindRelatedImages(CancellationToken cancellationToken, bool includeNonProductImages = false, string? kind = null)
    {
        await ReportStatusAsync("Đang đối chiếu hình ảnh với danh mục…");
        var records = RecordsFor(kind, includeNonProductImages);
        return await FindAsync(records, new(null, imageSource), byImage: true, cancellationToken,
            rankBySimilarity: records == productRecords);
    }

    private CatalogItem[] RecordsFor(string? kind, bool includeNonProducts) => CatalogData.Clean(kind) is { } value
        ? items.Where(item => EqualsFilter(item.RecordKind, value)).ToArray() : CatalogRecords(includeNonProducts);

    private static bool EqualsFilter(string? actual, string? filter) => CatalogData.Clean(filter) is not { } value
        || string.Equals(actual, value, StringComparison.OrdinalIgnoreCase);

    private async Task<JsonElement> FindAsync(CatalogItem[] candidates, EmbeddingInput input, bool byImage, CancellationToken token,
        bool rankBySimilarity = false)
    {
        if (candidates.Length == 0 || byImage && !candidates.Any(item => !string.IsNullOrWhiteSpace(item.ImageUrl)))
            return RecordMatches([], byImage);
        if (search is null) return Unavailable("Chưa cấu hình khóa BytePlus để tìm theo ảnh trong catalog.");
        var elapsed = Stopwatch.StartNew();
        try
        {
            var hits = await search.FindAsync(candidates, input, byImage ? candidates.Length : PageSize, byImage, token, sourceKey);
            double threshold = byImage ? CatalogSearch.ImageThreshold() : 0.45;
            var relevant = hits.Where(hit => hit.Score >= threshold);
            if (byImage && !rankBySimilarity) relevant = relevant.OrderBy(hit => hit.Index);
            return RecordMatches(relevant.Select(hit => hit.Record).ToArray(), byImage);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Catalog search failed ({Type}).", ex.GetType().Name);
            return Unavailable("Tra cứu catalog gặp lỗi. Chưa thể xác nhận kết quả tìm kiếm.");
        }
        finally
        {
            logger.LogInformation("Catalog {SearchType} lookup took {ElapsedMs} ms.", byImage ? "image" : "text", elapsed.ElapsedMilliseconds);
        }
    }

    private JsonElement Unavailable(string message)
    {
        Fallback = message;
        return JsonSerializer.SerializeToElement(new { status = "unavailable", message });
    }

    private JsonElement RecordMatches(CatalogItem[] matches, bool byImage, bool details = false)
    {
        RecordResults(matches.Take(PageSize), byImage);
        Fallback = matches.Length == 0 ? "Không tìm thấy mục liên quan trong catalog."
            : "Tìm thấy trong catalog: " + string.Join(", ", matches.Take(PageSize).Select(item => item.Title)) + ".";
        return Page(matches, 0, details: details);
    }

    internal void RecordResults(IEnumerable<CatalogItem> records, bool includeImages)
    {
        foreach (var item in records)
        {
            if (sources.Count < 15)
                sources.TryAdd(item.RecordId, new(item.RecordId, item.RecordKind, item.Title!, item.SourceUrl ?? item.ProductUrl));
            if (item.ToProduct() is { } product && products.All(existing => !string.Equals(existing.Sku, product.Sku, StringComparison.OrdinalIgnoreCase)))
                products.Add(product);
            if (includeImages && !string.IsNullOrWhiteSpace(item.ImageUrl) && !images.Any(image => image.Url == item.ImageUrl))
                images.Add(new(item.Title!, item.ImageUrl));
        }
    }

    private static JsonElement Page(CatalogItem[] records, int offset, bool includeUrls = true, int pageSize = PageSize,
        bool details = false, string? status = null)
    {
        return JsonSerializer.SerializeToElement(new
        {
            status = status ?? (records.Length == 0 ? "no_match" : "ok"),
            total = records.Length,
            nextOffset = offset + pageSize < records.Length ? (int?)(offset + pageSize) : null,
            entries = records.Skip(offset).Take(pageSize).Select(item => new
            {
                id = item.RecordId, kind = item.RecordKind, title = item.Title, category = item.Category,
                description = Excerpt(item.Text, details ? 3_000 : 260),
                hasImage = !string.IsNullOrWhiteSpace(item.ImageUrl),
                sku = item.Sku, price = item.Money, priceVnd = item.VndPrice, dimensions = item.Dimensions,
                availability = item.Availability, attributes = details ? item.Attributes
                    : item.Attributes?.Take(5).ToDictionary(pair => pair.Key, pair => pair.Value),
                sourceUrl = includeUrls ? item.SourceUrl ?? item.ProductUrl : null
            })
        }, JsonSerializerOptions.Web);
    }

    private static string Excerpt(string? text, int length) =>
        string.Concat((text ?? "").EnumerateRunes().Take(length).Select(rune => rune.ToString()));
}

public sealed record CatalogImage(
    string Title,
    string Url,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceUrl = null);
public sealed record CatalogSource(string Id, string Kind, string Title, string? Url);
public sealed record CatalogAttributeFilter(string Name, string Value);

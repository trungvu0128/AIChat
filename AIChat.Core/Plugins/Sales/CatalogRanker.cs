namespace AIChat;

public sealed record RankedCatalogHit(CatalogItem Record, double Score);

/// <summary>
/// System 1 (zero-LLM, low-latency) ranking &amp; fusion engine for catalog search:
/// - Fuzzy/lexical scoring with Vietnamese diacritic folding and trigram similarity
/// - Reciprocal Rank Fusion (RRF) combining lexical + semantic vector rankings
/// - Lightweight business boosts (exact title/SKU, availability) and price sorting
/// </summary>
public static class CatalogRanker
{
    public const int RrfK = 60;
    public const string SortRelevance = "relevance";
    public const string SortPriceAsc = "price_asc";
    public const string SortPriceDesc = "price_desc";

    /// <summary>
    /// Scores candidates using fast in-memory lexical + fuzzy trigram signals (no LLM / no external call).
    /// </summary>
    public static List<RankedCatalogHit> RankLexical(CatalogItem[] candidates, string query, int limit)
    {
        if (candidates.Length == 0 || limit <= 0) return [];

        string phrase = CatalogText.Fold(query);
        if (phrase.Length == 0) return [];

        string[] queryTerms = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var queryTrigrams = BuildTrigrams(phrase);

        var scored = new List<RankedCatalogHit>(candidates.Length);
        foreach (CatalogItem item in candidates)
        {
            double score = ScoreLexicalItem(item, phrase, queryTerms, queryTrigrams);
            if (score > 0d)
                scored.Add(new(item, score));
        }

        return scored
            .OrderByDescending(hit => hit.Score)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// Combines lexical hits and semantic vector hits using Reciprocal Rank Fusion (RRF) + business boosts.
    /// </summary>
    public static CatalogItem[] FuseWithRrf(
        IReadOnlyList<RankedCatalogHit> lexicalHits,
        IReadOnlyList<CatalogHit> semanticHits,
        string query,
        string? sortBy,
        int limit)
    {
        if (limit <= 0) return [];

        var byId = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var lexicalRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var semanticRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < lexicalHits.Count; i++)
        {
            var item = lexicalHits[i].Record;
            byId.TryAdd(item.RecordId, item);
            lexicalRanks.TryAdd(item.RecordId, i + 1);
        }

        for (int i = 0; i < semanticHits.Count; i++)
        {
            var item = semanticHits[i].Record;
            byId.TryAdd(item.RecordId, item);
            semanticRanks.TryAdd(item.RecordId, i + 1);
        }

        if (byId.Count == 0) return [];

        string foldedQuery = CatalogText.Fold(query);
        var fused = new List<(CatalogItem Item, double Score)>(byId.Count);
        foreach (var (id, item) in byId)
        {
            double rrf = 0d;
            if (lexicalRanks.TryGetValue(id, out int lexRank))
                rrf += 1.0 / (RrfK + lexRank);
            if (semanticRanks.TryGetValue(id, out int semRank))
                rrf += 1.0 / (RrfK + semRank);

            double totalScore = rrf + ComputeBusinessBoost(item, foldedQuery);
            fused.Add((item, totalScore));
        }

        var orderedByRelevance = fused
            .OrderByDescending(entry => entry.Score)
            .Select(entry => entry.Item)
            .ToArray();

        var diversified = DiversifyByStyle(orderedByRelevance, limit);
        return ApplySort(diversified, sortBy);
    }

    /// <summary>
    /// Ensures broad catalog searches show distinct product styles first (round-robin by styleId / productUrl)
    /// before filling remaining slots with additional color/size variants of the same style.
    /// </summary>
    public static CatalogItem[] DiversifyByStyle(IReadOnlyList<CatalogItem> ordered, int limit)
    {
        if (ordered.Count <= 1 || limit <= 0)
            return ordered.Take(Math.Max(0, limit)).ToArray();

        var queues = new List<Queue<CatalogItem>>();
        var byGroup = new Dictionary<string, Queue<CatalogItem>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ordered)
        {
            string key = StyleGroupKey(item);
            if (!byGroup.TryGetValue(key, out var queue))
            {
                queue = new Queue<CatalogItem>();
                byGroup[key] = queue;
                queues.Add(queue);
            }
            queue.Enqueue(item);
        }

        var result = new List<CatalogItem>(Math.Min(limit, ordered.Count));
        while (result.Count < limit)
        {
            bool progressed = false;
            foreach (var queue in queues)
            {
                if (queue.Count == 0) continue;
                result.Add(queue.Dequeue());
                progressed = true;
                if (result.Count >= limit) break;
            }
            if (!progressed) break;
        }
        return result.ToArray();
    }

    internal static string StyleGroupKey(CatalogItem item)
    {
        if (item.Attributes is not null
            && item.Attributes.TryGetValue("styleId", out string? styleId)
            && CatalogData.Clean(styleId) is { } cleanStyle)
        {
            return "style:" + cleanStyle.ToLowerInvariant();
        }
        if (CatalogData.Clean(item.ProductUrl) is { } url)
            return "url:" + url.ToLowerInvariant();
        return "id:" + item.RecordId;
    }

    /// <summary>
    /// Merges PostgreSQL pg_trgm hits with in-memory lexical hits using RRF so both DB-level fuzzy matches
    /// and structured token/attribute signals contribute to the lexical branch.
    /// </summary>
    public static List<RankedCatalogHit> CombineLexicalSignals(
        IReadOnlyList<RankedCatalogHit> memoryLexical,
        IReadOnlyList<RankedCatalogHit>? pgTrigramHits,
        int limit)
    {
        if (pgTrigramHits is null || pgTrigramHits.Count == 0)
            return memoryLexical.Take(limit).ToList();
        if (memoryLexical.Count == 0)
            return pgTrigramHits.Take(limit).ToList();

        var items = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < memoryLexical.Count; i++)
        {
            var hit = memoryLexical[i];
            items.TryAdd(hit.Record.RecordId, hit.Record);
            scores[hit.Record.RecordId] = scores.GetValueOrDefault(hit.Record.RecordId) + 1.0 / (RrfK + i + 1);
        }

        for (int i = 0; i < pgTrigramHits.Count; i++)
        {
            var hit = pgTrigramHits[i];
            items.TryAdd(hit.Record.RecordId, hit.Record);
            scores[hit.Record.RecordId] = scores.GetValueOrDefault(hit.Record.RecordId) + 1.0 / (RrfK + i + 1);
        }

        return scores
            .OrderByDescending(pair => pair.Value)
            .Take(limit)
            .Select(pair => new RankedCatalogHit(items[pair.Key], pair.Value))
            .ToList();
    }

    /// <summary>
    /// Matches category/attribute filter values using diacritic-insensitive folding while protecting
    /// short codes (like size "S" or "II") from matching unrelated tokens (like "XS" or "III").
    /// </summary>
    public static bool MatchesAttributeOrCategory(string? actual, string? filter)
    {
        string? cleanFilter = CatalogData.Clean(filter);
        if (cleanFilter is null) return true;
        if (string.IsNullOrWhiteSpace(actual)) return false;

        if (string.Equals(actual.Trim(), cleanFilter, StringComparison.OrdinalIgnoreCase))
            return true;

        string foldedActual = CatalogText.Fold(actual);
        string foldedFilter = CatalogText.Fold(cleanFilter);
        if (foldedActual.Length == 0 || foldedFilter.Length == 0) return false;
        if (string.Equals(foldedActual, foldedFilter, StringComparison.Ordinal))
            return true;

        // Short codes (<= 3 chars, e.g., S/M/L/XL/II/42) require whole-token equality to avoid false positives.
        if (foldedFilter.Length <= 3)
            return foldedActual.Split(' ').Contains(foldedFilter, StringComparer.Ordinal);

        return ContainsWholePhrase(foldedActual, foldedFilter)
            || ContainsWholePhrase(foldedFilter, foldedActual);
    }

    public static CatalogItem[] ApplySort(IEnumerable<CatalogItem> items, string? sortBy) =>
        NormalizeSortBy(sortBy) switch
        {
            SortPriceAsc => items
                .OrderBy(item => item.Money is null ? 1 : 0)
                .ThenBy(item => item.Money?.Amount ?? decimal.MaxValue)
                .ToArray(),
            SortPriceDesc => items
                .OrderBy(item => item.Money is null ? 1 : 0)
                .ThenByDescending(item => item.Money?.Amount ?? decimal.MinValue)
                .ToArray(),
            _ => items.ToArray()
        };

    public static string? NormalizeSortBy(string? raw)
    {
        string? clean = CatalogData.Clean(raw)?.ToLowerInvariant();
        return clean switch
        {
            null or SortRelevance => SortRelevance,
            SortPriceAsc => SortPriceAsc,
            SortPriceDesc => SortPriceDesc,
            _ => null
        };
    }

    private static double ScoreLexicalItem(
        CatalogItem item,
        string phrase,
        string[] queryTerms,
        HashSet<string> queryTrigrams)
    {
        string foldedTitle = CatalogText.Fold(item.Title ?? "");
        string foldedBody = CatalogText.Fold(CatalogText.For(item));
        if (foldedBody.Length == 0) return 0d;

        var bodyTokens = foldedBody.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        int matchedTerms = 0;
        foreach (string term in queryTerms)
        {
            if (bodyTokens.Contains(term)
                || (term.Length >= 4 && bodyTokens.Any(tok => tok.Length >= 4 && (tok.StartsWith(term, StringComparison.Ordinal) || term.StartsWith(tok, StringComparison.Ordinal)))))
            {
                matchedTerms++;
            }
        }

        double coverage = queryTerms.Length > 0 ? (double)matchedTerms / queryTerms.Length : 0d;
        bool titleHasPhrase = phrase.Length >= 2 && foldedTitle.Contains(phrase, StringComparison.Ordinal);
        bool bodyHasPhrase = phrase.Length >= 2 && foldedBody.Contains(phrase, StringComparison.Ordinal);

        // Compute character trigram similarity on title for typo tolerance (e.g. "ao somi" vs "ao so mi", "den tha" typos).
        double titleTrigram = queryTrigrams.Count > 0 && foldedTitle.Length >= 3
            ? DiceSimilarity(queryTrigrams, BuildTrigrams(foldedTitle))
            : 0d;

        // Require meaningful signal: either all terms match, >= 50% term coverage (min 2 terms or single-term match),
        // phrase match, or high trigram similarity (>= 0.42).
        bool passesThreshold = coverage >= 1.0
            || titleHasPhrase
            || bodyHasPhrase
            || (queryTerms.Length >= 2 && coverage >= 0.5 && matchedTerms >= 1)
            || titleTrigram >= 0.42;

        if (!passesThreshold) return 0d;

        double score = coverage * 2.0;
        if (coverage >= 1.0) score += 1.5;
        if (titleHasPhrase) score += 2.5;
        else if (bodyHasPhrase) score += 1.0;
        score += titleTrigram * 1.2;

        return score;
    }

    private static double ComputeBusinessBoost(CatalogItem item, string foldedQuery)
    {
        double boost = 0d;

        if (foldedQuery.Length >= 2)
        {
            string foldedTitle = CatalogText.Fold(item.Title ?? "");
            string foldedSku = CatalogText.Fold(item.Sku ?? "");
            if (foldedSku.Length > 0 && string.Equals(foldedSku, foldedQuery, StringComparison.Ordinal))
                boost += 0.006;
            else if (foldedTitle.Length > 0 && foldedTitle.Contains(foldedQuery, StringComparison.Ordinal))
                boost += 0.004;
        }

        if (string.Equals(item.Availability, "in_stock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Availability, "available", StringComparison.OrdinalIgnoreCase))
        {
            boost += 0.002;
        }
        else if (string.Equals(item.Availability, "out_of_stock", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Availability, "unavailable", StringComparison.OrdinalIgnoreCase))
        {
            boost -= 0.002;
        }

        return boost;
    }

    private static HashSet<string> BuildTrigrams(string folded)
    {
        var trigrams = new HashSet<string>(StringComparer.Ordinal);
        if (folded.Length < 3) return trigrams;
        string padded = $"  {folded} ";
        for (int i = 0; i <= padded.Length - 3; i++)
            trigrams.Add(padded.Substring(i, 3));
        return trigrams;
    }

    private static double DiceSimilarity(HashSet<string> left, HashSet<string> right)
    {
        if (left.Count == 0 || right.Count == 0) return 0d;
        int intersection = 0;
        foreach (string gram in left)
        {
            if (right.Contains(gram)) intersection++;
        }
        return (2.0 * intersection) / (left.Count + right.Count);
    }

    private static bool ContainsWholePhrase(string haystack, string phrase)
    {
        int index = haystack.IndexOf(phrase, StringComparison.Ordinal);
        while (index >= 0)
        {
            bool startOk = index == 0 || haystack[index - 1] == ' ';
            int end = index + phrase.Length;
            bool endOk = end == haystack.Length || haystack[end] == ' ';
            if (startOk && endOk) return true;
            index = haystack.IndexOf(phrase, index + 1, StringComparison.Ordinal);
        }
        return false;
    }
}

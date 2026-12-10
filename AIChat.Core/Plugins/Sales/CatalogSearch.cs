using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.VectorData;
using Npgsql;
using NpgsqlTypes;
using Pgvector;

namespace AIChat;

public sealed class CatalogSearch(
    IEmbeddingGenerator<EmbeddingInput, Embedding<float>> generator,
    PostgresDatabase? database = null) : IDisposable
{
    // Only catalog inputs are retained in memory fallback. User questions and uploaded images are never cached.
    private readonly SemaphoreSlim indexLock = new(1);
    private readonly MemoryCache vectors = new(new MemoryCacheOptions { SizeLimit = 5_000 });

    public async Task<List<CatalogHit>> FindAsync(
        CatalogItem[] catalog, EmbeddingInput query, int top, bool imagesOnly, CancellationToken token,
        string? sourceKeyOverride = null)
    {
        if (database is not null && catalog.Length > 0 && top > 0)
        {
            return await FindInPostgresAsync(database, catalog, query, top, imagesOnly, sourceKeyOverride, token);
        }

        using var store = new InMemoryVectorStore();
        var collection = store.GetCollection<int, CatalogVector>("catalog");
        await collection.EnsureCollectionExistsAsync(token);
        for (int i = 0; i < catalog.Length; i++)
        {
            CatalogItem item = catalog[i];
            if (imagesOnly && string.IsNullOrWhiteSpace(item.ImageUrl)) continue;
            var input = imagesOnly ? new EmbeddingInput(item.Title, ImageSource(item.ImageUrl))
                : new EmbeddingInput(CatalogText.For(item), null);
            var cacheKey = input.ImageUrl is { } image && image.StartsWith("data:", StringComparison.Ordinal)
                ? input with { ImageUrl = Sha256Hex(image) }
                : input;
            await indexLock.WaitAsync(token);
            ReadOnlyMemory<float> vector;
            try
            {
                if (!vectors.TryGetValue(cacheKey, out vector))
                {
                    vector = await generator.GenerateVectorAsync(input, cancellationToken: token);
                    vectors.Set(cacheKey, vector, new MemoryCacheEntryOptions
                    {
                        Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30)
                    });
                }
            }
            finally { indexLock.Release(); }
            await collection.UpsertAsync(new CatalogVector { Index = i, Vector = vector }, token);
        }

        var queryVector = await generator.GenerateVectorAsync(query, cancellationToken: token);
        var results = new List<CatalogHit>();
        await foreach (var match in collection.SearchAsync(queryVector, top, cancellationToken: token))
            results.Add(new(catalog[match.Record.Index], match.Record.Index, match.Score));
        return results;
    }

    private async Task<List<CatalogHit>> FindInPostgresAsync(
        PostgresDatabase db, CatalogItem[] catalog, EmbeddingInput query, int top, bool imagesOnly,
        string? sourceKeyOverride, CancellationToken token)
    {
        var dataSource = await db.GetDataSourceAsync(token);
        bool hasExplicitSource = !string.IsNullOrWhiteSpace(sourceKeyOverride);
        string sourceKey = hasExplicitSource ? sourceKeyOverride!.Trim() : SourceKeyFor(catalog);
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < catalog.Length; i++)
            indexById[catalog[i].RecordId] = i;

        await indexLock.WaitAsync(token);
        try
        {
            var existingHashes = new Dictionary<string, (string? TextHash, string? ImageHash)>(StringComparer.OrdinalIgnoreCase);
            await using (var conn = await dataSource.OpenConnectionAsync(token))
            {
                await using (var readCmd = new NpgsqlCommand(
                    """
                    SELECT identifier,
                           CASE WHEN text_embedding IS NOT NULL THEN text_hash ELSE NULL END,
                           CASE WHEN image_embedding IS NOT NULL THEN image_hash ELSE NULL END
                    FROM catalog_entries
                    WHERE source_key = $1
                    """, conn))
                {
                    readCmd.Parameters.AddWithValue(sourceKey);
                    await using var reader = await readCmd.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        existingHashes[reader.GetString(0)] = (
                            reader.IsDBNull(1) ? null : reader.GetString(1),
                            reader.IsDBNull(2) ? null : reader.GetString(2));
                    }
                }

                if (!hasExplicitSource)
                {
                    // Prune removed items only for snapshot-derived keys so filtered shop subsets never delete other records.
                    await using var pruneCmd = new NpgsqlCommand(
                        "DELETE FROM catalog_entries WHERE source_key = $1 AND NOT (identifier = ANY($2))", conn);
                    pruneCmd.Parameters.AddWithValue(sourceKey);
                    pruneCmd.Parameters.AddWithValue(catalog.Select(item => item.RecordId).ToArray());
                    await pruneCmd.ExecuteNonQueryAsync(token);
                }

                for (int i = 0; i < catalog.Length; i++)
                {
                    CatalogItem item = catalog[i];
                    if (imagesOnly && string.IsNullOrWhiteSpace(item.ImageUrl)) continue;

                    string? textHash = imagesOnly ? null : Sha256Hex(CatalogText.For(item));
                    string? imageSource = imagesOnly ? ImageSource(item.ImageUrl) : null;
                    string? imageHash = imagesOnly && imageSource is not null ? Sha256Hex($"{item.Title}\n{imageSource}") : null;

                    existingHashes.TryGetValue(item.RecordId, out var stored);
                    bool needsEmbed = imagesOnly
                        ? imageHash is not null && stored.ImageHash != imageHash
                        : stored.TextHash != textHash;

                    if (!needsEmbed) continue;

                    var input = imagesOnly ? new EmbeddingInput(item.Title, imageSource)
                        : new EmbeddingInput(CatalogText.For(item), null);
                    HalfVector embedding = ToHalfVector(await generator.GenerateVectorAsync(input, cancellationToken: token));

                    string upsertSql = imagesOnly
                        ? """
                          INSERT INTO catalog_entries (
                              source_key, identifier, item_index, record_kind, title, text_content,
                              category, price_amount, price_currency, availability, sku, image_url,
                              product_url, source_url, dimensions, attributes, image_hash, image_embedding, updated_at
                          ) VALUES (
                              $1, $2, $3, $4, $5, $6,
                              $7, $8, $9, $10, $11, $12,
                              $13, $14, $15, $16::jsonb, $17, $18, NOW()
                          )
                          ON CONFLICT (source_key, identifier) DO UPDATE SET
                              item_index = EXCLUDED.item_index,
                              record_kind = EXCLUDED.record_kind,
                              title = EXCLUDED.title,
                              text_content = EXCLUDED.text_content,
                              category = EXCLUDED.category,
                              price_amount = EXCLUDED.price_amount,
                              price_currency = EXCLUDED.price_currency,
                              availability = EXCLUDED.availability,
                              sku = EXCLUDED.sku,
                              image_url = EXCLUDED.image_url,
                              product_url = EXCLUDED.product_url,
                              source_url = EXCLUDED.source_url,
                              dimensions = EXCLUDED.dimensions,
                              attributes = EXCLUDED.attributes,
                              image_hash = COALESCE(EXCLUDED.image_hash, catalog_entries.image_hash),
                              image_embedding = COALESCE(EXCLUDED.image_embedding, catalog_entries.image_embedding),
                              updated_at = NOW()
                          """
                        : """
                          INSERT INTO catalog_entries (
                              source_key, identifier, item_index, record_kind, title, text_content,
                              category, price_amount, price_currency, availability, sku, image_url,
                              product_url, source_url, dimensions, attributes, text_hash, text_embedding, updated_at
                          ) VALUES (
                              $1, $2, $3, $4, $5, $6,
                              $7, $8, $9, $10, $11, $12,
                              $13, $14, $15, $16::jsonb, $17, $18, NOW()
                          )
                          ON CONFLICT (source_key, identifier) DO UPDATE SET
                              item_index = EXCLUDED.item_index,
                              record_kind = EXCLUDED.record_kind,
                              title = EXCLUDED.title,
                              text_content = EXCLUDED.text_content,
                              category = EXCLUDED.category,
                              price_amount = EXCLUDED.price_amount,
                              price_currency = EXCLUDED.price_currency,
                              availability = EXCLUDED.availability,
                              sku = EXCLUDED.sku,
                              image_url = EXCLUDED.image_url,
                              product_url = EXCLUDED.product_url,
                              source_url = EXCLUDED.source_url,
                              dimensions = EXCLUDED.dimensions,
                              attributes = EXCLUDED.attributes,
                              text_hash = COALESCE(EXCLUDED.text_hash, catalog_entries.text_hash),
                              text_embedding = COALESCE(EXCLUDED.text_embedding, catalog_entries.text_embedding),
                              updated_at = NOW()
                          """;

                    await using var upsertCmd = new NpgsqlCommand(upsertSql, conn);
                    var money = item.Money;
                    upsertCmd.Parameters.AddWithValue(sourceKey);
                    upsertCmd.Parameters.AddWithValue(item.RecordId);
                    upsertCmd.Parameters.AddWithValue(i);
                    upsertCmd.Parameters.AddWithValue(item.RecordKind);
                    upsertCmd.Parameters.AddWithValue(item.Title ?? "");
                    upsertCmd.Parameters.AddWithValue(item.Text ?? "");
                    upsertCmd.Parameters.AddWithValue(item.Category ?? "");
                    upsertCmd.Parameters.AddWithValue(money is { } p ? p.Amount : DBNull.Value);
                    upsertCmd.Parameters.AddWithValue(money is { } pc ? pc.Currency : DBNull.Value);
                    upsertCmd.Parameters.AddWithValue((object?)item.Availability ?? DBNull.Value);
                    upsertCmd.Parameters.AddWithValue((object?)item.Sku ?? DBNull.Value);
                    upsertCmd.Parameters.AddWithValue((object?)item.ImageUrl ?? DBNull.Value);
                    upsertCmd.Parameters.AddWithValue((object?)item.ProductUrl ?? DBNull.Value);
                    upsertCmd.Parameters.AddWithValue((object?)item.SourceUrl ?? DBNull.Value);
                    upsertCmd.Parameters.AddWithValue((object?)item.Dimensions ?? DBNull.Value);
                    upsertCmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(item.Attributes ?? [], JsonSerializerOptions.Web), NpgsqlDbType = NpgsqlDbType.Jsonb });
                    upsertCmd.Parameters.AddWithValue((object?)(imagesOnly ? imageHash : textHash) ?? DBNull.Value);
                    upsertCmd.Parameters.AddWithValue(embedding);
                    await upsertCmd.ExecuteNonQueryAsync(token);
                }
            }
        }
        finally
        {
            indexLock.Release();
        }

        var queryHalfVector = ToHalfVector(await generator.GenerateVectorAsync(query, cancellationToken: token));
        string column = imagesOnly ? "image_embedding" : "text_embedding";
        string searchSql = $"""
            SELECT identifier, 1 - ({column} <=> $2) AS score
            FROM catalog_entries
            WHERE source_key = $1 AND identifier = ANY($4) AND {column} IS NOT NULL
            ORDER BY {column} <=> $2
            LIMIT $3
            """;

        var hits = new List<CatalogHit>();
        await using (var conn = await dataSource.OpenConnectionAsync(token))
        await using (var searchCmd = new NpgsqlCommand(searchSql, conn))
        {
            searchCmd.Parameters.AddWithValue(sourceKey);
            searchCmd.Parameters.AddWithValue(queryHalfVector);
            searchCmd.Parameters.AddWithValue(top);
            searchCmd.Parameters.AddWithValue(catalog.Select(item => item.RecordId).ToArray());
            await using var reader = await searchCmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                string identifier = reader.GetString(0);
                double score = reader.IsDBNull(1) ? 0d : reader.GetDouble(1);
                if (indexById.TryGetValue(identifier, out int index))
                    hits.Add(new(catalog[index], index, score));
            }
        }
        return hits;
    }

    /// <summary>
    /// Queries PostgreSQL's pg_trgm GIN index (idx_catalog_search_trgm) for diacritic-insensitive fuzzy matches.
    /// Returns null when PostgreSQL is not configured so callers fall back cleanly to in-memory lexical scoring.
    /// </summary>
    public async Task<List<RankedCatalogHit>?> FindLexicalTrigramAsync(
        CatalogItem[] catalog, string query, int top, CancellationToken token, string? sourceKeyOverride = null)
    {
        if (database is null || catalog.Length == 0 || top <= 0 || string.IsNullOrWhiteSpace(query))
            return null;

        try
        {
            var dataSource = await database.GetDataSourceAsync(token);
            string sourceKey = !string.IsNullOrWhiteSpace(sourceKeyOverride)
                ? sourceKeyOverride.Trim()
                : SourceKeyFor(catalog);
            var byId = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in catalog)
                byId.TryAdd(item.RecordId, item);

            const string sql = """
                SELECT identifier,
                       similarity(
                           immutable_unaccent(lower(title || ' ' || category || ' ' || text_content)),
                           immutable_unaccent(lower($2))
                       ) AS score
                FROM catalog_entries
                WHERE source_key = $1
                  AND identifier = ANY($4)
                  AND (
                      immutable_unaccent(lower(title || ' ' || category || ' ' || text_content)) % immutable_unaccent(lower($2))
                      OR immutable_unaccent(lower(title || ' ' || category || ' ' || text_content)) LIKE '%' || immutable_unaccent(lower($2)) || '%'
                  )
                ORDER BY score DESC
                LIMIT $3
                """;

            var hits = new List<RankedCatalogHit>();
            await using var conn = await dataSource.OpenConnectionAsync(token);
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue(sourceKey);
            cmd.Parameters.AddWithValue(query.Trim());
            cmd.Parameters.AddWithValue(top);
            cmd.Parameters.AddWithValue(catalog.Select(item => item.RecordId).ToArray());

            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                string identifier = reader.GetString(0);
                double score = reader.IsDBNull(1) ? 0d : reader.GetDouble(1);
                if (byId.TryGetValue(identifier, out var item))
                    hits.Add(new(item, score));
            }
            return hits;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static HalfVector ToHalfVector(ReadOnlyMemory<float> vector)
    {
        var span = vector.Span;
        var halfs = new Half[span.Length];
        for (int i = 0; i < span.Length; i++) halfs[i] = (Half)span[i];
        return new HalfVector(halfs);
    }

    internal static string SourceKeyFor(CatalogItem[] catalog) =>
        Sha256Hex(string.Join("\n", catalog.Select(item => item.RecordId)));

    private static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public void Dispose()
    {
        vectors.Dispose();
        indexLock.Dispose();
    }

    internal static string? ImageSource(string? url) => PackagedImagePath(url) is { } path
        ? $"data:image/jpeg;base64,{Convert.ToBase64String(File.ReadAllBytes(path))}" : url;

    private static string? PackagedImagePath(string? url)
    {
        const string prefix = "/showroom-assets/";
        if (url is null || !url.StartsWith(prefix, StringComparison.Ordinal) || !url.EndsWith(".jpg", StringComparison.Ordinal)) return null;
        var name = url[prefix.Length..];
        if (name.Length <= 4 || !name[..^4].All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')) return null;
        return Path.Combine(AppContext.BaseDirectory, "showroom-assets", name);
    }

    public static CatalogSearch Create(HttpClient http, string key, PostgresDatabase? database = null) =>
        new(new ArkEmbeddingClient(http, key.Trim(),
            AppSettings.Get("Catalog:EmbeddingModel", "ARK_EMBEDDING_MODEL") ?? "skylark-embedding-vision-251215"), database);

    public static double ImageThreshold()
    {
        string value = AppSettings.Get("Catalog:ImageRelevanceThreshold", "AICHAT_IMAGE_RELEVANCE_THRESHOLD") ?? "0.45";
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold)
            && double.IsFinite(threshold) && threshold is >= 0 and <= 1) return threshold;
        throw new InvalidOperationException("Catalog:ImageRelevanceThreshold must be between 0 and 1.");
    }

    internal static bool IsValidContent(string? text, string? imageUrl) =>
        string.IsNullOrWhiteSpace(imageUrl) ? !string.IsNullOrWhiteSpace(text)
        : CatalogData.IsHttpUrl(imageUrl) || (PackagedImagePath(imageUrl) is { } path && File.Exists(path));
}

internal sealed class CatalogVector
{
    [VectorStoreKey]
    public int Index { get; set; }

    [VectorStoreVector(ArkEmbeddingClient.Dimensions, DistanceFunction = DistanceFunction.CosineSimilarity)]
    public ReadOnlyMemory<float> Vector { get; set; }
}

public sealed record CatalogHit(CatalogItem Record, int Index, double? Score);

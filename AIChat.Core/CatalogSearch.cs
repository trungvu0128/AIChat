using System.Globalization;
using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.VectorData;

namespace AIChat;

public sealed class CatalogSearch(IEmbeddingGenerator<EmbeddingInput, Embedding<float>> generator) : IDisposable
{
    // Only catalog inputs are retained. User questions and uploaded images are never cached.
    private readonly SemaphoreSlim indexLock = new(1);
    private readonly MemoryCache vectors = new(new MemoryCacheOptions { SizeLimit = 5_000 });

    public async Task<List<CatalogHit>> FindAsync(
        CatalogItem[] catalog, EmbeddingInput query, int top, bool imagesOnly, CancellationToken token)
    {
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
                ? input with { ImageUrl = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(image))) }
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

    public static CatalogSearch Create(HttpClient http, string key) =>
        new(new ArkEmbeddingClient(http, key.Trim(),
            AppSettings.Get("Catalog:EmbeddingModel", "ARK_EMBEDDING_MODEL") ?? "skylark-embedding-vision-251215"));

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

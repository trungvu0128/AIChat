using System.Globalization;
using System.Text.Json;
using CommunityToolkit.VectorData.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

namespace AIChat;

internal sealed class CatalogSearch(IEmbeddingGenerator<EmbeddingInput, Embedding<float>> generator)
{
    // Only catalog inputs are retained. User questions and uploaded images are never cached.
    private readonly SemaphoreSlim indexLock = new(1);
    private readonly Dictionary<EmbeddingInput, ReadOnlyMemory<float>> vectors = [];

    public async Task<List<VectorSearchResult<CatalogItem>>> FindAsync(
        CatalogItem[] catalog, EmbeddingInput query, int top, bool imagesOnly, CancellationToken token)
    {
        using var store = new InMemoryVectorStore();
        var collection = store.GetCollection<int, CatalogItem>("catalog");
        await collection.EnsureCollectionExistsAsync(token);
        await indexLock.WaitAsync(token);
        try
        {
            var inputs = catalog.Select(InputFor).ToHashSet();
            foreach (var stale in vectors.Keys.Where(key => !inputs.Contains(key)).ToArray()) vectors.Remove(stale);
            for (int i = 0; i < catalog.Length; i++)
            {
                CatalogItem item = catalog[i];
                if (imagesOnly && string.IsNullOrWhiteSpace(item.ImageUrl)) continue;
                var input = InputFor(item);
                if (!vectors.TryGetValue(input, out var vector))
                {
                    vector = await generator.GenerateVectorAsync(input, cancellationToken: token);
                    vectors.Add(input, vector);
                }
                await collection.UpsertAsync(new CatalogItem
                {
                    Key = i, Title = item.Title, Text = item.Text, ImageUrl = item.ImageUrl, Vector = vector
                }, token);
            }
        }
        finally { indexLock.Release(); }

        var queryVector = await generator.GenerateVectorAsync(query, cancellationToken: token);
        var results = new List<VectorSearchResult<CatalogItem>>();
        await foreach (var match in collection.SearchAsync(queryVector, top, cancellationToken: token))
            results.Add(match);
        return results;
    }

    private static EmbeddingInput InputFor(CatalogItem item) =>
        new(string.IsNullOrWhiteSpace(item.Text) ? item.Title : $"{item.Title}\n{item.Text}", item.ImageUrl);

    public static CatalogSearch Create(HttpClient http, string key) =>
        new(new ArkEmbeddingClient(http, key.Trim(),
            AppSettings.Get("Catalog:EmbeddingModel", "ARK_EMBEDDING_MODEL") ?? "skylark-embedding-vision-251215"));

    public static async Task<List<VectorSearchResult<CatalogItem>>> SearchAsync(
        string path, string apiKey, EmbeddingInput query, int top, CancellationToken token = default)
    {
        using var http = new HttpClient();
        return await Create(http, apiKey).FindAsync(await ReadCatalogAsync(path, token), query, top, false, token);
    }

    public static double ImageThreshold()
    {
        string value = AppSettings.Get("Catalog:ImageRelevanceThreshold", "AICHAT_IMAGE_RELEVANCE_THRESHOLD") ?? "0.45";
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold)
            && double.IsFinite(threshold) && threshold is >= 0 and <= 1) return threshold;
        throw new InvalidOperationException("Catalog:ImageRelevanceThreshold must be between 0 and 1.");
    }

    public static async Task<CatalogItem[]> ReadCatalogAsync(string path, CancellationToken token)
    {
        using var catalog = File.OpenRead(path);
        var items = await JsonSerializer.DeserializeAsync<CatalogItem[]>(catalog, JsonSerializerOptions.Web, token);
        if (items is null || items.Any(item =>
            item is null || string.IsNullOrWhiteSpace(item.Title) || !IsValidInput(item.Text, item.ImageUrl)))
            throw new InvalidDataException("Each catalog entry requires a title and text, an HTTP(S) imageUrl, or both.");
        return items;
    }

    public static bool IsValidInput(string? text, string? imageUrl) =>
        string.IsNullOrWhiteSpace(imageUrl) ? !string.IsNullOrWhiteSpace(text)
        : Uri.TryCreate(imageUrl, UriKind.Absolute, out Uri? uri) && uri.Scheme is "https" or "http" && uri.Host.Length > 0;
}

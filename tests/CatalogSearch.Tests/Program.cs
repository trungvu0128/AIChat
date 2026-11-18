using System.Collections.Concurrent;
using AIChat;
using Microsoft.Extensions.AI;

var generator = new CountingGenerator();
var index = new CatalogSearch(generator);
var forest = new CatalogItem { Title = "Forest hike", Text = "Woodland" };
var tower = new CatalogItem { Title = "Tower", ImageUrl = "https://example.com/tower.png" };
CatalogItem[] records = [forest, tower];
var query = new EmbeddingInput("question", null);

var requests = Enumerable.Range(0, 4).Select(_ => index.FindAsync(records, query, 2, false, default));
await Task.WhenAll(requests);
Check(generator.Calls[new("Forest hike\nWoodland", null)] == 1 && generator.Calls[new("Tower", tower.ImageUrl)] == 1,
    "Concurrent lookups must share catalog embeddings.");
Check(generator.Calls[query] == 4, "User queries must be embedded per request.");
var images = await index.FindAsync(records, new(null, "pasted image"), 2, true, default);
Check(images.Count == 1 && images[0].Record.Title == "Tower", "Image lookup must exclude text-only items.");
forest.Text = "New description";
var update = new EmbeddingInput("Forest hike\nNew description", null);
generator.FailOnce = update;
try
{
    await index.FindAsync(records, query, 2, false, default);
    throw new Exception("Expected an embedding failure.");
}
catch (HttpRequestException) { }
var retry = await index.FindAsync([forest], query, 2, false, default);
Check(generator.Calls[update] == 2 && retry.Count == 1 && retry[0].Record.Text == forest.Text,
    "A failed edit must be retried and removed items must disappear.");
Console.WriteLine("Catalog cache, image filtering, invalidation and retry passed.");

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class CountingGenerator : IEmbeddingGenerator<EmbeddingInput, Embedding<float>>
{
    public ConcurrentDictionary<EmbeddingInput, int> Calls { get; } = new();
    public EmbeddingInput? FailOnce { get; set; }
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<EmbeddingInput> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var input in values)
        {
            await Task.Yield();
            Calls.AddOrUpdate(input, 1, (_, count) => count + 1);
            if (input == FailOnce)
            {
                FailOnce = null;
                throw new HttpRequestException();
            }
            var vector = new float[ArkEmbeddingClient.Dimensions];
            vector[0] = 1;
            result.Add(new Embedding<float>(vector));
        }
        return result;
    }

    public object? GetService(Type type, object? key = null) => null;
    public void Dispose() { }
}

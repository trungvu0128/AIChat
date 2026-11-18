using System.Text.Json.Serialization;
using Microsoft.Extensions.VectorData;

namespace AIChat;

internal sealed class CatalogItem
{
    [JsonIgnore]
    [VectorStoreKey]
    public int Key { get; set; }

    [VectorStoreData]
    public string? Title { get; set; }

    [VectorStoreData]
    public string? Text { get; set; }

    [VectorStoreData]
    public string? ImageUrl { get; set; }

    [JsonIgnore]
    [VectorStoreVector(ArkEmbeddingClient.Dimensions, DistanceFunction = DistanceFunction.CosineSimilarity)]
    public ReadOnlyMemory<float> Vector { get; set; }
}

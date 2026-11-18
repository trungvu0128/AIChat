using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace AIChat;

internal sealed record EmbeddingInput(string? Text, string? ImageUrl);

internal sealed class ArkEmbeddingClient(HttpClient httpClient, string apiKey, string model)
    : IEmbeddingGenerator<EmbeddingInput, Embedding<float>>
{
    private const string Endpoint = "https://ark.ap-southeast.bytepluses.com/api/v3/embeddings/multimodal";
    public const int Dimensions = 2048;

    private readonly EmbeddingGeneratorMetadata metadata = new("BytePlus ModelArk", new Uri(Endpoint), model, Dimensions);

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<EmbeddingInput> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var embeddings = new GeneratedEmbeddings<Embedding<float>>();
        foreach (EmbeddingInput value in values)
        {
            // ModelArk returns one vector for the entire input array.
            embeddings.Add(new Embedding<float>(await EmbedAsync(
                value, options?.ModelId ?? model, options?.Dimensions ?? Dimensions, cancellationToken)));
        }

        return embeddings;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        return serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? metadata
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this
            : null;
    }

    // The caller owns the shared HTTP client.
    public void Dispose() { }

    private async Task<float[]> EmbedAsync(
        EmbeddingInput value, string modelId, int dimensions, CancellationToken cancellationToken)
    {
        var input = new List<object>();
        if (!string.IsNullOrWhiteSpace(value.Text))
        {
            input.Add(new { type = "text", text = value.Text });
        }

        if (!string.IsNullOrWhiteSpace(value.ImageUrl))
        {
            input.Add(new { type = "image_url", image_url = new { url = value.ImageUrl } });
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { model = modelId, input, dimensions, encoding_format = "float" })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(cancellationToken);
        if (payload?.Data?.Embedding is not { } embedding || embedding.Length != dimensions
            || embedding.Any(value => !float.IsFinite(value)) || embedding.All(value => value == 0))
        {
            throw new InvalidDataException($"ModelArk did not return a valid {dimensions}-dimensional embedding.");
        }

        return embedding;
    }

    private sealed record EmbeddingResponse([property: JsonPropertyName("data")] EmbeddingData? Data);
    private sealed record EmbeddingData([property: JsonPropertyName("embedding")] float[]? Embedding);
}

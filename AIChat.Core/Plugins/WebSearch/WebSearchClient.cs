using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIChat;

public sealed record WebSearchResult(
    string Title,
    string Url,
    string? Snippet,
    string? PublishedAt = null,
    double? Score = null,
    string? ImageUrl = null);

public sealed record WebSearchResponse(string? Provider, string Query, WebSearchResult[] Results, string? Answer = null);

public interface IWebSearchClient
{
    Task<WebSearchResponse> SearchAsync(string query, int maxResults, string searchType, CancellationToken cancellationToken);
}

public sealed class GatewayWebSearchClient(
    HttpClient httpClient,
    Uri endpoint,
    string apiKey,
    string model = "tavily",
    string defaultSearchType = "web",
    TimeSpan? timeout = null,
    IWebImageExtractor? imageExtractor = null,
    string? langSearchApiKey = null,
    Uri? langSearchEndpoint = null) : IWebSearchClient, IDisposable
{
    private static readonly Uri DefaultLangSearchEndpoint = new("https://api.langsearch.com/v1/web-search");
    private readonly TimeSpan requestTimeout = timeout ?? TimeSpan.FromSeconds(8);

    public string Model => string.IsNullOrWhiteSpace(langSearchApiKey) ? model : "langsearch";
    public Uri Endpoint => endpoint;

    public async Task<WebSearchResponse> SearchAsync(string query, int maxResults, string searchType, CancellationToken cancellationToken)
    {
        int clampedMax = Math.Clamp(maxResults, 1, 3);
        string effectiveType = string.Equals(searchType?.Trim(), "news", StringComparison.OrdinalIgnoreCase)
            ? "news"
            : string.Equals(defaultSearchType, "news", StringComparison.OrdinalIgnoreCase) ? "news" : "web";

        if (!string.IsNullOrWhiteSpace(langSearchApiKey))
        {
            try
            {
                var langSearchResponse = await SearchLangSearchAsync(query, clampedMax, effectiveType, cancellationToken);
                if (langSearchResponse.Results.Length > 0)
                    return langSearchResponse;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
            {
                // Fall back to the configured gateway search (Tavily) when LangSearch fails or times out.
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(requestTimeout);

        object payloadBody = string.Equals(effectiveType, "news", StringComparison.OrdinalIgnoreCase)
            ? new { model, query, search_type = effectiveType, max_results = clampedMax, days = 7 }
            : new { model, query, search_type = effectiveType, max_results = clampedMax };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(payloadBody)
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await httpClient.SendAsync(request, linked.Token);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<GatewaySearchPayload>(linked.Token)
            ?? throw new InvalidDataException("Gateway returned an empty search payload.");

        string?[] topImages = ParseTopImages(payload.Images);
        int topIndex = 0;

        var results = (payload.Results ?? [])
            .Where(item => item is not null
                && !string.IsNullOrWhiteSpace(item.Title)
                && !string.IsNullOrWhiteSpace(item.Url)
                && CatalogData.IsHttpUrl(item.Url.Trim()))
            .Take(clampedMax)
            .Select(item =>
            {
                string? rawSnippet = CatalogData.Clean(item.Snippet) ?? CatalogData.Clean(item.Content);
                string? snippet = rawSnippet is null ? null : ClampRunes(rawSnippet, 600);
                string? imageUrl = CatalogData.Clean(item.Metadata?.ImageUrl);
                if (imageUrl is null || !CatalogData.IsHttpUrl(imageUrl))
                {
                    imageUrl = topIndex < topImages.Length ? topImages[topIndex++] : null;
                }
                return new WebSearchResult(
                    item.Title!.Trim(),
                    item.Url!.Trim(),
                    snippet,
                    CatalogData.Clean(item.PublishedAt),
                    item.Score,
                    imageUrl);
            })
            .ToArray();

        if (imageExtractor is not null && results.Any(item => item.ImageUrl is null))
        {
            results = await EnrichImagesAsync(results, cancellationToken);
        }

        return new WebSearchResponse(
            CatalogData.Clean(payload.Provider) ?? model,
            CatalogData.Clean(payload.Query) ?? query,
            results,
            CatalogData.Clean(payload.Answer) is { } ans ? ClampRunes(ans, 800) : null);
    }

    private async Task<WebSearchResult[]> EnrichImagesAsync(WebSearchResult[] results, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1500));

        var enriched = results.ToArray();
        var tasks = new List<Task>();
        int count = 0;
        for (int i = 0; i < enriched.Length && count < 2; i++)
        {
            if (enriched[i].ImageUrl is not null) continue;
            int index = i;
            count++;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    if (await imageExtractor!.ExtractAsync(enriched[index].Url, budget.Token) is { } extracted)
                        enriched[index] = enriched[index] with { ImageUrl = extracted };
                }
                catch
                {
                    // Individual page extraction errors should never fail web search.
                }
            }, budget.Token));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {
            // Budget cancellation or individual failures are safely ignored.
        }
        return enriched;
    }

    private static string?[] ParseTopImages(JsonElement[]? rawImages)
    {
        if (rawImages is null || rawImages.Length == 0) return [];
        var list = new List<string?>(rawImages.Length);
        foreach (var element in rawImages)
        {
            string? url = element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : element.ValueKind == JsonValueKind.Object && element.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString()
                    : null;
            url = CatalogData.Clean(url);
            if (url is not null && CatalogData.IsHttpUrl(url)) list.Add(url);
        }
        return list.ToArray();
    }

    private async Task<WebSearchResponse> SearchLangSearchAsync(string query, int clampedMax, string effectiveType, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(requestTimeout);

        Uri targetEndpoint = langSearchEndpoint ?? DefaultLangSearchEndpoint;
        int requestCount = Math.Clamp(clampedMax * 3, 5, 10);
        var body = new { query, count = requestCount, freshness = "noLimit", summary = true };

        using var request = new HttpRequestMessage(HttpMethod.Post, targetEndpoint)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", langSearchApiKey!.Trim());

        using var response = await httpClient.SendAsync(request, linked.Token);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<LangSearchPayload>(linked.Token)
            ?? throw new InvalidDataException("LangSearch returned an empty search payload.");
        if (payload.Code is not null and not 200)
            throw new InvalidDataException($"LangSearch returned error code {payload.Code}.");

        var validItems = (payload.Data?.WebPages?.Value ?? [])
            .Where(item => item is not null
                && !string.IsNullOrWhiteSpace(item.Name)
                && !string.IsNullOrWhiteSpace(item.Url)
                && CatalogData.IsHttpUrl(item.Url.Trim()))
            .Select(item =>
            {
                string? rawSnippet = CatalogData.Clean(item.Summary)
                    ?? CatalogData.Clean(item.Text)
                    ?? CatalogData.Clean(item.Snippet);
                string? snippet = rawSnippet is null ? null : ClampRunes(rawSnippet, 600);
                return new WebSearchResult(
                    item.Name!.Trim(),
                    item.Url!.Trim(),
                    snippet,
                    CatalogData.Clean(item.DatePublished));
            })
            .ToArray();

        var results = DedupeByDomain(validItems, clampedMax);

        if (imageExtractor is not null && results.Any(item => item.ImageUrl is null))
        {
            results = await EnrichImagesAsync(results, cancellationToken);
        }

        return new WebSearchResponse("langsearch", query, results);
    }

    private static WebSearchResult[] DedupeByDomain(WebSearchResult[] items, int maxResults)
    {
        if (items.Length <= 1) return items.Take(maxResults).ToArray();

        var selected = new List<WebSearchResult>(maxResults);
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overflow = new List<WebSearchResult>();

        foreach (var item in items)
        {
            string host = Uri.TryCreate(item.Url, UriKind.Absolute, out var uri)
                ? (uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host)
                : item.Url;

            if (seenHosts.Add(host))
            {
                selected.Add(item);
                if (selected.Count >= maxResults)
                    return selected.ToArray();
            }
            else
            {
                overflow.Add(item);
            }
        }

        foreach (var item in overflow)
        {
            selected.Add(item);
            if (selected.Count >= maxResults)
                break;
        }

        return selected.ToArray();
    }

    private sealed record LangSearchPayload(
        [property: JsonPropertyName("code"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] int? Code,
        [property: JsonPropertyName("data")] LangSearchData? Data);

    private sealed record LangSearchData(
        [property: JsonPropertyName("webPages")] LangSearchWebPages? WebPages);

    private sealed record LangSearchWebPages(
        [property: JsonPropertyName("value")] LangSearchWebPageItem[]? Value);

    private sealed record LangSearchWebPageItem(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("snippet")] string? Snippet,
        [property: JsonPropertyName("summary")] string? Summary,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("datePublished")] string? DatePublished);

    public static GatewayWebSearchClient? TryCreate(HttpClient httpClient)
    {
        if (string.Equals(AppSettings.Get("WebSearch:Enabled", "AICHAT_WEB_SEARCH_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
            return null;

        string? configuredEndpoint = AppSettings.Get("WebSearch:Endpoint", "AICHAT_WEB_SEARCH_ENDPOINT");
        Uri endpoint = !string.IsNullOrWhiteSpace(configuredEndpoint)
            ? new Uri(configuredEndpoint.Trim())
            : new Uri(ChatClientFactory.Endpoint.ToString().TrimEnd('/') + "/search");

        string model = CatalogData.Clean(AppSettings.Get("WebSearch:Model", "AICHAT_WEB_SEARCH_MODEL")) ?? "tavily";
        string searchType = CatalogData.Clean(AppSettings.Get("WebSearch:SearchType", "AICHAT_WEB_SEARCH_TYPE")) ?? "web";
        string apiKey = AppSettings.Get("WebSearch:ApiKey", "AICHAT_WEB_SEARCH_API_KEY")
            ?? AppSettings.Get("Chat:ApiKey", "AICHAT_API_KEY", "OpenAIKey")
            ?? "local";

        string timeoutRaw = AppSettings.Get("WebSearch:TimeoutSeconds", "AICHAT_WEB_SEARCH_TIMEOUT_SECONDS") ?? "8";
        if (!int.TryParse(timeoutRaw, out int timeoutSeconds) || timeoutSeconds is < 1 or > 60)
            throw new InvalidOperationException("WebSearch:TimeoutSeconds must be between 1 and 60.");

        bool enrichImages = !string.Equals(AppSettings.Get("WebSearch:EnrichImages", "AICHAT_WEB_SEARCH_ENRICH_IMAGES"),
            "false", StringComparison.OrdinalIgnoreCase);

        string? langSearchApiKey = CatalogData.Clean(AppSettings.Get("WebSearch:LangSearchApiKey", "AICHAT_LANGSEARCH_API_KEY"));
        string? configuredLangSearchEndpoint = AppSettings.Get("WebSearch:LangSearchEndpoint", "AICHAT_LANGSEARCH_ENDPOINT");
        Uri? langSearchEndpoint = !string.IsNullOrWhiteSpace(configuredLangSearchEndpoint)
            ? new Uri(configuredLangSearchEndpoint.Trim())
            : null;

        return new GatewayWebSearchClient(
            httpClient,
            endpoint,
            apiKey.Trim(),
            model,
            searchType,
            TimeSpan.FromSeconds(timeoutSeconds),
            enrichImages ? new WebPageImageExtractor() : null,
            langSearchApiKey,
            langSearchEndpoint);
    }

    public void Dispose()
    {
        (imageExtractor as IDisposable)?.Dispose();
    }

    private static string ClampRunes(string text, int maxRunes) =>
        string.Concat(text.EnumerateRunes().Take(maxRunes).Select(rune => rune.ToString()));

    private sealed record GatewaySearchPayload(
        [property: JsonPropertyName("provider")] string? Provider,
        [property: JsonPropertyName("query")] string? Query,
        [property: JsonPropertyName("answer")] string? Answer,
        [property: JsonPropertyName("results")] GatewaySearchItem[]? Results,
        [property: JsonPropertyName("images")] JsonElement[]? Images = null);

    private sealed record GatewaySearchItem(
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("snippet")] string? Snippet,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("published_at")] string? PublishedAt,
        [property: JsonPropertyName("score")] double? Score,
        [property: JsonPropertyName("metadata")] GatewaySearchMetadata? Metadata = null);

    private sealed record GatewaySearchMetadata(
        [property: JsonPropertyName("image_url")] string? ImageUrl);
}

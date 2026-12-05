using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed class WebSearchPlugin(IWebSearchClient client, ILogger logger, Func<string, Task>? onStatus = null) : IChatPlugin
{
    public const int ContextReserve = 2_048;
    public const int MaxCallsPerTurn = 2;
    string IChatPlugin.Name => "web_search";
    int IChatPlugin.ContextReserve => ContextReserve;
    private readonly Dictionary<string, CatalogSource> sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CatalogImage> images = [];
    private int callCount;

    public IReadOnlyCollection<CatalogSource> Sources => sources.Values;
    public IReadOnlyList<CatalogImage> Images => images;
    public string? Fallback { get; private set; }

    public IList<AITool> Tools() =>
    [
        AIFunctionFactory.Create(SearchWeb, "Web-SearchWeb"),
        AIFunctionFactory.Create(GetCryptoPrice, "Web-GetCryptoPrice")
    ];

    [Description("Get the real-time market price (USD) and 24h change of a cryptocurrency such as BTC, ETH, SOL, BNB, XRP, DOGE.")]
    public async Task<JsonElement> GetCryptoPrice(
        string symbol = "BTC",
        CancellationToken cancellationToken = default)
    {
        string cleanSymbol = new string((symbol ?? "BTC").Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (cleanSymbol.Length is 0 or > 12)
            return JsonSerializer.SerializeToElement(new { status = "invalid_symbol" }, JsonSerializerOptions.Web);

        string pair = cleanSymbol.EndsWith("USDT", StringComparison.Ordinal) ? cleanSymbol : $"{cleanSymbol}USDT";
        if (onStatus is not null)
            await onStatus($"Đang lấy giá {cleanSymbol} trực tiếp…");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var res = await http.GetAsync($"https://api.binance.com/api/v3/ticker/24hr?symbol={pair}", cancellationToken);
            if (!res.IsSuccessStatusCode)
            {
                return JsonSerializer.SerializeToElement(new { status = "unavailable", symbol = cleanSymbol }, JsonSerializerOptions.Web);
            }
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = doc.RootElement;
            string? lastPrice = root.TryGetProperty("lastPrice", out var lp) ? lp.GetString() : null;
            string? changePct = root.TryGetProperty("priceChangePercent", out var cp) ? cp.GetString() : null;
            string? high24h = root.TryGetProperty("highPrice", out var hp) ? hp.GetString() : null;
            string? low24h = root.TryGetProperty("lowPrice", out var lowp) ? lowp.GetString() : null;
            sources.TryAdd($"crypto:{pair}", new($"crypto:{pair}", "web", $"Binance {pair}", $"https://www.binance.com/en/trade/{cleanSymbol}_USDT"));
            return JsonSerializer.SerializeToElement(new
            {
                status = "ok",
                source = "Binance Spot (real-time)",
                symbol = cleanSymbol,
                pair,
                priceUsd = decimal.TryParse(lastPrice, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pDec) ? Math.Round(pDec, 2) : (decimal?)null,
                change24hPercent = changePct,
                high24h,
                low24h,
                fetchedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            }, JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Crypto price lookup failed ({Type}).", ex.GetType().Name);
            return JsonSerializer.SerializeToElement(new { status = "unavailable", symbol = cleanSymbol }, JsonSerializerOptions.Web);
        }
    }

    [Description("Search the public web for up-to-date news, facts, or external information not in the local catalog. Use a short, clear search query.")]
    public async Task<JsonElement> SearchWeb(
        string query,
        int maxResults = 3,
        [Description("Search type: web or news.")] string searchType = "web",
        CancellationToken cancellationToken = default)
    {
        query = CatalogData.Clean(query) ?? "";
        if (query.Length is 0 or > 300)
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "invalid_query",
                message = "Query must be nonempty and at most 300 characters."
            }, JsonSerializerOptions.Web);
        }

        int limit = Math.Clamp(maxResults, 1, 3);
        string type = string.Equals(searchType?.Trim(), "news", StringComparison.OrdinalIgnoreCase)
            || IsTimeSensitiveQuery(query)
            ? "news"
            : "web";

        if (Interlocked.Increment(ref callCount) > MaxCallsPerTurn)
        {
            return JsonSerializer.SerializeToElement(new
            {
                status = "limit_reached",
                message = "Web search limit reached for this turn. Answer the user directly using existing information or state that no verified result was found."
            }, JsonSerializerOptions.Web);
        }

        if (onStatus is not null)
            await onStatus($"Đang tìm trên web “{Excerpt(query, 36)}”…");

        var elapsed = Stopwatch.StartNew();
        try
        {
            var response = await client.SearchAsync(query, limit, type, cancellationToken);
            foreach (var item in response.Results)
            {
                if (sources.Count < 15)
                    sources.TryAdd($"web:{item.Url}", new($"web:{item.Url}", "web", item.Title, item.Url));
                if (!string.IsNullOrWhiteSpace(item.ImageUrl)
                    && images.Count < 12
                    && !images.Any(existing => string.Equals(existing.Url, item.ImageUrl, StringComparison.OrdinalIgnoreCase)))
                {
                    images.Add(new(item.Title, item.ImageUrl, item.Url));
                }
            }

            Fallback = response.Results.Length == 0
                ? "Không tìm thấy kết quả phù hợp trên web."
                : $"Kết quả tìm trên web cho “{response.Query}”:\n\n"
                    + string.Join("\n", response.Results.Take(3).Select(item => $"- **{item.Title}** ({item.Url})"));

            return JsonSerializer.SerializeToElement(new
            {
                status = response.Results.Length == 0 ? "no_match" : "ok",
                provider = response.Provider,
                query = response.Query,
                answer = response.Answer,
                total = response.Results.Length,
                results = response.Results.Select(item => new
                {
                    title = item.Title,
                    url = item.Url,
                    hasImage = !string.IsNullOrWhiteSpace(item.ImageUrl),
                    snippet = item.Snippet,
                    publishedAt = item.PublishedAt
                })
            }, JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or JsonException or InvalidDataException or OperationCanceledException)
        {
            logger.LogWarning("Web search failed ({Type}).", ex.GetType().Name);
            Fallback = "Tìm kiếm web tạm thời chưa trả kết quả.";
            return JsonSerializer.SerializeToElement(new
            {
                status = "unavailable",
                message = "Tìm kiếm web tạm thời chưa trả kết quả."
            }, JsonSerializerOptions.Web);
        }
        finally
        {
            logger.LogInformation("Web search took {ElapsedMs} ms.", elapsed.ElapsedMilliseconds);
        }
    }

    private static bool IsTimeSensitiveQuery(string query)
    {
        string lower = query.ToLowerInvariant();
        return lower.Contains("hôm nay") || lower.Contains("hom nay")
            || lower.Contains("hiện tại") || lower.Contains("hien tai")
            || lower.Contains("bây giờ") || lower.Contains("bay gio")
            || lower.Contains("mới nhất") || lower.Contains("moi nhat")
            || lower.Contains("today") || lower.Contains("latest") || lower.Contains("current")
            || lower.Contains("news") || lower.Contains("price");
    }

    private static string Excerpt(string text, int maxRunes) =>
        string.Concat(text.EnumerateRunes().Take(maxRunes).Select(rune => rune.ToString()));
}

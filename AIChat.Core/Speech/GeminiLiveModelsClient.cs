using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AIChat;

public sealed class GeminiLiveModelsClient
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient httpClient;
    private readonly GeminiLiveOptions options;
    private readonly ILogger<GeminiLiveModelsClient>? logger;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly SemaphoreSlim refreshLock = new(1, 1);

    private IReadOnlyList<GeminiLiveModelOption>? cachedModels;
    private DateTimeOffset cachedAt;

    public GeminiLiveModelsClient(
        HttpClient httpClient,
        GeminiLiveOptions options,
        ILogger<GeminiLiveModelsClient>? logger = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        this.httpClient = httpClient;
        this.options = options;
        this.logger = logger;
        this.utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<GeminiLiveModelOption>> ListModelsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return GeminiLiveOptions.PresetModels;

        DateTimeOffset now = utcNow();
        if (!forceRefresh && cachedModels is { Count: > 0 } && now - cachedAt < CacheTtl)
            return cachedModels;

        await refreshLock.WaitAsync(cancellationToken);
        try
        {
            now = utcNow();
            if (!forceRefresh && cachedModels is { Count: > 0 } && now - cachedAt < CacheTtl)
                return cachedModels;

            IReadOnlyList<GeminiLiveModelOption> fetched = await FetchLiveModelsAsync(cancellationToken);
            if (fetched.Count > 0)
            {
                cachedModels = fetched;
                cachedAt = now;
                return fetched;
            }
            return cachedModels ?? GeminiLiveOptions.PresetModels;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<IReadOnlyList<GeminiLiveModelOption>> FetchLiveModelsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(RequestTimeout);

            string url = $"{options.ModelsEndpoint}?key={Uri.EscapeDataString(options.ApiKey!)}&pageSize=100";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await httpClient.SendAsync(request, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("Gemini models endpoint returned HTTP {Status}.", (int)response.StatusCode);
                return GeminiLiveOptions.PresetModels;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token);
            return ParseAndMergeModels(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            logger?.LogWarning("Failed to fetch Gemini Live models: {Message}",
                GeminiLiveOptions.SanitizeErrorMessage(ex.Message, options.ApiKey));
            return GeminiLiveOptions.PresetModels;
        }
    }

    internal static IReadOnlyList<GeminiLiveModelOption> ParseAndMergeModels(JsonElement root)
    {
        var presetById = GeminiLiveOptions.PresetModels.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var discovered = new List<GeminiLiveModelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in modelsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!SupportsBidiGenerateContent(item)) continue;

                string? rawName = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                string? id = GeminiLiveOptions.NormalizeModelId(rawName);
                if (!GeminiLiveOptions.IsValidModelId(id) || !seen.Add(id!)) continue;

                presetById.TryGetValue(id!, out var preset);
                string displayName = item.TryGetProperty("displayName", out var dnEl) && dnEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(dnEl.GetString())
                        ? dnEl.GetString()!.Trim()
                        : (preset?.DisplayName ?? id!);
                string description = preset?.Description
                    ?? (item.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(descEl.GetString())
                            ? Truncate(descEl.GetString()!.Trim(), 160)
                            : "Model hỗ trợ Google Gemini Live API (bidiGenerateContent)");

                discovered.Add(new GeminiLiveModelOption(id!, displayName, description, IsPreset: preset is not null));
            }
        }

        // Keep preset models available in case discovery omits a newly rolled-out alias.
        var merged = new List<GeminiLiveModelOption>(discovered.Count + GeminiLiveOptions.PresetModels.Count);
        foreach (var preset in GeminiLiveOptions.PresetModels)
        {
            var found = discovered.FirstOrDefault(m => string.Equals(m.Id, preset.Id, StringComparison.OrdinalIgnoreCase));
            merged.Add(found ?? preset);
        }
        foreach (var item in discovered)
        {
            if (!presetById.ContainsKey(item.Id))
                merged.Add(item);
        }

        return merged;
    }

    private static bool SupportsBidiGenerateContent(JsonElement model)
    {
        if (!model.TryGetProperty("supportedGenerationMethods", out var methods) || methods.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var method in methods.EnumerateArray())
        {
            if (method.ValueKind == JsonValueKind.String
                && string.Equals(method.GetString(), "bidiGenerateContent", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..(maxLen - 1)].TrimEnd() + "…";
}

using System.Collections.Concurrent;

namespace AIChat;

// Callers treat loaded records as read-only. Paths come from server configuration.
public sealed class CatalogStore : IDisposable
{
    private readonly ConcurrentDictionary<string, Snapshot> snapshots = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim reload = new(1);

    public async Task<CatalogData> ReadAsync(string path, CancellationToken token)
    {
        var stamp = Stamp.Read(path);
        if (snapshots.TryGetValue(path, out var existing) && existing.Stamp == stamp) return existing.Data;

        await reload.WaitAsync(token);
        try
        {
            stamp = Stamp.Read(path);
            if (snapshots.TryGetValue(path, out existing) && existing.Stamp == stamp) return existing.Data;
            var data = await CatalogData.ReadAsync(path, token);
            if (stamp == Stamp.Read(path)) snapshots[path] = new(stamp, data);
            return data;
        }
        finally { reload.Release(); }
    }

    public void Dispose() => reload.Dispose();

    private sealed record Snapshot(Stamp Stamp, CatalogData Data);
    private readonly record struct Stamp(long Length, DateTime LastWriteTime)
    {
        public static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            return new(file.Length, file.LastWriteTimeUtc);
        }
    }
}

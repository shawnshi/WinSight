using System.Text.Json;
using WinSight.Core;

namespace WinSight.Infrastructure.Search;

/// <summary>
/// Local-only JSON sidecar storing per-file opening/navigation frequency with exponential 14-day half-life decay.
/// Kept outside index.sqlite so Schema6 allowedTables stays untouched across installed versions.
/// </summary>
public sealed class SearchFrecencyStore : ISearchFrecencyStore, IDisposable
{
    internal static Action<string, Exception>? OnWarning { get; set; }
    private const double HalfLifeDays = 14.0;
    private const int DefaultCapacity = 2048;
    private const int MaxQueryHintsPerFile = 8;

    private readonly string? path;
    private readonly int capacity;
    private readonly bool deferredSave;
    private readonly object gate = new();
    private readonly Dictionary<string, FrecencyEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private Timer? flushTimer;
    private bool dirty;
    private bool disposed;

    public sealed class FrecencyEntry
    {
        public double Score { get; set; }
        public long LastUtcTicks { get; set; }
        public int Count { get; set; }
        public Dictionary<string, double>? QueryHints { get; set; }
    }

    public SearchFrecencyStore(string? path = null, int capacity = DefaultCapacity, bool deferredSave = false)
    {
        this.path = path;
        this.capacity = Math.Max(16, capacity);
        this.deferredSave = deferredSave;
        Load();
    }

    public static string FileIn(string dataDirectory) => Path.Combine(dataDirectory, "search-frecency.json");

    public void RecordInteraction(string path, string? query = null, double weight = 1.0)
        => RecordInteractionAt(path, query, weight, DateTimeOffset.UtcNow);

    internal void RecordInteractionAt(string filePath, string? query, double weight, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var canonical = CanonicalPath(filePath);
        double clampedWeight = Math.Clamp(weight, 0.1, 3.0);
        var normQuery = NormalizeHint(query);

        lock (gate)
        {
            if (!entries.TryGetValue(canonical, out var entry))
            {
                entry = new FrecencyEntry { LastUtcTicks = nowUtc.UtcTicks };
                entries[canonical] = entry;
            }
            else
            {
                double decayed = DecayScore(entry.Score, entry.LastUtcTicks, nowUtc.UtcTicks);
                entry.Score = decayed;
                if (entry.QueryHints is not null)
                {
                    var keys = entry.QueryHints.Keys.ToArray();
                    foreach (var k in keys)
                        entry.QueryHints[k] = DecayScore(entry.QueryHints[k], entry.LastUtcTicks, nowUtc.UtcTicks);
                }
            }

            entry.Score += clampedWeight;
            entry.Count++;
            entry.LastUtcTicks = nowUtc.UtcTicks;

            if (normQuery is not null)
            {
                entry.QueryHints ??= new Dictionary<string, double>(StringComparer.Ordinal);
                entry.QueryHints[normQuery] = entry.QueryHints.GetValueOrDefault(normQuery) + clampedWeight;
                while (entry.QueryHints.Count > MaxQueryHintsPerFile)
                {
                    string weakestKey = string.Empty;
                    double weakestVal = double.MaxValue;
                    foreach (var kv in entry.QueryHints)
                    {
                        if (kv.Value < weakestVal)
                        {
                            weakestVal = kv.Value;
                            weakestKey = kv.Key;
                        }
                    }
                    if (!string.IsNullOrEmpty(weakestKey)) entry.QueryHints.Remove(weakestKey);
                    else break;
                }
            }

            if (entries.Count > capacity)
                EvictLowestLocked(nowUtc.UtcTicks);

            if (deferredSave)
            {
                dirty = true;
                flushTimer ??= new Timer(_ => Flush(), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
                flushTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
            }
            else
            {
                SaveLocked();
            }
        }
    }

    public void Flush()
    {
        lock (gate)
        {
            if (!dirty) return;
            dirty = false;
            SaveLocked();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            flushTimer?.Dispose();
            flushTimer = null;
            if (dirty)
            {
                dirty = false;
                SaveLocked();
            }
        }
    }

    public double GetBoost(string path, string? query = null, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0.0;
        var canonical = CanonicalPath(path);
        var nowTicks = (nowUtc ?? DateTimeOffset.UtcNow).UtcTicks;
        var normQuery = NormalizeHint(query);

        lock (gate)
        {
            if (!entries.TryGetValue(canonical, out var entry) || entry.Score <= 0)
                return 0.0;

            double decayed = DecayScore(entry.Score, entry.LastUtcTicks, nowTicks);
            if (decayed < 1e-4) return 0.0;

            double hintBonus = 0.0;
            if (normQuery is not null && entry.QueryHints is { Count: > 0 })
            {
                if (entry.QueryHints.TryGetValue(normQuery, out var exactHint))
                {
                    hintBonus = 0.6 * DecayScore(exactHint, entry.LastUtcTicks, nowTicks);
                }
                else
                {
                    var queryTokens = new HashSet<string>(SearchText.Words(normQuery), StringComparer.Ordinal);
                    double bestOverlap = 0.0;
                    foreach (var kv in entry.QueryHints)
                    {
                        if (queryTokens.Count == 0) break;
                        var hintTokens = SearchText.Words(kv.Key);
                        if (hintTokens.Length == 0) continue;
                        int intersect = 0;
                        foreach (var ht in hintTokens)
                            if (queryTokens.Contains(ht)) intersect++;
                        int union = queryTokens.Count + hintTokens.Length - intersect;
                        if (union > 0 && (double)intersect / union >= 0.5)
                        {
                            double sub = DecayScore(kv.Value, entry.LastUtcTicks, nowTicks);
                            if (sub > bestOverlap) bestOverlap = sub;
                        }
                    }
                    hintBonus = 0.35 * bestOverlap;
                }
            }

            double effective = decayed + hintBonus;
            return Math.Clamp(1.0 - Math.Exp(-effective / 3.0), 0.0, 0.9999);
        }
    }

    private static double DecayScore(double score, long lastUtcTicks, long nowUtcTicks)
    {
        if (score <= 0) return 0.0;
        double ageDays = Math.Max(0.0, (nowUtcTicks - lastUtcTicks) / (double)TimeSpan.TicksPerDay);
        return ageDays <= 0 ? score : score * Math.Pow(0.5, ageDays / HalfLifeDays);
    }

    private static string CanonicalPath(string filePath)
    {
        try
        {
            return Path.IsPathFullyQualified(filePath)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(filePath))
                : filePath.Trim();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return filePath.Trim();
        }
    }

    private static string? NormalizeHint(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var norm = SearchText.Normalize(query.Trim()).ToLowerInvariant();
        if (norm.Length < 2) return null;
        return norm.Length > 64 ? norm[..64] : norm;
    }

    private void EvictLowestLocked(long nowTicks)
    {
        while (entries.Count > capacity)
        {
            string? victim = null;
            double lowest = double.MaxValue;
            foreach (var kv in entries)
            {
                double val = DecayScore(kv.Value.Score, kv.Value.LastUtcTicks, nowTicks);
                if (val < lowest)
                {
                    lowest = val;
                    victim = kv.Key;
                }
            }
            if (victim is null) break;
            entries.Remove(victim);
        }
    }

    private void Load()
    {
        if (path is null || !File.Exists(path)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, FrecencyEntry>>(File.ReadAllText(path));
            if (loaded is null) return;
            foreach (var kv in loaded.Take(capacity))
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                    entries[kv.Key] = kv.Value;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            OnWarning?.Invoke("search frecency unreadable; starting empty", error);
        }
    }

    private void SaveLocked()
    {
        if (disposed || path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OnWarning?.Invoke("search frecency could not be saved", error);
        }
    }
}

using System.Collections.Concurrent;

namespace WinSight.Bridge;

public sealed record AllowedFileInfo(string Path, string Version, double ModifiedTime, long Size);

/// <summary>
/// Session-scoped, capacity-bounded registry of files returned by search calls.
/// Prevents cross-client file-read leakage across concurrent pipe/stdio sessions.
/// </summary>
public sealed class AllowedFileRegistry
{
    public const int MaxEntriesPerSession = 4096;
    public const int MaxActiveSessions = 64;
    private const string DefaultSessionScope = "default";

    private static readonly AsyncLocal<string?> AmbientSession = new();

    private sealed class SessionBucket
    {
        private readonly object sync = new();
        private readonly Dictionary<string, LinkedListNode<AllowedFileInfo>> map =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly LinkedList<AllowedFileInfo> lru = new();
        private long lastAccessTick = Environment.TickCount64;

        public long LastAccessTick => Interlocked.Read(ref lastAccessTick);

        public void Touch() => Interlocked.Exchange(ref lastAccessTick, Environment.TickCount64);

        public void Register(string path, string version, double mtime, long size)
        {
            Touch();
            var info = new AllowedFileInfo(path, version, mtime, size);
            lock (sync)
            {
                if (map.TryGetValue(path, out var existing))
                {
                    existing.Value = info;
                    lru.Remove(existing);
                    lru.AddFirst(existing);
                    return;
                }
                var node = lru.AddFirst(info);
                map[path] = node;
                while (map.Count > MaxEntriesPerSession && lru.Last is { } oldest)
                {
                    map.Remove(oldest.Value.Path);
                    lru.RemoveLast();
                }
            }
        }

        public bool IsAllowed(string path, out AllowedFileInfo? info)
        {
            Touch();
            lock (sync)
            {
                if (map.TryGetValue(path, out var node))
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                    info = node.Value;
                    return true;
                }
            }
            info = null;
            return false;
        }
    }

    private sealed class ScopeLease(string? previous) : IDisposable
    {
        public void Dispose() => AmbientSession.Value = previous;
    }

    private readonly ConcurrentDictionary<string, SessionBucket> sessions = new(StringComparer.Ordinal);

    public static string CurrentSessionScope =>
        string.IsNullOrWhiteSpace(AmbientSession.Value) ? DefaultSessionScope : AmbientSession.Value!;

    public static IDisposable BeginSessionScope(string? sessionScope)
    {
        var previous = AmbientSession.Value;
        AmbientSession.Value = string.IsNullOrWhiteSpace(sessionScope) ? DefaultSessionScope : sessionScope;
        return new ScopeLease(previous);
    }

    private SessionBucket GetOrCreateBucket(string sessionScope)
    {
        if (sessions.TryGetValue(sessionScope, out var existing))
        {
            existing.Touch();
            return existing;
        }
        var created = new SessionBucket();
        var bucket = sessions.GetOrAdd(sessionScope, created);
        if (ReferenceEquals(bucket, created) && sessions.Count > MaxActiveSessions)
        {
            EvictOldestSessions();
        }
        return bucket;
    }

    private void EvictOldestSessions()
    {
        while (sessions.Count > MaxActiveSessions)
        {
            string? oldestKey = null;
            long oldestTick = long.MaxValue;
            foreach (var kv in sessions)
            {
                long tick = kv.Value.LastAccessTick;
                if (tick < oldestTick)
                {
                    oldestTick = tick;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey is null || !sessions.TryRemove(oldestKey, out _))
                break;
        }
    }

    public void Register(string path, string version, double mtime, long size) =>
        RegisterForSession(CurrentSessionScope, path, version, mtime, size);

    public void RegisterForSession(string sessionScope, string path, string version, double mtime, long size)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string key = string.IsNullOrWhiteSpace(sessionScope) ? DefaultSessionScope : sessionScope;
        GetOrCreateBucket(key).Register(path, version, mtime, size);
    }

    public bool IsAllowed(string path, out AllowedFileInfo? info) =>
        IsAllowedForSession(CurrentSessionScope, path, out info);

    public bool IsAllowedForSession(string sessionScope, string path, out AllowedFileInfo? info)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            info = null;
            return false;
        }
        string key = string.IsNullOrWhiteSpace(sessionScope) ? DefaultSessionScope : sessionScope;
        if (sessions.TryGetValue(key, out var bucket))
            return bucket.IsAllowed(path, out info);
        info = null;
        return false;
    }

    public void RemoveSession(string sessionScope)
    {
        if (string.IsNullOrWhiteSpace(sessionScope)) return;
        sessions.TryRemove(sessionScope, out _);
    }

    public void Clear()
    {
        sessions.Clear();
    }
}

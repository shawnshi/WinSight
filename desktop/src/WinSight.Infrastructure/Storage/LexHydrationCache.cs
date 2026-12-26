using WinSight.Core;

namespace WinSight.Infrastructure.Storage;

/// <summary>
/// Thread-safe byte-bounded LRU caches shared across lexical execution and semantic hydration:
/// 1) sub-query posting/conjunction LRU (16 MiB),
/// 2) targeted segment anchor LRU (4 MiB) + bounded raw anchor JSON LRU (4 MiB),
/// 3) decompressed segment row LRU (8 MiB).
/// </summary>
internal sealed class LexHydrationCache
{
    internal const long MaxSubqueryBytes = 16L * 1024 * 1024;
    internal const long MaxSegmentAnchorBytes = 4L * 1024 * 1024;
    internal const long MaxRawAnchorJsonBytes = 4L * 1024 * 1024;
    internal const long MaxSegmentBytes = 8L * 1024 * 1024;
    private const long MaxSingleSubqueryEntryBytes = 4L * 1024 * 1024;

    internal readonly record struct SubqueryKey(long LexEpoch, long MaxSegId, byte OpKind, int Cap, string CanonicalKey);

    internal sealed record SubqueryPostings(long[] SegIds, double[] Scores);

    internal readonly record struct SegmentAnchorEntry(SourceAnchor? Anchor);

    internal sealed record CachedSegmentRow(long FileId, IndexSegment Segment);

    internal sealed class ByteBoundedLru<TKey, TValue> where TKey : notnull
    {
        private readonly object gate = new();
        private readonly long maxBytes;
        private readonly LinkedList<(TKey Key, TValue Value, long Bytes)> lru = new();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Bytes)>> map = new();
        private long totalBytes;

        internal ByteBoundedLru(long maxBytes)
        {
            this.maxBytes = maxBytes;
        }

        internal bool TryGet(TKey key, out TValue value)
        {
            lock (gate)
            {
                if (map.TryGetValue(key, out var node))
                {
                    if (!ReferenceEquals(node, lru.First))
                    {
                        lru.Remove(node);
                        lru.AddFirst(node);
                    }
                    value = node.Value.Value;
                    return true;
                }
            }
            value = default!;
            return false;
        }

        internal void Put(TKey key, TValue value, long weightBytes)
        {
            if (weightBytes <= 0 || weightBytes > maxBytes)
                return;

            lock (gate)
            {
                if (map.TryGetValue(key, out var existing))
                {
                    totalBytes -= existing.Value.Bytes;
                    lru.Remove(existing);
                    map.Remove(key);
                }

                while (totalBytes + weightBytes > maxBytes && lru.Last is { } tail)
                {
                    totalBytes -= tail.Value.Bytes;
                    map.Remove(tail.Value.Key);
                    lru.RemoveLast();
                }

                var node = lru.AddFirst((key, value, weightBytes));
                map[key] = node;
                totalBytes += weightBytes;
            }
        }

        internal int RemoveWhere(Func<TKey, TValue, bool> predicate)
        {
            int removed = 0;
            lock (gate)
            {
                var node = lru.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (predicate(node.Value.Key, node.Value.Value))
                    {
                        totalBytes -= node.Value.Bytes;
                        map.Remove(node.Value.Key);
                        lru.Remove(node);
                        removed++;
                    }
                    node = next;
                }
            }
            return removed;
        }

        internal void Clear()
        {
            lock (gate)
            {
                lru.Clear();
                map.Clear();
                totalBytes = 0;
            }
        }

        internal int Count
        {
            get { lock (gate) return lru.Count; }
        }
    }

    private readonly object hydrationVerSync = new();
    private long hydrationDataVersion = -1;
    private long externalInvalidationGen;
    private long lastLocalWriteGen;

    internal ByteBoundedLru<SubqueryKey, SubqueryPostings> Subqueries { get; } = new(MaxSubqueryBytes);
    internal ByteBoundedLru<(long FileId, long SegId), SegmentAnchorEntry> SegmentAnchors { get; } = new(MaxSegmentAnchorBytes);
    internal ByteBoundedLru<long, string> RawAnchorJson { get; } = new(MaxRawAnchorJsonBytes);
    internal ByteBoundedLru<long, CachedSegmentRow> SegmentRows { get; } = new(MaxSegmentBytes);

    internal void EnsureHydrationVersion(long dataVersion, long externalGen = 0, long localWriteGen = 0)
    {
        if (Volatile.Read(ref hydrationDataVersion) == dataVersion
            && Volatile.Read(ref externalInvalidationGen) == externalGen
            && Volatile.Read(ref lastLocalWriteGen) == localWriteGen)
            return;
        lock (hydrationVerSync)
        {
            if (hydrationDataVersion == dataVersion
                && externalInvalidationGen == externalGen
                && lastLocalWriteGen == localWriteGen)
                return;
            // Clear all hydration caches when:
            // - an external invalidation gen bump occurred, OR
            // - cache is uninitialized, OR
            // - SQLite data_version changed WITHOUT any local fine-grained write (external process write).
            bool dataVersionChangedWithoutLocalWrite = dataVersion != hydrationDataVersion && localWriteGen == lastLocalWriteGen;
            if (externalInvalidationGen != externalGen || hydrationDataVersion < 0 || dataVersionChangedWithoutLocalWrite)
            {
                SegmentAnchors.Clear();
                RawAnchorJson.Clear();
                SegmentRows.Clear();
                Volatile.Write(ref externalInvalidationGen, externalGen);
            }
            Volatile.Write(ref lastLocalWriteGen, localWriteGen);
            Volatile.Write(ref hydrationDataVersion, dataVersion);
        }
    }

    internal void SyncLocalDataVersion(long dataVersion)
    {
        lock (hydrationVerSync)
        {
            Volatile.Write(ref hydrationDataVersion, dataVersion);
        }
    }

    internal void SyncLocalWriteGen(long localWriteGen)
    {
        lock (hydrationVerSync)
        {
            Volatile.Write(ref lastLocalWriteGen, localWriteGen);
        }
    }

    internal void InvalidateFiles(IReadOnlyCollection<long> fileIds)
    {
        if (fileIds.Count == 0) return;
        var set = fileIds as HashSet<long> ?? new HashSet<long>(fileIds);
        lock (hydrationVerSync)
        {
            SegmentAnchors.RemoveWhere((k, _) => set.Contains(k.FileId));
            RawAnchorJson.RemoveWhere((fileId, _) => set.Contains(fileId));
            SegmentRows.RemoveWhere((_, row) => set.Contains(row.FileId));
        }
    }

    internal static long EstimatePostingsBytes(int count) => 64L + (long)count * 16L;

    internal bool TryPutSubquery(SubqueryKey key, long[] segIds, double[] scores)
    {
        long bytes = EstimatePostingsBytes(segIds.Length);
        if (bytes > MaxSingleSubqueryEntryBytes)
            return false;
        Subqueries.Put(key, new SubqueryPostings(segIds, scores), bytes);
        return true;
    }

    internal static long EstimateSegmentAnchorBytes(SourceAnchor? anchor) =>
        anchor is null ? 48L : 192L;

    internal static long EstimateRawJsonBytes(string json) =>
        64L + (long)json.Length * 2L;

    internal static long EstimateSegmentBytes(IndexSegment seg) =>
        128L + (seg.Excerpt is null ? 0L : (long)seg.Excerpt.Length * 2L);

    internal void ClearSubqueries() => Subqueries.Clear();

    internal void ClearHydration()
    {
        lock (hydrationVerSync)
        {
            Volatile.Write(ref hydrationDataVersion, -1);
            SegmentAnchors.Clear();
            RawAnchorJson.Clear();
            SegmentRows.Clear();
        }
    }

    internal void ClearAll()
    {
        Subqueries.Clear();
        ClearHydration();
    }
}

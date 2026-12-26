using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Storage;

/// <summary>
/// High-frequency lexical term zero-copy mmap sidecar (<c>.lexbin</c> v1/v2, magic <c>WSLX</c>).
/// Accelerates head and mid-frequency terms (v2 default df >= 3,000, uint16 quantized impacts,
/// CJK-only seg postings, tiered Top-K) via O(1) Top-K lookup, BMW conjunctions, and hybrid intersections.
/// </summary>
internal sealed unsafe class LexBinIndex : IDisposable
{
    internal const int DefaultMinDf = 500;
    internal const int HighDfTopKThreshold = 30_000;
    internal const int DefaultTopKCount = 2048;
    internal const int MidDfTopKCount = 2048;
    internal const int BlockSize = 128;
    internal const int SuperBlockSize = 16;
    internal const long MaxDeltaSegSpan = 10_000;

    internal const byte ColGroupNameBody = 1;
    internal const byte ColGroupSeg = 2;

    private const uint LexBinMagic = 0x584C5357; // "WSLX"
    private const uint LexBinEndMagic = 0x454C5357; // "WSLE"
    internal const int LexBinVersionV1 = 1;
    internal const int CurrentVersion = 2;
    private const int HeaderSize = 72;
    private const int FooterSize = 16;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly struct BlockHeader
    {
        public readonly long MaxSegId;
        public readonly uint PayloadRelOffset;
        public readonly ushort Count;
        public readonly ushort BlockMaxQ16;

        public BlockHeader(long maxSegId, uint payloadRelOffset, ushort count, ushort blockMaxQ16)
        {
            MaxSegId = maxSegId;
            PayloadRelOffset = payloadRelOffset;
            Count = count;
            BlockMaxQ16 = blockMaxQ16;
        }
    }

    internal sealed class TermEntry
    {
        internal byte ColGroup { get; init; }
        internal string Term { get; init; } = string.Empty;
        internal int Df { get; init; }
        internal int TopKLen { get; init; }
        internal int BlockCount { get; init; }
        internal double TermScale { get; init; }
        internal double MaxPositiveBm25 { get; init; }
        internal long TopKOffset { get; init; }
        internal long BlocksOffset { get; init; }
        internal long PostingsOffset { get; init; }
        internal long PostingsByteLen { get; init; }
    }

    internal sealed class MmapLease : IDisposable
    {
        private LexBinIndex? owner;

        internal MmapLease(LexBinIndex owner)
        {
            this.owner = owner;
        }

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref owner, null);
            target?.ReleaseRef();
        }
    }

    private readonly object sync = new();
    private readonly MemoryMappedFile mmf;
    private readonly MemoryMappedViewAccessor accessor;
    private readonly byte* basePtr;
    private readonly long fileLength;
    private readonly Dictionary<(byte ColGroup, string Term), TermEntry> directory;
    private readonly (byte ColGroup, string Term, TermEntry Entry)[] sortedVocab;
    private readonly Dictionary<(byte ColGroup, string Term), ushort[]> superBlockMaxCache = new();
    private readonly object superBlockSync = new();
    private int refCount = 1;
    private bool pointerAcquired;
    private bool released;

    internal int Version { get; }
    internal int MinDf { get; }
    internal int TopKCount { get; }
    internal long LexEpoch { get; }
    internal long MaxIndexedSegId { get; }
    internal long TotalSegmentsAtBuild { get; }
    internal int TermCount => directory.Count;

    private LexBinIndex(
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor accessor,
        byte* basePtr,
        long fileLength,
        int version,
        int minDf,
        int topKCount,
        long lexEpoch,
        long maxIndexedSegId,
        long totalSegmentsAtBuild,
        Dictionary<(byte ColGroup, string Term), TermEntry> directory)
    {
        this.mmf = mmf;
        this.accessor = accessor;
        this.basePtr = basePtr;
        this.fileLength = fileLength;
        pointerAcquired = true;
        Version = version;
        MinDf = minDf;
        TopKCount = topKCount;
        LexEpoch = lexEpoch;
        MaxIndexedSegId = maxIndexedSegId;
        TotalSegmentsAtBuild = totalSegmentsAtBuild;
        this.directory = directory;
        var vocab = new (byte ColGroup, string Term, TermEntry Entry)[directory.Count];
        int vi = 0;
        foreach (var kv in directory)
            vocab[vi++] = (kv.Key.ColGroup, kv.Key.Term, kv.Value);
        Array.Sort(vocab, static (a, b) =>
        {
            int c = a.ColGroup.CompareTo(b.ColGroup);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.Term, b.Term);
        });
        sortedVocab = vocab;
    }

    internal static bool TryOpen(string path, out LexBinIndex? index)
    {
        index = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        FileStream? fs = null;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        byte* ptr = null;
        bool acquired = false;
        bool transferred = false;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long len = fs.Length;
            if (len < HeaderSize + FooterSize)
                return false;

            mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            fs = null; // owned by mmf
            accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (accessor.Capacity < len)
                return false;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            acquired = true;

            uint magic = Unsafe.ReadUnaligned<uint>(ptr);
            int version = Unsafe.ReadUnaligned<int>(ptr + 4);
            if (magic != LexBinMagic || version is not (LexBinVersionV1 or CurrentVersion))
                return false;

            int minDf = Unsafe.ReadUnaligned<int>(ptr + 8);
            int topKCount = Unsafe.ReadUnaligned<int>(ptr + 12);
            long lexEpoch = Unsafe.ReadUnaligned<long>(ptr + 16);
            long maxIndexedSegId = Unsafe.ReadUnaligned<long>(ptr + 24);
            long totalSegs = Unsafe.ReadUnaligned<long>(ptr + 32);
            int termCount = Unsafe.ReadUnaligned<int>(ptr + 40);
            int blockSize = Unsafe.ReadUnaligned<int>(ptr + 44);
            long dirOffset = Unsafe.ReadUnaligned<long>(ptr + 48);
            long dataOffset = Unsafe.ReadUnaligned<long>(ptr + 56);
            long footerOffset = Unsafe.ReadUnaligned<long>(ptr + 64);

            if (minDf < 1 || topKCount < 1 || termCount <= 0 || blockSize != BlockSize
                || dataOffset != HeaderSize
                || dirOffset < dataOffset || footerOffset < dirOffset
                || footerOffset > len - FooterSize)
                return false;

            long dirBytes = footerOffset - dirOffset;
            if (termCount > dirBytes / 63L)
                return false;

            ulong footerPayloadBytes = Unsafe.ReadUnaligned<ulong>(ptr + footerOffset);
            uint endMagic = Unsafe.ReadUnaligned<uint>(ptr + footerOffset + 8);
            if (endMagic != LexBinEndMagic || (long)footerPayloadBytes != footerOffset)
                return false;

            var dir = new Dictionary<(byte ColGroup, string Term), TermEntry>(termCount);
            long pos = dirOffset;
            for (int i = 0; i < termCount; i++)
            {
                // Fixed directory record body before variable UTF-8 term:
                // colGroup(1) + utf8Len(2) + df(4) + topKLen(4) + blockCount(4)
                // + termScale(8) + maxPosBm25(8) + topKOff(8) + blocksOff(8) + postingsOff(8) + postingsLen(8) = 63 bytes
                if (footerOffset - pos < 63L)
                    return false;

                byte colGroup = ptr[pos];
                ushort utf8Len = Unsafe.ReadUnaligned<ushort>(ptr + pos + 1);
                pos += 3;
                if (utf8Len == 0 || footerOffset - pos < (long)utf8Len + 60L)
                    return false;

                string term = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr + pos, utf8Len));
                pos += utf8Len;

                int df = Unsafe.ReadUnaligned<int>(ptr + pos);
                int topKLen = Unsafe.ReadUnaligned<int>(ptr + pos + 4);
                int blockCount = Unsafe.ReadUnaligned<int>(ptr + pos + 8);
                double termScale = Unsafe.ReadUnaligned<double>(ptr + pos + 12);
                double maxPos = Unsafe.ReadUnaligned<double>(ptr + pos + 20);
                long topKOffset = Unsafe.ReadUnaligned<long>(ptr + pos + 28);
                long blocksOffset = Unsafe.ReadUnaligned<long>(ptr + pos + 36);
                long postingsOffset = Unsafe.ReadUnaligned<long>(ptr + pos + 44);
                long postingsByteLen = Unsafe.ReadUnaligned<long>(ptr + pos + 52);
                pos += 60;

                if (df <= 0 || topKLen < 0 || blockCount <= 0
                    || !double.IsFinite(termScale) || termScale <= 0
                    || !double.IsFinite(maxPos) || maxPos <= 0
                    || topKOffset < dataOffset
                    || topKOffset > blocksOffset
                    || (long)topKLen * 16L > blocksOffset - topKOffset
                    || blocksOffset > postingsOffset
                    || (long)blockCount * sizeof(BlockHeader) > postingsOffset - blocksOffset
                    || postingsOffset > dirOffset
                    || postingsByteLen <= 0
                    || postingsByteLen > dirOffset - postingsOffset)
                    return false;

                dir[(colGroup, term)] = new TermEntry
                {
                    ColGroup = colGroup,
                    Term = term,
                    Df = df,
                    TopKLen = topKLen,
                    BlockCount = blockCount,
                    TermScale = termScale,
                    MaxPositiveBm25 = maxPos,
                    TopKOffset = topKOffset,
                    BlocksOffset = blocksOffset,
                    PostingsOffset = postingsOffset,
                    PostingsByteLen = postingsByteLen
                };
            }

            if (pos != footerOffset)
                return false;

            index = new LexBinIndex(mmf, accessor, ptr, len, version, minDf, topKCount, lexEpoch, maxIndexedSegId, totalSegs, dir);
            transferred = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            return false;
        }
        finally
        {
            if (!transferred)
            {
                if (acquired && accessor is not null)
                {
                    try { accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                }
                accessor?.Dispose();
                mmf?.Dispose();
                fs?.Dispose();
            }
        }
    }

    internal bool TryPinMmap(out MmapLease? lease)
    {
        lock (sync)
        {
            if (released || refCount <= 0)
            {
                lease = null;
                return false;
            }
            refCount++;
            lease = new MmapLease(this);
            return true;
        }
    }

    internal MmapLease PinMmap()
    {
        if (!TryPinMmap(out var lease) || lease is null)
            throw new ObjectDisposedException(nameof(LexBinIndex));
        return lease;
    }

    internal void ReleaseMmap() => ReleaseRef();

    public void Dispose() => ReleaseRef();

    private void ReleaseRef()
    {
        bool disposeNow = false;
        lock (sync)
        {
            if (released || refCount <= 0) return;
            refCount--;
            if (refCount == 0)
            {
                released = true;
                disposeNow = true;
            }
        }
        if (disposeNow)
        {
            if (pointerAcquired)
            {
                pointerAcquired = false;
                try { accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            }
            accessor.Dispose();
            mmf.Dispose();
        }
    }

    internal bool ContainsTerm(byte colGroup, string term) =>
        directory.ContainsKey((colGroup, term));

    internal bool TryGetTerm(byte colGroup, string term, out TermEntry entry) =>
        directory.TryGetValue((colGroup, term), out entry!);

    internal int GetTermDf(byte colGroup, string term) =>
        directory.TryGetValue((colGroup, term), out var entry) ? entry.Df : 0;

    internal IReadOnlyList<string> ExpandPrefixTerms(byte colGroup, string prefix, int maxExpansions = 8)
    {
        if (string.IsNullOrEmpty(prefix) || maxExpansions <= 0 || sortedVocab.Length == 0)
            return [];

        // Binary search lower bound in O(log |V| + k) instead of O(|V|) Dictionary scan.
        int lo = 0, hi = sortedVocab.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var item = sortedVocab[mid];
            int cmp = item.ColGroup.CompareTo(colGroup);
            if (cmp == 0) cmp = StringComparer.Ordinal.Compare(item.Term, prefix);
            if (cmp < 0) lo = mid + 1;
            else hi = mid;
        }

        var matches = new List<(string Term, int Df)>(Math.Min(maxExpansions * 2, 32));
        for (int i = lo; i < sortedVocab.Length; i++)
        {
            var item = sortedVocab[i];
            if (item.ColGroup != colGroup || !item.Term.StartsWith(prefix, StringComparison.Ordinal))
                break;
            matches.Add((item.Term, item.Entry.Df));
        }
        if (matches.Count == 0) return [];
        matches.Sort(static (a, b) =>
        {
            int cmp = b.Df.CompareTo(a.Df);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Term, b.Term);
        });
        int count = Math.Min(maxExpansions, matches.Count);
        var result = new string[count];
        for (int i = 0; i < count; i++)
            result[i] = matches[i].Term;
        return result;
    }

    private ushort[] GetOrBuildSuperBlockMax(byte colGroup, string term, TermEntry entry, BlockHeader* blocks, bool isV2)
    {
        var key = (colGroup, term);
        lock (superBlockSync)
        {
            if (superBlockMaxCache.TryGetValue(key, out var cached))
                return cached;
        }
        int superCount = (entry.BlockCount + SuperBlockSize - 1) / SuperBlockSize;
        var superMax = new ushort[superCount];
        for (int sb = 0; sb < superCount; sb++)
        {
            int bStart = sb * SuperBlockSize;
            int bEnd = Math.Min(entry.BlockCount, bStart + SuperBlockSize);
            ushort maxVal = 0;
            for (int b = bStart; b < bEnd; b++)
            {
                BlockHeader hdr = Unsafe.ReadUnaligned<BlockHeader>(blocks + b);
                ushort v = isV2 ? hdr.BlockMaxQ16 : (byte)hdr.BlockMaxQ16;
                if (v > maxVal) maxVal = v;
            }
            superMax[sb] = maxVal;
        }
        lock (superBlockSync)
        {
            superBlockMaxCache[key] = superMax;
        }
        return superMax;
    }

    /// <summary>
    /// Intersects a high-DF term's 128-doc LEB128 blocks in memory against a pre-sorted segment ID list,
    /// skipping full SQLite FTS5 posting scans during multi-term Coverage computation.
    /// </summary>
    internal void IntersectSegIds(
        byte colGroup,
        string term,
        long[] sortedSegIds,
        Action<long> onHit,
        CancellationToken ct = default)
    {
        if (sortedSegIds.Length == 0 || !directory.TryGetValue((colGroup, term), out var entry) || entry.BlockCount <= 0)
            return;

        if (!TryPinMmap(out var lease) || lease is null)
            return;

        using (lease)
        {
            BlockHeader* blocks = (BlockHeader*)(basePtr + entry.BlocksOffset);
            int blockCount = entry.BlockCount;
            long lastBlockMax = Unsafe.ReadUnaligned<BlockHeader>(blocks + (blockCount - 1)).MaxSegId;
            int impactBytes = Version >= CurrentVersion ? 2 : 1;
            byte* postingsBase = basePtr + entry.PostingsOffset;
            byte* postingsEnd = postingsBase + entry.PostingsByteLen;

            int sIdx = 0;
            int sLen = sortedSegIds.Length;
            int bIdx = 0;

            while (sIdx < sLen && bIdx < blockCount)
            {
                ct.ThrowIfCancellationRequested();
                long target = sortedSegIds[sIdx];
                if (target > lastBlockMax)
                    break;

                // Binary search first block with MaxSegId >= target in [bIdx, blockCount).
                int lo = bIdx;
                int hi = blockCount - 1;
                while (lo < hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    long midMax = Unsafe.ReadUnaligned<BlockHeader>(blocks + mid).MaxSegId;
                    if (midMax < target)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                bIdx = lo;

                BlockHeader hdr = Unsafe.ReadUnaligned<BlockHeader>(blocks + bIdx);
                if (hdr.Count == 0 || hdr.Count > BlockSize || (ulong)hdr.PayloadRelOffset >= (ulong)entry.PostingsByteLen)
                    break;
                long blockMax = hdr.MaxSegId;
                long prevSeg = bIdx == 0 ? 0L : Unsafe.ReadUnaligned<BlockHeader>(blocks + (bIdx - 1)).MaxSegId;
                byte* p = postingsBase + hdr.PayloadRelOffset;
                int count = hdr.Count;

                for (int i = 0; i < count; i++)
                {
                    ulong delta = 0;
                    int shift = 0;
                    while (true)
                    {
                        if (p >= postingsEnd || shift > 63)
                            return;
                        byte b = *p++;
                        delta |= (ulong)(b & 0x7F) << shift;
                        if ((b & 0x80) == 0)
                            break;
                        shift += 7;
                    }
                    if (postingsEnd - p < impactBytes)
                        return;
                    prevSeg += (long)delta;
                    p += impactBytes;

                    while (sIdx < sLen && sortedSegIds[sIdx] < prevSeg)
                        sIdx++;
                    if (sIdx < sLen && sortedSegIds[sIdx] == prevSeg)
                    {
                        onHit(prevSeg);
                        sIdx++;
                    }
                    if (sIdx >= sLen)
                        break;
                }

                while (sIdx < sLen && sortedSegIds[sIdx] <= blockMax)
                    sIdx++;
                bIdx++;
            }
        }
    }

    internal List<(long SegId, double Score)> IntersectSegIdsWithScores(
        byte colGroup,
        string term,
        ReadOnlySpan<long> sortedSegIds,
        ReadOnlySpan<double> baseScores,
        CancellationToken ct = default)
    {
        var results = new List<(long SegId, double Score)>();
        if (sortedSegIds.Length == 0 || sortedSegIds.Length != baseScores.Length
            || !directory.TryGetValue((colGroup, term), out var entry) || entry.BlockCount <= 0)
            return results;

        if (!TryPinMmap(out var lease) || lease is null)
            return results;

        using (lease)
        {
            BlockHeader* blocks = (BlockHeader*)(basePtr + entry.BlocksOffset);
            int blockCount = entry.BlockCount;
            long lastBlockMax = Unsafe.ReadUnaligned<BlockHeader>(blocks + (blockCount - 1)).MaxSegId;
            bool isV2 = Version >= CurrentVersion;
            int impactBytes = isV2 ? 2 : 1;
            double scale = entry.TermScale;
            byte* postingsBase = basePtr + entry.PostingsOffset;
            byte* postingsEnd = postingsBase + entry.PostingsByteLen;

            int sIdx = 0;
            int sLen = sortedSegIds.Length;
            int bIdx = 0;
            int blockOps = 0;

            while (sIdx < sLen && bIdx < blockCount)
            {
                if ((blockOps++ & 15) == 0)
                    ct.ThrowIfCancellationRequested();

                long target = sortedSegIds[sIdx];
                if (target > lastBlockMax)
                    break;

                int lo = bIdx;
                int hi = blockCount - 1;
                while (lo < hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    long midMax = Unsafe.ReadUnaligned<BlockHeader>(blocks + mid).MaxSegId;
                    if (midMax < target)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                bIdx = lo;

                BlockHeader hdr = Unsafe.ReadUnaligned<BlockHeader>(blocks + bIdx);
                if (hdr.Count == 0 || hdr.Count > BlockSize || (ulong)hdr.PayloadRelOffset >= (ulong)entry.PostingsByteLen)
                    break;
                long blockMax = hdr.MaxSegId;
                long prevSeg = bIdx == 0 ? 0L : Unsafe.ReadUnaligned<BlockHeader>(blocks + (bIdx - 1)).MaxSegId;
                byte* p = postingsBase + hdr.PayloadRelOffset;
                int count = hdr.Count;

                for (int i = 0; i < count; i++)
                {
                    ulong delta = 0;
                    int shift = 0;
                    while (true)
                    {
                        if (p >= postingsEnd || shift > 63)
                            return results;
                        byte b = *p++;
                        delta |= (ulong)(b & 0x7F) << shift;
                        if ((b & 0x80) == 0)
                            break;
                        shift += 7;
                    }
                    if (postingsEnd - p < impactBytes)
                        return results;
                    prevSeg += (long)delta;
                    uint impactQ;
                    if (isV2)
                    {
                        impactQ = Unsafe.ReadUnaligned<ushort>(p);
                        p += 2;
                    }
                    else
                    {
                        impactQ = *p++;
                    }

                    while (sIdx < sLen && sortedSegIds[sIdx] < prevSeg)
                        sIdx++;
                    if (sIdx < sLen && sortedSegIds[sIdx] == prevSeg)
                    {
                        results.Add((prevSeg, baseScores[sIdx] + impactQ * scale));
                        sIdx++;
                    }
                    if (sIdx >= sLen)
                        break;
                }

                while (sIdx < sLen && sortedSegIds[sIdx] <= blockMax)
                    sIdx++;
                bIdx++;
            }
        }
        return results;
    }

    internal List<(long SegId, double PositiveBm25)> QuerySingleTerm(byte colGroup, string term, int cap, CancellationToken ct = default)
    {
        var results = new List<(long SegId, double PositiveBm25)>();
        if (cap <= 0 || !directory.TryGetValue((colGroup, term), out var entry))
            return results;

        if (!TryPinMmap(out var lease) || lease is null)
            return results;

        using (lease)
        {
            if (cap <= entry.TopKLen || entry.TopKLen >= entry.Df)
            {
                int take = Math.Min(cap, entry.TopKLen);
                byte* cur = basePtr + entry.TopKOffset;
                results.EnsureCapacity(take);
                for (int i = 0; i < take; i++)
                {
                    long segId = Unsafe.ReadUnaligned<long>(cur);
                    double score = Unsafe.ReadUnaligned<double>(cur + 8);
                    results.Add((segId, score));
                    cur += 16;
                }
                return results;
            }

            var heap = new PriorityQueue<(long SegId, double Score), (double Score, long SegId)>(
                cap + 1,
                Comparer<(double Score, long SegId)>.Create(static (a, b) =>
                {
                    int cmp = a.Score.CompareTo(b.Score);
                    return cmp != 0 ? cmp : b.SegId.CompareTo(a.SegId);
                }));
            var segBuf = new long[BlockSize];
            var scoreBuf = new double[BlockSize];
            BlockHeader* blocks = (BlockHeader*)(basePtr + entry.BlocksOffset);
            double scale = entry.TermScale;
            bool isV2 = Version >= CurrentVersion;
            double threshold = 0.0;
            bool heapFull = false;

            ushort[]? superMax = entry.BlockCount >= SuperBlockSize * 2
                ? GetOrBuildSuperBlockMax(colGroup, term, entry, blocks, isV2)
                : null;

            for (int b = 0; b < entry.BlockCount; b++)
            {
                if (superMax is not null && (b % SuperBlockSize) == 0 && heapFull)
                {
                    int sb = b / SuperBlockSize;
                    if (superMax[sb] * scale < threshold - 1e-12)
                    {
                        b += SuperBlockSize - 1;
                        continue;
                    }
                }
                if ((b & 15) == 0)
                    ct.ThrowIfCancellationRequested();

                BlockHeader hdr = Unsafe.ReadUnaligned<BlockHeader>(blocks + b);
                uint bMaxQ = isV2 ? hdr.BlockMaxQ16 : (byte)hdr.BlockMaxQ16;
                if (heapFull && bMaxQ * scale < threshold - 1e-12)
                    continue;

                int cnt = DecodeBlock(entry, b, segBuf, scoreBuf);
                for (int i = 0; i < cnt; i++)
                {
                    double sc = scoreBuf[i];
                    long sid = segBuf[i];
                    if (heap.Count < cap)
                    {
                        heap.Enqueue((sid, sc), (sc, sid));
                        if (heap.Count == cap)
                        {
                            heapFull = true;
                            threshold = heap.Peek().Score;
                        }
                    }
                    else
                    {
                        var worst = heap.Peek();
                        if (sc > worst.Score || (sc == worst.Score && sid < worst.SegId))
                        {
                            heap.Dequeue();
                            heap.Enqueue((sid, sc), (sc, sid));
                            threshold = heap.Peek().Score;
                        }
                    }
                }
            }

            if (heap.Count == 0)
                return results;

            results.EnsureCapacity(heap.Count);
            while (heap.Count > 0)
                results.Add(heap.Dequeue());
            results.Sort(static (a, b) =>
            {
                int cmp = b.PositiveBm25.CompareTo(a.PositiveBm25);
                return cmp != 0 ? cmp : a.SegId.CompareTo(b.SegId);
            });
            return results;
        }
    }

    internal List<(long SegId, double PositiveBm25)> QueryConjunctionBmwArray(
        (byte ColGroup, string Term)[] terms,
        int cap,
        CancellationToken ct = default)
        => QueryConjunctionBmw(terms.AsSpan(), cap, ct);

    internal List<(long SegId, double PositiveBm25)> QueryConjunctionBmw(
        ReadOnlySpan<(byte ColGroup, string Term)> terms,
        int cap,
        CancellationToken ct = default)
    {
        var results = new List<(long SegId, double PositiveBm25)>();
        int k = terms.Length;
        if (cap <= 0 || k == 0)
            return results;
        if (k == 1)
            return QuerySingleTerm(terms[0].ColGroup, terms[0].Term, cap, ct);

        if (!TryPinMmap(out var lease) || lease is null)
            return results;

        using (lease)
        {
        var entries = new TermEntry[k];
        for (int i = 0; i < k; i++)
        {
            if (!directory.TryGetValue(terms[i], out var e))
                return results;
            entries[i] = e;
        }

        // Shortest posting list drives intersection (lowest Df first).
        Array.Sort(entries, static (a, b) => a.Df.CompareTo(b.Df));

        var curBlocks = new int[k];
        var cachedBlockIdx = new int[k];
        Array.Fill(cachedBlockIdx, -1);
        var decodedSegs = new long[k][];
        var decodedScores = new double[k][];
        var decodedCounts = new int[k];
        for (int i = 0; i < k; i++)
        {
            decodedSegs[i] = new long[BlockSize];
            decodedScores[i] = new double[BlockSize];
        }

        var firstOverlap = new int[k];
        var lastOverlap = new int[k];
        var overlapMax = new double[k];
        var remMax = new double[k];
        var blkCursor = new int[k];
        var docCursor = new int[k];

        var heap = new PriorityQueue<(long SegId, double Score), (double Score, long SegId)>(
            cap + 1,
            Comparer<(double Score, long SegId)>.Create(static (a, b) =>
            {
                int cmp = a.Score.CompareTo(b.Score);
                if (cmp != 0) return cmp;
                return b.SegId.CompareTo(a.SegId); // larger SegId is worse, popped first
            }));

        double threshold = 0.0;
        bool heapFull = false;

        TermEntry c0 = entries[0];
        BlockHeader* blocks0 = (BlockHeader*)(basePtr + c0.BlocksOffset);
        double scale0 = c0.TermScale;
        bool isV2 = Version >= CurrentVersion;

        for (int b0 = 0; b0 < c0.BlockCount; b0++)
        {
            if ((b0 & 15) == 0)
                ct.ThrowIfCancellationRequested();

            BlockHeader blk0 = Unsafe.ReadUnaligned<BlockHeader>(blocks0 + b0);
            long minSeg0 = b0 == 0 ? 1L : Unsafe.ReadUnaligned<BlockHeader>(blocks0 + (b0 - 1)).MaxSegId + 1L;
            long maxSeg0 = blk0.MaxSegId;

            double ub = (isV2 ? blk0.BlockMaxQ16 : (byte)blk0.BlockMaxQ16) * scale0;
            bool skipBlock = false;
            bool exhausted = false;

            for (int i = 1; i < k; i++)
            {
                TermEntry ci = entries[i];
                BlockHeader* blocksi = (BlockHeader*)(basePtr + ci.BlocksOffset);
                int idx = curBlocks[i];
                int cnt = ci.BlockCount;

                while (idx < cnt && Unsafe.ReadUnaligned<BlockHeader>(blocksi + idx).MaxSegId < minSeg0)
                    idx++;
                curBlocks[i] = idx;

                if (idx >= cnt)
                {
                    exhausted = true;
                    break;
                }

                long blkMin = idx == 0 ? 1L : Unsafe.ReadUnaligned<BlockHeader>(blocksi + (idx - 1)).MaxSegId + 1L;
                if (blkMin > maxSeg0)
                {
                    skipBlock = true;
                    break;
                }

                ushort maxQ = 0;
                int j = idx;
                int last = idx;
                while (j < cnt)
                {
                    long jMin = j == 0 ? 1L : Unsafe.ReadUnaligned<BlockHeader>(blocksi + (j - 1)).MaxSegId + 1L;
                    if (jMin > maxSeg0)
                        break;
                    ushort qRaw = Unsafe.ReadUnaligned<BlockHeader>(blocksi + j).BlockMaxQ16;
                    ushort q = isV2 ? qRaw : (byte)qRaw;
                    if (q > maxQ) maxQ = q;
                    last = j;
                    j++;
                }

                firstOverlap[i] = idx;
                lastOverlap[i] = last;
                double oMax = maxQ * ci.TermScale;
                overlapMax[i] = oMax;
                ub += oMax;
            }

            if (exhausted)
                break;
            if (skipBlock || (heapFull && ub < threshold - 1e-12))
                continue;

            remMax[k - 1] = 0.0;
            for (int i = k - 2; i >= 0; i--)
                remMax[i] = remMax[i + 1] + overlapMax[i + 1];

            int cnt0 = DecodeBlock(c0, b0, decodedSegs[0], decodedScores[0]);
            cachedBlockIdx[0] = b0;
            decodedCounts[0] = cnt0;

            for (int i = 1; i < k; i++)
            {
                int first = firstOverlap[i];
                blkCursor[i] = first;
                docCursor[i] = 0;
                if (cachedBlockIdx[i] != first)
                {
                    decodedCounts[i] = DecodeBlock(entries[i], first, decodedSegs[i], decodedScores[i]);
                    cachedBlockIdx[i] = first;
                }
            }

            long[] segs0 = decodedSegs[0];
            double[] sc0Arr = decodedScores[0];
            double remAfter0 = remMax[0];

            for (int d0 = 0; d0 < cnt0; d0++)
            {
                long segId = segs0[d0];
                double partial = sc0Arr[d0];
                if (heapFull && partial + remAfter0 < threshold - 1e-12)
                    continue;

                bool matched = true;
                for (int i = 1; i < k; i++)
                {
                    long[] segsi = decodedSegs[i];
                    int curDoc = docCursor[i];
                    int curCount = decodedCounts[i];

                    while (true)
                    {
                        if (curDoc < curCount)
                        {
                            long s = segsi[curDoc];
                            if (s < segId)
                            {
                                curDoc++;
                                continue;
                            }
                            if (s == segId)
                            {
                                partial += decodedScores[i][curDoc];
                                docCursor[i] = curDoc + 1;
                                break;
                            }
                            // s > segId -> segId absent in cursor i
                            docCursor[i] = curDoc;
                            matched = false;
                            break;
                        }

                        int nextBlk = blkCursor[i] + 1;
                        if (nextBlk > lastOverlap[i])
                        {
                            docCursor[i] = curDoc;
                            matched = false;
                            break;
                        }
                        blkCursor[i] = nextBlk;
                        if (cachedBlockIdx[i] != nextBlk)
                        {
                            curCount = DecodeBlock(entries[i], nextBlk, segsi, decodedScores[i]);
                            cachedBlockIdx[i] = nextBlk;
                            decodedCounts[i] = curCount;
                        }
                        else
                        {
                            curCount = decodedCounts[i];
                        }
                        curDoc = 0;
                    }

                    if (!matched)
                        break;
                    if (heapFull && partial + remMax[i] < threshold - 1e-12)
                    {
                        matched = false;
                        break;
                    }
                }

                if (!matched)
                    continue;

                if (heap.Count < cap)
                {
                    heap.Enqueue((segId, partial), (partial, segId));
                    if (heap.Count == cap)
                    {
                        heapFull = true;
                        threshold = heap.Peek().Score;
                    }
                }
                else
                {
                    var worst = heap.Peek();
                    if (partial > worst.Score || (partial == worst.Score && segId < worst.SegId))
                    {
                        heap.Dequeue();
                        heap.Enqueue((segId, partial), (partial, segId));
                        threshold = heap.Peek().Score;
                    }
                }
            }
        }

        if (heap.Count == 0)
            return results;

        results.EnsureCapacity(heap.Count);
        while (heap.Count > 0)
            results.Add(heap.Dequeue());
        results.Sort(static (a, b) =>
        {
            int cmp = b.PositiveBm25.CompareTo(a.PositiveBm25);
            return cmp != 0 ? cmp : a.SegId.CompareTo(b.SegId);
        });
        return results;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int DecodeBlock(TermEntry entry, int blockIdx, long[] segOut, double[] scoreOut)
    {
        BlockHeader* blocks = (BlockHeader*)(basePtr + entry.BlocksOffset);
        BlockHeader hdr = Unsafe.ReadUnaligned<BlockHeader>(blocks + blockIdx);
        if (hdr.Count == 0 || hdr.Count > BlockSize || (ulong)hdr.PayloadRelOffset >= (ulong)entry.PostingsByteLen)
            return 0;

        long prevSeg = blockIdx == 0 ? 0L : Unsafe.ReadUnaligned<BlockHeader>(blocks + (blockIdx - 1)).MaxSegId;
        byte* postingsBase = basePtr + entry.PostingsOffset;
        byte* postingsEnd = postingsBase + entry.PostingsByteLen;
        byte* p = postingsBase + hdr.PayloadRelOffset;
        double scale = entry.TermScale;
        int count = hdr.Count;
        bool isV2 = Version >= CurrentVersion;
        int impactBytes = isV2 ? 2 : 1;

        for (int i = 0; i < count; i++)
        {
            ulong delta = 0;
            int shift = 0;
            while (true)
            {
                if (p >= postingsEnd || shift > 63)
                    return 0;
                byte b = *p++;
                delta |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    break;
                shift += 7;
            }
            if (postingsEnd - p < impactBytes)
                return 0;
            prevSeg += (long)delta;
            uint impactQ;
            if (isV2)
            {
                impactQ = Unsafe.ReadUnaligned<ushort>(p);
                p += 2;
            }
            else
            {
                impactQ = *p++;
            }
            segOut[i] = prevSeg;
            scoreOut[i] = impactQ * scale;
        }
        return count;
    }

    private static bool ContainsCjk(string s)
    {
        foreach (var r in s.EnumerateRunes())
        {
            int v = r.Value;
            if ((v >= 0x2E80 && v <= 0x9FFF)
                || (v >= 0xF900 && v <= 0xFAFF)
                || (v >= 0x3400 && v <= 0x4DBF)
                || (v >= 0x20000 && v <= 0x323AF))
                return true;
        }
        return false;
    }

    internal static bool BuildFromSqlite(
        SqliteConnection db,
        SqliteTransaction? tx,
        string targetPath,
        int minDf = DefaultMinDf,
        long lexEpoch = 0,
        CancellationToken ct = default,
        int version = CurrentVersion)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return false;
        if (version is not (LexBinVersionV1 or CurrentVersion))
            throw new ArgumentOutOfRangeException(nameof(version));

        // Require unified Schema 6 FTS5 (name, body, seg).
        bool hasSegCol = false;
        using (var pragmaCmd = db.CreateCommand())
        {
            pragmaCmd.Transaction = tx;
            pragmaCmd.CommandText = "PRAGMA table_info(fts)";
            using var pr = pragmaCmd.ExecuteReader();
            while (pr.Read())
            {
                if (string.Equals(pr.GetString(1), "seg", StringComparison.OrdinalIgnoreCase))
                {
                    hasSegCol = true;
                    break;
                }
            }
        }
        if (!hasSegCol)
            return false;

        long maxSegId;
        using (var maxCmd = db.CreateCommand())
        {
            maxCmd.Transaction = tx;
            maxCmd.CommandText = "SELECT COALESCE(MAX(id), 0) FROM segments";
            maxSegId = Convert.ToInt64(maxCmd.ExecuteScalar() ?? 0L);
        }

        long totalSegs;
        using (var cntCmd = db.CreateCommand())
        {
            cntCmd.Transaction = tx;
            cntCmd.CommandText = "SELECT COUNT(*) FROM fts_docsize";
            totalSegs = Convert.ToInt64(cntCmd.ExecuteScalar() ?? 0L);
        }

        var candidates = new List<(byte ColGroup, string Term, int EstDf)>();
        try
        {
            using (var vCmd = db.CreateCommand())
            {
                vCmd.Transaction = tx;
                vCmd.CommandText = "DROP TABLE IF EXISTS temp.fv_lex_build; CREATE VIRTUAL TABLE temp.fv_lex_build USING fts5vocab(main, fts, col);";
                vCmd.ExecuteNonQuery();
            }

            using (var qCmd = db.CreateCommand())
            {
                qCmd.Transaction = tx;
                qCmd.CommandText = "SELECT col, term, doc FROM temp.fv_lex_build WHERE col IN ('seg', 'body') AND doc >= $minDf ORDER BY col, term";
                qCmd.Parameters.AddWithValue("$minDf", minDf);
                using var r = qCmd.ExecuteReader();
                while (r.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (r.IsDBNull(0) || r.IsDBNull(1) || r.IsDBNull(2))
                        continue;
                    string col = r.GetString(0);
                    string term = r.GetString(1);
                    int estDf = r.GetInt32(2);
                    if (string.IsNullOrEmpty(term))
                        continue;

                    if (string.Equals(col, "seg", StringComparison.Ordinal))
                    {
                        if (version >= CurrentVersion && !ContainsCjk(term))
                            continue;
                        candidates.Add((ColGroupSeg, term, estDf));
                    }
                    else
                    {
                        if ((term.Length == 1 && term[0] < 128) || SearchText.IsStopword(term))
                            continue;
                        candidates.Add((ColGroupNameBody, term, estDf));
                    }
                }
            }
        }
        finally
        {
            try
            {
                using var dropCmd = db.CreateCommand();
                dropCmd.Transaction = tx;
                dropCmd.CommandText = "DROP TABLE IF EXISTS temp.fv_lex_build;";
                dropCmd.ExecuteNonQuery();
            }
            catch { }
        }

        if (candidates.Count == 0)
            return false;

        string dir = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
        Directory.CreateDirectory(dir);
        string tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            var segBuf = new long[Math.Max(minDf, 4096)];
            var scoreBuf = new float[segBuf.Length];
            var blockHeaders = new List<BlockHeader>(Math.Max(1024, segBuf.Length / BlockSize));
            var payloadStream = new MemoryStream(Math.Max(64 * 1024, segBuf.Length * 3));
            var dirEntries = new List<TermEntry>(candidates.Count);

            var topKComparer = Comparer<(double Score, long SegId)>.Create(static (a, b) =>
            {
                int cmp = a.Score.CompareTo(b.Score);
                if (cmp != 0) return cmp;
                return b.SegId.CompareTo(a.SegId);
            });
            var topKHeap = new PriorityQueue<(long SegId, double Score), (double Score, long SegId)>(DefaultTopKCount + 1, topKComparer);

            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
            {
                // Reserve 72-byte header
                fs.Position = HeaderSize;

                foreach (var (colGroup, term, estDf) in candidates)
                {
                    ct.ThrowIfCancellationRequested();

                    string matchExpr;
                    if (colGroup == ColGroupSeg)
                    {
                        matchExpr = "seg : " + SearchText.Quote(term);
                    }
                    else
                    {
                        string? queryWord = Fts5PorterStemmer.FindFtsQueryPreimage(term);
                        if (queryWord is null)
                            continue;
                        matchExpr = "{name body} : " + SearchText.Quote(queryWord);
                    }

                    int count = 0;
                    double maxPos = 0.0;
                    long lastSegId = long.MinValue;
                    bool needSort = false;
                    topKHeap.Clear();

                    using (var termCmd = db.CreateCommand())
                    {
                        termCmd.Transaction = tx;
                        termCmd.CommandText = "SELECT rowid, -bm25(fts,3.0,1.0,1.0) FROM fts WHERE fts MATCH $q";
                        termCmd.Parameters.AddWithValue("$q", matchExpr);
                        using var tr = termCmd.ExecuteReader();
                        while (tr.Read())
                        {
                            if ((count & 1023) == 0)
                                ct.ThrowIfCancellationRequested();

                            long segId = tr.GetInt64(0);
                            double posScore = tr.GetDouble(1);
                            if (segId <= 0 || !double.IsFinite(posScore) || posScore <= 0)
                                continue;

                            if (segId <= lastSegId)
                                needSort = true;
                            lastSegId = segId;

                            if (count == segBuf.Length)
                            {
                                int nextLen = checked(segBuf.Length * 2);
                                Array.Resize(ref segBuf, nextLen);
                                Array.Resize(ref scoreBuf, nextLen);
                            }

                            segBuf[count] = segId;
                            scoreBuf[count] = (float)posScore;
                            count++;

                            if (posScore > maxPos)
                                maxPos = posScore;

                            if (topKHeap.Count < DefaultTopKCount)
                            {
                                topKHeap.Enqueue((segId, posScore), (posScore, segId));
                            }
                            else
                            {
                                var worst = topKHeap.Peek();
                                if (posScore > worst.Score || (posScore == worst.Score && segId < worst.SegId))
                                {
                                    topKHeap.Dequeue();
                                    topKHeap.Enqueue((segId, posScore), (posScore, segId));
                                }
                            }
                        }
                    }

                    if (count == 0 || maxPos <= 0.0 || count < estDf)
                        continue;

                    if (needSort)
                    {
                        Array.Sort(segBuf, scoreBuf, 0, count);
                    }

                    int maxTopKForTerm = (version >= CurrentVersion && count < HighDfTopKThreshold) ? MidDfTopKCount : DefaultTopKCount;
                    int topKLen = Math.Min(topKHeap.Count, maxTopKForTerm);
                    var topKList = new List<(long SegId, double Score)>(topKHeap.Count);
                    while (topKHeap.Count > 0)
                        topKList.Add(topKHeap.Dequeue());
                    topKList.Sort(static (a, b) =>
                    {
                        int cmp = b.Score.CompareTo(a.Score);
                        return cmp != 0 ? cmp : a.SegId.CompareTo(b.SegId);
                    });

                    bool isV2Build = version >= CurrentVersion;
                    double termScale = maxPos / (isV2Build ? 65535.0 : 255.0);
                    double invScale = 1.0 / termScale;

                    blockHeaders.Clear();
                    payloadStream.SetLength(0);
                    long prevSeg = 0;

                    for (int blkStart = 0; blkStart < count; blkStart += BlockSize)
                    {
                        int blkEnd = Math.Min(count, blkStart + BlockSize);
                        ushort blkCount = (ushort)(blkEnd - blkStart);
                        uint relOff = (uint)payloadStream.Position;
                        ushort blockMaxQ = 0;
                        long blockMaxSeg = 0;

                        for (int i = blkStart; i < blkEnd; i++)
                        {
                            long sid = segBuf[i];
                            ulong delta = (ulong)(sid - prevSeg);
                            prevSeg = sid;
                            blockMaxSeg = sid;

                            while (delta >= 0x80)
                            {
                                payloadStream.WriteByte((byte)((delta & 0x7F) | 0x80));
                                delta >>= 7;
                            }
                            payloadStream.WriteByte((byte)delta);

                            if (isV2Build)
                            {
                                ushort impactQ16 = (ushort)Math.Clamp((int)Math.Ceiling(scoreBuf[i] * invScale), 1, 65535);
                                if (impactQ16 > blockMaxQ) blockMaxQ = impactQ16;
                                payloadStream.WriteByte((byte)(impactQ16 & 0xFF));
                                payloadStream.WriteByte((byte)(impactQ16 >> 8));
                            }
                            else
                            {
                                byte impactQ8 = (byte)Math.Clamp((int)Math.Ceiling(scoreBuf[i] * invScale), 1, 255);
                                if (impactQ8 > blockMaxQ) blockMaxQ = impactQ8;
                                payloadStream.WriteByte(impactQ8);
                            }
                        }

                        blockHeaders.Add(new BlockHeader(blockMaxSeg, relOff, blkCount, blockMaxQ));
                    }

                    long topKOffset = fs.Position;
                    for (int i = 0; i < topKLen; i++)
                    {
                        bw.Write(topKList[i].SegId);
                        bw.Write(topKList[i].Score);
                    }
                    bw.Flush();

                    long blocksOffset = fs.Position;
                    Span<BlockHeader> blkSpan = CollectionsMarshal.AsSpan(blockHeaders);
                    fs.Write(MemoryMarshal.AsBytes(blkSpan));

                    long postingsOffset = fs.Position;
                    long postingsByteLen = payloadStream.Length;
                    payloadStream.Position = 0;
                    payloadStream.CopyTo(fs);

                    dirEntries.Add(new TermEntry
                    {
                        ColGroup = colGroup,
                        Term = term,
                        Df = count,
                        TopKLen = topKLen,
                        BlockCount = blockHeaders.Count,
                        TermScale = termScale,
                        MaxPositiveBm25 = maxPos,
                        TopKOffset = topKOffset,
                        BlocksOffset = blocksOffset,
                        PostingsOffset = postingsOffset,
                        PostingsByteLen = postingsByteLen
                    });
                }

                if (dirEntries.Count == 0)
                {
                    fs.Dispose();
                    try { File.Delete(tmpPath); } catch { }
                    return false;
                }

                bw.Flush();
                long directoryOffset = fs.Position;
                foreach (var e in dirEntries)
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(e.Term);
                    if (utf8.Length > ushort.MaxValue)
                        throw new InvalidDataException("Term UTF-8 byte length exceeds WSLX v1 directory limit.");

                    bw.Write(e.ColGroup);
                    bw.Write((ushort)utf8.Length);
                    bw.Write(utf8);
                    bw.Write(e.Df);
                    bw.Write(e.TopKLen);
                    bw.Write(e.BlockCount);
                    bw.Write(e.TermScale);
                    bw.Write(e.MaxPositiveBm25);
                    bw.Write(e.TopKOffset);
                    bw.Write(e.BlocksOffset);
                    bw.Write(e.PostingsOffset);
                    bw.Write(e.PostingsByteLen);
                }
                bw.Flush();

                long footerOffset = fs.Position;
                bw.Write((ulong)footerOffset);
                bw.Write(LexBinEndMagic);
                bw.Write(0U);
                bw.Flush();

                // Write 72-byte header at offset 0
                fs.Position = 0;
                bw.Write(LexBinMagic);
                bw.Write(version);
                bw.Write(minDf);
                bw.Write(DefaultTopKCount);
                bw.Write(lexEpoch);
                bw.Write(maxSegId);
                bw.Write(totalSegs);
                bw.Write(dirEntries.Count);
                bw.Write(BlockSize);
                bw.Write(directoryOffset);
                bw.Write((long)HeaderSize);
                bw.Write(footerOffset);
                bw.Flush();
                fs.Flush(flushToDisk: false);
            }

            File.Move(tmpPath, targetPath, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }
}

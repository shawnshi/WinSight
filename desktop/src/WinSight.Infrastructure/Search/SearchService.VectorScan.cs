using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Storage;

namespace WinSight.Infrastructure.Search;

public sealed partial class SearchService
{
    internal readonly record struct CompactWinner(long SegmentId, long FileId, double Rank, ulong UnitHash = 0, double Cosine = 0.0);
    internal sealed record CompactChannelGroup(string Channel, bool SmallSample, IReadOnlyList<CompactWinner> Winners);

    private static bool HasVectorsInScope(CompactVectorIndex? index, IReadOnlyDictionary<long, IndexedFile> files)
    {
        if (index is null || index.Count == 0 || index.Count <= index.Tombstones || files.Count == 0) return false;
        if (files.Count == index.Files.Count && index.Tombstones == 0) return true;
        using var pin = index.PinMmap();
        for (int c = 0; c < index.ChunkCount; c++)
        {
            if (index.IsMmapChunk(c, out int startIdx, out int mmapLen))
            {
                for (int i = 0; i < mmapLen; i++)
                {
                    var m = index.GetMeta(startIdx + i);
                    if (m.FileId >= 0 && files.ContainsKey(m.FileId))
                        return true;
                }
            }
            else
            {
                var (_, metas, len) = index.GetDeltaChunk(c);
                for (int i = 0; i < len; i++)
                    if (metas[i].FileId >= 0 && files.ContainsKey(metas[i].FileId))
                        return true;
            }
        }
        return false;
    }

    internal static void ScanCompactChunks(
        CompactVectorIndex index,
        int startChunk,
        int endChunk,
        IReadOnlyDictionary<long, IndexedFile> files,
        ReadOnlySpan<short> qSpan,
        float queryScale,
        HashSet<long>? allowedSegmentIds,
        Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)> target,
        CancellationToken ct,
        bool skipScopeCheck = false,
        ReadOnlySpan<short> qMrlSpan = default,
        float queryScaleMrl = 0f)
    {
        bool useMrlMmap = index.MmapVectorDimension == CompactVectorIndex.MrlDimension && qMrlSpan.Length == CompactVectorIndex.MrlDimension;
        bool useSq4Mmap = index.IsMmapSq4;
        bool useSq4G32Mmap = index.IsMmapSq4Group32;
        long lastFileId = long.MinValue;
        bool lastFileInScope = false;

        bool hasRun = false;
        long runFileId = 0;
        ulong runUnitHash = 0;
        byte runChannelId = 0;
        long runBestSegId = 0;
        double runBestCosine = double.NegativeInfinity;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        void Record(long fileId, ulong unitHash, byte channelId, long segId, double cosine)
        {
            if (hasRun && fileId == runFileId && unitHash == runUnitHash && channelId == runChannelId)
            {
                if (cosine > runBestCosine || (cosine == runBestCosine && segId < runBestSegId))
                {
                    runBestCosine = cosine;
                    runBestSegId = segId;
                }
                return;
            }
            if (hasRun)
            {
                var prevKey = (runFileId, runUnitHash, runChannelId);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(target, prevKey, out bool exists);
                if (!exists || runBestCosine > slot.Cosine || (runBestCosine == slot.Cosine && runBestSegId < slot.SegmentId))
                    slot = (runBestSegId, runBestCosine);
            }
            hasRun = true;
            runFileId = fileId;
            runUnitHash = unitHash;
            runChannelId = channelId;
            runBestSegId = segId;
            runBestCosine = cosine;
        }

        Span<int> bIdx = stackalloc int[4];
        Span<float> bScale = stackalloc float[4];
        Span<long> bFileId = stackalloc long[4];
        Span<ulong> bUnitHash = stackalloc ulong[4];
        Span<byte> bChannelId = stackalloc byte[4];
        Span<long> bSegId = stackalloc long[4];
        Span<double> bCos = stackalloc double[4];

        for (int c = startChunk; c < endChunk; c++)
        {
            if (index.IsMmapChunk(c, out int startIdx, out int mmapLen))
            {
                int bCount = 0;
                for (int i = 0; i < mmapLen; i++)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    int globalIdx = startIdx + i;
                    var m = index.GetMeta(globalIdx);
                    if (m.FileId < 0) continue;
                    if (!skipScopeCheck)
                    {
                        if (m.FileId != lastFileId)
                        {
                            lastFileId = m.FileId;
                            lastFileInScope = files.ContainsKey(m.FileId);
                        }
                        if (!lastFileInScope) continue;
                    }
                    if (allowedSegmentIds is not null && !allowedSegmentIds.Contains(m.SegmentId)) continue;
                    bIdx[bCount] = globalIdx;
                    bScale[bCount] = m.Scale;
                    bFileId[bCount] = m.FileId;
                    bUnitHash[bCount] = m.UnitHash;
                    bChannelId[bCount] = m.ChannelId;
                    bSegId[bCount] = m.SegmentId;
                    bCount++;
                    if (bCount == 4)
                    {
                        if (useSq4G32Mmap)
                        {
                            if (useMrlMmap)
                                CompactVectorIndex.DotSq4Group32PreQuantized256_4x(
                                    index.GetSq4Group32VectorSpan(bIdx[0]),
                                    index.GetSq4Group32VectorSpan(bIdx[1]),
                                    index.GetSq4Group32VectorSpan(bIdx[2]),
                                    index.GetSq4Group32VectorSpan(bIdx[3]),
                                    qMrlSpan, queryScaleMrl,
                                    out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                            else
                                CompactVectorIndex.DotSq4Group32PreQuantized4x(
                                    index.GetSq4Group32VectorSpan(bIdx[0]),
                                    index.GetSq4Group32VectorSpan(bIdx[1]),
                                    index.GetSq4Group32VectorSpan(bIdx[2]),
                                    index.GetSq4Group32VectorSpan(bIdx[3]),
                                    qSpan, queryScale,
                                    out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                        }
                        else if (useSq4Mmap)
                        {
                            if (useMrlMmap)
                                CompactVectorIndex.DotSq4PreQuantized256_4x(
                                    index.GetSq4VectorSpan(bIdx[0]), bScale[0],
                                    index.GetSq4VectorSpan(bIdx[1]), bScale[1],
                                    index.GetSq4VectorSpan(bIdx[2]), bScale[2],
                                    index.GetSq4VectorSpan(bIdx[3]), bScale[3],
                                    qMrlSpan, queryScaleMrl,
                                    out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                            else
                                CompactVectorIndex.DotSq4PreQuantized4x(
                                    index.GetSq4VectorSpan(bIdx[0]), bScale[0],
                                    index.GetSq4VectorSpan(bIdx[1]), bScale[1],
                                    index.GetSq4VectorSpan(bIdx[2]), bScale[2],
                                    index.GetSq4VectorSpan(bIdx[3]), bScale[3],
                                    qSpan, queryScale,
                                    out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                        }
                        else if (useMrlMmap)
                            CompactVectorIndex.DotInt8PreQuantized256_4x(
                                index.GetVectorSpan(bIdx[0]), bScale[0],
                                index.GetVectorSpan(bIdx[1]), bScale[1],
                                index.GetVectorSpan(bIdx[2]), bScale[2],
                                index.GetVectorSpan(bIdx[3]), bScale[3],
                                qMrlSpan, queryScaleMrl,
                                out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                        else
                            CompactVectorIndex.DotInt8PreQuantized4x(
                                index.GetVectorSpan(bIdx[0]), bScale[0],
                                index.GetVectorSpan(bIdx[1]), bScale[1],
                                index.GetVectorSpan(bIdx[2]), bScale[2],
                                index.GetVectorSpan(bIdx[3]), bScale[3],
                                qSpan, queryScale,
                                out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                        for (int k = 0; k < 4; k++)
                            Record(bFileId[k], bUnitHash[k], bChannelId[k], bSegId[k], bCos[k]);
                        bCount = 0;
                    }
                }
                for (int k = 0; k < bCount; k++)
                {
                    double cosine = useSq4G32Mmap
                        ? (useMrlMmap
                            ? CompactVectorIndex.DotSq4Group32PreQuantized256(index.GetSq4Group32VectorSpan(bIdx[k]), qMrlSpan, queryScaleMrl)
                            : CompactVectorIndex.DotSq4Group32PreQuantized768(index.GetSq4Group32VectorSpan(bIdx[k]), qSpan, queryScale))
                        : useSq4Mmap
                            ? (useMrlMmap
                                ? CompactVectorIndex.DotSq4PreQuantized256(index.GetSq4VectorSpan(bIdx[k]), bScale[k], qMrlSpan, queryScaleMrl)
                                : CompactVectorIndex.DotSq4PreQuantized(index.GetSq4VectorSpan(bIdx[k]), bScale[k], qSpan, queryScale))
                            : (useMrlMmap
                                ? CompactVectorIndex.DotInt8PreQuantized256(index.GetVectorSpan(bIdx[k]), bScale[k], qMrlSpan, queryScaleMrl)
                                : CompactVectorIndex.DotInt8PreQuantized(index.GetVectorSpan(bIdx[k]), bScale[k], qSpan, queryScale));
                    Record(bFileId[k], bUnitHash[k], bChannelId[k], bSegId[k], cosine);
                }
            }
            else
            {
                var (vecs, metas, len) = index.GetDeltaChunk(c);
                for (int i = 0; i < len; i++)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    ref readonly var m = ref metas[i];
                    if (m.FileId < 0) continue;
                    if (!skipScopeCheck)
                    {
                        if (m.FileId != lastFileId)
                        {
                            lastFileId = m.FileId;
                            lastFileInScope = files.ContainsKey(m.FileId);
                        }
                        if (!lastFileInScope) continue;
                    }
                    if (allowedSegmentIds is not null && !allowedSegmentIds.Contains(m.SegmentId)) continue;
                    double cosine = !qMrlSpan.IsEmpty && queryScaleMrl > 0f
                        ? CompactVectorIndex.DotInt8PreQuantized256(vecs.AsSpan(i * CompactVectorIndex.Dimension, CompactVectorIndex.MrlDimension), m.Scale, qMrlSpan, queryScaleMrl)
                        : CompactVectorIndex.DotInt8PreQuantized(vecs.AsSpan(i * CompactVectorIndex.Dimension, CompactVectorIndex.Dimension), m.Scale, qSpan, queryScale);
                    Record(m.FileId, m.UnitHash, m.ChannelId, m.SegmentId, cosine);
                }
            }
        }
        if (hasRun)
        {
            var lastKey = (runFileId, runUnitHash, runChannelId);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(target, lastKey, out bool exists);
            if (!exists || runBestCosine > slot.Cosine || (runBestCosine == slot.Cosine && runBestSegId < slot.SegmentId))
                slot = (runBestSegId, runBestCosine);
        }
    }

    internal static void ScanCompactByFileSlots(
        CompactVectorIndex index,
        IEnumerable<long> targetFileIds,
        IReadOnlyDictionary<long, IndexedFile>? verifyScopeFiles,
        ReadOnlySpan<short> qSpan,
        float queryScale,
        HashSet<long>? allowedSegmentIds,
        Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)> target,
        CancellationToken ct,
        ReadOnlySpan<short> qMrlSpan = default,
        float queryScaleMrl = 0f)
    {
        bool useCsr = index.HasMmapFileIndex;
        int mmapCount = index.MmapCount;
        bool hasDelta = index.Count > mmapCount;
        if (!useCsr || hasDelta)
            index.EnsureSlotIndex();
        bool useMrlMmap = index.MmapVectorDimension == CompactVectorIndex.MrlDimension && qMrlSpan.Length == CompactVectorIndex.MrlDimension;
        bool useSq4Mmap = index.IsMmapSq4;
        bool useSq4G32Mmap = index.IsMmapSq4Group32;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static void Record(Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)> dst,
            long fileId, ulong unitHash, byte channelId, long segId, double cosine)
        {
            var key = (fileId, unitHash, channelId);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(dst, key, out bool exists);
            if (!exists || cosine > slot.Cosine || (cosine == slot.Cosine && segId < slot.SegmentId))
                slot = (segId, cosine);
        }

        Span<int> mIdx = stackalloc int[4];
        Span<float> mScale = stackalloc float[4];
        Span<long> mFileId = stackalloc long[4];
        Span<ulong> mUnitHash = stackalloc ulong[4];
        Span<byte> mChannelId = stackalloc byte[4];
        Span<long> mSegId = stackalloc long[4];
        int mCount = 0;

        Span<int> dIdx = stackalloc int[4];
        Span<float> dScale = stackalloc float[4];
        Span<long> dFileId = stackalloc long[4];
        Span<ulong> dUnitHash = stackalloc ulong[4];
        Span<byte> dChannelId = stackalloc byte[4];
        Span<long> dSegId = stackalloc long[4];
        int dCount = 0;

        Span<double> bCos = stackalloc double[4];

        static void EnqueueMmapSlot(
            CompactVectorIndex idx, int gIdx, HashSet<long>? allowedSegs, bool mrlMmap, bool sq4Mmap, bool sq4G32Mmap,
            ReadOnlySpan<short> qFull, float qScaleFull, ReadOnlySpan<short> qMrl, float qScaleMrl,
            Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)> dst,
            Span<int> mIdx, Span<float> mScale, Span<long> mFileId, Span<ulong> mUnitHash, Span<byte> mChannelId, Span<long> mSegId,
            ref int mCount, Span<double> bCos)
        {
            if (idx.IsMmapTombstoned(gIdx)) return;
            var m = idx.GetMeta(gIdx);
            if (m.FileId < 0 || (allowedSegs is not null && !allowedSegs.Contains(m.SegmentId))) return;
            mIdx[mCount] = gIdx;
            mScale[mCount] = m.Scale;
            mFileId[mCount] = m.FileId;
            mUnitHash[mCount] = m.UnitHash;
            mChannelId[mCount] = m.ChannelId;
            mSegId[mCount] = m.SegmentId;
            mCount++;
            if (mCount == 4)
            {
                if (sq4G32Mmap)
                {
                    if (mrlMmap)
                        CompactVectorIndex.DotSq4Group32PreQuantized256_4x(
                            idx.GetSq4Group32VectorSpan(mIdx[0]),
                            idx.GetSq4Group32VectorSpan(mIdx[1]),
                            idx.GetSq4Group32VectorSpan(mIdx[2]),
                            idx.GetSq4Group32VectorSpan(mIdx[3]),
                            qMrl, qScaleMrl,
                            out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                    else
                        CompactVectorIndex.DotSq4Group32PreQuantized4x(
                            idx.GetSq4Group32VectorSpan(mIdx[0]),
                            idx.GetSq4Group32VectorSpan(mIdx[1]),
                            idx.GetSq4Group32VectorSpan(mIdx[2]),
                            idx.GetSq4Group32VectorSpan(mIdx[3]),
                            qFull, qScaleFull,
                            out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                }
                else if (sq4Mmap)
                {
                    if (mrlMmap)
                        CompactVectorIndex.DotSq4PreQuantized256_4x(
                            idx.GetSq4VectorSpan(mIdx[0]), mScale[0],
                            idx.GetSq4VectorSpan(mIdx[1]), mScale[1],
                            idx.GetSq4VectorSpan(mIdx[2]), mScale[2],
                            idx.GetSq4VectorSpan(mIdx[3]), mScale[3],
                            qMrl, qScaleMrl,
                            out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                    else
                        CompactVectorIndex.DotSq4PreQuantized4x(
                            idx.GetSq4VectorSpan(mIdx[0]), mScale[0],
                            idx.GetSq4VectorSpan(mIdx[1]), mScale[1],
                            idx.GetSq4VectorSpan(mIdx[2]), mScale[2],
                            idx.GetSq4VectorSpan(mIdx[3]), mScale[3],
                            qFull, qScaleFull,
                            out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                }
                else if (mrlMmap)
                    CompactVectorIndex.DotInt8PreQuantized256_4x(
                        idx.GetVectorSpan(mIdx[0]), mScale[0],
                        idx.GetVectorSpan(mIdx[1]), mScale[1],
                        idx.GetVectorSpan(mIdx[2]), mScale[2],
                        idx.GetVectorSpan(mIdx[3]), mScale[3],
                        qMrl, qScaleMrl,
                        out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                else
                    CompactVectorIndex.DotInt8PreQuantized4x(
                        idx.GetVectorSpan(mIdx[0]), mScale[0],
                        idx.GetVectorSpan(mIdx[1]), mScale[1],
                        idx.GetVectorSpan(mIdx[2]), mScale[2],
                        idx.GetVectorSpan(mIdx[3]), mScale[3],
                        qFull, qScaleFull,
                        out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                for (int k = 0; k < 4; k++)
                    Record(dst, mFileId[k], mUnitHash[k], mChannelId[k], mSegId[k], bCos[k]);
                mCount = 0;
            }
        }

        static void EnqueueDeltaSlot(
            CompactVectorIndex idx, int gIdx, HashSet<long>? allowedSegs,
            ReadOnlySpan<short> qFull, float qScaleFull,
            Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)> dst,
            Span<int> dIdx, Span<float> dScale, Span<long> dFileId, Span<ulong> dUnitHash, Span<byte> dChannelId, Span<long> dSegId,
            ref int dCount, Span<double> bCos)
        {
            var m = idx.GetMeta(gIdx);
            if (m.FileId < 0 || (allowedSegs is not null && !allowedSegs.Contains(m.SegmentId))) return;
            dIdx[dCount] = gIdx;
            dScale[dCount] = m.Scale;
            dFileId[dCount] = m.FileId;
            dUnitHash[dCount] = m.UnitHash;
            dChannelId[dCount] = m.ChannelId;
            dSegId[dCount] = m.SegmentId;
            dCount++;
            if (dCount == 4)
            {
                CompactVectorIndex.DotInt8PreQuantized4x(
                    idx.GetVectorSpan(dIdx[0]), dScale[0],
                    idx.GetVectorSpan(dIdx[1]), dScale[1],
                    idx.GetVectorSpan(dIdx[2]), dScale[2],
                    idx.GetVectorSpan(dIdx[3]), dScale[3],
                    qFull, qScaleFull,
                    out bCos[0], out bCos[1], out bCos[2], out bCos[3]);
                for (int k = 0; k < 4; k++)
                    Record(dst, dFileId[k], dUnitHash[k], dChannelId[k], dSegId[k], bCos[k]);
                dCount = 0;
            }
        }

        foreach (long fileId in targetFileIds)
        {
            ct.ThrowIfCancellationRequested();
            if (verifyScopeFiles is not null && !verifyScopeFiles.ContainsKey(fileId)) continue;
            if (useCsr)
            {
                var mmapSlots = index.GetMmapFileSlots(fileId);
                for (int i = 0; i < mmapSlots.Length; i++)
                    EnqueueMmapSlot(index, mmapSlots[i], allowedSegmentIds, useMrlMmap, useSq4Mmap, useSq4G32Mmap, qSpan, queryScale, qMrlSpan, queryScaleMrl,
                        target, mIdx, mScale, mFileId, mUnitHash, mChannelId, mSegId, ref mCount, bCos);
                if (hasDelta)
                {
                    int gIdx = index.GetFirstSlotForFile(fileId);
                    while (gIdx >= 0)
                    {
                        int nextIdx = index.GetNextSlot(gIdx);
                        EnqueueDeltaSlot(index, gIdx, allowedSegmentIds, qSpan, queryScale,
                            target, dIdx, dScale, dFileId, dUnitHash, dChannelId, dSegId, ref dCount, bCos);
                        gIdx = nextIdx;
                    }
                }
            }
            else
            {
                int gIdx = index.GetFirstSlotForFile(fileId);
                while (gIdx >= 0)
                {
                    int nextIdx = index.GetNextSlot(gIdx);
                    if (gIdx < mmapCount)
                        EnqueueMmapSlot(index, gIdx, allowedSegmentIds, useMrlMmap, useSq4Mmap, useSq4G32Mmap, qSpan, queryScale, qMrlSpan, queryScaleMrl,
                            target, mIdx, mScale, mFileId, mUnitHash, mChannelId, mSegId, ref mCount, bCos);
                    else
                        EnqueueDeltaSlot(index, gIdx, allowedSegmentIds, qSpan, queryScale,
                            target, dIdx, dScale, dFileId, dUnitHash, dChannelId, dSegId, ref dCount, bCos);
                    gIdx = nextIdx;
                }
            }
        }

        for (int k = 0; k < mCount; k++)
        {
            double cosine = useSq4G32Mmap
                ? (useMrlMmap
                    ? CompactVectorIndex.DotSq4Group32PreQuantized256(index.GetSq4Group32VectorSpan(mIdx[k]), qMrlSpan, queryScaleMrl)
                    : CompactVectorIndex.DotSq4Group32PreQuantized768(index.GetSq4Group32VectorSpan(mIdx[k]), qSpan, queryScale))
                : useSq4Mmap
                    ? (useMrlMmap
                        ? CompactVectorIndex.DotSq4PreQuantized256(index.GetSq4VectorSpan(mIdx[k]), mScale[k], qMrlSpan, queryScaleMrl)
                        : CompactVectorIndex.DotSq4PreQuantized(index.GetSq4VectorSpan(mIdx[k]), mScale[k], qSpan, queryScale))
                    : (useMrlMmap
                        ? CompactVectorIndex.DotInt8PreQuantized256(index.GetVectorSpan(mIdx[k]), mScale[k], qMrlSpan, queryScaleMrl)
                        : CompactVectorIndex.DotInt8PreQuantized(index.GetVectorSpan(mIdx[k]), mScale[k], qSpan, queryScale));
            Record(target, mFileId[k], mUnitHash[k], mChannelId[k], mSegId[k], cosine);
        }
        for (int k = 0; k < dCount; k++)
        {
            double cosine = CompactVectorIndex.DotInt8PreQuantized(index.GetVectorSpan(dIdx[k]), dScale[k], qSpan, queryScale);
            Record(target, dFileId[k], dUnitHash[k], dChannelId[k], dSegId[k], cosine);
        }
    }

    internal static List<CompactChannelGroup> SemanticCompact(
        CompactVectorIndex index,
        IReadOnlyDictionary<long, IndexedFile> files,
        float[] query,
        int channelLimit,
        CancellationToken ct,
        HashSet<long>? allowedSegmentIds = null,
        bool allowParallel = true,
        bool allowAnn = true,
        IReadOnlyCollection<long>? allowedFileIds = null)
    {
        if (allowedSegmentIds is { Count: 0 } || allowedFileIds is { Count: 0 } || files.Count == 0)
            return [];

        using var mmapPin = index.PinMmap();
        bool skipScopeCheck = files.Count == index.Files.Count;

        if (allowAnn && index.Count >= CompactVectorIndex.AnnVectorThreshold && index.HasBinaryBacking
            && allowedSegmentIds is null && files.Count >= index.Files.Count / 4
            && (allowedFileIds is null || allowedFileIds.Count >= index.Files.Count / 4))
        {
            return SemanticCompactAnn(index, files, query, channelLimit, skipScopeCheck, ct);
        }

        bool useMrlMmap = index.MmapVectorDimension == CompactVectorIndex.MrlDimension;
        Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)> best;

        IEnumerable<long>? slotTargets = null;
        IReadOnlyDictionary<long, IndexedFile>? verifyScope = null;
        if (index.Count >= 256)
        {
            if (allowedFileIds is not null && allowedFileIds.Count <= files.Count)
            {
                slotTargets = allowedFileIds;
                verifyScope = files;
            }
            else if (files.Count <= index.Files.Count / 4)
            {
                slotTargets = files.Keys;
            }
        }

        if (slotTargets is not null)
        {
            Span<short> qInt16 = stackalloc short[CompactVectorIndex.Dimension];
            CompactVectorIndex.QuantizeQuery(query, qInt16, out float queryScale);
            Span<short> qMrlInt16 = useMrlMmap ? stackalloc short[CompactVectorIndex.MrlDimension] : default;
            float queryScaleMrl = 0f;
            if (useMrlMmap)
                CompactVectorIndex.QuantizeQueryPrefix(query, CompactVectorIndex.MrlDimension, qMrlInt16, out queryScaleMrl);
            int cap = allowedFileIds is not null ? Math.Min(index.Count, Math.Max(16, allowedFileIds.Count * 4)) : Math.Min(index.Count, Math.Max(64, files.Count * 8));
            best = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>(cap);
            ScanCompactByFileSlots(index, slotTargets, verifyScope, qInt16, queryScale, allowedSegmentIds, best, ct, qMrlInt16, queryScaleMrl);
        }
        else if (allowParallel && index.ChunkCount >= 64)
        {
            var qArray = new short[CompactVectorIndex.Dimension];
            CompactVectorIndex.QuantizeQuery(query, qArray, out float queryScale);
            short[]? qMrlArray = null;
            float queryScaleMrl = 0f;
            if (useMrlMmap)
            {
                qMrlArray = new short[CompactVectorIndex.MrlDimension];
                CompactVectorIndex.QuantizeQueryPrefix(query, CompactVectorIndex.MrlDimension, qMrlArray, out queryScaleMrl);
            }
            int workerCount = Math.Clamp(Environment.ProcessorCount, 2, Math.Max(2, index.ChunkCount / 8));
            int estBestCap = allowedSegmentIds is not null
                ? Math.Min(allowedSegmentIds.Count, Math.Max(64, files.Count * 8))
                : Math.Min(index.Count, Math.Max(64, files.Count * 8));
            var partials = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>[workerCount];
            int chunksPerWorker = (index.ChunkCount + workerCount - 1) / workerCount;
            Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = ct }, workerIdx =>
            {
                int startChunk = workerIdx * chunksPerWorker;
                int endChunk = Math.Min(index.ChunkCount, startChunk + chunksPerWorker);
                if (startChunk >= endChunk) return;
                var localBest = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>(Math.Max(64, estBestCap / workerCount));
                ScanCompactChunks(index, startChunk, endChunk, files, qArray, queryScale, allowedSegmentIds, localBest, ct, skipScopeCheck, qMrlArray, queryScaleMrl);
                partials[workerIdx] = localBest;
            });
            best = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>(estBestCap);
            foreach (var local in partials)
            {
                if (local is null) continue;
                foreach (var kv in local)
                {
                    ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(best, kv.Key, out bool exists);
                    if (!exists || kv.Value.Cosine > slot.Cosine || (kv.Value.Cosine == slot.Cosine && kv.Value.SegmentId < slot.SegmentId))
                        slot = kv.Value;
                }
            }
        }
        else
        {
            Span<short> qInt16 = stackalloc short[CompactVectorIndex.Dimension];
            CompactVectorIndex.QuantizeQuery(query, qInt16, out float queryScale);
            Span<short> qMrlInt16 = useMrlMmap ? stackalloc short[CompactVectorIndex.MrlDimension] : default;
            float queryScaleMrl = 0f;
            if (useMrlMmap)
                CompactVectorIndex.QuantizeQueryPrefix(query, CompactVectorIndex.MrlDimension, qMrlInt16, out queryScaleMrl);
            int estBestCap = allowedSegmentIds is not null
                ? Math.Min(allowedSegmentIds.Count, Math.Max(64, files.Count * 8))
                : Math.Min(index.Count, Math.Max(64, files.Count * 8));
            best = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>(estBestCap);
            ScanCompactChunks(index, 0, index.ChunkCount, files, qInt16, queryScale, allowedSegmentIds, best, ct, skipScopeCheck, qMrlInt16, queryScaleMrl);
        }

        var byChannel = new Dictionary<byte, List<(long SegmentId, long FileId, ulong UnitHash, double Cosine)>>();
        foreach (var kv in best)
        {
            if (!byChannel.TryGetValue(kv.Key.ChannelId, out var list))
                byChannel[kv.Key.ChannelId] = list = [];
            list.Add((kv.Value.SegmentId, kv.Key.FileId, kv.Key.UnitHash, kv.Value.Cosine));
        }

        var groups = new List<CompactChannelGroup>(byChannel.Count);
        foreach (var kv in byChannel)
        {
            var list = kv.Value;
            CalibrateCosineStats(list.Select(item => (item.FileId, item.Cosine)), list.Count, out double center, out double deviation, out double threshold, out bool small);

            var winners = new List<CompactWinner>();
            foreach (var item in list)
            {
                EvaluateCalibratedScore(item.Cosine, center, deviation, threshold, small, out double rank, out bool accepted);
                if (accepted) winners.Add(new CompactWinner(item.SegmentId, item.FileId, rank, item.UnitHash, item.Cosine));
            }
            if (winners.Count == 0) continue;
            winners.Sort((a, b) =>
            {
                int cmp = b.Rank.CompareTo(a.Rank);
                if (cmp != 0) return cmp;
                cmp = a.FileId.CompareTo(b.FileId);
                return cmp != 0 ? cmp : a.SegmentId.CompareTo(b.SegmentId);
            });
            if (winners.Count > channelLimit) winners.RemoveRange(channelLimit, winners.Count - channelLimit);
            string channelName = kv.Key < index.Channels.Count ? index.Channels[kv.Key] : "text";
            groups.Add(new CompactChannelGroup(channelName, small, winners));
        }
        return groups;
    }

    private static unsafe List<CompactChannelGroup> SemanticCompactAnn(
        CompactVectorIndex index,
        IReadOnlyDictionary<long, IndexedFile> files,
        float[] query,
        int channelLimit,
        bool skipScopeCheck,
        CancellationToken ct)
    {
        var store = index.MmapStore!;
        int mmapCount = index.MmapCount;
        bool useMrlMmap = store.StoredDimension == CompactVectorIndex.MrlDimension;
        bool useSq4Mmap = store.IsSq4;
        bool useSq4G32Mmap = store.IsSq4Group32;
        var qInt16 = new short[CompactVectorIndex.Dimension];
        CompactVectorIndex.QuantizeQuery(query, qInt16, out float queryScale);
        short[]? qMrlInt16 = null;
        float queryScaleMrl = 0f;
        if (useMrlMmap)
        {
            qMrlInt16 = new short[CompactVectorIndex.MrlDimension];
            CompactVectorIndex.QuantizeQueryPrefix(query, CompactVectorIndex.MrlDimension, qMrlInt16, out queryScaleMrl);
        }
        var qBin = new ulong[CompactVectorIndex.BinaryWords];
        CompactVectorIndex.PackBinaryQuery(query, qBin);

        int topM = Math.Clamp(channelLimit * 8, 512, 2048);
        int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 16);
        var workerHeaps = new (int Dist, int GlobalIdx)[]?[workerCount];
        var workerCounts = new int[workerCount];
        (int Dist, int GlobalIdx)[]? globalHeap = null;
        int globalCount = 0;
        var best = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>(topM + 128);
        try
        {
            if (store.HasIvf)
            {
                Span<float> mrlCentroidBuf = stackalloc float[useMrlMmap ? CompactVectorIndex.MrlDimension : 0];
                if (useMrlMmap)
                {
                    query.AsSpan(0, CompactVectorIndex.MrlDimension).CopyTo(mrlCentroidBuf);
                    double sumSq = VectorMath.Dot(mrlCentroidBuf, mrlCentroidBuf);
                    if (sumSq > 1e-24)
                    {
                        float invNorm = 1f / MathF.Sqrt((float)sumSq);
                        for (int i = 0; i < mrlCentroidBuf.Length; i++) mrlCentroidBuf[i] *= invNorm;
                    }
                }
                scoped ReadOnlySpan<float> centroidQuery = useMrlMmap ? mrlCentroidBuf : query;
                int k = store.IvfClusterCount;
                int nProbe = k <= 256
                    ? Math.Clamp(k / 3, 24, 64)
                    : Math.Clamp((int)Math.Ceiling(Math.Sqrt(k)), 28, 64);
                // Partial top-nProbe selection via min-heap avoids O(k log k) full sort as k scales up to 65,536.
                nProbe = Math.Min(nProbe, k);
                var topHeap = new PriorityQueue<(double Score, int Cluster), double>(nProbe + 1);
                for (int c = 0; c < k; c++)
                {
                    double sc = VectorMath.Dot(store.GetIvfCentroidSpan(c), centroidQuery);
                    if (topHeap.Count < nProbe)
                    {
                        topHeap.Enqueue((sc, c), sc);
                    }
                    else if (sc > topHeap.Peek().Score)
                    {
                        topHeap.DequeueEnqueue((sc, c), sc);
                    }
                }
                var centroidScores = new (double Score, int Cluster)[topHeap.Count];
                for (int i = centroidScores.Length - 1; i >= 0; i--)
                    centroidScores[i] = topHeap.Dequeue();

                var probedMeta = new (int Cluster, int Size)[nProbe];
                var prefetchIvf = new (nint Address, nuint Bytes)[nProbe];
                int prefetchCount = 0;
                for (int i = 0; i < nProbe; i++)
                {
                    int cl = centroidScores[i].Cluster;
                    int posStart = store.GetIvfClusterStart(cl);
                    int posEnd = store.GetIvfClusterEnd(cl);
                    int sz = posEnd - posStart;
                    probedMeta[i] = (cl, sz);
                    if (sz > 0)
                    {
                        prefetchIvf[prefetchCount++] = ((nint)store.GetIvfBinaryPtr(posStart), (nuint)((long)sz * CompactVectorIndex.BinaryByteCount));
                    }
                }
                if (prefetchCount > 0)
                    CompactVectorIndex.PrefetchRanges(prefetchIvf.AsSpan(0, prefetchCount));
                // Sort probed clusters largest-first (LPT) so dynamic work-stealing eliminates straggler cores.
                Array.Sort(probedMeta, static (a, b) => b.Size.CompareTo(a.Size));

                int nextCluster = 0;
                Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = ct }, w =>
                {
                    var heap = ArrayPool<(int Dist, int GlobalIdx)>.Shared.Rent(topM);
                    workerHeaps[w] = heap;
                    int hCount = 0;
                    fixed (ulong* pQueryBin = qBin)
                    {
                        while (true)
                        {
                            int ci = Interlocked.Increment(ref nextCluster) - 1;
                            if (ci >= nProbe) break;
                            ct.ThrowIfCancellationRequested();
                            int cl = probedMeta[ci].Cluster;
                            int posStart = store.GetIvfClusterStart(cl);
                            int posEnd = store.GetIvfClusterEnd(cl);
                            for (int pos = posStart; pos < posEnd; pos++)
                            {
                                ulong* ptr = store.GetIvfBinaryPtr(pos);
                                if (hCount < topM)
                                {
                                    int d = CompactVectorIndex.HammingDistance(pQueryBin, ptr);
                                    HeapPushMax(heap, ref hCount, d, store.GetIvfSlotGlobalIndex(pos));
                                }
                                else
                                {
                                    int cutoff = heap[0].Dist;
                                    int d = CompactVectorIndex.HammingDistanceWithCutoff(pQueryBin, ptr, cutoff);
                                    if (d < cutoff)
                                        HeapReplaceMax(heap, hCount, d, store.GetIvfSlotGlobalIndex(pos));
                                }
                            }
                        }
                    }
                    workerCounts[w] = hCount;
                });
            }
            else
            {
                int perWorker = (mmapCount + workerCount - 1) / workerCount;
                Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = ct }, w =>
                {
                    int start = w * perWorker;
                    int end = Math.Min(mmapCount, start + perWorker);
                    if (start >= end) return;
                    var heap = ArrayPool<(int Dist, int GlobalIdx)>.Shared.Rent(topM);
                    workerHeaps[w] = heap;
                    int hCount = 0;
                    fixed (ulong* pQueryBin = qBin)
                    {
                        for (int i = start; i < end; i++)
                        {
                            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                            ulong* ptr = store.GetBinaryPtr(i);
                            if (hCount < topM)
                            {
                                int d = CompactVectorIndex.HammingDistance(pQueryBin, ptr);
                                HeapPushMax(heap, ref hCount, d, i);
                            }
                            else
                            {
                                int cutoff = heap[0].Dist;
                                int d = CompactVectorIndex.HammingDistanceWithCutoff(pQueryBin, ptr, cutoff);
                                if (d < cutoff)
                                    HeapReplaceMax(heap, hCount, d, i);
                            }
                        }
                    }
                    workerCounts[w] = hCount;
                });
            }

            // Merge worker heaps down to global topM candidates
            int totalMerged = 0;
            for (int w = 0; w < workerCount; w++) totalMerged += workerCounts[w];
            int globalCap = Math.Min(topM, Math.Max(1, totalMerged));
            globalHeap = ArrayPool<(int Dist, int GlobalIdx)>.Shared.Rent(globalCap);
            for (int w = 0; w < workerCount; w++)
            {
                var wh = workerHeaps[w];
                int wc = workerCounts[w];
                if (wh is null) continue;
                for (int i = 0; i < wc; i++)
                {
                    var item = wh[i];
                    if (globalCount < globalCap)
                        HeapPushMax(globalHeap, ref globalCount, item.Dist, item.GlobalIdx);
                    else if (item.Dist < globalHeap[0].Dist)
                        HeapReplaceMax(globalHeap, globalCount, item.Dist, item.GlobalIdx);
                }
            }

            // Sort global Top-M candidates by GlobalIdx ascending for sequential OS page hits and O(1) dedup
            if (globalCount > 1)
                globalHeap.AsSpan(0, globalCount).Sort(static (a, b) => a.GlobalIdx.CompareTo(b.GlobalIdx));

            if (globalCount > 0)
            {
                const int maxPrefetchRanges = 512;
                Span<(nint Address, nuint Bytes)> pRanges = stackalloc (nint, nuint)[maxPrefetchRanges];
                int pCount = 0;
                int vecStride = store.VectorByteStride;
                int strideStep = Math.Max(1, globalCount / 256);
                for (int i = 0; i < globalCount && pCount + 1 < maxPrefetchRanges; i += strideStep)
                {
                    int gIdx = globalHeap[i].GlobalIdx;
                    pRanges[pCount++] = ((nint)store.GetMetaPtr(gIdx), 32);
                    pRanges[pCount++] = ((nint)(store.IsSq4Group32 ? store.GetSq4Group32VectorPtr(gIdx) : (useSq4Mmap ? store.GetSq4VectorPtr(gIdx) : store.GetVectorPtr(gIdx))), (nuint)vecStride);
                }
                if (pCount > 0)
                    CompactVectorIndex.PrefetchRanges(pRanges[..pCount]);
            }

            // Exact Int8/SQ4 rescoring of global Top-M candidates (4-way SIMD batched)
            Span<int> rIdx = stackalloc int[4];
            Span<float> rScale = stackalloc float[4];
            Span<long> rFileId = stackalloc long[4];
            Span<ulong> rUnitHash = stackalloc ulong[4];
            Span<byte> rChannelId = stackalloc byte[4];
            Span<long> rSegId = stackalloc long[4];
            Span<double> rCos = stackalloc double[4];
            int rCount = 0;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            void RecordAnn(long fileId, ulong unitHash, byte channelId, long segId, double cosine)
            {
                var key = (fileId, unitHash, channelId);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(best, key, out bool exists);
                if (!exists || cosine > slot.Cosine || (cosine == slot.Cosine && segId < slot.SegmentId))
                    slot = (segId, cosine);
            }

            int prevGlobalIdx = int.MinValue;
            for (int i = 0; i < globalCount; i++)
            {
                int gIdx = globalHeap[i].GlobalIdx;
                if (gIdx == prevGlobalIdx) continue;
                prevGlobalIdx = gIdx;
                if (index.IsMmapTombstoned(gIdx)) continue;
                var m = index.GetMeta(gIdx);
                if (m.FileId < 0) continue;
                if (!skipScopeCheck && !files.ContainsKey(m.FileId)) continue;
                rIdx[rCount] = gIdx;
                rScale[rCount] = m.Scale;
                rFileId[rCount] = m.FileId;
                rUnitHash[rCount] = m.UnitHash;
                rChannelId[rCount] = m.ChannelId;
                rSegId[rCount] = m.SegmentId;
                rCount++;
                if (rCount == 4)
                {
                    if (useSq4G32Mmap)
                    {
                        if (useMrlMmap)
                            CompactVectorIndex.DotSq4Group32PreQuantized256_4x(
                                store.GetSq4Group32VectorSpan(rIdx[0]),
                                store.GetSq4Group32VectorSpan(rIdx[1]),
                                store.GetSq4Group32VectorSpan(rIdx[2]),
                                store.GetSq4Group32VectorSpan(rIdx[3]),
                                qMrlInt16, queryScaleMrl,
                                out rCos[0], out rCos[1], out rCos[2], out rCos[3]);
                        else
                            CompactVectorIndex.DotSq4Group32PreQuantized4x(
                                store.GetSq4Group32VectorSpan(rIdx[0]),
                                store.GetSq4Group32VectorSpan(rIdx[1]),
                                store.GetSq4Group32VectorSpan(rIdx[2]),
                                store.GetSq4Group32VectorSpan(rIdx[3]),
                                qInt16, queryScale,
                                out rCos[0], out rCos[1], out rCos[2], out rCos[3]);
                    }
                    else if (useSq4Mmap)
                    {
                        if (useMrlMmap)
                            CompactVectorIndex.DotSq4PreQuantized256_4x(
                                store.GetSq4VectorSpan(rIdx[0]), rScale[0],
                                store.GetSq4VectorSpan(rIdx[1]), rScale[1],
                                store.GetSq4VectorSpan(rIdx[2]), rScale[2],
                                store.GetSq4VectorSpan(rIdx[3]), rScale[3],
                                qMrlInt16, queryScaleMrl,
                                out rCos[0], out rCos[1], out rCos[2], out rCos[3]);
                        else
                            CompactVectorIndex.DotSq4PreQuantized4x(
                                store.GetSq4VectorSpan(rIdx[0]), rScale[0],
                                store.GetSq4VectorSpan(rIdx[1]), rScale[1],
                                store.GetSq4VectorSpan(rIdx[2]), rScale[2],
                                store.GetSq4VectorSpan(rIdx[3]), rScale[3],
                                qInt16, queryScale,
                                out rCos[0], out rCos[1], out rCos[2], out rCos[3]);
                    }
                    else if (useMrlMmap)
                        CompactVectorIndex.DotInt8PreQuantized256_4x(
                            store.GetVectorSpan(rIdx[0]), rScale[0],
                            store.GetVectorSpan(rIdx[1]), rScale[1],
                            store.GetVectorSpan(rIdx[2]), rScale[2],
                            store.GetVectorSpan(rIdx[3]), rScale[3],
                            qMrlInt16, queryScaleMrl,
                            out rCos[0], out rCos[1], out rCos[2], out rCos[3]);
                    else
                        CompactVectorIndex.DotInt8PreQuantized4x(
                            store.GetVectorSpan(rIdx[0]), rScale[0],
                            store.GetVectorSpan(rIdx[1]), rScale[1],
                            store.GetVectorSpan(rIdx[2]), rScale[2],
                            store.GetVectorSpan(rIdx[3]), rScale[3],
                            qInt16, queryScale,
                            out rCos[0], out rCos[1], out rCos[2], out rCos[3]);
                    for (int k = 0; k < 4; k++)
                        RecordAnn(rFileId[k], rUnitHash[k], rChannelId[k], rSegId[k], rCos[k]);
                    rCount = 0;
                }
            }
            for (int k = 0; k < rCount; k++)
            {
                double cosine = useSq4G32Mmap
                    ? (useMrlMmap
                        ? CompactVectorIndex.DotSq4Group32PreQuantized256(store.GetSq4Group32VectorSpan(rIdx[k]), qMrlInt16, queryScaleMrl)
                        : CompactVectorIndex.DotSq4Group32PreQuantized768(store.GetSq4Group32VectorSpan(rIdx[k]), qInt16, queryScale))
                    : useSq4Mmap
                        ? (useMrlMmap
                            ? CompactVectorIndex.DotSq4PreQuantized256(store.GetSq4VectorSpan(rIdx[k]), rScale[k], qMrlInt16, queryScaleMrl)
                            : CompactVectorIndex.DotSq4PreQuantized(store.GetSq4VectorSpan(rIdx[k]), rScale[k], qInt16, queryScale))
                        : (useMrlMmap
                            ? CompactVectorIndex.DotInt8PreQuantized256(store.GetVectorSpan(rIdx[k]), rScale[k], qMrlInt16, queryScaleMrl)
                            : CompactVectorIndex.DotInt8PreQuantized(store.GetVectorSpan(rIdx[k]), rScale[k], qInt16, queryScale));
                RecordAnn(rFileId[k], rUnitHash[k], rChannelId[k], rSegId[k], cosine);
            }
        }
        finally
        {
            for (int w = 0; w < workerCount; w++)
                if (workerHeaps[w] is { } wh)
                    ArrayPool<(int Dist, int GlobalIdx)>.Shared.Return(wh);
            if (globalHeap is not null)
                ArrayPool<(int Dist, int GlobalIdx)>.Shared.Return(globalHeap);
        }

        // Always include live delta chunks in the exact same projection space (MRL-256 vs 768d) as mmap chunks.
        if (index.ChunkCount > index.MmapChunkCount)
        {
            ScanCompactChunks(index, index.MmapChunkCount, index.ChunkCount, files, qInt16, queryScale, null, best, ct, skipScopeCheck,
                useMrlMmap ? qMrlInt16 : default,
                useMrlMmap ? queryScaleMrl : 0f);
        }

        // Stage 1B: Contiguous L2-resident background calibration sample (zero random-stride OS page faults)
        var sampleByChannel = new Dictionary<byte, List<(long FileId, double Cosine)>>();
        var pooledTextSamples = new List<(long FileId, double Cosine)>(1024);
        var totalSampleFiles = new HashSet<long>();
        static bool IsTextModalityChannel(string ch) => ch is not ("page-visual" or "image" or "audio");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void RecordSample(long fileId, byte channelId, double cosine)
        {
            if (!sampleByChannel.TryGetValue(channelId, out var sList))
                sampleByChannel[channelId] = sList = [];
            sList.Add((fileId, cosine));
            string chName = channelId < index.Channels.Count ? index.Channels[channelId] : "text";
            if (IsTextModalityChannel(chName))
                pooledTextSamples.Add((fileId, cosine));
        }

        Span<int> mIdx = stackalloc int[4];
        Span<float> mScale = stackalloc float[4];
        Span<long> mFileId = stackalloc long[4];
        Span<byte> mChannelId = stackalloc byte[4];
        Span<double> mCos = stackalloc double[4];
        int mCount = 0;

        Span<int> fIdx = stackalloc int[4];
        Span<float> fScale = stackalloc float[4];
        Span<long> fFileId = stackalloc long[4];
        Span<byte> fChannelId = stackalloc byte[4];
        Span<double> fCos = stackalloc double[4];
        int fCount = 0;

        var calCache = store.GetOrBuildCalibrationSamples();
        var calVecs = calCache.Vectors.AsSpan();
        var calSq4Vecs = (calCache.Sq4Vectors ?? Array.Empty<byte>()).AsSpan();
        int calDim = calCache.StoredDimension;
        bool calIsSq4 = calCache.IsSq4;
        bool calIsSq4G32 = calCache.IsSq4Group32;
        int calSq4Stride = calIsSq4G32 ? CompactVectorIndex.Sq4Group32ByteStride(calDim) : (calDim >> 1);
        int matchedSamples = 0;
        for (int i = 0; i < calCache.Count; i++)
        {
            int gIdx = calCache.GlobalIndices[i];
            if (index.IsMmapTombstoned(gIdx)) continue;
            long fid = calCache.FileIds[i];
            if (fid < 0) continue;
            if (!skipScopeCheck && !files.ContainsKey(fid)) continue;
            matchedSamples++;
            totalSampleFiles.Add(fid);
            if (useMrlMmap && calDim == CompactVectorIndex.MrlDimension)
            {
                mIdx[mCount] = i;
                mScale[mCount] = calCache.Scales[i];
                mFileId[mCount] = fid;
                mChannelId[mCount] = calCache.ChannelIds[i];
                mCount++;
                if (mCount == 4)
                {
                    if (calIsSq4G32)
                        CompactVectorIndex.DotSq4Group32PreQuantized256_4x(
                            calSq4Vecs.Slice(mIdx[0] * calSq4Stride, calSq4Stride),
                            calSq4Vecs.Slice(mIdx[1] * calSq4Stride, calSq4Stride),
                            calSq4Vecs.Slice(mIdx[2] * calSq4Stride, calSq4Stride),
                            calSq4Vecs.Slice(mIdx[3] * calSq4Stride, calSq4Stride),
                            qMrlInt16, queryScaleMrl,
                            out mCos[0], out mCos[1], out mCos[2], out mCos[3]);
                    else if (calIsSq4)
                        CompactVectorIndex.DotSq4PreQuantized256_4x(
                            calSq4Vecs.Slice(mIdx[0] * calSq4Stride, calSq4Stride), mScale[0],
                            calSq4Vecs.Slice(mIdx[1] * calSq4Stride, calSq4Stride), mScale[1],
                            calSq4Vecs.Slice(mIdx[2] * calSq4Stride, calSq4Stride), mScale[2],
                            calSq4Vecs.Slice(mIdx[3] * calSq4Stride, calSq4Stride), mScale[3],
                            qMrlInt16, queryScaleMrl,
                            out mCos[0], out mCos[1], out mCos[2], out mCos[3]);
                    else
                        CompactVectorIndex.DotInt8PreQuantized256_4x(
                            calVecs.Slice(mIdx[0] * calDim, calDim), mScale[0],
                            calVecs.Slice(mIdx[1] * calDim, calDim), mScale[1],
                            calVecs.Slice(mIdx[2] * calDim, calDim), mScale[2],
                            calVecs.Slice(mIdx[3] * calDim, calDim), mScale[3],
                            qMrlInt16, queryScaleMrl,
                            out mCos[0], out mCos[1], out mCos[2], out mCos[3]);
                    for (int k = 0; k < 4; k++)
                        RecordSample(mFileId[k], mChannelId[k], mCos[k]);
                    mCount = 0;
                }
            }
            else
            {
                fIdx[fCount] = i;
                fScale[fCount] = calCache.Scales[i];
                fFileId[fCount] = fid;
                fChannelId[fCount] = calCache.ChannelIds[i];
                fCount++;
                if (fCount == 4)
                {
                    if (calIsSq4G32)
                        CompactVectorIndex.DotSq4Group32PreQuantized4x(
                            calSq4Vecs.Slice(fIdx[0] * calSq4Stride, calSq4Stride),
                            calSq4Vecs.Slice(fIdx[1] * calSq4Stride, calSq4Stride),
                            calSq4Vecs.Slice(fIdx[2] * calSq4Stride, calSq4Stride),
                            calSq4Vecs.Slice(fIdx[3] * calSq4Stride, calSq4Stride),
                            qInt16, queryScale,
                            out fCos[0], out fCos[1], out fCos[2], out fCos[3]);
                    else if (calIsSq4)
                        CompactVectorIndex.DotSq4PreQuantized4x(
                            calSq4Vecs.Slice(fIdx[0] * calSq4Stride, calSq4Stride), fScale[0],
                            calSq4Vecs.Slice(fIdx[1] * calSq4Stride, calSq4Stride), fScale[1],
                            calSq4Vecs.Slice(fIdx[2] * calSq4Stride, calSq4Stride), fScale[2],
                            calSq4Vecs.Slice(fIdx[3] * calSq4Stride, calSq4Stride), fScale[3],
                            qInt16, queryScale,
                            out fCos[0], out fCos[1], out fCos[2], out fCos[3]);
                    else
                        CompactVectorIndex.DotInt8PreQuantized4x(
                            calVecs.Slice(fIdx[0] * calDim, calDim), fScale[0],
                            calVecs.Slice(fIdx[1] * calDim, calDim), fScale[1],
                            calVecs.Slice(fIdx[2] * calDim, calDim), fScale[2],
                            calVecs.Slice(fIdx[3] * calDim, calDim), fScale[3],
                            qInt16, queryScale,
                            out fCos[0], out fCos[1], out fCos[2], out fCos[3]);
                    for (int k = 0; k < 4; k++)
                        RecordSample(fFileId[k], fChannelId[k], fCos[k]);
                    fCount = 0;
                }
            }
        }
        for (int k = 0; k < mCount; k++)
            RecordSample(mFileId[k], mChannelId[k], calIsSq4G32
                ? CompactVectorIndex.DotSq4Group32PreQuantized256(calSq4Vecs.Slice(mIdx[k] * calSq4Stride, calSq4Stride), qMrlInt16, queryScaleMrl)
                : calIsSq4
                    ? CompactVectorIndex.DotSq4PreQuantized256(calSq4Vecs.Slice(mIdx[k] * calSq4Stride, calSq4Stride), mScale[k], qMrlInt16, queryScaleMrl)
                    : CompactVectorIndex.DotInt8PreQuantized256(calVecs.Slice(mIdx[k] * calDim, calDim), mScale[k], qMrlInt16, queryScaleMrl));
        for (int k = 0; k < fCount; k++)
            RecordSample(fFileId[k], fChannelId[k], calIsSq4G32
                ? CompactVectorIndex.DotSq4Group32PreQuantized768(calSq4Vecs.Slice(fIdx[k] * calSq4Stride, calSq4Stride), qInt16, queryScale)
                : calIsSq4
                    ? CompactVectorIndex.DotSq4PreQuantized(calSq4Vecs.Slice(fIdx[k] * calSq4Stride, calSq4Stride), fScale[k], qInt16, queryScale)
                    : CompactVectorIndex.DotInt8PreQuantized(calVecs.Slice(fIdx[k] * calDim, calDim), fScale[k], qInt16, queryScale));
        mCount = 0;
        fCount = 0;

        // Include strided delta vectors or fall back to scoped strided scan when scope matches few global samples.
        bool needScopedFallback = !skipScopeCheck && matchedSamples < 64 && index.Count > 0;
        if (needScopedFallback || index.Count > mmapCount)
        {
            int startIdx = needScopedFallback ? 0 : mmapCount;
            int spanCount = index.Count - startIdx;
            int step = needScopedFallback
                ? Math.Max(1, index.Count / 1024)
                : Math.Max(1, spanCount / 128);
            if (needScopedFallback)
            {
                sampleByChannel.Clear();
                pooledTextSamples.Clear();
                totalSampleFiles.Clear();
            }
            for (int idx = startIdx; idx < index.Count; idx += step)
            {
                if (idx < mmapCount && index.IsMmapTombstoned(idx)) continue;
                var m = index.GetMeta(idx);
                if (m.FileId < 0) continue;
                if (!skipScopeCheck && !files.ContainsKey(m.FileId)) continue;
                totalSampleFiles.Add(m.FileId);
                if (idx < mmapCount && useMrlMmap)
                {
                    mIdx[mCount] = idx;
                    mScale[mCount] = m.Scale;
                    mFileId[mCount] = m.FileId;
                    mChannelId[mCount] = m.ChannelId;
                    mCount++;
                    if (mCount == 4)
                    {
                        if (useSq4G32Mmap)
                            CompactVectorIndex.DotSq4Group32PreQuantized256_4x(
                                store.GetSq4Group32VectorSpan(mIdx[0]),
                                store.GetSq4Group32VectorSpan(mIdx[1]),
                                store.GetSq4Group32VectorSpan(mIdx[2]),
                                store.GetSq4Group32VectorSpan(mIdx[3]),
                                qMrlInt16, queryScaleMrl,
                                out mCos[0], out mCos[1], out mCos[2], out mCos[3]);
                        else if (useSq4Mmap)
                            CompactVectorIndex.DotSq4PreQuantized256_4x(
                                store.GetSq4VectorSpan(mIdx[0]), mScale[0],
                                store.GetSq4VectorSpan(mIdx[1]), mScale[1],
                                store.GetSq4VectorSpan(mIdx[2]), mScale[2],
                                store.GetSq4VectorSpan(mIdx[3]), mScale[3],
                                qMrlInt16, queryScaleMrl,
                                out mCos[0], out mCos[1], out mCos[2], out mCos[3]);
                        else
                            CompactVectorIndex.DotInt8PreQuantized256_4x(
                                index.GetVectorSpan(mIdx[0]), mScale[0],
                                index.GetVectorSpan(mIdx[1]), mScale[1],
                                index.GetVectorSpan(mIdx[2]), mScale[2],
                                index.GetVectorSpan(mIdx[3]), mScale[3],
                                qMrlInt16, queryScaleMrl,
                                out mCos[0], out mCos[1], out mCos[2], out mCos[3]);
                        for (int k = 0; k < 4; k++)
                            RecordSample(mFileId[k], mChannelId[k], mCos[k]);
                        mCount = 0;
                    }
                }
                else
                {
                    fIdx[fCount] = idx;
                    fScale[fCount] = m.Scale;
                    fFileId[fCount] = m.FileId;
                    fChannelId[fCount] = m.ChannelId;
                    fCount++;
                    if (fCount == 4)
                    {
                        if (useSq4G32Mmap && fIdx[0] < mmapCount && fIdx[1] < mmapCount && fIdx[2] < mmapCount && fIdx[3] < mmapCount)
                            CompactVectorIndex.DotSq4Group32PreQuantized4x(
                                store.GetSq4Group32VectorSpan(fIdx[0]),
                                store.GetSq4Group32VectorSpan(fIdx[1]),
                                store.GetSq4Group32VectorSpan(fIdx[2]),
                                store.GetSq4Group32VectorSpan(fIdx[3]),
                                qInt16, queryScale,
                                out fCos[0], out fCos[1], out fCos[2], out fCos[3]);
                        else if (useSq4G32Mmap)
                        {
                            for (int k = 0; k < 4; k++)
                                fCos[k] = fIdx[k] < mmapCount
                                    ? CompactVectorIndex.DotSq4Group32PreQuantized768(store.GetSq4Group32VectorSpan(fIdx[k]), qInt16, queryScale)
                                    : CompactVectorIndex.DotInt8PreQuantized(index.GetVectorSpan(fIdx[k]), fScale[k], qInt16, queryScale);
                        }
                        else if (useSq4Mmap && fIdx[0] < mmapCount && fIdx[1] < mmapCount && fIdx[2] < mmapCount && fIdx[3] < mmapCount)
                            CompactVectorIndex.DotSq4PreQuantized4x(
                                store.GetSq4VectorSpan(fIdx[0]), fScale[0],
                                store.GetSq4VectorSpan(fIdx[1]), fScale[1],
                                store.GetSq4VectorSpan(fIdx[2]), fScale[2],
                                store.GetSq4VectorSpan(fIdx[3]), fScale[3],
                                qInt16, queryScale,
                                out fCos[0], out fCos[1], out fCos[2], out fCos[3]);
                        else if (useSq4Mmap)
                        {
                            for (int k = 0; k < 4; k++)
                                fCos[k] = fIdx[k] < mmapCount
                                    ? CompactVectorIndex.DotSq4PreQuantized(store.GetSq4VectorSpan(fIdx[k]), fScale[k], qInt16, queryScale)
                                    : CompactVectorIndex.DotInt8PreQuantized(index.GetVectorSpan(fIdx[k]), fScale[k], qInt16, queryScale);
                        }
                        else
                            CompactVectorIndex.DotInt8PreQuantized4x(
                                index.GetVectorSpan(fIdx[0]), fScale[0],
                                index.GetVectorSpan(fIdx[1]), fScale[1],
                                index.GetVectorSpan(fIdx[2]), fScale[2],
                                index.GetVectorSpan(fIdx[3]), fScale[3],
                                qInt16, queryScale,
                                out fCos[0], out fCos[1], out fCos[2], out fCos[3]);
                        for (int k = 0; k < 4; k++)
                            RecordSample(fFileId[k], fChannelId[k], fCos[k]);
                        fCount = 0;
                    }
                }
            }
            for (int k = 0; k < mCount; k++)
                RecordSample(mFileId[k], mChannelId[k], useSq4G32Mmap
                    ? CompactVectorIndex.DotSq4Group32PreQuantized256(store.GetSq4Group32VectorSpan(mIdx[k]), qMrlInt16, queryScaleMrl)
                    : useSq4Mmap
                        ? CompactVectorIndex.DotSq4PreQuantized256(store.GetSq4VectorSpan(mIdx[k]), mScale[k], qMrlInt16, queryScaleMrl)
                        : CompactVectorIndex.DotInt8PreQuantized256(index.GetVectorSpan(mIdx[k]), mScale[k], qMrlInt16, queryScaleMrl));
            for (int k = 0; k < fCount; k++)
                RecordSample(fFileId[k], fChannelId[k], (useSq4G32Mmap && fIdx[k] < mmapCount)
                    ? CompactVectorIndex.DotSq4Group32PreQuantized768(store.GetSq4Group32VectorSpan(fIdx[k]), qInt16, queryScale)
                    : (useSq4Mmap && fIdx[k] < mmapCount)
                        ? CompactVectorIndex.DotSq4PreQuantized(store.GetSq4VectorSpan(fIdx[k]), fScale[k], qInt16, queryScale)
                        : CompactVectorIndex.DotInt8PreQuantized(index.GetVectorSpan(fIdx[k]), fScale[k], qInt16, queryScale));
        }

        var byChannel = new Dictionary<byte, List<(long SegmentId, long FileId, ulong UnitHash, double Cosine)>>();
        foreach (var kv in best)
        {
            if (!byChannel.TryGetValue(kv.Key.ChannelId, out var list))
                byChannel[kv.Key.ChannelId] = list = [];
            list.Add((kv.Value.SegmentId, kv.Key.FileId, kv.Key.UnitHash, kv.Value.Cosine));
        }

        var groups = new List<CompactChannelGroup>(byChannel.Count);
        foreach (var kv in byChannel)
        {
            var list = kv.Value;
            string channelName = kv.Key < index.Channels.Count ? index.Channels[kv.Key] : "text";
            double center, deviation, threshold;
            bool small;
            if (sampleByChannel.TryGetValue(kv.Key, out var sList) && sList.Count >= MinCalibratedUnits)
            {
                int sampleUniqueFiles = sList.Select(x => x.FileId).Distinct().Count();
                int estPop = sampleByChannel.Count == 1
                    ? files.Count
                    : Math.Max(sampleUniqueFiles, (int)Math.Round(files.Count * (sampleUniqueFiles / (double)Math.Max(1, totalSampleFiles.Count))));
                CalibrateCosineStats(sList, sList.Count, out center, out deviation, out threshold, out small, overridePopSize: estPop);
            }
            else if (IsTextModalityChannel(channelName) && pooledTextSamples.Count >= MinCalibratedUnits)
            {
                CalibrateCosineStats(pooledTextSamples, pooledTextSamples.Count, out center, out deviation, out threshold, out small, overridePopSize: files.Count);
            }
            else
            {
                CalibrateCosineStats(list.Select(item => (item.FileId, item.Cosine)), list.Count, out center, out deviation, out threshold, out small);
            }

            var winners = new List<CompactWinner>();
            foreach (var item in list)
            {
                EvaluateCalibratedScore(item.Cosine, center, deviation, threshold, small, out double rank, out bool accepted);
                if (accepted) winners.Add(new CompactWinner(item.SegmentId, item.FileId, rank, item.UnitHash, item.Cosine));
            }
            if (winners.Count == 0) continue;
            winners.Sort((a, b) =>
            {
                int cmp = b.Rank.CompareTo(a.Rank);
                if (cmp != 0) return cmp;
                cmp = a.FileId.CompareTo(b.FileId);
                return cmp != 0 ? cmp : a.SegmentId.CompareTo(b.SegmentId);
            });
            if (winners.Count > channelLimit) winners.RemoveRange(channelLimit, winners.Count - channelLimit);
            groups.Add(new CompactChannelGroup(channelName, small, winners));
        }
        return groups;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void HeapPushMax((int Dist, int GlobalIdx)[] heap, ref int count, int dist, int globalIdx)
    {
        int i = count++;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (heap[p].Dist >= dist) break;
            heap[i] = heap[p];
            i = p;
        }
        heap[i] = (dist, globalIdx);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void HeapReplaceMax((int Dist, int GlobalIdx)[] heap, int count, int dist, int globalIdx)
    {
        int i = 0;
        int half = count >> 1;
        while (i < half)
        {
            int child = (i << 1) + 1;
            int right = child + 1;
            if (right < count && heap[right].Dist > heap[child].Dist)
                child = right;
            if (dist >= heap[child].Dist) break;
            heap[i] = heap[child];
            i = child;
        }
        heap[i] = (dist, globalIdx);
    }
}

/// <summary>SIMD dot product over embedding vectors; the query path scans every candidate vector.</summary>
internal static class VectorMath
{
    internal static double Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (left.Length != right.Length) throw new ArgumentException("Vector lengths differ.");
        int i = 0;
        if (System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated && left.Length >= 32)
        {
            var sum0 = System.Runtime.Intrinsics.Vector512<float>.Zero;
            var sum1 = System.Runtime.Intrinsics.Vector512<float>.Zero;
            for (; i <= left.Length - 32; i += 32)
            {
                var l0 = System.Runtime.Intrinsics.Vector512.Create(left.Slice(i, 16));
                var r0 = System.Runtime.Intrinsics.Vector512.Create(right.Slice(i, 16));
                var l1 = System.Runtime.Intrinsics.Vector512.Create(left.Slice(i + 16, 16));
                var r1 = System.Runtime.Intrinsics.Vector512.Create(right.Slice(i + 16, 16));
                sum0 += l0 * r0;
                sum1 += l1 * r1;
            }
            double total512 = System.Runtime.Intrinsics.Vector512.Sum(sum0 + sum1);
            for (; i < left.Length; i++) total512 += (double)left[i] * right[i];
            return total512;
        }
        int width = System.Numerics.Vector<float>.Count;
        var sum = System.Numerics.Vector<float>.Zero;
        for (; i <= left.Length - width; i += width)
            sum += new System.Numerics.Vector<float>(left.Slice(i, width)) * new System.Numerics.Vector<float>(right.Slice(i, width));
        double total = System.Numerics.Vector.Sum(sum);
        for (; i < left.Length; i++) total += (double)left[i] * right[i];
        return total;
    }

    /// <summary>Dot product between a normalized float query vector and an int8 scalar-quantized vector blob.</summary>
    internal static double DotInt8(ReadOnlySpan<float> query, ReadOnlySpan<byte> quantized)
    {
        if (query.Length != VectorContract.Dimension || quantized.Length != VectorContract.Int8ByteCount)
            throw new ArgumentException("Vector dimensions mismatch for int8 dot product.");
        float scale = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(quantized[..4]);
        var qBytes = quantized[4..];
        double sum = 0;
        for (int i = 0; i < VectorContract.Dimension; i++)
        {
            sum += (double)query[i] * (sbyte)qBytes[i];
        }
        return sum * scale;
    }
}

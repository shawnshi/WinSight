using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using WinSight.Core;

namespace WinSight.Infrastructure.Storage;

internal readonly record struct VectorMeta(
    long SegmentId,
    long FileId,
    float Scale,
    ulong UnitHash,
    byte ChannelId);

/// <summary>
/// Bounded, chunked Int8 vector store decoupling full-corpus semantic scan memory (~796 B/vector)
/// from SQLite text excerpts and source-anchor JSON payloads (hydrated on hit only), with optional
/// zero-copy OS memory-mapped (.vecbin) backing for instant cold load.
/// </summary>
internal sealed unsafe class CompactVectorIndex
{
    internal const int Dimension = 768;
    internal const int ChunkCapacity = 64;
    private const uint VecBinMagic = 0x42565357; // "WSVB"
    private const int VecBinVersion = 1;
    private const int PackedMetaStride = 32;

    internal sealed class MmapVectorStore : IDisposable
    {
        private readonly object sync = new();
        private readonly MemoryMappedFile mmf;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly byte* basePtr;
        private readonly long metaOffset;
        private readonly long vectorsOffset;
        private int refCount = 1;
        private bool pointerAcquired;
        private bool released;

        internal int VectorCount { get; }

        private MmapVectorStore(MemoryMappedFile mmf, MemoryMappedViewAccessor accessor, byte* basePtr, int vectorCount, long metaOffset, long vectorsOffset)
        {
            this.mmf = mmf;
            this.accessor = accessor;
            this.basePtr = basePtr;
            pointerAcquired = true;
            VectorCount = vectorCount;
            this.metaOffset = metaOffset;
            this.vectorsOffset = vectorsOffset;
        }

        internal static MmapVectorStore Open(string path, int vectorCount, long metaOffset, long vectorsOffset)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? accessor = null;
            byte* ptr = null;
            bool acquired = false;
            try
            {
                mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
                accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                acquired = true;
                return new MmapVectorStore(mmf, accessor, ptr, vectorCount, metaOffset, vectorsOffset);
            }
            catch
            {
                if (acquired && accessor is not null) accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                accessor?.Dispose();
                mmf?.Dispose();
                if (mmf is null) fs.Dispose();
                throw;
            }
        }

        internal bool TryAddRef()
        {
            lock (sync)
            {
                if (released || refCount <= 0) return false;
                refCount++;
                return true;
            }
        }

        internal void Release()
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

        public void Dispose() => Release();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<sbyte> GetVectorSpan(int index) =>
            new(basePtr + vectorsOffset + (long)index * Dimension, Dimension);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal VectorMeta GetMeta(int index)
        {
            byte* p = basePtr + metaOffset + (long)index * PackedMetaStride;
            long segId = Unsafe.ReadUnaligned<long>(p);
            long fileId = Unsafe.ReadUnaligned<long>(p + 8);
            ulong unitHash = Unsafe.ReadUnaligned<ulong>(p + 16);
            float scale = Unsafe.ReadUnaligned<float>(p + 24);
            byte channelId = *(p + 28);
            return new VectorMeta(segId, fileId, scale, unitHash, channelId);
        }
    }

    internal sealed class MmapLease(MmapVectorStore? store) : IDisposable
    {
        private MmapVectorStore? store = store;
        public void Dispose() => Interlocked.Exchange(ref store, null)?.Release();
    }

    private readonly Dictionary<long, IndexedFile> files;
    private readonly Dictionary<string, long> fileIdByPath;
    private readonly List<string> channels = [];
    private readonly Dictionary<string, byte> channelIds = new(StringComparer.Ordinal);
    private readonly List<sbyte[]> vectorChunks = [];
    private readonly List<VectorMeta[]> metaChunks = [];
    private readonly HashSet<int> ownedMetaChunks = [];
    private readonly MmapVectorStore? mmapStore;
    private readonly int mmapCount;
    private HashSet<int>? mmapTombstones;
    private Dictionary<int, (ulong UnitHash, byte ChannelId)>? mmapMetaOverrides;
    private int count;
    private int tombstones;
    private int mmapReleased;

    internal CompactVectorIndex(Dictionary<long, IndexedFile> files)
    {
        this.files = files;
        fileIdByPath = new Dictionary<string, long>(files.Count, StringComparer.Ordinal);
        foreach (var kv in files)
            fileIdByPath[kv.Value.Path] = kv.Key;
    }

    private CompactVectorIndex(
        Dictionary<long, IndexedFile> files,
        Dictionary<string, long> fileIdByPath,
        List<string> channels,
        Dictionary<string, byte> channelIds,
        List<sbyte[]> vectorChunks,
        List<VectorMeta[]> metaChunks,
        MmapVectorStore? mmapStore,
        int mmapCount,
        HashSet<int>? mmapTombstones,
        Dictionary<int, (ulong UnitHash, byte ChannelId)>? mmapMetaOverrides,
        int count,
        int tombstones)
    {
        this.files = files;
        this.fileIdByPath = fileIdByPath;
        this.channels = channels;
        this.channelIds = channelIds;
        this.vectorChunks = vectorChunks;
        this.metaChunks = metaChunks;
        this.mmapStore = mmapStore;
        this.mmapCount = mmapCount;
        this.mmapTombstones = mmapTombstones is null ? null : new HashSet<int>(mmapTombstones);
        this.mmapMetaOverrides = mmapMetaOverrides is null ? null : new Dictionary<int, (ulong, byte)>(mmapMetaOverrides);
        this.count = count;
        this.tombstones = tombstones;
    }

    internal bool HasMmapBacking => mmapStore is not null;

    internal void ReleaseMmap()
    {
        if (Interlocked.Exchange(ref mmapReleased, 1) == 0)
            mmapStore?.Release();
    }

    internal bool TryPinMmap(out MmapLease lease)
    {
        if (mmapStore is null)
        {
            lease = new MmapLease(null);
            return true;
        }
        if (mmapStore.TryAddRef())
        {
            lease = new MmapLease(mmapStore);
            return true;
        }
        lease = new MmapLease(null);
        return false;
    }

    internal MmapLease PinMmap() => TryPinMmap(out var lease) ? lease : throw new ObjectDisposedException(nameof(CompactVectorIndex));

    /// <summary>
    /// Creates an isolated copy for CoW patching so concurrent readers holding the previous snapshot
    /// never observe dictionary corruption or torn chunk writes.
    /// </summary>
    internal CompactVectorIndex CloneForMutation()
    {
        MmapVectorStore? sharedStore = null;
        if (mmapStore is not null)
        {
            if (!mmapStore.TryAddRef())
                throw new ObjectDisposedException(nameof(CompactVectorIndex));
            sharedStore = mmapStore;
        }
        var copy = new CompactVectorIndex(
            new Dictionary<long, IndexedFile>(files),
            new Dictionary<string, long>(fileIdByPath, StringComparer.Ordinal),
            new List<string>(channels),
            new Dictionary<string, byte>(channelIds, StringComparer.Ordinal),
            new List<sbyte[]>(vectorChunks),
            new List<VectorMeta[]>(metaChunks),
            sharedStore,
            sharedStore is null ? 0 : mmapCount,
            sharedStore is null ? null : mmapTombstones,
            sharedStore is null ? null : mmapMetaOverrides,
            count,
            tombstones);
        int deltaCount = count - mmapCount;
        if (copy.vectorChunks.Count > 0 && deltaCount % ChunkCapacity != 0)
        {
            int tail = copy.vectorChunks.Count - 1;
            copy.vectorChunks[tail] = (sbyte[])copy.vectorChunks[tail].Clone();
            copy.metaChunks[tail] = (VectorMeta[])copy.metaChunks[tail].Clone();
            copy.ownedMetaChunks.Add(tail);
        }
        return copy;
    }

    internal IReadOnlyDictionary<long, IndexedFile> Files => files;
    internal IReadOnlyList<string> Channels => channels;
    internal int Count => count;
    internal int Tombstones => tombstones;

    internal byte InternChannel(string channel)
    {
        if (channelIds.TryGetValue(channel, out var id)) return id;
        if (channels.Count >= 250) return 0;
        id = (byte)channels.Count;
        channels.Add(channel);
        channelIds[channel] = id;
        return id;
    }

    internal void Add(long segmentId, long fileId, ulong unitHash, byte channelId, ReadOnlySpan<sbyte> quantized, float scale)
    {
        int deltaIndex = count - mmapCount;
        int chunkIdx = deltaIndex / ChunkCapacity;
        int slotIdx = deltaIndex % ChunkCapacity;
        if (chunkIdx >= vectorChunks.Count)
        {
            vectorChunks.Add(new sbyte[ChunkCapacity * Dimension]);
            metaChunks.Add(new VectorMeta[ChunkCapacity]);
            ownedMetaChunks.Add(chunkIdx);
        }
        quantized.CopyTo(vectorChunks[chunkIdx].AsSpan(slotIdx * Dimension, Dimension));
        metaChunks[chunkIdx][slotIdx] = new VectorMeta(segmentId, fileId, scale, unitHash, channelId);
        count++;
    }

    internal void UpdateAnchorMeta(int globalIndex, ulong unitHash, byte channelId)
    {
        if (globalIndex < mmapCount)
        {
            mmapMetaOverrides ??= new Dictionary<int, (ulong UnitHash, byte ChannelId)>();
            mmapMetaOverrides[globalIndex] = (unitHash, channelId);
            return;
        }
        int deltaIndex = globalIndex - mmapCount;
        int c = deltaIndex / ChunkCapacity;
        int s = deltaIndex % ChunkCapacity;
        var metas = metaChunks[c];
        if (ownedMetaChunks.Add(c))
        {
            metas = (VectorMeta[])metas.Clone();
            metaChunks[c] = metas;
        }
        metas[s] = metas[s] with { UnitHash = unitHash, ChannelId = channelId };
    }

    internal void MarkFilesRemoved(IEnumerable<string> paths)
    {
        HashSet<long>? removedIds = null;
        foreach (var path in paths)
        {
            if (!fileIdByPath.TryGetValue(path, out var fileId)) continue;
            removedIds ??= [];
            removedIds.Add(fileId);
            files.Remove(fileId);
            fileIdByPath.Remove(path);
        }
        if (removedIds is null || removedIds.Count == 0) return;

        if (mmapStore is not null)
        {
            for (int i = 0; i < mmapCount; i++)
            {
                if (mmapTombstones is not null && mmapTombstones.Contains(i)) continue;
                var m = mmapStore.GetMeta(i);
                if (removedIds.Contains(m.FileId))
                {
                    mmapTombstones ??= [];
                    if (mmapTombstones.Add(i)) tombstones++;
                }
            }
        }
        int deltaCount = count - mmapCount;
        for (int c = 0; c < metaChunks.Count; c++)
        {
            var metas = metaChunks[c];
            int limit = c == metaChunks.Count - 1 ? deltaCount - c * ChunkCapacity : ChunkCapacity;
            for (int i = 0; i < limit; i++)
            {
                if (removedIds.Contains(metas[i].FileId))
                {
                    if (ownedMetaChunks.Add(c))
                    {
                        metas = (VectorMeta[])metas.Clone();
                        metaChunks[c] = metas;
                    }
                    metas[i] = metas[i] with { FileId = -1 };
                    tombstones++;
                }
            }
        }
    }

    internal void MarkFileRemoved(string path)
    {
        if (!fileIdByPath.TryGetValue(path, out var fileId)) return;
        MarkFileRemoved(fileId);
        files.Remove(fileId);
        fileIdByPath.Remove(path);
    }

    internal void MarkFileRemoved(long fileId)
    {
        if (mmapStore is not null)
        {
            for (int i = 0; i < mmapCount; i++)
            {
                if (mmapTombstones is not null && mmapTombstones.Contains(i)) continue;
                var m = mmapStore.GetMeta(i);
                if (m.FileId == fileId)
                {
                    mmapTombstones ??= [];
                    if (mmapTombstones.Add(i)) tombstones++;
                }
            }
        }
        int deltaCount = count - mmapCount;
        for (int c = 0; c < metaChunks.Count; c++)
        {
            var metas = metaChunks[c];
            int limit = c == metaChunks.Count - 1 ? deltaCount - c * ChunkCapacity : ChunkCapacity;
            for (int i = 0; i < limit; i++)
            {
                if (metas[i].FileId == fileId)
                {
                    if (ownedMetaChunks.Add(c))
                    {
                        metas = (VectorMeta[])metas.Clone();
                        metaChunks[c] = metas;
                    }
                    metas[i] = metas[i] with { FileId = -1 };
                    tombstones++;
                }
            }
        }
    }

    internal void UpsertHeader(IndexedFile header)
    {
        if (fileIdByPath.TryGetValue(header.Path, out var oldId) && oldId != header.Id)
        {
            MarkFileRemoved(oldId);
            files.Remove(oldId);
        }
        files[header.Id] = header;
        fileIdByPath[header.Path] = header.Id;
    }

    internal bool NeedsCompaction => tombstones > 4096 && tombstones * 4 > count;

    internal CompactVectorIndex Compact()
    {
        var fresh = new CompactVectorIndex(new Dictionary<long, IndexedFile>(files));
        foreach (var ch in channels) fresh.InternChannel(ch);
        if (mmapStore is not null)
        {
            for (int i = 0; i < mmapCount; i++)
            {
                if (mmapTombstones is not null && mmapTombstones.Contains(i)) continue;
                var m = GetMmapMeta(i);
                if (m.FileId < 0 || !files.ContainsKey(m.FileId)) continue;
                fresh.Add(m.SegmentId, m.FileId, m.UnitHash, m.ChannelId, mmapStore.GetVectorSpan(i), m.Scale);
            }
        }
        int deltaCount = count - mmapCount;
        for (int c = 0; c < metaChunks.Count; c++)
        {
            var metas = metaChunks[c];
            var vecs = vectorChunks[c];
            int limit = c == metaChunks.Count - 1 ? deltaCount - c * ChunkCapacity : ChunkCapacity;
            for (int i = 0; i < limit; i++)
            {
                var m = metas[i];
                if (m.FileId < 0 || !files.ContainsKey(m.FileId)) continue;
                fresh.Add(m.SegmentId, m.FileId, m.UnitHash, m.ChannelId, vecs.AsSpan(i * Dimension, Dimension), m.Scale);
            }
        }
        return fresh;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private VectorMeta GetMmapMeta(int idx)
    {
        if (mmapTombstones is not null && mmapTombstones.Contains(idx))
            return new VectorMeta(0, -1, 0f, 0, 0);
        var m = mmapStore!.GetMeta(idx);
        if (mmapMetaOverrides is not null && mmapMetaOverrides.TryGetValue(idx, out var ov))
            return m with { UnitHash = ov.UnitHash, ChannelId = ov.ChannelId };
        return m;
    }

    internal ReadOnlySpan<sbyte> GetVectorSpan(int globalIndex)
    {
        if (globalIndex < mmapCount)
            return mmapStore!.GetVectorSpan(globalIndex);
        int deltaIndex = globalIndex - mmapCount;
        int c = deltaIndex / ChunkCapacity;
        int s = deltaIndex % ChunkCapacity;
        return vectorChunks[c].AsSpan(s * Dimension, Dimension);
    }

    internal VectorMeta GetMeta(int globalIndex)
    {
        if (globalIndex < mmapCount)
            return GetMmapMeta(globalIndex);
        int deltaIndex = globalIndex - mmapCount;
        int c = deltaIndex / ChunkCapacity;
        int s = deltaIndex % ChunkCapacity;
        return metaChunks[c][s];
    }

    internal int MmapChunkCount => mmapStore is null ? 0 : (mmapCount + ChunkCapacity - 1) / ChunkCapacity;
    internal int ChunkCount => MmapChunkCount + metaChunks.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsMmapChunk(int chunkIndex, out int startIdx, out int len)
    {
        int mmapChunks = MmapChunkCount;
        if (chunkIndex < mmapChunks)
        {
            startIdx = chunkIndex * ChunkCapacity;
            len = Math.Min(ChunkCapacity, mmapCount - startIdx);
            return true;
        }
        startIdx = 0;
        len = 0;
        return false;
    }

    internal (sbyte[] VecChunk, VectorMeta[] MetaChunk, int Length) GetDeltaChunk(int chunkIndex)
    {
        int deltaIdx = chunkIndex - MmapChunkCount;
        int deltaCount = count - mmapCount;
        int len = deltaIdx == metaChunks.Count - 1 ? deltaCount - deltaIdx * ChunkCapacity : ChunkCapacity;
        return (vectorChunks[deltaIdx], metaChunks[deltaIdx], len);
    }

    internal static bool TrySaveVecBin(string path, CompactVectorIndex index, string fingerprint, string profileId)
    {
        if (index.HasMmapBacking || index.Tombstones > 0 || index.Count == 0) return false;
        string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            byte[] fpBytes = Encoding.UTF8.GetBytes(fingerprint);
            byte[] profBytes = Encoding.UTF8.GetBytes(profileId);
            byte[][] chBytes = index.channels.Select(Encoding.UTF8.GetBytes).ToArray();
            long headerSize = 4 + 4 + 4 + 4 + 4 + 8 + 8 + 4 + profBytes.Length + 4 + fpBytes.Length;
            long channelsBytes = chBytes.Sum(b => 4L + b.Length);
            long metaOffset = (headerSize + channelsBytes + 63L) & ~63L;
            long metaBytes = (long)index.Count * PackedMetaStride;
            long vectorsOffset = (metaOffset + metaBytes + 63L) & ~63L;
            long totalFileSize = vectorsOffset + (long)index.Count * Dimension;

            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(VecBinMagic);
                bw.Write(VecBinVersion);
                bw.Write(Dimension);
                bw.Write(index.Count);
                bw.Write(chBytes.Length);
                bw.Write(metaOffset);
                bw.Write(vectorsOffset);
                bw.Write(profBytes.Length);
                bw.Write(profBytes);
                bw.Write(fpBytes.Length);
                bw.Write(fpBytes);
                foreach (var cb in chBytes)
                {
                    bw.Write(cb.Length);
                    bw.Write(cb);
                }
                while (fs.Position < metaOffset) bw.Write((byte)0);

                Span<byte> metaBuf = stackalloc byte[PackedMetaStride];
                for (int c = 0; c < index.metaChunks.Count; c++)
                {
                    var (_, metas, len) = index.GetDeltaChunk(c);
                    for (int i = 0; i < len; i++)
                    {
                        ref readonly var m = ref metas[i];
                        metaBuf.Clear();
                        BinaryPrimitives.WriteInt64LittleEndian(metaBuf, m.SegmentId);
                        BinaryPrimitives.WriteInt64LittleEndian(metaBuf[8..], m.FileId);
                        BinaryPrimitives.WriteUInt64LittleEndian(metaBuf[16..], m.UnitHash);
                        BinaryPrimitives.WriteSingleLittleEndian(metaBuf[24..], m.Scale);
                        metaBuf[28] = m.ChannelId;
                        fs.Write(metaBuf);
                    }
                }
                while (fs.Position < vectorsOffset) bw.Write((byte)0);

                for (int c = 0; c < index.vectorChunks.Count; c++)
                {
                    var (vecs, _, len) = index.GetDeltaChunk(c);
                    fs.Write(MemoryMarshal.AsBytes(vecs.AsSpan(0, len * Dimension)));
                }
                fs.Flush();
            }

            if (new FileInfo(tmp).Length != totalFileSize)
            {
                try { File.Delete(tmp); } catch { }
                return false;
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    internal static bool TryLoadVecBin(string path, Dictionary<long, IndexedFile> files, string expectedFingerprint, string expectedProfileId, out CompactVectorIndex? index)
    {
        index = null;
        if (!File.Exists(path)) return false;
        MmapVectorStore? store = null;
        try
        {
            long fileLen;
            int count, chCount;
            long metaOffset, vectorsOffset;
            var channels = new List<string>();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                fileLen = fs.Length;
                if (fileLen < 64) return false;
                using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
                if (br.ReadUInt32() != VecBinMagic || br.ReadInt32() != VecBinVersion || br.ReadInt32() != Dimension)
                    return false;
                count = br.ReadInt32();
                chCount = br.ReadInt32();
                metaOffset = br.ReadInt64();
                vectorsOffset = br.ReadInt64();
                if (count <= 0 || chCount is < 0 or > 255 || metaOffset < 40 || (metaOffset & 63) != 0 || (vectorsOffset & 63) != 0)
                    return false;
                long minVecOff = metaOffset + (long)count * PackedMetaStride;
                long expectedSize = vectorsOffset + (long)count * Dimension;
                if (vectorsOffset < minVecOff || fileLen < expectedSize)
                    return false;

                int profLen = br.ReadInt32();
                if (profLen is <= 0 or > 1024) return false;
                string profileId = Encoding.UTF8.GetString(br.ReadBytes(profLen));
                if (!string.Equals(profileId, expectedProfileId, StringComparison.Ordinal))
                    return false;

                int fpLen = br.ReadInt32();
                if (fpLen is <= 0 or > 1024) return false;
                string fingerprint = Encoding.UTF8.GetString(br.ReadBytes(fpLen));
                if (!string.Equals(fingerprint, expectedFingerprint, StringComparison.Ordinal))
                    return false;

                for (int i = 0; i < chCount; i++)
                {
                    int len = br.ReadInt32();
                    if (len is < 0 or > 1024) return false;
                    channels.Add(Encoding.UTF8.GetString(br.ReadBytes(len)));
                }
                if (fs.Position > metaOffset) return false;
            }

            store = MmapVectorStore.Open(path, count, metaOffset, vectorsOffset);
            var fileIdByPath = new Dictionary<string, long>(files.Count, StringComparer.Ordinal);
            foreach (var kv in files) fileIdByPath[kv.Value.Path] = kv.Key;
            var channelIds = new Dictionary<string, byte>(channels.Count, StringComparer.Ordinal);
            for (int i = 0; i < channels.Count; i++) channelIds[channels[i]] = (byte)i;

            index = new CompactVectorIndex(files, fileIdByPath, channels, channelIds, [], [], store, count, null, null, count, 0);
            store = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException)
        {
            store?.Release();
            return false;
        }
    }

    internal static void QuantizeFromBlob(byte[] blob, Span<float> scratch, Span<sbyte> dest, out float scale)
    {
        if (blob.Length == Dimension * 2)
        {
            if (BitConverter.IsLittleEndian)
            {
                var src = MemoryMarshal.Cast<byte, Half>(blob.AsSpan());
                for (int i = 0; i < Dimension; i++) scratch[i] = (float)src[i];
            }
            else
            {
                for (int i = 0; i < Dimension; i++)
                    scratch[i] = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i * 2)));
            }
            VectorContract.Validate(scratch);
        }
        else if (blob.Length == VectorContract.Int8ByteCount)
        {
            var decoded = VectorContract.DequantizeInt8(blob);
            decoded.CopyTo(scratch);
        }
        else if (blob.Length == Dimension)
        {
            double normSq = 0;
            const float inv127 = 1.0f / 127.0f;
            for (int i = 0; i < Dimension; i++)
            {
                float val = (sbyte)blob[i] * inv127;
                scratch[i] = val;
                normSq += (double)val * val;
            }
            if (normSq > 1e-12)
            {
                float invNorm = (float)(1.0 / Math.Sqrt(normSq));
                for (int i = 0; i < Dimension; i++) scratch[i] *= invNorm;
            }
            VectorContract.Validate(scratch);
        }
        else
        {
            throw new InvalidDataException($"Vector blob must contain 768 float16 values ({Dimension * 2} bytes) or int8 quantized values ({VectorContract.Int8ByteCount} bytes).");
        }

        float maxAbs = 0f;
        for (int i = 0; i < Dimension; i++)
        {
            float a = MathF.Abs(scratch[i]);
            if (a > maxAbs) maxAbs = a;
        }
        if (maxAbs <= 1e-12f)
        {
            dest.Clear();
            scale = 0f;
            return;
        }
        scale = maxAbs / 127.0f;
        float invScale = 127.0f / maxAbs;
        for (int i = 0; i < Dimension; i++)
        {
            int q = (int)MathF.Round(scratch[i] * invScale);
            dest[i] = (sbyte)Math.Clamp(q, -127, 127);
        }
    }

    internal static ulong ComputeUnitHash(string unit) => ComputeUnitHash(unit.AsSpan());

    internal static ulong ComputeUnitHash(ReadOnlySpan<char> unit)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in unit)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotInt8(ReadOnlySpan<sbyte> quantized, float scale, ReadOnlySpan<float> query)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            ref sbyte qRef = ref MemoryMarshal.GetReference(quantized);
            ref float fRef = ref MemoryMarshal.GetReference(query);
            var acc0 = Vector256<float>.Zero;
            var acc1 = Vector256<float>.Zero;
            for (nuint i = 0; i < Dimension; i += 16)
            {
                var v128 = Vector128.LoadUnsafe(ref qRef, i);
                var (sLo, sHi) = Vector128.Widen(v128);
                var (i0, i1) = Vector128.Widen(sLo);
                var (i2, i3) = Vector128.Widen(sHi);
                var f0 = Vector256.ConvertToSingle(Vector256.Create(i0, i1));
                var f1 = Vector256.ConvertToSingle(Vector256.Create(i2, i3));
                acc0 += f0 * Vector256.LoadUnsafe(ref fRef, i);
                acc1 += f1 * Vector256.LoadUnsafe(ref fRef, i + 8);
            }
            return (double)Vector256.Sum(acc0 + acc1) * scale;
        }
        double sum = 0;
        for (int i = 0; i < Dimension; i++)
            sum += quantized[i] * query[i];
        return sum * scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void QuantizeQuery(ReadOnlySpan<float> query, Span<short> qInt16, out float queryScale)
    {
        float maxAbs = 0f;
        for (int i = 0; i < Dimension; i++)
        {
            float a = MathF.Abs(query[i]);
            if (a > maxAbs) maxAbs = a;
        }
        if (maxAbs <= 1e-12f)
        {
            qInt16.Clear();
            queryScale = 0f;
            return;
        }
        queryScale = maxAbs / 16384.0f;
        float invScale = 16384.0f / maxAbs;
        for (int i = 0; i < Dimension; i++)
        {
            int q = (int)MathF.Round(query[i] * invScale);
            qInt16[i] = (short)Math.Clamp(q, -16384, 16384);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotInt8PreQuantized(ReadOnlySpan<sbyte> quantized, float vecScale, ReadOnlySpan<short> qInt16, float queryScale)
    {
        if (queryScale == 0f || vecScale == 0f) return 0.0;
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref sbyte vecRef = ref MemoryMarshal.GetReference(quantized);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (nuint i = 0; i < Dimension; i += 32)
            {
                var s0 = Vector128.LoadUnsafe(ref vecRef, i);
                var q0 = Vector256.LoadUnsafe(ref qRef, i);
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(s0), q0));

                var s1 = Vector128.LoadUnsafe(ref vecRef, i + 16);
                var q1 = Vector256.LoadUnsafe(ref qRef, i + 16);
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(s1), q1));
            }
            long total = Vector256.Sum(acc0) + (long)Vector256.Sum(acc1);
            return total * ((double)vecScale * queryScale);
        }
        long scalar = 0;
        for (int i = 0; i < Dimension; i++)
            scalar += (long)quantized[i] * qInt16[i];
        return scalar * ((double)vecScale * queryScale);
    }
}

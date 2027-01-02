using System.Buffers;
using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Numerics;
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
    internal readonly record struct VecBinHeaderInfo(
        int Version,
        int StoredDimension,
        int Count,
        string ProfileId,
        string Fingerprint,
        long FileBytes);

    internal const int Dimension = 768;
    internal const int MrlDimension = 256;
    internal const int ChunkCapacity = 64;
    internal const int BinaryWords = Dimension / 64; // 12 ulongs = 768 bits
    internal const int MrlBinaryWords = MrlDimension / 64; // 4 ulongs = 256 bits
    internal const int BinaryByteCount = BinaryWords * sizeof(ulong); // 96 bytes
    internal const int AnnVectorThreshold = 32_768;
    internal const int IvfVectorThreshold = 1_000_000;
    private const uint VecBinMagic = 0x42565357; // "WSVB"
    private const int VecBinVersion = 2;
    private const int VecBinVersionMrl = 3;
    internal const int VecBinVersionV4 = 4;
    internal const int VecBinVersionV5 = 5;
    internal const int VecBinVersionV6 = 6;
    private const int VecBinVersionLegacy = 1;
    internal static int Sq4Group32ByteStride(int dim) => (dim / Sq4GroupSize) * 2 + (dim >> 1);
    internal static int GetVecByteStride(int version, int storedDim) =>
        version == VecBinVersionV6 ? Sq4Group32ByteStride(storedDim)
        : version == VecBinVersionV5 ? (storedDim >> 1)
        : storedDim;
    private const int PackedMetaStride = 32;

    internal sealed class CalibrationSampleCache
    {
        internal int Count { get; }
        internal int StoredDimension { get; }
        internal bool IsSq4 { get; }
        internal bool IsSq4Group32 { get; }
        internal long[] FileIds { get; }
        internal byte[] ChannelIds { get; }
        internal float[] Scales { get; }
        internal int[] GlobalIndices { get; }
        internal sbyte[] Vectors { get; }
        internal byte[]? Sq4Vectors { get; }

        internal CalibrationSampleCache(int count, int storedDimension, long[] fileIds, byte[] channelIds, float[] scales, int[] globalIndices, sbyte[] vectors, bool isSq4 = false, byte[]? sq4Vectors = null, bool isSq4Group32 = false)
        {
            Count = count;
            StoredDimension = storedDimension;
            IsSq4 = isSq4;
            IsSq4Group32 = isSq4Group32;
            FileIds = fileIds;
            ChannelIds = channelIds;
            Scales = scales;
            GlobalIndices = globalIndices;
            Vectors = vectors;
            Sq4Vectors = sq4Vectors;
        }
    }

    internal readonly record struct DeltaVectorRecord(long SegmentId, long FileId, ulong UnitHash, float Scale, string Channel, sbyte[] Quantized);
    private const uint DeltaMagic = 0x44565357; // "WSVD"
    private const int DeltaVersion = 1;
    private const int DeltaHeaderBytes = 24;
    private const uint DeltaBatchMagic = 0x54425357; // "WSBT"
    private const int MaxDeltaPayloadBytes = 64 << 20;

    internal sealed class MmapVectorStore : IDisposable
    {
        private readonly object sync = new();
        private readonly MemoryMappedFile mmf;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly byte* basePtr;
        private readonly long metaOffset;
        private readonly long vectorsOffset;
        private readonly long binaryOffset;
        private readonly long ivfOffset;
        private readonly int ivfClusterCount;
        private readonly long ivfCentroidsOffset;
        private readonly long ivfOffsetsOffset;
        private readonly long ivfSlotsOffset;
        private readonly long ivfClusterBinOffset;
        private readonly long fileIndexOffset;
        private readonly int fileIndexCount;
        private readonly long fileSlotOffsetsOffset;
        private readonly long fileSlotsOffset;
        private int refCount = 1;
        private bool pointerAcquired;
        private bool released;
        private volatile CalibrationSampleCache? calibrationSamples;

        internal int VectorCount { get; }
        internal int StoredDimension { get; }
        internal bool IsSq4 { get; }
        internal bool IsSq4Group32 { get; }
        internal int VectorByteStride => IsSq4Group32 ? Sq4Group32ByteStride(StoredDimension) : (IsSq4 ? (StoredDimension >> 1) : StoredDimension);
        internal bool HasBinary => binaryOffset > 0 || (ivfClusterCount > 0 && ivfClusterBinOffset > 0);
        internal bool HasIvf => ivfClusterCount > 0 && ivfOffset > 0;
        internal int IvfClusterCount => ivfClusterCount;
        internal bool HasFileIndex => fileIndexCount > 0 && fileIndexOffset > 0;

        private MmapVectorStore(MemoryMappedFile mmf, MemoryMappedViewAccessor accessor, byte* basePtr, int vectorCount, int storedDimension,
            long metaOffset, long vectorsOffset, long binaryOffset, long ivfOffset, int ivfClusterCount,
            long fileIndexOffset = 0, int fileIndexCount = 0, bool isSq4 = false, bool isSq4Group32 = false)
        {
            this.mmf = mmf;
            this.accessor = accessor;
            this.basePtr = basePtr;
            pointerAcquired = true;
            VectorCount = vectorCount;
            StoredDimension = storedDimension;
            IsSq4 = isSq4;
            IsSq4Group32 = isSq4Group32;
            this.metaOffset = metaOffset;
            this.vectorsOffset = vectorsOffset;
            this.binaryOffset = binaryOffset;
            this.ivfOffset = ivfOffset;
            this.ivfClusterCount = ivfClusterCount;
            this.fileIndexOffset = fileIndexOffset;
            this.fileIndexCount = fileIndexCount;
            if (ivfClusterCount > 0 && ivfOffset > 0)
            {
                ivfCentroidsOffset = ivfOffset;
                ivfOffsetsOffset = (ivfCentroidsOffset + (long)ivfClusterCount * storedDimension * sizeof(float) + 63L) & ~63L;
                ivfSlotsOffset = (ivfOffsetsOffset + (long)(ivfClusterCount + 1) * sizeof(int) + 63L) & ~63L;
                ivfClusterBinOffset = (ivfSlotsOffset + (long)vectorCount * sizeof(int) + 63L) & ~63L;
            }
            if (fileIndexCount > 0 && fileIndexOffset > 0)
            {
                fileSlotOffsetsOffset = (fileIndexOffset + (long)fileIndexCount * sizeof(long) + 63L) & ~63L;
                fileSlotsOffset = (fileSlotOffsetsOffset + (long)(fileIndexCount + 1) * sizeof(int) + 63L) & ~63L;
            }
        }

        internal static MmapVectorStore Open(string path, int vectorCount, int storedDimension, long metaOffset, long vectorsOffset,
            long binaryOffset = 0, long ivfOffset = 0, int ivfClusterCount = 0, long requiredFileBytes = 0,
            long fileIndexOffset = 0, int fileIndexCount = 0, bool isSq4 = false, bool isSq4Group32 = false)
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
                if (requiredFileBytes > 0 && accessor.Capacity < requiredFileBytes)
                    throw new InvalidDataException("Mapped .vecbin file is smaller than required header bounds.");
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                acquired = true;
                return new MmapVectorStore(mmf, accessor, ptr, vectorCount, storedDimension, metaOffset, vectorsOffset, binaryOffset, ivfOffset, ivfClusterCount, fileIndexOffset, fileIndexCount, isSq4, isSq4Group32);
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
            new(basePtr + vectorsOffset + (long)index * StoredDimension, StoredDimension);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> GetSq4VectorSpan(int index)
        {
            int stride = StoredDimension >> 1;
            return new(basePtr + vectorsOffset + (long)index * stride, stride);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<byte> GetSq4Group32VectorSpan(int index)
        {
            int stride = Sq4Group32ByteStride(StoredDimension);
            return new(basePtr + vectorsOffset + (long)index * stride, stride);
        }

        internal CalibrationSampleCache GetOrBuildCalibrationSamples()
        {
            if (calibrationSamples is { } ready) return ready;
            lock (sync)
            {
                if (calibrationSamples is { } existing) return existing;
                if (released || VectorCount <= 0)
                    return calibrationSamples = new CalibrationSampleCache(0, StoredDimension, [], [], [], [], [], IsSq4, (IsSq4 || IsSq4Group32) ? [] : null, IsSq4Group32);

                const int targetSample = 1024;
                int step = Math.Max(1, VectorCount / targetSample);
                int count = (VectorCount + step - 1) / step;
                var fileIds = new long[count];
                var channelIds = new byte[count];
                var scales = new float[count];
                var globalIndices = new int[count];
                int stride = VectorByteStride;
                bool anySq4 = IsSq4 || IsSq4Group32;
                sbyte[] vectors = anySq4 ? [] : new sbyte[count * StoredDimension];
                byte[]? sq4Vectors = anySq4 ? new byte[count * stride] : null;
                int outIdx = 0;
                for (int idx = 0; idx < VectorCount && outIdx < count; idx += step)
                {
                    var m = GetMeta(idx);
                    fileIds[outIdx] = m.FileId;
                    channelIds[outIdx] = m.ChannelId;
                    scales[outIdx] = m.Scale;
                    globalIndices[outIdx] = idx;
                    if (IsSq4Group32 && sq4Vectors is not null)
                        GetSq4Group32VectorSpan(idx).CopyTo(sq4Vectors.AsSpan(outIdx * stride, stride));
                    else if (sq4Vectors is not null)
                        GetSq4VectorSpan(idx).CopyTo(sq4Vectors.AsSpan(outIdx * stride, stride));
                    else
                        GetVectorSpan(idx).CopyTo(vectors.AsSpan(outIdx * StoredDimension, StoredDimension));
                    outIdx++;
                }
                return calibrationSamples = new CalibrationSampleCache(outIdx, StoredDimension, fileIds, channelIds, scales, globalIndices, vectors, IsSq4, sq4Vectors, IsSq4Group32);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong* GetBinaryPtr(int index) =>
            (ulong*)(basePtr + binaryOffset + (long)index * BinaryByteCount);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<float> GetIvfCentroidSpan(int cluster) =>
            new((float*)(basePtr + ivfCentroidsOffset + (long)cluster * StoredDimension * sizeof(float)), StoredDimension);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GetIvfClusterStart(int cluster) =>
            *(int*)(basePtr + ivfOffsetsOffset + (long)cluster * sizeof(int));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GetIvfClusterEnd(int cluster) =>
            *(int*)(basePtr + ivfOffsetsOffset + (long)(cluster + 1) * sizeof(int));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GetIvfSlotGlobalIndex(int pos) =>
            *(int*)(basePtr + ivfSlotsOffset + (long)pos * sizeof(int));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ulong* GetIvfBinaryPtr(int pos) =>
            (ulong*)(basePtr + ivfClusterBinOffset + (long)pos * BinaryByteCount);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte* GetMetaPtr(int index) =>
            basePtr + metaOffset + (long)index * PackedMetaStride;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte* GetSq4VectorPtr(int index) =>
            basePtr + vectorsOffset + (long)index * (StoredDimension >> 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte* GetSq4Group32VectorPtr(int index) =>
            basePtr + vectorsOffset + (long)index * Sq4Group32ByteStride(StoredDimension);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte* GetVectorPtr(int index) =>
            basePtr + vectorsOffset + (long)index * StoredDimension;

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

        internal bool ValidateFileIndexBounds(long fileLen)
        {
            if (!HasFileIndex) return true;
            if (fileLen < fileSlotsOffset) return false;
            long* ids = (long*)(basePtr + fileIndexOffset);
            int* offs = (int*)(basePtr + fileSlotOffsetsOffset);
            if (offs[0] != 0) return false;
            int prevEnd = 0;
            long prevId = -1;
            for (int r = 0; r < fileIndexCount; r++)
            {
                long id = ids[r];
                if (id < 0 || id <= prevId) return false;
                prevId = id;
                int end = offs[r + 1];
                if (end < prevEnd || end > VectorCount) return false;
                prevEnd = end;
            }
            long required = checked(fileSlotsOffset + (long)prevEnd * sizeof(int));
            if (fileLen < required) return false;
            int* slots = (int*)(basePtr + fileSlotsOffset);
            if (prevEnd >= 250_000)
            {
                nint slotsAddr = (nint)slots;
                int vCount = VectorCount;
                int bad = 0;
                const int block = 65536;
                int numBlocks = (prevEnd + block - 1) / block;
                Parallel.For(0, numBlocks, b =>
                {
                    if (Volatile.Read(ref bad) != 0) return;
                    int* p = (int*)slotsAddr;
                    int s = b * block;
                    int e = Math.Min(prevEnd, s + block);
                    for (int i = s; i < e; i++)
                    {
                        if ((uint)p[i] >= (uint)vCount)
                        {
                            Volatile.Write(ref bad, 1);
                            return;
                        }
                    }
                });
                if (bad != 0) return false;
            }
            else
            {
                for (int s = 0; s < prevEnd; s++)
                {
                    if ((uint)slots[s] >= (uint)VectorCount) return false;
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<int> GetMmapFileSlots(long fileId)
        {
            if (!HasFileIndex) return ReadOnlySpan<int>.Empty;
            long* ids = (long*)(basePtr + fileIndexOffset);
            int lo = 0, hi = fileIndexCount - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                long cur = ids[mid];
                if (cur == fileId)
                {
                    int* offs = (int*)(basePtr + fileSlotOffsetsOffset);
                    int start = offs[mid];
                    int end = offs[mid + 1];
                    return new ReadOnlySpan<int>((int*)(basePtr + fileSlotsOffset) + start, end - start);
                }
                if (cur < fileId) lo = mid + 1;
                else hi = mid - 1;
            }
            return ReadOnlySpan<int>.Empty;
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
    private readonly object slotIndexSync = new();
    private Dictionary<long, int>? fileSlotHead;
    private List<int[]>? slotNextChunks;
    private int count;
    private int tombstones;
    private int mmapReleased;
    private Lazy<PathSearchIndex>? pathIndex;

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
        int tombstones,
        Dictionary<long, int>? fileSlotHead = null,
        List<int[]>? slotNextChunks = null)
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
        this.fileSlotHead = fileSlotHead;
        this.slotNextChunks = slotNextChunks;
    }

    internal bool HasMmapBacking => mmapStore is not null;
    internal bool HasBinaryBacking => mmapStore is { HasBinary: true };
    internal bool HasIvf => mmapStore is { HasIvf: true };
    internal bool HasMmapFileIndex => mmapStore is { HasFileIndex: true };
    internal int MmapVectorDimension => mmapStore?.StoredDimension ?? Dimension;
    internal int MmapCount => mmapCount;
    internal MmapVectorStore? MmapStore => mmapStore;
    internal bool IsMmapTombstoned(int idx) => mmapTombstones is not null && mmapTombstones.Contains(idx);
    internal ReadOnlySpan<int> GetMmapFileSlots(long fileId) => mmapStore is { HasFileIndex: true } ? mmapStore.GetMmapFileSlots(fileId) : ReadOnlySpan<int>.Empty;

    internal Lazy<PathSearchIndex> GetLazyPathIndex()
    {
        var existing = Volatile.Read(ref pathIndex);
        if (existing is not null) return existing;
        var created = new Lazy<PathSearchIndex>(() => PathSearchIndex.Build(files), LazyThreadSafetyMode.ExecutionAndPublication);
        return Interlocked.CompareExchange(ref pathIndex, created, null) ?? created;
    }

    internal void SetSharedPathIndex(Lazy<PathSearchIndex> shared) =>
        Interlocked.CompareExchange(ref pathIndex, shared, null);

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
        if (!HasMmapFileIndex || count > mmapCount)
            EnsureSlotIndex();
        Dictionary<long, int>? clonedHead = fileSlotHead is null ? null : new Dictionary<long, int>(fileSlotHead);
        List<int[]>? clonedNext = slotNextChunks is null ? null : new List<int[]>(slotNextChunks);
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
            tombstones,
            clonedHead,
            clonedNext);
        int deltaCount = count - mmapCount;
        if (copy.vectorChunks.Count > 0 && deltaCount % ChunkCapacity != 0)
        {
            int tail = copy.vectorChunks.Count - 1;
            copy.vectorChunks[tail] = (sbyte[])copy.vectorChunks[tail].Clone();
            copy.metaChunks[tail] = (VectorMeta[])copy.metaChunks[tail].Clone();
            copy.ownedMetaChunks.Add(tail);
        }
        int slotCountToTail = HasMmapFileIndex ? deltaCount : count;
        if (copy.slotNextChunks is { Count: > 0 } && slotCountToTail % ChunkCapacity != 0)
        {
            int nextTail = copy.slotNextChunks.Count - 1;
            copy.slotNextChunks[nextTail] = (int[])copy.slotNextChunks[nextTail].Clone();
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
        if (fileSlotHead is not null)
            LinkSlot(count, fileId);
        count++;
    }

    private void LinkSlot(int globalIndex, long fileId)
    {
        int storageIndex = HasMmapFileIndex ? globalIndex - mmapCount : globalIndex;
        int sc = storageIndex / ChunkCapacity;
        int ss = storageIndex % ChunkCapacity;
        var chunks = slotNextChunks!;
        var head = fileSlotHead!;
        while (chunks.Count <= sc)
            chunks.Add(new int[ChunkCapacity]);
        int prev = head.GetValueOrDefault(fileId, -1);
        chunks[sc][ss] = prev;
        head[fileId] = globalIndex;
    }

    internal void EnsureSlotIndex()
    {
        if (Volatile.Read(ref fileSlotHead) is not null) return;
        lock (slotIndexSync)
        {
            if (fileSlotHead is not null) return;
            bool splitDeltaOnly = HasMmapFileIndex;
            int deltaCount = count - mmapCount;
            int storageCount = splitDeltaOnly ? deltaCount : count;
            var head = new Dictionary<long, int>(splitDeltaOnly ? Math.Max(0, deltaCount / 2) : Math.Max(16, files.Count));
            int totalChunks = (storageCount + ChunkCapacity - 1) / ChunkCapacity;
            var nexts = new List<int[]>(totalChunks);
            for (int c = 0; c < totalChunks; c++) nexts.Add(new int[ChunkCapacity]);

            if (!splitDeltaOnly && mmapStore is not null)
            {
                for (int i = 0; i < mmapCount; i++)
                {
                    if (mmapTombstones is not null && mmapTombstones.Contains(i))
                    {
                        nexts[i / ChunkCapacity][i % ChunkCapacity] = -1;
                        continue;
                    }
                    long fid = mmapStore.GetMeta(i).FileId;
                    int prev = head.GetValueOrDefault(fid, -1);
                    nexts[i / ChunkCapacity][i % ChunkCapacity] = prev;
                    head[fid] = i;
                }
            }
            for (int c = 0; c < metaChunks.Count; c++)
            {
                var metas = metaChunks[c];
                int limit = c == metaChunks.Count - 1 ? deltaCount - c * ChunkCapacity : ChunkCapacity;
                for (int i = 0; i < limit; i++)
                {
                    int localDeltaIndex = c * ChunkCapacity + i;
                    int globalIndex = mmapCount + localDeltaIndex;
                    int storageIndex = splitDeltaOnly ? localDeltaIndex : globalIndex;
                    long fid = metas[i].FileId;
                    if (fid < 0)
                    {
                        nexts[storageIndex / ChunkCapacity][storageIndex % ChunkCapacity] = -1;
                        continue;
                    }
                    int prev = head.GetValueOrDefault(fid, -1);
                    nexts[storageIndex / ChunkCapacity][storageIndex % ChunkCapacity] = prev;
                    head[fid] = globalIndex;
                }
            }
            slotNextChunks = nexts;
            Volatile.Write(ref fileSlotHead, head);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetFirstSlotForFile(long fileId) =>
        fileSlotHead is { } h && h.TryGetValue(fileId, out int head) ? head : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetNextSlot(int globalIndex)
    {
        int storageIndex = HasMmapFileIndex ? globalIndex - mmapCount : globalIndex;
        return slotNextChunks![storageIndex / ChunkCapacity][storageIndex % ChunkCapacity];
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

    private void TombstoneGlobalSlot(int globalIndex)
    {
        if (globalIndex < mmapCount)
        {
            mmapTombstones ??= [];
            if (mmapTombstones.Add(globalIndex)) tombstones++;
            return;
        }
        int deltaIndex = globalIndex - mmapCount;
        int c = deltaIndex / ChunkCapacity;
        int i = deltaIndex % ChunkCapacity;
        var metas = metaChunks[c];
        if (metas[i].FileId < 0) return;
        if (ownedMetaChunks.Add(c))
        {
            metas = (VectorMeta[])metas.Clone();
            metaChunks[c] = metas;
        }
        metas[i] = metas[i] with { FileId = -1 };
        tombstones++;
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

        if (HasMmapFileIndex)
        {
            foreach (var fid in removedIds)
            {
                var mmapSlots = mmapStore!.GetMmapFileSlots(fid);
                for (int i = 0; i < mmapSlots.Length; i++)
                    TombstoneGlobalSlot(mmapSlots[i]);
            }
            if (count <= mmapCount) return;
        }

        EnsureSlotIndex();
        foreach (var fid in removedIds)
        {
            if (!fileSlotHead!.Remove(fid, out int idx)) continue;
            while (idx >= 0)
            {
                int next = GetNextSlot(idx);
                TombstoneGlobalSlot(idx);
                idx = next;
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
        if (HasMmapFileIndex)
        {
            var mmapSlots = mmapStore!.GetMmapFileSlots(fileId);
            for (int i = 0; i < mmapSlots.Length; i++)
                TombstoneGlobalSlot(mmapSlots[i]);
            if (count <= mmapCount) return;
        }

        EnsureSlotIndex();
        if (!fileSlotHead!.Remove(fileId, out int idx)) return;
        while (idx >= 0)
        {
            int next = GetNextSlot(idx);
            TombstoneGlobalSlot(idx);
            idx = next;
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

    internal bool IsMmapSq4 => mmapStore is { IsSq4: true };
    internal bool IsMmapSq4Group32 => mmapStore is { IsSq4Group32: true };
    internal bool CanCompactInMemory => mmapStore is null || (mmapStore.StoredDimension == Dimension && !mmapStore.IsSq4 && !mmapStore.IsSq4Group32);
    internal bool NeedsCompaction => tombstones > 4096 && tombstones * 4 > count && CanCompactInMemory;
    internal bool NeedsFullRebuild => tombstones > 4096 && tombstones * 4 > count && !CanCompactInMemory;

    internal CompactVectorIndex Compact()
    {
        if (!CanCompactInMemory)
            throw new InvalidOperationException("Cannot compact MRL-256 or SQ4 mmap vectors into 768-d Int8 delta chunks; rebuild from SQLite.");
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

    internal ReadOnlySpan<byte> GetSq4VectorSpan(int globalIndex) => mmapStore!.GetSq4VectorSpan(globalIndex);
    internal ReadOnlySpan<byte> GetSq4Group32VectorSpan(int globalIndex) => mmapStore!.GetSq4Group32VectorSpan(globalIndex);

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

    private static void QuantizeMrl256Prefix(ReadOnlySpan<sbyte> fullSpan, float origScale, Span<sbyte> dst256, out float subScale)
    {
        double prefixSq = 0;
        int maxAbsSbyte = 0;
        for (int d = 0; d < MrlDimension; d++)
        {
            sbyte sVal = fullSpan[d];
            prefixSq += (double)sVal * sVal;
            int absVal = Math.Abs((int)sVal);
            if (absVal > maxAbsSbyte) maxAbsSbyte = absVal;
        }
        if (origScale == 0f || prefixSq == 0 || maxAbsSbyte == 0)
        {
            dst256.Clear();
            subScale = 0f;
            return;
        }
        // L2-normalize the 256d prefix, then re-quantize to Int8 for maximum precision.
        double sign = origScale < 0f ? -1.0 : 1.0;
        double invL2 = sign / Math.Sqrt(prefixSq);
        double unitMaxAbs = maxAbsSbyte * Math.Abs(invL2);
        subScale = (float)(unitMaxAbs / 127.0);
        double invSub = 127.0 / unitMaxAbs * invL2;
        for (int d = 0; d < MrlDimension; d++)
            dst256[d] = (sbyte)Math.Clamp((int)Math.Round(fullSpan[d] * invSub), -127, 127);
    }

    internal static bool TrySaveVecBin(string path, CompactVectorIndex index, string fingerprint, string profileId, int storedDim = Dimension, bool forceV4 = false, int ivfThreshold = IvfVectorThreshold, bool useSq4 = false, bool useSq4Group32 = false)
    {
        if (!TryStageVecBin(path, index, fingerprint, profileId, out var stagedPath, storedDim, forceV4, ivfThreshold, useSq4, useSq4Group32) || stagedPath is null)
            return false;
        try
        {
            File.Move(stagedPath, path, overwrite: true);
            stagedPath = null;
            try { if (File.Exists(path + ".delta")) File.Delete(path + ".delta"); } catch { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (stagedPath is not null)
            {
                try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
            }
        }
    }

    private static void RecordFileForCsr(
        long fid, int slotIdx, int[] slotDense,
        Dictionary<long, int> fidToDense, List<long> uniqueFids, List<int> counts)
    {
        if (fid < 0)
        {
            slotDense[slotIdx] = -1;
            return;
        }
        if (!fidToDense.TryGetValue(fid, out int dense))
        {
            dense = uniqueFids.Count;
            fidToDense[fid] = dense;
            uniqueFids.Add(fid);
            counts.Add(0);
        }
        slotDense[slotIdx] = dense;
        counts[dense]++;
    }

    private static void FinalizeFileSlotCsr(
        int[] slotDense, List<long> uniqueFids, List<int> counts,
        out long[] fileIds, out int[] offsets, out int[] slots)
    {
        int f = uniqueFids.Count;
        if (f == 0)
        {
            fileIds = [];
            offsets = [];
            slots = [];
            return;
        }
        fileIds = uniqueFids.ToArray();
        var sortedOrigIdx = new int[f];
        for (int r = 0; r < f; r++) sortedOrigIdx[r] = r;
        Array.Sort(fileIds, sortedOrigIdx);
        var denseToRank = new int[f];
        for (int r = 0; r < f; r++) denseToRank[sortedOrigIdx[r]] = r;
        offsets = new int[f + 1];
        int totalSlots = 0;
        for (int r = 0; r < f; r++)
        {
            offsets[r] = totalSlots;
            totalSlots += counts[sortedOrigIdx[r]];
        }
        offsets[f] = totalSlots;
        var cursors = new int[f];
        Array.Copy(offsets, cursors, f);
        slots = new int[totalSlots];
        for (int i = 0; i < slotDense.Length; i++)
        {
            int d = slotDense[i];
            if (d >= 0)
            {
                int rank = denseToRank[d];
                slots[cursors[rank]++] = i;
            }
        }
    }

    internal static bool TryStageVecBin(string path, CompactVectorIndex index, string fingerprint, string profileId, out string? stagedPath, int storedDim = Dimension, bool forceV4 = false, int ivfThreshold = IvfVectorThreshold, bool useSq4 = false, bool useSq4Group32 = false)
    {
        stagedPath = null;
        if (index.HasMmapBacking || index.Tombstones > 0 || index.Count == 0 || (storedDim != Dimension && storedDim != MrlDimension)) return false;
        string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            bool effectiveSq4 = useSq4 || useSq4Group32;
            int ivfClusterCount = ComputeIvfClusterCount(index.Count, ivfThreshold);
            bool useV4Layout = effectiveSq4 || ivfClusterCount > 0 || forceV4;
            bool omitUnclusteredBinary = useV4Layout && ivfClusterCount > 0;
            int version = useSq4Group32
                ? VecBinVersionV6
                : useSq4
                    ? VecBinVersionV5
                    : (useV4Layout ? VecBinVersionV4 : (storedDim == MrlDimension ? VecBinVersionMrl : VecBinVersion));
            int vecStride = GetVecByteStride(version, storedDim);
            byte[] fpBytes = Encoding.UTF8.GetBytes(fingerprint);
            byte[] profBytes = Encoding.UTF8.GetBytes(profileId);
            byte[][] chBytes = index.channels.Select(Encoding.UTF8.GetBytes).ToArray();
            // v2/v3 header adds 20 bytes after channels; v4/v5 adds 12 more bytes (fileIndexOffset + fileIndexCount).
            long trailerHeaderBytes = useV4Layout ? 32 : 20;
            long headerSize = 4 + 4 + 4 + 4 + 4 + 8 + 8 + 4 + profBytes.Length + 4 + fpBytes.Length + trailerHeaderBytes;
            long channelsBytes = chBytes.Sum(b => 4L + b.Length);
            checked
            {
                long metaOffset = (headerSize + channelsBytes + 63L) & ~63L;
                long metaBytes = (long)index.Count * PackedMetaStride;
                long vectorsOffset = (metaOffset + metaBytes + 63L) & ~63L;
                long vectorsEnd = vectorsOffset + (long)index.Count * vecStride;
                long binaryOffset = omitUnclusteredBinary ? 0L : ((vectorsEnd + 63L) & ~63L);
                long binaryBytes = (long)index.Count * BinaryByteCount;

                long ivfOffset = ivfClusterCount > 0
                    ? (((omitUnclusteredBinary ? vectorsEnd : binaryOffset + binaryBytes) + 63L) & ~63L)
                    : 0L;

                long preCsrEnd;
                if (ivfClusterCount > 0)
                {
                    long ivfOffsetsOffset = (ivfOffset + (long)ivfClusterCount * storedDim * sizeof(float) + 63L) & ~63L;
                    long ivfSlotsOffset = (ivfOffsetsOffset + (long)(ivfClusterCount + 1) * sizeof(int) + 63L) & ~63L;
                    long ivfClusterBinOffset = (ivfSlotsOffset + (long)index.Count * sizeof(int) + 63L) & ~63L;
                    preCsrEnd = ivfClusterBinOffset + binaryBytes;
                }
                else
                {
                    preCsrEnd = binaryOffset + binaryBytes;
                }

                long[] csrFileIds = [];
                int[] csrOffsets = [];
                int[] csrSlots = [];
                long fileIndexOffset = 0;
                int fileIndexCount = 0;
                long totalFileSize = preCsrEnd;
                if (useV4Layout)
                {
                    var fidToDense = new Dictionary<long, int>(Math.Max(16, index.files.Count));
                    var uniqueFids = new List<long>(Math.Max(16, index.files.Count));
                    var counts = new List<int>(Math.Max(16, index.files.Count));
                    var slotDense = new int[index.Count];
                    for (int c = 0; c < index.metaChunks.Count; c++)
                    {
                        var (_, metas, len) = index.GetDeltaChunk(c);
                        int baseIdx = c * ChunkCapacity;
                        for (int i = 0; i < len; i++)
                            RecordFileForCsr(metas[i].FileId, baseIdx + i, slotDense, fidToDense, uniqueFids, counts);
                    }
                    FinalizeFileSlotCsr(slotDense, uniqueFids, counts, out csrFileIds, out csrOffsets, out csrSlots);
                    fileIndexCount = csrFileIds.Length;
                    if (fileIndexCount > 0)
                    {
                        fileIndexOffset = (preCsrEnd + 63L) & ~63L;
                        long fiOffsetsOffset = (fileIndexOffset + (long)fileIndexCount * sizeof(long) + 63L) & ~63L;
                        long fiSlotsOffset = (fiOffsetsOffset + (long)(fileIndexCount + 1) * sizeof(int) + 63L) & ~63L;
                        totalFileSize = fiSlotsOffset + (long)csrSlots.Length * sizeof(int);
                    }
                }

                if ((long)index.Count * BinaryWords > Array.MaxLength)
                    return false;
                if (!effectiveSq4 && storedDim == MrlDimension && (long)index.Count * MrlDimension > Array.MaxLength)
                    return false;
                if (effectiveSq4 && (long)index.Count * vecStride > Array.MaxLength)
                    return false;

                // Build binary matrix once from the full 768d vectors so Stage-1 Hamming keeps full dimensionality.
                var binaryMatrix = new ulong[(long)index.Count * BinaryWords];
                byte[]? sq4Packed = effectiveSq4 ? new byte[(long)index.Count * vecStride] : null;
                sbyte[]? mrlPacked = !effectiveSq4 && storedDim == MrlDimension ? new sbyte[(long)index.Count * MrlDimension] : null;
                float[]? packedScales = (effectiveSq4 || storedDim == MrlDimension) ? new float[index.Count] : null;

                for (int c = 0; c < index.vectorChunks.Count; c++)
                {
                    var (vecs, metas, len) = index.GetDeltaChunk(c);
                    int baseIdx = c * ChunkCapacity;
                    for (int i = 0; i < len; i++)
                    {
                        var fullSpan = vecs.AsSpan(i * Dimension, Dimension);
                        PackBinarySbytes(fullSpan, binaryMatrix.AsSpan((baseIdx + i) * BinaryWords, BinaryWords));
                        if (useSq4Group32 && sq4Packed is not null && packedScales is not null)
                        {
                            int gIdx = baseIdx + i;
                            QuantizeSq4Group32(fullSpan, metas[i].Scale, storedDim, sq4Packed.AsSpan(gIdx * vecStride, vecStride));
                            packedScales[gIdx] = 1.0f;
                        }
                        else if (sq4Packed is not null && packedScales is not null)
                        {
                            int gIdx = baseIdx + i;
                            QuantizeSq4(fullSpan, metas[i].Scale, storedDim, sq4Packed.AsSpan(gIdx * vecStride, vecStride), out packedScales[gIdx]);
                        }
                        else if (mrlPacked is not null && packedScales is not null)
                        {
                            int gIdx = baseIdx + i;
                            QuantizeMrl256Prefix(fullSpan, metas[i].Scale, mrlPacked.AsSpan(gIdx * MrlDimension, MrlDimension), out packedScales[gIdx]);
                        }
                    }
                }

                float[]? centroids = null;
                int[]? clusterOffsets = null;
                int[]? clusterSlots = null;
                if (ivfClusterCount > 0)
                {
                    BuildCoarseIvf(index, binaryMatrix, ivfClusterCount, storedDim, mrlPacked, sq4Packed, packedScales, out centroids, out clusterOffsets, out clusterSlots, useSq4Group32);
                }

                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(VecBinMagic);
                    bw.Write(version);
                    bw.Write(storedDim);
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
                    bw.Write(binaryOffset);
                    bw.Write(ivfOffset);
                    bw.Write(ivfClusterCount);
                    if (useV4Layout)
                    {
                        bw.Write(fileIndexOffset);
                        bw.Write(fileIndexCount);
                    }
                    while (fs.Position < metaOffset) bw.Write((byte)0);

                    Span<byte> metaBuf = stackalloc byte[PackedMetaStride];
                    for (int c = 0; c < index.metaChunks.Count; c++)
                    {
                        var (_, metas, len) = index.GetDeltaChunk(c);
                        int baseIdx = c * ChunkCapacity;
                        for (int i = 0; i < len; i++)
                        {
                            ref readonly var m = ref metas[i];
                            float scaleToWrite = packedScales is not null ? packedScales[baseIdx + i] : m.Scale;
                            metaBuf.Clear();
                            BinaryPrimitives.WriteInt64LittleEndian(metaBuf, m.SegmentId);
                            BinaryPrimitives.WriteInt64LittleEndian(metaBuf[8..], m.FileId);
                            BinaryPrimitives.WriteUInt64LittleEndian(metaBuf[16..], m.UnitHash);
                            BinaryPrimitives.WriteSingleLittleEndian(metaBuf[24..], scaleToWrite);
                            metaBuf[28] = m.ChannelId;
                            fs.Write(metaBuf);
                        }
                    }
                    while (fs.Position < vectorsOffset) bw.Write((byte)0);

                    if (sq4Packed is not null)
                    {
                        fs.Write(sq4Packed);
                    }
                    else if (mrlPacked is not null)
                    {
                        fs.Write(MemoryMarshal.AsBytes(mrlPacked.AsSpan()));
                    }
                    else
                    {
                        for (int c = 0; c < index.vectorChunks.Count; c++)
                        {
                            var (vecs, _, len) = index.GetDeltaChunk(c);
                            fs.Write(MemoryMarshal.AsBytes(vecs.AsSpan(0, len * Dimension)));
                        }
                    }
                    if (!omitUnclusteredBinary)
                    {
                        while (fs.Position < binaryOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(binaryMatrix.AsSpan()));
                    }

                    if (ivfClusterCount > 0 && centroids is not null && clusterOffsets is not null && clusterSlots is not null)
                    {
                        while (fs.Position < ivfOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(centroids.AsSpan()));

                        long ivfOffsetsOffset = (ivfOffset + (long)ivfClusterCount * storedDim * sizeof(float) + 63L) & ~63L;
                        while (fs.Position < ivfOffsetsOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(clusterOffsets.AsSpan()));

                        long ivfSlotsOffset = (ivfOffsetsOffset + (long)(ivfClusterCount + 1) * sizeof(int) + 63L) & ~63L;
                        while (fs.Position < ivfSlotsOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(clusterSlots.AsSpan()));

                        long ivfClusterBinOffset = (ivfSlotsOffset + (long)index.Count * sizeof(int) + 63L) & ~63L;
                        while (fs.Position < ivfClusterBinOffset) bw.Write((byte)0);
                        var packedBinBuf = new byte[Math.Min(index.Count, 4096) * BinaryByteCount];
                        int bufCursor = 0;
                        for (int i = 0; i < clusterSlots.Length; i++)
                        {
                            int slot = clusterSlots[i];
                            MemoryMarshal.AsBytes(binaryMatrix.AsSpan(slot * BinaryWords, BinaryWords))
                                .CopyTo(packedBinBuf.AsSpan(bufCursor * BinaryByteCount, BinaryByteCount));
                            bufCursor++;
                            if (bufCursor == 4096 || i == clusterSlots.Length - 1)
                            {
                                fs.Write(packedBinBuf, 0, bufCursor * BinaryByteCount);
                                bufCursor = 0;
                            }
                        }
                    }

                    if (useV4Layout && fileIndexCount > 0)
                    {
                        while (fs.Position < fileIndexOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(csrFileIds.AsSpan()));

                        long fiOffsetsOffset = (fileIndexOffset + (long)fileIndexCount * sizeof(long) + 63L) & ~63L;
                        while (fs.Position < fiOffsetsOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(csrOffsets.AsSpan()));

                        long fiSlotsOffset = (fiOffsetsOffset + (long)(fileIndexCount + 1) * sizeof(int) + 63L) & ~63L;
                        while (fs.Position < fiSlotsOffset) bw.Write((byte)0);
                        fs.Write(MemoryMarshal.AsBytes(csrSlots.AsSpan()));
                    }
                    fs.Flush();
                }

                if (new FileInfo(tmp).Length != totalFileSize)
                {
                    try { File.Delete(tmp); } catch { }
                    return false;
                }
                stagedPath = tmp;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    private static void BuildCoarseIvf(
        CompactVectorIndex index,
        ulong[] binaryMatrix,
        int k,
        int storedDim,
        sbyte[]? mrlPacked,
        byte[]? sq4Packed,
        float[]? packedScales,
        out float[] centroids,
        out int[] clusterOffsets,
        out int[] clusterSlots,
        bool isSq4Group32 = false)
    {
        int n = index.Count;
        int sampleCount = Math.Min(n, 8192);
        long stride = Math.Max(1, n / sampleCount);
        static long Gcd(long a, long b) { while (b != 0) { long t = a % b; a = b; b = t; } return a; }
        while (Gcd(stride, n) != 1) stride++;
        var sampleFloats = new float[sampleCount * storedDim];
        int sq4Stride = isSq4Group32 ? Sq4Group32ByteStride(storedDim) : (storedDim >> 1);
        for (int s = 0; s < sampleCount; s++)
        {
            int idx = (int)(((long)s * stride) % n);
            float scale = packedScales is not null ? packedScales[idx] : index.GetMeta(idx).Scale;
            int off = s * storedDim;
            if (isSq4Group32 && sq4Packed is not null)
            {
                DequantizeSq4Group32ToFloats(sq4Packed.AsSpan(idx * sq4Stride, sq4Stride), storedDim, sampleFloats.AsSpan(off, storedDim));
            }
            else if (sq4Packed is not null)
            {
                DequantizeSq4ToFloats(sq4Packed.AsSpan(idx * sq4Stride, sq4Stride), scale, storedDim, sampleFloats.AsSpan(off, storedDim));
            }
            else
            {
                var span = mrlPacked is not null ? mrlPacked.AsSpan(idx * storedDim, storedDim) : index.GetVectorSpan(idx);
                for (int d = 0; d < storedDim; d++)
                    sampleFloats[off + d] = span[d] * scale;
            }
        }
        int actualSamples = sampleCount;

        centroids = new float[k * storedDim];
        int cStep = Math.Max(1, actualSamples / k);
        for (int c = 0; c < k; c++)
        {
            int src = Math.Min(actualSamples - 1, c * cStep);
            Array.Copy(sampleFloats, src * storedDim, centroids, c * storedDim, storedDim);
            NormalizeSlice(centroids.AsSpan(c * storedDim, storedDim));
        }

        var sampleAssign = new int[actualSamples];
        var nextCentroids = new float[k * storedDim];
        var clusterCounts = new int[k];

        // 4 mini-batch K-means iterations over strided samples
        for (int iter = 0; iter < 4; iter++)
        {
            Array.Clear(nextCentroids);
            Array.Clear(clusterCounts);
            var cSnapshot = centroids;
            Parallel.For(0, actualSamples, s =>
            {
                var sv = sampleFloats.AsSpan(s * storedDim, storedDim);
                int bestC = 0;
                double bestDot = double.NegativeInfinity;
                for (int c = 0; c < k; c++)
                {
                    double dot = DotFloatSpan(sv, cSnapshot.AsSpan(c * storedDim, storedDim));
                    if (dot > bestDot) { bestDot = dot; bestC = c; }
                }
                sampleAssign[s] = bestC;
            });
            for (int s = 0; s < actualSamples; s++)
            {
                int c = sampleAssign[s];
                clusterCounts[c]++;
                int cOff = c * storedDim;
                int sOff = s * storedDim;
                for (int d = 0; d < storedDim; d++)
                    nextCentroids[cOff + d] += sampleFloats[sOff + d];
            }
            for (int c = 0; c < k; c++)
            {
                var dst = nextCentroids.AsSpan(c * storedDim, storedDim);
                if (clusterCounts[c] > 0)
                    NormalizeSlice(dst);
                else
                    centroids.AsSpan(c * storedDim, storedDim).CopyTo(dst);
            }
            Array.Copy(nextCentroids, centroids, centroids.Length);
        }

        // Quantize centroids once to Int16 + binary for ultra-fast full-corpus assignment
        int cBinWords = storedDim == MrlDimension ? MrlBinaryWords : BinaryWords;
        var cInt16 = new short[k * storedDim];
        var cScales = new float[k];
        var cBin = new ulong[k * cBinWords];
        for (int c = 0; c < k; c++)
        {
            var cSpan = centroids.AsSpan(c * storedDim, storedDim);
            QuantizeVectorExact(cSpan, cInt16.AsSpan(c * storedDim, storedDim), out cScales[c]);
            PackBinaryWords(cSpan, cBin.AsSpan(c * cBinWords, cBinWords), cBinWords);
        }

        var assignments = new int[n];
        int topCheck = Math.Min(k, storedDim == MrlDimension ? 24 : 16);
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 20);
        int perWorker = (n + workers - 1) / workers;
        Parallel.For(0, workers, w =>
        {
            int start = w * perWorker;
            int end = Math.Min(n, start + perWorker);
            if (start >= end) return;
            Span<(int Dist, int Cluster)> topBuf = stackalloc (int, int)[topCheck];
            fixed (ulong* pVecBin = binaryMatrix)
            fixed (ulong* pCBin = cBin)
            {
                for (int i = start; i < end; i++)
                {
                    float vScale = packedScales is not null ? packedScales[i] : index.GetMeta(i).Scale;
                    ulong* vb = pVecBin + (long)i * BinaryWords;
                    if (isSq4Group32 && sq4Packed is not null)
                    {
                        var sqSpan = sq4Packed.AsSpan(i * sq4Stride, sq4Stride);
                        assignments[i] = FindNearestClusterSq4Group32(sqSpan, vb, storedDim, k, cInt16, cScales, pCBin, cBinWords, topBuf);
                    }
                    else if (sq4Packed is not null)
                    {
                        var sqSpan = sq4Packed.AsSpan(i * sq4Stride, sq4Stride);
                        assignments[i] = FindNearestClusterSq4(sqSpan, vScale, vb, storedDim, k, cInt16, cScales, pCBin, cBinWords, topBuf);
                    }
                    else
                    {
                        var vSpan = mrlPacked is not null ? mrlPacked.AsSpan(i * storedDim, storedDim) : index.GetVectorSpan(i);
                        assignments[i] = FindNearestCluster(vSpan, vScale, vb, storedDim, k, cInt16, cScales, pCBin, cBinWords, topBuf);
                    }
                }
            }
        });

        clusterOffsets = new int[k + 1];
        for (int i = 0; i < n; i++) clusterOffsets[assignments[i] + 1]++;
        for (int c = 0; c < k; c++) clusterOffsets[c + 1] += clusterOffsets[c];

        clusterSlots = new int[n];
        var cursors = new int[k];
        Array.Copy(clusterOffsets, cursors, k);
        for (int i = 0; i < n; i++)
        {
            int cl = assignments[i];
            clusterSlots[cursors[cl]++] = i;
        }
    }

    private static void NormalizeSlice(Span<float> span)
    {
        double normSq = 0;
        for (int i = 0; i < span.Length; i++) normSq += (double)span[i] * span[i];
        if (normSq <= 1e-12) return;
        float inv = (float)(1.0 / Math.Sqrt(normSq));
        for (int i = 0; i < span.Length; i++) span[i] *= inv;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double DotFloatSpan(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = a.Length;
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            var sum0 = Vector512<float>.Zero;
            var sum1 = Vector512<float>.Zero;
            for (; i <= len - 32; i += 32)
            {
                sum0 += Vector512.Create(a.Slice(i, 16)) * Vector512.Create(b.Slice(i, 16));
                sum1 += Vector512.Create(a.Slice(i + 16, 16)) * Vector512.Create(b.Slice(i + 16, 16));
            }
            double total512 = Vector512.Sum(sum0 + sum1);
            for (; i < len; i++) total512 += (double)a[i] * b[i];
            return total512;
        }
        var s = Vector<float>.Zero;
        int w = Vector<float>.Count;
        for (; i <= len - w; i += w)
            s += new Vector<float>(a.Slice(i, w)) * new Vector<float>(b.Slice(i, w));
        double tot = Vector.Sum(s);
        for (; i < len; i++) tot += (double)a[i] * b[i];
        return tot;
    }

    internal static bool TryInspectVecBinHeader(string path, out VecBinHeaderInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long fileLen = fs.Length;
            if (fileLen < 64) return false;
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            if (br.ReadUInt32() != VecBinMagic) return false;
            int version = br.ReadInt32();
            int storedDim = br.ReadInt32();
            bool validHeader = (version == VecBinVersionLegacy && storedDim == Dimension)
                || (version == VecBinVersion && storedDim == Dimension)
                || (version == VecBinVersionMrl && storedDim == MrlDimension)
                || ((version == VecBinVersionV4 || version == VecBinVersionV5 || version == VecBinVersionV6) && (storedDim == Dimension || storedDim == MrlDimension));
            if (!validHeader) return false;
            int count = br.ReadInt32();
            int chCount = br.ReadInt32();
            long metaOffset = br.ReadInt64();
            long vectorsOffset = br.ReadInt64();
            if (count <= 0 || chCount is < 0 or > 255 || metaOffset < 40 || (metaOffset & 63) != 0 || (vectorsOffset & 63) != 0)
                return false;
            int vecStride = GetVecByteStride(version, storedDim);
            long minVecOff = checked(metaOffset + (long)count * PackedMetaStride);
            long expectedSize = checked(vectorsOffset + (long)count * vecStride);
            if (vectorsOffset < minVecOff || fileLen < expectedSize)
                return false;

            int profLen = br.ReadInt32();
            if (profLen is <= 0 or > 1024) return false;
            string profileId = Encoding.UTF8.GetString(br.ReadBytes(profLen));

            int fpLen = br.ReadInt32();
            if (fpLen is <= 0 or > 1024) return false;
            string fingerprint = Encoding.UTF8.GetString(br.ReadBytes(fpLen));

            info = new VecBinHeaderInfo(version, storedDim, count, profileId, fingerprint, fileLen);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException or OverflowException)
        {
            return false;
        }
    }

    internal static bool TryStageVecBinUpgradeToV3(
        string path,
        string expectedFingerprint,
        string expectedProfileId,
        out string? tempOutputPath,
        CancellationToken ct = default)
    {
        tempOutputPath = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            int srcVersion, count;
            long srcMetaOffset, srcVectorsOffset, srcBinaryOffset = 0;
            byte[] profBytes, fpBytes;
            byte[][] chBytes;

            using var srcFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
            long fileLen = srcFs.Length;
            if (fileLen < 64) return false;

            using (var br = new BinaryReader(srcFs, Encoding.UTF8, leaveOpen: true))
            {
                if (br.ReadUInt32() != VecBinMagic) return false;
                srcVersion = br.ReadInt32();
                int srcStoredDim = br.ReadInt32();
                if (srcVersion is not (VecBinVersionLegacy or VecBinVersion) || srcStoredDim != Dimension)
                    return false;
                count = br.ReadInt32();
                int chCount = br.ReadInt32();
                srcMetaOffset = br.ReadInt64();
                srcVectorsOffset = br.ReadInt64();
                if (count <= 0 || count >= IvfVectorThreshold || chCount is < 0 or > 255
                    || srcMetaOffset < 40 || (srcMetaOffset & 63) != 0 || (srcVectorsOffset & 63) != 0)
                    return false;
                long minVecOff = srcMetaOffset + (long)count * PackedMetaStride;
                if (srcVectorsOffset < minVecOff || fileLen < srcVectorsOffset + (long)count * Dimension)
                    return false;

                int profLen = br.ReadInt32();
                if (profLen is <= 0 or > 1024) return false;
                profBytes = br.ReadBytes(profLen);
                if (profBytes.Length != profLen || !string.Equals(Encoding.UTF8.GetString(profBytes), expectedProfileId, StringComparison.Ordinal))
                    return false;

                int fpLen = br.ReadInt32();
                if (fpLen is <= 0 or > 1024) return false;
                fpBytes = br.ReadBytes(fpLen);
                if (fpBytes.Length != fpLen || !string.Equals(Encoding.UTF8.GetString(fpBytes), expectedFingerprint, StringComparison.Ordinal))
                    return false;

                chBytes = new byte[chCount][];
                for (int i = 0; i < chCount; i++)
                {
                    int len = br.ReadInt32();
                    if (len is < 0 or > 1024) return false;
                    var cb = br.ReadBytes(len);
                    if (cb.Length != len) return false;
                    chBytes[i] = cb;
                }

                if (srcVersion == VecBinVersion)
                {
                    srcBinaryOffset = br.ReadInt64();
                    _ = br.ReadInt64(); // ivfOffset
                    _ = br.ReadInt32(); // ivfClusterCount
                    long minSrcBinOff = (srcVectorsOffset + (long)count * Dimension + 63L) & ~63L;
                    if (srcBinaryOffset < minSrcBinOff || (srcBinaryOffset & 63) != 0 || fileLen < srcBinaryOffset + (long)count * BinaryByteCount)
                        return false;
                }
                if (srcFs.Position > srcMetaOffset) return false;
            }

            long channelsBytes = chBytes.Sum(b => 4L + b.Length);
            long dstHeaderSize = 4 + 4 + 4 + 4 + 4 + 8 + 8 + 4 + profBytes.Length + 4 + fpBytes.Length + 20;
            long dstMetaOffset = (dstHeaderSize + channelsBytes + 63L) & ~63L;
            long dstMetaBytes = (long)count * PackedMetaStride;
            long dstVectorsOffset = (dstMetaOffset + dstMetaBytes + 63L) & ~63L;
            long dstBinaryOffset = (dstVectorsOffset + (long)count * MrlDimension + 63L) & ~63L;
            long dstBinaryBytes = (long)count * BinaryByteCount;
            long totalFileSize = dstBinaryOffset + dstBinaryBytes;

            const int Batch = 4096;
            byte[] srcMetaBuf = new byte[Batch * PackedMetaStride];
            byte[] srcVecBuf = new byte[Batch * Dimension];
            byte[] dstMetaBuf = new byte[Batch * PackedMetaStride];
            byte[] dstVecBuf = new byte[Batch * MrlDimension];
            ulong[]? dstBinWords = srcVersion == VecBinVersionLegacy ? new ulong[Batch * BinaryWords] : null;
            byte[] zeroPad = new byte[64];

            using (var destFs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                destFs.SetLength(totalFileSize);
                using (var bw = new BinaryWriter(destFs, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(VecBinMagic);
                    bw.Write(VecBinVersionMrl);
                    bw.Write(MrlDimension);
                    bw.Write(count);
                    bw.Write(chBytes.Length);
                    bw.Write(dstMetaOffset);
                    bw.Write(dstVectorsOffset);
                    bw.Write(profBytes.Length);
                    bw.Write(profBytes);
                    bw.Write(fpBytes.Length);
                    bw.Write(fpBytes);
                    foreach (var cb in chBytes)
                    {
                        bw.Write(cb.Length);
                        bw.Write(cb);
                    }
                    bw.Write(dstBinaryOffset);
                    bw.Write(0L); // ivfOffset
                    bw.Write(0);  // ivfClusterCount
                    while (destFs.Position < dstMetaOffset) bw.Write((byte)0);
                }

                for (int offset = 0; offset < count; offset += Batch)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = Math.Min(Batch, count - offset);

                    srcFs.Position = srcMetaOffset + (long)offset * PackedMetaStride;
                    srcFs.ReadExactly(srcMetaBuf, 0, n * PackedMetaStride);
                    srcFs.Position = srcVectorsOffset + (long)offset * Dimension;
                    srcFs.ReadExactly(srcVecBuf, 0, n * Dimension);

                    Buffer.BlockCopy(srcMetaBuf, 0, dstMetaBuf, 0, n * PackedMetaStride);
                    var srcVecSbytes = MemoryMarshal.Cast<byte, sbyte>(srcVecBuf.AsSpan(0, n * Dimension));
                    var dstVecSbytes = MemoryMarshal.Cast<byte, sbyte>(dstVecBuf.AsSpan(0, n * MrlDimension));

                    for (int i = 0; i < n; i++)
                    {
                        var metaSlice = dstMetaBuf.AsSpan(i * PackedMetaStride, PackedMetaStride);
                        float origScale = BinaryPrimitives.ReadSingleLittleEndian(metaSlice[24..28]);
                        var fullSpan = srcVecSbytes.Slice(i * Dimension, Dimension);
                        QuantizeMrl256Prefix(fullSpan, origScale, dstVecSbytes.Slice(i * MrlDimension, MrlDimension), out float subScale);
                        BinaryPrimitives.WriteSingleLittleEndian(metaSlice[24..28], subScale);
                        if (dstBinWords is not null)
                            PackBinarySbytes(fullSpan, dstBinWords.AsSpan(i * BinaryWords, BinaryWords));
                    }

                    destFs.Position = dstMetaOffset + (long)offset * PackedMetaStride;
                    destFs.Write(dstMetaBuf, 0, n * PackedMetaStride);

                    destFs.Position = dstVectorsOffset + (long)offset * MrlDimension;
                    destFs.Write(dstVecBuf, 0, n * MrlDimension);

                    if (dstBinWords is not null)
                    {
                        destFs.Position = dstBinaryOffset + (long)offset * BinaryByteCount;
                        destFs.Write(MemoryMarshal.AsBytes(dstBinWords.AsSpan(0, n * BinaryWords)));
                    }
                }

                // Zero alignment gaps explicitly so the output matches TrySaveVecBin regardless of filesystem zeroing.
                int metaPad = (int)(dstVectorsOffset - (dstMetaOffset + dstMetaBytes));
                if (metaPad > 0)
                {
                    destFs.Position = dstMetaOffset + dstMetaBytes;
                    destFs.Write(zeroPad, 0, metaPad);
                }
                int vecPad = (int)(dstBinaryOffset - (dstVectorsOffset + (long)count * MrlDimension));
                if (vecPad > 0)
                {
                    destFs.Position = dstVectorsOffset + (long)count * MrlDimension;
                    destFs.Write(zeroPad, 0, vecPad);
                }

                if (srcVersion == VecBinVersion)
                {
                    const int CopyChunkBytes = 1024 * 1024;
                    var copyBuf = ArrayPool<byte>.Shared.Rent(CopyChunkBytes);
                    try
                    {
                        srcFs.Position = srcBinaryOffset;
                        destFs.Position = dstBinaryOffset;
                        long remaining = dstBinaryBytes;
                        while (remaining > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            int toCopy = (int)Math.Min(CopyChunkBytes, remaining);
                            srcFs.ReadExactly(copyBuf, 0, toCopy);
                            destFs.Write(copyBuf, 0, toCopy);
                            remaining -= toCopy;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(copyBuf);
                    }
                }

                destFs.Flush();
            }

            if (new FileInfo(tmp).Length != totalFileSize)
            {
                try { File.Delete(tmp); } catch { }
                return false;
            }
            tempOutputPath = tmp;
            return true;
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or EndOfStreamException or InvalidDataException)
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
            int version, storedDim, count, chCount;
            long metaOffset, vectorsOffset;
            long binaryOffset = 0, ivfOffset = 0, fileIndexOffset = 0;
            int ivfClusterCount = 0, fileIndexCount = 0;
            long requiredFileBytes;
            var channels = new List<string>();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                fileLen = fs.Length;
                if (fileLen < 64) return false;
                using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
                if (br.ReadUInt32() != VecBinMagic) return false;
                version = br.ReadInt32();
                storedDim = br.ReadInt32();
                bool validHeader = (version == VecBinVersionLegacy && storedDim == Dimension)
                    || (version == VecBinVersion && storedDim == Dimension)
                    || (version == VecBinVersionMrl && storedDim == MrlDimension)
                    || ((version == VecBinVersionV4 || version == VecBinVersionV5 || version == VecBinVersionV6) && (storedDim == Dimension || storedDim == MrlDimension));
                if (!validHeader)
                    return false;
                count = br.ReadInt32();
                chCount = br.ReadInt32();
                metaOffset = br.ReadInt64();
                vectorsOffset = br.ReadInt64();
                if (count <= 0 || chCount is < 0 or > 255 || metaOffset < 40 || (metaOffset & 63) != 0 || (vectorsOffset & 63) != 0)
                    return false;
                int vecStride = GetVecByteStride(version, storedDim);
                long minVecOff = checked(metaOffset + (long)count * PackedMetaStride);
                long expectedSize = checked(vectorsOffset + (long)count * vecStride);
                if (vectorsOffset < minVecOff || fileLen < expectedSize)
                    return false;
                requiredFileBytes = expectedSize;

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
                if (version is VecBinVersion or VecBinVersionMrl or VecBinVersionV4 or VecBinVersionV5 or VecBinVersionV6)
                {
                    binaryOffset = br.ReadInt64();
                    ivfOffset = br.ReadInt64();
                    ivfClusterCount = br.ReadInt32();
                    if (version is VecBinVersionV4 or VecBinVersionV5 or VecBinVersionV6)
                    {
                        fileIndexOffset = br.ReadInt64();
                        fileIndexCount = br.ReadInt32();
                    }
                    long minSectionOff = checked((expectedSize + 63L) & ~63L);
                    if (ivfClusterCount < 0 || ivfClusterCount > count)
                        return false;
                    if (version is VecBinVersionV4 or VecBinVersionV5 or VecBinVersionV6 && ivfClusterCount > 0)
                    {
                        if (binaryOffset != 0)
                            return false;
                    }
                    else
                    {
                        long binEnd = checked(binaryOffset + (long)count * BinaryByteCount);
                        if (binaryOffset < minSectionOff || (binaryOffset & 63) != 0 || fileLen < binEnd)
                            return false;
                        requiredFileBytes = Math.Max(requiredFileBytes, binEnd);
                        minSectionOff = checked((binEnd + 63L) & ~63L);
                    }
                    if (ivfClusterCount > 0)
                    {
                        if (ivfOffset < minSectionOff || (ivfOffset & 63) != 0)
                            return false;
                        long ivfOffsetsOffset = checked((ivfOffset + (long)ivfClusterCount * storedDim * sizeof(float) + 63L) & ~63L);
                        long ivfSlotsOffset = checked((ivfOffsetsOffset + (long)(ivfClusterCount + 1) * sizeof(int) + 63L) & ~63L);
                        long ivfClusterBinOffset = checked((ivfSlotsOffset + (long)count * sizeof(int) + 63L) & ~63L);
                        long ivfEnd = checked(ivfClusterBinOffset + (long)count * BinaryByteCount);
                        if (fileLen < ivfEnd)
                            return false;
                        requiredFileBytes = Math.Max(requiredFileBytes, ivfEnd);
                        minSectionOff = checked((ivfEnd + 63L) & ~63L);
                    }
                    if (fileIndexCount < 0 || fileIndexCount > count)
                        return false;
                    if (fileIndexCount > 0)
                    {
                        if (fileIndexOffset < minSectionOff || (fileIndexOffset & 63) != 0)
                            return false;
                        long fiOffsetsOffset = checked((fileIndexOffset + (long)fileIndexCount * sizeof(long) + 63L) & ~63L);
                        long fiSlotsOffset = checked((fiOffsetsOffset + (long)(fileIndexCount + 1) * sizeof(int) + 63L) & ~63L);
                        if (fileLen < fiSlotsOffset)
                            return false;
                        requiredFileBytes = Math.Max(requiredFileBytes, fiSlotsOffset);
                    }
                }
                if (fs.Position > metaOffset) return false;
            }

            store = MmapVectorStore.Open(path, count, storedDim, metaOffset, vectorsOffset, binaryOffset, ivfOffset, ivfClusterCount, requiredFileBytes, fileIndexOffset, fileIndexCount, isSq4: version == VecBinVersionV5, isSq4Group32: version == VecBinVersionV6);
            if (!store.ValidateFileIndexBounds(fileLen))
            {
                store.Release();
                return false;
            }
            if (store.HasIvf)
            {
                if (store.GetIvfClusterStart(0) != 0 || store.GetIvfClusterEnd(ivfClusterCount - 1) != count)
                {
                    store.Release();
                    return false;
                }
                for (int c = 0; c < ivfClusterCount; c++)
                {
                    int s = store.GetIvfClusterStart(c);
                    int e = store.GetIvfClusterEnd(c);
                    if (s < 0 || s > e || e > count)
                    {
                        store.Release();
                        return false;
                    }
                }
                if (count >= 250_000)
                {
                    int bad = 0;
                    const int block = 65536;
                    int numBlocks = (count + block - 1) / block;
                    Parallel.For(0, numBlocks, b =>
                    {
                        if (Volatile.Read(ref bad) != 0) return;
                        int s = b * block;
                        int e = Math.Min(count, s + block);
                        for (int pos = s; pos < e; pos++)
                        {
                            if ((uint)store.GetIvfSlotGlobalIndex(pos) >= (uint)count)
                            {
                                Volatile.Write(ref bad, 1);
                                return;
                            }
                        }
                    });
                    if (bad != 0)
                    {
                        store.Release();
                        return false;
                    }
                }
                else
                {
                    for (int pos = 0; pos < count; pos++)
                    {
                        int g = store.GetIvfSlotGlobalIndex(pos);
                        if ((uint)g >= (uint)count)
                        {
                            store.Release();
                            return false;
                        }
                    }
                }
            }
            var fileIdByPath = new Dictionary<string, long>(files.Count, StringComparer.Ordinal);
            foreach (var kv in files) fileIdByPath[kv.Value.Path] = kv.Key;
            var channelIds = new Dictionary<string, byte>(channels.Count, StringComparer.Ordinal);
            for (int i = 0; i < channels.Count; i++) channelIds[channels[i]] = (byte)i;

            index = new CompactVectorIndex(files, fileIdByPath, channels, channelIds, [], [], store, count, null, null, count, 0);
            store = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException or OverflowException)
        {
            store?.Release();
            return false;
        }
    }

    private static ulong ComputeDeltaBaseHash(string profileId, string baseFingerprint)
    {
        ulong hash = 14695981039346656037UL;
        static void Mix(ref ulong h, ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
            {
                h ^= b;
                h *= 1099511628211UL;
            }
        }
        byte[] pBytes = Encoding.UTF8.GetBytes(profileId);
        byte[] fBytes = Encoding.UTF8.GetBytes(baseFingerprint);
        Mix(ref hash, pBytes);
        Mix(ref hash, [(byte)'|']);
        Mix(ref hash, fBytes);
        return hash;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int b = 0; b < 8; b++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFFu] ^ (crc >> 8);
        return ~crc;
    }

    private sealed record DeltaBatch(string TargetFingerprint, long[] DeletedFileIds, List<DeltaVectorRecord> Records);

    private static bool TryReadDeltaFile(
        string deltaPath,
        string profileId,
        string baseFingerprint,
        out long validEndOffset,
        out string? tailFingerprint,
        out int totalOps,
        List<DeltaBatch>? collectBatches = null,
        Action<DeltaBatch>? onBatch = null)
    {
        validEndOffset = DeltaHeaderBytes;
        tailFingerprint = baseFingerprint;
        totalOps = 0;
        if (!File.Exists(deltaPath)) return true;

        try
        {
            using var fs = new FileStream(deltaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len < DeltaHeaderBytes) return false;

            Span<byte> hdr = stackalloc byte[DeltaHeaderBytes];
            if (!TryReadExactly(fs, hdr)) return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr) != DeltaMagic) return false;
            if (BinaryPrimitives.ReadInt32LittleEndian(hdr[4..]) != DeltaVersion) return false;
            if (BinaryPrimitives.ReadInt32LittleEndian(hdr[8..]) != Dimension) return false;
            ulong expectedHash = ComputeDeltaBaseHash(profileId, baseFingerprint);
            if (BinaryPrimitives.ReadUInt64LittleEndian(hdr[16..]) != expectedHash) return false;

            bool materialize = collectBatches is not null || onBatch is not null;
            Span<byte> frameHdr = stackalloc byte[12];
            while (fs.Position + 12 <= len)
            {
                long frameStart = fs.Position;
                if (!TryReadExactly(fs, frameHdr)) break;
                if (BinaryPrimitives.ReadUInt32LittleEndian(frameHdr) != DeltaBatchMagic) break;
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frameHdr[4..]);
                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(frameHdr[8..]);
                if (payloadLen <= 0 || payloadLen > MaxDeltaPayloadBytes || frameStart + 12L + payloadLen > len)
                    break;

                byte[] payload = ArrayPool<byte>.Shared.Rent(payloadLen);
                try
                {
                    if (!TryReadExactly(fs, payload.AsSpan(0, payloadLen))) break;
                    if (ComputeCrc32(payload.AsSpan(0, payloadLen)) != expectedCrc) break;
                    if (!TryDecodeDeltaPayload(payload.AsSpan(0, payloadLen), materialize, out var decoded, out string? targetFp, out int ops))
                        break;
                    tailFingerprint = targetFp;
                    totalOps += ops;
                    validEndOffset = frameStart + 12L + payloadLen;
                    if (decoded is not null)
                    {
                        if (onBatch is not null) onBatch(decoded);
                        else collectBatches?.Add(decoded);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(payload);
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            return false;
        }
    }

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = stream.Read(buffer[readTotal..]);
            if (n <= 0) return false;
            readTotal += n;
        }
        return true;
    }

    private static bool TryDecodeDeltaPayload(
        ReadOnlySpan<byte> payload,
        bool materializeRecords,
        out DeltaBatch? batch,
        out string? targetFingerprint,
        out int opCount)
    {
        batch = null;
        targetFingerprint = null;
        opCount = 0;
        int pos = 0;
        if (pos + 4 > payload.Length) return false;
        int fpLen = BinaryPrimitives.ReadInt32LittleEndian(payload[pos..]); pos += 4;
        if (fpLen <= 0 || fpLen > 4096 || pos + fpLen > payload.Length) return false;
        targetFingerprint = Encoding.UTF8.GetString(payload.Slice(pos, fpLen)); pos += fpLen;

        if (pos + 4 > payload.Length) return false;
        int delCount = BinaryPrimitives.ReadInt32LittleEndian(payload[pos..]); pos += 4;
        if (delCount < 0 || (long)delCount * 8L > payload.Length - pos) return false;
        long[] deletedIds = materializeRecords && delCount > 0 ? new long[delCount] : Array.Empty<long>();
        for (int i = 0; i < delCount; i++)
        {
            long fid = BinaryPrimitives.ReadInt64LittleEndian(payload[pos..]); pos += 8;
            if (materializeRecords) deletedIds[i] = fid;
        }

        if (pos + 4 > payload.Length) return false;
        int upsertCount = BinaryPrimitives.ReadInt32LittleEndian(payload[pos..]); pos += 4;
        if (upsertCount < 0) return false;
        var records = materializeRecords ? new List<DeltaVectorRecord>(upsertCount) : null;
        for (int i = 0; i < upsertCount; i++)
        {
            if (pos + 28 > payload.Length) return false;
            long segId = BinaryPrimitives.ReadInt64LittleEndian(payload[pos..]); pos += 8;
            long fid = BinaryPrimitives.ReadInt64LittleEndian(payload[pos..]); pos += 8;
            ulong unitHash = BinaryPrimitives.ReadUInt64LittleEndian(payload[pos..]); pos += 8;
            float scale = BinaryPrimitives.ReadSingleLittleEndian(payload[pos..]); pos += 4;
            int chLen = BinaryPrimitives.ReadInt32LittleEndian(payload[pos..]); pos += 4;
            if (chLen is < 0 or > 1024 || pos + chLen + Dimension > payload.Length) return false;
            string channel = chLen == 0 ? "text" : Encoding.UTF8.GetString(payload.Slice(pos, chLen));
            pos += chLen;
            if (materializeRecords)
            {
                var q = new sbyte[Dimension];
                MemoryMarshal.Cast<byte, sbyte>(payload.Slice(pos, Dimension)).CopyTo(q);
                records!.Add(new DeltaVectorRecord(segId, fid, unitHash, scale, channel, q));
            }
            pos += Dimension;
        }
        if (pos != payload.Length) return false;
        opCount = delCount + upsertCount;
        if (materializeRecords)
            batch = new DeltaBatch(targetFingerprint, deletedIds, records!);
        return true;
    }

    internal static bool TryInspectVecBinChain(
        string vecBinPath,
        string expectedProfileId,
        out string baseFingerprint,
        out string tailFingerprint,
        out int deltaOps)
    {
        baseFingerprint = string.Empty;
        tailFingerprint = string.Empty;
        deltaOps = 0;
        if (!TryInspectVecBinHeader(vecBinPath, out var baseHdr)) return false;
        if (!string.Equals(baseHdr.ProfileId, expectedProfileId, StringComparison.Ordinal)) return false;
        baseFingerprint = baseHdr.Fingerprint;
        string deltaPath = vecBinPath + ".delta";
        try
        {
            var deltaInfo = new FileInfo(deltaPath);
            if (!deltaInfo.Exists || deltaInfo.Length == 0)
            {
                tailFingerprint = baseFingerprint;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tailFingerprint = baseFingerprint;
            return true;
        }
        if (!TryReadDeltaFile(deltaPath, expectedProfileId, baseFingerprint, out _, out var tailFp, out deltaOps) || tailFp is null)
            return false;
        tailFingerprint = tailFp;
        return true;
    }

    internal static bool TryAppendVecBinDelta(
        string vecBinPath,
        string profileId,
        string expectedPrevFingerprint,
        string targetFingerprint,
        IReadOnlyList<long> deletedFileIds,
        IReadOnlyList<DeltaVectorRecord> upserts)
    {
        if (!TryInspectVecBinHeader(vecBinPath, out var baseHdr)) return false;
        if (!string.Equals(baseHdr.ProfileId, profileId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(targetFingerprint)) return false;

        string deltaPath = vecBinPath + ".delta";
        byte[] payload;
        using (var ms = new MemoryStream(Math.Max(128, upserts.Count * (Dimension + 40))))
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            byte[] fpBytes = Encoding.UTF8.GetBytes(targetFingerprint);
            bw.Write(fpBytes.Length);
            bw.Write(fpBytes);
            bw.Write(deletedFileIds.Count);
            for (int i = 0; i < deletedFileIds.Count; i++) bw.Write(deletedFileIds[i]);
            bw.Write(upserts.Count);
            for (int i = 0; i < upserts.Count; i++)
            {
                var r = upserts[i];
                if (r.Quantized.Length != Dimension) return false;
                bw.Write(r.SegmentId);
                bw.Write(r.FileId);
                bw.Write(r.UnitHash);
                bw.Write(r.Scale);
                byte[] chBytes = Encoding.UTF8.GetBytes(r.Channel ?? "text");
                bw.Write(chBytes.Length);
                bw.Write(chBytes);
                bw.Write(MemoryMarshal.AsBytes(r.Quantized.AsSpan()));
            }
            bw.Flush();
            payload = ms.ToArray();
        }
        if (payload.Length == 0 || payload.Length > MaxDeltaPayloadBytes) return false;
        uint crc = ComputeCrc32(payload);

        try
        {
            var deltaInfo = new FileInfo(deltaPath);
            if (!deltaInfo.Exists || deltaInfo.Length == 0)
            {
                if (!string.Equals(baseHdr.Fingerprint, expectedPrevFingerprint, StringComparison.Ordinal))
                    return false;
            }
            using var fs = new FileStream(deltaPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            long appendPos;
            if (fs.Length == 0)
            {
                if (!string.Equals(baseHdr.Fingerprint, expectedPrevFingerprint, StringComparison.Ordinal))
                    return false;
                Span<byte> hdr = stackalloc byte[DeltaHeaderBytes];
                hdr.Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(hdr, DeltaMagic);
                BinaryPrimitives.WriteInt32LittleEndian(hdr[4..], DeltaVersion);
                BinaryPrimitives.WriteInt32LittleEndian(hdr[8..], Dimension);
                BinaryPrimitives.WriteUInt64LittleEndian(hdr[16..], ComputeDeltaBaseHash(profileId, baseHdr.Fingerprint));
                fs.Write(hdr);
                appendPos = DeltaHeaderBytes;
            }
            else
            {
                if (!TryReadDeltaFile(deltaPath, profileId, baseHdr.Fingerprint, out long validEnd, out string? tailFp, out _)
                    || !string.Equals(tailFp, expectedPrevFingerprint, StringComparison.Ordinal))
                {
                    return false;
                }
                if (fs.Length != validEnd)
                    fs.SetLength(validEnd);
                fs.Position = validEnd;
                appendPos = validEnd;
            }

            Span<byte> frameHdr = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(frameHdr, DeltaBatchMagic);
            BinaryPrimitives.WriteInt32LittleEndian(frameHdr[4..], payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(frameHdr[8..], crc);
            fs.Position = appendPos;
            fs.Write(frameHdr);
            fs.Write(payload);
            fs.Flush(flushToDisk: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal const long DeltaCompactionThresholdBytes = 64L * 1024 * 1024;

    internal static bool IsDeltaCompactionRecommended(string vecBinPath)
    {
        try
        {
            var deltaPath = vecBinPath + ".delta";
            return File.Exists(deltaPath) && new FileInfo(deltaPath).Length >= DeltaCompactionThresholdBytes;
        }
        catch { return false; }
    }

    internal static bool TryLoadVecBinWithDelta(
        string path,
        Dictionary<long, IndexedFile> files,
        string expectedFingerprint,
        string expectedProfileId,
        out CompactVectorIndex? index,
        out int deltaOpsReplayed)
    {
        index = null;
        deltaOpsReplayed = 0;
        if (TryLoadVecBin(path, files, expectedFingerprint, expectedProfileId, out var exact))
        {
            index = exact;
            return true;
        }

        string deltaPath = path + ".delta";
        if (!File.Exists(deltaPath)) return false;
        if (!TryInspectVecBinHeader(path, out var baseHdr)) return false;
        if (!string.Equals(baseHdr.ProfileId, expectedProfileId, StringComparison.Ordinal)) return false;

        // Lightweight metadata-only validation pass avoids buffering all delta batches in RAM (2x peak).
        if (!TryReadDeltaFile(deltaPath, expectedProfileId, baseHdr.Fingerprint, out _, out var tailFp, out int preflightOps))
            return false;
        if (preflightOps <= 0 || !string.Equals(tailFp, expectedFingerprint, StringComparison.Ordinal))
            return false;

        if (!TryLoadVecBin(path, files, baseHdr.Fingerprint, expectedProfileId, out var baseIdx) || baseIdx is null)
            return false;

        try
        {
            if (!TryReadDeltaFile(
                deltaPath,
                expectedProfileId,
                baseHdr.Fingerprint,
                out _,
                out var replayTailFp,
                out int totalOps,
                onBatch: batch =>
                {
                    foreach (var delFid in batch.DeletedFileIds)
                        baseIdx.MarkFileRemoved(delFid);
                    foreach (var rec in batch.Records)
                    {
                        byte chId = baseIdx.InternChannel(rec.Channel);
                        baseIdx.Add(rec.SegmentId, rec.FileId, rec.UnitHash, chId, rec.Quantized, rec.Scale);
                    }
                }) || !string.Equals(replayTailFp, expectedFingerprint, StringComparison.Ordinal))
            {
                baseIdx.ReleaseMmap();
                return false;
            }
            deltaOpsReplayed = totalOps;
            index = baseIdx;
            return true;
        }
        catch
        {
            baseIdx.ReleaseMmap();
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
            float rawScale = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(0, 4));
            if (!float.IsFinite(rawScale) || rawScale <= 0f)
                throw new InvalidDataException("Invalid vector quantization scale.");
            var srcSbytes = MemoryMarshal.Cast<byte, sbyte>(blob.AsSpan(4, Dimension));
            long qSqSum = 0;
            for (int i = 0; i < Dimension; i++)
            {
                int q = srcSbytes[i];
                qSqSum += q * q;
            }
            double normSq = qSqSum * ((double)rawScale * rawScale);
            if (normSq is >= 0.90 and <= 1.10)
            {
                srcSbytes.CopyTo(dest);
                scale = rawScale;
                return;
            }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32MemoryRangeEntry
    {
        public nint VirtualAddress;
        public nuint NumberOfBytes;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrefetchVirtualMemory(
        nint hProcess,
        nuint NumberOfEntries,
        Win32MemoryRangeEntry[] VirtualAddresses,
        uint Flags);

    internal static void PrefetchRanges(ReadOnlySpan<(nint Address, nuint Bytes)> ranges)
    {
        if (!OperatingSystem.IsWindows() || ranges.Length == 0) return;
        try
        {
            var entries = new Win32MemoryRangeEntry[ranges.Length];
            for (int i = 0; i < ranges.Length; i++)
            {
                entries[i] = new Win32MemoryRangeEntry
                {
                    VirtualAddress = ranges[i].Address,
                    NumberOfBytes = ranges[i].Bytes
                };
            }
            _ = PrefetchVirtualMemory(GetCurrentProcess(), (nuint)entries.Length, entries, 0);
        }
        catch
        {
            // Best-effort OS page prefetch hint.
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
    internal static void QuantizeQuery(ReadOnlySpan<float> query, Span<short> qInt16, out float queryScale) =>
        QuantizeVectorExact(query[..Dimension], qInt16, out queryScale);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void QuantizeQueryPrefix(ReadOnlySpan<float> query, int dim, Span<short> qInt16, out float queryScale)
    {
        if (dim == query.Length)
        {
            QuantizeVectorExact(query, qInt16, out queryScale);
            return;
        }
        Span<float> prefix = stackalloc float[dim];
        query[..dim].CopyTo(prefix);
        NormalizeSlice(prefix);
        QuantizeVectorExact(prefix, qInt16, out queryScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuantizeVectorExact(ReadOnlySpan<float> vec, Span<short> qInt16, out float queryScale)
    {
        float maxAbs = 0f;
        for (int i = 0; i < vec.Length; i++)
        {
            float a = MathF.Abs(vec[i]);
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
        for (int i = 0; i < vec.Length; i++)
        {
            int q = (int)MathF.Round(vec[i] * invScale);
            qInt16[i] = (short)Math.Clamp(q, -16384, 16384);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PackBinarySbytes(ReadOnlySpan<sbyte> quantized, Span<ulong> destWords)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            ref sbyte srcRef = ref MemoryMarshal.GetReference(quantized);
            var zero = Vector512<sbyte>.Zero;
            for (int w = 0; w < BinaryWords; w++)
            {
                var v = Vector512.LoadUnsafe(ref srcRef, (nuint)(w << 6));
                destWords[w] = Vector512.GreaterThanOrEqual(v, zero).ExtractMostSignificantBits();
            }
            return;
        }
        for (int w = 0; w < BinaryWords; w++)
        {
            ulong word = 0;
            int off = w << 6;
            for (int b = 0; b < 64; b++)
                if (quantized[off + b] >= 0) word |= 1UL << b;
            destWords[w] = word;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeIvfClusterCount(int count, int ivfThreshold) =>
        count >= ivfThreshold
            ? (count >= IvfVectorThreshold
                ? Math.Clamp((int)(Math.Sqrt(count) * 4.0), 256, ushort.MaxValue)
                : Math.Clamp((int)(Math.Sqrt(count) * 2.0), Math.Min(count, 8), 2048))
            : 0;

    private static int FindNearestCluster(
        ReadOnlySpan<sbyte> vSpan,
        float vScale,
        ulong* vb,
        int storedDim,
        int k,
        short[] cInt16,
        float[] cScales,
        ulong* pCBin,
        int cBinWords,
        Span<(int Dist, int Cluster)> topBuf)
    {
        int topCheck = topBuf.Length;
        int filled = 0;
        int worstPos = 0;
        int worstDist = -1;
        bool isMrl = storedDim == MrlDimension;
        for (int c = 0; c < k; c++)
        {
            int dist = isMrl
                ? HammingDistance256(vb, pCBin + (long)c * cBinWords)
                : HammingDistance(vb, pCBin + (long)c * cBinWords);
            if (filled < topCheck)
            {
                topBuf[filled] = (dist, c);
                if (dist > worstDist) { worstDist = dist; worstPos = filled; }
                filled++;
            }
            else if (dist < worstDist)
            {
                topBuf[worstPos] = (dist, c);
                worstDist = -1;
                for (int t = 0; t < topCheck; t++)
                    if (topBuf[t].Dist > worstDist) { worstDist = topBuf[t].Dist; worstPos = t; }
            }
        }

        int bestC = 0;
        double bestDot = double.NegativeInfinity;
        for (int t = 0; t < filled; t++)
        {
            int cl = topBuf[t].Cluster;
            double dot = isMrl
                ? DotInt8PreQuantized256(vSpan, vScale, cInt16.AsSpan(cl * MrlDimension, MrlDimension), cScales[cl])
                : DotInt8PreQuantized(vSpan, vScale, cInt16.AsSpan(cl * Dimension, Dimension), cScales[cl]);
            if (dot > bestDot) { bestDot = dot; bestC = cl; }
        }
        return bestC;
    }

    private static int FindNearestClusterSq4(
        ReadOnlySpan<byte> sq4Span,
        float vScale,
        ulong* vb,
        int storedDim,
        int k,
        short[] cInt16,
        float[] cScales,
        ulong* pCBin,
        int cBinWords,
        Span<(int Dist, int Cluster)> topBuf)
    {
        int topCheck = topBuf.Length;
        int filled = 0;
        int worstPos = 0;
        int worstDist = -1;
        bool isMrl = storedDim == MrlDimension;
        for (int c = 0; c < k; c++)
        {
            int dist = isMrl
                ? HammingDistance256(vb, pCBin + (long)c * cBinWords)
                : HammingDistance(vb, pCBin + (long)c * cBinWords);
            if (filled < topCheck)
            {
                topBuf[filled] = (dist, c);
                if (dist > worstDist) { worstDist = dist; worstPos = filled; }
                filled++;
            }
            else if (dist < worstDist)
            {
                topBuf[worstPos] = (dist, c);
                worstDist = -1;
                for (int t = 0; t < topCheck; t++)
                    if (topBuf[t].Dist > worstDist) { worstDist = topBuf[t].Dist; worstPos = t; }
            }
        }

        int bestC = 0;
        double bestDot = double.NegativeInfinity;
        for (int t = 0; t < filled; t++)
        {
            int cl = topBuf[t].Cluster;
            double dot = DotSq4PreQuantizedN(sq4Span, vScale, cInt16.AsSpan(cl * storedDim, storedDim), cScales[cl], (nuint)storedDim);
            if (dot > bestDot) { bestDot = dot; bestC = cl; }
        }
        return bestC;
    }

    private static int FindNearestClusterSq4Group32(
        ReadOnlySpan<byte> sq4Block,
        ulong* vb,
        int storedDim,
        int k,
        short[] cInt16,
        float[] cScales,
        ulong* pCBin,
        int cBinWords,
        Span<(int Dist, int Cluster)> topBuf)
    {
        int topCheck = topBuf.Length;
        int filled = 0;
        int worstPos = 0;
        int worstDist = -1;
        bool isMrl = storedDim == MrlDimension;
        for (int c = 0; c < k; c++)
        {
            int dist = isMrl
                ? HammingDistance256(vb, pCBin + (long)c * cBinWords)
                : HammingDistance(vb, pCBin + (long)c * cBinWords);
            if (filled < topCheck)
            {
                topBuf[filled] = (dist, c);
                if (dist > worstDist) { worstDist = dist; worstPos = filled; }
                filled++;
            }
            else if (dist < worstDist)
            {
                topBuf[worstPos] = (dist, c);
                worstDist = -1;
                for (int t = 0; t < topCheck; t++)
                    if (topBuf[t].Dist > worstDist) { worstDist = topBuf[t].Dist; worstPos = t; }
            }
        }

        int bestC = 0;
        double bestDot = double.NegativeInfinity;
        for (int t = 0; t < filled; t++)
        {
            int cl = topBuf[t].Cluster;
            double dot = DotSq4Group32PreQuantized(sq4Block, cInt16.AsSpan(cl * storedDim, storedDim), cScales[cl], storedDim);
            if (dot > bestDot) { bestDot = dot; bestC = cl; }
        }
        return bestC;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PackBinaryQuery(ReadOnlySpan<float> query, Span<ulong> destWords) =>
        PackBinaryWords(query, destWords, BinaryWords);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void PackBinaryWords(ReadOnlySpan<float> query, Span<ulong> destWords, int wordCount)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            ref float fRef = ref MemoryMarshal.GetReference(query);
            var zero = Vector512<float>.Zero;
            for (int w = 0; w < wordCount; w++)
            {
                nuint off = (nuint)(w << 6);
                ulong m0 = Vector512.GreaterThanOrEqual(Vector512.LoadUnsafe(ref fRef, off), zero).ExtractMostSignificantBits();
                ulong m1 = Vector512.GreaterThanOrEqual(Vector512.LoadUnsafe(ref fRef, off + 16), zero).ExtractMostSignificantBits();
                ulong m2 = Vector512.GreaterThanOrEqual(Vector512.LoadUnsafe(ref fRef, off + 32), zero).ExtractMostSignificantBits();
                ulong m3 = Vector512.GreaterThanOrEqual(Vector512.LoadUnsafe(ref fRef, off + 48), zero).ExtractMostSignificantBits();
                destWords[w] = m0 | (m1 << 16) | (m2 << 32) | (m3 << 48);
            }
            return;
        }
        for (int w = 0; w < wordCount; w++)
        {
            ulong word = 0;
            int off = w << 6;
            for (int b = 0; b < 64; b++)
                if (query[off + b] >= 0f) word |= 1UL << b;
            destWords[w] = word;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int HammingDistance256(ulong* a, ulong* b)
    {
        return
            BitOperations.PopCount(a[0] ^ b[0]) +
            BitOperations.PopCount(a[1] ^ b[1]) +
            BitOperations.PopCount(a[2] ^ b[2]) +
            BitOperations.PopCount(a[3] ^ b[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int HammingDistance(ulong* a, ulong* b)
    {
        return
            BitOperations.PopCount(a[0] ^ b[0]) +
            BitOperations.PopCount(a[1] ^ b[1]) +
            BitOperations.PopCount(a[2] ^ b[2]) +
            BitOperations.PopCount(a[3] ^ b[3]) +
            BitOperations.PopCount(a[4] ^ b[4]) +
            BitOperations.PopCount(a[5] ^ b[5]) +
            BitOperations.PopCount(a[6] ^ b[6]) +
            BitOperations.PopCount(a[7] ^ b[7]) +
            BitOperations.PopCount(a[8] ^ b[8]) +
            BitOperations.PopCount(a[9] ^ b[9]) +
            BitOperations.PopCount(a[10] ^ b[10]) +
            BitOperations.PopCount(a[11] ^ b[11]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int HammingDistanceWithCutoff(ulong* a, ulong* b, int cutoff)
    {
        int d =
            BitOperations.PopCount(a[0] ^ b[0]) +
            BitOperations.PopCount(a[1] ^ b[1]) +
            BitOperations.PopCount(a[2] ^ b[2]) +
            BitOperations.PopCount(a[3] ^ b[3]) +
            BitOperations.PopCount(a[4] ^ b[4]) +
            BitOperations.PopCount(a[5] ^ b[5]);
        if (d >= cutoff) return d;
        return d +
            BitOperations.PopCount(a[6] ^ b[6]) +
            BitOperations.PopCount(a[7] ^ b[7]) +
            BitOperations.PopCount(a[8] ^ b[8]) +
            BitOperations.PopCount(a[9] ^ b[9]) +
            BitOperations.PopCount(a[10] ^ b[10]) +
            BitOperations.PopCount(a[11] ^ b[11]);
    }

    internal static int HammingDistanceWithCutoff(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b, int cutoff)
    {
        if (a.Length < BinaryWords || b.Length < BinaryWords)
            throw new ArgumentException("Expected 768-bit binary vectors.");
        fixed (ulong* pa = a)
        fixed (ulong* pb = b)
            return HammingDistanceWithCutoff(pa, pb, cutoff);
    }

    internal static string ActiveDotKernelName =>
        Avx512BW.IsSupported && Vector512.IsHardwareAccelerated ? "Avx512BW"
        : AvxVnni.IsSupported && Vector256.IsHardwareAccelerated ? "AvxVnni"
        : Avx2.IsSupported && Vector256.IsHardwareAccelerated ? "Avx2"
        : "Scalar";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotInt8PreQuantized(ReadOnlySpan<sbyte> quantized, float vecScale, ReadOnlySpan<short> qInt16, float queryScale) =>
        DotInt8PreQuantizedN(quantized, vecScale, qInt16, queryScale, Dimension);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotInt8PreQuantized256(ReadOnlySpan<sbyte> quantized, float vecScale, ReadOnlySpan<short> qInt16, float queryScale) =>
        DotInt8PreQuantizedN(quantized, vecScale, qInt16, queryScale, MrlDimension);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double DotInt8PreQuantizedN(ReadOnlySpan<sbyte> quantized, float vecScale, ReadOnlySpan<short> qInt16, float queryScale, nuint dim)
    {
        if (queryScale == 0f || vecScale == 0f) return 0.0;
        if (Avx512BW.IsSupported && Vector512.IsHardwareAccelerated)
        {
            ref sbyte vecRef = ref MemoryMarshal.GetReference(quantized);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var acc0 = Vector512<int>.Zero;
            var acc1 = Vector512<int>.Zero;
            for (nuint i = 0; i < dim; i += 64)
            {
                var s0 = Vector256.LoadUnsafe(ref vecRef, i);
                var q0 = Vector512.LoadUnsafe(ref qRef, i);
                acc0 = Avx512BW.Add(acc0, Avx512BW.MultiplyAddAdjacent(Avx512BW.ConvertToVector512Int16(s0), q0));

                var s1 = Vector256.LoadUnsafe(ref vecRef, i + 32);
                var q1 = Vector512.LoadUnsafe(ref qRef, i + 32);
                acc1 = Avx512BW.Add(acc1, Avx512BW.MultiplyAddAdjacent(Avx512BW.ConvertToVector512Int16(s1), q1));
            }
            long total = (long)Vector512.Sum(acc0) + Vector512.Sum(acc1);
            return total * ((double)vecScale * queryScale);
        }
        if (AvxVnni.IsSupported && Vector256.IsHardwareAccelerated)
            return DotInt8PreQuantizedAvxVnni(quantized, vecScale, qInt16, queryScale, dim);
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref sbyte vecRef = ref MemoryMarshal.GetReference(quantized);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            var acc2 = Vector256<int>.Zero;
            var acc3 = Vector256<int>.Zero;
            for (nuint i = 0; i < dim; i += 64)
            {
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i)), Vector256.LoadUnsafe(ref qRef, i)));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i + 16)), Vector256.LoadUnsafe(ref qRef, i + 16)));
                acc2 = Avx2.Add(acc2, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i + 32)), Vector256.LoadUnsafe(ref qRef, i + 32)));
                acc3 = Avx2.Add(acc3, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i + 48)), Vector256.LoadUnsafe(ref qRef, i + 48)));
            }
            long total = (long)Vector256.Sum(acc0) + Vector256.Sum(acc1) + Vector256.Sum(acc2) + Vector256.Sum(acc3);
            return total * ((double)vecScale * queryScale);
        }
        long scalar = 0;
        for (int i = 0; i < (int)dim; i++)
            scalar += (long)quantized[i] * qInt16[i];
        return scalar * ((double)vecScale * queryScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotInt8PreQuantizedAvxVnni(ReadOnlySpan<sbyte> quantized, float vecScale, ReadOnlySpan<short> qInt16, float queryScale, nuint dim)
    {
        if (queryScale == 0f || vecScale == 0f) return 0.0;
        ref sbyte vecRef = ref MemoryMarshal.GetReference(quantized);
        ref short qRef = ref MemoryMarshal.GetReference(qInt16);
        var acc0 = Vector256<int>.Zero;
        var acc1 = Vector256<int>.Zero;
        var acc2 = Vector256<int>.Zero;
        var acc3 = Vector256<int>.Zero;
        for (nuint i = 0; i < dim; i += 64)
        {
            acc0 = AvxVnni.MultiplyWideningAndAdd(acc0, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i)), Vector256.LoadUnsafe(ref qRef, i));
            acc1 = AvxVnni.MultiplyWideningAndAdd(acc1, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i + 16)), Vector256.LoadUnsafe(ref qRef, i + 16));
            acc2 = AvxVnni.MultiplyWideningAndAdd(acc2, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i + 32)), Vector256.LoadUnsafe(ref qRef, i + 32));
            acc3 = AvxVnni.MultiplyWideningAndAdd(acc3, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref vecRef, i + 48)), Vector256.LoadUnsafe(ref qRef, i + 48));
        }
        long total = (long)Vector256.Sum(acc0) + Vector256.Sum(acc1) + Vector256.Sum(acc2) + Vector256.Sum(acc3);
        return total * ((double)vecScale * queryScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotInt8PreQuantized4x(
        ReadOnlySpan<sbyte> v0, float s0Scale,
        ReadOnlySpan<sbyte> v1, float s1Scale,
        ReadOnlySpan<sbyte> v2, float s2Scale,
        ReadOnlySpan<sbyte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        out double d0, out double d1, out double d2, out double d3) =>
        DotInt8PreQuantized4xN(v0, s0Scale, v1, s1Scale, v2, s2Scale, v3, s3Scale, qInt16, queryScale, Dimension, out d0, out d1, out d2, out d3);

    internal static void QuantizeSq4FromFloat(ReadOnlySpan<float> src, int dim, Span<byte> dstPacked, out float sq4Scale)
    {
        if ((dim & 31) != 0 || dstPacked.Length < (dim >> 1))
            throw new ArgumentException("SQ4 dimension must be a multiple of 32.");
        if (dim == MrlDimension && src.Length > MrlDimension)
        {
            Span<float> prefix = stackalloc float[MrlDimension];
            src[..MrlDimension].CopyTo(prefix);
            NormalizeSlice(prefix);
            QuantizeSq4Core(prefix, dim, dstPacked, out sq4Scale);
            return;
        }
        QuantizeSq4Core(src[..dim], dim, dstPacked, out sq4Scale);
    }

    internal static void QuantizeSq4(ReadOnlySpan<sbyte> src, float origScale, int dim, Span<byte> dstPacked, out float sq4Scale)
    {
        if ((dim & 31) != 0 || dstPacked.Length < (dim >> 1))
            throw new ArgumentException("SQ4 dimension must be a multiple of 32.");
        Span<float> floats = dim <= 1024 ? stackalloc float[dim] : new float[dim];
        for (int i = 0; i < dim; i++)
            floats[i] = src[i] * origScale;
        if (dim == MrlDimension && src.Length > MrlDimension)
            NormalizeSlice(floats);
        QuantizeSq4Core(floats, dim, dstPacked, out sq4Scale);
    }

    private static void QuantizeSq4Core(ReadOnlySpan<float> vals, int dim, Span<byte> dstPacked, out float sq4Scale)
    {
        double sumSq = 0;
        float maxAbs = 0f;
        for (int i = 0; i < dim; i++)
        {
            float v = vals[i];
            float a = MathF.Abs(v);
            if (a > maxAbs) maxAbs = a;
            sumSq += (double)v * v;
        }
        if (maxAbs <= 1e-12f || sumSq <= 1e-12)
        {
            dstPacked[..(dim >> 1)].Fill(0x88);
            sq4Scale = 0f;
            return;
        }
        float rms = MathF.Sqrt((float)(sumSq / dim));
        // Preserve full dynamic range for spiky/sparse vectors (e.g., dominant coordinate > 5% of L2 energy) while clipping dense tails at 3.2 sigma.
        float clipMax = ((double)maxAbs * maxAbs > 0.05 * sumSq)
            ? maxAbs
            : MathF.Min(maxAbs, 3.2f * rms);
        if (clipMax <= 1e-12f) clipMax = maxAbs;
        sq4Scale = clipMax / 7.0f;
        float invScale = 1.0f / sq4Scale;
        for (int b = 0; b < dim; b += 32)
        {
            int dstOff = b >> 1;
            for (int j = 0; j < 16; j++)
            {
                int lo = Math.Clamp((int)MathF.Round(vals[b + j] * invScale), -7, 7) + 8;
                int hi = Math.Clamp((int)MathF.Round(vals[b + 16 + j] * invScale), -7, 7) + 8;
                dstPacked[dstOff + j] = (byte)(lo | (hi << 4));
            }
        }
    }

    internal static void DequantizeSq4ToFloats(ReadOnlySpan<byte> packedVec, float vecScale, int dim, Span<float> dst)
    {
        for (int b = 0; b < dim; b += 32)
        {
            int packedBase = b >> 1;
            for (int j = 0; j < 16; j++)
            {
                byte p = packedVec[packedBase + j];
                dst[b + j] = ((p & 0x0F) - 8) * vecScale;
                dst[b + 16 + j] = ((p >> 4) - 8) * vecScale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotSq4PreQuantized(ReadOnlySpan<byte> packedVec, float vecScale, ReadOnlySpan<short> qInt16, float queryScale) =>
        DotSq4PreQuantizedN(packedVec, vecScale, qInt16, queryScale, Dimension);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotSq4PreQuantized256(ReadOnlySpan<byte> packedVec, float vecScale, ReadOnlySpan<short> qInt16, float queryScale) =>
        DotSq4PreQuantizedN(packedVec, vecScale, qInt16, queryScale, MrlDimension);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double DotSq4PreQuantizedN(ReadOnlySpan<byte> packedVec, float vecScale, ReadOnlySpan<short> qInt16, float queryScale, nuint dim)
    {
        if (queryScale == 0f || vecScale == 0f) return 0.0;
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref byte pRef = ref MemoryMarshal.GetReference(packedVec);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var maskLow = Vector128.Create((byte)0x0F);
            var bias8 = Vector256.Create((short)8);
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (nuint b = 0; b < dim; b += 32)
            {
                var raw = Vector128.LoadUnsafe(ref pRef, b >> 1);
                var loBytes = Sse2.And(raw, maskLow);
                var hiBytes = Sse2.And(Sse2.ShiftRightLogical(raw.AsUInt16(), 4).AsByte(), maskLow);
                var lo16 = Avx2.Subtract(Avx2.ConvertToVector256Int16(loBytes), bias8);
                var hi16 = Avx2.Subtract(Avx2.ConvertToVector256Int16(hiBytes), bias8);
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(lo16, Vector256.LoadUnsafe(ref qRef, b)));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(hi16, Vector256.LoadUnsafe(ref qRef, b + 16)));
            }
            long total = (long)Vector256.Sum(acc0) + Vector256.Sum(acc1);
            return total * ((double)vecScale * queryScale);
        }
        long scalar = 0;
        int dimInt = (int)dim;
        for (int b = 0; b < dimInt; b += 32)
        {
            int packedBase = b >> 1;
            for (int j = 0; j < 16; j++)
            {
                byte p = packedVec[packedBase + j];
                scalar += (long)((p & 0x0F) - 8) * qInt16[b + j];
                scalar += (long)((p >> 4) - 8) * qInt16[b + 16 + j];
            }
        }
        return scalar * ((double)vecScale * queryScale);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotSq4PreQuantized4x(
        ReadOnlySpan<byte> v0, float s0Scale,
        ReadOnlySpan<byte> v1, float s1Scale,
        ReadOnlySpan<byte> v2, float s2Scale,
        ReadOnlySpan<byte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        out double d0, out double d1, out double d2, out double d3) =>
        DotSq4PreQuantized4xN(v0, s0Scale, v1, s1Scale, v2, s2Scale, v3, s3Scale, qInt16, queryScale, Dimension, out d0, out d1, out d2, out d3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotSq4PreQuantized256_4x(
        ReadOnlySpan<byte> v0, float s0Scale,
        ReadOnlySpan<byte> v1, float s1Scale,
        ReadOnlySpan<byte> v2, float s2Scale,
        ReadOnlySpan<byte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        out double d0, out double d1, out double d2, out double d3) =>
        DotSq4PreQuantized4xN(v0, s0Scale, v1, s1Scale, v2, s2Scale, v3, s3Scale, qInt16, queryScale, MrlDimension, out d0, out d1, out d2, out d3);

    // True 4-way register-reusing SQ4 dot product: loads query qLo/qHi, maskLow, and bias8 once per chunk
    // and accumulates all 4 candidate vectors in parallel (AVX2; clean scalar fallback).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DotSq4PreQuantized4xN(
        ReadOnlySpan<byte> v0, float s0Scale,
        ReadOnlySpan<byte> v1, float s1Scale,
        ReadOnlySpan<byte> v2, float s2Scale,
        ReadOnlySpan<byte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        nuint dim,
        out double d0, out double d1, out double d2, out double d3)
    {
        if (queryScale == 0f)
        {
            d0 = d1 = d2 = d3 = 0.0;
            return;
        }
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref byte p0 = ref MemoryMarshal.GetReference(v0);
            ref byte p1 = ref MemoryMarshal.GetReference(v1);
            ref byte p2 = ref MemoryMarshal.GetReference(v2);
            ref byte p3 = ref MemoryMarshal.GetReference(v3);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var maskLow = Vector128.Create((byte)0x0F);
            var bias8 = Vector256.Create((short)8);
            var a0 = Vector256<int>.Zero;
            var a1 = Vector256<int>.Zero;
            var a2 = Vector256<int>.Zero;
            var a3 = Vector256<int>.Zero;
            for (nuint b = 0; b < dim; b += 32)
            {
                nuint off = b >> 1;
                var qLo = Vector256.LoadUnsafe(ref qRef, b);
                var qHi = Vector256.LoadUnsafe(ref qRef, b + 16);

                var r0 = Vector128.LoadUnsafe(ref p0, off);
                a0 = Avx2.Add(a0, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r0, maskLow)), bias8), qLo));
                a0 = Avx2.Add(a0, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r0.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));

                var r1 = Vector128.LoadUnsafe(ref p1, off);
                a1 = Avx2.Add(a1, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r1, maskLow)), bias8), qLo));
                a1 = Avx2.Add(a1, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r1.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));

                var r2 = Vector128.LoadUnsafe(ref p2, off);
                a2 = Avx2.Add(a2, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r2, maskLow)), bias8), qLo));
                a2 = Avx2.Add(a2, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r2.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));

                var r3 = Vector128.LoadUnsafe(ref p3, off);
                a3 = Avx2.Add(a3, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r3, maskLow)), bias8), qLo));
                a3 = Avx2.Add(a3, Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r3.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));
            }
            d0 = s0Scale == 0f ? 0.0 : Vector256.Sum(a0) * ((double)s0Scale * queryScale);
            d1 = s1Scale == 0f ? 0.0 : Vector256.Sum(a1) * ((double)s1Scale * queryScale);
            d2 = s2Scale == 0f ? 0.0 : Vector256.Sum(a2) * ((double)s2Scale * queryScale);
            d3 = s3Scale == 0f ? 0.0 : Vector256.Sum(a3) * ((double)s3Scale * queryScale);
            return;
        }
        d0 = DotSq4PreQuantizedN(v0, s0Scale, qInt16, queryScale, dim);
        d1 = DotSq4PreQuantizedN(v1, s1Scale, qInt16, queryScale, dim);
        d2 = DotSq4PreQuantizedN(v2, s2Scale, qInt16, queryScale, dim);
        d3 = DotSq4PreQuantizedN(v3, s3Scale, qInt16, queryScale, dim);
    }

    // Group-32 per-block SQ4 codec (8 Half scales + 128 B packed nibbles = 144 B per 256d vector)
    // eliminating single-vector global clipping distortion for .vecbin v6.
    internal const int Sq4GroupSize = 32;
    internal const int Sq4Block256ScalesBytes = (MrlDimension / Sq4GroupSize) * 2; // 16 bytes
    internal const int Sq4Block256TotalBytes = Sq4Block256ScalesBytes + (MrlDimension / 2); // 144 bytes

    internal static void QuantizeSq4Group32(ReadOnlySpan<float> src, Span<byte> dst)
    {
        int dim = src.Length;
        int groups = dim / Sq4GroupSize;
        int scalesBytes = groups * 2;
        var scalesSpan = dst[..scalesBytes];
        var packedSpan = dst[scalesBytes..];
        for (int g = 0; g < groups; g++)
        {
            int baseOff = g * Sq4GroupSize;
            float maxAbs = 0f;
            for (int i = 0; i < Sq4GroupSize; i++)
            {
                float a = MathF.Abs(src[baseOff + i]);
                if (a > maxAbs) maxAbs = a;
            }
            float scale = maxAbs > 1e-12f ? maxAbs / 7.0f : 0f;
            Half hScale = (Half)scale;
            BinaryPrimitives.WriteHalfLittleEndian(scalesSpan.Slice(g * 2, 2), hScale);
            float effScale = (float)hScale;
            float invScale = effScale > 1e-12f ? 1.0f / effScale : 0f;
            int pBase = g * (Sq4GroupSize / 2);
            for (int j = 0; j < 16; j++)
            {
                int qLo = Math.Clamp((int)MathF.Round(src[baseOff + j] * invScale) + 8, 1, 15);
                int qHi = Math.Clamp((int)MathF.Round(src[baseOff + 16 + j] * invScale) + 8, 1, 15);
                packedSpan[pBase + j] = (byte)(qLo | (qHi << 4));
            }
        }
    }

    internal static double DotSq4Group32(ReadOnlySpan<byte> sq4Block, ReadOnlySpan<float> query)
    {
        int dim = query.Length;
        int groups = dim / Sq4GroupSize;
        int scalesBytes = groups * 2;
        var scalesSpan = sq4Block[..scalesBytes];
        var packedSpan = sq4Block[scalesBytes..];
        double total = 0.0;
        for (int g = 0; g < groups; g++)
        {
            float scale = (float)BinaryPrimitives.ReadHalfLittleEndian(scalesSpan.Slice(g * 2, 2));
            if (scale == 0f) continue;
            int baseOff = g * Sq4GroupSize;
            int pBase = g * (Sq4GroupSize / 2);
            double groupDot = 0.0;
            for (int j = 0; j < 16; j++)
            {
                byte p = packedSpan[pBase + j];
                groupDot += ((p & 0x0F) - 8) * query[baseOff + j];
                groupDot += ((p >> 4) - 8) * query[baseOff + 16 + j];
            }
            total += groupDot * scale;
        }
        return total;
    }

    internal static void QuantizeSq4Group32(ReadOnlySpan<sbyte> src, float origScale, int dim, Span<byte> dstBlock)
    {
        Span<float> floats = dim <= 768 ? stackalloc float[dim] : new float[dim];
        for (int d = 0; d < dim; d++)
            floats[d] = src[d] * origScale;
        if (dim == MrlDimension)
        {
            double sq = 0;
            for (int d = 0; d < dim; d++) sq += (double)floats[d] * floats[d];
            if (sq > 1e-12)
            {
                float invNorm = (float)(1.0 / Math.Sqrt(sq));
                for (int d = 0; d < dim; d++) floats[d] *= invNorm;
            }
        }
        QuantizeSq4Group32(floats, dstBlock);
    }

    internal static void DequantizeSq4Group32ToFloats(ReadOnlySpan<byte> sq4Block, int dim, Span<float> dst)
    {
        int groups = dim / Sq4GroupSize;
        int scalesBytes = groups * 2;
        var scalesSpan = sq4Block[..scalesBytes];
        var packedSpan = sq4Block[scalesBytes..];
        for (int g = 0; g < groups; g++)
        {
            float scale = (float)BinaryPrimitives.ReadHalfLittleEndian(scalesSpan.Slice(g * 2, 2));
            int baseOff = g * Sq4GroupSize;
            int pBase = g * (Sq4GroupSize / 2);
            if (scale == 0f)
            {
                dst.Slice(baseOff, Sq4GroupSize).Clear();
                continue;
            }
            for (int j = 0; j < 16; j++)
            {
                byte p = packedSpan[pBase + j];
                dst[baseOff + j] = ((p & 0x0F) - 8) * scale;
                dst[baseOff + 16 + j] = ((p >> 4) - 8) * scale;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotSq4Group32PreQuantized256(ReadOnlySpan<byte> sq4Block, ReadOnlySpan<short> qInt16, float queryScale) =>
        DotSq4Group32PreQuantized(sq4Block, qInt16, queryScale, MrlDimension);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double DotSq4Group32PreQuantized768(ReadOnlySpan<byte> sq4Block, ReadOnlySpan<short> qInt16, float queryScale) =>
        DotSq4Group32PreQuantized(sq4Block, qInt16, queryScale, Dimension);

    internal static double DotSq4Group32PreQuantized(ReadOnlySpan<byte> sq4Block, ReadOnlySpan<short> qInt16, float queryScale, int dim)
    {
        if (queryScale == 0f) return 0.0;
        int groups = dim / Sq4GroupSize;
        int scalesBytes = groups * 2;
        double total = 0.0;
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref byte pRef = ref MemoryMarshal.GetReference(sq4Block);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var maskLow = Vector128.Create((byte)0x0F);
            var bias8 = Vector256.Create((short)8);
            for (int g = 0; g < groups; g++)
            {
                float scale = (float)BinaryPrimitives.ReadHalfLittleEndian(sq4Block.Slice(g * 2, 2));
                if (scale == 0f) continue;
                nuint b = (nuint)(g * Sq4GroupSize);
                nuint off = (nuint)(scalesBytes + g * (Sq4GroupSize / 2));
                var raw = Vector128.LoadUnsafe(ref pRef, off);
                var lo = Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(raw, maskLow)), bias8);
                var hi = Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(raw.AsUInt16(), 4).AsByte(), maskLow)), bias8);
                var gAcc = Avx2.Add(
                    Avx2.MultiplyAddAdjacent(lo, Vector256.LoadUnsafe(ref qRef, b)),
                    Avx2.MultiplyAddAdjacent(hi, Vector256.LoadUnsafe(ref qRef, b + 16)));
                total += (double)Vector256.Sum(gAcc) * scale;
            }
            return total * queryScale;
        }
        var scalesSpan = sq4Block[..scalesBytes];
        var packedSpan = sq4Block[scalesBytes..];
        for (int g = 0; g < groups; g++)
        {
            float scale = (float)BinaryPrimitives.ReadHalfLittleEndian(scalesSpan.Slice(g * 2, 2));
            if (scale == 0f) continue;
            int baseOff = g * Sq4GroupSize;
            int pBase = g * (Sq4GroupSize / 2);
            int gDot = 0;
            for (int j = 0; j < 16; j++)
            {
                byte p = packedSpan[pBase + j];
                gDot += ((p & 0x0F) - 8) * qInt16[baseOff + j];
                gDot += ((p >> 4) - 8) * qInt16[baseOff + 16 + j];
            }
            total += (double)gDot * scale;
        }
        return total * queryScale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotSq4Group32PreQuantized4x(
        ReadOnlySpan<byte> v0, ReadOnlySpan<byte> v1, ReadOnlySpan<byte> v2, ReadOnlySpan<byte> v3,
        ReadOnlySpan<short> qInt16, float queryScale,
        out double d0, out double d1, out double d2, out double d3) =>
        DotSq4Group32PreQuantized4xN(v0, v1, v2, v3, qInt16, queryScale, Dimension, out d0, out d1, out d2, out d3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotSq4Group32PreQuantized256_4x(
        ReadOnlySpan<byte> v0, ReadOnlySpan<byte> v1, ReadOnlySpan<byte> v2, ReadOnlySpan<byte> v3,
        ReadOnlySpan<short> qInt16, float queryScale,
        out double d0, out double d1, out double d2, out double d3) =>
        DotSq4Group32PreQuantized4xN(v0, v1, v2, v3, qInt16, queryScale, MrlDimension, out d0, out d1, out d2, out d3);

    // True 4-way register-reusing Group-32 SQ4 dot product for .vecbin v6:
    // loads qLo, qHi, maskLow, and bias8 once per 32-dim group across all 4 candidate vectors.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DotSq4Group32PreQuantized4xN(
        ReadOnlySpan<byte> v0, ReadOnlySpan<byte> v1, ReadOnlySpan<byte> v2, ReadOnlySpan<byte> v3,
        ReadOnlySpan<short> qInt16, float queryScale, int dim,
        out double d0, out double d1, out double d2, out double d3)
    {
        if (queryScale == 0f)
        {
            d0 = d1 = d2 = d3 = 0.0;
            return;
        }
        int groups = dim / Sq4GroupSize;
        int scalesBytes = groups * 2;
        double a0 = 0.0, a1 = 0.0, a2 = 0.0, a3 = 0.0;
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref byte p0 = ref MemoryMarshal.GetReference(v0);
            ref byte p1 = ref MemoryMarshal.GetReference(v1);
            ref byte p2 = ref MemoryMarshal.GetReference(v2);
            ref byte p3 = ref MemoryMarshal.GetReference(v3);
            ref short qRef = ref MemoryMarshal.GetReference(qInt16);
            var maskLow = Vector128.Create((byte)0x0F);
            var bias8 = Vector256.Create((short)8);
            for (int g = 0; g < groups; g++)
            {
                nuint b = (nuint)(g * Sq4GroupSize);
                nuint off = (nuint)(scalesBytes + g * (Sq4GroupSize / 2));
                var qLo = Vector256.LoadUnsafe(ref qRef, b);
                var qHi = Vector256.LoadUnsafe(ref qRef, b + 16);

                float s0 = (float)BinaryPrimitives.ReadHalfLittleEndian(v0.Slice(g * 2, 2));
                if (s0 != 0f)
                {
                    var r0 = Vector128.LoadUnsafe(ref p0, off);
                    var g0 = Avx2.Add(
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r0, maskLow)), bias8), qLo),
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r0.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));
                    a0 += (double)Vector256.Sum(g0) * s0;
                }
                float s1 = (float)BinaryPrimitives.ReadHalfLittleEndian(v1.Slice(g * 2, 2));
                if (s1 != 0f)
                {
                    var r1 = Vector128.LoadUnsafe(ref p1, off);
                    var g1 = Avx2.Add(
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r1, maskLow)), bias8), qLo),
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r1.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));
                    a1 += (double)Vector256.Sum(g1) * s1;
                }
                float s2 = (float)BinaryPrimitives.ReadHalfLittleEndian(v2.Slice(g * 2, 2));
                if (s2 != 0f)
                {
                    var r2 = Vector128.LoadUnsafe(ref p2, off);
                    var g2 = Avx2.Add(
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r2, maskLow)), bias8), qLo),
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r2.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));
                    a2 += (double)Vector256.Sum(g2) * s2;
                }
                float s3 = (float)BinaryPrimitives.ReadHalfLittleEndian(v3.Slice(g * 2, 2));
                if (s3 != 0f)
                {
                    var r3 = Vector128.LoadUnsafe(ref p3, off);
                    var g3 = Avx2.Add(
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(r3, maskLow)), bias8), qLo),
                        Avx2.MultiplyAddAdjacent(Avx2.Subtract(Avx2.ConvertToVector256Int16(Sse2.And(Sse2.ShiftRightLogical(r3.AsUInt16(), 4).AsByte(), maskLow)), bias8), qHi));
                    a3 += (double)Vector256.Sum(g3) * s3;
                }
            }
            d0 = a0 * queryScale;
            d1 = a1 * queryScale;
            d2 = a2 * queryScale;
            d3 = a3 * queryScale;
            return;
        }
        d0 = DotSq4Group32PreQuantized(v0, qInt16, queryScale, dim);
        d1 = DotSq4Group32PreQuantized(v1, qInt16, queryScale, dim);
        d2 = DotSq4Group32PreQuantized(v2, qInt16, queryScale, dim);
        d3 = DotSq4Group32PreQuantized(v3, qInt16, queryScale, dim);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotInt8PreQuantized256_4x(
        ReadOnlySpan<sbyte> v0, float s0Scale,
        ReadOnlySpan<sbyte> v1, float s1Scale,
        ReadOnlySpan<sbyte> v2, float s2Scale,
        ReadOnlySpan<sbyte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        out double d0, out double d1, out double d2, out double d3) =>
        DotInt8PreQuantized4xN(v0, s0Scale, v1, s1Scale, v2, s2Scale, v3, s3Scale, qInt16, queryScale, MrlDimension, out d0, out d1, out d2, out d3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DotInt8PreQuantized4xN(
        ReadOnlySpan<sbyte> v0, float s0Scale,
        ReadOnlySpan<sbyte> v1, float s1Scale,
        ReadOnlySpan<sbyte> v2, float s2Scale,
        ReadOnlySpan<sbyte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        nuint dim,
        out double d0, out double d1, out double d2, out double d3)
    {
        if (queryScale == 0f)
        {
            d0 = d1 = d2 = d3 = 0.0;
            return;
        }
        if (Avx512BW.IsSupported && Vector512.IsHardwareAccelerated)
        {
            ref sbyte r0 = ref MemoryMarshal.GetReference(v0);
            ref sbyte r1 = ref MemoryMarshal.GetReference(v1);
            ref sbyte r2 = ref MemoryMarshal.GetReference(v2);
            ref sbyte r3 = ref MemoryMarshal.GetReference(v3);
            ref short rq = ref MemoryMarshal.GetReference(qInt16);
            var a0 = Vector512<int>.Zero;
            var a1 = Vector512<int>.Zero;
            var a2 = Vector512<int>.Zero;
            var a3 = Vector512<int>.Zero;
            for (nuint i = 0; i < dim; i += 32)
            {
                var q = Vector512.LoadUnsafe(ref rq, i);
                a0 = Avx512BW.Add(a0, Avx512BW.MultiplyAddAdjacent(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref r0, i)), q));
                a1 = Avx512BW.Add(a1, Avx512BW.MultiplyAddAdjacent(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref r1, i)), q));
                a2 = Avx512BW.Add(a2, Avx512BW.MultiplyAddAdjacent(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref r2, i)), q));
                a3 = Avx512BW.Add(a3, Avx512BW.MultiplyAddAdjacent(Avx512BW.ConvertToVector512Int16(Vector256.LoadUnsafe(ref r3, i)), q));
            }
            d0 = Vector512.Sum(a0) * ((double)s0Scale * queryScale);
            d1 = Vector512.Sum(a1) * ((double)s1Scale * queryScale);
            d2 = Vector512.Sum(a2) * ((double)s2Scale * queryScale);
            d3 = Vector512.Sum(a3) * ((double)s3Scale * queryScale);
            return;
        }
        if (AvxVnni.IsSupported && Vector256.IsHardwareAccelerated)
        {
            DotInt8PreQuantized4xAvxVnni(v0, s0Scale, v1, s1Scale, v2, s2Scale, v3, s3Scale, qInt16, queryScale, dim, out d0, out d1, out d2, out d3);
            return;
        }
        if (Avx2.IsSupported && Vector256.IsHardwareAccelerated)
        {
            ref sbyte r0 = ref MemoryMarshal.GetReference(v0);
            ref sbyte r1 = ref MemoryMarshal.GetReference(v1);
            ref sbyte r2 = ref MemoryMarshal.GetReference(v2);
            ref sbyte r3 = ref MemoryMarshal.GetReference(v3);
            ref short rq = ref MemoryMarshal.GetReference(qInt16);
            var a0 = Vector256<int>.Zero;
            var a1 = Vector256<int>.Zero;
            var a2 = Vector256<int>.Zero;
            var a3 = Vector256<int>.Zero;
            for (nuint i = 0; i < dim; i += 16)
            {
                var q = Vector256.LoadUnsafe(ref rq, i);
                a0 = Avx2.Add(a0, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r0, i)), q));
                a1 = Avx2.Add(a1, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r1, i)), q));
                a2 = Avx2.Add(a2, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r2, i)), q));
                a3 = Avx2.Add(a3, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r3, i)), q));
            }
            d0 = Vector256.Sum(a0) * ((double)s0Scale * queryScale);
            d1 = Vector256.Sum(a1) * ((double)s1Scale * queryScale);
            d2 = Vector256.Sum(a2) * ((double)s2Scale * queryScale);
            d3 = Vector256.Sum(a3) * ((double)s3Scale * queryScale);
            return;
        }
        d0 = DotInt8PreQuantizedN(v0, s0Scale, qInt16, queryScale, dim);
        d1 = DotInt8PreQuantizedN(v1, s1Scale, qInt16, queryScale, dim);
        d2 = DotInt8PreQuantizedN(v2, s2Scale, qInt16, queryScale, dim);
        d3 = DotInt8PreQuantizedN(v3, s3Scale, qInt16, queryScale, dim);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DotInt8PreQuantized4xAvxVnni(
        ReadOnlySpan<sbyte> v0, float s0Scale,
        ReadOnlySpan<sbyte> v1, float s1Scale,
        ReadOnlySpan<sbyte> v2, float s2Scale,
        ReadOnlySpan<sbyte> v3, float s3Scale,
        ReadOnlySpan<short> qInt16, float queryScale,
        nuint dim,
        out double d0, out double d1, out double d2, out double d3)
    {
        if (queryScale == 0f)
        {
            d0 = d1 = d2 = d3 = 0.0;
            return;
        }
        ref sbyte r0 = ref MemoryMarshal.GetReference(v0);
        ref sbyte r1 = ref MemoryMarshal.GetReference(v1);
        ref sbyte r2 = ref MemoryMarshal.GetReference(v2);
        ref sbyte r3 = ref MemoryMarshal.GetReference(v3);
        ref short rq = ref MemoryMarshal.GetReference(qInt16);
        var a0 = Vector256<int>.Zero;
        var a1 = Vector256<int>.Zero;
        var a2 = Vector256<int>.Zero;
        var a3 = Vector256<int>.Zero;
        for (nuint i = 0; i < dim; i += 16)
        {
            var q = Vector256.LoadUnsafe(ref rq, i);
            a0 = AvxVnni.MultiplyWideningAndAdd(a0, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r0, i)), q);
            a1 = AvxVnni.MultiplyWideningAndAdd(a1, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r1, i)), q);
            a2 = AvxVnni.MultiplyWideningAndAdd(a2, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r2, i)), q);
            a3 = AvxVnni.MultiplyWideningAndAdd(a3, Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref r3, i)), q);
        }
        d0 = Vector256.Sum(a0) * ((double)s0Scale * queryScale);
        d1 = Vector256.Sum(a1) * ((double)s1Scale * queryScale);
        d2 = Vector256.Sum(a2) * ((double)s2Scale * queryScale);
        d3 = Vector256.Sum(a3) * ((double)s3Scale * queryScale);
    }

    internal sealed class StreamingVecBinWriter : IDisposable
    {
        private const int SlabCapacity = 4096;
        private readonly string targetPath;
        private readonly string tempPath;
        private readonly int expectedCount;
        private readonly int storedDim;
        private readonly string fingerprint;
        private readonly string profileId;
        private readonly byte[] profBytes;
        private readonly byte[] fpBytes;
        private readonly long metaOffset;
        private readonly long metaBytes;
        private readonly long vectorsOffset;
        private readonly long binaryOffset;
        private readonly long binaryBytes;
        private readonly int ivfClusterCount;
        private readonly long ivfOffset;
        private readonly long totalFileSize;
        private readonly bool useV4;
        private readonly bool useSq4;
        private readonly bool useSq4Group32;
        private readonly int vecStride;
        private readonly string? binScratchPath;
        private FileStream? binScratchFs;
        private readonly List<string> channels = [];
        private readonly Dictionary<string, byte> channelIds = new(StringComparer.Ordinal);
        private readonly byte[] metaSlab;
        private readonly sbyte[] vecSlab;
        private readonly byte[] sq4VecSlab;
        private readonly ulong[] binSlab;
        private readonly float[]? sampleFloats;
        private readonly int sampleCount;
        private readonly long sampleStride;
        private FileStream? fs;
        private int slabCount;
        private int writtenCount;
        private long lastSegmentId = long.MinValue;
        private bool sortedBySegId = true;
        private int sampleIdx;
        private int nextSampleSlot = -1;
        private bool committed;
        private bool disposed;

        private StreamingVecBinWriter(
            string targetPath, string tempPath, FileStream fs, int expectedCount, int storedDim,
            string fingerprint, string profileId, byte[] profBytes, byte[] fpBytes,
            long metaOffset, long metaBytes, long vectorsOffset, long binaryOffset, long binaryBytes,
            int ivfClusterCount, long ivfOffset, long totalFileSize, bool useV4, bool useSq4, bool useSq4Group32, string? binScratchPath, FileStream? binScratchFs)
        {
            this.targetPath = targetPath;
            this.tempPath = tempPath;
            this.fs = fs;
            this.expectedCount = expectedCount;
            this.storedDim = storedDim;
            this.fingerprint = fingerprint;
            this.profileId = profileId;
            this.profBytes = profBytes;
            this.fpBytes = fpBytes;
            this.metaOffset = metaOffset;
            this.metaBytes = metaBytes;
            this.vectorsOffset = vectorsOffset;
            this.binaryOffset = binaryOffset;
            this.binaryBytes = binaryBytes;
            this.ivfClusterCount = ivfClusterCount;
            this.ivfOffset = ivfOffset;
            this.totalFileSize = totalFileSize;
            this.useV4 = useV4;
            this.useSq4 = useSq4;
            this.useSq4Group32 = useSq4Group32;
            bool anySq4 = useSq4 || useSq4Group32;
            vecStride = useSq4Group32 ? Sq4Group32ByteStride(storedDim) : (useSq4 ? (storedDim >> 1) : storedDim);
            this.binScratchPath = binScratchPath;
            this.binScratchFs = binScratchFs;
            metaSlab = new byte[SlabCapacity * PackedMetaStride];
            vecSlab = anySq4 ? [] : new sbyte[SlabCapacity * storedDim];
            sq4VecSlab = anySq4 ? new byte[SlabCapacity * vecStride] : [];
            binSlab = new ulong[SlabCapacity * BinaryWords];
            if (ivfClusterCount > 0)
            {
                sampleCount = Math.Min(expectedCount, 8192);
                long stride = Math.Max(1, expectedCount / sampleCount);
                static long Gcd(long a, long b) { while (b != 0) { long t = a % b; a = b; b = t; } return a; }
                while (Gcd(stride, expectedCount) != 1) stride++;
                sampleStride = stride;
                sampleFloats = new float[sampleCount * storedDim];
                nextSampleSlot = 0;
            }
        }

        internal static bool TryCreate(
            string targetPath, int expectedCount, int storedDim, string fingerprint, string profileId,
            out StreamingVecBinWriter? writer, bool forceV4 = false, int ivfThreshold = IvfVectorThreshold, bool useSq4 = false, bool useSq4Group32 = false)
        {
            writer = null;
            if (string.IsNullOrWhiteSpace(targetPath) || expectedCount <= 0
                || (storedDim != Dimension && storedDim != MrlDimension)
                || string.IsNullOrWhiteSpace(fingerprint) || string.IsNullOrWhiteSpace(profileId))
            {
                return false;
            }
            string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
            string? binScratch = null;
            FileStream? fs = null;
            FileStream? binScratchFs = null;
            try
            {
                bool anySq4 = useSq4 || useSq4Group32;
                int ivfClusterCount = ComputeIvfClusterCount(expectedCount, ivfThreshold);
                bool useV4Layout = anySq4 || ivfClusterCount > 0 || forceV4;
                bool omitUnclusteredBinary = useV4Layout && ivfClusterCount > 0;
                int vecStride = useSq4Group32 ? Sq4Group32ByteStride(storedDim) : (useSq4 ? (storedDim >> 1) : storedDim);
                byte[] profBytes = Encoding.UTF8.GetBytes(profileId);
                byte[] fpBytes = Encoding.UTF8.GetBytes(fingerprint);
                long trailerBytes = useV4Layout ? 32 : 20;
                long minHeaderBytes = 4L + 4 + 4 + 4 + 4 + 8 + 8 + 4 + profBytes.Length + 4 + fpBytes.Length + trailerBytes;
                // Reserve generous 4 KiB headroom for channel table (up to 255 interned channel strings) before metaOffset.
                long metaOffset = Math.Max(4096L, (minHeaderBytes + 4096L + 63L) & ~63L);
                checked
                {
                    long metaBytes = (long)expectedCount * PackedMetaStride;
                    long vectorsOffset = (metaOffset + metaBytes + 63L) & ~63L;
                    long vectorsEnd = vectorsOffset + (long)expectedCount * vecStride;
                    long binaryOffset = omitUnclusteredBinary ? 0L : ((vectorsEnd + 63L) & ~63L);
                    long binaryBytes = (long)expectedCount * BinaryByteCount;
                    long ivfOffset = ivfClusterCount > 0
                        ? (((omitUnclusteredBinary ? vectorsEnd : binaryOffset + binaryBytes) + 63L) & ~63L)
                        : 0L;
                    long totalFileSize;
                    if (ivfClusterCount > 0)
                    {
                        long ivfOffsetsOffset = (ivfOffset + (long)ivfClusterCount * storedDim * sizeof(float) + 63L) & ~63L;
                        long ivfSlotsOffset = (ivfOffsetsOffset + (long)(ivfClusterCount + 1) * sizeof(int) + 63L) & ~63L;
                        long ivfClusterBinOffset = (ivfSlotsOffset + (long)expectedCount * sizeof(int) + 63L) & ~63L;
                        totalFileSize = ivfClusterBinOffset + binaryBytes;
                    }
                    else
                    {
                        totalFileSize = binaryOffset + binaryBytes;
                    }

                    fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
                    fs.SetLength(totalFileSize);
                    if (omitUnclusteredBinary)
                    {
                        binScratch = tmp + ".binscratch";
                        binScratchFs = new FileStream(binScratch, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
                        binScratchFs.SetLength(binaryBytes);
                    }
                    writer = new StreamingVecBinWriter(
                        targetPath, tmp, fs, expectedCount, storedDim,
                        fingerprint, profileId, profBytes, fpBytes,
                        metaOffset, metaBytes, vectorsOffset, binaryOffset, binaryBytes,
                        ivfClusterCount, ivfOffset, totalFileSize, useV4Layout, useSq4, useSq4Group32, binScratch, binScratchFs);
                    fs = null;
                    binScratchFs = null;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or OverflowException)
            {
                binScratchFs?.Dispose();
                fs?.Dispose();
                if (binScratch is not null) { try { if (File.Exists(binScratch)) File.Delete(binScratch); } catch { } }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }

        internal byte InternChannel(string channel)
        {
            if (channelIds.TryGetValue(channel, out byte existing))
                return existing;
            if (channels.Count >= 255)
                return channelIds.TryGetValue("body", out byte fallback) ? fallback : (byte)0;
            byte id = (byte)channels.Count;
            channels.Add(channel);
            channelIds[channel] = id;
            return id;
        }

        internal void Add(long segmentId, long fileId, ulong unitHash, byte channelId, ReadOnlySpan<sbyte> full768, float origScale)
        {
            ObjectDisposedException.ThrowIf(disposed || fs is null, this);
            if (writtenCount >= expectedCount)
                throw new InvalidOperationException("StreamingVecBinWriter exceeded expected vector count.");
            if (writtenCount > 0 && segmentId <= lastSegmentId)
                sortedBySegId = false;
            lastSegmentId = segmentId;

            int s = slabCount;
            var binDst = binSlab.AsSpan(s * BinaryWords, BinaryWords);
            PackBinarySbytes(full768, binDst);

            float scaleToWrite;
            if (useSq4Group32)
            {
                var sq4Dst = sq4VecSlab.AsSpan(s * vecStride, vecStride);
                QuantizeSq4Group32(full768, origScale, storedDim, sq4Dst);
                scaleToWrite = 1.0f;
                if (sampleFloats is not null && sampleIdx < sampleCount && writtenCount == nextSampleSlot)
                {
                    DequantizeSq4Group32ToFloats(sq4Dst, storedDim, sampleFloats.AsSpan(sampleIdx * storedDim, storedDim));
                    sampleIdx++;
                    if (sampleIdx < sampleCount)
                        nextSampleSlot = (int)Math.Min(expectedCount - 1L, ((long)sampleIdx * sampleStride) % expectedCount);
                }
            }
            else if (useSq4)
            {
                var sq4Dst = sq4VecSlab.AsSpan(s * vecStride, vecStride);
                QuantizeSq4(full768, origScale, storedDim, sq4Dst, out scaleToWrite);
                if (sampleFloats is not null && sampleIdx < sampleCount && writtenCount == nextSampleSlot)
                {
                    DequantizeSq4ToFloats(sq4Dst, scaleToWrite, storedDim, sampleFloats.AsSpan(sampleIdx * storedDim, storedDim));
                    sampleIdx++;
                    if (sampleIdx < sampleCount)
                        nextSampleSlot = (int)Math.Min(expectedCount - 1L, ((long)sampleIdx * sampleStride) % expectedCount);
                }
            }
            else
            {
                var vecDst = vecSlab.AsSpan(s * storedDim, storedDim);
                if (storedDim == MrlDimension)
                {
                    QuantizeMrl256Prefix(full768, origScale, vecDst, out scaleToWrite);
                }
                else
                {
                    full768[..Dimension].CopyTo(vecDst);
                    scaleToWrite = origScale;
                }

                if (sampleFloats is not null && sampleIdx < sampleCount && writtenCount == nextSampleSlot)
                {
                    int off = sampleIdx * storedDim;
                    for (int d = 0; d < storedDim; d++)
                        sampleFloats[off + d] = vecDst[d] * scaleToWrite;
                    sampleIdx++;
                    if (sampleIdx < sampleCount)
                        nextSampleSlot = (int)Math.Min(expectedCount - 1L, ((long)sampleIdx * sampleStride) % expectedCount);
                }
            }

            var metaBuf = metaSlab.AsSpan(s * PackedMetaStride, PackedMetaStride);
            metaBuf.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(metaBuf, segmentId);
            BinaryPrimitives.WriteInt64LittleEndian(metaBuf[8..], fileId);
            BinaryPrimitives.WriteUInt64LittleEndian(metaBuf[16..], unitHash);
            BinaryPrimitives.WriteSingleLittleEndian(metaBuf[24..], scaleToWrite);
            metaBuf[28] = channelId;

            slabCount++;
            writtenCount++;
            if (slabCount == SlabCapacity)
                FlushPendingSlabs();
        }

        internal void FlushPendingSlabs()
        {
            if (slabCount == 0 || fs is null) return;
            int rows = slabCount;
            int baseRow = writtenCount - rows;
            var handle = fs.SafeFileHandle;
            RandomAccess.Write(handle, metaSlab.AsSpan(0, rows * PackedMetaStride), metaOffset + (long)baseRow * PackedMetaStride);
            if (useSq4 || useSq4Group32)
                RandomAccess.Write(handle, sq4VecSlab.AsSpan(0, rows * vecStride), vectorsOffset + (long)baseRow * vecStride);
            else
                RandomAccess.Write(handle, MemoryMarshal.AsBytes(vecSlab.AsSpan(0, rows * storedDim)), vectorsOffset + (long)baseRow * storedDim);
            var binBytesSpan = MemoryMarshal.AsBytes(binSlab.AsSpan(0, rows * BinaryWords));
            if (binScratchFs is not null)
                RandomAccess.Write(binScratchFs.SafeFileHandle, binBytesSpan, (long)baseRow * BinaryByteCount);
            else if (binaryOffset > 0)
                RandomAccess.Write(handle, binBytesSpan, binaryOffset + (long)baseRow * BinaryByteCount);
            slabCount = 0;
        }

        internal bool TryPatchAnchors(Action<Func<long, ulong, string, bool>> patchCallback)
        {
            if (disposed || fs is null) return false;
            FlushPendingSlabs();
            if (writtenCount != expectedCount || !sortedBySegId)
                return false;

            fs.Flush();
            using var mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            using var accessor = mmf.CreateViewAccessor(0, metaOffset + metaBytes, MemoryMappedFileAccess.ReadWrite);
            byte* viewPtr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref viewPtr);
            try
            {
                byte* metaPtr = viewPtr + metaOffset;
                int total = writtenCount;
                bool Patch(long segId, ulong unitHash, string channel)
                {
                    int lo = 0, hi = total - 1;
                    while (lo <= hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        byte* rowPtr = metaPtr + (long)mid * PackedMetaStride;
                        long curSegId = Unsafe.ReadUnaligned<long>(rowPtr);
                        if (curSegId == segId)
                        {
                            Unsafe.WriteUnaligned(rowPtr + 16, unitHash);
                            *(rowPtr + 28) = InternChannel(channel);
                            return true;
                        }
                        if (curSegId < segId) lo = mid + 1;
                        else hi = mid - 1;
                    }
                    return false;
                }
                patchCallback(Patch);
                accessor.Flush();
                return true;
            }
            finally
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        internal bool TryFinalizeAndCommit(CancellationToken ct)
        {
            if (!TryFinalizeToTemp(ct, out var stagedPath) || stagedPath is null)
                return false;
            try
            {
                File.Move(stagedPath, targetPath, overwrite: true);
                stagedPath = null;
                try { if (File.Exists(targetPath + ".delta")) File.Delete(targetPath + ".delta"); } catch { }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
            finally
            {
                if (stagedPath is not null)
                {
                    try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
                }
            }
        }

        internal bool TryFinalizeToTemp(CancellationToken ct, out string? stagedPath)
        {
            stagedPath = null;
            if (disposed || fs is null) return false;
            try
            {
                FlushPendingSlabs();
                if (writtenCount != expectedCount) return false;

                // Ensure sampleFloats are filled deterministically if strided modular sampling skipped any trailing indices.
                if (ivfClusterCount > 0 && sampleFloats is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    int k = ivfClusterCount;
                    int n = writtenCount;
                    int actualSamples = Math.Min(n, sampleCount);

                    fs.Flush();
                    float[] centroids;
                    int[] clusterOffsets;
                    int[] clusterSlots;
                    long ivfOffsetsOffset = (ivfOffset + (long)k * storedDim * sizeof(float) + 63L) & ~63L;
                    long ivfSlotsOffset = (ivfOffsetsOffset + (long)(k + 1) * sizeof(int) + 63L) & ~63L;
                    long ivfClusterBinOffset = (ivfSlotsOffset + (long)n * sizeof(int) + 63L) & ~63L;

                    binScratchFs?.Flush();
                    using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
                    using (var accessor = mmf.CreateViewAccessor(0, totalFileSize, MemoryMappedFileAccess.Read))
                    using (var scratchMmf = binScratchFs is not null ? MemoryMappedFile.CreateFromFile(binScratchFs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true) : null)
                    using (var scratchAccessor = scratchMmf?.CreateViewAccessor(0, binaryBytes, MemoryMappedFileAccess.Read))
                    {
                        byte* basePtr = null;
                        byte* scratchPtr = null;
                        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                        scratchAccessor?.SafeMemoryMappedViewHandle.AcquirePointer(ref scratchPtr);
                        byte* binBasePtr = scratchPtr != null ? scratchPtr : (basePtr + binaryOffset);
                        try
                        {
                            // Populate strided sampleFloats directly from mmapped vectors+meta so sample distribution matches BuildCoarseIvf exactly.
                            for (int s = 0; s < actualSamples; s++)
                            {
                                int idx = (int)(((long)s * sampleStride) % n);
                                float scale = Unsafe.ReadUnaligned<float>(basePtr + metaOffset + (long)idx * PackedMetaStride + 24);
                                int off = s * storedDim;
                                if (useSq4Group32)
                                {
                                    var sqSpan = new ReadOnlySpan<byte>(basePtr + vectorsOffset + (long)idx * vecStride, vecStride);
                                    DequantizeSq4Group32ToFloats(sqSpan, storedDim, sampleFloats.AsSpan(off, storedDim));
                                }
                                else if (useSq4)
                                {
                                    var sqSpan = new ReadOnlySpan<byte>(basePtr + vectorsOffset + (long)idx * vecStride, vecStride);
                                    DequantizeSq4ToFloats(sqSpan, scale, storedDim, sampleFloats.AsSpan(off, storedDim));
                                }
                                else
                                {
                                    var vSpan = new ReadOnlySpan<sbyte>(basePtr + vectorsOffset + (long)idx * storedDim, storedDim);
                                    for (int d = 0; d < storedDim; d++)
                                        sampleFloats[off + d] = vSpan[d] * scale;
                                }
                            }

                            // Use full farthest-point K-means++ seeding when k <= 512; for large k use fast strided spread seeding
                            // and 8 parallel mini-batch iterations to avoid O(k * actualSamples) build blowup.
                            centroids = new float[k * storedDim];
                            if (k <= 512)
                            {
                                var minDist = new float[actualSamples];
                                Array.Fill(minDist, float.MaxValue);
                                Array.Copy(sampleFloats, 0, centroids, 0, storedDim);
                                NormalizeSlice(centroids.AsSpan(0, storedDim));
                                for (int c = 1; c < k; c++)
                                {
                                    int prevOff = (c - 1) * storedDim;
                                    int bestSample = 0;
                                    float farthest = -1f;
                                    for (int s = 0; s < actualSamples; s++)
                                    {
                                        float dot = (float)DotFloatSpan(
                                            sampleFloats.AsSpan(s * storedDim, storedDim),
                                            centroids.AsSpan(prevOff, storedDim));
                                        float dist = 1f - dot;
                                        if (dist < minDist[s]) minDist[s] = dist;
                                        if (minDist[s] > farthest) { farthest = minDist[s]; bestSample = s; }
                                    }
                                    Array.Copy(sampleFloats, bestSample * storedDim, centroids, c * storedDim, storedDim);
                                    NormalizeSlice(centroids.AsSpan(c * storedDim, storedDim));
                                }
                            }
                            else
                            {
                                int cStep = Math.Max(1, actualSamples / k);
                                for (int c = 0; c < k; c++)
                                {
                                    int src = Math.Min(actualSamples - 1, c * cStep);
                                    Array.Copy(sampleFloats, src * storedDim, centroids, c * storedDim, storedDim);
                                    NormalizeSlice(centroids.AsSpan(c * storedDim, storedDim));
                                }
                            }

                            var sampleAssign = new int[actualSamples];
                            var nextCentroids = new float[k * storedDim];
                            var clusterCounts = new int[k];
                            int kmIters = k <= 512 ? 16 : 8;
                            for (int iter = 0; iter < kmIters; iter++)
                            {
                                ct.ThrowIfCancellationRequested();
                                Array.Clear(nextCentroids);
                                Array.Clear(clusterCounts);
                                var cSnapshot = centroids;
                                Parallel.For(0, actualSamples, s =>
                                {
                                    var sv = sampleFloats.AsSpan(s * storedDim, storedDim);
                                    int bestC = 0;
                                    double bestDot = double.NegativeInfinity;
                                    for (int c = 0; c < k; c++)
                                    {
                                        double dot = DotFloatSpan(sv, cSnapshot.AsSpan(c * storedDim, storedDim));
                                        if (dot > bestDot) { bestDot = dot; bestC = c; }
                                    }
                                    sampleAssign[s] = bestC;
                                });
                                for (int s = 0; s < actualSamples; s++)
                                {
                                    int c = sampleAssign[s];
                                    clusterCounts[c]++;
                                    int cOff = c * storedDim;
                                    int sOff = s * storedDim;
                                    for (int d = 0; d < storedDim; d++)
                                        nextCentroids[cOff + d] += sampleFloats[sOff + d];
                                }
                                for (int c = 0; c < k; c++)
                                {
                                    var dst = nextCentroids.AsSpan(c * storedDim, storedDim);
                                    if (clusterCounts[c] > 0)
                                        NormalizeSlice(dst);
                                    else
                                        centroids.AsSpan(c * storedDim, storedDim).CopyTo(dst);
                                }
                                Array.Copy(nextCentroids, centroids, centroids.Length);
                            }

                            int cBinWords = storedDim == MrlDimension ? MrlBinaryWords : BinaryWords;
                            var cInt16 = new short[k * storedDim];
                            var cScales = new float[k];
                            var cBin = new ulong[k * cBinWords];
                            for (int c = 0; c < k; c++)
                            {
                                var cSpan = centroids.AsSpan(c * storedDim, storedDim);
                                QuantizeVectorExact(cSpan, cInt16.AsSpan(c * storedDim, storedDim), out cScales[c]);
                                PackBinaryWords(cSpan, cBin.AsSpan(c * cBinWords, cBinWords), cBinWords);
                            }

                            var assignments = new ushort[n];
                            int topCheck = Math.Min(k, storedDim == MrlDimension ? 24 : 16);
                            int workers = Math.Clamp(Environment.ProcessorCount, 1, 20);
                            int perWorker = (n + workers - 1) / workers;
                            Parallel.For(0, workers, w =>
                            {
                                int start = w * perWorker;
                                int end = Math.Min(n, start + perWorker);
                                if (start >= end) return;
                                Span<(int Dist, int Cluster)> topBuf = stackalloc (int, int)[topCheck];
                                fixed (ulong* pCBin = cBin)
                                {
                                    for (int i = start; i < end; i++)
                                    {
                                        float vScale = Unsafe.ReadUnaligned<float>(basePtr + metaOffset + (long)i * PackedMetaStride + 24);
                                        ulong* vb = (ulong*)(binBasePtr + (long)i * BinaryByteCount);
                                        if (useSq4Group32)
                                        {
                                            var sqSpan = new ReadOnlySpan<byte>(basePtr + vectorsOffset + (long)i * vecStride, vecStride);
                                            assignments[i] = (ushort)FindNearestClusterSq4Group32(sqSpan, vb, storedDim, k, cInt16, cScales, pCBin, cBinWords, topBuf);
                                        }
                                        else if (useSq4)
                                        {
                                            var sqSpan = new ReadOnlySpan<byte>(basePtr + vectorsOffset + (long)i * vecStride, vecStride);
                                            assignments[i] = (ushort)FindNearestClusterSq4(sqSpan, vScale, vb, storedDim, k, cInt16, cScales, pCBin, cBinWords, topBuf);
                                        }
                                        else
                                        {
                                            var vSpan = new ReadOnlySpan<sbyte>(basePtr + vectorsOffset + (long)i * storedDim, storedDim);
                                            assignments[i] = (ushort)FindNearestCluster(vSpan, vScale, vb, storedDim, k, cInt16, cScales, pCBin, cBinWords, topBuf);
                                        }
                                    }
                                }
                            });

                            clusterOffsets = new int[k + 1];
                            for (int i = 0; i < n; i++) clusterOffsets[assignments[i] + 1]++;
                            for (int c = 0; c < k; c++) clusterOffsets[c + 1] += clusterOffsets[c];

                            clusterSlots = new int[n];
                            var cursors = new int[k];
                            Array.Copy(clusterOffsets, cursors, k);
                            for (int i = 0; i < n; i++)
                            {
                                int cl = assignments[i];
                                clusterSlots[cursors[cl]++] = i;
                            }

                            var handle = fs.SafeFileHandle;
                            var packedBinBuf = new byte[Math.Min(n, 4096) * BinaryByteCount];
                            int bufCursor = 0;
                            long binWritePos = ivfClusterBinOffset;
                            for (int i = 0; i < clusterSlots.Length; i++)
                            {
                                int slot = clusterSlots[i];
                                new ReadOnlySpan<byte>(binBasePtr + (long)slot * BinaryByteCount, BinaryByteCount)
                                    .CopyTo(packedBinBuf.AsSpan(bufCursor * BinaryByteCount, BinaryByteCount));
                                bufCursor++;
                                if (bufCursor == 4096 || i == clusterSlots.Length - 1)
                                {
                                    int byteLen = bufCursor * BinaryByteCount;
                                    RandomAccess.Write(handle, packedBinBuf.AsSpan(0, byteLen), binWritePos);
                                    binWritePos += byteLen;
                                    bufCursor = 0;
                                }
                            }
                        }
                        finally
                        {
                            if (scratchPtr != null && scratchAccessor is not null)
                                scratchAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
                            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                        }
                    }

                    if (binScratchFs is not null)
                    {
                        binScratchFs.Dispose();
                        binScratchFs = null;
                        if (binScratchPath is not null)
                        {
                            try { if (File.Exists(binScratchPath)) File.Delete(binScratchPath); } catch { }
                        }
                    }

                    var hdl = fs.SafeFileHandle;
                    RandomAccess.Write(hdl, MemoryMarshal.AsBytes(centroids.AsSpan()), ivfOffset);
                    RandomAccess.Write(hdl, MemoryMarshal.AsBytes(clusterOffsets.AsSpan()), ivfOffsetsOffset);
                    RandomAccess.Write(hdl, MemoryMarshal.AsBytes(clusterSlots.AsSpan()), ivfSlotsOffset);
                }

                long fileIndexOffset = 0;
                int fileIndexCount = 0;
                long finalTotalFileSize = totalFileSize;
                if (useV4)
                {
                    fs.Flush();
                    var fidToDense = new Dictionary<long, int>(Math.Max(16, writtenCount / 16));
                    var uniqueFids = new List<long>(Math.Max(16, writtenCount / 16));
                    var counts = new List<int>(Math.Max(16, writtenCount / 16));
                    var slotDense = new int[writtenCount];
                    using (var metaMmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
                    using (var metaAccessor = metaMmf.CreateViewAccessor(0, metaOffset + metaBytes, MemoryMappedFileAccess.Read))
                    {
                        byte* metaViewPtr = null;
                        metaAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref metaViewPtr);
                        try
                        {
                            byte* metaPtr = metaViewPtr + metaOffset;
                            for (int i = 0; i < writtenCount; i++)
                            {
                                long fid = Unsafe.ReadUnaligned<long>(metaPtr + (long)i * PackedMetaStride + 8);
                                RecordFileForCsr(fid, i, slotDense, fidToDense, uniqueFids, counts);
                            }
                        }
                        finally
                        {
                            metaAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
                        }
                    }
                    FinalizeFileSlotCsr(slotDense, uniqueFids, counts, out var csrFileIds, out var csrOffsets, out var csrSlots);
                    fileIndexCount = csrFileIds.Length;
                    if (fileIndexCount > 0)
                    {
                        checked
                        {
                            fileIndexOffset = (totalFileSize + 63L) & ~63L;
                            long fiOffsetsOffset = (fileIndexOffset + (long)fileIndexCount * sizeof(long) + 63L) & ~63L;
                            long fiSlotsOffset = (fiOffsetsOffset + (long)(fileIndexCount + 1) * sizeof(int) + 63L) & ~63L;
                            finalTotalFileSize = fiSlotsOffset + (long)csrSlots.Length * sizeof(int);
                            fs.SetLength(finalTotalFileSize);
                            var hdl = fs.SafeFileHandle;
                            RandomAccess.Write(hdl, MemoryMarshal.AsBytes(csrFileIds.AsSpan()), fileIndexOffset);
                            RandomAccess.Write(hdl, MemoryMarshal.AsBytes(csrOffsets.AsSpan()), fiOffsetsOffset);
                            RandomAccess.Write(hdl, MemoryMarshal.AsBytes(csrSlots.AsSpan()), fiSlotsOffset);
                        }
                    }
                }

                byte[][] chBytes = channels.Select(Encoding.UTF8.GetBytes).ToArray();
                int version = useSq4Group32 ? VecBinVersionV6 : (useSq4 ? VecBinVersionV5 : (useV4 ? VecBinVersionV4 : (storedDim == MrlDimension ? VecBinVersionMrl : VecBinVersion)));
                using var headerMs = new MemoryStream((int)metaOffset);
                using (var bw = new BinaryWriter(headerMs, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(VecBinMagic);
                    bw.Write(version);
                    bw.Write(storedDim);
                    bw.Write(writtenCount);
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
                    bw.Write(binaryOffset);
                    bw.Write(ivfOffset);
                    bw.Write(ivfClusterCount);
                    if (useV4)
                    {
                        bw.Write(fileIndexOffset);
                        bw.Write(fileIndexCount);
                    }
                }
                if (headerMs.Length > metaOffset) return false;
                var headerBuf = new byte[metaOffset];
                Buffer.BlockCopy(headerMs.GetBuffer(), 0, headerBuf, 0, (int)headerMs.Length);
                RandomAccess.Write(fs.SafeFileHandle, headerBuf, 0);

                fs.Flush();
                fs.Dispose();
                fs = null;

                if (new FileInfo(tempPath).Length != finalTotalFileSize)
                {
                    try { File.Delete(tempPath); } catch { }
                    return false;
                }
                committed = true;
                stagedPath = tempPath;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            binScratchFs?.Dispose();
            binScratchFs = null;
            if (binScratchPath is not null)
            {
                try { if (File.Exists(binScratchPath)) File.Delete(binScratchPath); } catch { }
            }
            fs?.Dispose();
            fs = null;
            if (!committed)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }
}

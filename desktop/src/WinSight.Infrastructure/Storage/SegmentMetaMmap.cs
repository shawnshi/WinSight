using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace WinSight.Infrastructure.Storage;

/// <summary>
/// Compact zero-copy memory-mapped sidecar (<c>.metabin</c>, magic <c>WSMB</c> v2) storing sorted
/// fixed-width segment metadata tuples so lexical candidate scoring avoids <c>json_each($segIds)</c>
/// round-trips into SQLite. Text excerpts are still hydrated from SQLite only for final displayed hits.
/// Uses reference-counted leases (<see cref="MmapLease"/>) so concurrent readers never hit UAF on disposal.
/// </summary>
internal sealed unsafe class SegmentMetaMmap : IDisposable
{
    private const uint Magic = 0x424D5357; // "WSMB"
    internal const int CurrentVersion = 2;
    private const int LegacyV1HeaderBytes = 32;
    private const int HeaderBytes = 48;
    private const int EntryBytes = 25;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct MetaEntry
    {
        public readonly long SegId;
        public readonly long FileId;
        public readonly float Loc;
        public readonly float LocEnd;
        public readonly byte KindCode;

        public MetaEntry(long segId, long fileId, byte kindCode, float loc, float locEnd)
        {
            SegId = segId;
            FileId = fileId;
            KindCode = kindCode;
            Loc = loc;
            LocEnd = locEnd;
        }
    }

    internal readonly struct MmapLease : IDisposable
    {
        private readonly SegmentMetaMmap? owner;
        internal MmapLease(SegmentMetaMmap? owner) => this.owner = owner;
        public void Dispose() => owner?.Release();
    }

    private static readonly string[] KnownKinds =
        ["", "name", "chunk", "page", "cells", "lines", "ocr", "frame", "audio", "notes", "slide"];

    private readonly object sync = new();
    private readonly MemoryMappedFile mmf;
    private readonly MemoryMappedViewAccessor accessor;
    private readonly byte* basePtr;
    private readonly int dataOffset;
    private readonly int count;
    private int refCount = 1;
    private bool pointerAcquired;
    private bool released;

    internal int FormatVersion { get; }
    internal long MaxSegId { get; }
    internal long LexEpoch { get; }
    internal ulong GenerationHash { get; }
    internal int Count => count;

    private SegmentMetaMmap(
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor accessor,
        byte* basePtr,
        int formatVersion,
        int dataOffset,
        int count,
        long maxSegId,
        long lexEpoch,
        ulong generationHash)
    {
        this.mmf = mmf;
        this.accessor = accessor;
        this.basePtr = basePtr;
        FormatVersion = formatVersion;
        this.dataOffset = dataOffset;
        this.pointerAcquired = true;
        this.count = count;
        MaxSegId = maxSegId;
        LexEpoch = lexEpoch;
        GenerationHash = generationHash;
    }

    internal static ulong HashGenerationId(string? generationId)
    {
        if (string.IsNullOrEmpty(generationId)) return 0;
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < generationId.Length; i++)
        {
            hash ^= generationId[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    internal static byte EncodeKind(string kind)
    {
        for (byte i = 1; i < KnownKinds.Length; i++)
            if (string.Equals(KnownKinds[i], kind, StringComparison.Ordinal))
                return i;
        return 0;
    }

    internal static string DecodeKind(byte code) =>
        code < KnownKinds.Length ? KnownKinds[code] : "chunk";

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

    internal bool TryLookup(long segId, out long fileId, out string kind, out double? loc, out double? locEnd)
    {
        if (Volatile.Read(ref released) || count == 0)
        {
            fileId = 0; kind = string.Empty; loc = null; locEnd = null;
            return false;
        }

        byte* entriesPtr = basePtr + dataOffset;
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            byte* p = entriesPtr + (long)mid * EntryBytes;
            long midSeg = Unsafe.ReadUnaligned<long>(p);
            if (midSeg == segId)
            {
                fileId = Unsafe.ReadUnaligned<long>(p + 8);
                float fLoc = Unsafe.ReadUnaligned<float>(p + 16);
                float fLocEnd = Unsafe.ReadUnaligned<float>(p + 20);
                byte k = p[24];
                kind = DecodeKind(k);
                loc = float.IsNaN(fLoc) ? null : fLoc;
                locEnd = float.IsNaN(fLocEnd) ? null : fLocEnd;
                return k != 0;
            }
            if (midSeg < segId) lo = mid + 1;
            else hi = mid - 1;
        }
        fileId = 0; kind = string.Empty; loc = null; locEnd = null;
        return false;
    }

    internal static bool BuildFromDatabase(
        SqliteConnection db,
        SqliteTransaction? tx,
        string stageTargetPath,
        long lexEpoch,
        ulong generationHash,
        CancellationToken ct,
        Action<string, Exception?>? onWarning = null)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(stageTargetPath))!;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, $".{Path.GetFileName(stageTargetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            int count = 0;
            long maxSegId = 0;
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                Span<byte> hdr = stackalloc byte[HeaderBytes];
                fs.Write(hdr);

                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id, file, kind, loc, loc_end FROM segments ORDER BY id";
                using var r = cmd.ExecuteReader();
                Span<byte> rec = stackalloc byte[EntryBytes];
                while (r.Read())
                {
                    if ((count & 1023) == 0) ct.ThrowIfCancellationRequested();
                    long segId = r.GetInt64(0);
                    long fileId = r.GetInt64(1);
                    byte kindCode = EncodeKind(r.IsDBNull(2) ? "" : r.GetString(2));
                    float loc = r.IsDBNull(3) ? float.NaN : (float)r.GetDouble(3);
                    float locEnd = r.IsDBNull(4) ? float.NaN : (float)r.GetDouble(4);
                    Unsafe.WriteUnaligned(ref rec[0], segId);
                    Unsafe.WriteUnaligned(ref rec[8], fileId);
                    Unsafe.WriteUnaligned(ref rec[16], loc);
                    Unsafe.WriteUnaligned(ref rec[20], locEnd);
                    rec[24] = kindCode;
                    fs.Write(rec);
                    maxSegId = segId;
                    count++;
                }

                fs.Position = 0;
                hdr.Clear();
                Unsafe.WriteUnaligned(ref hdr[0], Magic);
                Unsafe.WriteUnaligned(ref hdr[4], CurrentVersion);
                Unsafe.WriteUnaligned(ref hdr[8], count);
                Unsafe.WriteUnaligned(ref hdr[16], maxSegId);
                Unsafe.WriteUnaligned(ref hdr[24], lexEpoch);
                Unsafe.WriteUnaligned(ref hdr[32], generationHash);
                fs.Write(hdr);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, stageTargetPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            onWarning?.Invoke($"SegmentMetaMmap build failed for '{stageTargetPath}': {ex.Message}", ex);
            return false;
        }
    }

    internal static bool TryOpen(string path, out SegmentMetaMmap? index)
    {
        index = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        FileStream? fs = null;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        byte* ptr = null;
        bool acquired = false;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long len = fs.Length;
            if (len < LegacyV1HeaderBytes) return false;
            var ownedFs = fs;
            fs = null;
            mmf = MemoryMappedFile.CreateFromFile(ownedFs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            acquired = true;
            uint magic = Unsafe.ReadUnaligned<uint>(ptr);
            int ver = Unsafe.ReadUnaligned<int>(ptr + 4);
            int count = Unsafe.ReadUnaligned<int>(ptr + 8);
            int headerLen;
            long maxSegId;
            long lexEpoch;
            ulong generationHash;
            if (magic == Magic && ver == CurrentVersion && len >= HeaderBytes)
            {
                headerLen = HeaderBytes;
                maxSegId = Unsafe.ReadUnaligned<long>(ptr + 16);
                lexEpoch = Unsafe.ReadUnaligned<long>(ptr + 24);
                generationHash = Unsafe.ReadUnaligned<ulong>(ptr + 32);
            }
            else if (magic == Magic && ver == 1 && len >= LegacyV1HeaderBytes)
            {
                headerLen = LegacyV1HeaderBytes;
                maxSegId = Unsafe.ReadUnaligned<long>(ptr + 16);
                lexEpoch = 0;
                generationHash = 0;
            }
            else
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                acquired = false;
                accessor.Dispose();
                mmf.Dispose();
                return false;
            }
            if (count < 0 || headerLen + (long)count * EntryBytes > len)
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                acquired = false;
                accessor.Dispose();
                mmf.Dispose();
                return false;
            }
            index = new SegmentMetaMmap(mmf, accessor, ptr, ver, headerLen, count, maxSegId, lexEpoch, generationHash);
            return true;
        }
        catch
        {
            if (acquired && accessor is not null)
                try { accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            accessor?.Dispose();
            mmf?.Dispose();
            fs?.Dispose();
            return false;
        }
    }

    public void Dispose() => Release();
}

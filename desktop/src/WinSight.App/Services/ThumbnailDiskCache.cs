using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace WinSight.App.Services;

/// <summary>
/// High-throughput local thumbnail cache backed by an in-memory index and a single append-only
/// slab file (<c>thumbs.slab</c> + <c>thumbs.idx</c>), eliminating 2,000 flat per-file NTFS
/// <c>CreateFile</c> opens and foreground <c>GetFiles()</c> pruning stalls.
/// Transparently reads legacy <c>&lt;hex&gt;.bin</c> entries when present.
/// </summary>
internal sealed class ThumbnailDiskCache : IDisposable
{
    internal const int DefaultMaxBytes = 256 * 1024;
    internal const int DefaultMaxEntries = 2000;
    internal const int DefaultPruneTarget = 1600;
    internal const int DefaultPruneInterval = 200;

    internal static readonly string DefaultDirectory =
        WinSight.Core.WinSightPaths.ThumbnailCacheDirectory;

    internal static readonly ThumbnailDiskCache Default = new(DefaultDirectory);

    private const uint SlabMagic = 0x324C5354; // "TSL2" (v2: 8-byte key hash prefix per entry)
    private const int KeyTagBytes = 8;
    private readonly record struct SlabSlot(long Offset, int Length, long LastWriteTicks);

    private readonly string directory;
    private readonly string slabPath;
    private readonly string indexPath;
    private readonly int maxBytes;
    private readonly int maxEntries;
    private readonly int pruneTargetEntries;
    private readonly int pruneInterval;
    private readonly object sync = new();
    private readonly Dictionary<string, SlabSlot> index = new(StringComparer.Ordinal);
    private readonly Channel<bool> pruneChannel = Channel.CreateBounded<bool>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private int pruneWorkerStarted;
    private bool indexLoaded;
    private int writeCount;
    private int pruning;
    private SafeFileHandle? readSlabHandle;
    private bool disposed;

    internal ThumbnailDiskCache(
        string directory,
        int maxBytes = DefaultMaxBytes,
        int maxEntries = DefaultMaxEntries,
        int pruneTargetEntries = DefaultPruneTarget,
        int pruneInterval = DefaultPruneInterval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        this.directory = directory;
        slabPath = Path.Combine(directory, "thumbs.slab");
        indexPath = Path.Combine(directory, "thumbs.idx");
        this.maxBytes = maxBytes;
        this.maxEntries = maxEntries;
        this.pruneTargetEntries = Math.Min(pruneTargetEntries, maxEntries);
        this.pruneInterval = Math.Max(1, pruneInterval);
    }

    internal int MaxBytes => maxBytes;

    internal static string ComputeFileName(string cacheKey)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey), hash);
        return Convert.ToHexStringLower(hash[..16]) + ".bin";
    }

    private static string ComputeKeyHash(string cacheKey)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey), hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    private static byte[] ComputeKeyTag(string hashKey) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(hashKey))[..KeyTagBytes];

    private void EnsureIndexLoadedLocked()
    {
        if (indexLoaded) return;
        indexLoaded = true;
        try
        {
            if (!File.Exists(indexPath) || !File.Exists(slabPath)) return;
            long slabLen = new FileInfo(slabPath).Length;
            if (slabLen < 4) return;
            using (var hdrFs = new FileStream(slabPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Span<byte> magic = stackalloc byte[4];
                if (hdrFs.Read(magic) != 4 || BitConverter.ToUInt32(magic) != SlabMagic)
                    return;
            }
            using var sr = new StreamReader(indexPath, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                var parts = line.Split('\t');
                if (parts.Length != 4) continue;
                if (long.TryParse(parts[1], out long off)
                    && int.TryParse(parts[2], out int len)
                    && long.TryParse(parts[3], out long ticks)
                    && off >= 4 && len > 0 && len <= maxBytes && off + KeyTagBytes + len <= slabLen)
                {
                    index[parts[0]] = new SlabSlot(off, len, ticks);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            index.Clear();
        }
    }

    internal bool TryGet(string cacheKey, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(cacheKey)) return false;
        string hashKey = ComputeKeyHash(cacheKey);
        try
        {
            SlabSlot slot;
            bool found;
            lock (sync)
            {
                EnsureIndexLoadedLocked();
                found = index.TryGetValue(hashKey, out slot);
                if (found)
                    index[hashKey] = slot with { LastWriteTicks = DateTime.UtcNow.Ticks };
            }
            if (found && slot.Length > 0 && slot.Length <= maxBytes)
            {
                byte[]? buf = TryReadSlabPayload(hashKey, slot);
                if (buf is not null)
                {
                    bytes = buf;
                    return true;
                }
            }

            // Transparent read fallback for legacy flat <hash>.bin entries.
            string legacyPath = Path.Combine(directory, hashKey + ".bin");
            if (!File.Exists(legacyPath)) return false;
            using (var lfs = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan))
            {
                long len = lfs.Length;
                if (len <= 0 || len > maxBytes) return false;
                var buf = new byte[(int)len];
                int total = 0;
                while (total < buf.Length)
                {
                    int n = lfs.Read(buf, total, buf.Length - total);
                    if (n == 0) break;
                    total += n;
                }
                if (total != buf.Length) return false;
                bytes = buf;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            bytes = [];
            return false;
        }
    }

    internal void TryPut(string cacheKey, byte[]? bytes)
    {
        if (string.IsNullOrEmpty(cacheKey) || bytes is null || bytes.Length == 0 || bytes.Length > maxBytes) return;
        string hashKey = ComputeKeyHash(cacheKey);
        try
        {
            lock (sync)
            {
                EnsureIndexLoadedLocked();
                Directory.CreateDirectory(directory);
                using (var fs = new FileStream(slabPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 32768))
                {
                    bool resetSlab = fs.Length < 4;
                    if (!resetSlab)
                    {
                        fs.Position = 0;
                        Span<byte> existingMagic = stackalloc byte[4];
                        if (fs.Read(existingMagic) != 4 || BitConverter.ToUInt32(existingMagic) != SlabMagic)
                            resetSlab = true;
                    }
                    if (resetSlab)
                    {
                        CloseReadSlabHandleLocked();
                        fs.SetLength(0);
                        Span<byte> magic = stackalloc byte[4];
                        BitConverter.TryWriteBytes(magic, SlabMagic);
                        fs.Write(magic);
                        index.Clear();
                        try { if (File.Exists(indexPath)) File.Delete(indexPath); } catch { }
                    }
                    long offset = fs.Length;
                    fs.Position = offset;
                    fs.Write(ComputeKeyTag(hashKey));
                    fs.Write(bytes, 0, bytes.Length);
                    long now = DateTime.UtcNow.Ticks;
                    index[hashKey] = new SlabSlot(offset, bytes.Length, now);
                    AppendIndexLineLocked(hashKey, offset, bytes.Length, now);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return;
        }

        if (Interlocked.Increment(ref writeCount) % pruneInterval == 0)
        {
            EnsurePruneWorkerStarted();
            pruneChannel.Writer.TryWrite(true);
        }
    }

    private void EnsurePruneWorkerStarted()
    {
        if (Interlocked.CompareExchange(ref pruneWorkerStarted, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            await foreach (var _ in pruneChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { PruneIfNeeded(); } catch { }
            }
        });
    }

    private void AppendIndexLineLocked(string hashKey, long offset, int length, long ticks)
    {
        try
        {
            using var sw = new StreamWriter(indexPath, append: true, Encoding.UTF8);
            sw.Write(hashKey);
            sw.Write('\t');
            sw.Write(offset);
            sw.Write('\t');
            sw.Write(length);
            sw.Write('\t');
            sw.WriteLine(ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void PruneIfNeeded()
    {
        if (Interlocked.CompareExchange(ref pruning, 1, 0) != 0) return;
        try
        {
            lock (sync)
            {
                EnsureIndexLoadedLocked();
                if (index.Count > maxEntries && File.Exists(slabPath))
                {
                    var keep = index
                        .OrderByDescending(kv => kv.Value.LastWriteTicks)
                        .Take(pruneTargetEntries)
                        .ToList();

                    string tmpSlab = slabPath + $".{Guid.NewGuid():N}.tmp";
                    string tmpIdx = indexPath + $".{Guid.NewGuid():N}.tmp";
                    var newIndex = new Dictionary<string, SlabSlot>(keep.Count, StringComparer.Ordinal);
                    try
                    {
                        using (var src = new FileStream(slabPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
                        using (var dst = new FileStream(tmpSlab, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                        using (var idxWriter = new StreamWriter(tmpIdx, false, Encoding.UTF8))
                        {
                            Span<byte> magic = stackalloc byte[4];
                            BitConverter.TryWriteBytes(magic, SlabMagic);
                            dst.Write(magic);
                            var copyBuf = new byte[Math.Min(maxBytes, 65536)];
                            foreach (var (k, slot) in keep)
                            {
                                int entryTotal = KeyTagBytes + slot.Length;
                                if (slot.Offset + entryTotal > src.Length) continue;
                                src.Position = slot.Offset;
                                long newOff = dst.Position;
                                int remaining = entryTotal;
                                while (remaining > 0)
                                {
                                    int n = src.Read(copyBuf, 0, Math.Min(remaining, copyBuf.Length));
                                    if (n <= 0) break;
                                    dst.Write(copyBuf, 0, n);
                                    remaining -= n;
                                }
                                if (remaining == 0)
                                {
                                    newIndex[k] = new SlabSlot(newOff, slot.Length, slot.LastWriteTicks);
                                    idxWriter.WriteLine($"{k}\t{newOff}\t{slot.Length}\t{slot.LastWriteTicks}");
                                }
                            }
                        }
                        CloseReadSlabHandleLocked();
                        File.Move(tmpSlab, slabPath, overwrite: true);
                        File.Move(tmpIdx, indexPath, overwrite: true);
                        index.Clear();
                        foreach (var kv in newIndex) index[kv.Key] = kv.Value;
                    }
                    catch
                    {
                        try { if (File.Exists(tmpSlab)) File.Delete(tmpSlab); } catch { }
                        try { if (File.Exists(tmpIdx)) File.Delete(tmpIdx); } catch { }
                    }
                }
            }

            // Clean up any legacy flat .bin / stale .tmp entries in the background.
            var dirInfo = new DirectoryInfo(directory);
            if (!dirInfo.Exists) return;
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var tmp in dirInfo.EnumerateFiles("*.tmp"))
            {
                try { if (tmp.LastWriteTimeUtc < cutoff) tmp.Delete(); } catch { }
            }
            var legacyFiles = dirInfo.GetFiles("*.bin");
            if (legacyFiles.Length > maxEntries)
            {
                Array.Sort(legacyFiles, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                int toDelete = legacyFiles.Length - pruneTargetEntries;
                for (int i = 0; i < toDelete; i++)
                {
                    try { legacyFiles[i].Delete(); } catch { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            Volatile.Write(ref pruning, 0);
        }
    }

    private byte[]? TryReadSlabPayload(string hashKey, SlabSlot slot)
    {
        int totalLen = KeyTagBytes + slot.Length;
        byte[]? combined = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            SafeFileHandle? handle;
            lock (sync)
            {
                if (disposed) return null;
                if (readSlabHandle is null || readSlabHandle.IsInvalid || readSlabHandle.IsClosed)
                {
                    if (!File.Exists(slabPath)) return null;
                    try
                    {
                        readSlabHandle = File.OpenHandle(slabPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return null;
                    }
                }
                handle = readSlabHandle;
            }

            try
            {
                long fileLen = RandomAccess.GetLength(handle);
                if (slot.Offset + totalLen > fileLen)
                    return null;
                combined ??= new byte[totalLen];
                int read = 0;
                while (read < totalLen)
                {
                    int n = RandomAccess.Read(handle, combined.AsSpan(read, totalLen - read), slot.Offset + read);
                    if (n == 0) break;
                    read += n;
                }
                if (read != totalLen)
                    return null;
                if (!combined.AsSpan(0, KeyTagBytes).SequenceEqual(ComputeKeyTag(hashKey)))
                    return null;
                return combined.AsSpan(KeyTagBytes, slot.Length).ToArray();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                lock (sync)
                {
                    if (ReferenceEquals(readSlabHandle, handle))
                        CloseReadSlabHandleLocked();
                }
            }
        }
        return null;
    }

    private void CloseReadSlabHandleLocked()
    {
        try { readSlabHandle?.Dispose(); } catch { }
        readSlabHandle = null;
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            CloseReadSlabHandleLocked();
        }
        pruneChannel.Writer.TryComplete();
    }
}

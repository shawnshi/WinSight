using System.Security.Cryptography;
using System.Text;

namespace WinSight.App.Services;

/// <summary>
/// Lightweight, best-effort on-disk thumbnail cache keyed by normalized cache identity.
/// Stores only valid positive image payloads up to <see cref="MaxBytes"/>; negative entries are never persisted.
/// </summary>
internal sealed class ThumbnailDiskCache
{
    internal const int DefaultMaxBytes = 256 * 1024;
    internal const int DefaultMaxEntries = 2000;
    internal const int DefaultPruneTarget = 1600;
    internal const int DefaultPruneInterval = 200;

    internal static readonly string DefaultDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinSight", "ThumbCache");

    internal static readonly ThumbnailDiskCache Default = new(DefaultDirectory);

    private readonly string directory;
    private readonly int maxBytes;
    private readonly int maxEntries;
    private readonly int pruneTargetEntries;
    private readonly int pruneInterval;
    private int writeCount;
    private int pruning;

    internal ThumbnailDiskCache(
        string directory,
        int maxBytes = DefaultMaxBytes,
        int maxEntries = DefaultMaxEntries,
        int pruneTargetEntries = DefaultPruneTarget,
        int pruneInterval = DefaultPruneInterval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        this.directory = directory;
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

    internal bool TryGet(string cacheKey, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(cacheKey)) return false;
        string path = Path.Combine(directory, ComputeFileName(cacheKey));
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
            long len = fs.Length;
            if (len <= 0 || len > maxBytes) return false;
            var buf = new byte[(int)len];
            int total = 0;
            while (total < buf.Length)
            {
                int n = fs.Read(buf, total, buf.Length - total);
                if (n == 0) break;
                total += n;
            }
            if (total != buf.Length) return false;
            bytes = buf;
            return true;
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
        string fileName = ComputeFileName(cacheKey);
        string targetPath = Path.Combine(directory, fileName);
        string tempPath = Path.Combine(directory, $"{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768))
            {
                fs.Write(bytes, 0, bytes.Length);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return;
        }

        if (Interlocked.Increment(ref writeCount) % pruneInterval == 0)
            PruneIfNeeded();
    }

    internal void PruneIfNeeded()
    {
        if (Interlocked.CompareExchange(ref pruning, 1, 0) != 0) return;
        try
        {
            var dirInfo = new DirectoryInfo(directory);
            if (!dirInfo.Exists) return;

            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var tmp in dirInfo.EnumerateFiles("*.tmp"))
            {
                try
                {
                    if (tmp.LastWriteTimeUtc < cutoff) tmp.Delete();
                }
                catch { }
            }

            var files = dirInfo.GetFiles("*.bin");
            if (files.Length <= maxEntries) return;
            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int toDelete = files.Length - pruneTargetEntries;
            for (int i = 0; i < toDelete; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            Volatile.Write(ref pruning, 0);
        }
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Media;

namespace WinSight.Infrastructure.Runtime;

public sealed partial class DesktopBackend
{
    private readonly SemaphoreSlim sourceOperationsGate=new(1,1);
    private readonly object previewServerLock = new();
    private CancellationTokenSource sourceOperationsStop=new();
    private readonly ConcurrentDictionary<Guid,PreviewSnapshot> sourcePreviews=new();
    private PreviewServerClient? previewServer;
    private string? previewServerHost;
    private string? previewServerWorkspace;
    private string? previewWorkspaceOverride;
    private int staleMediaSwept;

    private string PreviewWorkspaceRoot => previewWorkspaceOverride ?? Path.Combine(dataDirectory, "source-preview");

    internal void SetPreviewWorkspaceOverrideForBenchmark(string? directory)
    {
        previewWorkspaceOverride = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);
        ClearPreviewMemoryCachesForBenchmark();
    }

    internal void ClearPreviewMemoryCachesForBenchmark()
    {
        RasterLruCache.Clear();
        FastTextPreviewCache.Clear();
        FastRasterPreviewCache.Clear();
        VerifiedSourceFingerprints.Clear();
        persistentDiskCacheIndex.Clear();
        hydratedDiskCacheDirs.Clear();
    }

    private PreviewServerClient GetPreviewServer(string hostExe, string workspace)
    {
        if (Interlocked.Exchange(ref staleMediaSwept, 1) == 0)
        {
            _ = Task.Run(() => SweepStaleMediaDirectories(dataDirectory));
        }
        lock (previewServerLock)
        {
            if (previewServer is not null
                && string.Equals(previewServerHost, hostExe, StringComparison.OrdinalIgnoreCase)
                && string.Equals(previewServerWorkspace, workspace, StringComparison.OrdinalIgnoreCase))
                return previewServer;
            if (previewServer is not null)
            {
                var old = previewServer;
                previewServer = null;
                _ = old.DisposeAsync();
            }
            previewServerHost = hostExe;
            previewServerWorkspace = workspace;
            previewServer = new PreviewServerClient(hostExe, workspace);
            return previewServer;
        }
    }

    internal Task RetirePreviewServerIfIdleAsync()
    {
        PreviewServerClient? current;
        lock (previewServerLock) current = previewServer;
        return current is not null ? current.RetireIfIdleAsync() : Task.CompletedTask;
    }

    private static void SweepStaleMediaDirectories(string dataDir)
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
            foreach (var sub in new[] { "source-preview", "media-tasks" })
            {
                var root = Path.Combine(dataDir, sub);
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root, "media-*"))
                {
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                            Directory.Delete(dir, recursive: true);
                    }
                    catch { /* locked by active/unsettled process: skip */ }
                }
                if (string.Equals(sub, "source-preview", StringComparison.Ordinal))
                {
                    foreach (var thumb in Directory.EnumerateFiles(root, "ooxml-thumb-*"))
                    {
                        try
                        {
                            if (File.GetLastWriteTimeUtc(thumb) < cutoff)
                                File.Delete(thumb);
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }
    }

    private static void PruneDiskCache(string cacheDir)
    {
        try
        {
            var files = new DirectoryInfo(cacheDir).GetFiles("*.png");
            const int maxFiles = 200;
            const long maxBytes = 150L * 1024 * 1024;
            long total = 0;
            foreach (var f in files) total += f.Length;
            if (files.Length <= maxFiles && total <= maxBytes) return;
            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int remaining = files.Length;
            foreach (var f in files)
            {
                if (remaining <= maxFiles && total <= maxBytes) break;
                try
                {
                    long len = f.Length;
                    f.Delete();
                    remaining--;
                    total -= len;
                }
                catch { }
            }
        }
        catch { }
    }

    internal static string HashCacheKey(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private static bool TryReadPngDimensions(string path, out int width, out int height)
    {
        width = 0; height = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> buf = stackalloc byte[24];
            if (fs.Read(buf) < 24) return false;
            if (buf[0] != 137 || buf[1] != 80 || buf[2] != 78 || buf[3] != 71) return false;
            width = BinaryPrimitives.ReadInt32BigEndian(buf[16..20]);
            height = BinaryPrimitives.ReadInt32BigEndian(buf[20..24]);
            return width > 0 && height > 0;
        }
        catch { return false; }
    }

    private (AppSettings Settings, AppSettings InMemRef, DateTime LastWriteUtc, long Length)? cachedPreviewSettings;

    private async Task<AppSettings> AuthorizePreviewSettingsAsync(SearchHit hit, bool code, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(hit);
        MediaTaskFiles.LocalPath(hit.Path);
        await lifecycle.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            string settingsPath = Path.Combine(dataDirectory, "settings.json");
            var settingsFi = new FileInfo(settingsPath);
            DateTime mtime = settingsFi.Exists ? settingsFi.LastWriteTimeUtc : DateTime.MinValue;
            long len = settingsFi.Exists ? settingsFi.Length : -1;
            AppSettings fresh;
            var currentMemSettings = settings;
            if (cachedPreviewSettings is { } cs && ReferenceEquals(cs.InMemRef, currentMemSettings) && cs.LastWriteUtc == mtime && cs.Length == len)
            {
                fresh = cs.Settings;
            }
            else
            {
                fresh = await settingsStore.LoadAsync(token);
                cachedPreviewSettings = (fresh, currentMemSettings, mtime, len);
            }
            string freshIndex = fresh.IndexDirectory ?? Path.Combine(dataDirectory, "index");
            if (!PathsEqual(freshIndex, IndexDirectory)) throw new InvalidOperationException("Index configuration changed; reload settings before preview.");
            bool allowed = !IsUnder(hit.Path, dataDirectory) && !IsUnder(hit.Path, freshIndex)
                && (code ? fresh.CodeFolders : fresh.Folders).Any(root => IsUnder(hit.Path, root) && !(code ? fresh.CodeSkipped : fresh.Skipped).Any(skip => IsUnder(skip, root) && !PathsEqual(skip, root) && IsUnder(hit.Path, skip)));
            if (!allowed || (!code && (SkipTypesPolicy.MatchesPath(hit.Path, fresh.SkipTypes)
                || fresh.SkipTypes.Any(skip => !string.IsNullOrWhiteSpace(skip) && skip.Trim().Equals(hit.Kind, StringComparison.OrdinalIgnoreCase)))))
                throw new UnauthorizedAccessException("Source is outside the current authorized selection or excluded.");
            return fresh;
        }
        finally { lifecycle.Release(); }
    }

    private async Task<(IndexedFile File, SourceAnchor? Anchor, string Text, AppSettings Settings)> SourceSnapshotAsync(SearchHit hit, bool code, CancellationToken token, AppSettings? verifiedSettings = null)
    {
        AppSettings fresh = verifiedSettings ?? await AuthorizePreviewSettingsAsync(hit, code, token);
        IIndexRepository repository;
        ReaderLease? readerLease = null;
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            repository = (await GetRepositoriesAsync(token).ConfigureAwait(false))[code ? 1 : 0];
            readerLease = EnterReader();
        }
        catch
        {
            readerLease?.Dispose();
            throw;
        }
        finally { lifecycle.Release(); }

        using (readerLease)
        {
            bool includeAnchors = hit.Source is not null;
            var file = (repository is Storage.SqliteIndexRepository sqliteRepo
                ? await sqliteRepo.GetFilePreviewSnapshotAsync(hit.Path, hit.Source?.Location, token, includeAnchors).ConfigureAwait(false)
                : await repository.GetFileAsync(hit.Path, token).ConfigureAwait(false))
                ?? throw new InvalidOperationException("Source result is no longer indexed.");
            if (file.Id != hit.FileId) throw new InvalidOperationException("Source result is stale; search again.");
            SourceAnchor? anchor = null; IReadOnlyList<IndexSegment> units = [];
            if (hit.Source is not null)
            {
                var match = file.Segments.FirstOrDefault(s => s.Source?.Location == hit.Source.Location && s.Source.Channel == hit.Source.Channel);
                if (match?.Source is null) throw new InvalidOperationException("Source location is no longer present in the index.");
                units = file.Segments.Where(s => s.Source?.Location == match.Source.Location).ToArray();
                var regions = units.SelectMany(s => s.Source?.Regions ?? []).Distinct().OrderBy(r => r.Line).Take(96).ToArray();
                anchor = match.Source with { Regions = regions };
            }
            else units = file.Segments.Where(s => s.Kind != "name").Take(3).ToArray();
            string text = string.Join("\n\n", units.Where(s => !string.IsNullOrEmpty(s.Excerpt)).Select(s => s.Excerpt));
            if (text.Length > 12000) text = ContentExtractor.Prefix(text, 12000);
            return (file, anchor, text, fresh);
        }
    }
    private sealed record CachedRasterEntry(string RasterPath, int PixelWidth, int PixelHeight, string Notice, DateTime CachedAt, int PageNumber = 1, int? TotalPages = null);
    private sealed record FastTextPreviewKey(string Path, bool Code);
    private sealed record FastTextPreviewEntry(long FileId, long RepoWriteSeq, long Size, double Mtime, ulong EdgeHash, string Text, string Notice, DateTime AccessedUtc);
    private sealed record FastRasterPreviewKey(string Path, bool Code, int? OverridePage, SourceLocation? Location, string? Channel, double? HitLocation);
    private sealed record FastRasterPreviewEntry(long FileId, long RepoWriteSeq, long Size, double Mtime, ulong EdgeHash, string Text, SourceAnchor? Anchor, string RasterPath, int PixelWidth, int PixelHeight, string Notice, bool Navigate, int ResolvedPageNumber, int? TotalPages, DateTime AccessedUtc);
    private readonly ConcurrentDictionary<string, CachedRasterEntry> RasterLruCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<FastTextPreviewKey, FastTextPreviewEntry> FastTextPreviewCache = new();
    private readonly ConcurrentDictionary<FastRasterPreviewKey, FastRasterPreviewEntry> FastRasterPreviewCache = new();

    private readonly ConcurrentDictionary<string, (long Size, double Mtime, ulong EdgeHash, string ExpectedSha256, bool Current)> VerifiedSourceFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> previewSelfHealTicks = new(StringComparer.OrdinalIgnoreCase);
    private int pruningDiskCache;
    private static readonly HashSet<string> PlainTextPreviewExtensions = FilePolicy.Set("txt text md markdown csv tsv log html htm json xml yaml yml toml ini cfg conf");
    private readonly ConcurrentDictionary<long, Task> activePrefetches = new();
    private long nextPrefetchId;
    private readonly object prefetchCycleLock = new();
    private CancellationTokenSource prefetchCycleCts = new();
    private readonly ConcurrentDictionary<string, (string Path, int? TotalPages)> persistentDiskCacheIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> hydratedDiskCacheDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object diskCacheHydrateLock = new();

    private static string MakeDiskCacheIndexKey(string cacheDir, string cachePrefix) => $"{cacheDir}\0{cachePrefix}";

    private void EnsureDiskCacheHydrated(string cacheDir)
    {
        if (hydratedDiskCacheDirs.ContainsKey(cacheDir)) return;
        lock (diskCacheHydrateLock)
        {
            if (hydratedDiskCacheDirs.ContainsKey(cacheDir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(cacheDir, "*.png"))
                {
                    string stem = Path.GetFileNameWithoutExtension(file);
                    int marker = stem.LastIndexOf("_of_", StringComparison.Ordinal);
                    if (marker > 0 && int.TryParse(stem[(marker + 4)..], out int parsedTotal))
                    {
                        string prefix = stem[..marker];
                        int? total = parsedTotal > 0 ? parsedTotal : null;
                        persistentDiskCacheIndex[MakeDiskCacheIndexKey(cacheDir, prefix)] = (file, total);
                    }
                    else if (!string.IsNullOrEmpty(stem))
                    {
                        persistentDiskCacheIndex.TryAdd(MakeDiskCacheIndexKey(cacheDir, stem), (file, null));
                    }
                }
            }
            catch { }
            hydratedDiskCacheDirs[cacheDir] = 0;
        }
    }

    internal bool TryLookupPersistentDiskCache(string cacheDir, string cachePrefix, out string? persistentRaster, out int? diskTotalPages)
    {
        persistentRaster = null;
        diskTotalPages = null;
        if (!Directory.Exists(cacheDir)) return false;
        EnsureDiskCacheHydrated(cacheDir);
        string indexKey = MakeDiskCacheIndexKey(cacheDir, cachePrefix);
        if (persistentDiskCacheIndex.TryGetValue(indexKey, out var entry))
        {
            if (File.Exists(entry.Path))
            {
                persistentRaster = entry.Path;
                diskTotalPages = entry.TotalPages;
                return true;
            }
            persistentDiskCacheIndex.TryRemove(indexKey, out _);
        }
        return false;
    }

    private void CancelPendingPrefetches()
    {
        CancellationTokenSource oldCts;
        lock (prefetchCycleLock)
        {
            oldCts = prefetchCycleCts;
            prefetchCycleCts = new CancellationTokenSource();
        }
        try { oldCts.Cancel(); } catch { }
        oldCts.Dispose();
    }

    private enum SourceVerification { Verified, MissingFingerprint, Modified }

    private void PutRasterCache(string cacheKey, CachedRasterEntry entry)
    {
        if (RasterLruCache.Count >= 64 && !RasterLruCache.ContainsKey(cacheKey))
        {
            foreach (var old in RasterLruCache.ToArray().OrderBy(kv => kv.Value.CachedAt).Take(Math.Max(1, RasterLruCache.Count - 63)))
                RasterLruCache.TryRemove(old.Key, out _);
        }
        RasterLruCache[cacheKey] = entry;
    }

    private void PutFastTextPreviewCache(FastTextPreviewKey key, FastTextPreviewEntry entry)
    {
        if (FastTextPreviewCache.Count >= 64 && !FastTextPreviewCache.ContainsKey(key))
        {
            foreach (var old in FastTextPreviewCache.ToArray().OrderBy(kv => kv.Value.AccessedUtc).Take(Math.Max(1, FastTextPreviewCache.Count - 63)))
                FastTextPreviewCache.TryRemove(old.Key, out _);
        }
        FastTextPreviewCache[key] = entry;
    }

    private void PutFastRasterPreviewCache(FastRasterPreviewKey key, FastRasterPreviewEntry entry)
    {
        if (FastRasterPreviewCache.Count >= 64 && !FastRasterPreviewCache.ContainsKey(key))
        {
            foreach (var old in FastRasterPreviewCache.ToArray().OrderBy(kv => kv.Value.AccessedUtc).Take(Math.Max(1, FastRasterPreviewCache.Count - 63)))
                FastRasterPreviewCache.TryRemove(old.Key, out _);
        }
        FastRasterPreviewCache[key] = entry;
    }

    private async Task<long> TryGetRepoWriteSeqAsync(bool code, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) || Volatile.Read(ref stopping) != 0, this);
        var fastRepo = code ? Volatile.Read(ref codeRepository) : Volatile.Read(ref docRepository);
        if (fastRepo is not null)
            return fastRepo is Storage.SqliteIndexRepository fastSqlite ? fastSqlite.PreviewInvalidationSeq : -1;

        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            var repo = (await GetRepositoriesAsync(token).ConfigureAwait(false))[code ? 1 : 0];
            return repo is Storage.SqliteIndexRepository sqlite ? sqlite.PreviewInvalidationSeq : -1;
        }
        finally { lifecycle.Release(); }
    }

    private void TrySchedulePreviewSelfHeal(string filePath)
    {
        if (disposed || stopping != 0 || background?.Queue is not { } queue) return;
        long now = Environment.TickCount64;
        if (previewSelfHealTicks.TryGetValue(filePath, out long lastTick) && now - lastTick < 60_000) return;
        if (previewSelfHealTicks.Count > 1024) previewSelfHealTicks.Clear();
        previewSelfHealTicks[filePath] = now;

        string? matchedRoot = null;
        foreach (var r in settings.Folders)
        {
            if (IsUnder(filePath, r) && (matchedRoot is null || r.Length > matchedRoot.Length))
                matchedRoot = r;
        }
        if (matchedRoot is null) return;

        var coord = background;
        _ = Task.Run(async () =>
        {
            try
            {
                await queue.EnqueueEventAsync(filePath, matchedRoot, false, WatcherChangeTypes.Changed, null, lifetimeStop.Token).ConfigureAwait(false);
                coord?.RequestReconciliation();
            }
            catch { /* best-effort background self-heal */ }
        });
    }

    private static ulong ComputeEdgeChecksum(Stream stream)
    {
        const int edgeBytes = 4096;
        long len = stream.Length;
        Span<byte> buf = stackalloc byte[edgeBytes];
        ulong hash = 14695981039346656037UL;
        static ulong Mix(ulong h, ReadOnlySpan<byte> span)
        {
            foreach (byte b in span)
            {
                h ^= b;
                h *= 1099511628211UL;
            }
            return h;
        }
        stream.Position = 0;
        int headTarget = (int)Math.Min(edgeBytes, len);
        int headRead = 0;
        while (headRead < headTarget)
        {
            int n = stream.Read(buf.Slice(headRead, headTarget - headRead));
            if (n <= 0) break;
            headRead += n;
        }
        hash = Mix(hash, buf[..headRead]);
        if (len > headTarget)
        {
            long tailPos = Math.Max(headTarget, len - edgeBytes);
            stream.Position = tailPos;
            int tailTarget = (int)Math.Min(edgeBytes, len - tailPos);
            int tailRead = 0;
            while (tailRead < tailTarget)
            {
                int n = stream.Read(buf.Slice(tailRead, tailTarget - tailRead));
                if (n <= 0) break;
                tailRead += n;
            }
            hash = Mix(hash, buf[..tailRead]);
        }
        stream.Position = 0;
        return hash;
    }

    private async Task<(SourceVerification State, long DiskSize, double DiskMtime)> VerifySourceAsync(IndexedFile file, SafeFile pin, bool code, CancellationToken token)
    {
        if (pin.Stream is null) return (SourceVerification.Modified, 0, 0);
        long diskSize = pin.Stream.Length;
        double diskMtime = (File.GetLastWriteTimeUtc(pin.Stream.SafeFileHandle) - DateTime.UnixEpoch).TotalSeconds;
        if (diskSize != file.Size || Math.Abs(diskMtime - file.ModifiedTime) >= 0.002)
            return (SourceVerification.Modified, diskSize, diskMtime);

        string? expected = null;
        if (!string.IsNullOrWhiteSpace(file.Info))
        {
            try
            {
                using var info = JsonDocument.Parse(file.Info);
                if (info.RootElement.ValueKind == JsonValueKind.Object
                    && info.RootElement.TryGetProperty("sourceSha256V1", out var value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: 64 } hex
                    && hex.All(Uri.IsHexDigit))
                {
                    expected = hex;
                }
            }
            catch (JsonException) { }
        }

        if (expected is null)
        {
            if (code || !FilePolicy.NeedsSourceSnapshot(file.Path))
                return (SourceVerification.Verified, diskSize, diskMtime);
            return (SourceVerification.MissingFingerprint, diskSize, diskMtime);
        }

        ulong edgeHash = ComputeEdgeChecksum(pin.Stream);
        if (VerifiedSourceFingerprints.TryGetValue(file.Path, out var cached)
            && cached.Size == file.Size
            && Math.Abs(cached.Mtime - diskMtime) < 0.002
            && cached.EdgeHash == edgeHash
            && string.Equals(cached.ExpectedSha256, expected, StringComparison.OrdinalIgnoreCase))
        {
            return (cached.Current ? SourceVerification.Verified : SourceVerification.Modified, diskSize, diskMtime);
        }

        pin.Stream.Position = 0;
        var actual = await SHA256.HashDataAsync(pin.Stream, token);
        pin.Stream.Position = 0;
        bool matched = CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected));
        if (VerifiedSourceFingerprints.Count > 4096) VerifiedSourceFingerprints.Clear();
        VerifiedSourceFingerprints[file.Path] = (file.Size, diskMtime, edgeHash, expected, matched);
        return (matched ? SourceVerification.Verified : SourceVerification.Modified, diskSize, diskMtime);
    }
    private readonly SemaphoreSlim prefetchGate = new(2, 2);

    private static void ResolvePreviewTarget(string path, SourceLocation? location, double? hitLocation, int? overridePage,
        out string extension, out int targetPage, out int? targetParagraph, out string? targetSheet)
    {
        extension = FilePolicy.Extension(path);
        targetPage = overridePage ?? location?.Page ?? (extension is "docx" or "doc" ? 1 : (hitLocation.HasValue ? (int)Math.Round(hitLocation.Value) : 1));
        if (targetPage < 1) targetPage = 1;
        targetParagraph = overridePage.HasValue
            ? null
            : (extension is "docx" or "doc" ? (location?.Paragraph ?? (hitLocation.HasValue ? Math.Max(1, (int)Math.Round(hitLocation.Value)) : null)) : null);
        targetSheet = extension is "xlsx" or "xls" ? location?.Sheet : null;
    }

    public bool HasCachedPreview(SearchHit hit, int? overridePage = null)
    {
        if (hit is null || string.IsNullOrWhiteSpace(hit.Path)) return false;
        ResolvePreviewTarget(hit.Path, hit.Source?.Location, hit.Location, overridePage, out _, out int targetPage, out int? targetParagraph, out string? targetSheet);
        if (hit.FileSize is not { } sz || hit.ModifiedTime is not { } mt) return false;
        string cacheKey = $"{hit.Path}|{sz}|{mt:F3}|{targetPage}|{targetParagraph?.ToString() ?? ""}|{targetSheet ?? ""}";
        return RasterLruCache.TryGetValue(cacheKey, out var entry) && File.Exists(entry.RasterPath);
    }

    private bool IsPrefetchAlreadyCached(SearchHit hit, int? overridePage, bool code)
    {
        if (HasCachedPreview(hit, overridePage)) return true;
        string ext = FilePolicy.Extension(hit.Path);
        if (!overridePage.HasValue && hit.Source is null && (PlainTextPreviewExtensions.Contains(ext) || code))
        {
            var tk = new FastTextPreviewKey(hit.Path, code);
            if (FastTextPreviewCache.TryGetValue(tk, out var te) && te.FileId == hit.FileId)
                return true;
        }
        if (FilePolicy.Images.Contains(ext))
        {
            var fk = new FastRasterPreviewKey(hit.Path, code, overridePage, hit.Source?.Location, hit.Source?.Channel, hit.Location);
            if (FastRasterPreviewCache.TryGetValue(fk, out var fe) && fe.FileId == hit.FileId && File.Exists(fe.RasterPath))
                return true;
        }
        return false;
    }

    public void PrefetchPreview(SearchHit hit, int? overridePage = null, bool code = false)
    {
        if (disposed || stopping != 0 || hit is null || string.IsNullOrWhiteSpace(hit.Path)) return;
        string ext = FilePolicy.Extension(hit.Path);
        bool isOffice = ext is "pptx" or "ppt" or "docx" or "doc" or "xlsx" or "xls";
        // Never speculatively spin up Office COM automation for unselected Word/PowerPoint/Excel hits.
        if (isOffice && !overridePage.HasValue) return;
        bool isSupported = ext == "pdf"
            || isOffice
            || FilePolicy.Images.Contains(ext)
            || (!overridePage.HasValue && (PlainTextPreviewExtensions.Contains(ext) || code));
        if (!isSupported) return;
        if (IsPrefetchAlreadyCached(hit, overridePage, code)) return;
        CancellationTokenSource linked;
        lock (prefetchCycleLock)
        {
            if (disposed || stopping != 0) return;
            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeStop.Token, sourceOperationsStop.Token, prefetchCycleCts.Token);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
        long prefetchId = Interlocked.Increment(ref nextPrefetchId);
        var task = Task.Run(async () =>
        {
            using var cts = linked;
            var ct = cts.Token;
            try
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
                if (disposed || stopping != 0) return;
                if (!await prefetchGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
                try
                {
                    if (disposed || stopping != 0 || IsPrefetchAlreadyCached(hit, overridePage, code)) return;
                    await using var _ = await PreviewSourceCoreAsync(hit, overridePage, code, ct, isPrefetch: true).ConfigureAwait(false);
                }
                finally
                {
                    prefetchGate.Release();
                }
            }
            catch { /* speculative prefetch is best-effort */ }
            finally
            {
                activePrefetches.TryRemove(prefetchId, out _);
            }
        });
        activePrefetches[prefetchId] = task;
        if (task.IsCompleted) activePrefetches.TryRemove(prefetchId, out _);
    }

    public Task<ISourcePreview> PreviewSourceAsync(SearchHit hit,bool code=false,CancellationToken cancellationToken=default)
    {
        CancelPendingPrefetches();
        return PreviewSourceCoreAsync(hit, null, code, cancellationToken, isPrefetch: false);
    }

    public Task<ISourcePreview> PreviewSourcePageAsync(SearchHit hit, int pageNumber, bool code = false, CancellationToken cancellationToken = default)
    {
        CancelPendingPrefetches();
        return PreviewSourceCoreAsync(hit, Math.Max(1, pageNumber), code, cancellationToken, isPrefetch: false);
    }

    private CancellationTokenSource LinkSourceOperationTokens(CancellationToken cancellationToken)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token, sourceOperationsStop.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException("Source operations are stopping.", cancellationToken);
        }
    }

    private async Task<ISourcePreview> PreviewSourceCoreAsync(SearchHit hit, int? overridePage, bool code, CancellationToken cancellationToken, bool isPrefetch = false)
    {
        using var linked = LinkSourceOperationTokens(cancellationToken);
        var token = linked.Token;
        AppSettings verifiedSettings = await AuthorizePreviewSettingsAsync(hit, code, token);
        token.ThrowIfCancellationRequested();

        // Fast verified preview cache path: avoids SQLite + full SHA-256 + 24KB text decode when live settings, repo epoch, FileId, size, mtime and edge checksum match.
        string hitExt = FilePolicy.Extension(hit.Path);
        bool isFastTextCandidate = hit.Source is null && overridePage is null && (PlainTextPreviewExtensions.Contains(hitExt) || code);
        FastTextPreviewKey? textCacheKey = isFastTextCandidate ? new FastTextPreviewKey(hit.Path, code) : null;
        FastRasterPreviewKey? fastRasterKey = !isFastTextCandidate ? new FastRasterPreviewKey(hit.Path, code, overridePage, hit.Source?.Location, hit.Source?.Channel, hit.Location) : null;

        if (textCacheKey is not null && FastTextPreviewCache.TryGetValue(textCacheKey, out var cachedText)
            && cachedText.FileId == hit.FileId)
        {
            long repoSeq = await TryGetRepoWriteSeqAsync(code, token).ConfigureAwait(false);
            if (repoSeq >= 0 && repoSeq == cachedText.RepoWriteSeq)
            {
                try
                {
                    using var fastPin = SafeFile.Open(hit.Path);
                    if (fastPin.Stream is not null)
                    {
                        long dSize = fastPin.Stream.Length;
                        double dMtime = (File.GetLastWriteTimeUtc(fastPin.Stream.SafeFileHandle) - DateTime.UnixEpoch).TotalSeconds;
                        if (dSize == cachedText.Size && Math.Abs(dMtime - cachedText.Mtime) < 0.002
                            && ComputeEdgeChecksum(fastPin.Stream) == cachedText.EdgeHash)
                        {
                            PutFastTextPreviewCache(textCacheKey, cachedText with { AccessedUtc = DateTime.UtcNow });
                            var fastSnap = new PreviewSnapshot(cachedText.Text, null, null, 0, 0, cachedText.Notice, true, false, null, null, sourcePreviews, 1, null);
                            sourcePreviews[fastSnap.Id] = fastSnap;
                            return fastSnap;
                        }
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                    FastTextPreviewCache.TryRemove(textCacheKey, out _);
                }
            }
        }
        else if (fastRasterKey is not null && FastRasterPreviewCache.TryGetValue(fastRasterKey, out var cachedFastRaster)
            && cachedFastRaster.FileId == hit.FileId
            && File.Exists(cachedFastRaster.RasterPath))
        {
            long repoSeq = await TryGetRepoWriteSeqAsync(code, token).ConfigureAwait(false);
            if (repoSeq >= 0 && repoSeq == cachedFastRaster.RepoWriteSeq)
            {
                try
                {
                    using var fastPin = SafeFile.Open(hit.Path);
                    if (fastPin.Stream is not null)
                    {
                        long dSize = fastPin.Stream.Length;
                        double dMtime = (File.GetLastWriteTimeUtc(fastPin.Stream.SafeFileHandle) - DateTime.UnixEpoch).TotalSeconds;
                        if (dSize == cachedFastRaster.Size && Math.Abs(dMtime - cachedFastRaster.Mtime) < 0.002
                            && ComputeEdgeChecksum(fastPin.Stream) == cachedFastRaster.EdgeHash)
                        {
                            PutFastRasterPreviewCache(fastRasterKey, cachedFastRaster with { AccessedUtc = DateTime.UtcNow });
                            var fastSnap = new PreviewSnapshot(cachedFastRaster.Text, cachedFastRaster.Anchor, cachedFastRaster.RasterPath,
                                cachedFastRaster.PixelWidth, cachedFastRaster.PixelHeight, cachedFastRaster.Notice,
                                true, cachedFastRaster.Navigate, null, null, sourcePreviews,
                                cachedFastRaster.ResolvedPageNumber, cachedFastRaster.TotalPages);
                            sourcePreviews[fastSnap.Id] = fastSnap;
                            return fastSnap;
                        }
                    }
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                    FastRasterPreviewCache.TryRemove(fastRasterKey, out _);
                }
            }
        }

        var source=await SourceSnapshotAsync(hit,code,token,verifiedSettings);
        SafeFile? pin=null;IAsyncDisposable? artifact=null;
        bool readPlainTextFromDisk = false;
        bool hasFallbackRaster = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(source.File.Path))
            {
                var missingSnapshot = new PreviewSnapshot(source.Text, source.Anchor is null ? null : source.Anchor with { Regions = [] }, null, 0, 0,
                    "源文件已被移动、重命名或删除，等待索引刷新。", false, false, null, null, sourcePreviews, overridePage ?? 1, null);
                sourcePreviews[missingSnapshot.Id] = missingSnapshot;
                return missingSnapshot;
            }
            pin=SafeFile.Open(source.File.Path);
            string docExt = FilePolicy.Extension(source.File.Path);
            bool allowLiveDocRaster = docExt is "pdf" or "pptx" or "ppt" or "docx" or "doc" or "xlsx" or "xls";
            bool allowLivePlainText = PlainTextPreviewExtensions.Contains(docExt) || code;
            bool isRasterPreviewType = allowLiveDocRaster || source.File.Kind is "image" or "screenshot";
            ResolvePreviewTarget(source.File.Path, source.Anchor?.Location, hit.Location, overridePage,
                out var resolvedExt, out int resolvedTargetPage, out int? resolvedTargetParagraph, out string? resolvedTargetSheet);

            SourceVerification verification = SourceVerification.Modified;
            long diskSize = 0;
            double diskMtime = 0;
            bool metaMatches = false;
            if (pin.Stream is not null)
            {
                diskSize = pin.Stream.Length;
                diskMtime = (File.GetLastWriteTimeUtc(pin.Stream.SafeFileHandle) - DateTime.UnixEpoch).TotalSeconds;
                metaMatches = diskSize == source.File.Size && Math.Abs(diskMtime - source.File.ModifiedTime) < 0.002;
            }
            Task<(SourceVerification State, long DiskSize, double DiskMtime)>? pendingVerifyTask = null;
            bool canOverlapVerify = allowLiveDocRaster && pin.Stream is not null && (resolvedTargetParagraph is null || metaMatches);
            if (canOverlapVerify)
            {
                pendingVerifyTask = VerifySourceAsync(source.File, pin, code, token);
            }
            else
            {
                (verification, diskSize, diskMtime) = await VerifySourceAsync(source.File, pin, code, token);
                metaMatches = diskSize == source.File.Size && Math.Abs(diskMtime - source.File.ModifiedTime) < 0.002;
            }

            bool earlyCurrent = !canOverlapVerify && verification == SourceVerification.Verified;
            string? raster = null; int width = 0, height = 0; string notice = "已就绪，索引文本预览。";
            string sourceText = source.Text;
            int resolvedPageNumber = overridePage ?? 1;
            int? totalPages = null;
            string? staleNotice = null;
            try
            {
            if (allowLiveDocRaster || allowLivePlainText || earlyCurrent)
            {
                if (isRasterPreviewType && (allowLiveDocRaster || earlyCurrent))
                {
                    var extension = resolvedExt;
                    int targetPage = resolvedTargetPage;
                    int? targetParagraph = (canOverlapVerify || earlyCurrent) ? resolvedTargetParagraph : null;
                    string? targetSheet = resolvedTargetSheet;
                    resolvedPageNumber = targetPage;
                    long cacheSize = metaMatches ? source.File.Size : diskSize;
                    double cacheMtime = metaMatches ? source.File.ModifiedTime : diskMtime;
                    string cacheKey = $"{source.File.Path}|{cacheSize}|{cacheMtime:F3}|{targetPage}|{targetParagraph?.ToString() ?? ""}|{targetSheet ?? ""}";
                    bool isFallbackThumbnail = false;

                    if (RasterLruCache.TryGetValue(cacheKey, out var cachedRaster) && File.Exists(cachedRaster.RasterPath))
                    {
                        raster = cachedRaster.RasterPath;
                        width = cachedRaster.PixelWidth;
                        height = cachedRaster.PixelHeight;
                        notice = cachedRaster.Notice;
                        resolvedPageNumber = cachedRaster.PageNumber;
                        totalPages = cachedRaster.TotalPages;
                        PutRasterCache(cacheKey, cachedRaster with { CachedAt = DateTime.UtcNow });
                    }
                    else
                    {
                        string workspace = PreviewWorkspaceRoot;
                        string cacheDir = Path.Combine(workspace, "cache");
                        string cachePrefix = $"{HashCacheKey(cacheKey)}_{targetPage}";
                        TryLookupPersistentDiskCache(cacheDir, cachePrefix, out string? persistentRaster, out int? diskTotalPages);

                        if (persistentRaster is not null && TryReadPngDimensions(persistentRaster, out int diskW, out int diskH))
                        {
                            raster = persistentRaster;
                            width = diskW;
                            height = diskH;
                            totalPages = diskTotalPages;
                            notice = source.File.Kind is "image" or "screenshot"
                                ? "已从本地缓存瞬时载入规范化图片预览；选框与索引 OCR 行坐标一致。"
                                : totalPages is > 1
                                    ? $"已从本地缓存瞬时载入第 {targetPage} / {totalPages} 页高清预览。"
                                    : $"已从本地缓存瞬时载入第 {targetPage} 页高清预览。";
                            try { File.SetLastWriteTimeUtc(persistentRaster, DateTime.UtcNow); } catch { }
                            PutRasterCache(cacheKey, new(persistentRaster, diskW, diskH, notice, DateTime.UtcNow, resolvedPageNumber, totalPages));
                        }
                        else
                        {
                            Directory.CreateDirectory(workspace);
                            string hostExe = source.Settings.InferenceExecutable ?? ResolveInferenceExecutable();
                            var client = GetPreviewServer(hostExe, workspace);
                            try
                            {
                                if (extension == "pdf")
                                {
                                    try
                                    {
                                        var page = await client.RenderPdfPageAsync(new(source.File.Path, targetPage, 1600), token, isPrefetch);
                                        artifact = page; raster = page.ArtifactPath; width = page.PixelWidth; height = page.PixelHeight; resolvedPageNumber = page.PageNumber; totalPages = page.PageCount;
                                        notice = $"当前 PDF 第 {page.PageNumber} / {page.PageCount} 页画面；文字框标记为 OCR 提取位置。";
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException && targetPage > 1 && ex.Message.Contains("outside the source", StringComparison.OrdinalIgnoreCase))
                                    {
                                        targetPage = 1;
                                        var page = await client.RenderPdfPageAsync(new(source.File.Path, 1, 1600), token, isPrefetch);
                                        artifact = page; raster = page.ArtifactPath; width = page.PixelWidth; height = page.PixelHeight; resolvedPageNumber = page.PageNumber; totalPages = page.PageCount;
                                        notice = $"当前 PDF 第 {page.PageNumber} / {page.PageCount} 页画面；文字框标记为 OCR 提取位置。";
                                    }
                                }
                                else if (extension is "pptx" or "ppt")
                                {
                                    try
                                    {
                                        var page = await client.RenderPresentationPageAsync(new(source.File.Path, targetPage), token, isPrefetch);
                                        artifact = page;
                                        if (page.State == "deferred") notice = $"演示文稿第 {targetPage} 页渲染已暂缓（{page.Reason}）；当前未附加 PowerPoint 自动化实例。";
                                        else if (page.Slides.SingleOrDefault() is { } slide) { raster = slide.ArtifactPath; width = slide.PixelWidth; height = slide.PixelHeight; resolvedPageNumber = slide.Number; totalPages = page.SlideCount; notice = $"当前演示文稿第 {slide.Number} / {page.SlideCount} 页实时渲染画面。"; }
                                        else notice = "未成功渲染所请求的幻灯片页面。";
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                    {
                                        AppLog.Warn($"Preview render failed for .{extension}: {source.File.Path}", ex);
                                        notice = $"演示文稿幻灯片渲染不可用 ({ex.GetType().Name})。";
                                    }
                                    if (raster is null)
                                    {
                                        if (artifact is not null) { await artifact.DisposeAsync(); artifact = null; }
                                        if (extension == "pptx" && await TryExtractOoxmlThumbnailAsync(source.File.Path, workspace, client, token) is { } thumb)
                                        {
                                            isFallbackThumbnail = true;
                                            hasFallbackRaster = true;
                                            artifact = thumb; raster = thumb.ArtifactPath; width = thumb.PixelWidth; height = thumb.PixelHeight;
                                            notice = $"已呈现演示文稿内置缩略图（因文件结构受限或 PowerPoint 未就绪，第 {targetPage} 页实时渲染已暂缓）。";
                                        }
                                    }
                                }
                                else if (extension is "docx" or "doc")
                                {
                                    try
                                    {
                                        var wordPage = await client.RenderWordPageAsync(new(source.File.Path, targetPage, 1600, targetParagraph), token, isPrefetch);
                                        artifact = wordPage; raster = wordPage.ArtifactPath; width = wordPage.PixelWidth; height = wordPage.PixelHeight;
                                        resolvedPageNumber = wordPage.PageNumber;
                                        totalPages = wordPage.PageCount > 1 ? wordPage.PageCount : null;
                                        notice = wordPage.PageCount > 1
                                            ? $"当前 Word 文档第 {resolvedPageNumber} / {wordPage.PageCount} 页排版画面。"
                                            : "当前 Word 文档排版画面。";
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                    {
                                        AppLog.Warn($"Preview render failed for .{extension}: {source.File.Path}", ex);
                                        if (artifact is not null) { await artifact.DisposeAsync(); artifact = null; }
                                        if (extension == "docx" && await TryExtractOoxmlThumbnailAsync(source.File.Path, workspace, client, token) is { } thumb)
                                        {
                                            isFallbackThumbnail = true;
                                            hasFallbackRaster = true;
                                            artifact = thumb; raster = thumb.ArtifactPath; width = thumb.PixelWidth; height = thumb.PixelHeight;
                                            notice = $"已呈现内置 {extension.ToUpperInvariant()} 文档缩略图。";
                                        }
                                        else notice = $"已定位 {extension.ToUpperInvariant()} 文档内容（预览渲染不可用：{ex.GetType().Name}）。可点击“定位到此位置”以只读方式打开。";
                                    }
                                }
                                else if (extension is "xlsx" or "xls")
                                {
                                    try
                                    {
                                        var excelPage = await client.RenderExcelPageAsync(new(source.File.Path, targetPage, 1600, targetSheet), token, isPrefetch);
                                        artifact = excelPage; raster = excelPage.ArtifactPath; width = excelPage.PixelWidth; height = excelPage.PixelHeight;
                                        totalPages = excelPage.PageCount > 1 ? excelPage.PageCount : null;
                                        notice = string.IsNullOrWhiteSpace(targetSheet)
                                            ? $"当前 Excel 工作表第 {targetPage} 页排版画面。"
                                            : $"当前 Excel 工作表「{targetSheet}」排版画面。";
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                    {
                                        AppLog.Warn($"Preview render failed for .{extension}: {source.File.Path}", ex);
                                        if (artifact is not null) { await artifact.DisposeAsync(); artifact = null; }
                                        if (extension == "xlsx" && await TryExtractOoxmlThumbnailAsync(source.File.Path, workspace, client, token) is { } thumb)
                                        {
                                            isFallbackThumbnail = true;
                                            hasFallbackRaster = true;
                                            artifact = thumb; raster = thumb.ArtifactPath; width = thumb.PixelWidth; height = thumb.PixelHeight;
                                            notice = $"已呈现内置 {extension.ToUpperInvariant()} 文档缩略图。";
                                        }
                                        else notice = $"已定位 {extension.ToUpperInvariant()} 工作表内容。可点击“定位到此位置”以只读方式打开。";
                                    }
                                }
                                else
                                {
                                    var image = await client.RenderRasterPreviewAsync(new(source.File.Path), token, isPrefetch);
                                    artifact = image; raster = image.ArtifactPath; width = image.PixelWidth; height = image.PixelHeight;
                                    notice = "规范化当前图片；选框与索引 OCR 行坐标一致。";
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or ArgumentException or TimeoutException)
                            {
                                AppLog.Warn($"Preview render failed for .{extension}: {source.File.Path}", e);
                                if (extension == "pdf" && (e.Message.Contains("0x80070056", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("password", StringComparison.OrdinalIgnoreCase)))
                                    notice = "此 PDF 已加密保护，无法直接渲染画面；请点击“打开文件”输入密码查看。";
                                else
                                    notice = $"光栅视图暂时不可用 ({e.GetType().Name})；已呈现正文内容。";
                            }

                            if (pendingVerifyTask is not null)
                            {
                                (verification, diskSize, diskMtime) = await pendingVerifyTask;
                                pendingVerifyTask = null;
                            }
                            bool verifiedCurrent = verification == SourceVerification.Verified;
                            // 缓存渲染成功的单页文档图片及已校验原图到持久缓存目录，并立即释放临时 media-* 目录避免残留。
                            bool cacheableRaster = allowLiveDocRaster || (verifiedCurrent && source.File.Kind is "image" or "screenshot");
                            if (cacheableRaster && !isFallbackThumbnail && !string.IsNullOrEmpty(raster) && File.Exists(raster))
                            {
                                try
                                {
                                    Directory.CreateDirectory(cacheDir);
                                    string savedDiskPath = Path.Combine(cacheDir, $"{cachePrefix}_of_{totalPages ?? 0}.png");
                                    if (!File.Exists(savedDiskPath))
                                    {
                                        bool moved = false;
                                        try
                                        {
                                            File.Move(raster, savedDiskPath, overwrite: false);
                                            moved = true;
                                        }
                                        catch (IOException) when (File.Exists(savedDiskPath))
                                        {
                                            moved = true;
                                        }
                                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                        {
                                            moved = false;
                                        }

                                        if (!moved && !File.Exists(savedDiskPath))
                                        {
                                            string tmpDiskPath = Path.Combine(cacheDir, $"{cachePrefix}_{Guid.NewGuid():N}.tmp");
                                            try
                                            {
                                                File.Copy(raster, tmpDiskPath, overwrite: true);
                                                try { File.Move(tmpDiskPath, savedDiskPath, overwrite: false); }
                                                catch (IOException) when (File.Exists(savedDiskPath)) { /* concurrent writer committed */ }
                                            }
                                            finally
                                            {
                                                try { if (File.Exists(tmpDiskPath)) File.Delete(tmpDiskPath); } catch { }
                                            }
                                        }
                                    }
                                    if (File.Exists(savedDiskPath))
                                    {
                                        persistentDiskCacheIndex[MakeDiskCacheIndexKey(cacheDir, cachePrefix)] = (savedDiskPath, totalPages);
                                        hydratedDiskCacheDirs.TryAdd(cacheDir, 0);
                                        PutRasterCache(cacheKey, new(savedDiskPath, width, height, notice, DateTime.UtcNow, resolvedPageNumber, totalPages));
                                        raster = savedDiskPath;
                                        if (artifact is not null)
                                        {
                                            await artifact.DisposeAsync().ConfigureAwait(false);
                                            artifact = null;
                                        }
                                        if (Interlocked.CompareExchange(ref pruningDiskCache, 1, 0) == 0)
                                        {
                                            _ = Task.Run(() => { try { PruneDiskCache(cacheDir); } finally { Volatile.Write(ref pruningDiskCache, 0); } });
                                        }
                                    }
                                }
                                catch { /* non-fatal cache persistence */ }
                            }
                        }
                    }
                }
                else if (source.File.Kind is "video" or "audio")
                {
                    notice = source.File.Kind == "video"
                        ? "已载入视频索引画面与字幕片段；点击“打开文件”播放视频。"
                        : "已载入音频索引转录片段；点击“打开文件”播放音频。";
                }
                else if (!isRasterPreviewType)
                {
                    // 针对纯文本、Markdown、HTML、代码文件等，在安全文本扩展名或显式代码视图下读取并智能解码前部文本，避免 GB18030 乱码或原始 HTML CSS 噪声
                    if (allowLivePlainText && pin.Stream is not null && pin.Stream.CanRead)
                    {
                        try
                        {
                            if (!code && docExt is "html" or "htm")
                            {
                                string? rawHtml = await ReadDecodedPreviewTextAsync(pin.Stream, 262144, 131072, token).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(rawHtml))
                                {
                                    string stripped = NormalizeHtmlPreviewText(ContentExtractor.HtmlText(rawHtml));
                                    sourceText = !string.IsNullOrWhiteSpace(stripped)
                                        ? ContentExtractor.Prefix(stripped, 24576)
                                        : ContentExtractor.Prefix(rawHtml, 24576);
                                    notice = !string.IsNullOrWhiteSpace(stripped)
                                        ? "HTML 即时预览（已提取正文）；支持切换渲染视图与选中复制。"
                                        : $"HTML 原文预览（已载入前 {sourceText.Length} 字符）；支持切换渲染视图。";
                                    readPlainTextFromDisk = true;
                                }
                            }
                            else
                            {
                                string? decoded = await ReadDecodedPreviewTextAsync(pin.Stream, 98304, 24576, token).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(decoded))
                                {
                                    sourceText = decoded;
                                    notice = docExt is "md" or "markdown"
                                        ? $"Markdown 即时预览（已载入前 {decoded.Length} 字符）；支持渲染视图与选中复制。"
                                        : $"文本即时预览（已载入前 {decoded.Length} 字符）；支持鼠标选中与复制。";
                                    readPlainTextFromDisk = true;
                                }
                            }
                        }
                        catch { /* fallback to indexed excerpt */ }
                    }
                    if (string.IsNullOrEmpty(notice) || notice == "已就绪，索引文本预览。")
                        notice = "已定位索引上下文片段。点击“打开文件”查看完整内容。";
                }
                if (pendingVerifyTask is not null)
                {
                    (verification, diskSize, diskMtime) = await pendingVerifyTask;
                    pendingVerifyTask = null;
                }
                bool postCurrent = verification == SourceVerification.Verified;
                if (!postCurrent)
                {
                    if (!code) TrySchedulePreviewSelfHeal(source.File.Path);
                    bool livePlainTextShown = allowLivePlainText && readPlainTextFromDisk;
                    staleNotice = source.File.State == "pending"
                        ? (allowLiveDocRaster || livePlainTextShown
                            ? "源文件正在排队更新索引；已为您呈现最新只读预览。"
                            : "源文件正在排队更新索引；精确导航将在同步后恢复。")
                        : verification == SourceVerification.MissingFingerprint
                            ? (allowLiveDocRaster
                                ? "旧索引缺少指纹，已呈现只读页面；后台正在自动补齐指纹以恢复精确导航。"
                                : livePlainTextShown
                                    ? "源文件已加载最新只读预览；后台正在同步索引。"
                                    : "源文件指纹已变更或不匹配。光栅视图与精确导航已停用；请重新索引该文件。")
                            : (allowLiveDocRaster
                                ? "源文件已更新，已呈现最新只读页面；精确导航与 OCR 框将在后台同步索引后恢复。"
                                : livePlainTextShown
                                    ? "源文件已更新，已呈现最新只读预览；后台正在同步索引。"
                                    : "源文件指纹已变更或不匹配。光栅视图与精确导航已停用；请重新索引该文件。");
                    if (!notice.Contains("加密", StringComparison.Ordinal))
                        notice = staleNotice;
                }
            }
            if (pendingVerifyTask is not null)
            {
                (verification, diskSize, diskMtime) = await pendingVerifyTask;
                pendingVerifyTask = null;
            }
            }
            finally
            {
                if (pendingVerifyTask is not null)
                {
                    try { await pendingVerifyTask; } catch { }
                }
            }
            bool current = verification == SourceVerification.Verified;
            token.ThrowIfCancellationRequested();
            bool navigate=current&&source.Anchor?.Location is {} target&&NativeOfficeNavigationRequest.SupportsLocation(source.File.Path,target);
            if(navigate&&source.Anchor?.Location.Type=="slide")notice+=" 定位打开需要 PowerPoint 处于空闲状态。";
            // Pass pin: null so finally disposes SafeFile immediately once raster/text bytes are produced, avoiding blocking FILE_SHARE_DELETE.
            var resolvedAnchor = current ? source.Anchor : source.Anchor is null ? null : source.Anchor with { Regions = [] };
            if (current && pin.Stream is not null)
            {
                try
                {
                    ulong cacheEdgeHash = ComputeEdgeChecksum(pin.Stream);
                    long currentRepoSeq = await TryGetRepoWriteSeqAsync(code, token).ConfigureAwait(false);
                    if (currentRepoSeq >= 0)
                    {
                        if (textCacheKey is not null && readPlainTextFromDisk && !isRasterPreviewType)
                        {
                            PutFastTextPreviewCache(textCacheKey, new FastTextPreviewEntry(
                                source.File.Id, currentRepoSeq, diskSize, diskMtime, cacheEdgeHash,
                                sourceText, notice, DateTime.UtcNow));
                        }
                        else if (fastRasterKey is not null && isRasterPreviewType && !hasFallbackRaster && !string.IsNullOrEmpty(raster) && File.Exists(raster))
                        {
                            PutFastRasterPreviewCache(fastRasterKey, new FastRasterPreviewEntry(
                                source.File.Id, currentRepoSeq, diskSize, diskMtime, cacheEdgeHash,
                                sourceText, resolvedAnchor, raster, width, height, notice, navigate,
                                resolvedPageNumber, totalPages, DateTime.UtcNow));
                        }
                    }
                }
                catch { /* non-fatal fast preview cache population */ }
            }
            var snapshot=new PreviewSnapshot(sourceText,resolvedAnchor,raster,width,height,notice,current,navigate,null,artifact,sourcePreviews,resolvedPageNumber,totalPages);
            sourcePreviews[snapshot.Id]=snapshot;artifact=null;return snapshot;
        }
        finally{try{if(artifact is not null)await artifact.DisposeAsync();}finally{pin?.Dispose();}}
    }

    private static async Task<string?> ReadDecodedPreviewTextAsync(Stream stream, int maxBytes, int maxChars, CancellationToken token)
    {
        stream.Position = 0;
        var buffer = new byte[maxBytes];
        int totalRead = 0;
        while (totalRead < maxBytes)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(totalRead, maxBytes - totalRead), token).ConfigureAwait(false);
            if (n <= 0) break;
            totalRead += n;
        }
        stream.Position = 0;
        if (totalRead == 0) return null;

        ReadOnlySpan<byte> span = buffer.AsSpan(0, totalRead);
        bool eofReached = totalRead < maxBytes;

        // UTF-16 LE / BE BOM
        if (totalRead >= 2 && ((span[0] == 0xFF && span[1] == 0xFE) || (span[0] == 0xFE && span[1] == 0xFF)))
        {
            Encoding utf16 = span[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
            var payload = span[2..];
            int evenLen = payload.Length & ~1;
            string text = utf16.GetString(payload[..evenLen]);
            if (text.Contains('\0')) return null;
            return text.Length > maxChars ? ContentExtractor.Prefix(text, maxChars) : text;
        }

        // UTF-8 BOM
        if (totalRead >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        if (span.Length == 0 || span.Contains((byte)0)) return null;

        string? decoded = TryDecodeWithStrictDecoder(new UTF8Encoding(false, true), span, eofReached);
        if (decoded is null && LegacyText.LooksLikeGb18030(span) && LegacyText.TryGetEncoding(54936, strict: true) is { } gb)
            decoded = TryDecodeWithStrictDecoder(gb, span, eofReached);
        decoded ??= Encoding.Latin1.GetString(span);

        if (decoded.Contains('\0')) return null;
        return decoded.Length > maxChars ? ContentExtractor.Prefix(decoded, maxChars) : decoded;
    }

    private static string? TryDecodeWithStrictDecoder(Encoding encoding, ReadOnlySpan<byte> bytes, bool flush)
    {
        try
        {
            var decoder = encoding.GetDecoder();
            int charCount = decoder.GetCharCount(bytes, flush);
            var chars = new char[charCount];
            int written = decoder.GetChars(bytes, chars, flush);
            return new string(chars, 0, written);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string NormalizeHtmlPreviewText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lines = text.Split('\n');
        var sb = new StringBuilder(Math.Min(text.Length, 32768));
        bool lastBlank = false;
        foreach (var raw in lines)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (!lastBlank && sb.Length > 0)
                {
                    sb.AppendLine();
                    lastBlank = true;
                }
                continue;
            }
            if (sb.Length > 0 && !lastBlank) sb.AppendLine();
            sb.Append(trimmed);
            lastBlank = false;
        }
        return sb.ToString().Trim();
    }
    public async Task<SourceNavigationResult> NavigateSourceAsync(SearchHit hit,bool code=false,CancellationToken cancellationToken=default)
    {
        using var linked = LinkSourceOperationTokens(cancellationToken);
        var token = linked.Token;
        var snapshot=await SourceSnapshotAsync(hit,code,token);
        var location=snapshot.Anchor?.Location??throw new NotSupportedException("No exact indexed location exists for this result.");
        await sourceOperationsGate.WaitAsync(token);
        try
        {
            using var pin=SafeFile.Open(snapshot.File.Path);
            var (verification, _, _) = await VerifySourceAsync(snapshot.File, pin, code, token);
            if (verification != SourceVerification.Verified) throw new InvalidOperationException("Source changed or has no fingerprint; re-index before precise open.");
            using var metadata=JsonDocument.Parse(snapshot.File.Info!);string hash=metadata.RootElement.GetProperty("sourceSha256V1").GetString()!;
            var request=new NativeOfficeNavigationRequest(snapshot.File.Path,hash,location);request.Validate();
            string workspace=Path.Combine(dataDirectory,"source-navigation");Directory.CreateDirectory(workspace);
            await using var client=new NativeMediaProcessClient(new(){HostExecutable=snapshot.Settings.InferenceExecutable??Path.Combine(applicationDirectory,"inference","WinSight.InferenceHost.exe"),WorkspaceRoot=workspace});
            var result=await client.NavigateOfficeAsync(request,token);
            frecencyStore.RecordInteraction(snapshot.File.Path, null, 1.0);
            return new(true,"Opened a new read-only Office view at "+result.Target+". The window now belongs to you."+(result.CleanupWarning is null?"":" "+result.CleanupWarning),result.ProcessId);
        }
        finally{sourceOperationsGate.Release();}
    }

    private static async Task<NativeRasterPreviewLease?> TryExtractOoxmlThumbnailAsync(
        string filePath, string workspace, PreviewServerClient client, CancellationToken token)
    {
        const long MaxThumbnailBytes = 16L * 1024 * 1024;
        string? extracted = null;
        try
        {
            using (var zip = ZipFile.OpenRead(filePath))
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "docProps/thumbnail.jpeg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.FullName, "docProps/thumbnail.jpg", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.FullName, "docProps/thumbnail.png", StringComparison.OrdinalIgnoreCase));
                if (entry is null || entry.Length <= 0 || entry.Length > MaxThumbnailBytes) return null;
                var ext = Path.GetExtension(entry.FullName).ToLowerInvariant();
                extracted = Path.Combine(workspace, $"ooxml-thumb-{Guid.NewGuid():N}{ext}");
                long totalRead = 0;
                bool exceeded = false;
                await using (var entryStream = entry.Open())
                await using (var outStream = new FileStream(extracted, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await entryStream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        totalRead += read;
                        if (totalRead > MaxThumbnailBytes)
                        {
                            exceeded = true;
                            break;
                        }
                        await outStream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
                if (exceeded || totalRead == 0)
                {
                    try { File.Delete(extracted); } catch { }
                    return null;
                }
            }
            if (extracted is not null && File.Exists(extracted))
            {
                return await client.RenderRasterPreviewAsync(new(extracted), token).ConfigureAwait(false);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (extracted is not null)
            {
                try { if (File.Exists(extracted)) File.Delete(extracted); } catch { }
            }
        }
    }

    private async Task StopSourceOperationsAsync()
    {
        var oldStop = Interlocked.Exchange(ref sourceOperationsStop, new());
        oldStop.Cancel();
        CancelPendingPrefetches();
        var pendingPrefetches = activePrefetches.Values.ToArray();
        if (pendingPrefetches.Length > 0)
        {
            try { await Task.WhenAll(pendingPrefetches).ConfigureAwait(false); }
            catch { /* best-effort prefetch drain */ }
        }
        await sourceOperationsGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach(var preview in sourcePreviews.Values) await preview.DisposeAsync().ConfigureAwait(false);
            RasterLruCache.Clear();
            FastTextPreviewCache.Clear();
            FastRasterPreviewCache.Clear();
            VerifiedSourceFingerprints.Clear();
            persistentDiskCacheIndex.Clear();
            hydratedDiskCacheDirs.Clear();
            PreviewServerClient? serverToDispose;
            lock (previewServerLock)
            {
                serverToDispose = previewServer;
                previewServer = null;
                previewServerHost = null;
            }
            if (serverToDispose is not null)
            {
                await serverToDispose.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            sourceOperationsGate.Release();
            oldStop.Dispose();
        }
    }
    private sealed class PreviewSnapshot(string excerpt,SourceAnchor? source,string? raster,int width,int height,string notice,bool current,bool navigate,SafeFile? pin,IAsyncDisposable? artifact,ConcurrentDictionary<Guid,PreviewSnapshot> owners,int pageNumber = 1,int? totalPages = null):ISourcePreview
    {
        internal Guid Id{get;}=Guid.NewGuid();private readonly object gate=new();private Task? disposal;
        public string Excerpt=>excerpt;public SourceAnchor? Source=>source;public string? RasterPath=>raster;public int PixelWidth=>width;public int PixelHeight=>height;public string Notice=>notice;public bool SourceCurrent=>current;public bool CanNavigate=>navigate;public int PageNumber=>pageNumber;public int? TotalPages=>totalPages;
        public ValueTask DisposeAsync(){lock(gate){disposal??=DisposeCore();return new(disposal);}}
        private async Task DisposeCore(){try{if(artifact is not null)await artifact.DisposeAsync();}finally{pin?.Dispose();owners.TryRemove(Id,out _);}}
    }
}

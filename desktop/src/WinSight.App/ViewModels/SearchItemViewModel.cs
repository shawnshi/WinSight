using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using WinSight.App.Services;
using WinSight.Core;

namespace WinSight.App.ViewModels;

public sealed class SearchItemViewModel : ObservableObject
{
    private static readonly Windows.UI.ViewManagement.AccessibilitySettings Accessibility = new();
    private static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();
    private static readonly SemaphoreSlim FastThumbnailGate = new(8);
    private static readonly SemaphoreSlim ShellCacheGate = new(8);
    private static readonly SemaphoreSlim ShellExtractGate = new(4);
    private const int ShellExtractTimeoutMs = 1500;
    private const int CancelGracePeriodMs = 150;
    private static readonly HashSet<string> NonVisualExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf",
        ".log", ".csv", ".tsv", ".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".rs", ".go", ".java",
        ".c", ".cpp", ".h", ".hpp", ".sql", ".ps1", ".sh", ".bat", ".cmd", ".css", ".scss", ".html", ".htm",
        ".zip", ".7z", ".rar", ".gz", ".tar", ".dll", ".exe", ".pdb", ".sqlite", ".db"
    };
    private static readonly HashSet<string> DirectRasterExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff"
    };
    private static readonly HashSet<string> OoxmlThumbnailLikelyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pptx"
    };
    private static readonly HashSet<string> OoxmlThumbnailFallbackExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx"
    };
    private static readonly object ThumbnailCacheSync = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, byte[]? Bytes)>> ThumbnailCacheMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, byte[]? Bytes)> ThumbnailCacheLru = new();
    private static long thumbnailCacheBytes;
    private const int MaxThumbnailCacheEntries = 384;
    private const long MaxThumbnailCacheBytes = 3L * 1024 * 1024;
    private const int MaxCachedThumbnailBytes = ThumbnailDiskCache.DefaultMaxBytes;

    internal static void ClearThumbnailCache()
    {
        lock (ThumbnailCacheSync)
        {
            ThumbnailCacheMap.Clear();
            ThumbnailCacheLru.Clear();
            thumbnailCacheBytes = 0;
        }
    }
    private FrameworkElement? themeAnchor;
    private ImageSource? thumbnail;
    private volatile bool thumbnailRequested;
    private int cancelGeneration;
    private CancellationTokenSource? thumbnailCts;
    private string? highlightQuery;

    public string? HighlightQuery
    {
        get => highlightQuery;
        internal set => SetProperty(ref highlightQuery, value);
    }

    public void AttachThemeAnchor(FrameworkElement? anchor)
    {
        if (ReferenceEquals(themeAnchor, anchor)) return;
        themeAnchor = anchor;
        RefreshThemeBrushes();
    }

    public void RefreshThemeBrushes()
    {
        OnPropertyChanged(nameof(IconForegroundBrush));
        OnPropertyChanged(nameof(IconBackgroundBrush));
    }


    public SearchHit Hit { get; }
    public string Path => Hit.Path;
    public string FileName { get; }
    public string DirectoryPath { get; }
    public string Kind => Hit.Kind;
    public double Score => Hit.Score;
    public string MatchType => Hit.MatchType;
    public string? Excerpt => Hit.Excerpt;
    public double? Location => Hit.Location;
    public double? LocationEnd => Hit.LocationEnd;
    public string? SegmentKind => Hit.SegmentKind;

    public Visibility ExcerptVisibility =>
        string.IsNullOrWhiteSpace(Excerpt) ? Visibility.Collapsed : Visibility.Visible;

    public string ScoreDisplay => $"排序分 {Score:0.000}";
    public string ScorePercentage => Score >= 0 ? $"{(int)Math.Round(Math.Clamp(Score, 0, 1) * 100)}%" : string.Empty;

    public string CompactBadgeText
    {
        get
        {
            if (Hit.Source is { } source)
            {
                var loc = source.Location;
                if (loc.Type == "pdf-page" && loc.Page.HasValue) return $"p. {loc.Page.Value}";
                if (loc.Type == "slide" && loc.Page.HasValue) return $"p. {loc.Page.Value}";
                if (loc.Type == "sheet" && !string.IsNullOrEmpty(loc.Range)) return loc.Range;
                if (loc.Type == "paragraph" && loc.Paragraph.HasValue) return $"¶ {loc.Paragraph.Value}";
            }
            if (Location is null) return string.Empty;
            if (string.Equals(Kind, "audio", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "video", StringComparison.OrdinalIgnoreCase))
            {
                var ts = TimeSpan.FromSeconds(Location.Value);
                return ts.Hours > 0 ? $"{ts:h\\:mm\\:ss}" : $"{ts:m\\:ss}";
            }
            if (string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase))
            {
                return LocationEnd is > 0 && LocationEnd != Location
                    ? $"L{(int)Location.Value}–{(int)LocationEnd.Value}"
                    : $"L{(int)Location.Value}";
            }
            if (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "document", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "doc", StringComparison.OrdinalIgnoreCase))
            {
                return $"p. {(int)Location.Value}";
            }
            return $"{Location.Value:F0}";
        }
    }

    public Visibility HasLocationBadge =>
        string.IsNullOrWhiteSpace(CompactBadgeText) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Last two folder names, so same-named files from different projects stay distinguishable in a narrow row.</summary>
    public string ParentFolderLabel
    {
        get
        {
            if (string.IsNullOrEmpty(DirectoryPath)) return string.Empty;
            var parts = DirectoryPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length switch
            {
                0 => DirectoryPath,
                1 => parts[0],
                _ => parts[^2] + " › " + parts[^1]
            };
        }
    }

    /// <summary>Type, modified date and size on one short line (date only, so it is not clipped in the list).</summary>
    public string ListMetaCompact
    {
        get
        {
            if (IsFolder)
            {
                var date = ResolveModifiedTime()?.ToString("yyyy-MM-dd");
                return string.IsNullOrEmpty(date) ? "文件夹" : $"文件夹 · {date}";
            }
            var ext = System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) ext = Kind.ToUpperInvariant();
            var parts = new List<string> { ext };
            if (Hit.ModifiedTime is > 0)
                parts.Add(DateTimeOffset.FromUnixTimeMilliseconds((long)(Hit.ModifiedTime.Value * 1000)).LocalDateTime.ToString("yyyy-MM-dd"));
            if (Hit.FileSize is { } bytes)
                parts.Add(FormatByteSize(bytes));
            return string.Join(" · ", parts);
        }
    }

    private DateTime? ResolveModifiedTime()
    {
        if (Hit.ModifiedTime is > 0)
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(Hit.ModifiedTime.Value * 1000)).LocalDateTime;
        try
        {
            if (IsFolder)
            {
                var di = new System.IO.DirectoryInfo(Path);
                return di.Exists ? di.LastWriteTime : null;
            }
            var fi = new System.IO.FileInfo(Path);
            return fi.Exists ? fi.LastWriteTime : null;
        }
        catch { return null; }
    }

    private long? ResolveFileSize()
    {
        if (IsFolder) return null;
        if (Hit.FileSize is { } bytes) return bytes;
        try
        {
            var fi = new System.IO.FileInfo(Path);
            return fi.Exists ? fi.Length : null;
        }
        catch { return null; }
    }

    private static string FormatByteSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B"
    };

    public string LastModifiedDisplay => ResolveModifiedTime()?.ToString("yyyy/MM/dd HH:mm") ?? "—";
    public string FileSizeDisplay => ResolveFileSize() is { } bytes ? FormatByteSize(bytes) : "—";
    public string FullLocationPath => IsFolder ? Path : DirectoryPath;

    public string FriendlyKindLabel
    {
        get
        {
            if (IsFolder) return "文件夹";
            var ext = System.IO.Path.GetExtension(Path).TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "docx" or "doc" => "Microsoft Word 文档",
                "xlsx" or "xls" => "Microsoft Excel 工作表",
                "pptx" or "ppt" => "Microsoft PowerPoint 演示文稿",
                "pdf" => "PDF 文档",
                "csv" or "tsv" => "表格数据文件",
                "md" or "markdown" => "Markdown 文档",
                "txt" or "log" => "文本文档",
                _ => Kind.ToLowerInvariant() switch
                {
                    "code" => string.IsNullOrEmpty(ext) ? "代码文件" : $"{ext.ToUpperInvariant()} 代码文件",
                    "image" => "图片文件",
                    "screenshot" => "屏幕截图",
                    "video" => "视频文件",
                    "audio" => "音频文件",
                    _ => string.IsNullOrEmpty(ext) ? "文件" : $"{ext.ToUpperInvariant()} 文件"
                }
            };
        }
    }

    public string ListAutomationName =>
        (IsSecondary ? $"{FileName} 的另一处命中，{MatchRationale}" : $"{FileName}，{ParentFolderLabel}，{MatchRationale}")
        + (ScorePercentage.Length > 0 ? $"，相关度 {ScorePercentage}" : "")
        + (GroupToggleVisibility == Visibility.Visible ? (groupExpanded ? "，已展开其他命中，按左方向键收起" : $"，另有 {MoreHits.Count} 处命中，按右方向键展开") : "");

    public ImageSource? ThumbnailSource
    {
        get => thumbnail;
        private set
        {
            thumbnail = value;
            OnPropertyChanged(nameof(ThumbnailSource));
            OnPropertyChanged(nameof(ThumbnailVisibility));
            OnPropertyChanged(nameof(BadgeVisibility));
        }
    }

    public Visibility ThumbnailVisibility => thumbnail is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BadgeVisibility => thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

    private string BuildThumbnailCacheKey() =>
        string.Create(CultureInfo.InvariantCulture,
            $"{Path}|{Hit.FileSize ?? -1}|{(Hit.ModifiedTime.HasValue ? Hit.ModifiedTime.Value.ToString("F3", CultureInfo.InvariantCulture) : "")}|thumb96v2");

    private static bool TryGetCachedThumbnail(string key, out byte[]? bytes)
    {
        lock (ThumbnailCacheSync)
        {
            if (ThumbnailCacheMap.TryGetValue(key, out var node))
            {
                ThumbnailCacheLru.Remove(node);
                ThumbnailCacheLru.AddFirst(node);
                bytes = node.Value.Bytes;
                return true;
            }
        }
        bytes = null;
        return false;
    }

    private static void PutCachedThumbnail(string key, byte[]? bytes)
    {
        if (bytes is not null && bytes.Length > MaxCachedThumbnailBytes) return;
        long incomingBytes = bytes?.LongLength ?? 0L;
        lock (ThumbnailCacheSync)
        {
            if (ThumbnailCacheMap.TryGetValue(key, out var existing))
            {
                long oldBytes = existing.Value.Bytes?.LongLength ?? 0L;
                thumbnailCacheBytes = Math.Max(0L, thumbnailCacheBytes - oldBytes + incomingBytes);
                ThumbnailCacheLru.Remove(existing);
                existing.Value = (key, bytes);
                ThumbnailCacheLru.AddFirst(existing);
            }
            else
            {
                var node = ThumbnailCacheLru.AddFirst((key, bytes));
                ThumbnailCacheMap[key] = node;
                thumbnailCacheBytes += incomingBytes;
            }
            while ((ThumbnailCacheLru.Count > MaxThumbnailCacheEntries || thumbnailCacheBytes > MaxThumbnailCacheBytes)
                && ThumbnailCacheLru.Last is { } tail)
            {
                long tailBytes = tail.Value.Bytes?.LongLength ?? 0L;
                thumbnailCacheBytes = Math.Max(0L, thumbnailCacheBytes - tailBytes);
                ThumbnailCacheLru.RemoveLast();
                ThumbnailCacheMap.Remove(tail.Value.Key);
            }
        }
    }

    private static async Task<byte[]?> TryDownscaleImageStreamToThumbnailAsync(IRandomAccessStream ras, string extension, long? sourceByteLength, CancellationToken token)
    {
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(token).ConfigureAwait(false);
            uint width = decoder.PixelWidth;
            uint height = decoder.PixelHeight;
            if (width == 0 || height == 0) return null;
            if (width <= 96 && height <= 96 && sourceByteLength is > 0 and <= 24 * 1024)
            {
                ras.Seek(0);
                var raw = new byte[(int)sourceByteLength.Value];
                using var netStream = ras.AsStreamForRead();
                int total = 0;
                while (total < raw.Length)
                {
                    int n = await netStream.ReadAsync(raw.AsMemory(total, raw.Length - total), token).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                }
                return total > 0 ? (total == raw.Length ? raw : raw[..total]) : null;
            }

            double scale = 96.0 / Math.Max(width, height);
            uint scaledW = Math.Max(1U, (uint)Math.Round(width * scale));
            uint scaledH = Math.Max(1U, (uint)Math.Round(height * scale));
            bool swapped = decoder.OrientedPixelWidth != decoder.PixelWidth;
            uint finalW = swapped ? scaledH : scaledW;
            uint finalH = swapped ? scaledW : scaledH;

            bool keepAlpha = decoder.BitmapAlphaMode != BitmapAlphaMode.Ignore
                && (extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase));
            BitmapAlphaMode targetAlpha = keepAlpha ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore;
            var transform = new BitmapTransform
            {
                ScaledWidth = scaledW,
                ScaledHeight = scaledH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                targetAlpha,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
            byte[] pixels = pixelData.DetachPixelData();
            if (pixels.Length == 0) return null;

            using var outMem = new InMemoryRandomAccessStream();
            BitmapEncoder encoder;
            if (keepAlpha)
            {
                encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outMem).AsTask(token).ConfigureAwait(false);
            }
            else
            {
                var props = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(0.82f, Windows.Foundation.PropertyType.Single) }
                };
                try
                {
                    encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outMem, props).AsTask(token).ConfigureAwait(false);
                }
                catch
                {
                    outMem.Size = 0;
                    encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outMem).AsTask(token).ConfigureAwait(false);
                }
            }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, targetAlpha, finalW, finalH, 96, 96, pixels);
            await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
            if (outMem.Size == 0 || outMem.Size > MaxCachedThumbnailBytes) return null;

            outMem.Seek(0);
            var encoded = new byte[(int)outMem.Size];
            using var readBack = outMem.AsStreamForRead();
            int readTotal = 0;
            while (readTotal < encoded.Length)
            {
                int n = await readBack.ReadAsync(encoded.AsMemory(readTotal, encoded.Length - readTotal), token).ConfigureAwait(false);
                if (n == 0) break;
                readTotal += n;
            }
            return readTotal == encoded.Length ? encoded : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryDownscaleBytesToThumbnailAsync(byte[] sourceBytes, string extension, CancellationToken token)
    {
        if (sourceBytes.Length == 0) return null;
        using var mem = new InMemoryRandomAccessStream();
        await mem.WriteAsync(sourceBytes.AsBuffer()).AsTask(token).ConfigureAwait(false);
        mem.Seek(0);
        return await TryDownscaleImageStreamToThumbnailAsync(mem, extension, sourceBytes.Length, token).ConfigureAwait(false);
    }

    private static async Task<(byte[]? Bytes, bool OversizedFallback)> TryCreateDirectRasterThumbnailAsync(string path, string extension, CancellationToken token)
    {
        const long MaxStreamedRasterBytes = 25L * 1024 * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan | FileOptions.Asynchronous);
        long len = fs.Length;
        if (len <= 0 || len > MaxStreamedRasterBytes) return (null, false);
        using IRandomAccessStream ras = fs.AsRandomAccessStream();
        var scaled = await TryDownscaleImageStreamToThumbnailAsync(ras, extension, len, token).ConfigureAwait(false);
        if (scaled is not null)
            return (scaled, false);

        if (len > 256 * 1024)
            return (null, true);

        fs.Position = 0;
        var buf = new byte[(int)len];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await fs.ReadAsync(buf.AsMemory(total, buf.Length - total), token).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return (total == buf.Length ? buf : buf[..total], false);
    }

    private static byte[]? TryReadOoxmlThumbnailBytes(string path)
    {
        const long MaxOoxmlThumbnailBytes = 512 * 1024;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "docProps/thumbnail.jpeg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.FullName, "docProps/thumbnail.jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.FullName, "docProps/thumbnail.png", StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.Length is <= 0 or > MaxOoxmlThumbnailBytes) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, MaxOoxmlThumbnailBytes));
            var buffer = new byte[16384];
            int total = 0;
            int read;
            while ((read = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > MaxOoxmlThumbnailBytes) return null;
                ms.Write(buffer, 0, read);
            }
            return total > 0 ? ms.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryReadShellThumbnailBytesAsync(StorageFile file, ThumbnailOptions options, CancellationToken token)
    {
        const long MaxShellBytes = 2L * 1024 * 1024;
        using var shell = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 96, options).AsTask(token);
        if (shell is null || shell.Type != ThumbnailType.Image || shell.Size == 0 || shell.Size > MaxShellBytes)
            return null;
        using var stream = shell.AsStreamForRead();
        using var ms = new MemoryStream((int)Math.Min(shell.Size, MaxShellBytes));
        await stream.CopyToAsync(ms, token);
        return ms.Length > 0 ? ms.ToArray() : null;
    }

    /// <summary>
    /// Loads the visual thumbnail for a realized row using in-memory LRU cache, persistent disk cache, direct raster/OOXML fast paths,
    /// and a separated two-phase Windows Shell lookup (cached-only fast check including cloud placeholders, before bounded out-of-proc extraction).
    /// </summary>
    public async Task EnsureThumbnailAsync()
    {
        Interlocked.Increment(ref cancelGeneration);
        if (thumbnailRequested || thumbnail is not null || IsSecondary || IsFolder) return;
        string ext = System.IO.Path.GetExtension(Path);
        if (NonVisualExtensions.Contains(ext)) return;

        thumbnailRequested = true;
        using var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref thumbnailCts, cts);
        if (previous is not null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }
        var token = cts.Token;
        string cacheKey = BuildThumbnailCacheKey();
        try
        {
            if (TryGetCachedThumbnail(cacheKey, out var cachedBytes))
            {
                if (cachedBytes is null || token.IsCancellationRequested) return;
                await SetThumbnailFromBytesAsync(cachedBytes, token);
                return;
            }

            byte[]? bytes = null;
            bool streamOversizedImage = false;
            bool isCloudPlaceholder = false;
            bool fromDiskCache = false;
            StorageFile? shellFile = null;

            await FastThumbnailGate.WaitAsync(token);
            try
            {
                (bytes, isCloudPlaceholder, streamOversizedImage, fromDiskCache) = await Task.Run(async () =>
                {
                    token.ThrowIfCancellationRequested();
                    if (ThumbnailDiskCache.Default.TryGet(cacheKey, out var diskBytes))
                        return (diskBytes, false, false, true);

                    var attributes = System.IO.File.GetAttributes(Path);
                    const int cloud = 0x1000 | 0x40000 | 0x400000; // FILE_ATTRIBUTE_OFFLINE | RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS
                    bool cloudPlaceholder = ((int)attributes & cloud) != 0;
                    if (cloudPlaceholder) return ((byte[]?)null, true, false, false);

                    if (DirectRasterExtensions.Contains(ext))
                    {
                        var (raster, oversized) = await TryCreateDirectRasterThumbnailAsync(Path, ext, token).ConfigureAwait(false);
                        return (raster, false, oversized, false);
                    }
                    if (OoxmlThumbnailLikelyExtensions.Contains(ext))
                    {
                        var ooxmlBytes = TryReadOoxmlThumbnailBytes(Path);
                        if (ooxmlBytes is not null) return (ooxmlBytes, false, false, false);
                    }
                    return ((byte[]?)null, false, false, false);
                }, token);
            }
            finally { FastThumbnailGate.Release(); }

            if (streamOversizedImage && !token.IsCancellationRequested)
            {
                var bitmap = new BitmapImage { DecodePixelWidth = 96, DecodePixelType = DecodePixelType.Logical };
                await using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
                using IRandomAccessStream stream = fs.AsRandomAccessStream();
                await bitmap.SetSourceAsync(stream).AsTask(token);
                if (!token.IsCancellationRequested) ThumbnailSource = bitmap;
                return;
            }

            if (bytes is null && !DirectRasterExtensions.Contains(ext) && !token.IsCancellationRequested)
            {
                await ShellCacheGate.WaitAsync(token);
                try
                {
                    shellFile = await StorageFile.GetFileFromPathAsync(Path).AsTask(token);
                    bytes = await TryReadShellThumbnailBytesAsync(shellFile, ThumbnailOptions.ReturnOnlyIfCached, token);
                }
                finally { ShellCacheGate.Release(); }
            }

            const long MaxOoxmlFallbackFileBytes = 32L * 1024 * 1024;
            if (bytes is null && !isCloudPlaceholder && OoxmlThumbnailFallbackExtensions.Contains(ext)
                && (Hit.FileSize is null or <= MaxOoxmlFallbackFileBytes) && !token.IsCancellationRequested)
            {
                await FastThumbnailGate.WaitAsync(token);
                try
                {
                    bytes = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        return TryReadOoxmlThumbnailBytes(Path);
                    }, token);
                }
                finally { FastThumbnailGate.Release(); }
            }

            if (bytes is null && !isCloudPlaceholder && shellFile is not null && !token.IsCancellationRequested)
            {
                await ShellExtractGate.WaitAsync(token);
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(ShellExtractTimeoutMs);
                    try
                    {
                        bytes = await TryReadShellThumbnailBytesAsync(shellFile, ThumbnailOptions.UseCurrentScale, timeoutCts.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                    {
                        return;
                    }
                }
                finally { ShellExtractGate.Release(); }
                if (bytes is null && !token.IsCancellationRequested)
                {
                    PutCachedThumbnail(cacheKey, null);
                    return;
                }
            }

            if (bytes is null || token.IsCancellationRequested) return;
            if (!fromDiskCache && bytes.Length > 24 * 1024 && !DirectRasterExtensions.Contains(ext))
            {
                var shrunk = await TryDownscaleBytesToThumbnailAsync(bytes, ext, token);
                if (shrunk is not null)
                    bytes = shrunk;
            }
            if (token.IsCancellationRequested) return;
            PutCachedThumbnail(cacheKey, bytes);
            if (!fromDiskCache && bytes.Length <= MaxCachedThumbnailBytes)
                _ = Task.Run(() => ThumbnailDiskCache.Default.TryPut(cacheKey, bytes));
            await SetThumbnailFromBytesAsync(bytes, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* a missing or unreadable file simply keeps the type badge */ }
        finally
        {
            Interlocked.CompareExchange(ref thumbnailCts, null, cts);
        }
    }

    private async Task SetThumbnailFromBytesAsync(byte[] bytes, CancellationToken token)
    {
        using var mem = new InMemoryRandomAccessStream();
        await mem.WriteAsync(bytes.AsBuffer()).AsTask(token);
        mem.Seek(0);
        if (token.IsCancellationRequested) return;
        var bitmap = new BitmapImage { DecodePixelWidth = 96, DecodePixelType = DecodePixelType.Logical };
        await bitmap.SetSourceAsync(mem).AsTask(token);
        if (!token.IsCancellationRequested) ThumbnailSource = bitmap;
    }

    /// <summary>Called when the row container is recycled; debounced so transient reloads/group replacements do not abort in-flight work.</summary>
    public void CancelThumbnail()
    {
        int generation = Interlocked.Increment(ref cancelGeneration);
        if (thumbnail is not null || !thumbnailRequested) return;
        _ = CancelAfterGraceAsync(generation);
    }

    private async Task CancelAfterGraceAsync(int generation)
    {
        await Task.Delay(CancelGracePeriodMs);
        if (Volatile.Read(ref cancelGeneration) != generation || thumbnail is not null) return;
        var cts = Interlocked.Exchange(ref thumbnailCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        thumbnailRequested = false;
    }

    public string FriendlyDirectoryPath
    {
        get
        {
            if (string.IsNullOrEmpty(DirectoryPath)) return "";
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var normalized = DirectoryPath.Replace('\\', '/');
            if (!string.IsNullOrEmpty(userProfile))
            {
                var normProfile = userProfile.Replace('\\', '/');
                if (normalized.StartsWith(normProfile, StringComparison.OrdinalIgnoreCase))
                    return "~" + normalized[normProfile.Length..];
            }
            return normalized;
        }
    }

    public string RowSubtitleCompact
    {
        get
        {
            var folder = ParentFolderLabel;
            if (!string.IsNullOrWhiteSpace(Excerpt))
            {
                var single = Excerpt.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
                if (single.Length > 48) single = single[..46] + "…";
                return string.IsNullOrEmpty(folder) ? single : $"{folder} · {single}";
            }
            return string.IsNullOrEmpty(folder) ? FriendlyKindLabel : folder;
        }
    }

    public string ProvenanceBadgeText
    {
        get
        {
            if (Hit.Provenance is not { Hop: >= 2 } p) return string.Empty;
            string viaName = System.IO.Path.GetFileName(p.ViaPath);
            return string.IsNullOrEmpty(viaName)
                ? $"经由 {p.BridgeTerm}"
                : $"经由 {viaName} · {p.BridgeTerm}";
        }
    }

    public string SubtitleText
    {
        get
        {
            string baseText;
            if (!string.IsNullOrWhiteSpace(Excerpt))
            {
                var single = Excerpt.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
                baseText = single.Length > 90 ? "..." + single[..87] + "..." : single;
            }
            else
            {
                baseText = FriendlyDirectoryPath;
            }
            var prov = ProvenanceBadgeText;
            return prov.Length > 0 ? $"[{prov}] {baseText}" : baseText;
        }
    }

    public string ListItemMetadataLine
    {
        get
        {
            if (IsFolder) return ListMetaCompact;
            var ext = System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) ext = Kind.ToUpperInvariant();
            var mtime = ResolveModifiedTime();
            var bytes = ResolveFileSize();
            if (bytes is not null && mtime is not null)
                return $"{ext} · {mtime.Value:yyyy-MM-dd HH:mm} · {FormatByteSize(bytes.Value)}";
            return ext;
        }
    }

    public string CompactMoreCountText => MoreHits.Count > 0 ? $"+{MoreHits.Count}" : string.Empty;
    public Visibility HasMoreHitsVisibility => !IsSecondary && MoreHits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string FileMetadataLine
    {
        get
        {
            var baseMeta = ListItemMetadataLine;
            var loc = LocationDisplay;
            return string.IsNullOrEmpty(loc) ? baseMeta : $"{baseMeta} · {loc}";
        }
    }

    public string PrimaryOpenLabel
    {
        get
        {
            if (IsFolder) return "打开文件夹";
            if (Hit.Source is { } source)
            {
                var loc = source.Location;
                if (loc.Type == "pdf-page" && loc.Page.HasValue) return $"打开第 {loc.Page.Value} 页";
                if (loc.Type == "slide" && loc.Page.HasValue) return $"打开幻灯片 {loc.Page.Value}";
            }
            if (string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase) && Location is not null)
                return $"打开第 {(int)Location.Value} 行";
            if ((string.Equals(Kind, "video", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Kind, "audio", StringComparison.OrdinalIgnoreCase)) && Location is not null)
            {
                var ts = TimeSpan.FromSeconds(Location.Value);
                string timeStr = ts.Hours > 0 ? $"{ts:h\\:mm\\:ss}" : $"{ts:m\\:ss}";
                return $"从 {timeStr} 播放";
            }
            if (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) && Location is not null)
                return $"打开第 {(int)Location.Value} 页";
            return "打开文件";
        }
    }

    public string CanvasExcerptText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Excerpt)) return Excerpt.Trim();

            string previewHint;
            if (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "presentation", StringComparison.OrdinalIgnoreCase) ||
                Path.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase) ||
                Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                previewHint = "\n\n提示：本次命中来自文件名或元数据。按空格键可打开页面图与 OCR 文字行。";
            }
            else
            {
                previewHint = "\n\n提示：本次命中来自文件名或元数据。按回车键可直接打开定位到对应位置。";
            }

            return $"[{FileName}]\n\n• 匹配依据: {MatchRationale}\n• 文件属性: {ListItemMetadataLine}\n• 所在目录: {DirectoryPath}{previewHint}";
        }
    }

    public string PreviewButtonLabel =>
        (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(Kind, "presentation", StringComparison.OrdinalIgnoreCase) ||
         Path.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase) ||
         Path.EndsWith(".ppt", StringComparison.OrdinalIgnoreCase) ||
         Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            ? "页图预览"
            : "详情预览";

    public string PreviewButtonToolTip =>
        (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(Kind, "presentation", StringComparison.OrdinalIgnoreCase) ||
         Path.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase) ||
         Path.EndsWith(".ppt", StringComparison.OrdinalIgnoreCase) ||
         Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            ? "页图与 OCR 详情 (Space)"
            : "查看文档详情与定位 (Space)";

    public Visibility IsImageVisibility =>
        (string.Equals(Kind, "image", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(Kind, "screenshot", StringComparison.OrdinalIgnoreCase))
            ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsCodeVisibility =>
        string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IsDocumentVisibility =>
        !string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Kind, "image", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(Kind, "screenshot", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;

    public string OpenActionVerb
    {
        get
        {
            if (Hit.Source is { } source)
            {
                var loc = source.Location;
                if (loc.Type == "pdf-page" && loc.Page.HasValue) return $"在阅读器中打开第 {loc.Page.Value} 页";
                if (loc.Type == "slide" && loc.Page.HasValue) return $"在演示中定位第 {loc.Page.Value} 张幻灯片";
            }
            if (string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase) && Location is not null)
                return $"在代码编辑器中打开第 {(int)Location.Value} 行";
            if ((string.Equals(Kind, "video", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Kind, "audio", StringComparison.OrdinalIgnoreCase)) && Location is not null)
            {
                var ts = TimeSpan.FromSeconds(Location.Value);
                string timeStr = ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
                return $"从 {timeStr} 处开始播放";
            }
            if (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) && Location is not null)
                return $"打开至第 {(int)Location.Value} 页";
            return "打开此文件";
        }
    }

    public string MatchRationale
    {
        get
        {
            if (IsFolder) return "文件夹名称匹配";
            if (Hit.Source is { } source)
            {
                var loc = source.Location;
                if (loc.Type == "pdf-page" && loc.Page.HasValue) return $"第 {loc.Page.Value} 页内容匹配";
                if (loc.Type == "slide" && loc.Page.HasValue) return $"幻灯片 {loc.Page.Value} 匹配" + (source.Channel == "notes" ? " (演讲备注)" : "");
                if (loc.Type == "sheet") return $"工作表 '{loc.Sheet}' 单元格匹配";
                if (loc.Type == "paragraph") return $"段落 {loc.Paragraph} 正文匹配";
            }
            if (string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase))
            {
                if (Location is not null) return $"第 {(int)Location.Value} 行代码定义/引用";
                return "代码全文检索匹配";
            }
            if (string.Equals(Kind, "video", StringComparison.OrdinalIgnoreCase))
            {
                if (Location is not null)
                {
                    var ts = TimeSpan.FromSeconds(Location.Value);
                    string t = ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
                    return $"匹配视频画面于 {t}";
                }
                return "视频内容检索匹配";
            }
            if (string.Equals(Kind, "audio", StringComparison.OrdinalIgnoreCase))
            {
                if (Location is not null)
                {
                    var ts = TimeSpan.FromSeconds(Location.Value);
                    string t = ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
                    return $"匹配语音片段于 {t}";
                }
                return "音频内容检索匹配";
            }
            if (string.Equals(Kind, "image", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "screenshot", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(MatchType, "ocr", StringComparison.OrdinalIgnoreCase))
                    return "图片文字 (OCR) 识别命中";
                return "视觉图像多模态语义匹配";
            }
            if (Location is not null) return $"第 {(int)Location.Value} 页匹配";
            if (string.Equals(MatchType, "exact", StringComparison.OrdinalIgnoreCase))
                return "包含完整精确关键词/单号";
            if (string.Equals(MatchType, "keyword", StringComparison.OrdinalIgnoreCase))
                return "中文/关键词倒排索引命中";
            if (string.Equals(MatchType, "semantic", StringComparison.OrdinalIgnoreCase))
                return "多模态语义向量理解匹配";
            return "相关上下文检索命中";
        }
    }

    public string RationaleIconGlyph => Kind.ToLowerInvariant() switch
    {
        "folder" => "\uE8B7",
        "code" => "\uE943",
        "video" => "\uE714",
        "audio" => "\uE8D6",
        "picture" or "image" or "screenshot" => "\uEB9F",
        "pdf" or "document" or "doc" => "\uE8A5",
        _ => MatchType switch
        {
            "exact" => "\uE734",
            "semantic" => "\uE946",
            _ => "\uE8EC"
        }
    };
    public string LocationDisplay
    {
        get
        {
            if (Hit.Source is { } source)
            {
                var value = source.Location;
                if (value.Type == "sheet") return $"'{value.Sheet?.Replace("'", "''", StringComparison.Ordinal)}'!{value.Range}";
                if (value.Type == "slide") return $"幻灯片 {value.Page}" + (source.Channel == "notes" ? " · 演讲者备注" : "");
                if (value.Type == "paragraph") return $"段落 {value.Paragraph}" + (value.Part == "body" ? "" : $" · {value.Part}");
                if (value.Type == "pdf-page") return $"第 {value.Page} 页";
            }
            if (Location is null) return string.Empty;
            if (string.Equals(Kind, "audio", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "video", StringComparison.OrdinalIgnoreCase))
            {
                var ts = TimeSpan.FromSeconds(Location.Value);
                return ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
            }
            if (string.Equals(Kind, "pdf", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Kind, "document", StringComparison.OrdinalIgnoreCase))
            {
                return $"第 {(int)Location.Value} 页";
            }
            if (string.Equals(Kind, "code", StringComparison.OrdinalIgnoreCase))
            {
                return $"第 {(int)Location.Value} 行";
            }
            return $"{Location.Value:F0}";
        }
    }

    public string IconGlyph
    {
        get
        {
            if (IsFolder) return "\uE8B7";
            var ext = System.IO.Path.GetExtension(Path).TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "pdf" => "\uEA90",
                "xlsx" or "xls" or "csv" or "tsv" => "\uF0E2", // GridView / spreadsheet table
                "pptx" or "ppt" => "\uE786",
                "docx" or "doc" or "rtf" or "odt" => "\uE8A5",
                _ => Kind.ToLowerInvariant() switch
                {
                    "pdf" => "\uEA90",
                    "picture" or "image" or "screenshot" => "\uEB9F",
                    "video" => "\uE714",
                    "audio" => "\uE8D6",
                    "code" => "\uE943",
                    "archive" => "\uF012",
                    _ => "\uE8A5"
                }
            };
        }
    }

    private string BadgeTonePrefix
    {
        get
        {
            if (IsFolder) return "Folder";
            var ext = System.IO.Path.GetExtension(Path).TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "pdf" => "Pdf",
                "xlsx" or "xls" or "csv" or "tsv" => "Excel",
                "pptx" or "ppt" => "Ppt",
                "docx" or "doc" or "rtf" or "odt" => "Word",
                _ => Kind.ToLowerInvariant() switch
                {
                    "code" => "Code",
                    "picture" or "image" or "screenshot" => "Image",
                    "video" or "audio" => "Media",
                    "pdf" => "Pdf",
                    _ => "Word"
                }
            };
        }
    }

    public Brush IconForegroundBrush
    {
        get
        {
            if (Accessibility.HighContrast)
                return new SolidColorBrush(UiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground));
            var key = $"WsBadge{BadgeTonePrefix}FgBrush";
            if (TextHighlightHelper.TryGetResourceBrush(themeAnchor, key, out var themed))
                return themed;
            return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 29, 78, 216));
        }
    }

    public Brush IconBackgroundBrush
    {
        get
        {
            if (Accessibility.HighContrast)
                return new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            var key = $"WsBadge{BadgeTonePrefix}BgBrush";
            if (TextHighlightHelper.TryGetResourceBrush(themeAnchor, key, out var themed))
                return themed;
            return new SolidColorBrush(Windows.UI.Color.FromArgb(24, 37, 99, 235));
        }
    }

    public bool IsFolder => string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);
    public bool IsBestMatch { get; internal set; }
    public string? SectionHeaderTitle { get; internal set; }
    public int SectionHeaderCount { get; internal set; }
    public string? SectionDrillKind { get; internal set; }

    public Visibility SectionHeaderVisibility => !string.IsNullOrEmpty(SectionHeaderTitle) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SectionDrillVisibility => !string.IsNullOrEmpty(SectionDrillKind) ? Visibility.Visible : Visibility.Collapsed;
    public string SectionCountText => SectionHeaderCount > 0 ? (SectionHeaderCount >= 29 ? "29+" : SectionHeaderCount.ToString()) : string.Empty;
    public Visibility BestMatchRowVisibility => IsBestMatch && !IsSecondary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CompactRowVisibility => !IsBestMatch && !IsSecondary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HasTextExcerptVisibility => !string.IsNullOrWhiteSpace(Excerpt) && !IsFolder ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MetadataFallbackCardVisibility => (IsFolder || string.IsNullOrWhiteSpace(Excerpt)) && IsDocumentVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PreviewActionVisibility => IsFolder ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Further hits inside the same file, shown on demand under this row.</summary>
    public IReadOnlyList<SearchHit> MoreHits { get; }

    /// <summary>True for an extra hit listed under its file row.</summary>
    public bool IsSecondary { get; }

    private bool groupExpanded;
    public bool GroupExpanded
    {
        get => groupExpanded;
        set
        {
            if (groupExpanded == value) return;
            groupExpanded = value;
            foreach (var name in new[] { nameof(GroupExpanded), nameof(GroupToggleText), nameof(GroupToggleGlyph), nameof(ListAutomationName) })
                OnPropertyChanged(name);
        }
    }

    public int MoreCount => MoreHits.Count;
    public Visibility GroupToggleVisibility => !IsSecondary && MoreHits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string GroupToggleText => groupExpanded ? "收起其他命中" : $"另有 {MoreHits.Count} 处命中";
    public string GroupToggleGlyph => groupExpanded ? "\uE70E" : "\uE70D";

    public Visibility PrimaryRowVisibility => IsSecondary ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SecondaryRowVisibility => IsSecondary ? Visibility.Visible : Visibility.Collapsed;
    public Thickness TextIndent => IsSecondary ? new Thickness(58, 0, 0, 0) : new Thickness(0);
    public string RowTitle => IsSecondary ? MatchRationale : FileName;

    public SearchItemViewModel(SearchHit hit, IReadOnlyList<SearchHit>? moreHits = null, bool isSecondary = false)
    {
        Hit = hit;
        MoreHits = moreHits ?? Array.Empty<SearchHit>();
        IsSecondary = isSecondary;
        var trimmed = hit.Path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        var name = System.IO.Path.GetFileName(trimmed);
        FileName = !string.IsNullOrEmpty(name) ? name : (string.IsNullOrEmpty(trimmed) ? hit.Path : trimmed);
        DirectoryPath = System.IO.Path.GetDirectoryName(trimmed) ?? string.Empty;
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Windows.Data.Pdf;
using Windows.Storage;

namespace WinSight.InferenceHost;

internal static class PreviewServer
{
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class PdfCacheState : IDisposable
    {
        private const int MaxEntries = 4;
        private const long MaxTotalStreamBytes = 128L * 1024 * 1024;

        internal sealed class Entry
        {
            internal required PdfDocument Document { get; init; }
            internal IDisposable? Stream { get; init; }
            internal long StreamBytes { get; init; }
            internal required string Path { get; init; }
            internal long Size { get; init; }
            internal DateTime Mtime { get; init; }
            internal long LastAccessTick { get; set; }
        }

        internal readonly SemaphoreSlim Gate = new(1, 1);
        private readonly LinkedList<Entry> entries = new();
        private long totalStreamBytes;

        internal int EntryCount => entries.Count;

        internal Entry? TryGet(string path, long size, DateTime mtime)
        {
            for (var node = entries.First; node is not null; node = node.Next)
            {
                var e = node.Value;
                if (string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase) && e.Size == size && e.Mtime == mtime)
                {
                    entries.Remove(node);
                    entries.AddFirst(node);
                    e.LastAccessTick = Environment.TickCount64;
                    return e;
                }
            }
            return null;
        }

        internal void Add(Entry entry)
        {
            for (var node = entries.First; node is not null;)
            {
                var next = node.Next;
                if (string.Equals(node.Value.Path, entry.Path, StringComparison.OrdinalIgnoreCase))
                {
                    RemoveNode(node);
                }
                node = next;
            }
            while ((entries.Count >= MaxEntries || (entries.Count > 0 && totalStreamBytes + entry.StreamBytes > MaxTotalStreamBytes))
                && entries.Last is { } tail)
            {
                RemoveNode(tail);
            }
            entries.AddFirst(entry);
            totalStreamBytes += entry.StreamBytes;
        }

        internal void EvictExpired(long nowTick, long maxIdleMs)
        {
            for (var node = entries.First; node is not null;)
            {
                var next = node.Next;
                if (nowTick - node.Value.LastAccessTick >= maxIdleMs)
                    RemoveNode(node);
                node = next;
            }
        }

        internal void ClearCached()
        {
            while (entries.First is { } head)
                RemoveNode(head);
        }

        private void RemoveNode(LinkedListNode<Entry> node)
        {
            entries.Remove(node);
            totalStreamBytes = Math.Max(0, totalStreamBytes - node.Value.StreamBytes);
            try { node.Value.Stream?.Dispose(); } catch { }
        }

        public void Dispose()
        {
            Gate.Wait();
            try
            {
                ClearCached();
            }
            finally
            {
                Gate.Release();
                Gate.Dispose();
            }
        }
    }

    private sealed class LazyPreviewContext : IDisposable
    {
        private readonly object _gate = new();
        private object? _officeSta;
        private object? _pdfCache;
        private Timer? _pdfIdleTimer;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal WarmOfficeStaWorker GetOfficeSta()
        {
            if (_officeSta is WarmOfficeStaWorker existing) return existing;
            lock (_gate)
            {
                return (WarmOfficeStaWorker)(_officeSta ??= new WarmOfficeStaWorker());
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal PdfCacheState GetPdfCache()
        {
            if (_pdfCache is PdfCacheState existing) return existing;
            lock (_gate)
            {
                if (_pdfCache is not PdfCacheState cache)
                {
                    cache = new PdfCacheState();
                    _pdfCache = cache;
                    _pdfIdleTimer = new Timer(_ =>
                    {
                        if (cache.EntryCount == 0) return;
                        if (!cache.Gate.Wait(0)) return;
                        try
                        {
                            cache.EvictExpired(Environment.TickCount64, 120_000);
                        }
                        finally { cache.Gate.Release(); }
                    }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
                }
                return cache;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DisposePdf()
        {
            _pdfIdleTimer?.Dispose();
            _pdfIdleTimer = null;
            if (_pdfCache is PdfCacheState cache)
            {
                cache.Dispose();
                _pdfCache = null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ShutdownOfficeIfCreated()
        {
            if (_officeSta is not null)
                ShutdownOfficeCore();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ShutdownOfficeCore()
        {
            if (_officeSta is WarmOfficeStaWorker worker)
            {
                worker.Shutdown();
                worker.Dispose();
                _officeSta = null;
            }
        }

        public void Dispose()
        {
            if (_pdfIdleTimer is not null || _pdfCache is not null)
                DisposePdf();
            ShutdownOfficeIfCreated();
        }
    }

    internal static int Run()
    {
        ProtocolStdout.Isolate();
        using var ctx = new LazyPreviewContext();
        var rasterGate = new SemaphoreSlim(4, 4);
        var stdoutLock = new object();
        var inflight = new ConcurrentDictionary<long, Task>();
        var activeTokens = new ConcurrentDictionary<long, CancellationTokenSource>();
        long seq = 0;
        long renderCount = 0;

        void Emit(object value)
        {
            var json = JsonSerializer.Serialize(value);
            lock (stdoutLock)
            {
                ProtocolStdout.WriteLine(json);
            }
        }

        Emit(new { ready = true, protocol = 1 });

        using var stdin = Console.OpenStandardInput();
        var readChunk = new byte[16384];
        int chunkPos = 0, chunkAvail = 0;
        using var lineBuffer = new MemoryStream(4096);
        var strictUtf8 = new UTF8Encoding(false, true);
        const int MaxPreviewRequestBytes = 1024 * 1024;
        while (true)
        {
            var (hasLine, oversized) = ReadBoundedLine(stdin, readChunk, ref chunkPos, ref chunkAvail, lineBuffer, MaxPreviewRequestBytes);
            if (!hasLine) break;
            if (oversized)
            {
                Emit(new { id = (object?)null, ok = false, error = "InvalidDataException: Preview request exceeds 1 MiB." });
                continue;
            }
            int len = checked((int)lineBuffer.Length);
            var buf = lineBuffer.GetBuffer();
            if (len > 0 && buf[len - 1] == (byte)'\r') len--;
            if (len == 0) continue;
            string line;
            try { line = strictUtf8.GetString(buf, 0, len); }
            catch (DecoderFallbackException ex)
            {
                Emit(new { id = (object?)null, ok = false, error = $"{ex.GetType().Name}: Invalid UTF-8 preview request." });
                continue;
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonElement idClone = default;
            bool hasId = false;
            long numericId = 0;
            bool hasNumericId = false;
            string op;
            string requestPath;
            bool isPrefetch = false;
            try
            {
                using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idProp))
                {
                    idClone = idProp.Clone();
                    hasId = true;
                    if (idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out numericId))
                        hasNumericId = true;
                }
                op = root.GetProperty("op").GetString() ?? "";

                if (op == "quit")
                {
                    foreach (var cts in activeTokens.Values)
                    {
                        try { cts.Cancel(); } catch { }
                    }
                    try { Task.WaitAll([.. inflight.Values], TimeSpan.FromSeconds(3)); } catch { }
                    ctx.Dispose();
                    Emit(new { id = hasId ? (object)idClone : null, ok = true });
                    return 0;
                }

                if (op == "cancel")
                {
                    if (root.TryGetProperty("targetId", out var tidProp) && tidProp.TryGetInt64(out long targetId)
                        && activeTokens.TryGetValue(targetId, out var targetCts))
                    {
                        try { targetCts.Cancel(); } catch { }
                    }
                    continue;
                }

                isPrefetch = root.TryGetProperty("prefetch", out var pfProp) && pfProp.ValueKind == JsonValueKind.True;
                requestPath = root.GetProperty("requestPath").GetString()!;
            }
            catch (Exception ex)
            {
                Emit(new { id = hasId ? (object)idClone : null, ok = false, error = $"{ex.GetType().Name}: {ex.Message}" });
                continue;
            }

            long taskKey = Interlocked.Increment(ref seq);
            var reqCts = new CancellationTokenSource();
            if (hasNumericId)
                activeTokens[numericId] = reqCts;
            var task = Task.Run(async () =>
            {
                try
                {
                    var reqToken = reqCts.Token;
                    reqToken.ThrowIfCancellationRequested();
                    object result = op switch
                    {
                        "render-pdf-page" => await DispatchPdfWarmAsync(requestPath, ctx, reqToken).ConfigureAwait(false),
                        "render-word-page" => await DispatchWordWarmAsync(requestPath, ctx, isPrefetch, reqToken).ConfigureAwait(false),
                        "render-excel-page" => await DispatchExcelWarmAsync(requestPath, ctx, isPrefetch, reqToken).ConfigureAwait(false),
                        "render-presentation-page" => await DispatchPresentationWarmAsync(requestPath, ctx, isPrefetch, reqToken).ConfigureAwait(false),
                        "render-raster-preview" => await DispatchRasterBoundedAsync(requestPath, rasterGate, reqToken).ConfigureAwait(false),
                        _ => throw new ArgumentException($"Unknown preview op: {op}")
                    };
                    var payload = JsonSerializer.Serialize(result, CamelJson);
                    Emit(new { id = hasId ? (object)idClone : null, ok = true, payload });
                    // Watermark-gated GC only when managed heap exceeds 192 MiB (eliminates every-8-render EmptyWorkingSet thrash).
                    if ((Interlocked.Increment(ref renderCount) & 31) == 0 && GC.GetTotalMemory(false) > 192L * 1024 * 1024)
                    {
                        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    }
                }
                catch (Exception ex)
                {
                    Emit(new { id = hasId ? (object)idClone : null, ok = false, error = $"{ex.GetType().Name}: {ex.Message}" });
                }
                finally
                {
                    if (hasNumericId)
                        activeTokens.TryRemove(numericId, out _);
                    reqCts.Dispose();
                }
            });
            inflight[taskKey] = task;
            _ = task.ContinueWith(_ => inflight.TryRemove(taskKey, out var _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        try { Task.WaitAll([.. inflight.Values], TimeSpan.FromSeconds(2)); } catch { }
        ctx.ShutdownOfficeIfCreated();
        return 0;
    }

    private static (bool HasLine, bool Oversized) ReadBoundedLine(Stream input, byte[] chunk, ref int pos, ref int avail, MemoryStream buffer, int maxBytes)
    {
        buffer.SetLength(0);
        if (buffer.Capacity > 65536) buffer.Capacity = 4096;
        bool oversized = false;
        while (true)
        {
            if (pos == avail)
            {
                avail = input.Read(chunk, 0, chunk.Length);
                pos = 0;
                if (avail == 0)
                    return (buffer.Length > 0 || oversized, oversized);
            }
            var span = chunk.AsSpan(pos, avail - pos);
            int nl = span.IndexOf((byte)10);
            int copyCount = nl >= 0 ? nl : span.Length;
            if (!oversized && copyCount > 0)
            {
                if (buffer.Length + copyCount <= maxBytes)
                    buffer.Write(chunk, pos, copyCount);
                else
                    oversized = true;
            }
            if (nl >= 0)
            {
                pos += nl + 1;
                return (true, oversized);
            }
            pos = avail;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<object> DispatchPdfWarmAsync(string requestPath, LazyPreviewContext ctx, CancellationToken ct)
        => await RenderPdfWarmAsync(requestPath, ctx.GetPdfCache(), ct).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<object> DispatchWordWarmAsync(string requestPath, LazyPreviewContext ctx, bool isPrefetch, CancellationToken ct)
        => await RenderWordWarmAsync(requestPath, ctx.GetOfficeSta(), isPrefetch, ct).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<object> DispatchExcelWarmAsync(string requestPath, LazyPreviewContext ctx, bool isPrefetch, CancellationToken ct)
        => await RenderExcelWarmAsync(requestPath, ctx.GetOfficeSta(), isPrefetch, ct).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<object> DispatchPresentationWarmAsync(string requestPath, LazyPreviewContext ctx, bool isPrefetch, CancellationToken ct)
        => await ctx.GetOfficeSta().RunAsync(isPrefetch ? "ppt:prefetch" : "ppt", () => RenderPresentationWarm(requestPath), ct, latestWins: !isPrefetch).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<object> DispatchRasterBoundedAsync(string requestPath, SemaphoreSlim rasterGate, CancellationToken ct)
        => await RenderRasterBoundedAsync(requestPath, rasterGate, ct).ConfigureAwait(false);

    private static byte[] ReadValidatedRequestBytes(string requestPath)
    {
        var normalized = NativeMediaCommand.ValidateLocalPathPublic(requestPath);
        NativeMediaCommand.ValidateAncestors(normalized, includeLeaf: true);
        using var pin = NativeMediaCommand.OpenPinnedFilePublic(normalized, 64 * 1024);
        var bytes = new byte[checked((int)pin.Length)];
        pin.ReadExactly(bytes);
        return bytes;
    }

    private static async Task<NativePdfPageResult> RenderPdfWarmAsync(string requestPath, PdfCacheState cache, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = ReadValidatedRequestBytes(requestPath);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        int number = root.GetProperty("pageNumber").GetInt32();
        int edge = root.GetProperty("maxEdge").GetInt32();
        if (edge is < 256 or > 2600) throw new ArgumentOutOfRangeException("maxEdge", "maxEdge must be in 256..2600.");
        var sourcePath = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("inputPath").GetString()!);
        var outputPath = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("outputDirectory").GetString()!);
        NativeMediaCommand.ValidateAncestors(sourcePath, includeLeaf: true);
        NativeMediaCommand.ValidateAncestors(outputPath, includeLeaf: false);
        if (Path.Exists(outputPath)) throw new IOException("PDF output directory must be new.");

        var fi = new FileInfo(sourcePath);
        if (!fi.Exists || fi.Length is <= 0 or > 256L * 1024 * 1024)
            throw new IOException("PDF source missing or exceeds 256 MiB.");

        await cache.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (fi.Length > 64L * 1024 * 1024)
            {
                var (doc, stream) = await NativeMediaCommand.LoadPdfSafeWithStreamAsync(sourcePath, fi.Length, ct).ConfigureAwait(false);
                try
                {
                    if (number < 1 || number > doc.PageCount)
                        throw new ArgumentOutOfRangeException(nameof(number), "PDF page is outside the source.");
                    using var largePage = doc.GetPage((uint)(number - 1));
                    var (w, h) = await NativeMediaCommand.RenderPdfPageToOutputAsync(largePage, edge, outputPath, ct).ConfigureAwait(false);
                    return new(1, sourcePath, number, doc.PageCount, w, h, "winrt-pdf-dip-normalized-v1", "page.png");
                }
                finally
                {
                    try { stream?.Dispose(); } catch { }
                }
            }

            var cached = cache.TryGet(sourcePath, fi.Length, fi.LastWriteTimeUtc);
            if (cached is null)
            {
                var (doc, stream) = await NativeMediaCommand.LoadPdfSafeWithStreamAsync(sourcePath, fi.Length, ct).ConfigureAwait(false);
                cached = new PdfCacheState.Entry
                {
                    Document = doc,
                    Stream = stream,
                    StreamBytes = stream is not null ? fi.Length : 0L,
                    Path = sourcePath,
                    Size = fi.Length,
                    Mtime = fi.LastWriteTimeUtc,
                    LastAccessTick = Environment.TickCount64
                };
                cache.Add(cached);
            }

            if (number < 1 || number > cached.Document.PageCount)
                throw new ArgumentOutOfRangeException(nameof(number), "PDF page is outside the source.");

            ct.ThrowIfCancellationRequested();
            using var page = cached.Document.GetPage((uint)(number - 1));
            var (width, height) = await NativeMediaCommand.RenderPdfPageToOutputAsync(page, edge, outputPath, ct).ConfigureAwait(false);
            return new(1, sourcePath, number, cached.Document.PageCount, width, height, "winrt-pdf-dip-normalized-v1", "page.png");
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    private static async Task<WordPageResult> RenderWordWarmAsync(string requestPath, WarmOfficeStaWorker sta, bool isPrefetch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = ReadValidatedRequestBytes(requestPath);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        int pageNumber = root.GetProperty("pageNumber").GetInt32();
        int edge = root.GetProperty("maxEdge").GetInt32();
        if (edge is < 256 or > 2600) throw new ArgumentOutOfRangeException("maxEdge", "maxEdge must be in 256..2600.");
        int? paragraphNumber = root.TryGetProperty("paragraphNumber", out var paraProp) && paraProp.ValueKind == JsonValueKind.Number
            ? paraProp.GetInt32()
            : null;
        var input = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("inputPath").GetString()!);
        var output = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("outputDirectory").GetString()!);
        NativeMediaCommand.ValidateAncestors(input, includeLeaf: true);
        NativeMediaCommand.ValidateAncestors(output, includeLeaf: false);
        if (Path.Exists(output)) throw new IOException("Word output directory must be new.");
        Directory.CreateDirectory(output);
        NativeMediaCommand.ValidateAncestors(output, includeLeaf: true);

        string tempPdf = Path.Combine(output, "slice.pdf");
        var (resolvedPage, totalPages) = await sta.RunAsync(isPrefetch ? "word:prefetch" : "word", () => sta.ExportWordSlice(input, tempPdf, pageNumber, paragraphNumber), ct, latestWins: !isPrefetch);

        if (!File.Exists(tempPdf)) throw new FileNotFoundException("Word export failed to produce single-page PDF slice.");
        IDisposable? pdfStream = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var pdfLen = new FileInfo(tempPdf).Length;
            PdfDocument pdfDoc;
            (pdfDoc, pdfStream) = await NativeMediaCommand.LoadPdfSafeWithStreamAsync(tempPdf, pdfLen, ct).ConfigureAwait(false);
            if (pdfDoc.PageCount == 0) throw new InvalidDataException("Exported Word PDF slice is empty.");
            using var pdfPage = pdfDoc.GetPage(0);
            var (width, height) = await NativeMediaCommand.RenderPdfPageToOutputAsync(pdfPage, edge, output, ct, createDirectory: false);
            return new WordPageResult(1, input, resolvedPage, Math.Max(totalPages, (int)pdfDoc.PageCount), (int)width, (int)height, "word-export-fixed-v1", "page.png");
        }
        finally
        {
            try { pdfStream?.Dispose(); } catch { }
            try { File.Delete(tempPdf); } catch { }
        }
    }

    private static async Task<ExcelPageResult> RenderExcelWarmAsync(string requestPath, WarmOfficeStaWorker sta, bool isPrefetch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = ReadValidatedRequestBytes(requestPath);
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        int pageNumber = root.GetProperty("pageNumber").GetInt32();
        int edge = root.GetProperty("maxEdge").GetInt32();
        if (edge is < 256 or > 2600) throw new ArgumentOutOfRangeException("maxEdge", "maxEdge must be in 256..2600.");
        string? sheetName = root.TryGetProperty("sheetName", out var sheetProp) && sheetProp.ValueKind == JsonValueKind.String
            ? sheetProp.GetString()
            : null;
        var input = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("inputPath").GetString()!);
        var output = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("outputDirectory").GetString()!);
        NativeMediaCommand.ValidateAncestors(input, includeLeaf: true);
        NativeMediaCommand.ValidateAncestors(output, includeLeaf: false);
        if (Path.Exists(output)) throw new IOException("Excel output directory must be new.");
        Directory.CreateDirectory(output);
        NativeMediaCommand.ValidateAncestors(output, includeLeaf: true);

        string tempPdf = Path.Combine(output, "slice.pdf");
        await sta.RunAsync(isPrefetch ? "excel:prefetch" : "excel", () => sta.ExportExcelSlice(input, tempPdf, pageNumber, sheetName), ct, latestWins: !isPrefetch);

        if (!File.Exists(tempPdf)) throw new FileNotFoundException("Excel export failed to produce single-page PDF slice.");
        IDisposable? pdfStream = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var pdfLen = new FileInfo(tempPdf).Length;
            PdfDocument pdfDoc;
            (pdfDoc, pdfStream) = await NativeMediaCommand.LoadPdfSafeWithStreamAsync(tempPdf, pdfLen, ct).ConfigureAwait(false);
            if (pdfDoc.PageCount == 0) throw new InvalidDataException("Exported Excel PDF slice is empty.");
            using var pdfPage = pdfDoc.GetPage(0);
            var (width, height) = await NativeMediaCommand.RenderPdfPageToOutputAsync(pdfPage, edge, output, ct, createDirectory: false);
            return new ExcelPageResult(1, input, pageNumber, (int)pdfDoc.PageCount, (int)width, (int)height, "excel-export-fixed-v1", "page.png");
        }
        finally
        {
            try { pdfStream?.Dispose(); } catch { }
            try { File.Delete(tempPdf); } catch { }
        }
    }

    private static object RenderPresentationWarm(string requestPath)
    {
        // Delegate to WarmOfficeStaWorker directly inside STA
        return WarmOfficeStaWorker.Current!.RenderPresentationSlide(requestPath);
    }

    private static async Task<RasterPreviewResult> RenderRasterBoundedAsync(string requestPath, SemaphoreSlim gate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var validatedPath = NativeMediaCommand.ValidateLocalPathPublic(requestPath);
        NativeMediaCommand.ValidateAncestors(validatedPath, includeLeaf: true);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await NativeMediaCommand.RenderRasterPreviewAsync(validatedPath, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed class WarmOfficeStaWorker : IDisposable
    {
        [ThreadStatic]
        internal static WarmOfficeStaWorker? Current;

        private readonly BlockingCollection<(Action Run, TaskCompletionSource<object?> Done)> queue = new();
        private readonly ConcurrentDictionary<string, long> latestSeqByOp = new(StringComparer.Ordinal);
        private readonly Thread staThread;
        private readonly Timer idleTimer;
        private readonly string warmCacheDir = Path.Combine(Path.GetTempPath(), $"ws-office-warm-{Environment.ProcessId}");
        private object? wordApp;
        private object? excelApp;
        private object? pptApp;
        private string? warmWordSource, warmWordCopy;
        private long warmWordSize;
        private DateTime warmWordMtime;
        private int warmWordTotalPages;
        private object? warmWordDoc;
        private string? warmExcelSource, warmExcelCopy;
        private long warmExcelSize;
        private DateTime warmExcelMtime;
        private object? warmExcelBook;
        private string? warmPptSource, warmPptCopy;
        private long warmPptSize;
        private DateTime warmPptMtime;
        private object? warmPptDeck;
        private readonly ConcurrentDictionary<(string Path, long Size, long MtimeTicks), bool> validatedInteractivePackages = new();
        private readonly ConcurrentDictionary<(string Path, long Size, long MtimeTicks), bool> macroVerdictCache = new();
        private bool ownsWord;
        private bool ownsExcel;
        private bool ownsPpt;
        private bool pptPublisherVerified;
        private string? pptExecutable;
        private DateTime lastActivity = DateTime.UtcNow;
        private int idleCheckQueued;

        internal WarmOfficeStaWorker()
        {
            CleanupOrphanWarmCacheDirs();
            staThread = new Thread(RunLoop) { IsBackground = true };
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            idleTimer = new Timer(_ => CheckIdle(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        private static void CleanupOrphanWarmCacheDirs()
        {
            try
            {
                string tempRoot = Path.GetTempPath();
                foreach (var dir in Directory.EnumerateDirectories(tempRoot, "ws-office-warm-*"))
                {
                    string name = Path.GetFileName(dir);
                    if (!name.StartsWith("ws-office-warm-", StringComparison.OrdinalIgnoreCase)) continue;
                    string pidPart = name["ws-office-warm-".Length..];
                    if (!int.TryParse(pidPart, out int pid) || pid <= 0 || pid == Environment.ProcessId) continue;
                    bool alive = false;
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        alive = !p.HasExited;
                    }
                    catch { alive = false; }
                    if (!alive)
                    {
                        try { Directory.Delete(dir, recursive: true); } catch { }
                    }
                }
            }
            catch { }
        }

        private void CheckIdle()
        {
            if ((DateTime.UtcNow - lastActivity) < TimeSpan.FromSeconds(240)) return;
            if (wordApp is null && excelApp is null && pptApp is null) return;
            if (queue.IsAddingCompleted || queue.Count > 0) return;
            if (Interlocked.CompareExchange(ref idleCheckQueued, 1, 0) != 0) return;
            var posted = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                queue.Add((() =>
                {
                    try
                    {
                        if ((DateTime.UtcNow - lastActivity) >= TimeSpan.FromSeconds(240))
                            ReleaseAllApps();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref idleCheckQueued, 0);
                    }
                }, posted));
            }
            catch
            {
                Interlocked.Exchange(ref idleCheckQueued, 0);
            }
        }

        private void RunLoop()
        {
            Current = this;
            using var messageFilter = NativeMediaCommand.RegisterStaMessageFilter();
            try
            {
                foreach (var item in queue.GetConsumingEnumerable())
                {
                    lastActivity = DateTime.UtcNow;
                    try
                    {
                        item.Run();
                        item.Done.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        item.Done.TrySetException(ex);
                    }
                }
            }
            finally
            {
                ReleaseAllApps();
            }
        }

        internal Task RunAsync(Action action)
        {
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add((action, tcs));
            return tcs.Task;
        }

        internal Task RunAsync(string opKey, Action action, CancellationToken token = default, bool latestWins = true)
        {
            long expectedSeq = latestWins
                ? latestSeqByOp.AddOrUpdate(opKey, 1, static (_, cur) => cur + 1)
                : latestSeqByOp.GetOrAdd(opKey, 0);
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add((() =>
            {
                if (token.IsCancellationRequested || (latestSeqByOp.TryGetValue(opKey, out var curSeq) && curSeq != expectedSeq))
                    throw new OperationCanceledException(token);
                action();
            }, tcs));
            return tcs.Task;
        }

        internal Task<T> RunAsync<T>(string opKey, Func<T> func, CancellationToken token = default, bool latestWins = true)
        {
            long expectedSeq = latestWins
                ? latestSeqByOp.AddOrUpdate(opKey, 1, static (_, cur) => cur + 1)
                : latestSeqByOp.GetOrAdd(opKey, 0);
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add((() =>
            {
                if (token.IsCancellationRequested || (latestSeqByOp.TryGetValue(opKey, out var curSeq) && curSeq != expectedSeq))
                    throw new OperationCanceledException(token);
                var res = func();
                tcs.TrySetResult(res);
            }, tcs));
            return tcs.Task.ContinueWith(t =>
            {
                if (t.IsFaulted) throw t.Exception!.InnerException!;
                return (T)t.Result!;
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        private bool HasMacroProjectCached(string path, long size, DateTime mtime)
        {
            var key = (path.ToLowerInvariant(), size, mtime.Ticks);
            if (macroVerdictCache.TryGetValue(key, out bool cached))
                return cached;
            bool result = HasMacroProject(path);
            if (macroVerdictCache.Count >= 256)
                macroVerdictCache.Clear();
            macroVerdictCache[key] = result;
            return result;
        }

        private static void CopyPinnedToTemp(string input, string copyPath)
        {
            using var sourceStream = NativeMediaCommand.OpenPinnedFilePublic(input, 256L * 1024 * 1024);
            using var copyStream = new FileStream(copyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan);
            sourceStream.CopyTo(copyStream, 128 * 1024);
        }

        private static bool HasMacroProject(string path)
        {
            var ext = Path.GetExtension(path);
            if (ext.Equals(".docm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".pptm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dotm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".xltm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".potm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".xlsb", StringComparison.OrdinalIgnoreCase))
                return true;
            if (ext.Equals(".doc", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".xls", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ppt", StringComparison.OrdinalIgnoreCase))
            {
                // Fail-closed scan for OLE2 VBA storage directory markers (UTF-16LE).
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (fs.Length > 64L * 1024 * 1024) return true;
                    var buf = new byte[Math.Min(fs.Length, 4 * 1024 * 1024)];
                    int offset = 0;
                    ReadOnlySpan<byte> vbaProject = System.Text.Encoding.Unicode.GetBytes("_VBA_PROJECT_CUR");
                    ReadOnlySpan<byte> macros = System.Text.Encoding.Unicode.GetBytes("Macros");
                    int read;
                    while ((read = fs.Read(buf, offset, buf.Length - offset)) > 0)
                    {
                        var span = buf.AsSpan(0, offset + read);
                        if (span.IndexOf(vbaProject) >= 0 || span.IndexOf(macros) >= 0)
                            return true;
                        int carry = Math.Min(64, span.Length);
                        span[^carry..].CopyTo(buf);
                        offset = carry;
                        if (span.Length < buf.Length) break;
                    }
                    return false;
                }
                catch
                {
                    return true;
                }
            }
            if (!ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase))
                return true;
            try
            {
                using var archive = ZipFile.OpenRead(path);
                foreach (var entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static void CloseWarmHandle(ref object? comHandle, ref string? source, ref string? copy, string closeMethod, params object?[] closeArgs)
        {
            var raw = comHandle;
            var copyPath = copy;
            comHandle = null;
            source = null;
            copy = null;
            if (raw is not null)
            {
                var refs = new List<object>();
                try
                {
                    var obj = new NativeMediaCommand.OfficeObject(raw, refs);
                    obj.Call(closeMethod, closeArgs);
                }
                catch { }
                finally
                {
                    for (int n = refs.Count - 1; n >= 0; n--)
                        if (!ReferenceEquals(refs[n], raw) && Marshal.IsComObject(refs[n]))
                            try { Marshal.FinalReleaseComObject(refs[n]); } catch { }
                    if (Marshal.IsComObject(raw))
                        try { Marshal.FinalReleaseComObject(raw); } catch { }
                }
            }
            if (copyPath is not null) { try { File.Delete(copyPath); } catch { } }
        }

        internal (int ResolvedPage, int TotalPages) ExportWordSlice(string input, string tempPdf, int pageNumber, int? paragraphNumber, bool skipTotalPages = false)
        {
            var fi = new FileInfo(input);
            long sz = fi.Exists ? fi.Length : -1;
            DateTime mt = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var appObj = EnsureWord();
                    if (!ownsWord && HasMacroProjectCached(input, sz, mt))
                        throw new InvalidOperationException("Refusing to open macro-enabled Office document in interactive session.");
                    var com = new List<object>();
                    NativeMediaCommand.OfficeObject? transientDoc = null;
                    string? transientCopy = null;
                    try
                    {
                        NativeMediaCommand.OfficeObject doc;
                        bool reusedWarmWord = ownsWord && warmWordDoc is not null
                            && string.Equals(warmWordSource, input, StringComparison.OrdinalIgnoreCase)
                            && warmWordSize == sz && warmWordMtime == mt && warmWordCopy is not null && File.Exists(warmWordCopy);
                        if (reusedWarmWord)
                        {
                            doc = new NativeMediaCommand.OfficeObject(warmWordDoc!, com);
                        }
                        else
                        {
                            warmWordTotalPages = 0;
                            CloseWarmHandle(ref warmWordDoc, ref warmWordSource, ref warmWordCopy, "Close", false);
                            Directory.CreateDirectory(warmCacheDir);
                            string copy = Path.Combine(warmCacheDir, $"word-{Guid.NewGuid():N}{Path.GetExtension(input)}");
                            CopyPinnedToTemp(input, copy);
                            var app = new NativeMediaCommand.OfficeObject(appObj, com);
                            var docs = app.Object("Documents");
                            try
                            {
                                doc = NativeMediaCommand.OpenWordReadOnlyNoDialogs(docs, copy);
                                if (ownsWord)
                                {
                                    warmWordDoc = doc.Value;
                                    warmWordSource = input;
                                    warmWordCopy = copy;
                                    warmWordSize = sz;
                                    warmWordMtime = mt;
                                    warmWordTotalPages = 0;
                                }
                                else
                                {
                                    transientDoc = doc;
                                    transientCopy = copy;
                                }
                            }
                            catch
                            {
                                try { File.Delete(copy); } catch { }
                                throw;
                            }
                        }

                        int resolvedPage = Math.Max(1, pageNumber);
                        if (paragraphNumber is > 0)
                        {
                            try
                            {
                                var paras = doc.Object("Paragraphs");
                                int paraCount = paras.Get<int>("Count");
                                if (paraCount > 0)
                                {
                                    int targetPara = Math.Clamp(paragraphNumber.Value, 1, paraCount);
                                    var para = paras.Object("Item", true, targetPara);
                                    var range = para.Object("Range");
                                    int p = Convert.ToInt32(range.Get<object>("Information", 3));
                                    if (p >= 1) resolvedPage = p;
                                }
                            }
                            catch { }
                        }
                        int totalPages;
                        if (reusedWarmWord && warmWordTotalPages > 0)
                        {
                            totalPages = Math.Max(resolvedPage, warmWordTotalPages);
                        }
                        else if (skipTotalPages)
                        {
                            // Skip expensive synchronous full-document repagination (ComputeStatistics(2)) on cold prefetch.
                            totalPages = Math.Max(1, resolvedPage);
                        }
                        else
                        {
                            try
                            {
                                totalPages = Math.Max(resolvedPage, Convert.ToInt32(doc.CallResult<object>("ComputeStatistics", 2)));
                            }
                            catch
                            {
                                totalPages = resolvedPage;
                            }
                            if (ownsWord && string.Equals(warmWordSource, input, StringComparison.OrdinalIgnoreCase))
                                warmWordTotalPages = totalPages;
                        }
                        try
                        {
                            doc.Call("ExportAsFixedFormat", tempPdf, 17, false, 1, 3, resolvedPage, resolvedPage);
                        }
                        catch when (resolvedPage > 1)
                        {
                            resolvedPage = 1;
                            totalPages = Math.Max(1, totalPages);
                            doc.Call("ExportAsFixedFormat", tempPdf, 17, false, 1, 3, 1, 1);
                        }
                        return (resolvedPage, totalPages);
                    }
                    finally
                    {
                        if (transientDoc is not null)
                        {
                            try { transientDoc.Call("Close", false); } catch { }
                        }
                        for (int n = com.Count - 1; n >= 0; n--)
                            if (!ReferenceEquals(com[n], wordApp) && !ReferenceEquals(com[n], warmWordDoc) && Marshal.IsComObject(com[n]))
                                try { Marshal.FinalReleaseComObject(com[n]); } catch { }
                        if (transientCopy is not null) { try { File.Delete(transientCopy); } catch { } }
                    }
                }
                catch (COMException) when (attempt == 0)
                {
                    warmWordTotalPages = 0;
                    CloseWarmHandle(ref warmWordDoc, ref warmWordSource, ref warmWordCopy, "Close", false);
                    bool wasOwned = ownsWord;
                    ownsWord = false;
                    ReleaseCom(ref wordApp, ref wordJobHandle, ref wordPid, quit: wasOwned, "Documents", saveFalseArg: true);
                }
            }
            throw new IOException("Word automation failed.");
        }

        internal void ExportExcelSlice(string input, string tempPdf, int pageNumber, string? sheetName)
        {
            var fi = new FileInfo(input);
            long sz = fi.Exists ? fi.Length : -1;
            DateTime mt = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var appObj = EnsureExcel();
                    if (!ownsExcel && HasMacroProjectCached(input, sz, mt))
                        throw new InvalidOperationException("Refusing to open macro-enabled Office document in interactive session.");
                    var com = new List<object>();
                    NativeMediaCommand.OfficeObject? transientBook = null;
                    string? transientCopy = null;
                    try
                    {
                        NativeMediaCommand.OfficeObject book;
                        if (ownsExcel && warmExcelBook is not null && string.Equals(warmExcelSource, input, StringComparison.OrdinalIgnoreCase)
                            && warmExcelSize == sz && warmExcelMtime == mt && warmExcelCopy is not null && File.Exists(warmExcelCopy))
                        {
                            book = new NativeMediaCommand.OfficeObject(warmExcelBook, com);
                        }
                        else
                        {
                            CloseWarmHandle(ref warmExcelBook, ref warmExcelSource, ref warmExcelCopy, "Close", false);
                            Directory.CreateDirectory(warmCacheDir);
                            string copy = Path.Combine(warmCacheDir, $"excel-{Guid.NewGuid():N}{Path.GetExtension(input)}");
                            CopyPinnedToTemp(input, copy);
                            var app = new NativeMediaCommand.OfficeObject(appObj, com);
                            var workbooks = app.Object("Workbooks");
                            try
                            {
                                book = NativeMediaCommand.OpenExcelReadOnlyNoDialogs(workbooks, copy);
                                if (ownsExcel)
                                {
                                    warmExcelBook = book.Value;
                                    warmExcelSource = input;
                                    warmExcelCopy = copy;
                                    warmExcelSize = sz;
                                    warmExcelMtime = mt;
                                }
                                else
                                {
                                    transientBook = book;
                                    transientCopy = copy;
                                }
                            }
                            catch
                            {
                                try { File.Delete(copy); } catch { }
                                throw;
                            }
                        }

                        var target = book;
                        if (!string.IsNullOrWhiteSpace(sheetName))
                        {
                            try
                            {
                                var sheets = book.Object("Worksheets");
                                target = sheets.Object("Item", false, sheetName);
                            }
                            catch { target = book; }
                        }
                        int safePage = Math.Max(1, pageNumber);
                        try
                        {
                            target.Call("ExportAsFixedFormat", 0, tempPdf, 0, true, true, safePage, safePage, false);
                        }
                        catch
                        {
                            if (safePage > 1)
                            {
                                try { target.Call("ExportAsFixedFormat", 0, tempPdf, 0, true, true, 1, 1, false); }
                                catch { book.Call("ExportAsFixedFormat", 0, tempPdf, 0, true, true, 1, 1, false); }
                            }
                            else if (!ReferenceEquals(target, book))
                            {
                                book.Call("ExportAsFixedFormat", 0, tempPdf, 0, true, true, 1, 1, false);
                            }
                            else throw;
                        }
                        return;
                    }
                    finally
                    {
                        if (transientBook is not null)
                        {
                            try { transientBook.Call("Close", false); } catch { }
                        }
                        for (int n = com.Count - 1; n >= 0; n--)
                            if (!ReferenceEquals(com[n], excelApp) && !ReferenceEquals(com[n], warmExcelBook) && Marshal.IsComObject(com[n]))
                                try { Marshal.FinalReleaseComObject(com[n]); } catch { }
                        if (transientCopy is not null) { try { File.Delete(transientCopy); } catch { } }
                    }
                }
                catch (COMException) when (attempt == 0)
                {
                    CloseWarmHandle(ref warmExcelBook, ref warmExcelSource, ref warmExcelCopy, "Close", false);
                    bool wasOwned = ownsExcel;
                    ownsExcel = false;
                    ReleaseCom(ref excelApp, ref excelJobHandle, ref excelPid, quit: wasOwned, "Workbooks", saveFalseArg: false);
                }
            }
            throw new IOException("Excel automation failed.");
        }

        internal object RenderPresentationSlide(string requestPath)
        {
            var bytes = ReadValidatedRequestBytes(requestPath);
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            int first = root.GetProperty("pageNumber").GetInt32();
            int edge = root.GetProperty("maxEdge").GetInt32();
            if (edge is < 256 or > 2600) throw new ArgumentOutOfRangeException("maxEdge", "maxEdge must be in 256..2600.");
            var input = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("inputPath").GetString()!);
            var output = NativeMediaCommand.ValidateLocalPathPublic(root.GetProperty("outputDirectory").GetString()!);
            NativeMediaCommand.ValidateAncestors(input, includeLeaf: true);
            NativeMediaCommand.ValidateAncestors(output, includeLeaf: false);
            string ext = Path.GetExtension(input).ToLowerInvariant();
            if (ext is not (".pptx" or ".ppt"))
                throw new InvalidDataException("Only PPTX/PPT is rendered.");

            using var source = NativeMediaCommand.OpenPinnedFilePublic(input, 256L * 1024 * 1024);
            string version = WinSight.Infrastructure.Media.PowerPointPolicy.Identity();
            object Deferred(string reason) => new { protocol = 1, inputPath = input, state = "deferred", reason, officeVersion = version, slideCount = 0, renderPolicy = "powerpoint-slide-export-png-v1", slides = Array.Empty<object>() };

            var fi = new FileInfo(input);
            long sz = fi.Exists ? fi.Length : -1;
            DateTime mt = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;
            var executable = pptExecutable ??= WinSight.Infrastructure.Media.PowerPointPolicy.InstalledPath();
            if (executable is null || !File.Exists(executable)) return Deferred("powerpoint-missing");
            if (ext == ".pptx")
            {
                var pkgKey = (input.ToLowerInvariant(), sz, mt.Ticks);
                if (!validatedInteractivePackages.TryGetValue(pkgKey, out bool isPkgValid))
                {
                    try
                    {
                        WinSight.Infrastructure.Media.PowerPointPolicy.ValidateInteractivePackage(source, CancellationToken.None);
                        isPkgValid = true;
                    }
                    catch (NotSupportedException)
                    {
                        isPkgValid = false;
                    }
                    if (validatedInteractivePackages.Count >= 256)
                        validatedInteractivePackages.Clear();
                    validatedInteractivePackages[pkgKey] = isPkgValid;
                }
                if (!isPkgValid) return Deferred("unsupported-content");
            }

            using var pptMutex = new Mutex(false, WinSight.Infrastructure.Media.PowerPointPolicy.AutomationMutex);
            bool acquired;
            try { acquired = pptMutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return Deferred("renderer-busy");

            try
            {
                if (!pptPublisherVerified)
                {
                    WinSight.Infrastructure.Media.PowerPointPolicy.VerifyPublisher(executable);
                    pptPublisherVerified = true;
                }

                if (Path.Exists(output))
                    throw new IOException("Refusing to reuse an existing preview output directory.");
                Directory.CreateDirectory(output);
                NativeMediaCommand.ValidateAncestors(output, includeLeaf: true);

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var appObj = EnsurePowerPoint();
                        if (!ownsPpt && HasMacroProjectCached(input, sz, mt))
                            throw new InvalidOperationException("Refusing to open macro-enabled Office document in interactive session.");
                        var com = new List<object>();
                        NativeMediaCommand.OfficeObject? transientDeck = null;
                        string? transientCopy = null;
                        try
                        {
                            var app = new NativeMediaCommand.OfficeObject(appObj, com);
                            NativeMediaCommand.OfficeObject deck;
                            if (ownsPpt && warmPptDeck is not null && string.Equals(warmPptSource, input, StringComparison.OrdinalIgnoreCase)
                                && warmPptSize == sz && warmPptMtime == mt && warmPptCopy is not null && File.Exists(warmPptCopy))
                            {
                                deck = new NativeMediaCommand.OfficeObject(warmPptDeck, com);
                            }
                            else
                            {
                                CloseWarmHandle(ref warmPptDeck, ref warmPptSource, ref warmPptCopy, "Close");
                                Directory.CreateDirectory(warmCacheDir);
                                string copy = Path.Combine(warmCacheDir, $"ppt-{Guid.NewGuid():N}{ext}");
                                source.Position = 0;
                                using (var writer = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan))
                                    source.CopyTo(writer, 128 * 1024);
                                var decks = app.Object("Presentations");
                                int? security = null;
                                if (ownsPpt)
                                {
                                    try { security = app.Get<int>("AutomationSecurity"); app.Set("AutomationSecurity", 3); } catch { security = null; }
                                }
                                try
                                {
                                    deck = decks.Object("Open", true, copy, -1, -1, 0);
                                    if (ownsPpt)
                                    {
                                        warmPptDeck = deck.Value;
                                        warmPptSource = input;
                                        warmPptCopy = copy;
                                        warmPptSize = sz;
                                        warmPptMtime = mt;
                                    }
                                    else
                                    {
                                        transientDeck = deck;
                                        transientCopy = copy;
                                    }
                                }
                                catch
                                {
                                    try { File.Delete(copy); } catch { }
                                    throw;
                                }
                                finally
                                {
                                    if (ownsPpt && security.HasValue)
                                    {
                                        try { app.Set("AutomationSecurity", security.Value); } catch { }
                                    }
                                }
                            }
                            var slides = deck.Object("Slides");
                            int count = slides.Get<int>("Count");
                            if (count is < 1 or > 5000) throw new InvalidDataException("Unsupported presentation slide count.");
                            int targetSlide = Math.Clamp(first, 1, count);
                            var setup = deck.Object("PageSetup");
                            double w = Convert.ToDouble(setup.Get<object>("SlideWidth"));
                            double h = Convert.ToDouble(setup.Get<object>("SlideHeight"));
                            double scale = edge / Math.Max(w, h);
                            int width = Math.Max(1, (int)Math.Round(w * scale));
                            int height = Math.Max(1, (int)Math.Round(h * scale));
                            var slide = slides.Object("Item", true, targetSlide);
                            var transition = slide.Object("SlideShowTransition");
                            bool hidden = transition.Get<int>("Hidden") == -1;
                            string path = Path.Combine(output, "page.png");
                            var raw = Path.Combine(output, "raw.png");
                            slide.Call("Export", raw, "PNG", width, height);
                            var ihdr = new byte[29];
                            using (var rawPin = NativeMediaCommand.OpenPinnedFilePublic(raw, 32L * 1024 * 1024))
                            {
                                int headerRead = rawPin.ReadAtLeast(ihdr, 29, throwOnEndOfStream: false);
                                if (headerRead < 29 || !NativeMediaCommand.IsCanonicalPngHeader(ihdr, width, height))
                                {
                                    rawPin.Dispose();
                                    NativeMediaCommand.CanonicalSlidePublic(raw, path, width, height);
                                    File.Delete(raw);
                                }
                                else
                                {
                                    rawPin.Dispose();
                                    File.Move(raw, path);
                                }
                            }
                            return new
                            {
                                protocol = 1,
                                inputPath = input,
                                state = "done",
                                reason = "",
                                officeVersion = version,
                                slideCount = count,
                                renderPolicy = "powerpoint-slide-export-png-v1",
                                slides = new[] { new { number = targetSlide, width, height, hidden, artifact = "page.png" } }
                            };
                        }
                        finally
                        {
                            if (transientDeck is not null)
                            {
                                try { transientDeck.Call("Close"); } catch { }
                            }
                            for (int n = com.Count - 1; n >= 0; n--)
                                if (!ReferenceEquals(com[n], pptApp) && !ReferenceEquals(com[n], warmPptDeck) && Marshal.IsComObject(com[n]))
                                    try { Marshal.FinalReleaseComObject(com[n]); } catch { }
                            if (transientCopy is not null) { try { File.Delete(transientCopy); } catch { } }
                        }
                    }
                    catch (COMException) when (attempt == 0)
                    {
                        CloseWarmHandle(ref warmPptDeck, ref warmPptSource, ref warmPptCopy, "Close");
                        bool wasOwned = ownsPpt;
                        ownsPpt = false;
                        ReleaseCom(ref pptApp, ref pptJobHandle, ref pptPid, quit: wasOwned, "Presentations", saveFalseArg: false);
                    }
                }
                throw new IOException("PowerPoint automation failed.");
            }
            finally
            {
                try { pptMutex.ReleaseMutex(); } catch { }
            }
        }

        private object EnsureWord()
        {
            if (wordApp is not null) return wordApp;
            (wordApp, ownsWord) = NativeMediaCommand.AcquireInteractiveOfficeApp(
                "Word.Application", "WINWORD", "Documents", "Microsoft Word is not installed.", ref wordJobHandle, out wordPid);
            if (ownsWord)
            {
                var refs = new List<object>();
                try
                {
                    var app = new NativeMediaCommand.OfficeObject(wordApp, refs);
                    app.Set("Visible", false);
                    try { app.Set("DisplayAlerts", 0); } catch { }
                    try { app.Set("AutomationSecurity", 3); } catch { }
                }
                finally
                {
                    for (int n = refs.Count - 1; n >= 0; n--)
                        if (Marshal.IsComObject(refs[n])) Marshal.FinalReleaseComObject(refs[n]);
                }
            }
            return wordApp;
        }

        private object EnsureExcel()
        {
            if (excelApp is not null) return excelApp;
            (excelApp, ownsExcel) = NativeMediaCommand.AcquireInteractiveOfficeApp(
                "Excel.Application", "EXCEL", "Workbooks", "Microsoft Excel is not installed.", ref excelJobHandle, out excelPid);
            if (ownsExcel)
            {
                var refs = new List<object>();
                try
                {
                    var app = new NativeMediaCommand.OfficeObject(excelApp, refs);
                    app.Set("Visible", false);
                    try { app.Set("DisplayAlerts", false); } catch { }
                    try { app.Set("ScreenUpdating", false); } catch { }
                    try { app.Set("EnableEvents", false); } catch { }
                    try { app.Set("AutomationSecurity", 3); } catch { }
                }
                finally
                {
                    for (int n = refs.Count - 1; n >= 0; n--)
                        if (Marshal.IsComObject(refs[n])) Marshal.FinalReleaseComObject(refs[n]);
                }
            }
            return excelApp;
        }

        private object EnsurePowerPoint()
        {
            if (pptApp is not null) return pptApp;
            (pptApp, ownsPpt) = NativeMediaCommand.AcquireInteractiveOfficeApp(
                "PowerPoint.Application", "POWERPNT", "Presentations", "Microsoft PowerPoint is not installed.", ref pptJobHandle, out pptPid);
            if (ownsPpt)
            {
                var refs = new List<object>();
                try
                {
                    var app = new NativeMediaCommand.OfficeObject(pptApp, refs);
                    try { app.Set("DisplayAlerts", 1); } catch { } // ppAlertsNone
                    try { app.Set("AutomationSecurity", 3); } catch { } // msoAutomationSecurityForceDisable
                }
                finally
                {
                    for (int n = refs.Count - 1; n >= 0; n--)
                        if (Marshal.IsComObject(refs[n])) Marshal.FinalReleaseComObject(refs[n]);
                }
            }
            return pptApp;
        }

        private IntPtr wordJobHandle;
        private IntPtr excelJobHandle;
        private IntPtr pptJobHandle;
        private int wordPid;
        private int excelPid;
        private int pptPid;

        private void ReleaseAllApps()
        {
            warmWordTotalPages = 0;
            CloseWarmHandle(ref warmWordDoc, ref warmWordSource, ref warmWordCopy, "Close", false);
            bool wasWord = ownsWord; ownsWord = false;
            ReleaseCom(ref wordApp, ref wordJobHandle, ref wordPid, quit: wasWord, "Documents", saveFalseArg: true);
            CloseWarmHandle(ref warmExcelBook, ref warmExcelSource, ref warmExcelCopy, "Close", false);
            bool wasExcel = ownsExcel; ownsExcel = false;
            ReleaseCom(ref excelApp, ref excelJobHandle, ref excelPid, quit: wasExcel, "Workbooks", saveFalseArg: false);
            CloseWarmHandle(ref warmPptDeck, ref warmPptSource, ref warmPptCopy, "Close");
            bool wasPpt = ownsPpt; ownsPpt = false;
            ReleaseCom(ref pptApp, ref pptJobHandle, ref pptPid, quit: wasPpt, "Presentations", saveFalseArg: false);
        }

        private static void ReleaseCom(ref object? comObj, ref IntPtr jobHandle, ref int ownedPid, bool quit, string docsCollectionProp, bool saveFalseArg = false)
        {
            int pid = Interlocked.Exchange(ref ownedPid, 0);
            NativeMediaCommand.ReleaseOwnedOfficeApp(ref comObj, ref jobHandle, quit, docsCollectionProp, saveFalseArg, waitForExitPid: pid);
            bool hadActiveJob = jobHandle != IntPtr.Zero;
            NativeMediaCommand.CloseOfficeJobHandle(ref jobHandle);
            if (hadActiveJob && pid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    proc.WaitForExit(1500);
                }
                catch { }
            }
        }

        internal void Shutdown()
        {
            idleTimer.Dispose();
            queue.CompleteAdding();
            staThread.Join(3000);
            NativeMediaCommand.CloseOfficeJobHandle(ref wordJobHandle);
            NativeMediaCommand.CloseOfficeJobHandle(ref excelJobHandle);
            NativeMediaCommand.CloseOfficeJobHandle(ref pptJobHandle);
            if (staThread.IsAlive) staThread.Join(500);
            try { if (Directory.Exists(warmCacheDir)) Directory.Delete(warmCacheDir, recursive: true); } catch { }
        }

        public void Dispose() => Shutdown();
    }
}

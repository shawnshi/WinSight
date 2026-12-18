using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Windows.Data.Pdf;
using WinSight.Infrastructure.Media;

namespace WinSight.InferenceHost;

internal static class WarmImageServer
{
    private const int MaxRequestBytes = 64 * 1024;
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class PdfCacheState
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal PdfDocument? Document;
        internal IDisposable? Stream;
        internal string? Path;
        internal long Size = -1;
        internal DateTime Mtime = DateTime.MinValue;

        internal void ClearCached()
        {
            Document = null;
            Stream?.Dispose();
            Stream = null;
            Path = null;
            Size = -1;
            Mtime = DateTime.MinValue;
        }
    }

    internal static int Run(int? maxOcrWorkers = null)
    {
        var warmOcrPool = new WarmOcrHostPool(maxOcrWorkers);
        var pdfCache = new PdfCacheState();
        using var inflightGate = new SemaphoreSlim(warmOcrPool.MaxWorkers, warmOcrPool.MaxWorkers);
        var activeTasks = new HashSet<Task>();
        var tasksLock = new object();
        var stdoutLock = new object();
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        var strictUtf8 = new UTF8Encoding(false, true);
        var readChunk = new byte[16384];
        int chunkPos = 0, chunkAvail = 0;
        using var lineBuffer = new MemoryStream(4096);

        void WriteLocked(JsonElement? id, bool ok, string? payload, string? error)
        {
            lock (stdoutLock)
                WriteResponse(stdout, id, ok, payload, error);
        }

        WriteLine(stdout, "{\"ready\":true,\"protocol\":1}"u8);

        try
        {
            while (true)
            {
                var (hasLine, oversized) = ReadLine(stdin, readChunk, ref chunkPos, ref chunkAvail, lineBuffer);
                if (!hasLine) break;

                JsonElement? idClone = null;
                try
                {
                    if (oversized) throw new InvalidDataException("Image stdio request exceeds 16 KiB.");
                    int len = checked((int)lineBuffer.Length);
                    var buf = lineBuffer.GetBuffer();
                    if (len > 0 && buf[len - 1] == (byte)'\r') len--;
                    if (IsAllWhitespace(buf.AsSpan(0, len))) continue;

                    _ = strictUtf8.GetCharCount(buf, 0, len);
                    using var doc = JsonDocument.Parse(buf.AsMemory(0, len), new JsonDocumentOptions { MaxDepth = 6 });
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Request must be a JSON object.");

                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    string? op = null;
                    string? requestPath = null;
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (!seen.Add(prop.Name)) throw new InvalidDataException("Duplicate request property.");
                        switch (prop.Name)
                        {
                            case "id":
                                if (prop.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String or JsonValueKind.Null))
                                    throw new InvalidDataException("Invalid request id.");
                                idClone = prop.Value.Clone();
                                break;
                            case "op" when prop.Value.ValueKind == JsonValueKind.String:
                                op = prop.Value.GetString();
                                break;
                            case "requestPath" when prop.Value.ValueKind == JsonValueKind.String:
                                requestPath = prop.Value.GetString();
                                break;
                            default:
                                throw new InvalidDataException("Unknown or invalid property.");
                        }
                    }

                    if (op == "quit" && requestPath is null)
                    {
                        Task[] pending;
                        lock (tasksLock) pending = [.. activeTasks];
                        if (pending.Length > 0)
                            Task.WhenAll(pending).GetAwaiter().GetResult();

                        try
                        {
                            pdfCache.ClearCached();
                            warmOcrPool.DisposeAsync().AsTask().GetAwaiter().GetResult();
                            WriteLocked(idClone, ok: true, payload: null, error: null);
                            return 0;
                        }
                        catch (Exception ex)
                        {
                            WriteLocked(idClone, ok: false, payload: null, error: $"{ex.GetType().Name}: {ex.Message}");
                            Console.Error.WriteLine($"warm-image-server-quit-error:{ex.GetType().Name}:{ex.Message}");
                            return 1;
                        }
                    }
                    if (string.IsNullOrEmpty(requestPath))
                        throw new InvalidDataException("Expected requestPath.");
                    if (op is not ("inspect-image" or "render-pdf-page" or "ocr-pdf-page"))
                        throw new InvalidDataException("Expected inspect-image, render-pdf-page, or ocr-pdf-page with requestPath.");

                    inflightGate.Wait();
                    var capturedId = idClone;
                    var capturedOp = op;
                    var capturedReq = requestPath;
                    Task? workTask = null;
                    lock (tasksLock)
                    {
                        workTask = Task.Run(async () =>
                        {
                            try
                            {
                                string payload;
                                if (capturedOp == "inspect-image")
                                {
                                    var result = await NativeMediaCommand.RunImageInspectRequestFileAsync(capturedReq, warmOcrPool, CancellationToken.None).ConfigureAwait(false);
                                    payload = JsonSerializer.Serialize(result, CamelJson);
                                }
                                else if (capturedOp == "render-pdf-page")
                                {
                                    var result = await RenderPdfWarmAsync(capturedReq, pdfCache).ConfigureAwait(false);
                                    payload = JsonSerializer.Serialize(result, CamelJson);
                                }
                                else
                                {
                                    var result = await OcrPdfWarmAsync(capturedReq, pdfCache, warmOcrPool).ConfigureAwait(false);
                                    payload = JsonSerializer.Serialize(result, CamelJson);
                                }
                                WriteLocked(capturedId, ok: true, payload: payload, error: null);
                            }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                or JsonException or ArgumentException or NotSupportedException or Win32Exception or COMException or DecoderFallbackException
                                or OperationCanceledException or TimeoutException or MediaTerminationException)
                            {
                                WriteLocked(capturedId, ok: false, payload: null, error: $"{ex.GetType().Name}: {ex.Message}");
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine($"warm-image-server-task-error:{ex.GetType().Name}:{ex.Message}");
                                WriteLocked(capturedId, ok: false, payload: null, error: $"{ex.GetType().Name}: {ex.Message}");
                            }
                            finally
                            {
                                inflightGate.Release();
                                lock (tasksLock) activeTasks.Remove(workTask!);
                            }
                        });
                        activeTasks.Add(workTask);
                    }
                }
                catch (MediaTerminationException ex)
                {
                    WriteLocked(idClone, ok: false, payload: null, error: $"{ex.GetType().Name}: {ex.Message}");
                    return 1;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or JsonException or ArgumentException or NotSupportedException or Win32Exception or COMException or DecoderFallbackException
                    or OperationCanceledException or TimeoutException)
                {
                    WriteLocked(idClone, ok: false, payload: null, error: $"{ex.GetType().Name}: {ex.Message}");
                }
            }

            Task[] remaining;
            lock (tasksLock) remaining = [.. activeTasks];
            if (remaining.Length > 0)
                Task.WhenAll(remaining).GetAwaiter().GetResult();

            warmOcrPool.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warm-image-server-error:{ex.GetType().Name}:{ex.Message}");
            return 1;
        }
        finally
        {
            Task[] cleanupWait;
            lock (tasksLock) cleanupWait = [.. activeTasks];
            try { if (cleanupWait.Length > 0) Task.WhenAll(cleanupWait).Wait(TimeSpan.FromSeconds(2)); } catch { }
            pdfCache.ClearCached();
            pdfCache.Gate.Dispose();
            try { warmOcrPool.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
    }

    private static async Task<NativePdfPageResult> RenderPdfWarmAsync(string requestPath, PdfCacheState cache)
    {
        var validatedReq = NativeMediaCommand.ValidateLocalPathPublic(requestPath);
        NativeMediaCommand.ValidateAncestors(validatedReq, includeLeaf: true);
        byte[] bytes;
        using (var pin = NativeMediaCommand.OpenPinnedFilePublic(validatedReq, 64 * 1024))
        {
            bytes = new byte[checked((int)pin.Length)];
            await pin.ReadExactlyAsync(bytes).ConfigureAwait(false);
        }
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("PDF page request must be an object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in json.RootElement.EnumerateObject())
        {
            if (property.Name is not ("protocol" or "inputPath" or "outputDirectory" or "pageNumber" or "maxEdge") || !fields.TryAdd(property.Name, property.Value))
                throw new JsonException("Unknown/duplicate PDF page request member.");
        }
        if (fields.Count != 5 || !fields["protocol"].TryGetInt32(out var protocol) || protocol != 1
            || !fields["pageNumber"].TryGetInt32(out var number) || number is < 1 or > 5000
            || !fields["maxEdge"].TryGetInt32(out var edge) || edge is < 256 or > 2600)
            throw new JsonException("Invalid PDF page protocol/number/edge.");
        if (fields["inputPath"].ValueKind != JsonValueKind.String || fields["outputDirectory"].ValueKind != JsonValueKind.String)
            throw new JsonException("PDF page paths must be strings.");

        var sourcePath = NativeMediaCommand.ValidateLocalPathPublic(fields["inputPath"].GetString()!);
        var outputPath = NativeMediaCommand.ValidateLocalPathPublic(fields["outputDirectory"].GetString()!);
        NativeMediaCommand.ValidateAncestors(sourcePath, includeLeaf: true);
        NativeMediaCommand.ValidateAncestors(outputPath, includeLeaf: false);
        if (Path.Exists(outputPath)) throw new IOException("PDF output directory must be new.");

        var fi = new FileInfo(sourcePath);
        if (!fi.Exists || fi.Length is <= 0 or > 256L * 1024 * 1024)
            throw new IOException("PDF source missing or exceeds 256 MiB.");

        await cache.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (cache.Document is null || !string.Equals(cache.Path, sourcePath, StringComparison.OrdinalIgnoreCase)
                || cache.Size != fi.Length || cache.Mtime != fi.LastWriteTimeUtc)
            {
                cache.ClearCached();
                using var sourcePin = NativeMediaCommand.OpenPinnedFilePublic(sourcePath, 256L * 1024 * 1024);
                var (doc, stream) = await NativeMediaCommand.LoadPdfSafeWithStreamAsync(sourcePath, sourcePin.Length, CancellationToken.None).ConfigureAwait(false);
                cache.Document = doc;
                cache.Stream = stream;
                cache.Path = sourcePath;
                cache.Size = fi.Length;
                cache.Mtime = fi.LastWriteTimeUtc;
            }

            if (number < 1 || number > cache.Document.PageCount)
                throw new ArgumentOutOfRangeException(nameof(number), "PDF page is outside the source.");

            using var page = cache.Document.GetPage((uint)(number - 1));
            var (width, height) = await NativeMediaCommand.RenderPdfPageToOutputAsync(page, edge, outputPath, CancellationToken.None).ConfigureAwait(false);
            return new(1, sourcePath, number, cache.Document.PageCount, width, height, "winrt-pdf-dip-normalized-v1", "page.png");
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    private sealed record OcrPdfPageWarmResult(
        int Protocol,
        string InputPath,
        int PageNumber,
        uint PageCount,
        uint PixelWidth,
        uint PixelHeight,
        string RenderPolicy,
        string? Artifact,
        string OcrText,
        bool OcrTruncated,
        IReadOnlyList<OcrRegionRect> OcrRegions,
        bool OcrRegionsTruncated,
        string OcrEngine,
        string OcrEngineVersion,
        string OcrModelProfile);

    private static async Task<OcrPdfPageWarmResult> OcrPdfWarmAsync(string requestPath, PdfCacheState cache, WarmOcrHostPool warmOcrPool)
    {
        var validatedReq = NativeMediaCommand.ValidateLocalPathPublic(requestPath);
        NativeMediaCommand.ValidateAncestors(validatedReq, includeLeaf: true);
        byte[] bytes;
        using (var pin = NativeMediaCommand.OpenPinnedFilePublic(validatedReq, 64 * 1024))
        {
            bytes = new byte[checked((int)pin.Length)];
            await pin.ReadExactlyAsync(bytes).ConfigureAwait(false);
        }
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("PDF OCR page request must be an object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in json.RootElement.EnumerateObject())
        {
            if (property.Name is not ("protocol" or "inputPath" or "outputDirectory" or "pageNumber" or "maxEdge" or "savePngMode") || !fields.TryAdd(property.Name, property.Value))
                throw new JsonException("Unknown/duplicate PDF OCR page request member.");
        }
        if (!fields.TryGetValue("protocol", out var protoEl) || !protoEl.TryGetInt32(out var protocol) || protocol != 1
            || !fields.TryGetValue("pageNumber", out var pageEl) || !pageEl.TryGetInt32(out var number) || number is < 1 or > 5000
            || !fields.TryGetValue("maxEdge", out var edgeEl) || !edgeEl.TryGetInt32(out var edge) || edge is < 256 or > 2600
            || !fields.TryGetValue("inputPath", out var inEl) || inEl.ValueKind != JsonValueKind.String
            || !fields.TryGetValue("outputDirectory", out var outEl) || outEl.ValueKind != JsonValueKind.String)
            throw new JsonException("Invalid PDF OCR page request.");
        string savePngMode = fields.TryGetValue("savePngMode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String
            ? modeEl.GetString()!
            : "always";
        if (savePngMode is not ("always" or "short_text" or "never"))
            throw new JsonException("Invalid savePngMode.");

        var sourcePath = NativeMediaCommand.ValidateLocalPathPublic(inEl.GetString()!);
        var outputPath = NativeMediaCommand.ValidateLocalPathPublic(outEl.GetString()!);
        NativeMediaCommand.ValidateAncestors(sourcePath, includeLeaf: true);
        NativeMediaCommand.ValidateAncestors(outputPath, includeLeaf: false);
        if (Path.Exists(outputPath)) throw new IOException("PDF output directory must be new.");

        var fi = new FileInfo(sourcePath);
        if (!fi.Exists || fi.Length is <= 0 or > 256L * 1024 * 1024)
            throw new IOException("PDF source missing or exceeds 256 MiB.");

        Windows.Graphics.Imaging.SoftwareBitmap bitmap;
        uint width, height, pageCount;
        await cache.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (cache.Document is null || !string.Equals(cache.Path, sourcePath, StringComparison.OrdinalIgnoreCase)
                || cache.Size != fi.Length || cache.Mtime != fi.LastWriteTimeUtc)
            {
                cache.ClearCached();
                using var sourcePin = NativeMediaCommand.OpenPinnedFilePublic(sourcePath, 256L * 1024 * 1024);
                var (doc, stream) = await NativeMediaCommand.LoadPdfSafeWithStreamAsync(sourcePath, sourcePin.Length, CancellationToken.None).ConfigureAwait(false);
                cache.Document = doc;
                cache.Stream = stream;
                cache.Path = sourcePath;
                cache.Size = fi.Length;
                cache.Mtime = fi.LastWriteTimeUtc;
            }

            if (number < 1 || number > cache.Document.PageCount)
                throw new ArgumentOutOfRangeException(nameof(number), "PDF page is outside the source.");

            pageCount = cache.Document.PageCount;
            using var page = cache.Document.GetPage((uint)(number - 1));
            (bitmap, width, height) = await NativeMediaCommand.RenderPdfPageToBitmapAsync(page, edge, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            cache.Gate.Release();
        }

        using (bitmap)
        {
            var ocr = await warmOcrPool.RunAsync(bitmap, CancellationToken.None, uprightHint: true).ConfigureAwait(false);
            string? artifact = null;
            bool needPng = savePngMode == "always" || (savePngMode == "short_text" && ocr.Text.Trim().Length < 80);
            if (needPng)
            {
                await NativeMediaCommand.SavePdfBitmapAsPngAsync(bitmap, outputPath, CancellationToken.None).ConfigureAwait(false);
                artifact = "page.png";
            }
            return new OcrPdfPageWarmResult(
                1,
                sourcePath,
                number,
                pageCount,
                width,
                height,
                "winrt-pdf-dip-normalized-v1",
                artifact,
                ocr.Text,
                ocr.Truncated,
                ocr.Regions,
                ocr.RegionsTruncated,
                WinSight.Shared.OcrIdentity.Engine,
                WinSight.Shared.OcrIdentity.EngineVersion,
                WinSight.Shared.OcrIdentity.ModelProfile);
        }
    }

    private static bool IsAllWhitespace(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        return true;
    }

    private static void WriteResponse(Stream stdout, JsonElement? id, bool ok, string? payload, string? error)
    {
        using var ms = new MemoryStream(payload is not null ? payload.Length + 64 : 128);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            if (id.HasValue)
            {
                writer.WritePropertyName("id");
                id.Value.WriteTo(writer);
            }
            else
            {
                writer.WriteNull("id");
            }
            writer.WriteBoolean("ok", ok);
            if (payload is not null) writer.WriteString("payload", payload);
            if (error is not null) writer.WriteString("error", error);
            writer.WriteEndObject();
        }
        WriteLine(stdout, ms.GetBuffer().AsSpan(0, checked((int)ms.Length)));
    }

    private static void WriteLine(Stream stdout, ReadOnlySpan<byte> utf8)
    {
        stdout.Write(utf8);
        stdout.WriteByte(10);
        stdout.Flush();
    }

    private static (bool HasLine, bool Oversized) ReadLine(Stream input, byte[] chunk, ref int pos, ref int avail, MemoryStream buffer)
    {
        buffer.SetLength(0);
        var oversized = false;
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
                if (buffer.Length + copyCount <= MaxRequestBytes)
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
}

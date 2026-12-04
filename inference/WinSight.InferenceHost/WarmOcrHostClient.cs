using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Graphics.Imaging;
using WinSight.Infrastructure.Media;

namespace WinSight.InferenceHost;

internal sealed class WarmOcrHostClient : IAsyncDisposable
{
    private const int MaxRequestsPerWorker = 250;
    private const long MaxWorkerPrivateMemoryBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan MaxWorkerIdle = TimeSpan.FromMinutes(3);
    private const int MaxReplyBytes = 160 * 1024;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan TerminationTimeout = TimeSpan.FromSeconds(2);

    private const int ShmCapacityBytes = 32 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object disposeSync = new();
    private readonly List<Exception> settlementErrors = [];
    private WindowsPersistentStdioWorker? worker;
    private FileStream? executablePin;
    private MemoryMappedFile? shmFile;
    private MemoryMappedViewAccessor? shmView;
    private string? shmName;
    private byte[]? shmStagingBuffer;
    private int requestCount;
    private DateTime lastUsedUtc = DateTime.MinValue;
    private long nextId;
    private bool disposed;
    private Task? disposalTask;

    internal async Task<OcrWorkerResult> RunAsync(SoftwareBitmap pixels, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (settlementErrors.Count != 0)
                throw new MediaTerminationException("Warm OCR worker has retained unsettled resources.", new AggregateException(settlementErrors));

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RequestTimeout);
            var token = deadline.Token;

            await EnsureStartedAsync(token).ConfigureAwait(false);

            var reqId = ++nextId;
            string? directory = null;
            byte[] payload;
            if (TryStageSharedMemoryFrame(pixels, out var width, out var height, out var stride, out var byteLength, out var mapName))
            {
                payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id = reqId,
                    op = "inspect-ocr-shm",
                    mapName,
                    width,
                    height,
                    stride,
                    byteLength
                });
            }
            else
            {
                directory = Directory.CreateTempSubdirectory("winsight-ocr-").FullName;
                var (_, requestPath) = await NativeMediaCommand.WriteOcrTaskFilesAsync(pixels, directory, token).ConfigureAwait(false);
                payload = JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, op = "inspect-ocr", requestPath });
            }

            bool retained = false;
            try
            {
                string replyLine;
                try
                {
                    await worker!.WriteLineAsync(payload, token).ConfigureAwait(false);
                    replyLine = await worker.ReadLineAsync(MaxReplyBytes, token).ConfigureAwait(false);
                }
                catch (Exception ioEx)
                {
                    retained = await ResetWorkerOnFaultAsync(directory).ConfigureAwait(false);
                    if (retained)
                        throw new MediaTerminationException("Warm OCR host failed to settle after I/O error.", ioEx);
                    throw;
                }

                OcrWorkerResult? parsed = null;
                string? workerError = null;
                try
                {
                    using var doc = JsonDocument.Parse(replyLine, new JsonDocumentOptions { MaxDepth = 6 });
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || !root.TryGetProperty("id", out var idProp)
                        || idProp.ValueKind != JsonValueKind.Number
                        || !idProp.TryGetInt64(out var replyId)
                        || replyId != reqId
                        || !root.TryGetProperty("ok", out var okProp)
                        || okProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw new InvalidDataException("Malformed OCR stdio response envelope.");
                    }

                    if (!okProp.GetBoolean())
                    {
                        workerError = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                            ? errProp.GetString()
                            : "OCR worker failed.";
                        workerError ??= "OCR worker failed.";
                    }
                    else
                    {
                        if (!root.TryGetProperty("result", out var resultProp) || resultProp.ValueKind != JsonValueKind.Object)
                            throw new InvalidDataException("OCR stdio response missing result object.");

                        parsed = NativeMediaCommand.ParseOcrWorkerReply(resultProp.GetRawText());
                    }
                }
                catch (Exception ex)
                {
                    retained = await ResetWorkerOnFaultAsync(directory).ConfigureAwait(false);
                    if (retained)
                        throw new MediaTerminationException("Warm OCR host failed to settle after malformed protocol reply.", ex);
                    if (ex is JsonException)
                        throw new InvalidDataException("OCR worker emitted invalid JSON.", ex);
                    throw;
                }

                if (workerError is not null || parsed is null)
                    throw new InvalidDataException(workerError ?? "OCR worker failed.");

                requestCount++;
                lastUsedUtc = DateTime.UtcNow;
                long pmBytes = worker?.TryGetPrivateMemoryBytes() ?? 0;
                if (requestCount >= MaxRequestsPerWorker || pmBytes >= MaxWorkerPrivateMemoryBytes)
                    await RetireWorkerGracefullyAsync().ConfigureAwait(false);
                return parsed;
            }
            finally
            {
                if (!retained && directory is not null)
                {
                    try { Directory.Delete(directory, recursive: true); } catch { }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryStageSharedMemoryFrame(
        SoftwareBitmap pixels,
        out int width,
        out int height,
        out int stride,
        out int byteLength,
        out string mapName)
    {
        width = pixels.PixelWidth;
        height = pixels.PixelHeight;
        stride = checked(width * 4);
        byteLength = checked(stride * height);
        mapName = "";

        if (width is <= 0 or > 2600 || height is <= 0 or > 2600
            || (long)width * height > 6_760_000
            || byteLength <= 0 || byteLength > ShmCapacityBytes)
        {
            return false;
        }

        SoftwareBitmap? converted = null;
        try
        {
            var bgra = pixels;
            if (pixels.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || pixels.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
            {
                converted = SoftwareBitmap.Convert(pixels, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                bgra = converted;
            }

            if (shmFile is null || shmView is null || shmName is null)
            {
                string name = $"Local\\WinSight-Ocr-{Environment.ProcessId}-{Guid.NewGuid():N}";
                var file = MemoryMappedFile.CreateNew(name, ShmCapacityBytes, MemoryMappedFileAccess.ReadWrite);
                try
                {
                    var view = file.CreateViewAccessor(0, ShmCapacityBytes, MemoryMappedFileAccess.ReadWrite);
                    shmFile = file;
                    shmView = view;
                    shmName = name;
                }
                catch
                {
                    file.Dispose();
                    throw;
                }
            }

            if (shmStagingBuffer is null || shmStagingBuffer.Length < byteLength)
                shmStagingBuffer = new byte[Math.Min(ShmCapacityBytes, Math.Max(byteLength, 4 * 1024 * 1024))];

            bgra.CopyToBuffer(shmStagingBuffer.AsBuffer(0, byteLength));
            shmView.WriteArray(0, shmStagingBuffer, 0, byteLength);
            mapName = shmName;
            return true;
        }
        catch
        {
            ReleaseSharedMemory();
            return false;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    private void ReleaseSharedMemory()
    {
        try { shmView?.Dispose(); } catch { }
        try { shmFile?.Dispose(); } catch { }
        shmView = null;
        shmFile = null;
        shmName = null;
        shmStagingBuffer = null;
    }

    private async Task EnsureStartedAsync(CancellationToken token)
    {
        if (worker is { IsAlive: true })
        {
            if (lastUsedUtc != DateTime.MinValue && DateTime.UtcNow - lastUsedUtc >= MaxWorkerIdle)
                await RetireWorkerGracefullyAsync().ConfigureAwait(false);
            else
                return;
        }
        if (worker is not null)
        {
            if (await ResetWorkerOnFaultAsync(extraRetainedDirectory: null).ConfigureAwait(false))
                throw new MediaTerminationException("Warm OCR host failed to settle prior worker before restart.", new AggregateException(settlementErrors));
        }

        var executable = NativeMediaCommand.ValidateLocalPathPublic(Path.Combine(AppContext.BaseDirectory, "ocr", "WinSight.OcrHost.exe"));
        var pin = NativeMediaCommand.OpenPinnedFilePublic(executable, 8 * 1024 * 1024);
        WindowsPersistentStdioWorker? candidate = null;
        try
        {
            candidate = WindowsPersistentStdioWorker.Start(executable, "--ocr-stdio", Path.GetDirectoryName(executable)!, TerminationTimeout);
            using var startDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            startDeadline.CancelAfter(StartupTimeout);
            var readyLine = await candidate.ReadLineAsync(16 * 1024, startDeadline.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(readyLine, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ready", out var readyProp) || readyProp.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("protocol", out var protoProp) || protoProp.ValueKind != JsonValueKind.Number || protoProp.GetInt32() != 2)
            {
                throw new InvalidDataException("Warm OCR host failed startup handshake.");
            }
            worker = candidate;
            executablePin = pin;
            requestCount = 0;
            lastUsedUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            bool retained = false;
            if (candidate is not null)
            {
                try
                {
                    await candidate.TerminateAndConfirmAsync(TerminationTimeout).ConfigureAwait(false);
                    candidate.Dispose();
                }
                catch (Exception termEx)
                {
                    MediaRetention.Keep(candidate, pin);
                    settlementErrors.Add(termEx);
                    retained = true;
                    throw new MediaTerminationException("Warm OCR host failed to settle after startup error.", new AggregateException(ex, termEx));
                }
            }
            if (!retained) pin.Dispose();
            if (ex is MediaTerminationException) throw;
            if (ex is OperationCanceledException && token.IsCancellationRequested) throw;
            throw new IOException($"Warm OCR host startup failed: {ex.Message}", ex);
        }
    }

    private async Task<bool> ResetWorkerOnFaultAsync(string? extraRetainedDirectory)
    {
        var current = worker;
        var pin = executablePin;
        worker = null;
        executablePin = null;
        requestCount = 0;
        if (current is null)
        {
            pin?.Dispose();
            return false;
        }
        try
        {
            await current.TerminateAndConfirmAsync(TerminationTimeout).ConfigureAwait(false);
            current.Dispose();
            pin?.Dispose();
            return false;
        }
        catch (Exception termEx)
        {
            MediaRetention.Keep(current, pin, extraRetainedDirectory);
            settlementErrors.Add(termEx);
            return true;
        }
    }

    private async Task RetireWorkerGracefullyAsync()
    {
        var current = worker;
        var pin = executablePin;
        worker = null;
        executablePin = null;
        requestCount = 0;
        if (current is null)
        {
            pin?.Dispose();
            return;
        }
        try
        {
            try
            {
                var quitPayload = JsonSerializer.SerializeToUtf8Bytes(new { id = ++nextId, op = "quit" });
                using var writeCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                if (current.IsAlive)
                    await current.WriteLineAsync(quitPayload, writeCancel.Token).ConfigureAwait(false);
            }
            catch { }
            await current.TryGracefulExitAsync(TimeSpan.FromSeconds(1), TerminationTimeout).ConfigureAwait(false);
            current.Dispose();
            pin?.Dispose();
        }
        catch (Exception termEx)
        {
            MediaRetention.Keep(current, pin);
            settlementErrors.Add(termEx);
            throw new MediaTerminationException("Warm OCR host shutdown did not settle.", termEx);
        }
    }

    public ValueTask DisposeAsync()
    {
        Task? pending;
        lock (disposeSync)
        {
            if (disposalTask is null)
            {
                disposed = true;
                disposalTask = DisposeCoreAsync();
            }
            pending = disposalTask;
        }
        return new ValueTask(pending);
    }

    private async Task DisposeCoreAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RetireWorkerGracefullyAsync().ConfigureAwait(false);
            if (settlementErrors.Count != 0)
                throw new MediaTerminationException("Warm OCR worker shutdown has retained unsettled resources.", new AggregateException(settlementErrors));
        }
        finally
        {
            ReleaseSharedMemory();
            gate.Release();
        }
    }
}

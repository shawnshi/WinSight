using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using WinSight.Infrastructure.Extraction;

namespace WinSight.Infrastructure.Media;

public sealed class NativeMediaProcessClient : IAsyncDisposable
{
    private const int MaxWarmImageRequests = 1000;
    private readonly string hostPath, workspacePath;
    private readonly TimeSpan requestTimeout, terminationTimeout;
    private readonly int maxOutputBytes;
    private readonly bool forceUnconfirmedTerminationForTesting;
    private readonly bool useWarmImageWorker;
    private readonly int? maxOcrWorkers;
    private readonly SemaphoreSlim worker = new(1, 1);
    private readonly SemaphoreSlim warmGate;
    private sealed class WarmWaiterEntry
    {
        private const int StateActive = 0;
        private const int StateDeferred = 1;
        private const int StateCompletedByReader = 2;

        internal readonly TaskCompletionSource<string> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int state;
        private MediaTaskFiles? deferredCleanup;

        internal bool TryDeferCleanup(MediaTaskFiles files)
        {
            if (Interlocked.CompareExchange(ref state, StateDeferred, StateActive) == StateActive)
            {
                Volatile.Write(ref deferredCleanup, files);
                return true;
            }
            return false;
        }

        internal bool TryCompleteByReader(out MediaTaskFiles? deferred)
        {
            int prior = Interlocked.Exchange(ref state, StateCompletedByReader);
            if (prior == StateDeferred)
            {
                deferred = Interlocked.Exchange(ref deferredCleanup, null);
                return false;
            }
            deferred = null;
            return true;
        }

        internal MediaTaskFiles? TakeDeferredCleanup() => Interlocked.Exchange(ref deferredCleanup, null);
    }

    private readonly SemaphoreSlim warmSessionGate = new(1, 1);
    private readonly SemaphoreSlim warmWriteGate = new(1, 1);
    private readonly ConcurrentDictionary<long, WarmWaiterEntry> warmWaiters = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly object gate = new();
    private readonly HashSet<TaskCompletionSource> operations = [];
    private readonly List<Exception> settlementErrors = [];
    private WindowsPersistentStdioWorker? warmImageWorker;
    private SafeFile? warmHostPin;
    private Task? warmReaderTask;
    private long warmGeneration;
    private int warmImageRequests;
    private long warmImageNextId;
    private bool disposed;
    private Task? disposal;

    public static int ResolveWarmConcurrency() => ResolveWarmConcurrency(null);

    public static int ResolveWarmConcurrency(int? maxWorkersOverride)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("WINSIGHT_OCR_WORKERS"), out int explicitWorkers) && explicitWorkers >= 1)
            return Math.Clamp(explicitWorkers, 1, 4);
        if (maxWorkersOverride is > 0)
            return Math.Clamp(maxWorkersOverride.Value, 1, 4);
        return Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
    }

    internal int EffectiveOcrWorkerSlots => maxOcrWorkers ?? 2;

    internal bool HasUnsettledResources
    {
        get { lock (gate) return settlementErrors.Count != 0; }
    }

    public NativeMediaProcessClient(NativeMediaProcessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        hostPath = MediaTaskFiles.LocalPath(options.HostExecutable);
        workspacePath = MediaTaskFiles.LocalPath(options.WorkspaceRoot);
        ValidateTimeout(options.RequestTimeout, nameof(options.RequestTimeout));
        ValidateTimeout(options.TerminationTimeout, nameof(options.TerminationTimeout));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxOutputBytes);
        requestTimeout = options.RequestTimeout;
        terminationTimeout = options.TerminationTimeout;
        maxOutputBytes = options.MaxOutputBytes;
        forceUnconfirmedTerminationForTesting = options.ForceUnconfirmedTerminationForTesting;
        useWarmImageWorker = options.UseWarmImageWorker;
        maxOcrWorkers = options.MaxOcrWorkers is > 0 ? Math.Clamp(options.MaxOcrWorkers.Value, 1, 4) : null;
        int warmConcurrency = ResolveWarmConcurrency(maxOcrWorkers);
        warmGate = new SemaphoreSlim(warmConcurrency, warmConcurrency);
    }

    public Task<NativeMediaArtifactLease> ExtractAsync(NativeMediaProcessRequest request, CancellationToken cancellationToken = default) =>
        ExtractAsync(request, NativeMediaOperation.Extract, cancellationToken);

    public Task<NativeMediaArtifactLease> ExtractSoundtrackAsync(NativeMediaProcessRequest request, CancellationToken cancellationToken = default) =>
        ExtractAsync(request, NativeMediaOperation.Soundtrack, cancellationToken);

    /// <summary>Returns a point-in-time snapshot; callers own source identity across later operations.</summary>
    public Task<NativeMediaInfo> InspectAsync(string sourcePath, string kind, CancellationToken cancellationToken = default) =>
        ExecuteAsync(NativeMediaOperation.Inspect, () =>
        {
            if (kind is not ("audio" or "video")) throw new ArgumentException("Inspect kind must be audio or video.", nameof(kind));
        }, () =>
        {
            sourcePath = MediaTaskFiles.LocalPath(sourcePath);
            return MediaTaskFiles.CreateInspect(hostPath, workspacePath, sourcePath, kind);
        }, (_, output, _) => NativeMediaProtocol.ParseInspect(output, sourcePath, kind), cancellationToken);

    public Task<NativeImageInspection> InspectImageAsync(string sourcePath, CancellationToken cancellationToken = default) =>
        InspectImageAsync(sourcePath, skipOcr: false, cancellationToken);

    public Task<NativeImageInspection> InspectImageAsync(string sourcePath, bool skipOcr, CancellationToken cancellationToken = default) =>
        ExecuteAsync(NativeMediaOperation.InspectImage, () => ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath), () =>
        {
            sourcePath = MediaTaskFiles.LocalPath(sourcePath);
            return MediaTaskFiles.CreateInspect(hostPath, workspacePath, sourcePath, "image", skipOcr);
        }, (_, output, _) => NativeImageInspection.Parse(output, sourcePath), cancellationToken);

    /// <summary>
    /// Reads the text of a legacy binary Office file (.doc/.xls/.ppt and template/show variants) in the isolated host, so a
    /// malformed OLE structure can end only that short-lived process.
    /// </summary>
    public Task<NativeLegacyOfficeText> ExtractLegacyOfficeTextAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var extension = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        return ExecuteAsync(NativeMediaOperation.ExtractLegacyText, () =>
        {
            if (extension is not ("doc" or "dot" or "docx" or "xls" or "xlt" or "xlsx" or "ppt" or "pot" or "pps" or "pptx"))
                throw new ArgumentException("Unsupported legacy Office extension.", nameof(sourcePath));
        }, () =>
        {
            sourcePath = MediaTaskFiles.LocalPath(sourcePath);
            return MediaTaskFiles.CreateInspect(hostPath, workspacePath, sourcePath, "legacy-office");
        }, (_, output, _) => NativeLegacyOfficeTextProtocol.Parse(output, extension), cancellationToken);
    }

    public Task<NativePdfPageLease> RenderPdfPageAsync(NativePdfPageRequest request, CancellationToken cancellationToken = default) =>
        ExecuteAsync(NativeMediaOperation.RenderPdfPage, () => { ArgumentNullException.ThrowIfNull(request); request.Validate(); },
            () =>
            {
                request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
                return MediaTaskFiles.CreatePdfPage(hostPath, workspacePath, request);
            }, (files, payload, token) => NativePdfPageLease.Parse(payload, request, files, token), cancellationToken);

    public async Task<NativePdfOcrPageResult> OcrPdfPageAsync(NativePdfPageRequest request, string savePngMode = "always", CancellationToken cancellationToken = default)
    {
        if (useWarmImageWorker)
        {
            return await ExecuteAsync(NativeMediaOperation.OcrPdfPage, () => { ArgumentNullException.ThrowIfNull(request); request.Validate(); },
                () =>
                {
                    request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
                    return MediaTaskFiles.CreateOcrPdfPage(hostPath, workspacePath, request, savePngMode);
                }, (files, payload, token) => NativePdfOcrPageResult.Parse(payload, request, files, token), cancellationToken).ConfigureAwait(false);
        }

        var lease = await RenderPdfPageAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            var inspection = await InspectImageAsync(lease.ArtifactPath, cancellationToken).ConfigureAwait(false);
            bool truncated = inspection.State != "done";
            bool keepPng = savePngMode == "always" || (savePngMode == "short_text" && inspection.OcrText.Trim().Length < 80);
            int pageNum = lease.PageNumber;
            int pageCount = lease.PageCount;
            int pw = lease.PixelWidth;
            int ph = lease.PixelHeight;
            if (!keepPng)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                lease = null!;
            }
            return new NativePdfOcrPageResult(
                keepPng ? lease : null,
                pageNum,
                pageCount,
                pw,
                ph,
                inspection.OcrText,
                truncated,
                inspection.OcrRegions,
                inspection.OcrRegionsTruncated);
        }
        catch
        {
            if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<NativePresentationLease> RenderPresentationAsync(NativePresentationRequest request, CancellationToken cancellationToken = default) =>
        ExecuteAsync(NativeMediaOperation.RenderPresentation, () => { ArgumentNullException.ThrowIfNull(request); request.Validate(); },
            () =>
            {
                request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
                return MediaTaskFiles.CreatePresentation(hostPath, workspacePath, request);
            }, (files, payload, token) => NativePresentationLease.Parse(payload, request, files, token), cancellationToken);

    public Task<NativePresentationLease> RenderPresentationPageAsync(NativePresentationPageRequest request,CancellationToken token=default) =>
        ExecuteAsync(NativeMediaOperation.RenderPresentationPage,()=>{ArgumentNullException.ThrowIfNull(request);request.Validate();},()=>
        {
            request=request with{SourcePath=MediaTaskFiles.LocalPath(request.SourcePath)};
            return MediaTaskFiles.CreatePresentationPage(hostPath,workspacePath,request);
        },(files,payload,ct)=>NativePresentationLease.ParsePage(payload,request,files,ct),token);
    public Task<NativeWordPageLease> RenderWordPageAsync(NativeWordPageRequest request, CancellationToken token = default) =>
        ExecuteAsync(NativeMediaOperation.RenderWordPage, () => { ArgumentNullException.ThrowIfNull(request); request.Validate(); }, () =>
        {
            request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
            return MediaTaskFiles.CreateWordPage(hostPath, workspacePath, request);
        }, (files, payload, ct) => NativeWordPageLease.Parse(payload, request, files, ct), token);
    public Task<NativeExcelPageLease> RenderExcelPageAsync(NativeExcelPageRequest request, CancellationToken token = default) =>
        ExecuteAsync(NativeMediaOperation.RenderExcelPage, () => { ArgumentNullException.ThrowIfNull(request); request.Validate(); }, () =>
        {
            request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
            return MediaTaskFiles.CreateExcelPage(hostPath, workspacePath, request);
        }, (files, payload, ct) => NativeExcelPageLease.Parse(payload, request, files, ct), token);
    public Task<NativeRasterPreviewLease> RenderRasterPreviewAsync(NativeRasterPreviewRequest request,CancellationToken token=default) =>
        ExecuteAsync(NativeMediaOperation.RenderRasterPreview,()=>{ArgumentNullException.ThrowIfNull(request);request.Validate();},()=>
        {
            request=request with{SourcePath=MediaTaskFiles.LocalPath(request.SourcePath)};
            return MediaTaskFiles.CreateRasterPreview(hostPath,workspacePath,request);
        },(files,payload,ct)=>NativeRasterPreviewLease.Parse(payload,request,files,ct),token);

    public Task<NativeOfficeNavigationResult> NavigateOfficeAsync(NativeOfficeNavigationRequest request,CancellationToken token=default) =>
        ExecuteAsync(NativeMediaOperation.OfficeNavigation,()=>{ArgumentNullException.ThrowIfNull(request);request.Validate();},()=>
        {
            request=request with{SourcePath=MediaTaskFiles.LocalPath(request.SourcePath)};
            return MediaTaskFiles.CreateOfficeNavigation(hostPath,workspacePath,request);
        },(files,payload,ct)=>{var result=NativeOfficeNavigationResult.Parse(payload,request);ct.ThrowIfCancellationRequested();files.AcknowledgeNavigation();return result;},token);

    private Task<NativeMediaArtifactLease> ExtractAsync(NativeMediaProcessRequest request, NativeMediaOperation operation,
        CancellationToken cancellationToken) => ExecuteAsync(operation, () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            ValidateRequest(request);
            if (operation == NativeMediaOperation.Soundtrack && request.Kind != "audio")
                throw new ArgumentException("Soundtrack kind must be audio.", nameof(request));
        }, () =>
        {
            request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
            return MediaTaskFiles.Create(hostPath, workspacePath, request);
        }, (files, output, token) =>
        {
            var parsed = NativeMediaProtocol.Parse(output, request);
            files.PinArtifact(parsed.Filename);
            NativeMediaProtocol.ValidateArtifact(files.ArtifactStream, request, output, token);
            return new NativeMediaArtifactLease(files, request, parsed);
        }, cancellationToken);

    private Task<T> ExecuteAsync<T>(NativeMediaOperation operation, Action validate, Func<MediaTaskFiles> prepare,
        Func<MediaTaskFiles, string, CancellationToken, T> consume, CancellationToken cancellationToken)
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (settlementErrors.Count != 0) throw new IOException("Native media client has retained unsettled resources.");
            cancellationToken.ThrowIfCancellationRequested();
            validate();
            if (operations.Count >= 16) throw new IOException("Native media admission limit (16) reached.");
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            operations.Add(completion);
        }
        return ExecuteCoreAsync(operation, prepare, consume, cancellationToken, completion);
    }

    private async Task<T> ExecuteCoreAsync<T>(NativeMediaOperation operation, Func<MediaTaskFiles> prepare,
        Func<MediaTaskFiles, string, CancellationToken, T> consume, CancellationToken callerToken, TaskCompletionSource completion)
    {
        using var deadline = new CancellationTokenSource(requestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token, shutdown.Token);
        MediaTaskFiles? files = null;
        WindowsNativeMediaProcess? process = null;
        bool useWarmStdio = useWarmImageWorker && operation is NativeMediaOperation.InspectImage or NativeMediaOperation.RenderPdfPage or NativeMediaOperation.OcrPdfPage;
        var activeGate = useWarmStdio ? warmGate : worker;
        var acquired = false;
        try
        {
            await activeGate.WaitAsync(linked.Token).ConfigureAwait(false);
            acquired = true;
            linked.Token.ThrowIfCancellationRequested();
            lock (gate)
                if (settlementErrors.Count != 0) throw new IOException("Native media client has retained unsettled resources.");
            files = prepare();
            linked.Token.ThrowIfCancellationRequested();
            string rawOutput;
            if (useWarmStdio)
            {
                string opName = operation switch
                {
                    NativeMediaOperation.RenderPdfPage => "render-pdf-page",
                    NativeMediaOperation.OcrPdfPage => "ocr-pdf-page",
                    _ => "inspect-image"
                };
                rawOutput = await ExecuteWarmImageAsync(opName, files, linked.Token, deadline.Token, () => files = null).ConfigureAwait(false);
            }
            else
            {
                process = WindowsNativeMediaProcess.Start(hostPath, files.RequestPath, files.TaskDirectory, terminationTimeout,
                    forceUnconfirmedTerminationForTesting, operation);
                var result = await process.RunAsync(operation == NativeMediaOperation.ExtractLegacyText ? NativeLegacyOfficeTextProtocol.MaxOutputBytes : maxOutputBytes, terminationTimeout, linked.Token).ConfigureAwait(false);
                process.Dispose(); process = null;
                // Successful, settled Office handoff is already committed remotely. A late local cancel must not hide it.
                // Nonzero/unknown results and all other operations retain their cancellation/retention behavior.
                bool officeCommitted=operation==NativeMediaOperation.OfficeNavigation&&result.ExitCode==0;
                if(!officeCommitted)linked.Token.ThrowIfCancellationRequested();
                if (result.ExitCode != 0)
                    throw new IOException($"Native media worker exited with code {result.ExitCode}. stderr: {result.Error}");
                rawOutput = result.Output;
                var committedValue = consume(files, rawOutput, officeCommitted ? CancellationToken.None : linked.Token);
                if (operation == NativeMediaOperation.OfficeNavigation)
                {
                    // A verified user handoff is committed, not an operation to roll back on a late cancel.
                    try { files.Cleanup(); }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                    {
                        string warning = $"Office handoff completed; cleanup failed, protections retained: {files.TaskDirectory}. Do not reopen automatically. {cleanup.Message}";
                        MediaRetention.Keep(files); files = null;
                        return (T)(object)(((NativeOfficeNavigationResult)(object)committedValue!) with { CleanupWarning = warning });
                    }
                    files = null; return committedValue;
                }
                linked.Token.ThrowIfCancellationRequested();
                MediaTaskFiles? nonWarmCleanup = null;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (operation is NativeMediaOperation.Inspect or NativeMediaOperation.InspectImage or NativeMediaOperation.ExtractLegacyText or NativeMediaOperation.OfficeNavigation)
                        nonWarmCleanup = files;
                    files = null;
                }
                nonWarmCleanup?.Cleanup();
                return committedValue;
            }

            linked.Token.ThrowIfCancellationRequested();
            T value = consume(files, rawOutput, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            bool shouldRetireWarm = useWarmStdio && Volatile.Read(ref warmImageRequests) >= MaxWarmImageRequests && warmWaiters.IsEmpty;
            MediaTaskFiles? cleanupFiles = null;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (operation == NativeMediaOperation.InspectImage
                    || (operation == NativeMediaOperation.OcrPdfPage && value is NativePdfOcrPageResult { PageLease: null }))
                    cleanupFiles = files;
                files = null;
            }
            cleanupFiles?.Cleanup();
            if (shouldRetireWarm)
                await RetireWarmImageWorkerGracefullyAsync().ConfigureAwait(false);
            return value;
        }
        catch (Exception ex)
        {
            Exception failure = ex;
            if (ex is DecoderFallbackException) failure = new InvalidDataException("Native media stdio is not strict UTF-8.", ex);
            if (ex is UnauthorizedAccessException) failure = new IOException("Native media path access failed.", ex);
            if (ex is OperationCanceledException)
            {
                if (callerToken.IsCancellationRequested) failure = new OperationCanceledException("Media request canceled by caller.", ex, callerToken);
                else if (deadline.IsCancellationRequested) failure = new TimeoutException("Native media request deadline exceeded (including queue).", ex);
                else failure = new ObjectDisposedException(nameof(NativeMediaProcessClient), "Client shutdown canceled the media request.");
            }
            if (ex is MediaTerminationException || process is { Settled: false })
            {
                MediaRetention.Keep(process, files);
                var retained = new IOException($"Media termination unconfirmed; task and protections retained: {files?.TaskDirectory}", failure);
                lock (gate) settlementErrors.Add(retained);
                throw retained;
            }
            process?.Dispose(); process = null;
            if (files is not null)
            {
                try { files.Cleanup(); files = null; }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    var retained = new IOException("Media request failed and cleanup did not settle.", new AggregateException(failure, cleanup));
                    lock (gate) settlementErrors.Add(retained);
                    throw retained;
                }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
        finally
        {
            if (acquired) activeGate.Release();
            lock (gate)
            {
                operations.Remove(completion);
                completion.SetResult();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new ValueTask(disposal);
            disposed = true;
            var pending = operations.Select(x => x.Task).ToArray();
            disposal = Task.Run(async () =>
            {
                shutdown.Cancel();
                await Task.WhenAll(pending).ConfigureAwait(false);
                await RetireWarmImageWorkerGracefullyAsync().ConfigureAwait(false);
                shutdown.Dispose();
                worker.Dispose();
                warmGate.Dispose();
                warmSessionGate.Dispose();
                warmWriteGate.Dispose();
                lock (gate)
                    if (settlementErrors.Count != 0)
                        throw new IOException("Media client shutdown has retained unsettled resources.", new AggregateException(settlementErrors));
            });
            return new ValueTask(disposal);
        }
    }

    private async Task<string> ExecuteWarmImageAsync(string opName, MediaTaskFiles files, CancellationToken token, CancellationToken deadlineToken, Action releaseFileOwnership)
    {
        WindowsPersistentStdioWorker sessionWorker;
        long generation;
        long reqId;
        var entry = new WarmWaiterEntry();
        await warmSessionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureWarmImageStartedLockedAsync(token).ConfigureAwait(false);
            sessionWorker = warmImageWorker!;
            generation = Volatile.Read(ref warmGeneration);
            reqId = Interlocked.Increment(ref warmImageNextId);
            warmWaiters[reqId] = entry;
        }
        finally
        {
            warmSessionGate.Release();
        }

        var reqBytes = JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, op = opName, requestPath = files.RequestPath });

        bool writeEntered = false;
        try
        {
            await warmWriteGate.WaitAsync(token).ConfigureAwait(false);
            writeEntered = true;
            try
            {
                if (!ReferenceEquals(warmImageWorker, sessionWorker))
                    throw new IOException("Warm image worker restarted before request write.");
                await sessionWorker.WriteLineAsync(reqBytes, token).ConfigureAwait(false);
            }
            finally
            {
                warmWriteGate.Release();
            }
        }
        catch (Exception ex)
        {
            warmWaiters.TryRemove(reqId, out _);
            if (writeEntered && (ex is not OperationCanceledException || deadlineToken.IsCancellationRequested || warmWaiters.IsEmpty))
                await ResetWarmImageWorkerOnFaultAsync(generation).ConfigureAwait(false);
            throw;
        }

        string replyLine;
        try
        {
            using var cancelReg = token.Register(() => entry.Tcs.TrySetCanceled(token));
            replyLine = await entry.Tcs.Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bool resetWorker = ex is InvalidDataException || deadlineToken.IsCancellationRequested || ex is not OperationCanceledException || warmWaiters.Count <= 1;
            if (resetWorker)
            {
                warmWaiters.TryRemove(reqId, out _);
                await ResetWarmImageWorkerOnFaultAsync(generation).ConfigureAwait(false);
            }
            else
            {
                // Shared worker remains alive processing this canceled request: defer TaskDirectory cleanup until reply/teardown.
                // Atomic state handoff ensures if the reader already claimed this waiter, caller cleans up immediately.
                if (entry.TryDeferCleanup(files))
                    releaseFileOwnership();
            }
            throw;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(replyLine, new JsonDocumentOptions { MaxDepth = 6 });
        }
        catch (JsonException ex)
        {
            await ResetWarmImageWorkerOnFaultAsync(generation).ConfigureAwait(false);
            throw new InvalidDataException("Warm image worker returned invalid JSON envelope.", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var idProp)
                || idProp.ValueKind != JsonValueKind.Number
                || !idProp.TryGetInt64(out var replyId)
                || replyId != reqId
                || !root.TryGetProperty("ok", out var okProp)
                || okProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                await ResetWarmImageWorkerOnFaultAsync(generation).ConfigureAwait(false);
                throw new InvalidDataException("Malformed warm image worker response envelope.");
            }

            if (!okProp.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                    ? errProp.GetString()
                    : "Unknown worker error.";
                throw new IOException($"Native media worker failed: {err}");
            }

            if (!root.TryGetProperty("payload", out var payloadProp) || payloadProp.ValueKind != JsonValueKind.String)
            {
                await ResetWarmImageWorkerOnFaultAsync(generation).ConfigureAwait(false);
                throw new InvalidDataException("Warm image worker reply missing string payload.");
            }

            var payload = payloadProp.GetString()!;
            if (Encoding.UTF8.GetByteCount(payload) > maxOutputBytes)
            {
                await ResetWarmImageWorkerOnFaultAsync(generation).ConfigureAwait(false);
                throw new InvalidDataException("Media output exceeds MaxOutputBytes.");
            }

            Interlocked.Increment(ref warmImageRequests);
            return payload;
        }
    }

    private async Task ReadWarmRepliesLoopAsync(WindowsPersistentStdioWorker targetWorker, int envelopeLimit)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                var line = await targetWorker.ReadLineAsync(envelopeLimit, CancellationToken.None).ConfigureAwait(false);
                long replyId;
                try
                {
                    using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 6 });
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || !root.TryGetProperty("id", out var idProp)
                        || idProp.ValueKind != JsonValueKind.Number
                        || !idProp.TryGetInt64(out replyId))
                    {
                        failure = new InvalidDataException("Malformed warm image worker response envelope.");
                        break;
                    }
                }
                catch (JsonException ex)
                {
                    failure = new InvalidDataException("Warm image worker returned invalid JSON envelope.", ex);
                    break;
                }

                if (warmWaiters.TryRemove(replyId, out var waiter))
                {
                    if (!waiter.TryCompleteByReader(out var deferred))
                    {
                        if (deferred is not null)
                        {
                            try { deferred.Cleanup(); } catch { }
                        }
                    }
                    else
                    {
                        waiter.Tcs.TrySetResult(line);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        failure ??= new IOException("Warm image worker stdout closed unexpectedly.");
        foreach (var kv in warmWaiters.ToArray())
        {
            if (kv.Value.TakeDeferredCleanup() is { } deferred)
            {
                warmWaiters.TryRemove(kv.Key, out _);
                try { deferred.Cleanup(); } catch { }
                continue;
            }
            if (warmWaiters.TryRemove(kv.Key, out var pending))
                pending.Tcs.TrySetException(failure);
        }
    }

    private async Task EnsureWarmImageStartedLockedAsync(CancellationToken token)
    {
        if (warmImageWorker is { IsAlive: true } && warmReaderTask is { IsCompleted: false }) return;
        if (warmImageWorker is not null)
            await ResetWarmImageWorkerLockedAsync().ConfigureAwait(false);

        var pin = SafeFile.Open(hostPath);
        WindowsPersistentStdioWorker? candidate = null;
        try
        {
            string imageStdioArgs = maxOcrWorkers is { } slots
                ? $"--image-stdio --ocr-workers {slots}"
                : "--image-stdio";
            candidate = WindowsPersistentStdioWorker.Start(
                hostPath, imageStdioArgs, workspacePath, terminationTimeout,
                forceUnconfirmedTerminationForTesting: forceUnconfirmedTerminationForTesting);
            var startLimit = requestTimeout < TimeSpan.FromSeconds(15) ? requestTimeout : TimeSpan.FromSeconds(15);
            using var startDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            startDeadline.CancelAfter(startLimit);
            var readyLine = await candidate.ReadLineAsync(16 * 1024, startDeadline.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(readyLine, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ready", out var readyProp) || readyProp.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("protocol", out var protoProp) || protoProp.ValueKind != JsonValueKind.Number || protoProp.GetInt32() != 1)
            {
                throw new InvalidDataException("Warm image worker failed startup handshake.");
            }
            int envelopeLimit = Math.Max(maxOutputBytes * 2 + 4096, 160 * 1024);
            warmImageWorker = candidate;
            warmHostPin = pin;
            Volatile.Write(ref warmImageRequests, 0);
            Interlocked.Increment(ref warmGeneration);
            warmReaderTask = Task.Run(() => ReadWarmRepliesLoopAsync(candidate, envelopeLimit));
        }
        catch
        {
            bool retained = false;
            if (candidate is not null)
            {
                try
                {
                    await candidate.TerminateAndConfirmAsync(terminationTimeout).ConfigureAwait(false);
                    candidate.Dispose();
                }
                catch (Exception termEx)
                {
                    MediaRetention.Keep(candidate, pin);
                    retained = true;
                    throw new MediaTerminationException("Warm image worker failed to settle after startup error.", termEx);
                }
            }
            if (!retained) pin.Dispose();
            throw;
        }
    }

    private async Task ResetWarmImageWorkerOnFaultAsync(long expectedGeneration)
    {
        await warmSessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref warmGeneration) != expectedGeneration) return;
            await ResetWarmImageWorkerLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            warmSessionGate.Release();
        }
    }

    private async Task ResetWarmImageWorkerLockedAsync()
    {
        var current = warmImageWorker;
        var pin = warmHostPin;
        var reader = warmReaderTask;
        warmImageWorker = null;
        warmHostPin = null;
        warmReaderTask = null;
        Volatile.Write(ref warmImageRequests, 0);
        if (current is null)
        {
            pin?.Dispose();
            return;
        }
        try
        {
            await current.TerminateAndConfirmAsync(terminationTimeout).ConfigureAwait(false);
            if (reader is not null)
            {
                try { await reader.ConfigureAwait(false); } catch { }
            }
            current.Dispose();
            pin?.Dispose();
            DrainDeferredWaiterCleanups();
        }
        catch (Exception termEx)
        {
            MediaRetention.Keep(current, pin);
            throw new MediaTerminationException("Warm image worker termination was not confirmed; protections retained.", termEx);
        }
    }

    private void DrainDeferredWaiterCleanups()
    {
        foreach (var kv in warmWaiters.ToArray())
        {
            if (warmWaiters.TryRemove(kv.Key, out var entry) && entry.TakeDeferredCleanup() is { } deferred)
            {
                try { deferred.Cleanup(); } catch { }
            }
        }
    }

    private async Task RetireWarmImageWorkerGracefullyAsync()
    {
        await warmSessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!warmWaiters.IsEmpty && !disposed) return;
            var current = warmImageWorker;
            var pin = warmHostPin;
            var reader = warmReaderTask;
            warmImageWorker = null;
            warmHostPin = null;
            warmReaderTask = null;
            Volatile.Write(ref warmImageRequests, 0);
            if (current is null)
            {
                pin?.Dispose();
                return;
            }
            try
            {
                await warmWriteGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (current.IsAlive)
                    {
                        var quitBytes = JsonSerializer.SerializeToUtf8Bytes(new { id = Interlocked.Increment(ref warmImageNextId), op = "quit" });
                        using var writeCancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        await current.WriteLineAsync(quitBytes, writeCancel.Token).ConfigureAwait(false);
                    }
                }
                catch { }
                finally
                {
                    warmWriteGate.Release();
                }
                await current.TryGracefulExitAsync(TimeSpan.FromSeconds(1), terminationTimeout).ConfigureAwait(false);
                if (reader is not null)
                {
                    try { await reader.ConfigureAwait(false); } catch { }
                }
                current.Dispose();
                pin?.Dispose();
                DrainDeferredWaiterCleanups();
            }
            catch (Exception termEx)
            {
                MediaRetention.Keep(current, pin);
                lock (gate) settlementErrors.Add(termEx);
            }
        }
        finally
        {
            warmSessionGate.Release();
        }
    }

    private static void ValidateRequest(NativeMediaProcessRequest request)
    {
        if (request.Kind is not ("audio" or "frame") || !double.IsFinite(request.StartSeconds) || request.StartSeconds < 0 ||
            request.StartSeconds > TimeSpan.MaxValue.TotalSeconds || request.MaxEdge is < 64 or > 1024 ||
            request.Kind == "frame" && request.EndSeconds is not null ||
            request.Kind == "audio" && (request.EndSeconds is not { } end || !double.IsFinite(end) ||
                end <= request.StartSeconds || end - request.StartSeconds > 30 || end > TimeSpan.MaxValue.TotalSeconds))
            throw new ArgumentException("Invalid N1 media kind, interval or size.", nameof(request));
    }

    private static void ValidateTimeout(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(name, "A finite positive timer interval is required.");
    }
}

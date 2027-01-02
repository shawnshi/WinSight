using System.Diagnostics;
using System.Text.Json;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Inference;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;

namespace WinSight.Infrastructure.Runtime;

public sealed partial class DesktopBackend
{
    private readonly object backlogCacheSync = new();
    private long cachedBacklogCount;
    private long cachedBacklogTick64 = long.MinValue;

    private async Task<int> GetEffectiveInlineEmbeddingCapAsync(IIndexRepository repository, CancellationToken cancellationToken)
    {
        long now = Environment.TickCount64;
        lock (backlogCacheSync)
        {
            if (cachedBacklogTick64 != long.MinValue && now - cachedBacklogTick64 < 5000)
                return cachedBacklogCount >= FilePolicy.BacklogDeferInlineThreshold ? 0 : FilePolicy.InlineEmbeddingCap;
        }
        var counts = await repository.GetTaskCountsAsync(cancellationToken).ConfigureAwait(false);
        long backlog = counts.GetValueOrDefault("Pending") + counts.GetValueOrDefault("Ready") + counts.GetValueOrDefault("Stabilizing");
        lock (backlogCacheSync)
        {
            cachedBacklogCount = backlog;
            cachedBacklogTick64 = Environment.TickCount64;
        }
        return backlog >= FilePolicy.BacklogDeferInlineThreshold ? 0 : FilePolicy.InlineEmbeddingCap;
    }

public Task IndexAsync(IndexRequest request, IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        IndexCoreAsync(request, progress, allowRebuild: true, cancellationToken);

/// <summary>
    /// Runs indexing without ever starting a generation rebuild. Maintenance requests use this: a rebuild can
    /// take an hour, so it must never be a side effect of a client asking for one folder.
    /// </summary>
    private async Task IndexCoreAsync(IndexRequest request, IProgress<IndexProgress>? progress, bool allowRebuild,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        if (Volatile.Read(ref migrationRunning) != 0)
            throw new InvalidOperationException("Stop or wait for index migration before starting indexing.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
        cancellationToken = linked.Token;

        IndexRequest? rebuildApproved = null;
        string? rebuildDictionary = null;
        bool needPreRebuild = false;

        await indexing.RunAsync(async token =>
        {
            if (Volatile.Read(ref migrationRunning) != 0)
                throw new InvalidOperationException("Stop or wait for index migration before starting indexing.");
            // One indexing run per data directory across processes (app, CLI, maintenance); SQLite alone only serializes commits.
            using var runLock = AcquireRunLock()
                ?? throw new InvalidOperationException("Another WinSight process is indexing this data directory (the app, the CLI or a maintenance request). Wait for it to finish, or pause it first.");
            IIndexRepository repository;
            IEmbeddingService model;
            string mediaHost;
            IndexRequest approved;
            await lifecycle.WaitAsync(token);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (request.Roots.Count == 0 || request.Roots.Any(root => !IsAuthorizedResult(root, request.Code)))
                    throw new UnauthorizedAccessException("Indexing requires authorized roots outside application data and index directories.");
                token.ThrowIfCancellationRequested();
                var stores = await GetRepositoriesAsync(token);
                repository = stores[request.Code ? 1 : 0];
                model = GetEmbeddings();
                mediaHost = settings.InferenceExecutable ?? Path.Combine(applicationDirectory, "inference", "WinSight.InferenceHost.exe");
                approved = BuildApprovedIndexRequest(request);
            }
            finally { lifecycle.Release(); }

            // The embedding profile includes the ORT version, so an ORT change makes every stored vector
            // belong to a different profile. Keep the old index as a backup and start a fresh one instead
            // of failing every file with a profile mismatch.
            EmbeddingInfo? info = null;
            try
            {
                info = await model.GetInfoAsync(token).ConfigureAwait(false);
                Volatile.Write(ref backgroundEmbeddingUnavailable, 0);
            }
            catch (Exception modelError) when (modelError is IOException or InvalidDataException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                Volatile.Write(ref backgroundEmbeddingUnavailable, 1);
                AppLog.Warn("Embedding model host unavailable during indexing; falling back to lexical-only indexing", modelError);
                backgroundError = "Embedding model unavailable; lexical/keyword indexing only: " + modelError.Message;
            }

            if (allowRebuild && info is not null)
            {
                var dictionary = NativeSegmenter.Fingerprint(Array.Empty<string>());
                if (IndexRebuildCoordinator.NeedsRebuild(IndexDirectory, info.ProfileId, dictionary))
                {
                    needPreRebuild = true;
                    rebuildApproved = approved;
                    rebuildDictionary = dictionary;
                    return;
                }
            }

            NativeMediaProcessClient? mediaClient = null;
            Exception? indexingFailure = null;
            try
            {
                if (!approved.Code)
                {
                    if (File.Exists(mediaHost))
                    {
                        var workspace = MediaTaskFiles.LocalPath(Path.Combine(dataDirectory, "media-tasks"));
                        using var dataPin = SafeFile.Open(dataDirectory, directory: true);
                        Directory.CreateDirectory(workspace);
                        using var workspacePin = SafeFile.Open(workspace, directory: true);
                        mediaClient = new NativeMediaProcessClient(new NativeMediaProcessOptions
                        {
                            HostExecutable = mediaHost,
                            WorkspaceRoot = workspace,
                            UseWarmImageWorker = true
                        });
                    }
                    else
                    {
                        AppLog.Warn($"Inference host not found at '{mediaHost}'; media/image processing will degrade gracefully.");
                    }
                }
                // Deferred (default) keeps the first pass to text and structure: page rasterisation, OCR and
                // media sampling are the expensive stages and are left to a later pass.
                var defer = approved.DeferComplexParse;
                // Page rasterisation is the expensive stage. It now also needs an explicit opt-in,
                // because it is what made a corpus pass take days rather than minutes.
                var pages = approved.GeneratePageImages && mediaClient is not null;
                int inlineCap = defer
                    ? await GetEffectiveInlineEmbeddingCapAsync(repository, token).ConfigureAwait(false)
                    : FilePolicy.InlineEmbeddingCap;
                var service = new IndexingService(repository, new ContentExtractor(mediaClient), info is null ? null : model,
                    defer || mediaClient is null ? null : new NativeMediaSamplingService(mediaClient),
                    !approved.Code && mediaClient is not null ? new NativeDocumentPages(mediaClient!, scanOnlyVisualMode: true, pdfPigFallbackOnly: !pages, repository: repository) : null,
                    pages ? new NativePresentationPages(mediaClient!) : null,
                    allowDeferredStages: !pages,
                    reportMissingMediaAsPartial: !approved.Code && !defer && mediaClient is null,
                    inlineEmbeddingCap: inlineCap);
                if (!defer || approved.Force)
                {
                    await service.IndexAsync(approved, progress, token);
                }
                else
                {
                    int totalCompleted = 0, totalFailed = 0, totalPartial = 0;
                    IProgress<IndexProgress>? batchProgress = progress is null ? null : new Progress<IndexProgress>(p =>
                    {
                        if (p.Phase == "finished") return;
                        if (p.Phase is "done" or "unchanged" or "failed" or "partial" or "skipped" or "deleted")
                        {
                            Interlocked.Increment(ref totalCompleted);
                            if (p.Phase == "failed") Interlocked.Increment(ref totalFailed);
                            if (p.Phase == "partial") Interlocked.Increment(ref totalPartial);
                        }
                        progress.Report(new IndexProgress(p.Phase, p.Path, Volatile.Read(ref totalCompleted), Volatile.Read(ref totalFailed), Volatile.Read(ref totalPartial), p.Detail));
                    });

                    var skipExtensions = approved.Code
                        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        : SkipTypesPolicy.ToExtensionSet(approved.SkipTypes);

                    // Manual and watcher passes share one durable queue so progress survives a restart.
                    var queue = new IncrementalIndexQueue(repository,
                        onError: error => {
                            if (error is not ObjectDisposedException)
                            {
                                backgroundError = "queue: " + error.Message;
                            }
                            AppLog.Warn("index queue error", error);
                        })
                    {
                        AuthorizedRoots = approved.Roots
                            .Concat((approved.Code ? settings.CodeFolders : settings.Folders).Where(r => IsAuthorizedResult(r, approved.Code)))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray(),
                        ExcludedRoots = approved.Excluded ?? [],
                        SkipExtensions = skipExtensions,
                        MaxFileBytes = approved.MaxFileBytes,
                        IndexPathsWithTasks = (roots, paths, code, tasksByPath, ct) =>
                        {
                            var filteredPaths = (!code && skipExtensions.Count > 0)
                                ? paths.Where(p => !SkipTypesPolicy.MatchesPath(p, skipExtensions)).ToArray()
                                : paths;
                            return filteredPaths.Count == 0
                                ? Task.CompletedTask
                                : service.IndexPathsAsync(roots, filteredPaths, code, batchProgress, ct, approved.Documents, approved.Force, tasksByPath, approved.MaxFileBytes);
                        }
                    };
                    await queue.InitializeAsync(token);

                    var initialCounts = await queue.GetTaskCountsAsync(token);
                    bool reconciled = false;
                    if (initialCounts.GetValueOrDefault("Ready") <= 500)
                    {
                        await queue.ReconcileRootsAsync(approved.Roots, approved.Code, force: true, token, requireStabilization: false, upgradePageImages: pages);
                        reconciled = true;
                    }

                    // A USN catch-up queues new files as Stabilizing with a due time a moment ahead. Ending the run when nothing is ready
                    // yet would leave them waiting for the next signal, so wait (bounded) for them to settle and process them too.
                    var settling = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var processed = await queue.ProcessReadyTasksAsync(400, token, batchSize: 64);
                        if (processed != 0)
                        {
                            backgroundError = null;
                            continue;
                        }
                        if (!reconciled)
                        {
                            await queue.ReconcileRootsAsync(approved.Roots, approved.Code, force: true, token, requireStabilization: false, upgradePageImages: pages);
                            reconciled = true;
                            continue;
                        }
                        var counts = await queue.GetTaskCountsAsync(token);
                        if ((counts.GetValueOrDefault("Stabilizing") + counts.GetValueOrDefault("Pending")) == 0 || settling.Elapsed > TimeSpan.FromSeconds(15)) break;
                        await Task.Delay(300, token);
                    }
                    progress?.Report(new IndexProgress("finished", null, Volatile.Read(ref totalCompleted), Volatile.Read(ref totalFailed), Volatile.Read(ref totalPartial)));
                }
            }
            catch (Exception error)
            {
                indexingFailure = error;
                if (error is not OperationCanceledException) AppLog.Error("indexing run failed", error);
                throw;
            }
            finally
            {
                // The controller must not observe idle until this run's native work has settled.
                if (mediaClient is not null)
                {
                    try { await mediaClient.DisposeAsync(); }
                    catch (Exception cleanup)
                    {
                        // Report before callback exit: idle is logical, not proof that native resources settled.
                        indexing.ReportUnsettled(cleanup);
                        if (indexingFailure is not null)
                            throw new AggregateException("Indexing and native media shutdown failed.", indexingFailure, cleanup);
                        throw;
                    }
                }
            }
        }, cancellationToken);

        if (needPreRebuild)
        {
            await RunGenerationRebuildOutsideWorkGateAsync(rebuildApproved!, rebuildDictionary!, progress, cancellationToken).ConfigureAwait(false);
            await IndexCoreAsync(request, progress, allowRebuild: false, cancellationToken).ConfigureAwait(false);
        }
    }

public async Task SetIndexingPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        var changed = await indexing.SetPausedAsync(paused, cancellationToken);
        if (paused)
        {
            await DisposeBackgroundMediaClientAsync(reportUnsettled: true).ConfigureAwait(false);
        }
        if (changed && !paused && stopping == 0) background?.RequestReconciliation();
    }

    private Task IndexPathsBackgroundAsync(IReadOnlyList<string> roots, IReadOnlyList<string> paths, bool code, CancellationToken cancellationToken) =>
        IndexPathsBackgroundCoreAsync(roots, paths, code, null, cancellationToken);

    private Task IndexPathsBackgroundWithTasksAsync(IReadOnlyList<string> roots, IReadOnlyList<string> paths, bool code, IReadOnlyDictionary<string, IndexTask> tasksByPath, CancellationToken cancellationToken) =>
        IndexPathsBackgroundCoreAsync(roots, paths, code, tasksByPath, cancellationToken);

    private async Task IndexPathsBackgroundCoreAsync(IReadOnlyList<string> roots, IReadOnlyList<string> paths, bool code, IReadOnlyDictionary<string, IndexTask>? tasksByPath, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
        int waitingEntered = 1;
        Interlocked.Increment(ref activeNewFileIndexWaiting);
        try
        {
        await indexing.RunAsync(async token =>
        {
            if (Interlocked.Exchange(ref waitingEntered, 0) != 0)
                Interlocked.Decrement(ref activeNewFileIndexWaiting);
            if (Volatile.Read(ref migrationRunning) != 0) return;
            using var runLock = AcquireRunLock()
                ?? throw new IOException("Another WinSight process is currently indexing this data directory.");
            IIndexRepository repository;
            IEmbeddingService model;
            string mediaHost;
            string[] approvedPaths;
            DocumentExtractionOptions docOptions;
            bool deferComplex;
            await lifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var skipTypes = code
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : SkipTypesPolicy.ToExtensionSet(settings.SkipTypes);
                approvedPaths = paths
                    .Where(p => IsAuthorizedResult(p, code) && (code || !SkipTypesPolicy.MatchesPath(p, skipTypes)))
                    .ToArray();
                if (approvedPaths.Length == 0) return;
                var stores = await GetRepositoriesAsync(token).ConfigureAwait(false);
                repository = stores[code ? 1 : 0];
                model = GetEmbeddings();
                mediaHost = settings.InferenceExecutable ?? Path.Combine(applicationDirectory, "inference", "WinSight.InferenceHost.exe");
                docOptions = new DocumentExtractionOptions(settings.IncludeWordComments, settings.IncludeWordHeadersFooters);
                deferComplex = settings.DeferComplexParse;
            }
            finally { lifecycle.Release(); }

            NativeMediaProcessClient? mediaClient = null;
            Exception? batchFailure = null;
            try
            {
                bool needsNativeHost = !code && approvedPaths.Any(p =>
                    FilePolicy.Kind(p, false) is "image" or "screenshot"
                    || (!deferComplex && FilePolicy.Kind(p, false) is "audio" or "video")
                    || FilePolicy.LegacyOfficeText.Contains(FilePolicy.Extension(p)));
                if (needsNativeHost && File.Exists(mediaHost))
                {
                    mediaClient = await AcquireBackgroundMediaClientAsync(mediaHost).ConfigureAwait(false);
                }

                EmbeddingInfo? info;
                lock (embeddingsSync)
                {
                    info = ReferenceEquals(cachedEmbeddingInfoOwner, model) ? cachedEmbeddingInfo : null;
                }
                if (info is null)
                {
                    try
                    {
                        info = await model.GetInfoAsync(token).ConfigureAwait(false);
                        Volatile.Write(ref backgroundEmbeddingUnavailable, 0);
                        lock (embeddingsSync)
                        {
                            if (ReferenceEquals(embeddings, model))
                            {
                                cachedEmbeddingInfo = info;
                                cachedEmbeddingInfoOwner = model;
                            }
                        }
                    }
                    catch (Exception modelError) when (modelError is IOException or InvalidDataException or TimeoutException or System.ComponentModel.Win32Exception)
                    {
                        Volatile.Write(ref backgroundEmbeddingUnavailable, 1);
                        AppLog.Warn("Embedding model host unavailable during background indexing; falling back to lexical-only indexing", modelError);
                        backgroundError = "Embedding model unavailable; lexical/keyword indexing only: " + modelError.Message;
                    }
                }

                try
                {
                    int inlineCap = deferComplex
                        ? await GetEffectiveInlineEmbeddingCapAsync(repository, token).ConfigureAwait(false)
                        : FilePolicy.InlineEmbeddingCap;
                    var service = new IndexingService(repository, new ContentExtractor(mediaClient), info is null ? null : model,
                        !deferComplex && !code && mediaClient is not null && info is not null ? new NativeMediaSamplingService(mediaClient) : null,
                        null, null, allowDeferredStages: true, reportMissingMediaAsPartial: !code && !deferComplex && mediaClient is null,
                        inlineEmbeddingCap: inlineCap);
                    await service.IndexPathsAsync(roots, approvedPaths, code, null, token, docOptions, tasksByPath: tasksByPath).ConfigureAwait(false);
                }
                catch (Exception ex) when (info is not null && ex is IOException or InvalidDataException or TimeoutException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    Volatile.Write(ref backgroundEmbeddingUnavailable, 1);
                    lock (embeddingsSync)
                    {
                        if (ReferenceEquals(cachedEmbeddingInfoOwner, model))
                        {
                            cachedEmbeddingInfo = null;
                            cachedEmbeddingInfoOwner = null;
                        }
                    }
                    AppLog.Warn("Cached embedding host failed during background batch; degrading batch to lexical-only indexing", ex);
                    backgroundError = "Embedding model unavailable; lexical/keyword indexing only: " + ex.Message;
                    try
                    {
                        var lexicalFallback = new IndexingService(repository, new ContentExtractor(mediaClient), null,
                            null, null, null, allowDeferredStages: true, reportMissingMediaAsPartial: !code && mediaClient is null);
                        await lexicalFallback.IndexPathsAsync(roots, approvedPaths, code, null, token, docOptions, tasksByPath: tasksByPath).ConfigureAwait(false);
                    }
                    catch (Exception fallbackEx)
                    {
                        batchFailure = fallbackEx;
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    lock (embeddingsSync)
                    {
                        if (ReferenceEquals(cachedEmbeddingInfoOwner, model))
                        {
                            cachedEmbeddingInfo = null;
                            cachedEmbeddingInfoOwner = null;
                        }
                    }
                    batchFailure = ex;
                    throw;
                }
            }
            catch (Exception ex)
            {
                batchFailure ??= ex;
                throw;
            }
            finally
            {
                if (mediaClient is not null)
                {
                    try { await ReleaseBackgroundMediaClientAsync(mediaClient).ConfigureAwait(false); }
                    catch (Exception cleanup)
                    {
                        indexing.ReportUnsettled(cleanup);
                        if (batchFailure is not null)
                            throw new AggregateException("Background indexing and native media shutdown failed.", batchFailure, cleanup);
                        throw;
                    }
                }
            }
        }, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.Exchange(ref waitingEntered, 0) != 0)
                Interlocked.Decrement(ref activeNewFileIndexWaiting);
        }
    }

public async Task<IReadOnlyList<string>> GetFailureSummaryAsync(int limit = 5, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var repository = (await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false))[0];
        if (repository is not SqliteIndexRepository sqlite) return Array.Empty<string>();
        var raw = await sqlite.ReadFailureSummaryAsync(limit * 4, cancellationToken).ConfigureAwait(false);
        var docAuth = CreateAuthorizer(code: false);
        var codeAuth = CreateAuthorizer(code: true);
        return raw.Where(line => docAuth(line) || codeAuth(line) || !line.Contains(":\\", StringComparison.Ordinal)).Take(limit).ToArray();
    }

    public async Task<IReadOnlyList<FailedFileRecord>> GetFailedFilesAsync(int limit = 500, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var repository = (await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false))[0];
        if (repository is not SqliteIndexRepository sqlite) return Array.Empty<FailedFileRecord>();
        var raw = await sqlite.ReadFailedFilesAsync(limit, cancellationToken).ConfigureAwait(false);
        var docAuth = CreateAuthorizer(code: false);
        var codeAuth = CreateAuthorizer(code: true);
        return raw.Where(r => docAuth(r.Path) || codeAuth(r.Path)).ToArray();
    }

public async Task<IndexingQueueStatus> GetIndexingQueueStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var coordinator = background;
        if (coordinator != null)
        {
            try { return await coordinator.GetIndexingQueueStatusAsync(cancellationToken).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }

        try
        {
            var stores = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            if (stores.Count > 0)
            {
                var counts = await stores[0].GetTaskCountsAsync(cancellationToken).ConfigureAwait(false);
                return new IndexingQueueStatus(
                    Pending: counts.GetValueOrDefault("Pending"),
                    Stabilizing: counts.GetValueOrDefault("Stabilizing"),
                    Ready: counts.GetValueOrDefault("Ready"),
                    Running: counts.GetValueOrDefault("Running"),
                    Failed: counts.GetValueOrDefault("Failed"),
                    Deferred: counts.GetValueOrDefault("Deferred"),
                    Dropped: 0,
                    WatcherOverflows: 0,
                    LastReconcileUtc: null,
                    UsnState: settings.BackgroundIndexingEnabled ? "starting" : "background-disabled",
                    Budgets: Array.Empty<IndexBudgetState>());
            }
        }
        catch { }

        return new IndexingQueueStatus(0, 0, 0, 0, 0, 0, 0, 0, null, settings.BackgroundIndexingEnabled ? "starting" : "background-disabled", Array.Empty<IndexBudgetState>());
    }

public async Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<IIndexRepository> stores;
        string idxDir;
        ReaderLease? readerLease = null;
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            stores = (await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false)).ToArray();
            idxDir = IndexDirectory;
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
            var statuses = new List<EngineStatus>(stores.Count);
            foreach (var store in stores)
                statuses.Add(await store.GetStatusAsync(cancellationToken).ConfigureAwait(false));
            return new EngineStatus(statuses.Sum(s => s.Files), statuses.Sum(s => s.Done),
                statuses.Sum(s => s.Pending), statuses.Sum(s => s.Partial), statuses.Sum(s => s.Failed),
                idxDir, "索引数据库已就绪。"
                    + (enableBackgroundIndexing ? "" : " 后台增量监听未启用。")
                    + (background?.Failure is null ? "" : " 后台监听异常: " + background.Failure.Message)
                    + (backgroundError is null || (backgroundError.Contains("ObjectDisposedException") && indexing.State == IndexingControlState.Running) ? "" : " " + backgroundError)
                    + (indexing.Failure is { } failure ? " 索引异常: " + failure : ""), indexing.State,
                BuildResourceDiagnosticsSnapshot());
        }
    }

    public async Task<int> ResetFailedFilesAsync(CancellationToken cancellationToken = default)
    {
        await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
                if (Volatile.Read(ref migrationRunning) != 0)
                    throw new InvalidOperationException("Stop or wait for index migration before resetting failed files.");
                using var runLock = AcquireRunLock()
                    ?? throw new IOException("Another WinSight process is currently indexing this data directory.");
                var stores = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
                var reset = 0;
                foreach (var store in stores)
                {
                    reset += await store.ResetFailedFilesAsync(cancellationToken).ConfigureAwait(false);
                }
                return reset;
            }
            finally { lifecycle.Release(); }
        }
        finally { reconfiguration.Release(); }
    }

    public async Task<int> RetryFailedOnlyAsync(IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        int retriedTotal = 0;
        await indexing.RunAsync(async token =>
        {
            if (Volatile.Read(ref migrationRunning) != 0)
                throw new InvalidOperationException("Stop or wait for index migration before retrying failed files.");
            using var runLock = AcquireRunLock()
                ?? throw new InvalidOperationException("Another WinSight process is indexing this data directory.");

            IReadOnlyList<IIndexRepository> stores;
            IEmbeddingService model;
            string mediaHost;
            IReadOnlyList<string> docRoots;
            IReadOnlyList<string> codeRoots;
            DocumentExtractionOptions docOpts;
            bool defer;
            bool generatePages;
            await lifecycle.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                stores = await GetRepositoriesAsync(token).ConfigureAwait(false);
                model = GetEmbeddings();
                mediaHost = settings.InferenceExecutable ?? ResolveInferenceExecutable();
                docRoots = settings.Folders;
                codeRoots = settings.CodeFolders;
                docOpts = new DocumentExtractionOptions(settings.IncludeWordComments, settings.IncludeWordHeadersFooters);
                defer = settings.DeferComplexParse;
                generatePages = settings.GeneratePageImages;
            }
            finally { lifecycle.Release(); }

            EmbeddingInfo? info = null;
            try
            {
                info = await model.GetInfoAsync(token).ConfigureAwait(false);
                Volatile.Write(ref backgroundEmbeddingUnavailable, 0);
            }
            catch (Exception modelError) when (modelError is IOException or InvalidDataException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                Volatile.Write(ref backgroundEmbeddingUnavailable, 1);
                AppLog.Warn("Embedding model host unavailable during retry-failed; falling back to lexical-only indexing", modelError);
                backgroundError = "Embedding model unavailable; lexical/keyword indexing only: " + modelError.Message;
            }

            NativeMediaProcessClient? mediaClient = null;
            Exception? retryFailure = null;
            try
            {
                if (File.Exists(mediaHost))
                {
                    var workspace = MediaTaskFiles.LocalPath(Path.Combine(dataDirectory, "media-tasks"));
                    using var dataPin = SafeFile.Open(dataDirectory, directory: true);
                    Directory.CreateDirectory(workspace);
                    using var workspacePin = SafeFile.Open(workspace, directory: true);
                    mediaClient = new NativeMediaProcessClient(new NativeMediaProcessOptions
                    {
                        HostExecutable = mediaHost,
                        WorkspaceRoot = workspace,
                        UseWarmImageWorker = true
                    });
                }
                else
                {
                    AppLog.Warn($"Inference host not found at '{mediaHost}'; media/image processing will degrade gracefully.");
                }

                for (int storeIndex = 0; storeIndex < stores.Count; storeIndex++)
                {
                    bool isCode = storeIndex == 1;
                    if (stores[storeIndex] is not SqliteIndexRepository sqliteRepo) continue;
                    var failedPaths = await sqliteRepo.GetFailedFilePathsAsync(token).ConfigureAwait(false);
                    var auth = CreateAuthorizer(isCode);
                    failedPaths = failedPaths.Where(auth).ToArray();
                    if (failedPaths.Count == 0) continue;

                    var roots = isCode ? codeRoots : docRoots;
                    if (roots.Count == 0) continue;

                    var pages = !isCode && generatePages && mediaClient is not null;
                    int inlineCap = defer
                        ? await GetEffectiveInlineEmbeddingCapAsync(sqliteRepo, token).ConfigureAwait(false)
                        : FilePolicy.InlineEmbeddingCap;
                    var service = new IndexingService(
                        sqliteRepo,
                        new ContentExtractor(isCode ? null : mediaClient),
                        info is null ? null : model,
                        isCode || defer || mediaClient is null ? null : new NativeMediaSamplingService(mediaClient),
                        !isCode && mediaClient is not null ? new NativeDocumentPages(mediaClient!, scanOnlyVisualMode: true, pdfPigFallbackOnly: !pages, repository: sqliteRepo) : null,
                        pages ? new NativePresentationPages(mediaClient!) : null,
                        allowDeferredStages: !pages,
                        reportMissingMediaAsPartial: !isCode && !defer && mediaClient is null,
                        inlineEmbeddingCap: inlineCap);

                    await service.IndexPathsAsync(roots, failedPaths, isCode, progress, token, docOpts).ConfigureAwait(false);
                    retriedTotal += failedPaths.Count;
                }
            }
            catch (Exception error)
            {
                retryFailure = error;
                if (error is not OperationCanceledException) AppLog.Error("retry-failed run failed", error);
                throw;
            }
            finally
            {
                if (mediaClient is not null)
                {
                    try { await mediaClient.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception cleanup)
                    {
                        indexing.ReportUnsettled(cleanup);
                        if (retryFailure is not null)
                            throw new AggregateException("Retry-failed and native media shutdown failed.", retryFailure, cleanup);
                        throw;
                    }
                }
            }
        }, cancellationToken).ConfigureAwait(false);
        return retriedTotal;
    }

/// <summary>
/// Reports the vector corpus size. The measured warm semantic latency grew from ~32 ms at 20k segments to
    /// ~155 ms at 100k, so this warns before the path approaches the 500 ms budget.
    /// </summary>
    public async Task<string> DescribeVectorScaleAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        var repository = (await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false))[0];
        var vectors = await repository.CountVectorsAsync(cancellationToken).ConfigureAwait(false);
        var verdict = vectors switch
        {
            >= 80_000 => "approaching the measured ceiling: plan sqlite-vec/ANN",
            >= 40_000 => "within budget but worth watching",
            _ => "comfortably within the BLOB + cosine path",
        };
        return vectors + " vector segment(s); " + verdict + ".";
    }

/// <summary>
    /// One rebuild window covers both a model change and a lexicon change outside indexing.workGate so
    /// BackgroundIndexCoordinator can be torn down before repository disposal and restarted on the fresh DBs.
    /// </summary>
    private async Task RunGenerationRebuildOutsideWorkGateAsync(IndexRequest request, string dictionary,
        IProgress<IndexProgress>? progress, CancellationToken cancellationToken)
    {
        await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopWatchingAsync().ConfigureAwait(false);
            using var preemption = SuppressAndCancelBackfill();
            await indexing.RunAsync(async token =>
            {
                using var runLock = AcquireRunLock()
                    ?? throw new InvalidOperationException("Another WinSight process is indexing this data directory (the app, the CLI or a maintenance request). Wait for it to finish, or pause it first.");
                await backfillGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    IEmbeddingService model;
                    string mediaHost;
                    string[] rebuildRoots;
                    string[] codeRoots;
                    IndexRequest docTemplateRequest;
                    IndexRequest codeRebuildRequest;
                    await lifecycle.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
                        model = GetEmbeddings();
                        mediaHost = settings.InferenceExecutable ?? Path.Combine(applicationDirectory, "inference", "WinSight.InferenceHost.exe");
                        // A generation covers the whole corpus by definition; a single-root request must not shrink it.
                        rebuildRoots = (settings.Folders ?? new List<string>())
                            .Where(root => IsAuthorizedResult(root, false))
                            .ToArray();
                        codeRoots = (settings.CodeFolders ?? new List<string>())
                            .Where(root => IsAuthorizedResult(root, true))
                            .ToArray();
                        var rawDoc = rebuildRoots.Length != 0 ? request with { Roots = rebuildRoots, Code = false } : request with { Roots = Array.Empty<string>(), Code = false };
                        docTemplateRequest = BuildApprovedIndexRequest(rawDoc);
                        codeRebuildRequest = BuildApprovedIndexRequest(new IndexRequest(codeRoots, Code: true, DeferComplexParse: request.DeferComplexParse, Force: true, MaxFileBytes: request.MaxFileBytes));
                    }
                    finally { lifecycle.Release(); }

                    var info = await model.GetInfoAsync(token).ConfigureAwait(false);
                    if (!IndexRebuildCoordinator.NeedsRebuild(IndexDirectory, info.ProfileId, dictionary)) return;

                    var rebuildRequest = docTemplateRequest;
                    var stageCodeDb = codeRoots.Length > 0 || File.Exists(Path.Combine(IndexDirectory, "code.sqlite"));
                    var generation = info.ProfileId[..Math.Min(12, info.ProfileId.Length)] + "-" + dictionary[..8] + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    backgroundError = "正在为新模型与分词词典重建索引（后台运行中，完成后将自动替换旧库）...";
                    NativeMediaProcessClient? mediaClient = null;
                    if (File.Exists(mediaHost))
                    {
                        var workspace = MediaTaskFiles.LocalPath(Path.Combine(dataDirectory, "media-tasks"));
                        using var dataPin = SafeFile.Open(dataDirectory, directory: true);
                        Directory.CreateDirectory(workspace);
                        using var workspacePin = SafeFile.Open(workspace, directory: true);
                        mediaClient = new NativeMediaProcessClient(new NativeMediaProcessOptions
                        {
                            HostExecutable = mediaHost,
                            WorkspaceRoot = workspace,
                            UseWarmImageWorker = true
                        });
                    }

                    var outcome = await ExecuteGenerationRebuildAsync(
                        generation,
                        "Rebuild and native media shutdown failed.",
                        async stagingRoot =>
                        {
                            await StageDatabaseAsync(Path.Combine(stagingRoot, "index.sqlite"), rebuildRequest, runIndexer: rebuildRoots.Length > 0,
                                info, dictionary, generation, model, mediaClient, progress, token).ConfigureAwait(false);
                            if (stageCodeDb)
                            {
                                await StageDatabaseAsync(Path.Combine(stagingRoot, "code.sqlite"), codeRebuildRequest, runIndexer: codeRoots.Length > 0,
                                    info, dictionary, generation, model, mediaClient: null, progress, token).ConfigureAwait(false);
                            }
                        },
                        rebuildRoots,
                        codeRoots,
                        mediaClient,
                        token).ConfigureAwait(false);

                    backgroundError = outcome.Switched
                        ? "索引已针对新模型重建完成并切换。"
                        : "索引重建未切换: " + (outcome.Detail ?? "未知原因");
                }
                finally { backfillGate.Release(); }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (stopping == 0) await ConfigureWatchingAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (stopping != 0 || lifetimeStop.IsCancellationRequested) { }
            finally { reconfiguration.Release(); }
        }
    }
}

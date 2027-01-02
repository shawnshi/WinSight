using WinSight.Core.Diagnostics;
using System.Text.Json;
using WinSight.Core;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Inference;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;

namespace WinSight.Infrastructure.Runtime;

public sealed record DesktopOptions(string DataDirectory, string? ApplicationDirectory = null,
    bool EnableBackgroundIndexing = true, bool ReadOnly = false, string? ModelDirectory = null,
    bool AllowRerankerWarmup = true)
{
internal Func<bool>? IsOnAcPower { get; init; }

/// <summary>How often the app looks for maintenance requests when the user granted maintenance (default 20 s).</summary>
    internal TimeSpan? MaintenancePollInterval { get; init; }

    internal bool? EnableMcpSearchHost { get; init; }

    internal Func<IEmbeddingService>? EmbeddingFactory { get; init; }

}

public sealed partial class DesktopBackend : IDesktopBackend
{
    private readonly JsonSettingsStore settingsStore;

private readonly SemaphoreSlim lifecycle = new(1, 1);

private readonly SemaphoreSlim repositoryGate = new(1, 1);

private readonly object embeddingsSync = new();

private readonly IndexingController indexing = new();

private readonly SemaphoreSlim backfillGate = new(1, 1);

private readonly object backfillCancelSync = new();
private CancellationTokenSource? activeBackfillCts;
private int backfillPreemptions;

    private readonly object runLockSync = new();
    private IndexRunLock? activeRunLock;
    private int activeRunLockCount;

    private readonly object readerSync = new();
    private int activeReaders;
    private bool blockingReaders;
    private TaskCompletionSource readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);

private readonly SemaphoreSlim reconfiguration = new(1, 1);

private readonly CancellationTokenSource lifetimeStop = new();

private readonly SemaphoreSlim watchingLock = new(1, 1);
private BackgroundIndexCoordinator? background;

private string? backgroundError;

private int stopping;

private readonly string applicationDirectory;

private readonly string? modelDirectoryOverride;

private readonly string dataDirectory;

private readonly bool enableBackgroundIndexing;

private readonly bool readOnlyRepositories;

private readonly bool enableMcpSearchHost;

private readonly Func<IEmbeddingService>? embeddingFactory;
private readonly bool allowRerankerWarmup;

private readonly SemaphoreSlim mcpHostGate = new(1, 1);

private McpSearchHost? mcpSearchHost;

private string? mcpSearchHostIndexDir;

private int activeNewFileIndexWaiting;

private readonly Func<bool>? customIsOnAcPower;
private readonly Func<bool> isOnAcPower;
private readonly HostSignals runtimeHostSignals;
private long lastPreflightTrimTick64 = long.MinValue;

private readonly List<IIndexRepository> repositories = [];
private IIndexRepository? docRepository;
private IIndexRepository? codeRepository;

private IEmbeddingService? embeddings;

private EmbeddingInfo? cachedEmbeddingInfo;

private IEmbeddingService? cachedEmbeddingInfoOwner;

private AppSettings settings;

private bool disposed;

private readonly TimeSpan maintenancePoll;

private Task? maintenanceLoop;
private Task? rebuildTask;
private long nextIdleVecBinRefreshAllowedUtcTicks;
private static readonly TimeSpan IdleVecBinRefreshCooldown = TimeSpan.FromMinutes(30);
private static readonly TimeSpan FailedVecBinRefreshBackoff = TimeSpan.FromMinutes(10);
private int backgroundEmbeddingUnavailable;
private static readonly TimeSpan BackgroundMediaIdleTimeout = TimeSpan.FromSeconds(30);
private readonly object backgroundMediaGate = new();
private NativeMediaProcessClient? backgroundMediaClient;
private string? backgroundMediaHost;
private int backgroundMediaRefCount;
private bool backgroundMediaDisposePending;
private long backgroundMediaLastUsedTick64;
private System.Threading.Timer? backgroundMediaIdleTimer;
private readonly List<Task> backgroundMediaInFlightDisposals = [];
private readonly SearchFrecencyStore frecencyStore;

private DesktopBackend(DesktopOptions options, JsonSettingsStore store, AppSettings settings)
    {
        dataDirectory = Path.GetFullPath(options.DataDirectory);
        applicationDirectory = Path.GetFullPath(options.ApplicationDirectory ?? AppContext.BaseDirectory);
        modelDirectoryOverride = string.IsNullOrWhiteSpace(options.ModelDirectory) ? null : Path.GetFullPath(options.ModelDirectory);
        settingsStore = store;
        enableBackgroundIndexing = options.EnableBackgroundIndexing;
        readOnlyRepositories = options.ReadOnly;
        frecencyStore = new SearchFrecencyStore(readOnlyRepositories ? null : SearchFrecencyStore.FileIn(dataDirectory));
        enableMcpSearchHost = options.EnableMcpSearchHost ?? (options.EnableBackgroundIndexing && !options.ReadOnly);
        embeddingFactory = options.EmbeddingFactory;
        allowRerankerWarmup = options.AllowRerankerWarmup;
        customIsOnAcPower = options.IsOnAcPower;
        isOnAcPower = options.IsOnAcPower ?? PowerSource.IsOnAcPower;
        runtimeHostSignals = new HostSignals(
            powerStatus: customIsOnAcPower is not null ? () => new SystemPowerInfo(customIsOnAcPower(), false, 100) : null,
            hardwareProfile: HostSignals.ProbeSystemHardwareProfile,
            npuQuietAvailable: IsNpuQuietBackfillAvailable,
            onError: error =>
            {
                if (error is not ObjectDisposedException)
                    backgroundError = error.GetType().Name + ": " + error.Message;
            });
        maintenancePoll = options.MaintenancePollInterval ?? TimeSpan.FromSeconds(20);
        this.settings = settings;
    }

public static async Task<DesktopBackend> CreateAsync(DesktopOptions options, CancellationToken cancellationToken = default)
    {
        MaintenanceJobStore.OnWarning ??= (msg, ex) => AppLog.Warn(msg, ex);
        SqliteIndexRepository.OnWarning ??= (msg, ex) => AppLog.Warn(msg, ex);
        SearchFrecencyStore.OnWarning ??= (msg, ex) => AppLog.Warn(msg, ex);
        if (!Path.IsPathFullyQualified(options.DataDirectory)) throw new ArgumentException("Data directory must be absolute.");
        var store = new JsonSettingsStore(Path.Combine(options.DataDirectory, "settings.json"));
        var settings = await store.LoadAsync(cancellationToken);
        var backend = new DesktopBackend(options, store, settings);
        await backend.ConfigureWatchingAsync().ConfigureAwait(false);
        await backend.ConfigureMcpSearchHostAsync(cancellationToken).ConfigureAwait(false);
        if (options.EnableBackgroundIndexing) backend.StartMaintenanceLoop();
        return backend;
    }

public Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        return settingsStore.LoadAsync(cancellationToken);
    }

/// <summary>Raised after settings were persisted and applied; the app uses it for side effects such as the login item.</summary>
    public event Action<AppSettings>? SettingsSaved;

    /// <summary>Raised when internal caches were cleared under system memory pressure so UI caches can shed too.</summary>
    public event Action? MemoryPressureReleased;

public async Task SaveSettingsAsync(AppSettings updated, CancellationToken cancellationToken = default)
    {
        JsonSettingsStore.Validate(updated);
        await reconfiguration.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(stopping != 0, this);
            await StopWatchingAsync();
            using var backfillPreemption = SuppressAndCancelBackfillWithStatus(out bool cancelledActiveBackfill);
            if (cancelledActiveBackfill)
            {
                if (await backfillGate.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
                    backfillGate.Release();
                var waitDeadline = Environment.TickCount64 + 1000;
                while (indexing.HasWork && Environment.TickCount64 < waitDeadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                }
            }
            await SaveSettingsCoreLockedAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (stopping == 0) await ConfigureWatchingAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (stopping != 0 || lifetimeStop.IsCancellationRequested) { }
            finally { reconfiguration.Release(); }
        }
    }

    /// <summary>Caller must hold <see cref="reconfiguration"/> and have already stopped background watching.</summary>
    private async Task SaveSettingsCoreLockedAsync(AppSettings updated, CancellationToken cancellationToken)
    {
        JsonSettingsStore.Validate(updated);
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bool requiresEngineReset = RequiresEngineReset(settings, updated);

            if (indexing.IsUnsettled || (requiresEngineReset && indexing.HasWork))
                throw new InvalidOperationException("Stop indexing before changing settings.");

            var previousSkipExtensions = SkipTypesPolicy.ToExtensionSet(settings.SkipTypes);
            var updatedSkipExtensions = SkipTypesPolicy.ToExtensionSet(updated.SkipTypes);
            bool skipTypesChanged = !previousSkipExtensions.SetEquals(updatedSkipExtensions);
            bool docScopeChanged = skipTypesChanged
                || !(settings.Folders ?? []).SequenceEqual(updated.Folders ?? [], StringComparer.OrdinalIgnoreCase)
                || !(settings.Skipped ?? []).SequenceEqual(updated.Skipped ?? [], StringComparer.OrdinalIgnoreCase);
            bool codeScopeChanged = !(settings.CodeFolders ?? []).SequenceEqual(updated.CodeFolders ?? [], StringComparer.OrdinalIgnoreCase)
                || !(settings.CodeSkipped ?? []).SequenceEqual(updated.CodeSkipped ?? [], StringComparer.OrdinalIgnoreCase);

            await settingsStore.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            settings = await settingsStore.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            await ConfigureMcpSearchHostAsync(CancellationToken.None).ConfigureAwait(false);
            if (requiresEngineReset)
            {
                try { await ReleaseResourcesAsync().ConfigureAwait(false); }
                finally { ResumeReadersIfAlive(); }
            }
            if ((docScopeChanged || codeScopeChanged) && !readOnlyRepositories)
            {
                using var runLock = AcquireRunLock();
                if (runLock is not null)
                {
                    if (docScopeChanged)
                    {
                        var docDbPath = Path.Combine(IndexDirectory, "index.sqlite");
                        if (File.Exists(docDbPath))
                        {
                            try
                            {
                                await using var docRepo = new SqliteIndexRepository(docDbPath);
                                await docRepo.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                                if (skipTypesChanged && updatedSkipExtensions.Count > 0)
                                {
                                    var purged = await docRepo.PurgeExcludedExtensionsAsync(updatedSkipExtensions, CancellationToken.None).ConfigureAwait(false);
                                    if (purged > 0) AppLog.Info($"Purged {purged} excluded document file(s) after SkipTypes change.");
                                }
                                await docRepo.ClearUsnCheckpointsAsync(CancellationToken.None).ConfigureAwait(false);
                                await docRepo.SetMetaAsync("usn_scope_fingerprint", string.Empty, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                            {
                                AppLog.Warn("Failed to purge excluded document files or clear USN checkpoints after scope update.", ex);
                            }
                        }
                    }
                    if (codeScopeChanged)
                    {
                        var codeDbPath = Path.Combine(IndexDirectory, "code.sqlite");
                        if (File.Exists(codeDbPath))
                        {
                            try
                            {
                                await using var codeRepo = new SqliteIndexRepository(codeDbPath);
                                await codeRepo.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
                                await codeRepo.ClearUsnCheckpointsAsync(CancellationToken.None).ConfigureAwait(false);
                                await codeRepo.SetMetaAsync("usn_scope_fingerprint", string.Empty, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                            {
                                AppLog.Warn("Failed to clear code USN checkpoints after scope update.", ex);
                            }
                        }
                    }
                }
                else
                {
                    AppLog.Warn("Skipped scope purge/USN clear because another process holds the indexing run lock.");
                }
            }
            AppLog.Info("settings saved");
            try { SettingsSaved?.Invoke(settings); }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException) { AppLog.Warn("settings side effect failed", error); }
        }
        finally { lifecycle.Release(); }
    }

    private static bool RequiresEngineReset(AppSettings current, AppSettings updated) =>
        !string.Equals(current.IndexDirectory, updated.IndexDirectory, StringComparison.OrdinalIgnoreCase)
        || !(current.Folders ?? []).SequenceEqual(updated.Folders ?? [], StringComparer.OrdinalIgnoreCase)
        || !(current.CodeFolders ?? []).SequenceEqual(updated.CodeFolders ?? [], StringComparer.OrdinalIgnoreCase)
        || !(current.Skipped ?? []).SequenceEqual(updated.Skipped ?? [], StringComparer.OrdinalIgnoreCase)
        || !(current.CodeSkipped ?? []).SequenceEqual(updated.CodeSkipped ?? [], StringComparer.OrdinalIgnoreCase)
        || !(current.SkipTypes ?? []).SequenceEqual(updated.SkipTypes ?? [], StringComparer.OrdinalIgnoreCase)
        || current.IncludeWordComments != updated.IncludeWordComments
        || current.IncludeWordHeadersFooters != updated.IncludeWordHeadersFooters
        || current.GeneratePageImages != updated.GeneratePageImages
        || current.DeferComplexParse != updated.DeferComplexParse
        || !string.Equals(current.InferenceExecutable, updated.InferenceExecutable, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(current.ModelDirectory, updated.ModelDirectory, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(current.ManifestPath, updated.ManifestPath, StringComparison.OrdinalIgnoreCase)
        || current.ProcessorOnly != updated.ProcessorOnly
        || !string.Equals(current.Accelerator, updated.Accelerator, StringComparison.OrdinalIgnoreCase)
        || current.InstallExecutionProviders != updated.InstallExecutionProviders;

// Memory pressure must free model, vector and preview caches, not merely halve concurrency.
    private Task ReleaseCachesForMemoryPressureAsync(CancellationToken cancellationToken) =>
        ReleaseCachesForMemoryPressureAsync(cancellationToken, keepMmapVectorCache: true);

    private async Task ReleaseCachesForMemoryPressureAsync(CancellationToken cancellationToken, bool keepMmapVectorCache)
    {
        IIndexRepository[] openStores;
        IEmbeddingService? currentEmbeddings;
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stopping != 0 || disposed) return;
            await repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { openStores = repositories.ToArray(); }
            finally { repositoryGate.Release(); }
            lock (embeddingsSync) { currentEmbeddings = embeddings; }
        }
        finally { lifecycle.Release(); }

        // Release heavy I/O and IPC caches outside lifecycle without tearing down active UI preview sessions.
        RasterLruCache.Clear();
        FastTextPreviewCache.Clear();
        FastRasterPreviewCache.Clear();
        VerifiedSourceFingerprints.Clear();
        SearchText.ClearCaches();
        try { MemoryPressureReleased?.Invoke(); } catch { }
        foreach (var store in openStores)
        {
            if (store is SqliteIndexRepository sqlite)
            {
                try { sqlite.TrimMemory(keepMmapVectorCache); }
                catch (ObjectDisposedException) { }
            }
        }
        try { await RetirePreviewServerIfIdleAsync().ConfigureAwait(false); } catch { }
        if (currentEmbeddings is InferenceHostClient hostClient)
        {
            try { await hostClient.TrimIdleSessionsAsync(cancellationToken).ConfigureAwait(false); } catch { }
        }
        try { await DisposeBackgroundMediaClientAsync(reportUnsettled: true, onlyIfIdle: true).ConfigureAwait(false); }
        catch (Exception error)
        {
            AppLog.Warn("Background media worker disposal under memory pressure failed", error);
            backgroundError ??= error.GetType().Name + ": " + error.Message;
        }
    }

    private long lastInteractiveWarmupTick = -60_000;
    private long lastPreviewWorkerPrewarmTick = -60_000;

    public void WarmupForInteractiveIntent()
    {
        if (Volatile.Read(ref disposed) || Volatile.Read(ref stopping) != 0) return;
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref lastInteractiveWarmupTick);
        if (now - prev < 10_000) return;
        if (Interlocked.CompareExchange(ref lastInteractiveWarmupTick, now, prev) != prev) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref disposed) || Volatile.Read(ref stopping) != 0) return;
                if (Volatile.Read(ref docRepository) is SqliteIndexRepository docRepo)
                {
                    await docRepo.WarmSearchCachesIfReadyAsync(lifetimeStop.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort intent warmup only.
            }
        });
    }

    public void PrewarmPreviewWorker()
    {
        if (Volatile.Read(ref disposed) || Volatile.Read(ref stopping) != 0) return;
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref lastPreviewWorkerPrewarmTick);
        if (now - prev < 30_000) return;
        if (Interlocked.CompareExchange(ref lastPreviewWorkerPrewarmTick, now, prev) != prev) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref disposed) || Volatile.Read(ref stopping) != 0) return;
                string hostExe = settings.InferenceExecutable ?? ResolveInferenceExecutable();
                string workspace = PreviewWorkspaceRoot;
                Directory.CreateDirectory(workspace);
                var client = GetPreviewServer(hostExe, workspace);
                await client.PrewarmAsync(lifetimeStop.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort worker prewarm only.
            }
        });
    }

    public async Task TrimIdleMemoryAsync(CancellationToken cancellationToken = default)
    {
        if (stopping != 0 || disposed) return;
        await ReleaseCachesForMemoryPressureAsync(cancellationToken, keepMmapVectorCache: true).ConfigureAwait(false);
    }

    internal void ClearPerQueryCachesForBenchmark()
    {
        IIndexRepository[] openStores;
        IEmbeddingService? currentEmbeddings;
        lock (readerSync)
        {
            if (disposed || stopping != 0) return;
        }
        if (repositoryGate.Wait(200))
        {
            try { openStores = repositories.ToArray(); }
            finally { repositoryGate.Release(); }
        }
        else
        {
            openStores = [];
        }
        lock (embeddingsSync) { currentEmbeddings = embeddings; }
        foreach (var store in openStores)
        {
            if (store is SqliteIndexRepository sqlite)
                sqlite.ClearPerQueryCachesForBenchmark();
        }
        if (currentEmbeddings is InferenceHostClient hostClient)
        {
            hostClient.ClearQueryEmbeddingCacheForBenchmark();
            Stage2Rescorer.ClearRerankCacheForBenchmark(hostClient);
        }
        SearchService.ClearPerQueryCachesForBenchmark(openStores, currentEmbeddings);
    }

private async Task DisposeRepositoriesCoreAsync()
    {
        var failures = new List<Exception>();
        try
        {
            foreach (var store in repositories)
            {
                try { await store.DisposeAsync(); }
                catch (Exception error) { failures.Add(error); }
            }
        }
        finally
        {
            repositories.Clear();
            docRepository = null;
            codeRepository = null;
        }
        if (failures.Count != 0) throw new AggregateException("Repository cleanup failed.", failures);
    }

private async Task ReleaseResourcesAsync()
    {
        var failures = new List<Exception>();
        try { await StopSourceOperationsAsync(); }
        catch(Exception error) { failures.Add(error); }
        try { await DrainActiveReadersAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        await repositoryGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeRepositoriesCoreAsync();
        }
        catch (AggregateException error) { failures.AddRange(error.InnerExceptions); }
        catch (Exception error) { failures.Add(error); }
        finally { repositoryGate.Release(); }

        IEmbeddingService? currentEmbeddings;
        lock (embeddingsSync)
        {
            currentEmbeddings = embeddings;
            embeddings = null;
            cachedEmbeddingInfo = null;
            cachedEmbeddingInfoOwner = null;
        }
        Volatile.Write(ref backgroundEmbeddingUnavailable, 0);
        try { if (currentEmbeddings is not null) await currentEmbeddings.DisposeAsync(); }
        catch (Exception error) { failures.Add(error); }
        try { await DisposeBackgroundMediaClientAsync(reportUnsettled: true).ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0) throw new AggregateException("Backend resource cleanup failed.", failures);
    }

private Task ConfigureWatchingAsync()
    {
        if (!enableBackgroundIndexing || !settings.BackgroundIndexingEnabled || !settings.SetUp || stopping != 0)
            return Task.CompletedTask;
        return StartWatchingAsync();
    }

private async Task StartWatchingAsync()
    {
        if (!enableBackgroundIndexing || !settings.BackgroundIndexingEnabled || !settings.SetUp || stopping != 0) return;
        await watchingLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (background != null || stopping != 0 || !settings.BackgroundIndexingEnabled || !settings.SetUp) return;
            var stores = await GetRepositoriesAsync(lifetimeStop.Token).ConfigureAwait(false);
            var repository = stores[0];
            var codeRepository = stores[1];
            await repository.ResetHangingTasksAsync(lifetimeStop.Token).ConfigureAwait(false);
            await codeRepository.ResetHangingTasksAsync(lifetimeStop.Token).ConfigureAwait(false);

            var mediaHostPath = settings.InferenceExecutable ?? Path.Combine(applicationDirectory, "inference", "WinSight.InferenceHost.exe");
            background = new BackgroundIndexCoordinator(
                settings,
                async (request, token) =>
                {
                    await IndexAsync(request, cancellationToken: token);
                    backgroundError = null;
                },
                error => {
                    if (error is not ObjectDisposedException)
                    {
                        backgroundError = error.GetType().Name + ": " + error.Message;
                    }
                },
                ignoredRoots: [dataDirectory, IndexDirectory],
                indexingAllowed: () => indexing.State == IndexingControlState.Running && stopping == 0,
                isOnAcPower: isOnAcPower,
                repository: repository,
                indexPaths: IndexPathsBackgroundAsync,
                hostSignals: runtimeHostSignals,
                indexPathsWithTasks: IndexPathsBackgroundWithTasksAsync,
                releaseCaches: ReleaseCachesForMemoryPressureAsync,
                codeRepository: codeRepository,
                canUpgradeMediaSampling: () => !settings.DeferComplexParse && Volatile.Read(ref backgroundEmbeddingUnavailable) == 0 && File.Exists(mediaHostPath));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            backgroundError = error.GetType().Name + ": " + error.Message;
            AppLog.Warn("Failed to start background index watching", error);
        }
        finally
        {
            watchingLock.Release();
        }
    }

    private ResidentHostState CaptureResidentHostState()
    {
        bool embeddingActive = false;
        bool rerankerActive = false;
        bool npuQuietActive = false;
        lock (embeddingsSync)
        {
            if (embeddings is InferenceHostClient hc)
            {
                embeddingActive = hc.IsSessionLive;
                rerankerActive = hc.IsRerankerWarm;
                npuQuietActive = hc.SupportsNpuQuiet && embeddingActive;
            }
            else if (embeddings is not null)
            {
                embeddingActive = true;
            }
        }

        int ocrSlots = 0;
        lock (backgroundMediaGate)
        {
            if (backgroundMediaClient is not null)
                ocrSlots = backgroundMediaClient.EffectiveOcrWorkerSlots;
        }

        bool previewActive;
        lock (previewServerLock)
            previewActive = previewServer is not null;

        return new ResidentHostState(embeddingActive, rerankerActive, ocrSlots, previewActive, npuQuietActive);
    }

    internal SystemResourceDiagnostics BuildResourceDiagnosticsSnapshot()
    {
        var memory = runtimeHostSignals.GetMemoryInfo();
        var hardware = runtimeHostSignals.GetHardwareProfile();
        var npu = runtimeHostSignals.GetNpuDriverDiagnostic();
        var tier = ResourceBudgetController.ClassifyTier(hardware.TotalPhysicalBytes, hardware.LogicalProcessorCount);
        var resident = CaptureResidentHostState();
        ulong mmapBudget = (ulong)CrossHostMemoryAdmission.ComputeRecommendedSqliteReaderMmapBytes(hardware.TotalPhysicalBytes, memory.AvailablePhysicalBytes);
        var admission = CrossHostMemoryAdmission.Evaluate(memory, hardware, resident, mmapBudgetBytes: mmapBudget, webView2Active: resident.PreviewServerActive);
        return new SystemResourceDiagnostics(tier.ToString(), npu, admission, settings.AllowBatteryNpuQuietBackfill);
    }

    public Task<SystemResourceDiagnostics?> GetResourceDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0 || Volatile.Read(ref disposed), this);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<SystemResourceDiagnostics?>(BuildResourceDiagnosticsSnapshot());
    }

    private bool IsNpuQuietBackfillAvailable()
    {
        if (stopping != 0 || disposed) return false;
        if (settings.Accelerator is not ("auto" or "npu")) return false;
        lock (embeddingsSync)
        {
            return embeddings is InferenceHostClient { SupportsNpuQuiet: true };
        }
    }

private async Task StopWatchingAsync()
    {
        await watchingLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = background;
            background = null;
            if (previous is not null)
            {
                try { await previous.DisposeAsync(); }
                catch (Exception error)
                {
                    backgroundError = error.GetType().Name + ": " + error.Message;
                    try { await DisposeBackgroundMediaClientAsync(reportUnsettled: true).ConfigureAwait(false); } catch { }
                    throw;
                }
            }
            await DisposeBackgroundMediaClientAsync(reportUnsettled: true).ConfigureAwait(false);
        }
        finally
        {
            watchingLock.Release();
        }
    }

    private async Task<NativeMediaProcessClient?> AcquireBackgroundMediaClientAsync(string mediaHost)
    {
        if (stopping != 0 || Volatile.Read(ref disposed) || !File.Exists(mediaHost)) return null;

        NativeMediaProcessClient? staleClient = null;
        TaskCompletionSource? staleTcs = null;
        lock (backgroundMediaGate)
        {
            if (stopping != 0 || Volatile.Read(ref disposed)) return null;
            backgroundMediaIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (backgroundMediaClient is not null
                && !backgroundMediaDisposePending
                && !backgroundMediaClient.HasUnsettledResources
                && string.Equals(backgroundMediaHost, mediaHost, StringComparison.OrdinalIgnoreCase))
            {
                backgroundMediaRefCount++;
                return backgroundMediaClient;
            }

            if (backgroundMediaClient is not null && backgroundMediaClient.HasUnsettledResources && backgroundMediaRefCount > 0)
                backgroundMediaDisposePending = true;

            if (backgroundMediaClient is not null && backgroundMediaRefCount == 0)
            {
                staleClient = backgroundMediaClient;
                backgroundMediaClient = null;
                backgroundMediaHost = null;
                backgroundMediaDisposePending = false;
                staleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                backgroundMediaInFlightDisposals.Add(staleTcs.Task);
            }
        }

        if (staleClient is not null)
            await DisposeTrackedBackgroundMediaClientAsync(staleClient, staleTcs!, reportUnsettled: true).ConfigureAwait(false);

        var preflightMemory = runtimeHostSignals.GetMemoryInfo();
        var preflightHardware = runtimeHostSignals.GetHardwareProfile();
        var admission = CrossHostMemoryAdmission.Evaluate(
            preflightMemory,
            preflightHardware,
            CaptureResidentHostState(),
            requestedExtraBytes: 520UL * 1024 * 1024);
        if (admission.TrimRecommended)
        {
            long nowTick = Environment.TickCount64;
            long prevTrim = Interlocked.Read(ref lastPreflightTrimTick64);
            if (prevTrim == long.MinValue || nowTick - prevTrim >= 30_000)
            {
                if (Interlocked.CompareExchange(ref lastPreflightTrimTick64, nowTick, prevTrim) == prevTrim)
                {
                    IEmbeddingService? currentEmbeddings;
                    lock (embeddingsSync) { currentEmbeddings = embeddings; }
                    if (currentEmbeddings is InferenceHostClient { IsSessionLive: true } hostClient)
                    {
                        try { await hostClient.TrimIdleSessionsAsync(lifetimeStop.Token).ConfigureAwait(false); }
                        catch { }
                    }
                    try { await RetirePreviewServerIfIdleAsync().ConfigureAwait(false); } catch { }
                    preflightMemory = runtimeHostSignals.GetMemoryInfo();
                    admission = CrossHostMemoryAdmission.Evaluate(
                        preflightMemory,
                        preflightHardware,
                        CaptureResidentHostState(),
                        requestedExtraBytes: 520UL * 1024 * 1024);
                }
            }
        }

        var workspace = MediaTaskFiles.LocalPath(Path.Combine(dataDirectory, "media-tasks"));
        using var dataPin = SafeFile.Open(dataDirectory, directory: true);
        Directory.CreateDirectory(workspace);
        using var workspacePin = SafeFile.Open(workspace, directory: true);
        var created = new NativeMediaProcessClient(new NativeMediaProcessOptions
        {
            HostExecutable = mediaHost,
            WorkspaceRoot = workspace,
            UseWarmImageWorker = true,
            MaxOcrWorkers = admission.RecommendedOcrWorkers
        });

        NativeMediaProcessClient? discardCreated = null;
        NativeMediaProcessClient? selected = null;
        lock (backgroundMediaGate)
        {
            backgroundMediaIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (stopping != 0 || Volatile.Read(ref disposed))
            {
                discardCreated = created;
            }
            else if (backgroundMediaClient is null)
            {
                backgroundMediaClient = created;
                backgroundMediaHost = mediaHost;
                backgroundMediaRefCount = 1;
                backgroundMediaDisposePending = false;
                selected = created;
            }
            else if (!backgroundMediaDisposePending
                && !backgroundMediaClient.HasUnsettledResources
                && string.Equals(backgroundMediaHost, mediaHost, StringComparison.OrdinalIgnoreCase))
            {
                backgroundMediaRefCount++;
                discardCreated = created;
                selected = backgroundMediaClient;
            }
            else
            {
                // Older client is still active with pending disposal; return unshared client owned by caller batch.
                selected = created;
            }
        }

        if (discardCreated is not null)
            await discardCreated.DisposeAsync().ConfigureAwait(false);
        return selected;
    }

    private async ValueTask ReleaseBackgroundMediaClientAsync(NativeMediaProcessClient client)
    {
        NativeMediaProcessClient? toDispose = null;
        TaskCompletionSource? disposeTcs = null;
        lock (backgroundMediaGate)
        {
            if (ReferenceEquals(backgroundMediaClient, client))
            {
                if (backgroundMediaRefCount > 0)
                    backgroundMediaRefCount--;

                backgroundMediaLastUsedTick64 = Environment.TickCount64;
                if (backgroundMediaRefCount == 0)
                {
                    if (backgroundMediaDisposePending || stopping != 0 || Volatile.Read(ref disposed) || client.HasUnsettledResources)
                    {
                        toDispose = backgroundMediaClient;
                        backgroundMediaClient = null;
                        backgroundMediaHost = null;
                        backgroundMediaDisposePending = false;
                        backgroundMediaIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        disposeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        backgroundMediaInFlightDisposals.Add(disposeTcs.Task);
                    }
                    else
                    {
                        backgroundMediaIdleTimer ??= new System.Threading.Timer(
                            static state => ((DesktopBackend)state!).OnBackgroundMediaIdleTimer(),
                            this,
                            Timeout.InfiniteTimeSpan,
                            Timeout.InfiniteTimeSpan);
                        backgroundMediaIdleTimer.Change(BackgroundMediaIdleTimeout, Timeout.InfiniteTimeSpan);
                    }
                }
            }
            else
            {
                toDispose = client;
                disposeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                backgroundMediaInFlightDisposals.Add(disposeTcs.Task);
            }
        }

        if (toDispose is not null)
            await DisposeTrackedBackgroundMediaClientAsync(toDispose, disposeTcs!, reportUnsettled: true).ConfigureAwait(false);
    }

    private void OnBackgroundMediaIdleTimer()
    {
        _ = DisposeBackgroundMediaClientIfIdleAsync();
    }

    private async Task DisposeBackgroundMediaClientIfIdleAsync()
    {
        try
        {
            await DisposeBackgroundMediaClientAsync(reportUnsettled: true, onlyIfIdle: true).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            backgroundError ??= error.GetType().Name + ": " + error.Message;
        }
    }

    private async Task DisposeBackgroundMediaClientAsync(bool reportUnsettled, bool onlyIfIdle = false)
    {
        NativeMediaProcessClient? toDispose = null;
        TaskCompletionSource? disposeTcs = null;
        Task[]? inFlight = null;
        lock (backgroundMediaGate)
        {
            if (!onlyIfIdle && backgroundMediaInFlightDisposals.Count > 0)
                inFlight = backgroundMediaInFlightDisposals.ToArray();

            if (backgroundMediaClient is not null)
            {
                if (backgroundMediaRefCount > 0)
                {
                    if (!onlyIfIdle)
                        backgroundMediaDisposePending = true;
                }
                else if (!onlyIfIdle || Environment.TickCount64 - backgroundMediaLastUsedTick64 >= (long)BackgroundMediaIdleTimeout.TotalMilliseconds - 500)
                {
                    toDispose = backgroundMediaClient;
                    backgroundMediaClient = null;
                    backgroundMediaHost = null;
                    backgroundMediaDisposePending = false;
                    backgroundMediaIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    disposeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    backgroundMediaInFlightDisposals.Add(disposeTcs.Task);
                }
            }
        }

        Exception? firstFailure = null;
        if (toDispose is not null)
        {
            try
            {
                await DisposeTrackedBackgroundMediaClientAsync(toDispose, disposeTcs!, reportUnsettled).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                firstFailure = error;
            }
        }

        if (inFlight is not null)
        {
            try { await Task.WhenAll(inFlight).ConfigureAwait(false); }
            catch (Exception error) { firstFailure ??= error; }
        }

        if (firstFailure is not null)
            throw firstFailure;
    }

    private async Task DisposeTrackedBackgroundMediaClientAsync(NativeMediaProcessClient client, TaskCompletionSource tcs, bool reportUnsettled)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
            tcs.TrySetResult();
        }
        catch (Exception cleanup)
        {
            if (reportUnsettled) indexing.ReportUnsettled(cleanup);
            tcs.TrySetException(cleanup);
            _ = tcs.Task.Exception;
            throw;
        }
        finally
        {
            lock (backgroundMediaGate)
                backgroundMediaInFlightDisposals.Remove(tcs.Task);
        }
    }

public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        CancelActivePrefetch();
        var failures = new List<Exception>();
        var stopped = indexing.StopAsync();
        var cancelled = lifetimeStop.CancelAsync();
        try { await stopped.ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        try { await cancelled.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (Exception error) { failures.Add(error); }
        if (maintenanceLoop is not null)
        {
            try { await maintenanceLoop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException) { failures.Add(error); }
        }
        var activeRebuild = Volatile.Read(ref rebuildTask);
        if (activeRebuild is not null)
        {
            try { await activeRebuild.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException) { failures.Add(error); }
        }
        await reconfiguration.WaitAsync().ConfigureAwait(false);
        try
        {
            try { await StopWatchingAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            try { await DisposeMcpSearchHostAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
            await lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                Volatile.Write(ref disposed, true);
                try { await ReleaseResourcesAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            }
            finally { lifecycle.Release(); }
            if (failures.Count != 0) throw new AggregateException("Backend shutdown completed with errors.", failures);
        }
        finally
        {
            reconfiguration.Release();
            System.Threading.Timer? idleTimer;
            lock (backgroundMediaGate)
            {
                idleTimer = backgroundMediaIdleTimer;
                backgroundMediaIdleTimer = null;
            }
            if (idleTimer is not null)
            {
                try { await idleTimer.DisposeAsync().ConfigureAwait(false); }
                catch { }
            }
            if (cancelled.IsCompleted) lifetimeStop.Dispose();
            else _ = RetireLifetimeAsync(cancelled);
        }
    }

    private IDisposable? AcquireRunLock()
    {
        lock (runLockSync)
        {
            if (activeRunLockCount == 0)
            {
                activeRunLock = IndexRunLock.TryAcquire(dataDirectory);
                if (activeRunLock is null) return null;
            }
            activeRunLockCount++;
            return new RunLockLease(this);
        }
    }

    private void ReleaseRunLock()
    {
        lock (runLockSync)
        {
            if (activeRunLockCount <= 0) return;
            activeRunLockCount--;
            if (activeRunLockCount == 0)
            {
                activeRunLock?.Dispose();
                activeRunLock = null;
            }
        }
    }

    private sealed class RunLockLease(DesktopBackend owner) : IDisposable
    {
        private DesktopBackend? owner = owner;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.ReleaseRunLock();
    }

    private IDisposable SuppressAndCancelBackfill() => SuppressAndCancelBackfillWithStatus(out _);

    private IDisposable SuppressAndCancelBackfillWithStatus(out bool cancelledActive)
    {
        CancellationTokenSource? cts;
        lock (backfillCancelSync)
        {
            backfillPreemptions++;
            cts = activeBackfillCts;
            cancelledActive = cts is not null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return new PreemptionLease(this);
    }

    private void ReleaseBackfillPreemption()
    {
        lock (backfillCancelSync)
        {
            if (backfillPreemptions > 0) backfillPreemptions--;
        }
    }

    private sealed class PreemptionLease(DesktopBackend owner) : IDisposable
    {
        private DesktopBackend? owner = owner;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.ReleaseBackfillPreemption();
    }

    private ReaderLease EnterReader()
    {
        lock (readerSync)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0 || blockingReaders, this);
            if (activeReaders == 0 && readersDrained.Task.IsCompleted)
                readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            activeReaders++;
            return new ReaderLease(this);
        }
    }

    private bool TryEnterReader(out ReaderLease? lease)
    {
        lock (readerSync)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            if (blockingReaders)
            {
                lease = null;
                return false;
            }
            if (activeReaders == 0 && readersDrained.Task.IsCompleted)
                readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            activeReaders++;
            lease = new ReaderLease(this);
            return true;
        }
    }

    private void ExitReader()
    {
        lock (readerSync)
        {
            if (activeReaders <= 0) return;
            activeReaders--;
            if (activeReaders == 0 && blockingReaders)
                readersDrained.TrySetResult();
        }
    }

    private async Task DrainActiveReadersAsync(CancellationToken cancellationToken)
    {
        Task? waitTask = null;
        lock (readerSync)
        {
            blockingReaders = true;
            if (activeReaders > 0)
                waitTask = readersDrained.Task;
        }
        if (waitTask is not null)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            try { await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
    }

    private void ResumeReadersIfAlive()
    {
        lock (readerSync)
        {
            if (!disposed && stopping == 0)
                blockingReaders = false;
        }
    }

    private sealed class ReaderLease(DesktopBackend owner) : IDisposable
    {
        private DesktopBackend? owner = owner;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.ExitReader();
    }

    private async Task<RebuildOutcome> ExecuteProtectedRebuildSwapAsync(Func<Task<RebuildOutcome>> performSwitch, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            await DrainActiveReadersAsync(cancellationToken).ConfigureAwait(false);
            await repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DisposeRepositoriesCoreAsync().ConfigureAwait(false);
                return await performSwitch().ConfigureAwait(false);
            }
            finally { repositoryGate.Release(); }
        }
        finally
        {
            ResumeReadersIfAlive();
            lifecycle.Release();
        }
    }

    private async Task ConfigureMcpSearchHostAsync(CancellationToken cancellationToken)
    {
        await mcpHostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool desired = enableMcpSearchHost && !readOnlyRepositories && stopping == 0 && !Volatile.Read(ref disposed) && settings.EnableMcpServer;
            string currentIdxDir = PathAuthorization.Canonical(IndexDirectory);
            if (desired && mcpSearchHost is not null && !string.Equals(mcpSearchHostIndexDir, currentIdxDir, StringComparison.OrdinalIgnoreCase))
            {
                await mcpSearchHost.DisposeAsync().ConfigureAwait(false);
                mcpSearchHost = null;
                mcpSearchHostIndexDir = null;
            }
            if (desired && mcpSearchHost is null)
            {
                var host = new McpSearchHost(
                    dataDirectory,
                    () => IndexDirectory,
                    () => Volatile.Read(ref stopping) == 0 && !Volatile.Read(ref disposed) && settings.EnableMcpServer,
                    SearchAsync,
                    SearchMultiHopAsync);
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
                mcpSearchHost = host;
                mcpSearchHostIndexDir = currentIdxDir;
            }
            else if (!desired && mcpSearchHost is not null)
            {
                var old = mcpSearchHost;
                mcpSearchHost = null;
                mcpSearchHostIndexDir = null;
                await old.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            mcpHostGate.Release();
        }
    }

    private async Task DisposeMcpSearchHostAsync()
    {
        await mcpHostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var old = mcpSearchHost;
            mcpSearchHost = null;
            mcpSearchHostIndexDir = null;
            if (old is not null)
                await old.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            mcpHostGate.Release();
        }
    }

private async Task RetireLifetimeAsync(Task cancelled)
    {
        try { await cancelled; }
        catch (Exception error) { backgroundError = "Shutdown cancellation failed: " + error.Message; }
        finally { lifetimeStop.Dispose(); }
    }
}

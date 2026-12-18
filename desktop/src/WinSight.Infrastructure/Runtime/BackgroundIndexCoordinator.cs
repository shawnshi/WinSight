using System.Collections.Concurrent;
using System.Threading.Channels;
using WinSight.Core;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Runtime;

public sealed class BackgroundIndexCoordinator : IAsyncDisposable
{
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly Channel<bool> signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly record struct WatcherDispatch(IncrementalIndexQueue TargetQueue, string Path, string Root, bool IsCode, WatcherChangeTypes ChangeType, string? OldPath);
    private readonly Channel<WatcherDispatch> watcherEvents = Channel.CreateBounded<WatcherDispatch>(new BoundedChannelOptions(4096)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource stop = new();
    private readonly Task watcherPump;
    private readonly Task worker;
    private readonly Task timer;
    private readonly AppSettings settings;
    private readonly Func<IndexRequest, CancellationToken, Task> index;
    private readonly Action<Exception> onError;
    private readonly TimeSpan debounce;
    private readonly IReadOnlyList<string> ignoredRoots;
    private readonly Func<bool> indexingAllowed;
    private readonly Func<bool> isOnAcPower;
    private readonly TimeSpan policyPoll;
    private readonly object policyGate = new();
    private readonly object delayedTimerGate = new();
    private readonly SemaphoreSlim queueWorkGate = new(1, 1);
    private readonly ConcurrentDictionary<long, Task> inflightOps = new();
    private long nextInflightOpId;
    private readonly IncrementalIndexQueue? queue;
    private readonly IncrementalIndexQueue? codeQueue;
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<string>, bool, CancellationToken, Task>? indexPaths;
    private readonly HostSignals hostSignals;
    private readonly ResourceBudgetController budgetController;
    private CancellationTokenSource? activePolicyStop;
    private Task? activePolicyCancellation;
    private Timer? delayedSignalTimer;
    private long delayedSignalDueTick = long.MaxValue;
    private int disposed;
    private bool queueReconciled;
    private bool codeQueueReconciled;
    private readonly Func<CancellationToken, Task>? releaseCaches;
    private int releasingCaches;
    private long lastCacheReleaseTick = long.MinValue;
    private const long CacheReleaseCooldownMs = 120_000;

    private bool IsStoppingOrDisposed()
    {
        if (Volatile.Read(ref disposed) != 0) return true;
        try { return stop.IsCancellationRequested; }
        catch (ObjectDisposedException) { return true; }
    }

    private void OnMemoryPressureTriggered()
    {
        if (IsStoppingOrDisposed() || releaseCaches is null) return;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastCacheReleaseTick);
        if (last != long.MinValue && (now - last) < CacheReleaseCooldownMs) return;
        if (Interlocked.CompareExchange(ref releasingCaches, 1, 0) != 0) return;
        Interlocked.Exchange(ref lastCacheReleaseTick, now);
        TrackInflight(ReleaseCachesAsync);
    }

    private async Task ReleaseCachesAsync()
    {
        try
        {
            if (IsStoppingOrDisposed() || releaseCaches is null) return;
            await releaseCaches(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsStoppingOrDisposed()) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
        catch (Exception error) { onError(error); }
        finally
        {
            Interlocked.Exchange(ref releasingCaches, 0);
        }
    }

    public Task Completion => worker;
    public Exception? Failure => worker.Exception?.GetBaseException();
    public IncrementalIndexQueue? Queue => queue;
    public IncrementalIndexQueue? CodeQueue => codeQueue;
    public long WatcherOverflows => (queue?.WatcherOverflows ?? 0) + (codeQueue?.WatcherOverflows ?? 0);
    public ResourceBudgetController BudgetController => budgetController;

    public BackgroundIndexCoordinator(AppSettings settings, Func<IndexRequest, CancellationToken, Task> index,
        Action<Exception> onError, TimeSpan? debounce = null, TimeSpan? reconcile = null,
        IReadOnlyList<string>? ignoredRoots = null, Func<bool>? indexingAllowed = null,
        Func<bool>? isOnAcPower = null, TimeSpan? policyPoll = null,
        IIndexRepository? repository = null,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, bool, CancellationToken, Task>? indexPaths = null,
        IncrementalIndexQueue? queue = null,
        HostSignals? hostSignals = null,
        ResourceBudgetController? budgetController = null,
        Func<CancellationToken, Task>? releaseCaches = null,
        IIndexRepository? codeRepository = null,
        Func<bool>? canUpgradeMediaSampling = null,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, bool, IReadOnlyDictionary<string, IndexTask>, CancellationToken, Task>? indexPathsWithTasks = null)
    {
        this.settings = settings;
        this.index = index;
        this.onError = onError;
        this.debounce = debounce ?? TimeSpan.FromMilliseconds(500);
        this.ignoredRoots = ignoredRoots?.ToArray() ?? [];
        this.indexingAllowed = indexingAllowed ?? (() => true);
        this.isOnAcPower = isOnAcPower ?? PowerSource.IsOnAcPower;
        this.policyPoll = policyPoll ?? TimeSpan.FromSeconds(30);
        this.releaseCaches = releaseCaches;
        this.indexPaths = indexPaths;
        var skipExtensions = SkipTypesPolicy.ToExtensionSet(settings.SkipTypes);
        var docExcluded = (settings.Skipped ?? []).Concat(this.ignoredRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var codeExcluded = (settings.CodeSkipped ?? []).Concat(this.ignoredRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var effectiveReconcile = reconcile ?? TimeSpan.FromMinutes(15);
        this.queue = queue ?? (repository != null
            ? new IncrementalIndexQueue(repository, indexPaths, onError, reconcileInterval: effectiveReconcile)
            {
                AuthorizedRoots = settings.Folders,
                ExcludedRoots = docExcluded,
                SkipExtensions = skipExtensions,
                CanUpgradeMediaSampling = canUpgradeMediaSampling,
                IndexPathsWithTasks = indexPathsWithTasks
            }
            : null);
        this.codeQueue = codeRepository != null
            ? new IncrementalIndexQueue(codeRepository, indexPaths, onError, reconcileInterval: effectiveReconcile)
            {
                AuthorizedRoots = settings.CodeFolders,
                ExcludedRoots = codeExcluded,
                IndexPathsWithTasks = indexPathsWithTasks
            }
            : null;
        if (hostSignals != null)
        {
            this.hostSignals = hostSignals;
            if (isOnAcPower is null)
                this.isOnAcPower = () => this.hostSignals.GetPowerInfo().IsAcPower;
        }
        else if (isOnAcPower != null)
        {
            this.hostSignals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(isOnAcPower(), false, 100),
                onError: onError);
        }
        else
        {
            this.hostSignals = new HostSignals(onError: onError);
        }

        this.budgetController = budgetController ?? new ResourceBudgetController(this.hostSignals,
            onMemoryPressure: releaseCaches is null ? null : OnMemoryPressureTriggered,
            allowBatteryNpuQuietBackfill: () => this.settings.AllowBatteryNpuQuietBackfill);
        if (this.queue != null)
        {
            this.queue.IsBattery = () => !this.hostSignals.GetPowerInfo().IsAcPower;
        }
        if (this.codeQueue != null)
        {
            this.codeQueue.IsBattery = () => !this.hostSignals.GetPowerInfo().IsAcPower;
        }
        if (this.policyPoll <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(policyPoll));
        foreach (var root in settings.Folders.Concat(settings.CodeFolders).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Configured folder is unavailable: {root}");
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException($"Reparse-point root is not watched: {root}");
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024
                };
                watcher.Changed += Changed;
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Changed;
                watcher.Error += (_, eventArgs) =>
                {
                    var ex = eventArgs.GetException();
                    onError(ex);
                    if (this.queue != null)
                    {
                        foreach (var f in settings.Folders)
                        {
                            if (DesktopBackend.IsUnder(root, f) || DesktopBackend.IsUnder(f, root))
                                this.queue.OnWatcherError(f, ex);
                        }
                    }
                    if (this.codeQueue != null)
                    {
                        foreach (var f in settings.CodeFolders)
                        {
                            if (DesktopBackend.IsUnder(root, f) || DesktopBackend.IsUnder(f, root))
                                this.codeQueue.OnWatcherError(f, ex);
                        }
                    }
                    Signal();
                };
                watchers.Add(watcher);
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                onError(error);
            }
        }
        watcherPump = PumpWatcherEventsAsync();
        worker = RunAsync();
        timer = TickAsync(reconcile ?? TimeSpan.FromMinutes(15));
        Signal();
    }

    private (string? DocRoot, string? CodeRoot) MatchScopes(string fullPath)
    {
        string? docRoot = null;
        foreach (var f in settings.Folders)
        {
            if (DesktopBackend.IsUnder(fullPath, f) && (docRoot is null || f.Length > docRoot.Length))
                docRoot = f;
        }
        string? codeRoot = null;
        foreach (var f in settings.CodeFolders)
        {
            if (DesktopBackend.IsUnder(fullPath, f) && (codeRoot is null || f.Length > codeRoot.Length))
                codeRoot = f;
        }
        return (docRoot, codeRoot);
    }

    private void TrackInflight(Func<Task> start)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        long id = Interlocked.Increment(ref nextInflightOpId);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inflightOps[id] = done.Task;
        _ = RunTrackedAsync(id, done, start);
    }

    private async Task RunTrackedAsync(long id, TaskCompletionSource done, Func<Task> start)
    {
        try
        {
            await start().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            onError(error);
        }
        finally
        {
            inflightOps.TryRemove(id, out _);
            done.TrySetResult();
        }
    }

    private void DispatchWatcherEvent(IncrementalIndexQueue targetQueue, string path, string root, bool isCode, WatcherChangeTypes changeType, string? oldPath)
    {
        if (IsStoppingOrDisposed()) return;
        if (!watcherEvents.Writer.TryWrite(new WatcherDispatch(targetQueue, path, root, isCode, changeType, oldPath)))
        {
            targetQueue.OnWatcherError(root, new InvalidOperationException("Watcher event channel saturated."));
            Signal();
        }
    }

    private async Task PumpWatcherEventsAsync()
    {
        var drained = new List<WatcherDispatch>(128);
        var perQueue = new Dictionary<IncrementalIndexQueue, List<(string Path, string Root, bool Code, WatcherChangeTypes ChangeType, string? OldPath)>>();
        try
        {
            while (await watcherEvents.Reader.WaitToReadAsync(stop.Token).ConfigureAwait(false))
            {
                drained.Clear();
                while (drained.Count < 128 && watcherEvents.Reader.TryRead(out var item))
                    drained.Add(item);
                if (drained.Count == 0) continue;

                perQueue.Clear();
                foreach (var item in drained)
                {
                    if (!perQueue.TryGetValue(item.TargetQueue, out var list))
                    {
                        list = [];
                        perQueue[item.TargetQueue] = list;
                    }
                    list.Add((item.Path, item.Root, item.IsCode, item.ChangeType, item.OldPath));
                }

                foreach (var (targetQueue, batch) in perQueue)
                {
                    try
                    {
                        await targetQueue.EnqueueEventsBatchAsync(batch, stop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                    catch (Exception error)
                    {
                        onError(error);
                    }
                }
                Signal();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            onError(error);
        }
    }

    private void Changed(object sender, FileSystemEventArgs args)
    {
        if (IncrementalIndexQueue.IsTemporaryFile(args.FullPath) &&
            (args is not RenamedEventArgs rTemp || IncrementalIndexQueue.IsTemporaryFile(rTemp.OldFullPath)))
            return;

        var ignored = ignoredRoots.Any(root => DesktopBackend.IsUnder(args.FullPath, root));
        if (ignored)
        {
            if (args is RenamedEventArgs renIgnored && !ignoredRoots.Any(root => DesktopBackend.IsUnder(renIgnored.OldFullPath, root)))
            {
                var (oldDocRoot, oldCodeRoot) = MatchScopes(renIgnored.OldFullPath);
                if (oldDocRoot != null)
                {
                    if (queue != null)
                        DispatchWatcherEvent(queue, renIgnored.OldFullPath, oldDocRoot, false, WatcherChangeTypes.Deleted, null);
                    else
                        Signal();
                }
                if (oldCodeRoot != null)
                {
                    if (codeQueue != null)
                        DispatchWatcherEvent(codeQueue, renIgnored.OldFullPath, oldCodeRoot, true, WatcherChangeTypes.Deleted, null);
                    else
                        Signal();
                }
                if (oldDocRoot == null && oldCodeRoot == null)
                    Signal();
            }
            return;
        }

        var (docRoot, codeRoot) = MatchScopes(args.FullPath);
        if (args is RenamedEventArgs ren)
        {
            var (oldDocRoot, oldCodeRoot) = MatchScopes(ren.OldFullPath);
            void DispatchRenameForDomain(IncrementalIndexQueue? targetQueue, bool isCode, string? oldRoot, string? newRoot)
            {
                if (oldRoot == null && newRoot == null) return;
                if (targetQueue == null) { Signal(); return; }
                if (oldRoot != null && newRoot != null)
                    DispatchWatcherEvent(targetQueue, args.FullPath, newRoot, isCode, WatcherChangeTypes.Renamed, ren.OldFullPath);
                else if (oldRoot != null)
                    DispatchWatcherEvent(targetQueue, ren.OldFullPath, oldRoot, isCode, WatcherChangeTypes.Deleted, null);
                else
                    DispatchWatcherEvent(targetQueue, args.FullPath, newRoot!, isCode, WatcherChangeTypes.Created, null);
            }
            DispatchRenameForDomain(queue, false, oldDocRoot, docRoot);
            DispatchRenameForDomain(codeQueue, true, oldCodeRoot, codeRoot);
            return;
        }

        if (docRoot != null || codeRoot != null)
        {
            if (docRoot != null)
            {
                if (queue != null) DispatchWatcherEvent(queue, args.FullPath, docRoot, false, args.ChangeType, null);
                else Signal();
            }
            if (codeRoot != null)
            {
                if (codeQueue != null) DispatchWatcherEvent(codeQueue, args.FullPath, codeRoot, true, args.ChangeType, null);
                else Signal();
            }
        }
        else if (queue != null)
        {
            var root = Path.GetDirectoryName(args.FullPath) ?? args.FullPath;
            DispatchWatcherEvent(queue, args.FullPath, root, false, args.ChangeType, null);
        }
        else
        {
            Signal();
        }
    }
    private void Signal() => signals.Writer.TryWrite(true);

    private void ScheduleDelayedSignal(TimeSpan delay)
    {
        if (IsStoppingOrDisposed()) return;
        long target = Environment.TickCount64 + Math.Max(10L, (long)delay.TotalMilliseconds);
        lock (delayedTimerGate)
        {
            if (IsStoppingOrDisposed()) return;
            if (target >= delayedSignalDueTick) return;
            delayedSignalDueTick = target;
            delayedSignalTimer ??= new Timer(_ =>
            {
                lock (delayedTimerGate) { delayedSignalDueTick = long.MaxValue; }
                if (!IsStoppingOrDisposed()) Signal();
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            delayedSignalTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    public void RequestReconciliation() => Signal();

    public void PreemptForInteractiveQuery() => budgetController.PreemptForInteractiveQuery();

    public async Task HandleResumeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var root in settings.Folders.Concat(settings.CodeFolders).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                onError(new DirectoryNotFoundException($"Configured folder is unavailable: {root}"));
            }
        }

        await queueWorkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var code in new[] { false, true })
            {
                var targetQueue = code ? codeQueue : queue;
                if (targetQueue == null) continue;
                var roots = code ? settings.CodeFolders : settings.Folders;
                var existingRoots = roots.Where(Directory.Exists).ToArray();
                if (existingRoots.Length > 0)
                {
                    await targetQueue.ReconcileRootsAsync(existingRoots, code, force: true, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            queueWorkGate.Release();
        }

        budgetController.ComputeBudgets();
        Signal();
    }

    public async Task<IndexingQueueStatus> GetIndexingQueueStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budgets = budgetController.ComputeBudgets();
        if (queue != null || codeQueue != null)
        {
            var docStatus = queue != null ? await queue.GetIndexingQueueStatusAsync(budgets, cancellationToken).ConfigureAwait(false) : null;
            var codeStatus = codeQueue != null ? await codeQueue.GetIndexingQueueStatusAsync(budgets, cancellationToken).ConfigureAwait(false) : null;
            if (docStatus != null && codeStatus == null) return docStatus;
            if (codeStatus != null && docStatus == null) return codeStatus;
            if (docStatus != null && codeStatus != null)
            {
                DateTimeOffset? latestReconcile = docStatus.LastReconcileUtc is null ? codeStatus.LastReconcileUtc
                    : codeStatus.LastReconcileUtc is null ? docStatus.LastReconcileUtc
                    : docStatus.LastReconcileUtc >= codeStatus.LastReconcileUtc ? docStatus.LastReconcileUtc : codeStatus.LastReconcileUtc;
                string usnState = settings.Folders.Count > 0 ? docStatus.UsnState : codeStatus.UsnState;
                return new IndexingQueueStatus(
                    Pending: docStatus.Pending + codeStatus.Pending,
                    Stabilizing: docStatus.Stabilizing + codeStatus.Stabilizing,
                    Ready: docStatus.Ready + codeStatus.Ready,
                    Running: docStatus.Running + codeStatus.Running,
                    Failed: docStatus.Failed + codeStatus.Failed,
                    Deferred: docStatus.Deferred + codeStatus.Deferred,
                    Dropped: docStatus.Dropped + codeStatus.Dropped,
                    WatcherOverflows: docStatus.WatcherOverflows + codeStatus.WatcherOverflows,
                    LastReconcileUtc: latestReconcile,
                    UsnState: usnState,
                    Budgets: budgets);
            }
        }

        return new IndexingQueueStatus(
            Pending: 0,
            Stabilizing: 0,
            Ready: 0,
            Running: 0,
            Failed: 0,
            Deferred: 0,
            Dropped: 0,
            WatcherOverflows: 0,
            LastReconcileUtc: null,
            UsnState: "starting",
            Budgets: budgets);
    }

    public static bool IsScheduledTime(IndexHours hours, int minute)
    {
        if (hours.Start is < 0 or >= 1440 || hours.End is < 0 or >= 1440 || minute is < 0 or >= 1440)
            throw new ArgumentOutOfRangeException(nameof(hours));
        return hours.Start == hours.End || (hours.Start < hours.End
            ? minute >= hours.Start && minute < hours.End
            : minute >= hours.Start || minute < hours.End);
    }

    private bool AllowedNow()
    {
        var now = DateTime.Now;
        if (settings.IndexHoursOn && !IsScheduledTime(settings.IndexHours, now.Hour * 60 + now.Minute)) return false;
        if (!settings.ProcessorOnly) return true;
        try { return isOnAcPower(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            onError(error);
            return false;
        }
    }

    private async Task RunAsync()
    {
        try
        {
            bool backlogDrain = false;
            while (await signals.Reader.WaitToReadAsync(stop.Token))
            {
                while (signals.Reader.TryRead(out _)) { }
                if (!backlogDrain)
                {
                    await Task.Delay(debounce, stop.Token);
                    while (signals.Reader.TryRead(out _)) { }
                }
                backlogDrain = false;
                if (!AllowedNow() || !indexingAllowed()) continue;

                bool nextBacklogDrain = false;
                foreach (var code in new[] { false, true })
                {
                    var roots = code ? settings.CodeFolders : settings.Folders;
                    if (roots.Count == 0) continue;
                    var activeQueue = code ? codeQueue : queue;
                    using var policyStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    lock (policyGate) { activePolicyStop = policyStop; activePolicyCancellation = null; }
                    try
                    {
                        if (!AllowedNow() || !indexingAllowed()) break;
                        if (activeQueue != null)
                        {
                            bool shouldContinue = false;
                            await queueWorkGate.WaitAsync(policyStop.Token).ConfigureAwait(false);
                            try
                            {
                                // Reconcile only on first pass, watcher overflow, or periodic interval.
                                var force = code ? !codeQueueReconciled : !queueReconciled;
                                if (AllowedNow() && indexingAllowed())
                                {
                                    await activeQueue.ReconcileRootsAsync(roots, code, force, policyStop.Token).ConfigureAwait(false);
                                }
                                if (AllowedNow() && indexingAllowed() && !policyStop.IsCancellationRequested && activeQueue.LastReconcileComplete)
                                {
                                    if (code) codeQueueReconciled = true;
                                    else queueReconciled = true;
                                }

                                if (indexPaths != null)
                                {
                                    var budgets = budgetController.ComputeBudgets();
                                    var newFileBudget = budgets.FirstOrDefault(b => b.Class == "NewFileIndex");
                                    bool memoryConstrained = newFileBudget is not null && newFileBudget.State.EndsWith(":memory", StringComparison.Ordinal);
                                    int extractConcurrency = Math.Max(1, newFileBudget?.ExtractConcurrency ?? 1);
                                    int limit = memoryConstrained ? Math.Min(8, extractConcurrency * 8) : 512;
                                    int batchSize = memoryConstrained ? Math.Min(4, extractConcurrency * 4) : 128;

                                    var processed = await activeQueue.ProcessReadyTasksAsync(limit, policyStop.Token, batchSize: batchSize).ConfigureAwait(false);
                                    var remaining = await activeQueue.GetTaskCountsAsync(policyStop.Token).ConfigureAwait(false);
                                    if (processed > 0 && remaining.GetValueOrDefault("Ready") > 0)
                                    {
                                        nextBacklogDrain = true;
                                        Signal();
                                    }
                                    else if (remaining.GetValueOrDefault("Pending") + remaining.GetValueOrDefault("Stabilizing") + remaining.GetValueOrDefault("Ready") > 0)
                                    {
                                        // Tasks inside their quiet window or waiting on stabilization must be re-checked after a short delay, never triggering a full corpus walk.
                                        ScheduleDelayedSignal(TimeSpan.FromMilliseconds(Math.Clamp(debounce.TotalMilliseconds, 100, 450)));
                                    }
                                    else if (await activeQueue.GetNextRetryableDueUtcAsync(policyStop.Token).ConfigureAwait(false) is { } nextDueUtc)
                                    {
                                        var remainingWait = nextDueUtc - DateTimeOffset.UtcNow;
                                        var delay = remainingWait <= TimeSpan.FromMilliseconds(250)
                                            ? TimeSpan.FromMilliseconds(250)
                                            : (remainingWait > TimeSpan.FromMinutes(15) ? TimeSpan.FromMinutes(15) : remainingWait);
                                        ScheduleDelayedSignal(delay);
                                    }
                                    shouldContinue = true;
                                }
                            }
                            finally
                            {
                                queueWorkGate.Release();
                            }
                            if (shouldContinue) continue;
                        }

                        await index(new IndexRequest(roots.ToArray(), Code: code), policyStop.Token);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) when (policyStop.IsCancellationRequested) { nextBacklogDrain = false; break; }
                    catch (IndexingInterruptedException) { nextBacklogDrain = false; break; }
                    catch (IndexingPausedException) { nextBacklogDrain = false; break; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException
                        or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or TimeoutException
                        or System.Data.Common.DbException)
                    {
                        nextBacklogDrain = false;
                        onError(error);
                    }
                    finally
                    {
                        Task? cancellation;
                        lock (policyGate)
                        {
                            activePolicyStop = null;
                            cancellation = activePolicyCancellation;
                            activePolicyCancellation = null;
                        }
                        if (cancellation != null) await cancellation;
                    }
                }
                backlogDrain = nextBacklogDrain;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task TickAsync(TimeSpan reconcile)
    {
        using var clock = new PeriodicTimer(policyPoll);
        var nextReconcile = DateTimeOffset.UtcNow + reconcile;
        var wasAllowed = AllowedNow();
        var lastTickUtc = DateTimeOffset.UtcNow;
        try
        {
            while (await clock.WaitForNextTickAsync(stop.Token))
            {
                var nowUtc = DateTimeOffset.UtcNow;
                var gap = nowUtc - (lastTickUtc + policyPoll);
                lastTickUtc = nowUtc;
                if (gap > TimeSpan.FromSeconds(60))
                {
                    TrackInflight(() => RunResumeSafelyAsync(stop.Token));
                }

                var allowed = AllowedNow();
                if (!allowed)
                {
                    Task? cancellation;
                    lock (policyGate)
                    {
                        if (activePolicyStop != null) activePolicyCancellation ??= activePolicyStop.CancelAsync();
                        cancellation = activePolicyCancellation;
                    }
                    if (cancellation != null) await cancellation;
                }
                if ((!wasAllowed && allowed) || DateTimeOffset.UtcNow >= nextReconcile)
                {
                    Signal();
                    nextReconcile = DateTimeOffset.UtcNow + reconcile;
                }
                wasAllowed = allowed;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task RunResumeSafelyAsync(CancellationToken token)
    {
        try { await HandleResumeAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { onError(error); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (delayedTimerGate)
        {
            delayedSignalDueTick = long.MaxValue;
            delayedSignalTimer?.Dispose();
            delayedSignalTimer = null;
        }
        var failures = new List<Exception>();
        foreach (var watcher in watchers)
        {
            try { watcher.Dispose(); }
            catch (Exception error) { failures.Add(error); }
        }
        var cancellation = stop.CancelAsync();
        watcherEvents.Writer.TryComplete();
        signals.Writer.TryComplete();
        async Task SettleAllAsync()
        {
            await Task.WhenAll(worker, timer, watcherPump, cancellation).ConfigureAwait(false);
            while (!inflightOps.IsEmpty)
            {
                await Task.WhenAll(inflightOps.Values.ToArray()).ConfigureAwait(false);
            }
        }
        var settled = SettleAllAsync();
        try { await settled.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            if (settled.IsCompleted)
            {
                stop.Dispose();
                queueWorkGate.Dispose();
            }
            else _ = RetireAsync(settled);
        }
        if (failures.Count != 0) throw new AggregateException("Background shutdown failed.", failures);
    }

    private async Task RetireAsync(Task settled)
    {
        try { await settled; }
        catch (Exception error) { onError(error); }
        finally
        {
            stop.Dispose();
            queueWorkGate.Dispose();
        }
    }
}

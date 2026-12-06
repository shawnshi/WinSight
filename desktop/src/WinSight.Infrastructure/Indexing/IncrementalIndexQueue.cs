using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;

namespace WinSight.Infrastructure.Indexing;

public sealed class IncrementalIndexQueue : IAsyncDisposable
{
    private readonly IIndexRepository repository;
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<string>, bool, CancellationToken, Task>? indexPaths;
    private readonly Action<Exception>? onError;
    private readonly TimeSpan quietPeriod;
    private readonly TimeSpan maxWait;
    private readonly TimeSpan reconcileInterval;
    private readonly int maxQueueTasks;
    private readonly IUsnJournalReader usnReader;

    private long watcherOverflows;
    private long enqueueCounter;
    private long pruneCounter;
    private int overflowDropped;
    private DateTimeOffset? lastReconcileUtc;
    private const int MaxTransientEntries = 1024;
    private const int MaxFileIdCacheEntries = 100_000;

    private readonly ConcurrentDictionary<string, (string Path, DateTimeOffset Time, string? FileId)> pendingDeletes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> dirtyRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> recentMoves = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> pathToFileId = new(StringComparer.OrdinalIgnoreCase);

    public long WatcherOverflows => Interlocked.Read(ref watcherOverflows);
    public int DroppedCount => Volatile.Read(ref overflowDropped);
    public DateTimeOffset? LastReconcileUtc => lastReconcileUtc;
    public string UsnState { get; private set; } = "not-attempted";
    public bool LastReconcileComplete { get; private set; }
    // Optional budget signal: the coordinator sets this so queue-side work can honour battery state.
    public Func<bool>? IsBattery { get; set; }
    public Func<bool>? CanUpgradeMediaSampling { get; init; }
    public long MaxFileBytes { get; set; } = 32 * 1024 * 1024;
    public Func<IReadOnlyList<string>, IReadOnlyList<string>, bool, IReadOnlyDictionary<string, IndexTask>, CancellationToken, Task>? IndexPathsWithTasks { get; set; }

    private IReadOnlyList<string> excludedRoots = Array.Empty<string>();
    public IReadOnlyList<string> ExcludedRoots
    {
        get => excludedRoots;
        init => excludedRoots = value?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(FilePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>();
    }

    private IReadOnlySet<string> skipExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> SkipExtensions
    {
        get => skipExtensions;
        init => skipExtensions = SkipTypesPolicy.ToExtensionSet(value);
    }

    private IReadOnlyList<string> authorizedRoots = Array.Empty<string>();
    public IReadOnlyList<string> AuthorizedRoots
    {
        get => authorizedRoots;
        init => authorizedRoots = value?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(FilePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>();
    }

    public IncrementalIndexQueue(
        IIndexRepository repository,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, bool, CancellationToken, Task>? indexPaths = null,
        Action<Exception>? onError = null,
        TimeSpan? quietPeriod = null,
        TimeSpan? maxWait = null,
        TimeSpan? reconcileInterval = null,
        int maxQueueTasks = 250000,
        IUsnJournalReader? usnReader = null)
    {
        this.repository = repository ?? throw new ArgumentNullException(nameof(repository));
        this.indexPaths = indexPaths;
        this.onError = onError;
        this.quietPeriod = quietPeriod ?? TimeSpan.FromSeconds(1.5);
        this.maxWait = maxWait ?? TimeSpan.FromSeconds(10);
        this.reconcileInterval = reconcileInterval ?? TimeSpan.FromHours(6);
        this.maxQueueTasks = maxQueueTasks;
        this.usnReader = usnReader ?? new UsnJournalReader();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await repository.ResetHangingTasksAsync(cancellationToken).ConfigureAwait(false);
    }

    public static bool IsTemporaryFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        var name = Path.GetFileName(path);
        if (name.StartsWith("~$", StringComparison.Ordinal)) return true;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private string ResolveEffectiveRoot(string normPath, string normRoot)
    {
        var effectiveRoot = normRoot;
        foreach (var authRoot in authorizedRoots)
        {
            if (authRoot.Length > effectiveRoot.Length && FilePolicy.Under(normPath, authRoot))
                effectiveRoot = authRoot;
        }
        return effectiveRoot;
    }

    private bool IsExcludedSubtree(string normPath, string effectiveRoot, bool code)
    {
        foreach (var ex in excludedRoots)
        {
            if (FilePolicy.Under(normPath, ex) && !FilePolicy.Under(effectiveRoot, ex)) return true;
        }
        if (FilePolicy.SkipFolder(normPath, code)) return true;
        var dir = Path.GetDirectoryName(normPath);
        while (!string.IsNullOrEmpty(dir) && dir.Length > effectiveRoot.Length && FilePolicy.Inside(dir, effectiveRoot))
        {
            if (FilePolicy.SkipFolder(dir, code)) return true;
            dir = Path.GetDirectoryName(dir);
        }
        return false;
    }

    private bool ShouldQueuePath(string normPath, string normRoot, bool code)
    {
        if (IsTemporaryFile(normPath)) return false;
        if (FilePolicy.Kind(normPath, code) is null) return false;
        if (skipExtensions.Count > 0 && skipExtensions.Contains(FilePolicy.Extension(normPath))) return false;
        var effectiveRoot = ResolveEffectiveRoot(normPath, normRoot);
        if (IsExcludedSubtree(normPath, effectiveRoot, code)) return false;
        return true;
    }

    public Task EnqueueEventAsync(string path, string root, bool code, WatcherChangeTypes changeType, string? oldPath = null, CancellationToken cancellationToken = default) =>
        EnqueueEventsBatchAsync([(path, root, code, changeType, oldPath)], cancellationToken);

    public async Task EnqueueEventsBatchAsync(
        IReadOnlyList<(string Path, string Root, bool Code, WatcherChangeTypes ChangeType, string? OldPath)> events,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        PruneTransientMaps(now);
        var translated = new List<IndexTask>(events.Count);

        foreach (var ev in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsTemporaryFile(ev.Path) && (ev.OldPath == null || IsTemporaryFile(ev.OldPath))) continue;

            if (!FilePolicy.TryNormalizeEnumeratedPath(ev.Root, out var normRoot)
                || !FilePolicy.TryNormalizeEnumeratedPath(ev.Path, out var normPath))
            {
                continue;
            }

            if (ev.ChangeType == WatcherChangeTypes.Deleted)
            {
                if (!ShouldQueuePath(normPath, normRoot, ev.Code))
                {
                    if (Path.GetExtension(normPath).Length == 0 && !IsTemporaryFile(normPath)
                        && !IsExcludedSubtree(normPath, ResolveEffectiveRoot(normPath, normRoot), ev.Code))
                    {
                        dirtyRoots[ev.Root] = true;
                    }
                    continue;
                }
                var fileId = FileIdentityResolver.GetFileId(normPath)
                    ?? (pathToFileId.TryRemove(normPath, out var cachedId) ? cachedId : null);
                pendingDeletes[normPath] = (normPath, now, fileId);
                translated.Add(new IndexTask(normPath, ev.Root, ev.Code, "Delete", null, "Stabilizing", 0, now + TimeSpan.FromSeconds(2), now));
                continue;
            }

            if (ev.ChangeType == WatcherChangeTypes.Renamed && ev.OldPath != null)
            {
                if (!FilePolicy.TryNormalizeEnumeratedPath(ev.OldPath, out var normOld))
                    continue;
                bool oldValid = ShouldQueuePath(normOld, normRoot, ev.Code);
                bool newValid = ShouldQueuePath(normPath, normRoot, ev.Code);
                if (!oldValid && !newValid)
                {
                    if (Directory.Exists(normPath)
                        || (Path.GetExtension(normOld).Length == 0 && !IsTemporaryFile(normOld)
                            && !IsExcludedSubtree(normOld, ResolveEffectiveRoot(normOld, normRoot), ev.Code)))
                    {
                        dirtyRoots[ev.Root] = true;
                    }
                    continue;
                }

                var moveKey = normOld + "->" + normPath;
                if (recentMoves.TryGetValue(moveKey, out var moveTime) && (now - moveTime).TotalSeconds < 2)
                    continue;
                recentMoves[moveKey] = now;

                pathToFileId.TryRemove(normOld, out _);
                if (oldValid && newValid)
                {
                    if (string.Equals(normOld, normPath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(normPath))
                        {
                            RememberFileId(normPath);
                            translated.Add(new IndexTask(normOld, ev.Root, ev.Code, "Update", null, "Stabilizing", 0, now + quietPeriod, now));
                        }
                    }
                    else if (File.Exists(normPath))
                    {
                        RememberFileId(normPath);
                        translated.Add(new IndexTask(normPath, ev.Root, ev.Code, "Move", normOld, "Stabilizing", 0, now + quietPeriod, now));
                    }
                    else
                    {
                        translated.Add(new IndexTask(normOld, ev.Root, ev.Code, "Delete", null, "Stabilizing", 0, now + quietPeriod, now));
                        translated.Add(new IndexTask(normPath, ev.Root, ev.Code, "Add", null, "Stabilizing", 0, now + quietPeriod, now));
                    }
                }
                else if (oldValid)
                {
                    translated.Add(new IndexTask(normOld, ev.Root, ev.Code, "Delete", null, "Stabilizing", 0, now + quietPeriod, now));
                }
                else if (File.Exists(normPath))
                {
                    translated.Add(new IndexTask(normPath, ev.Root, ev.Code, "Add", null, "Stabilizing", 0, now + quietPeriod, now));
                }
                continue;
            }

            if (!ShouldQueuePath(normPath, normRoot, ev.Code)) continue;

            string kind = ev.ChangeType == WatcherChangeTypes.Created ? "Add" : "Update";
            string? pairedTombstone = null;
            string? currentFileId = null;
            if (ev.ChangeType == WatcherChangeTypes.Created)
            {
                currentFileId = RememberFileId(normPath);
                var targetId = currentFileId ?? FileIdentityResolver.GetFileId(normPath);
                if (targetId != null)
                {
                    foreach (var pair in pendingDeletes)
                    {
                        if ((now - pair.Value.Time).TotalSeconds > 2.0)
                        {
                            pendingDeletes.TryRemove(pair);
                            continue;
                        }
                        if (string.Equals(pair.Value.FileId, targetId, StringComparison.Ordinal))
                        {
                            pairedTombstone = pair.Key;
                            kind = "Move";
                            pendingDeletes.TryRemove(pair);
                            break;
                        }
                    }
                }
            }
            else if (!pathToFileId.ContainsKey(normPath))
            {
                RememberFileId(normPath);
            }

            translated.Add(new IndexTask(normPath, ev.Root, ev.Code, kind, pairedTombstone, "Stabilizing", 0, now + quietPeriod, now));
        }

        if (translated.Count == 0) return;

        // Coalesce multiple events targeting the same path within this batch first, then merge DB state in one query.
        var coalescedBatch = new Dictionary<string, IndexTask>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(translated.Count);
        foreach (var t in translated)
        {
            if (coalescedBatch.TryGetValue(t.Path, out var prev))
            {
                coalescedBatch[t.Path] = CoalesceTask(prev, t, now);
            }
            else
            {
                coalescedBatch[t.Path] = t;
                order.Add(t.Path);
            }
        }

        var existingMap = await repository.ReadTasksByPathsAsync(order, cancellationToken).ConfigureAwait(false);
        var finalTasks = new List<IndexTask>(order.Count);
        foreach (var path in order)
        {
            var incoming = coalescedBatch[path];
            finalTasks.Add(existingMap.TryGetValue(path, out var existing)
                ? CoalesceTask(existing, incoming, now)
                : incoming);
        }

        await repository.EnqueueIndexTasksAsync(finalTasks, cancellationToken).ConfigureAwait(false);

        long nextCounter = Interlocked.Add(ref enqueueCounter, finalTasks.Count);
        long prevCounter = nextCounter - finalTasks.Count;
        if (maxQueueTasks < 500 || (prevCounter >> 6) != (nextCounter >> 6))
        {
            var dropped = await repository.TrimTasksAsync(maxQueueTasks, cancellationToken).ConfigureAwait(false);
            if (dropped > 0)
            {
                Interlocked.Add(ref overflowDropped, dropped);
            }
        }
    }

    private IndexTask CoalesceTask(IndexTask existing, IndexTask task, DateTimeOffset now)
    {
        var seenUtc = existing.SeenUtc;
        var kind = task.Kind;
        var tombstone = task.Tombstone ?? existing.Tombstone;

        if (existing.Kind == "Add" && task.Kind == "Update") kind = "Add";
        else if (existing.Kind == "Move" && task.Kind == "Update") kind = "Move";
        else if (existing.Kind == "Add" && task.Kind == "Delete") kind = "Delete";

        var dueUtc = now + quietPeriod;
        var maxDue = seenUtc + maxWait;
        if (dueUtc > maxDue) dueUtc = maxDue;

        return new IndexTask(task.Path, task.Root, task.Code, kind, tombstone, "Stabilizing", 0, dueUtc, seenUtc, null);
    }

    private void PruneTransientMaps(DateTimeOffset now)
    {
        if (pathToFileId.Count > MaxFileIdCacheEntries)
            pathToFileId.Clear();

        if (pendingDeletes.Count <= MaxTransientEntries && recentMoves.Count <= MaxTransientEntries && (Interlocked.Increment(ref pruneCounter) & 63) != 0)
            return;

        if (!pendingDeletes.IsEmpty)
        {
            foreach (var pair in pendingDeletes)
            {
                if ((now - pair.Value.Time).TotalSeconds > 5.0)
                    pendingDeletes.TryRemove(pair);
            }
            if (pendingDeletes.Count > MaxTransientEntries)
            {
                int excess = pendingDeletes.Count - 512;
                foreach (var pair in pendingDeletes.ToArray().OrderBy(p => p.Value.Time).Take(excess))
                {
                    pendingDeletes.TryRemove(pair);
                }
            }
        }

        if (!recentMoves.IsEmpty)
        {
            foreach (var pair in recentMoves)
            {
                if ((now - pair.Value).TotalSeconds > 5.0)
                    recentMoves.TryRemove(pair);
            }
            if (recentMoves.Count > MaxTransientEntries)
            {
                int excess = recentMoves.Count - 512;
                foreach (var pair in recentMoves.ToArray().OrderBy(p => p.Value).Take(excess))
                {
                    recentMoves.TryRemove(pair);
                }
            }
        }
    }

    private async Task EnqueueWithCoalescingAsync(IndexTask task, CancellationToken cancellationToken)
    {
        var existing = await repository.GetTaskAsync(task.Path, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        IndexTask finalTask;

        if (existing == null)
        {
            finalTask = task;
        }
        else
        {
            var seenUtc = existing.SeenUtc;
            var kind = task.Kind;
            var tombstone = task.Tombstone ?? existing.Tombstone;

            if (existing.Kind == "Add" && task.Kind == "Update") kind = "Add";
            else if (existing.Kind == "Move" && task.Kind == "Update") kind = "Move";
            else if (existing.Kind == "Add" && task.Kind == "Delete") kind = "Delete";

            var dueUtc = now + quietPeriod;
            var maxDue = seenUtc + maxWait;
            if (dueUtc > maxDue) dueUtc = maxDue;

            finalTask = new IndexTask(task.Path, task.Root, task.Code, kind, tombstone, "Stabilizing", 0, dueUtc, seenUtc, null);
        }

        await repository.EnqueueIndexTaskAsync(finalTask, cancellationToken).ConfigureAwait(false);

        if (maxQueueTasks < 500 || (Interlocked.Increment(ref enqueueCounter) & 63) == 0)
        {
            var dropped = await repository.TrimTasksAsync(maxQueueTasks, cancellationToken).ConfigureAwait(false);
            if (dropped > 0)
            {
                Interlocked.Add(ref overflowDropped, dropped);
            }
        }
    }

    public void OnWatcherError(string root, Exception error)
    {
        Interlocked.Increment(ref watcherOverflows);
        dirtyRoots[root] = true;
        onError?.Invoke(error);
    }

    public async Task<bool> CheckStabilizationAsync(IndexTask task, CancellationToken cancellationToken = default) =>
        (await CheckStabilizationBatchAsync([task], cancellationToken).ConfigureAwait(false)).Count == 1;

    private async Task<List<IndexTask>> CheckStabilizationBatchAsync(IReadOnlyList<IndexTask> candidates, CancellationToken cancellationToken)
    {
        var ready = new List<IndexTask>();
        var firstSamples = new List<(IndexTask Task, long Len1, DateTime Time1)>();
        var upgradedTasks = new List<IndexTask>();
        var pendingStateUpdates = new List<(IndexTask Expected, string State, int Attempts, DateTimeOffset DueUtc, string? Reason)>();
        var now = DateTimeOffset.UtcNow;

        foreach (var task in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (now - task.SeenUtc >= maxWait)
            {
                var agedTask = task;
                if (agedTask.Kind == "Delete" && File.Exists(agedTask.Path))
                {
                    try
                    {
                        if (!FilePolicy.Unsafe(File.GetAttributes(agedTask.Path)))
                        {
                            agedTask = agedTask with { Kind = "Update", Tombstone = null };
                            upgradedTasks.Add(agedTask);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (agedTask.Kind != "Delete" && File.Exists(agedTask.Path))
                {
                    try
                    {
                        using var probe = new FileStream(agedTask.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        pendingStateUpdates.Add(BuildLockOrErrorUpdate(agedTask, ex));
                        continue;
                    }
                }
                var readyDue = DateTimeOffset.UtcNow;
                pendingStateUpdates.Add((agedTask, "Ready", agedTask.Attempts, readyDue, "still-changing"));
                ready.Add(agedTask with { State = "Ready", DueUtc = readyDue, Reason = "still-changing" });
                continue;
            }

            if (now < task.DueUtc) continue;

            if (!File.Exists(task.Path))
            {
                var readyDue = DateTimeOffset.UtcNow;
                pendingStateUpdates.Add((task, "Ready", task.Attempts, readyDue, null));
                ready.Add(task with { State = "Ready", DueUtc = readyDue, Reason = null });
                continue;
            }

            var effectiveTask = task;
            try
            {
                if (effectiveTask.Kind == "Delete")
                {
                    if (FilePolicy.Unsafe(File.GetAttributes(effectiveTask.Path)))
                    {
                        var readyDue = DateTimeOffset.UtcNow;
                        pendingStateUpdates.Add((effectiveTask, "Ready", effectiveTask.Attempts, readyDue, null));
                        ready.Add(effectiveTask with { State = "Ready", DueUtc = readyDue, Reason = null });
                        continue;
                    }
                    effectiveTask = effectiveTask with { Kind = "Update", Tombstone = null };
                    upgradedTasks.Add(effectiveTask);
                }
                var fi1 = new FileInfo(effectiveTask.Path);
                firstSamples.Add((effectiveTask, fi1.Length, fi1.LastWriteTimeUtc));
            }
            catch (FileNotFoundException) when (task.Kind == "Delete")
            {
                var readyDue = DateTimeOffset.UtcNow;
                pendingStateUpdates.Add((task, "Ready", task.Attempts, readyDue, null));
                ready.Add(task with { State = "Ready", DueUtc = readyDue, Reason = null });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pendingStateUpdates.Add(BuildLockOrErrorUpdate(effectiveTask, ex));
            }
        }

        if (upgradedTasks.Count > 0)
            await repository.EnqueueIndexTasksAsync(upgradedTasks, cancellationToken).ConfigureAwait(false);
        if (pendingStateUpdates.Count > 0)
        {
            await repository.UpdateTaskStatesIfUnchangedAsync(pendingStateUpdates, cancellationToken).ConfigureAwait(false);
            pendingStateUpdates.Clear();
        }

        if (firstSamples.Count == 0) return ready;

        await Task.Delay(300, cancellationToken).ConfigureAwait(false);

        foreach (var (task, len1, time1) in firstSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long len2;
            DateTime time2;
            try
            {
                var fi2 = new FileInfo(task.Path);
                len2 = fi2.Length;
                time2 = fi2.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pendingStateUpdates.Add(BuildLockOrErrorUpdate(task, ex));
                continue;
            }

            if (len1 != len2 || time1 != time2)
            {
                var newDue = DateTimeOffset.UtcNow + quietPeriod;
                if (newDue > task.SeenUtc + maxWait) newDue = task.SeenUtc + maxWait;
                pendingStateUpdates.Add((task, "Stabilizing", task.Attempts, newDue, "sampling-mismatch"));
                continue;
            }

            try
            {
                using (var stream = new FileStream(task.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                }
                var readyDue = DateTimeOffset.UtcNow;
                pendingStateUpdates.Add((task, "Ready", 0, readyDue, null));
                ready.Add(task with { State = "Ready", Attempts = 0, DueUtc = readyDue, Reason = null });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pendingStateUpdates.Add(BuildLockOrErrorUpdate(task, ex));
            }
        }

        if (pendingStateUpdates.Count > 0)
            await repository.UpdateTaskStatesIfUnchangedAsync(pendingStateUpdates, cancellationToken).ConfigureAwait(false);

        return ready;
    }

    private static (IndexTask Expected, string State, int Attempts, DateTimeOffset DueUtc, string? Reason) BuildLockOrErrorUpdate(IndexTask task, Exception ex)
    {
        if (ex is IOException ioEx && IsSharingOrLockViolation(ioEx))
        {
            var attempts = task.Attempts + 1;
            if (attempts > 5)
                return (task, "Deferred", attempts, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), "locked");
            double backoffSec = 0.5 * Math.Pow(2, attempts - 1);
            return (task, "Stabilizing", attempts, DateTimeOffset.UtcNow.AddSeconds(backoffSec), "locked");
        }

        var failedAttempts = task.Attempts + 1;
        return failedAttempts >= 3
            ? (task, "Deferred", failedAttempts, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), ex.Message)
            : (task, "Failed", failedAttempts, DateTimeOffset.UtcNow.AddSeconds(5), ex.Message);
    }

    private async Task<bool> HandleLockOrErrorAsync(IndexTask task, Exception ex, CancellationToken cancellationToken)
    {
        var (expected, state, attempts, due, reason) = BuildLockOrErrorUpdate(task, ex);
        await repository.UpdateTaskStateIfUnchangedAsync(expected, state, attempts, due, reason, cancellationToken).ConfigureAwait(false);
        return false;
    }

    public static bool IsSharingOrLockViolation(IOException ex)
    {
        int hr = ex.HResult & 0xFFFF;
        return hr is 32 or 33;
    }

    // Reconciliation enumerates the whole root, so it is gated: an explicit caller (startup, overflow,
    // resume) forces it, while ordinary file events must not pay for a full diff on every save.
    public Task<bool> ReconcileRootAsync(string root, bool code, bool force = false, CancellationToken cancellationToken = default, bool requireStabilization = true, bool upgradePageImages = false) =>
        ReconcileRootsAsync([root], code, force, cancellationToken, requireStabilization, upgradePageImages);

    public async Task<bool> ReconcileRootsAsync(IReadOnlyList<string> roots, bool code, bool force = false, CancellationToken cancellationToken = default, bool requireStabilization = true, bool upgradePageImages = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validRoots = roots
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (validRoots.Length == 0)
        {
            LastReconcileComplete = true;
            return false;
        }

        var due = lastReconcileUtc is null || DateTimeOffset.UtcNow - lastReconcileUtc.Value >= reconcileInterval;
        var activeRoots = (force || due)
            ? validRoots
            : validRoots.Where(r => dirtyRoots.ContainsKey(r)).ToArray();
        if (activeRoots.Length == 0)
        {
            LastReconcileComplete = true;
            return false;
        }

        LastReconcileComplete = false;
        var allNormRoots = validRoots.Select(FilePolicy.Normalize)
            .Concat(authorizedRoots)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var scopeRoots = authorizedRoots.Count > 0 ? authorizedRoots : allNormRoots;
        var scopeFingerprint = ComputeScopeFingerprint(scopeRoots, code);

        var ntfsByVolume = new Dictionary<string, List<(string RawRoot, string NormRoot)>>(StringComparer.OrdinalIgnoreCase);
        var fallbackRoots = new List<(string RawRoot, string NormRoot)>();
        var fallbackSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddFallback(string rawRoot, string normRoot)
        {
            if (fallbackSeen.Add(normRoot)) fallbackRoots.Add((rawRoot, normRoot));
        }

        if (!upgradePageImages && repository is IUsnCheckpointRepository)
        {
            var validNtfsByVolume = new Dictionary<string, List<(string RawRoot, string NormRoot)>>(StringComparer.OrdinalIgnoreCase);
            var rootVolumeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in validRoots)
            {
                var normRoot = FilePolicy.Normalize(root);
                if (usnReader.IsNtfsVolume(normRoot, out var volumeSerial) && !string.IsNullOrEmpty(volumeSerial))
                {
                    rootVolumeMap[normRoot] = volumeSerial;
                    if (!validNtfsByVolume.TryGetValue(volumeSerial, out var list))
                    {
                        list = [];
                        validNtfsByVolume[volumeSerial] = list;
                    }
                    list.Add((root, normRoot));
                }
            }

            foreach (var root in activeRoots)
            {
                var normRoot = FilePolicy.Normalize(root);
                if (rootVolumeMap.TryGetValue(normRoot, out var volumeSerial))
                {
                    if (!ntfsByVolume.ContainsKey(volumeSerial))
                        ntfsByVolume[volumeSerial] = [.. validNtfsByVolume[volumeSerial]];
                }
                else
                {
                    UsnState = "usn_unavailable(not-ntfs)";
                    AddFallback(root, normRoot);
                }
            }
        }
        else
        {
            if (!upgradePageImages && repository is not IUsnCheckpointRepository)
                UsnState = "usn_unavailable(no-checkpoint-store)";
            foreach (var root in activeRoots)
                AddFallback(root, FilePolicy.Normalize(root));
        }

        bool anyReconciled = false;
        bool reconcileComplete = true;
        foreach (var (volumeSerial, volumeRoots) in ntfsByVolume)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var coveredNorms = volumeRoots.Select(r => r.NormRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool anyAbsentOnDrive = HasAbsentScopeRootOnVolume(scopeRoots, volumeRoots[0].NormRoot);
            bool coverAllVolumeScope = !anyAbsentOnDrive && scopeRoots
                .Where(Directory.Exists)
                .Where(r => usnReader.IsNtfsVolume(FilePolicy.Normalize(r), out var s) && string.Equals(s, volumeSerial, StringComparison.OrdinalIgnoreCase))
                .All(r => coveredNorms.Contains(FilePolicy.Normalize(r)));

            if (await TryUsnCatchUpVolumeAsync(volumeSerial, volumeRoots, code, scopeFingerprint, coverAllVolumeScope, cancellationToken).ConfigureAwait(false))
            {
                anyReconciled = true;
            }
            else
            {
                foreach (var (rawRoot, normRoot) in volumeRoots) AddFallback(rawRoot, normRoot);
            }
        }

        if (force && !code && ntfsByVolume.Count > 0)
        {
            var usnCoveredRoots = activeRoots
                .Select(FilePolicy.Normalize)
                .Where(r => !fallbackSeen.Contains(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (usnCoveredRoots.Length > 0)
            {
                var existingForSnapshot = await repository.ReadFileReconcileHeadersAsync(cancellationToken).ConfigureAwait(false);
                var nowUtc = DateTimeOffset.UtcNow;
                var snapshotTasks = new List<IndexTask>();
                foreach (var indexed in existingForSnapshot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (snapshotTasks.Count >= 500) break;
                    if (!FilePolicy.NeedsSourceSnapshot(indexed.Path)
                        || indexed.State is not ("done" or "partial" or "skipped")
                        || indexed.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) == true
                        || indexed.Detail?.Contains("private key", StringComparison.OrdinalIgnoreCase) == true
                        || indexed.Size is <= 0 or > 256L * 1024 * 1024
                        || indexed.HasSourceSha256)
                    {
                        continue;
                    }
                    string? matchedRoot = null;
                    foreach (var normRoot in usnCoveredRoots)
                    {
                        if (FilePolicy.Under(indexed.Path, normRoot) && (matchedRoot is null || normRoot.Length > matchedRoot.Length))
                            matchedRoot = normRoot;
                    }
                    if (matchedRoot is null || !File.Exists(indexed.Path)) continue;
                    snapshotTasks.Add(new IndexTask(FilePolicy.Normalize(indexed.Path), matchedRoot, false, "Update", null,
                        requireStabilization ? "Pending" : "Ready", 0, nowUtc, nowUtc, "snapshot_backfill"));
                }
                if (snapshotTasks.Count > 0)
                {
                    await repository.EnqueueIndexTasksAsync(snapshotTasks, cancellationToken).ConfigureAwait(false);
                    var dropped = await repository.TrimTasksAsync(maxQueueTasks, cancellationToken).ConfigureAwait(false);
                    if (dropped > 0) Interlocked.Add(ref overflowDropped, dropped);
                }
            }
        }

        if (fallbackRoots.Count > 0)
        {
            var volumeSnapshots = new Dictionary<string, (bool CoverAll, UsnJournalInfo? Info, string? ErrorReason, List<(string RawRoot, string NormRoot)> Roots)>(StringComparer.OrdinalIgnoreCase);
            var fallbackByVolume = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (repository is IUsnCheckpointRepository)
            {
                foreach (var item in fallbackRoots)
                {
                    if (usnReader.IsNtfsVolume(item.NormRoot, out var volumeSerial) && !string.IsNullOrEmpty(volumeSerial))
                    {
                        fallbackByVolume[item.NormRoot] = volumeSerial;
                        if (!volumeSnapshots.TryGetValue(volumeSerial, out var entry))
                        {
                            entry = (false, null, null, []);
                            volumeSnapshots[volumeSerial] = entry;
                        }
                        entry.Roots.Add(item);
                    }
                }

                foreach (var volumeSerial in volumeSnapshots.Keys.ToArray())
                {
                    var entry = volumeSnapshots[volumeSerial];
                    var coveredNorms = entry.Roots.Select(r => r.NormRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    bool anyAbsentOnDrive = HasAbsentScopeRootOnVolume(scopeRoots, entry.Roots[0].NormRoot);
                    bool coverAll = !anyAbsentOnDrive && scopeRoots
                        .Where(Directory.Exists)
                        .Where(r => usnReader.IsNtfsVolume(FilePolicy.Normalize(r), out var s) && string.Equals(s, volumeSerial, StringComparison.OrdinalIgnoreCase))
                        .All(r => coveredNorms.Contains(FilePolicy.Normalize(r)));

                    UsnJournalInfo? info = null;
                    string? queryErr = null;
                    if (coverAll)
                    {
                        usnReader.ClearCache();
                        var (ok, qInfo, err) = usnReader.QueryJournal(entry.Roots[0].NormRoot);
                        if (ok) info = qInfo;
                        else queryErr = err;
                    }
                    volumeSnapshots[volumeSerial] = (coverAll, info, queryErr, entry.Roots);
                }
            }

            var incompleteVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingFiles = await repository.ReadFileReconcileHeadersAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (rawRoot, normRoot) in fallbackRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool complete = await ReconcileSingleFallbackRootAsync(rawRoot, normRoot, code, requireStabilization, upgradePageImages, allNormRoots, existingFiles, cancellationToken).ConfigureAwait(false);
                if (!complete)
                {
                    reconcileComplete = false;
                    if (fallbackByVolume.TryGetValue(normRoot, out var vol))
                        incompleteVolumes.Add(vol);
                }
                anyReconciled = true;
            }

            if (repository is IUsnCheckpointRepository checkpointRepo)
            {
                bool savedAnyCheckpoint = false;
                foreach (var (volumeSerial, snap) in volumeSnapshots)
                {
                    if (!snap.CoverAll || incompleteVolumes.Contains(volumeSerial)) continue;
                    if (snap.Info is null)
                    {
                        if (UsnState is "usn_unavailable(missing-checkpoint)" or "not-attempted")
                            UsnState = $"usn_unavailable({snap.ErrorReason ?? "query-failed"})";
                    }
                    else
                    {
                        try
                        {
                            await checkpointRepo.SaveUsnCheckpointAsync(
                                volumeSerial,
                                snap.Info.JournalId.ToString("X16"),
                                snap.Info.NextUsn.ToString(),
                                DateTimeOffset.UtcNow,
                                cancellationToken).ConfigureAwait(false);
                            savedAnyCheckpoint = true;
                            if (UsnState is "not-attempted" or "starting" or "manual-mode")
                                UsnState = "active";
                        }
                        catch (Exception ex)
                        {
                            onError?.Invoke(ex);
                        }
                    }
                }
                if (savedAnyCheckpoint && reconcileComplete)
                {
                    try { await repository.SetMetaAsync("usn_scope_fingerprint", scopeFingerprint, cancellationToken).ConfigureAwait(false); }
                    catch (Exception ex) { onError?.Invoke(ex); }
                }
            }
        }

        LastReconcileComplete = reconcileComplete;
        return anyReconciled;
    }

    private async Task<bool> ReconcileSingleFallbackRootAsync(
        string rawRoot,
        string normRoot,
        bool code,
        bool requireStabilization,
        bool upgradePageImages,
        IReadOnlyList<string> allNormRoots,
        IReadOnlyList<ReconcileFileHeader> existingFiles,
        CancellationToken cancellationToken)
    {
        bool IsDelegatedToNestedRoot(string filePath)
        {
            foreach (var r in allNormRoots)
            {
                if (r.Length > normRoot.Length && FilePolicy.Under(filePath, r))
                {
                    foreach (var ex in excludedRoots)
                    {
                        if (FilePolicy.Under(r, ex) && !FilePolicy.Under(normRoot, ex))
                            return true;
                    }
                    var dir = r;
                    while (!string.IsNullOrEmpty(dir) && dir.Length > normRoot.Length && FilePolicy.Inside(dir, normRoot))
                    {
                        var name = Path.GetFileName(dir);
                        if ((name.Length > 0 && name[0] == '.') || FilePolicy.SkipFolder(dir, code))
                            return true;
                        dir = Path.GetDirectoryName(dir);
                    }
                }
            }
            return false;
        }

        var indexMap = existingFiles
            .Where(f => FilePolicy.Under(f.Path, normRoot) && !IsDelegatedToNestedRoot(f.Path))
            .ToDictionary(f => FilePolicy.Normalize(f.Path), StringComparer.OrdinalIgnoreCase);

        var pending = new List<IndexTask>();
        int totalEnqueued = 0;
        // A manual pass enumerates settled files; marking them Ready avoids a 300 ms probe per file.
        var enqueueState = requireStabilization ? "Pending" : "Ready";
        async Task FlushAsync(bool flushAll)
        {
            if (pending.Count == 0 || (!flushAll && pending.Count < 500)) return;
            await repository.EnqueueIndexTasksAsync(pending.ToArray(), cancellationToken).ConfigureAwait(false);
            totalEnqueued += pending.Count;
            pending.Clear();
        }

        var gitCache = code ? new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var file in EnumerateFilesFast(normRoot, code))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var norm = FilePolicy.Normalize(file.FullName);
            if (gitCache is not null)
            {
                var kept = await ResolveGitKeptAsync(Path.GetDirectoryName(norm), normRoot, gitCache, cancellationToken).ConfigureAwait(false);
                if (kept is not null && !kept.Contains(norm))
                    continue;
            }

            double mtime = file.Mtime;
            if (indexMap.TryGetValue(norm, out var indexed))
            {
                indexMap.Remove(norm);
                bool needsPageImageUpgrade = upgradePageImages && indexed.State == "partial" &&
                    indexed.Detail?.StartsWith("Text-only PDF:", StringComparison.Ordinal) == true;
                bool isMediaOrImage = indexed.Kind is "image" or "screenshot" or "audio" or "video";
                bool needsEmbeddingUpgrade = indexed.State == "partial" &&
                    (indexed.Detail?.Contains("Vision feature count differs", StringComparison.OrdinalIgnoreCase) == true
                     || indexed.Detail?.Contains("Native image inspection is not configured", StringComparison.OrdinalIgnoreCase) == true
                     || indexed.Detail?.Contains("visual embedding failed", StringComparison.OrdinalIgnoreCase) == true
                     || (isMediaOrImage && (indexed.Detail?.Contains("Semantic extraction unavailable", StringComparison.OrdinalIgnoreCase) == true
                         || indexed.Detail?.Contains("no embedding service", StringComparison.OrdinalIgnoreCase) == true)));
                bool needsHostRetry = indexed.State == "skipped" &&
                    indexed.Detail?.Contains("because the isolated reader host is unavailable", StringComparison.OrdinalIgnoreCase) == true;
                bool allowMediaUpgrade = CanUpgradeMediaSampling?.Invoke() ?? true;
                bool needsMediaSamplingUpgrade = allowMediaUpgrade && requireStabilization && !code && indexed.Kind is "audio" or "video"
                    && indexed.State is "skipped" or "partial"
                    && !indexed.HasNativeMediaRev
                    && (indexed.Detail?.Contains("Media sampling is disabled", StringComparison.OrdinalIgnoreCase) == true
                        || indexed.Detail?.Contains("native audio windows/video frame extraction", StringComparison.OrdinalIgnoreCase) == true
                        || indexed.Detail?.Contains("inference host not found", StringComparison.OrdinalIgnoreCase) == true);
                bool needsOfficeRevisionUpgrade = !code &&
                    FilePolicy.Extension(norm) is "docx" or "pptx" or "xlsx" &&
                    indexed.HasLegacyOfficeRev;
                bool needsSnapshotUpgrade = !code
                    && FilePolicy.NeedsSourceSnapshot(norm)
                    && indexed.State is "done" or "partial" or "skipped"
                    && indexed.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) != true
                    && indexed.Detail?.Contains("private key", StringComparison.OrdinalIgnoreCase) != true
                    && file.Length is > 0 and <= 256L * 1024 * 1024
                    && !indexed.HasSourceSha256;
                bool skipDeterministicFailure = indexed.State == "failed" && IsDeterministicFileFailure(indexed.Detail);
                if (!needsPageImageUpgrade && !needsEmbeddingUpgrade && !needsHostRetry && !needsMediaSamplingUpgrade && !needsOfficeRevisionUpgrade && !needsSnapshotUpgrade
                    && (indexed.State != "failed" || skipDeterministicFailure)
                    && indexed.State != "pending" && indexed.Size == file.Length && Math.Abs(indexed.ModifiedTime - mtime) < 0.002)
                {
                    continue;
                }
                pending.Add(new IndexTask(FilePolicy.Normalize(indexed.Path), normRoot, code, "Update", null, enqueueState, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "reconcile_backfill"));
                await FlushAsync(false).ConfigureAwait(false);
            }
            else
            {
                pending.Add(new IndexTask(norm, normRoot, code, "Add", null, enqueueState, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "reconcile_backfill"));
                await FlushAsync(false).ConfigureAwait(false);
            }
        }

        foreach (var missing in indexMap.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pending.Add(new IndexTask(missing.Path, normRoot, code, "Delete", null, enqueueState, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "reconcile_backfill"));
            await FlushAsync(false).ConfigureAwait(false);
        }

        await FlushAsync(true).ConfigureAwait(false);
        int dropped = 0;
        if (totalEnqueued > 0)
        {
            dropped = await repository.TrimTasksAsync(maxQueueTasks, cancellationToken).ConfigureAwait(false);
            if (dropped > 0) Interlocked.Add(ref overflowDropped, dropped);
        }
        if (dropped == 0)
        {
            dirtyRoots.TryRemove(rawRoot, out _);
        }
        lastReconcileUtc = DateTimeOffset.UtcNow;
        return dropped == 0;
    }

    private static bool IsDeterministicFileFailure(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return false;
        return detail.Contains("Cannot open safe path (5)", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("UnauthorizedAccessException", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Central Directory corrupt", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("XmlException", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> TryUsnCatchUpVolumeAsync(
        string volumeSerial,
        IReadOnlyList<(string RawRoot, string NormRoot)> volumeRoots,
        bool code,
        string scopeFingerprint,
        bool allowCheckpointSave,
        CancellationToken cancellationToken)
    {
        if (repository is not IUsnCheckpointRepository checkpointRepo)
        {
            UsnState = "usn_unavailable(no-checkpoint-store)";
            return false;
        }

        string probeRoot = volumeRoots[0].NormRoot;

        try
        {
            var storedFingerprint = await repository.GetMetaAsync("usn_scope_fingerprint", cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(storedFingerprint) && !string.Equals(storedFingerprint, scopeFingerprint, StringComparison.Ordinal))
            {
                try { await checkpointRepo.ClearUsnCheckpointsAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) { onError?.Invoke(ex); }
                UsnState = "usn_unavailable(scope-changed)";
                return false;
            }

            (string JournalId, string NextUsn, DateTimeOffset ReconcileUtc)? checkpoint;
            try
            {
                checkpoint = await checkpointRepo.GetUsnCheckpointAsync(volumeSerial, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                UsnState = $"usn_unavailable(checkpoint-read-failed: {ex.Message})";
                return false;
            }

            if (checkpoint == null)
            {
                UsnState = "usn_unavailable(missing-checkpoint)";
                return false;
            }

            var (queryOk, queryInfo, queryErr) = usnReader.QueryJournal(probeRoot);
            if (!queryOk || queryInfo == null)
            {
                UsnState = $"usn_unavailable({queryErr ?? "query-failed"})";
                return false;
            }

            string currentJournalIdHex = queryInfo.JournalId.ToString("X16");
            if (!string.Equals(checkpoint.Value.JournalId, currentJournalIdHex, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(checkpoint.Value.JournalId, queryInfo.JournalId.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                UsnState = "usn_unavailable(journal-id-mismatch)";
                return false;
            }

            if (!long.TryParse(checkpoint.Value.NextUsn, out var startUsn))
            {
                UsnState = "usn_unavailable(corrupted-checkpoint-usn)";
                return false;
            }

            if (startUsn < queryInfo.LowestValidUsn)
            {
                UsnState = "usn_unavailable(journal-truncated)";
                return false;
            }

            const int PageSize = 5000;
            const int MaxCatchUpPages = 40;
            var allRecords = new List<UsnChangeRecord>();
            long cursorUsn = startUsn;
            long nextUsn = startUsn;
            bool caughtUp = false;
            for (int page = 0; page < MaxCatchUpPages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (readOk, pageRecords, pageNextUsn, readErr) = usnReader.ReadIncrements(probeRoot, queryInfo.JournalId, cursorUsn, PageSize);
                if (!readOk)
                {
                    UsnState = $"usn_unavailable({readErr ?? "read-failed"})";
                    return false;
                }
                allRecords.AddRange(pageRecords);
                nextUsn = pageNextUsn;
                if (pageNextUsn >= queryInfo.NextUsn)
                {
                    caughtUp = true;
                    break;
                }
                if (pageNextUsn <= cursorUsn)
                {
                    UsnState = "usn_unavailable(cursor-stalled)";
                    return false;
                }
                if (pageRecords.Count < PageSize)
                {
                    caughtUp = true;
                    break;
                }
                cursorUsn = pageNextUsn;
            }

            if (!caughtUp && nextUsn < queryInfo.NextUsn)
            {
                UsnState = "usn_unavailable(backlog-exceeded)";
                return false;
            }

            const uint DirAttr = 0x10;
            const uint DirTopologyReasons = UsnJournalReader.USN_REASON_FILE_DELETE
                | UsnJournalReader.USN_REASON_RENAME_OLD_NAME
                | UsnJournalReader.USN_REASON_RENAME_NEW_NAME;

            foreach (var record in allRecords)
            {
                if ((record.FileAttributes & DirAttr) != 0 && (record.Reason & DirTopologyReasons) != 0)
                {
                    UsnState = "usn_unavailable(dir-rename-or-delete)";
                    return false;
                }
            }

            int matchedCount = 0;
            var now = DateTimeOffset.UtcNow;
            var orderedRoots = volumeRoots.OrderByDescending(r => r.NormRoot.Length).ToArray();
            using var volumeHandle = usnReader.OpenVolumeForBatch(probeRoot);
            var byPath = new Dictionary<string, IndexTask>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in allRecords)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool emptyName = string.IsNullOrEmpty(record.FileName);
                if (emptyName && (record.Reason & (UsnJournalReader.USN_REASON_FILE_DELETE | UsnJournalReader.USN_REASON_RENAME_OLD_NAME)) != 0)
                {
                    UsnState = "usn_unavailable(unprivileged-empty-filename)";
                    return false;
                }
                var resolvedPath = usnReader.ResolvePath(probeRoot, record.FileReferenceNumber, record.ParentFileReferenceNumber, record.FileName, volumeHandle);
                if (resolvedPath == null)
                {
                    if (emptyName)
                    {
                        UsnState = "usn_unavailable(unprivileged-unresolved-frn)";
                        return false;
                    }
                    continue;
                }

                var normPath = FilePolicy.Normalize(resolvedPath);
                string? matchedRoot = null;
                foreach (var candidate in orderedRoots)
                {
                    if (FilePolicy.Under(normPath, candidate.NormRoot))
                    {
                        matchedRoot = candidate.NormRoot;
                        break;
                    }
                }
                if (matchedRoot == null) continue;
                if (!ShouldQueuePath(normPath, matchedRoot, code)) continue;

                string kind;
                if ((record.Reason & UsnJournalReader.USN_REASON_FILE_DELETE) != 0)
                {
                    kind = "Delete";
                }
                else if ((record.Reason & UsnJournalReader.USN_REASON_RENAME_OLD_NAME) != 0
                    && (record.Reason & (UsnJournalReader.USN_REASON_RENAME_NEW_NAME | UsnJournalReader.USN_REASON_FILE_CREATE)) == 0)
                {
                    kind = "Delete";
                }
                else if ((record.Reason & UsnJournalReader.USN_REASON_RENAME_NEW_NAME) != 0)
                {
                    kind = "Add";
                }
                else
                {
                    kind = "Update";
                }

                if (byPath.TryGetValue(normPath, out var existingTask))
                {
                    if (existingTask.Kind == "Add" && kind == "Update") kind = "Add";
                }
                byPath[normPath] = new IndexTask(normPath, matchedRoot, code, kind, null, "Pending", 0, now, now, "usn_catch_up");
                matchedCount++;
            }

            var batch = byPath.Values.ToList();
            int dropped = 0;
            if (batch.Count > 0)
            {
                await repository.EnqueueIndexTasksAsync(batch, cancellationToken).ConfigureAwait(false);
                dropped = await repository.TrimTasksAsync(maxQueueTasks, cancellationToken).ConfigureAwait(false);
                if (dropped > 0) Interlocked.Add(ref overflowDropped, dropped);
            }
            if (dropped > 0)
            {
                UsnState = "usn_partial(queue-overflow)";
                return false;
            }

            if (allowCheckpointSave)
            {
                try
                {
                    await checkpointRepo.SaveUsnCheckpointAsync(volumeSerial, currentJournalIdHex, nextUsn.ToString(), now, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    onError?.Invoke(ex);
                }
            }

            foreach (var (rawRoot, _) in volumeRoots)
            {
                dirtyRoots.TryRemove(rawRoot, out _);
            }
            lastReconcileUtc = now;
            UsnState = $"usn_caught_up({matchedCount} records)";
            return true;
        }
        finally
        {
            usnReader.ClearCache();
        }
    }

    private IEnumerable<(string FullName, long Length, double Mtime)> EnumerateFilesFast(string rootPath, bool code)
    {
        var normRoot = FilePolicy.Normalize(rootPath);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Device | FileAttributes.Offline | FileAttributes.ReparsePoint | (FileAttributes)0x00440000
        };
        var enumerable = new System.IO.Enumeration.FileSystemEnumerable<(string FullName, long Length, double Mtime, bool Valid)>(
            rootPath,
            (ref System.IO.Enumeration.FileSystemEntry entry) =>
            {
                if (entry.IsDirectory || (entry.FileName.Length > 0 && entry.FileName[0] == '.'))
                    return (string.Empty, 0L, 0.0, false);
                var full = entry.ToFullPath();
                if (!FilePolicy.TryNormalizeEnumeratedPath(full, out var norm) || !FilePolicy.Inside(norm, normRoot))
                    return (string.Empty, 0L, 0.0, false);
                if (!ShouldQueuePath(norm, normRoot, code))
                    return (string.Empty, 0L, 0.0, false);
                double mtime = (entry.LastWriteTimeUtc - DateTimeOffset.UnixEpoch).TotalSeconds;
                return (norm, entry.Length, mtime, true);
            },
            options)
        {
            ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) =>
            {
                if (entry.FileName.Length > 0 && entry.FileName[0] == '.') return false;
                var dir = entry.ToFullPath();
                if (!FilePolicy.TryNormalizeEnumeratedPath(dir, out var normDir) || !FilePolicy.Inside(normDir, normRoot))
                    return false;
                if (FilePolicy.SkipFolder(normDir, code)) return false;
                foreach (var ex in excludedRoots)
                {
                    if (FilePolicy.Under(normDir, ex) && !FilePolicy.Under(normRoot, ex)) return false;
                }
                return true;
            }
        };

        foreach (var item in enumerable)
        {
            if (item.Valid) yield return (item.FullName, item.Length, item.Mtime);
        }
    }

    private static IEnumerable<FileInfo> EnumerateFilesSafe(DirectoryInfo dir, bool code)
    {
        IEnumerable<FileInfo> files;
        try { files = dir.EnumerateFiles(); }
        catch { yield break; }

        foreach (var fi in files)
        {
            if (IsTemporaryFile(fi.FullName)) continue;
            if (FilePolicy.Kind(fi.FullName, code) != null)
                yield return fi;
        }

        IEnumerable<DirectoryInfo> subDirs;
        try { subDirs = dir.EnumerateDirectories(); }
        catch { yield break; }

        foreach (var sub in subDirs)
        {
            if (FilePolicy.SkipFolder(sub.FullName, code)) continue;
            foreach (var child in EnumerateFilesSafe(sub, code))
                yield return child;
        }
    }

    public async Task<int> ProcessReadyTasksAsync(int limit, CancellationToken cancellationToken = default, int batchSize = 1)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dueTasks = await repository.ReadDueTasksAsync(limit, cancellationToken).ConfigureAwait(false);
        if (batchSize < 1) batchSize = 1;
        if (IsBattery?.Invoke() == true && dueTasks.Count > 1)
        {
            dueTasks = PrioritizeRecentSmallFiles(dueTasks);
        }
        var processed = 0;
        var ready = new List<IndexTask>();
        var toStabilize = new List<IndexTask>();
        var preUpdates = new List<(IndexTask Expected, string State, int Attempts, DateTimeOffset DueUtc, string? Reason)>();

        foreach (var task in dueTasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (task.State == "Ready")
            {
                ready.Add(task);
            }
            else if (task.State == "Failed")
            {
                var readyNow = DateTimeOffset.UtcNow;
                preUpdates.Add((task, "Ready", task.Attempts, readyNow, task.Reason));
                ready.Add(task with { State = "Ready", DueUtc = readyNow });
            }
            else if (task.State == "Deferred")
            {
                if (string.Equals(task.Reason, "locked", StringComparison.Ordinal))
                {
                    if (!File.Exists(task.Path) || TryProbeUnlocked(task.Path))
                    {
                        var readyNow = DateTimeOffset.UtcNow;
                        preUpdates.Add((task, "Ready", 0, readyNow, null));
                        ready.Add(task with { State = "Ready", Attempts = 0, DueUtc = readyNow, Reason = null });
                    }
                    else
                    {
                        var nextAttempts = task.Attempts + 1;
                        if (nextAttempts >= 8)
                            preUpdates.Add((task, "Failed", 8, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), "locked"));
                        else
                            preUpdates.Add((task, "Deferred", nextAttempts, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), "locked"));
                    }
                }
                else if (task.Attempts >= 4)
                {
                    preUpdates.Add((task, "Failed", 8, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), task.Reason));
                }
                else
                {
                    var readyNow = DateTimeOffset.UtcNow;
                    preUpdates.Add((task, "Ready", task.Attempts, readyNow, task.Reason));
                    ready.Add(task with { State = "Ready", DueUtc = readyNow });
                }
            }
            else
            {
                toStabilize.Add(task);
            }
        }

        if (preUpdates.Count > 0)
            await repository.UpdateTaskStatesIfUnchangedAsync(preUpdates, cancellationToken).ConfigureAwait(false);

        if (toStabilize.Count > 0)
        {
            ready.AddRange(await CheckStabilizationBatchAsync(toStabilize, cancellationToken).ConfigureAwait(false));
        }

        // Group by (root, scope) so one indexer call covers a batch: IndexPathsAsync reloads the
        // index snapshot per call, which dominates the cost when driven per file.
        foreach (var group in ready.GroupBy(t => (t.Root, t.Code)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deletes = group.Where(t => t.Kind == "Delete").ToArray();
            if (deletes.Length > 0)
            {
                var existingDeletes = await repository.ReadFileHeadersByPathsAsync(deletes.Select(t => t.Path).ToArray(), cancellationToken).ConfigureAwait(false);
                var deletePathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in existingDeletes)
                    deletePathMap[FilePolicy.Normalize(f.Path)] = f.Path;
                var deletePairs = new List<(string FilePath, string TaskPath)>(deletes.Length);
                foreach (var task in deletes)
                {
                    var filePath = deletePathMap.TryGetValue(FilePolicy.Normalize(task.Path), out var storedPath) ? storedPath : task.Path;
                    deletePairs.Add((filePath, task.Path));
                }
                try
                {
                    await repository.AckTasksWithDeletesAsync(deletePairs, cancellationToken).ConfigureAwait(false);
                    processed += deletePairs.Count;
                }
                catch (Exception ex) when (ex is IndexingPausedException or OperationCanceledException) { throw; }
                catch
                {
                    for (int di = 0; di < deletes.Length; di++)
                    {
                        var task = deletes[di];
                        var (filePath, taskPath) = deletePairs[di];
                        try
                        {
                            await repository.AckTaskWithDeleteAsync(filePath, taskPath, cancellationToken).ConfigureAwait(false);
                            processed++;
                        }
                        catch (Exception innerEx) when (innerEx is IndexingPausedException or OperationCanceledException) { throw; }
                        catch (Exception innerEx) { await RecordFailureAsync(task, innerEx, cancellationToken).ConfigureAwait(false); }
                    }
                }
            }

            var work = group.Where(t => t.Kind != "Delete").ToArray();
            for (var offset = 0; offset < work.Length; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = work.Skip(offset).Take(batchSize).ToArray();
                var runningDue = DateTimeOffset.UtcNow;
                await repository.UpdateTasksStateIfUnchangedAsync(chunk, "Running", runningDue, cancellationToken).ConfigureAwait(false);
                var chunkRunning = chunk.Select(t => t with { State = "Running", DueUtc = runningDue }).ToArray();
                try
                {
                    if (IndexPathsWithTasks != null)
                    {
                        var taskByPath = chunkRunning.ToDictionary(t => FilePolicy.Normalize(t.Path), t => t, StringComparer.OrdinalIgnoreCase);
                        await IndexPathsWithTasks([group.Key.Root], chunkRunning.Select(t => t.Path).ToArray(), group.Key.Code, taskByPath, cancellationToken).ConfigureAwait(false);
                        await repository.AckTasksIfUnchangedAsync(chunkRunning, cancellationToken).ConfigureAwait(false);
                    }
                    else if (indexPaths != null)
                    {
                        await indexPaths([group.Key.Root], chunkRunning.Select(t => t.Path).ToArray(), group.Key.Code, cancellationToken).ConfigureAwait(false);
                        var tombstonePaths = chunkRunning
                            .Where(t => !string.IsNullOrEmpty(t.Tombstone) && !string.Equals(t.Tombstone, t.Path, StringComparison.OrdinalIgnoreCase))
                            .Select(t => t.Tombstone!)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        var tombstoneMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (tombstonePaths.Length > 0)
                        {
                            var existingTombstones = await repository.ReadFileHeadersByPathsAsync(tombstonePaths, cancellationToken).ConfigureAwait(false);
                            foreach (var f in existingTombstones)
                                tombstoneMap[FilePolicy.Normalize(f.Path)] = f.Path;
                        }
                        var tombstoneAckPaths = new List<string>();
                        foreach (var task in chunkRunning)
                        {
                            if (!string.IsNullOrEmpty(task.Tombstone) && !string.Equals(task.Tombstone, task.Path, StringComparison.OrdinalIgnoreCase))
                            {
                                var tombstonePath = tombstoneMap.TryGetValue(FilePolicy.Normalize(task.Tombstone), out var storedTombstone) ? storedTombstone : task.Tombstone;
                                await repository.DeleteFileAsync(tombstonePath, cancellationToken).ConfigureAwait(false);
                                tombstoneAckPaths.Add(task.Tombstone);
                            }
                        }
                        if (tombstoneAckPaths.Count > 0)
                            await repository.AckTasksAsync(tombstoneAckPaths, cancellationToken).ConfigureAwait(false);
                        await repository.AckTasksIfUnchangedAsync(chunkRunning, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var task in chunkRunning)
                        {
                            var file = await repository.GetFileAsync(task.Path, cancellationToken).ConfigureAwait(false);
                            if (file != null)
                            {
                                await repository.AckTaskWithUpsertIfUnchangedAsync(file, task, task.Tombstone, cancellationToken).ConfigureAwait(false);
                            }
                            else
                            {
                                await repository.AckTaskWithDeleteAsync(task.Path, task.Path, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    processed += chunkRunning.Length;
                }
                catch (Exception ex) when (ex is IndexingPausedException or OperationCanceledException)
                {
                    try { await repository.UpdateTasksStateIfUnchangedAsync(chunkRunning, "Ready", DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    foreach (var task in chunkRunning) await RecordFailureAsync(task, ex, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return processed;
    }

    private static bool TryProbeUnlocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch { return false; }
    }

    private async Task RecordFailureAsync(IndexTask task, Exception error, CancellationToken cancellationToken)
    {
        var attempts = task.Attempts + 1;
        if (attempts >= 4)
        {
            await repository.UpdateTaskStateIfUnchangedAsync(task, "Failed", 8, DateTimeOffset.UtcNow.AddMinutes(5), error.Message, cancellationToken).ConfigureAwait(false);
        }
        else if (attempts == 3)
        {
            await repository.UpdateTaskStateIfUnchangedAsync(task, "Deferred", attempts, DateTimeOffset.UtcNow.AddMinutes(5), error.Message, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await repository.UpdateTaskStateIfUnchangedAsync(task, "Failed", attempts, DateTimeOffset.UtcNow.AddSeconds(5), error.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyDictionary<string, int>> GetTaskCountsAsync(CancellationToken cancellationToken = default) =>
        repository.GetTaskCountsAsync(cancellationToken);

    public Task<int> CountRetryableFailedTasksAsync(CancellationToken cancellationToken = default) =>
        repository.CountRetryableFailedTasksAsync(cancellationToken);

    public Task<DateTimeOffset?> GetNextRetryableDueUtcAsync(CancellationToken cancellationToken = default) =>
        repository.GetNextRetryableDueUtcAsync(cancellationToken);

    public async Task<IndexingQueueStatus> GetIndexingQueueStatusAsync(
        IReadOnlyList<IndexBudgetState>? budgets = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var counts = await repository.GetTaskCountsAsync(cancellationToken).ConfigureAwait(false);
        counts.TryGetValue("Pending", out var pending);
        counts.TryGetValue("Stabilizing", out var stabilizing);
        counts.TryGetValue("Ready", out var ready);
        counts.TryGetValue("Running", out var running);
        counts.TryGetValue("Failed", out var failed);
        counts.TryGetValue("Deferred", out var deferred);

        return new IndexingQueueStatus(
            Pending: pending,
            Stabilizing: stabilizing,
            Ready: ready,
            Running: running,
            Failed: failed,
            Deferred: deferred,
            Dropped: DroppedCount,
            WatcherOverflows: WatcherOverflows,
            LastReconcileUtc: LastReconcileUtc,
            UsnState: UsnState,
            Budgets: budgets ?? Array.Empty<IndexBudgetState>());
    }

    public static IReadOnlyList<IndexTask> PrioritizeRecentSmallFiles(IEnumerable<IndexTask> tasks)
    {
        return tasks
            .OrderByDescending(t => GetLastWriteTimeSafe(t.Path))
            .ThenBy(t => GetFileSizeSafe(t.Path))
            .ToList();
    }

    private static DateTime GetLastWriteTimeSafe(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    private static long GetFileSizeSafe(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : long.MaxValue; }
        catch { return long.MaxValue; }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // Kept local to the indexing layer: this type must not depend on the runtime coordinator, which the
    // indexing test project does not compile.
    private string? RememberFileId(string normPath)
    {
        var id = FileIdentityResolver.GetFileId(normPath);
        if (id != null && pathToFileId.Count < MaxFileIdCacheEntries)
            pathToFileId[normPath] = id;
        return id;
    }

    private string ComputeScopeFingerprint(IReadOnlyList<string> scopeRoots, bool code)
    {
        var sb = new StringBuilder();
        sb.Append(code ? "code:1|" : "code:0|");
        foreach (var r in scopeRoots.Select(FilePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            sb.Append("R:").Append(r.ToUpperInvariant()).Append('|');
        foreach (var ex in excludedRoots.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            sb.Append("E:").Append(ex.ToUpperInvariant()).Append('|');
        if (!code)
        {
            foreach (var ext in skipExtensions.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                sb.Append("S:").Append(ext.ToLowerInvariant()).Append('|');
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    private static bool HasAbsentScopeRootOnVolume(IReadOnlyList<string> scopeRoots, string referenceNormRoot)
    {
        var refDrive = Path.GetPathRoot(referenceNormRoot);
        foreach (var root in scopeRoots)
        {
            if (Directory.Exists(root)) continue;
            var rootDrive = Path.GetPathRoot(FilePolicy.Normalize(root));
            if (string.IsNullOrEmpty(rootDrive) || string.IsNullOrEmpty(refDrive)
                || string.Equals(rootDrive, refDrive, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool TryGetGitMarker(string folder, out bool metadataDirectory)
    {
        metadataDirectory = false;
        try
        {
            var attrs = File.GetAttributes(Path.Combine(folder, ".git"));
            if (FilePolicy.Unsafe(attrs)) return false;
            metadataDirectory = (attrs & FileAttributes.Directory) != 0;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? FindGitExecutable()
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var path = folder.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path)) continue;
            var candidate = Path.Combine(path, "git.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task<HashSet<string>?> LoadGitKeptPathsAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var gitExe = FindGitExecutable();
        if (gitExe is null) return null;
        var psi = new System.Diagnostics.ProcessStartInfo(gitExe)
        {
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "--no-pager", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "-c", "core.untrackedCache=false", "-c", "protocol.allow=never", "-C", repoRoot, "ls-files", "-z", "--cached", "--others", "--exclude-standard" })
            psi.ArgumentList.Add(arg);
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        psi.Environment.Clear();
        if (systemRoot is not null) psi.Environment["SystemRoot"] = systemRoot;
        psi.Environment["PATH"] = Path.GetDirectoryName(gitExe)!;
        using var process = System.Diagnostics.Process.Start(psi);
        if (process is null) return null;
        process.StandardInput.Close();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var ms = new MemoryStream();
            var stderrTask = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeoutCts.Token);
            var buf = new byte[16384];
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(buf, timeoutCts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > 32 * 1024 * 1024) throw new IOException("Git ls-files output exceeds 32 MiB.");
                ms.Write(buf, 0, read);
            }
            await Task.WhenAll(process.WaitForExitAsync(timeoutCts.Token), stderrTask).ConfigureAwait(false);
            if (process.ExitCode != 0) return null;
            var bytes = ms.ToArray();
            if (bytes.Length != 0 && bytes[^1] != 0) return null;
            var text = new UTF8Encoding(false, true).GetString(bytes);
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (var rel in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > 250000 || rel.Length > 32768 || Path.IsPathRooted(rel) || rel.Split('/').Any(p => p is "." or ".."))
                    return null;
                var full = FilePolicy.Normalize(Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (FilePolicy.Inside(full, repoRoot))
                    kept.Add(full);
            }
            return kept;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    private static async Task<HashSet<string>?> ResolveGitKeptAsync(
        string? directory,
        string rootBoundary,
        Dictionary<string, HashSet<string>?> cache,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var current = FilePolicy.Normalize(directory);
        if (cache.TryGetValue(current, out var cached)) return cached;

        var visited = new List<string>();
        HashSet<string>? resolved = null;
        int depth = 0;
        while (!string.IsNullOrEmpty(current) && ++depth <= 256)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cache.TryGetValue(current, out resolved))
                break;
            visited.Add(current);
            if (TryGetGitMarker(current, out var metadataDirectory))
            {
                if (metadataDirectory || string.Equals(current, rootBoundary, StringComparison.OrdinalIgnoreCase) || FilePolicy.Under(rootBoundary, current))
                    resolved = await LoadGitKeptPathsAsync(current, cancellationToken).ConfigureAwait(false);
                break;
            }
            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = FilePolicy.Normalize(parent);
        }

        foreach (var dir in visited)
            cache[dir] = resolved;
        return resolved;
    }

    private static bool IsUnder(string path, string root)
    {
        var target = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return target.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(parent + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

}

internal static class FileIdentityResolver
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_INFO
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FILE_ID_INFO information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION info);

    public static string? GetFileId(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var handle = file.SafeFileHandle;
            if (GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out var idInfo, (uint)Marshal.SizeOf<FILE_ID_INFO>()))
            {
                return $"{idInfo.VolumeSerialNumber:X16}:{idInfo.FileIdHigh:X16}{idInfo.FileIdLow:X16}";
            }
            if (GetFileInformationByHandle(handle, out var hInfo))
            {
                return $"{hInfo.VolumeSerial:X8}:{hInfo.FileIndexHigh:X8}:{hInfo.FileIndexLow:X8}";
            }
        }
        catch { }
        return null;
    }
}

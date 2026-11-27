using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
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

    private readonly ConcurrentDictionary<string, (string Path, DateTimeOffset Time, string? FileId)> pendingDeletes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> dirtyRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> recentMoves = new(StringComparer.OrdinalIgnoreCase);

    public long WatcherOverflows => Interlocked.Read(ref watcherOverflows);
    public int DroppedCount => Volatile.Read(ref overflowDropped);
    public DateTimeOffset? LastReconcileUtc => lastReconcileUtc;
    public string UsnState { get; private set; } = "not-attempted";
    public bool LastReconcileComplete { get; private set; }
    // Optional budget signal: the coordinator sets this so queue-side work can honour battery state.
    public Func<bool>? IsBattery { get; set; }
    public Func<bool>? CanUpgradeMediaSampling { get; init; }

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
        init => skipExtensions = value is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : value.Select(s => s.Trim().TrimStart('*', '.')).Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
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

    public async Task EnqueueEventAsync(string path, string root, bool code, WatcherChangeTypes changeType, string? oldPath = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsTemporaryFile(path) && (oldPath == null || IsTemporaryFile(oldPath))) return;

        var now = DateTimeOffset.UtcNow;
        PruneTransientMaps(now);
        var normRoot = FilePolicy.Normalize(root);
        var normPath = FilePolicy.Normalize(path);

        if (changeType == WatcherChangeTypes.Deleted)
        {
            if (!ShouldQueuePath(normPath, normRoot, code))
            {
                // Directory deletes carry no extension; mark root dirty so child paths are reconciled cleanly.
                if (Path.GetExtension(normPath).Length == 0 && !IsTemporaryFile(normPath)
                    && !IsExcludedSubtree(normPath, ResolveEffectiveRoot(normPath, normRoot), code))
                {
                    dirtyRoots[root] = true;
                }
                return;
            }
            var fileId = FileIdentityResolver.GetFileId(normPath);
            pendingDeletes[normPath] = (normPath, now, fileId);
            var task = new IndexTask(normPath, root, code, "Delete", null, "Stabilizing", 0, now + TimeSpan.FromSeconds(2), now);
            await EnqueueWithCoalescingAsync(task, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (changeType == WatcherChangeTypes.Renamed && oldPath != null)
        {
            var normOld = FilePolicy.Normalize(oldPath);
            bool oldValid = ShouldQueuePath(normOld, normRoot, code);
            bool newValid = ShouldQueuePath(normPath, normRoot, code);
            if (!oldValid && !newValid)
            {
                if (Directory.Exists(normPath)
                    || (Path.GetExtension(normOld).Length == 0 && !IsTemporaryFile(normOld)
                        && !IsExcludedSubtree(normOld, ResolveEffectiveRoot(normOld, normRoot), code)))
                {
                    dirtyRoots[root] = true;
                }
                return;
            }

            var moveKey = normOld + "->" + normPath;
            if (recentMoves.TryGetValue(moveKey, out var moveTime) && (now - moveTime).TotalSeconds < 2)
            {
                return;
            }
            recentMoves[moveKey] = now;

            if (oldValid && newValid)
            {
                if (string.Equals(normOld, normPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(normPath))
                    {
                        var task = new IndexTask(normOld, root, code, "Update", null, "Stabilizing", 0, now + quietPeriod, now);
                        await EnqueueWithCoalescingAsync(task, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (File.Exists(normPath))
                {
                    var task = new IndexTask(normPath, root, code, "Move", normOld, "Stabilizing", 0, now + quietPeriod, now);
                    await EnqueueWithCoalescingAsync(task, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var delTask = new IndexTask(normOld, root, code, "Delete", null, "Stabilizing", 0, now + quietPeriod, now);
                    await EnqueueWithCoalescingAsync(delTask, cancellationToken).ConfigureAwait(false);
                    var addTask = new IndexTask(normPath, root, code, "Add", null, "Stabilizing", 0, now + quietPeriod, now);
                    await EnqueueWithCoalescingAsync(addTask, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (oldValid)
            {
                var delTask = new IndexTask(normOld, root, code, "Delete", null, "Stabilizing", 0, now + quietPeriod, now);
                await EnqueueWithCoalescingAsync(delTask, cancellationToken).ConfigureAwait(false);
            }
            else if (File.Exists(normPath))
            {
                var addTask = new IndexTask(normPath, root, code, "Add", null, "Stabilizing", 0, now + quietPeriod, now);
                await EnqueueWithCoalescingAsync(addTask, cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        if (!ShouldQueuePath(normPath, normRoot, code)) return;

        string kind = changeType == WatcherChangeTypes.Created ? "Add" : "Update";
        string? pairedTombstone = null;
        if (changeType == WatcherChangeTypes.Created)
        {
            var targetId = FileIdentityResolver.GetFileId(normPath);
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

        var enqueueTask = new IndexTask(normPath, root, code, kind, pairedTombstone, "Stabilizing", 0, now + quietPeriod, now);
        await EnqueueWithCoalescingAsync(enqueueTask, cancellationToken).ConfigureAwait(false);
    }

    private void PruneTransientMaps(DateTimeOffset now)
    {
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
                            await repository.EnqueueIndexTaskAsync(agedTask, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                await repository.UpdateTaskStateAsync(agedTask.Path, "Ready", agedTask.Attempts, now, "still-changing", cancellationToken).ConfigureAwait(false);
                ready.Add(agedTask with { State = "Ready", Reason = "still-changing" });
                continue;
            }

            if (now < task.DueUtc) continue;

            if (!File.Exists(task.Path))
            {
                await repository.UpdateTaskStateAsync(task.Path, "Ready", task.Attempts, now, null, cancellationToken).ConfigureAwait(false);
                ready.Add(task with { State = "Ready", Reason = null });
                continue;
            }

            var effectiveTask = task;
            try
            {
                if (effectiveTask.Kind == "Delete")
                {
                    if (FilePolicy.Unsafe(File.GetAttributes(effectiveTask.Path)))
                    {
                        await repository.UpdateTaskStateAsync(effectiveTask.Path, "Ready", effectiveTask.Attempts, now, null, cancellationToken).ConfigureAwait(false);
                        ready.Add(effectiveTask with { State = "Ready", Reason = null });
                        continue;
                    }
                    effectiveTask = effectiveTask with { Kind = "Update", Tombstone = null };
                    await repository.EnqueueIndexTaskAsync(effectiveTask, cancellationToken).ConfigureAwait(false);
                }
                var fi1 = new FileInfo(effectiveTask.Path);
                firstSamples.Add((effectiveTask, fi1.Length, fi1.LastWriteTimeUtc));
            }
            catch (FileNotFoundException) when (task.Kind == "Delete")
            {
                await repository.UpdateTaskStateAsync(task.Path, "Ready", task.Attempts, now, null, cancellationToken).ConfigureAwait(false);
                ready.Add(task with { State = "Ready", Reason = null });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await HandleLockOrErrorAsync(effectiveTask, ex, cancellationToken).ConfigureAwait(false);
            }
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
                await HandleLockOrErrorAsync(task, ex, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (len1 != len2 || time1 != time2)
            {
                var newDue = DateTimeOffset.UtcNow + quietPeriod;
                if (newDue > task.SeenUtc + maxWait) newDue = task.SeenUtc + maxWait;
                await repository.UpdateTaskStateAsync(task.Path, "Stabilizing", task.Attempts, newDue, "sampling-mismatch", cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                using (var stream = new FileStream(task.Path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                }
                await repository.UpdateTaskStateAsync(task.Path, "Ready", 0, DateTimeOffset.UtcNow, null, cancellationToken).ConfigureAwait(false);
                ready.Add(task with { State = "Ready", Attempts = 0, Reason = null });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await HandleLockOrErrorAsync(task, ex, cancellationToken).ConfigureAwait(false);
            }
        }

        return ready;
    }

    private async Task<bool> HandleLockOrErrorAsync(IndexTask task, Exception ex, CancellationToken cancellationToken)
    {
        if (ex is IOException ioEx && IsSharingOrLockViolation(ioEx))
        {
            var attempts = task.Attempts + 1;
            if (attempts > 5)
            {
                await repository.UpdateTaskStateAsync(task.Path, "Deferred", attempts, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), "locked", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                double backoffSec = 0.5 * Math.Pow(2, attempts - 1);
                var due = DateTimeOffset.UtcNow.AddSeconds(backoffSec);
                await repository.UpdateTaskStateAsync(task.Path, "Stabilizing", attempts, due, "locked", cancellationToken).ConfigureAwait(false);
            }
            return false;
        }

        var failedAttempts = task.Attempts + 1;
        if (failedAttempts >= 3)
        {
            await repository.UpdateTaskStateAsync(task.Path, "Deferred", failedAttempts, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), ex.Message, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await repository.UpdateTaskStateAsync(task.Path, "Failed", failedAttempts, DateTimeOffset.UtcNow.AddSeconds(5), ex.Message, cancellationToken).ConfigureAwait(false);
        }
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
            bool coverAllVolumeScope = scopeRoots
                .Where(Directory.Exists)
                .Where(r => usnReader.IsNtfsVolume(FilePolicy.Normalize(r), out var s) && string.Equals(s, volumeSerial, StringComparison.OrdinalIgnoreCase))
                .All(r => coveredNorms.Contains(FilePolicy.Normalize(r)));

            if (await TryUsnCatchUpVolumeAsync(volumeSerial, volumeRoots, code, coverAllVolumeScope, cancellationToken).ConfigureAwait(false))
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
                    bool coverAll = scopeRoots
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
                            if (UsnState is "not-attempted" or "starting" or "manual-mode")
                                UsnState = "active";
                        }
                        catch (Exception ex)
                        {
                            onError?.Invoke(ex);
                        }
                    }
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

        foreach (var file in EnumerateFilesFast(normRoot, code))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var norm = FilePolicy.Normalize(file.FullName);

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
                if (pageRecords.Count < PageSize || pageNextUsn >= queryInfo.NextUsn || pageNextUsn <= cursorUsn)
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
                var norm = FilePolicy.Normalize(full);
                if (!ShouldQueuePath(norm, normRoot, code))
                    return (string.Empty, 0L, 0.0, false);
                double mtime = (entry.LastWriteTimeUtc - DateTimeOffset.UnixEpoch).TotalSeconds;
                return (full, entry.Length, mtime, true);
            },
            options)
        {
            ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) =>
            {
                if (entry.FileName.Length > 0 && entry.FileName[0] == '.') return false;
                var dir = entry.ToFullPath();
                if (FilePolicy.SkipFolder(dir, code)) return false;
                var normDir = FilePolicy.Normalize(dir);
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

        foreach (var task in dueTasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (task.State == "Ready")
            {
                ready.Add(task);
            }
            else if (task.State == "Failed")
            {
                await repository.UpdateTaskStateAsync(task.Path, "Ready", task.Attempts, DateTimeOffset.UtcNow, task.Reason, cancellationToken).ConfigureAwait(false);
                ready.Add(task with { State = "Ready" });
            }
            else if (task.State == "Deferred")
            {
                if (string.Equals(task.Reason, "locked", StringComparison.Ordinal))
                {
                    if (!File.Exists(task.Path) || TryProbeUnlocked(task.Path))
                    {
                        await repository.UpdateTaskStateAsync(task.Path, "Ready", 0, DateTimeOffset.UtcNow, null, cancellationToken).ConfigureAwait(false);
                        ready.Add(task with { State = "Ready", Attempts = 0, Reason = null });
                    }
                    else
                    {
                        var nextAttempts = task.Attempts + 1;
                        if (nextAttempts >= 8)
                            await repository.UpdateTaskStateAsync(task.Path, "Failed", 8, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), "locked", cancellationToken).ConfigureAwait(false);
                        else
                            await repository.UpdateTaskStateAsync(task.Path, "Deferred", nextAttempts, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), "locked", cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (task.Attempts >= 4)
                {
                    await repository.UpdateTaskStateAsync(task.Path, "Failed", 8, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5), task.Reason, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await repository.UpdateTaskStateAsync(task.Path, "Ready", task.Attempts, DateTimeOffset.UtcNow, task.Reason, cancellationToken).ConfigureAwait(false);
                    ready.Add(task with { State = "Ready" });
                }
            }
            else
            {
                toStabilize.Add(task);
            }
        }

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
                foreach (var task in deletes)
                {
                    try
                    {
                        var filePath = deletePathMap.TryGetValue(FilePolicy.Normalize(task.Path), out var storedPath) ? storedPath : task.Path;
                        await repository.AckTaskWithDeleteAsync(filePath, task.Path, cancellationToken).ConfigureAwait(false);
                        processed++;
                    }
                    catch (Exception ex) when (ex is IndexingPausedException or OperationCanceledException) { throw; }
                    catch (Exception ex) { await RecordFailureAsync(task, ex, cancellationToken).ConfigureAwait(false); }
                }
            }

            var work = group.Where(t => t.Kind != "Delete").ToArray();
            for (var offset = 0; offset < work.Length; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = work.Skip(offset).Take(batchSize).ToArray();
                await repository.UpdateTasksStateAsync(chunk, "Running", DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                try
                {
                    if (indexPaths != null)
                    {
                        await indexPaths([group.Key.Root], chunk.Select(t => t.Path).ToArray(), group.Key.Code, cancellationToken).ConfigureAwait(false);
                        var tombstonePaths = chunk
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
                        var ackPaths = new List<string>(chunk.Length);
                        foreach (var task in chunk)
                        {
                            if (!string.IsNullOrEmpty(task.Tombstone) && !string.Equals(task.Tombstone, task.Path, StringComparison.OrdinalIgnoreCase))
                            {
                                var tombstonePath = tombstoneMap.TryGetValue(FilePolicy.Normalize(task.Tombstone), out var storedTombstone) ? storedTombstone : task.Tombstone;
                                await repository.DeleteFileAsync(tombstonePath, cancellationToken).ConfigureAwait(false);
                                ackPaths.Add(task.Tombstone);
                            }
                            ackPaths.Add(task.Path);
                        }
                        await repository.AckTasksAsync(ackPaths, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var task in chunk)
                        {
                            var file = await repository.GetFileAsync(task.Path, cancellationToken).ConfigureAwait(false);
                            if (file != null)
                            {
                                await repository.AckTaskWithUpsertAsync(file, task.Path, task.Tombstone, cancellationToken).ConfigureAwait(false);
                            }
                            else
                            {
                                await repository.AckTaskWithDeleteAsync(task.Path, task.Path, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    processed += chunk.Length;
                }
                catch (Exception ex) when (ex is IndexingPausedException or OperationCanceledException)
                {
                    try { await repository.UpdateTasksStateAsync(chunk, "Ready", DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    foreach (var task in chunk) await RecordFailureAsync(task, ex, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return processed;
    }

    private static bool TryProbeUnlocked(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch { return false; }
    }

    private async Task RecordFailureAsync(IndexTask task, Exception error, CancellationToken cancellationToken)
    {
        var attempts = task.Attempts + 1;
        if (attempts >= 4)
        {
            await repository.UpdateTaskStateAsync(task.Path, "Failed", 8, DateTimeOffset.UtcNow.AddMinutes(5), error.Message, cancellationToken).ConfigureAwait(false);
        }
        else if (attempts == 3)
        {
            await repository.UpdateTaskStateAsync(task.Path, "Deferred", attempts, DateTimeOffset.UtcNow.AddMinutes(5), error.Message, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await repository.UpdateTaskStateAsync(task.Path, "Failed", attempts, DateTimeOffset.UtcNow.AddSeconds(5), error.Message, cancellationToken).ConfigureAwait(false);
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

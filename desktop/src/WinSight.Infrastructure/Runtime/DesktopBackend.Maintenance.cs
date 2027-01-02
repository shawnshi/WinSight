using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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
private volatile string rebuildStatus = "idle";

private int rebuildRunning;
private int migrationRunning;

/// <summary>
    /// Lists everything that must be idle before an export: an indexing pass, a generation rebuild, or
    /// maintenance requests the app has not finished. Each entry is a reason a user can act on.
    /// </summary>
    public async Task<IReadOnlyList<string>> DescribeMigrationBlockersAsync(CancellationToken cancellationToken = default)
    {
        var blockers = await MigrationHostileWorkAsync(cancellationToken).ConfigureAwait(false);
        return blockers.Count == 0 ? Array.Empty<string>() : blockers;
    }

private async Task<List<string>> MigrationHostileWorkAsync(CancellationToken cancellationToken, bool includeMigration = true)
    {
        var blockers = new List<string>();
        if (indexing.HasWork) blockers.Add("indexing is running");
        if (Volatile.Read(ref rebuildRunning) != 0) blockers.Add("a generation rebuild is running");
        if (includeMigration && Volatile.Read(ref migrationRunning) != 0) blockers.Add("an index migration is running");
        var store = JobStore;
        if (Directory.Exists(store.Inbox) && Directory.GetFiles(store.Inbox, "*.json").Length != 0) blockers.Add("maintenance requests are waiting to be drained");
        if (Directory.Exists(store.Claimed) && Directory.GetFiles(store.Claimed, "*.json").Length != 0) blockers.Add("a maintenance request is in progress");
        await Task.CompletedTask.ConfigureAwait(false);
        return blockers;
    }

/// <summary>Explains what a migration would do, without exporting or touching either directory.</summary>
    public Task<IndexMigrationResult?> InspectMigrationAsync(string targetDirectory, CancellationToken cancellationToken = default)
    {
        var outcome = new IndexMigrationService().Inspect(IndexDirectory, targetDirectory);
        return Task.FromResult<IndexMigrationResult?>(new IndexMigrationResult(outcome.Phase.ToString(), outcome.Source, outcome.Target, outcome.Detail));
    }

/// <summary>
    /// Exports the index to another directory and points the app at it. The old directory is kept untouched as
    /// the recovery point; the caller decides when to remove it.
    /// </summary>
    public async Task<IndexMigrationResult?> MigrateIndexAsync(string targetDirectory, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        if (Interlocked.CompareExchange(ref migrationRunning, 1, 0) != 0)
            return new IndexMigrationResult("Refused", IndexDirectory, targetDirectory, "Blocked: an index migration is already running.");

        bool acquiredReconfig = false;
        try
        {
            await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquiredReconfig = true;
            ObjectDisposedException.ThrowIf(stopping != 0, this);
            await StopWatchingAsync().ConfigureAwait(false);

            // The export reads the live database; running it while a pass is writing would copy a moving target.
            var blockers = await MigrationHostileWorkAsync(cancellationToken, includeMigration: false).ConfigureAwait(false);
            if (blockers.Count != 0)
                return new IndexMigrationResult("Refused", IndexDirectory, targetDirectory, "Blocked: " + string.Join("; ", blockers) + ".");
            using var runLock = AcquireRunLock();
            if (runLock is null)
                return new IndexMigrationResult("Refused", IndexDirectory, targetDirectory, "Blocked: another WinSight process is currently holding the index lock.");
            var outcome = await new IndexMigrationService().MigrateAsync(IndexDirectory, targetDirectory, cancellationToken).ConfigureAwait(false);
            if (outcome.Phase != MigrationPhase.Switched)
                return new IndexMigrationResult(outcome.Phase.ToString(), outcome.Source, outcome.Target, outcome.Detail);
            try
            {
                var current = await settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
                current.IndexDirectory = outcome.Target;
                await SaveSettingsCoreLockedAsync(current, cancellationToken).ConfigureAwait(false);
                return new IndexMigrationResult(outcome.Phase.ToString(), outcome.Source, outcome.Target,
                    outcome.Detail + " The app now uses the new location; the previous directory can be removed once verified.");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                return new IndexMigrationResult("ExportedNotSwitched", outcome.Source, outcome.Target,
                    "The export succeeded but the settings pointer could not change: " + error.Message);
            }
        }
        finally
        {
            Interlocked.Exchange(ref migrationRunning, 0);
            if (acquiredReconfig)
            {
                try { if (stopping == 0) await ConfigureWatchingAsync().ConfigureAwait(false); }
                catch (OperationCanceledException) when (stopping != 0 || lifetimeStop.IsCancellationRequested) { }
                finally { reconfiguration.Release(); }
            }
        }
    }

/// <summary>True when the live generation no longer matches the model or the lexicon.</summary>
    public async Task<bool> RebuildNeededAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        var info = await GetEmbeddings().GetInfoAsync(cancellationToken).ConfigureAwait(false);
        var dictionary = NativeSegmenter.Fingerprint(Array.Empty<string>());
        ReaderLease? lease;
        while (!TryEnterReader(out lease))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
        using (lease)
        {
            return IndexRebuildCoordinator.NeedsRebuild(IndexDirectory, info.ProfileId, dictionary);
        }
    }

public string RebuildStatus => rebuildStatus;

    private IndexRequest BuildApprovedIndexRequest(IndexRequest request) => request with
    {
        GeneratePageImages = request.GeneratePageImages || settings.GeneratePageImages,
        Excluded = (request.Excluded ?? []).Concat(request.Code ? settings.CodeSkipped : settings.Skipped)
            .Append(dataDirectory).Append(IndexDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        SkipTypes = request.Code
            ? SkipTypesPolicy.ParseExtensions(request.SkipTypes).ToArray()
            : SkipTypesPolicy.ParseExtensions((request.SkipTypes ?? []).Concat(settings.SkipTypes)).ToArray(),
        Documents = request.Documents ?? new DocumentExtractionOptions(settings.IncludeWordComments, settings.IncludeWordHeadersFooters)
    };

    private async Task StageDatabaseAsync(string databasePath, IndexRequest request, bool runIndexer, EmbeddingInfo info,
        string dictionary, string generation, IEmbeddingService model, NativeMediaProcessClient? mediaClient,
        IProgress<IndexProgress>? progress, CancellationToken token)
    {
        await using var staging = new SqliteIndexRepository(databasePath);
        await staging.InitializeAsync(token).ConfigureAwait(false);
        await staging.SetMetaAsync("profile_id", info.ProfileId, token).ConfigureAwait(false);
        await staging.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema, token).ConfigureAwait(false);
        await staging.SetMetaAsync(IndexRebuildCoordinator.DictionaryKey, dictionary, token).ConfigureAwait(false);
        await staging.SetMetaAsync(IndexRebuildCoordinator.GenerationKey, generation, token).ConfigureAwait(false);
        if (!runIndexer || request.Roots.Count == 0) return;
        bool defer = request.DeferComplexParse;
        bool pages = request.GeneratePageImages && mediaClient is not null;
        var builder = new IndexingService(staging, new ContentExtractor(mediaClient), model,
            request.Code || defer || mediaClient is null ? null : new NativeMediaSamplingService(mediaClient),
            request.Code || mediaClient is null ? null : new NativeDocumentPages(mediaClient!, scanOnlyVisualMode: true, pdfPigFallbackOnly: !pages, repository: staging),
            request.Code || !pages ? null : new NativePresentationPages(mediaClient!),
            allowDeferredStages: !pages);
        await builder.IndexAsync(request, progress, token).ConfigureAwait(false);
    }

/// <summary>
    /// Starts a generation rebuild in the background and returns immediately. The request covers every
    /// authorized root because a generation is the whole corpus; progress is visible through RebuildStatus.
    /// </summary>
    public async Task<string> StartRebuildAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        if (Volatile.Read(ref migrationRunning) != 0) return "blocked: index migration is running";
        if (Interlocked.CompareExchange(ref rebuildRunning, 1, 0) != 0) return "already running";
        bool handedOff = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
            await GetEmbeddings().GetInfoAsync(linked.Token).ConfigureAwait(false);
            string[] roots;
            await lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
                roots = (settings.Folders ?? new List<string>()).Where(root => IsAuthorizedResult(root, false)).ToArray();
            }
            finally { lifecycle.Release(); }
            if (roots.Length == 0) return "no authorized folders";
            rebuildStatus = "running: staging " + roots.Length + " root(s)";
            handedOff = true;
            var task = Task.Run(async () =>
            {
                CancellationToken stopToken = CancellationToken.None;
                bool acquiredReconfig = false;
                try
                {
                    stopToken = lifetimeStop.Token;
                    await reconfiguration.WaitAsync(stopToken).ConfigureAwait(false);
                    acquiredReconfig = true;
                    await StopWatchingAsync().ConfigureAwait(false);
                    using var preemption = SuppressAndCancelBackfill();
                    await indexing.RunAsync(async workToken =>
                    {
                        using var runLock = AcquireRunLock();
                        if (runLock is null)
                        {
                            rebuildStatus = "failed: another indexing run is active";
                            return;
                        }
                        await backfillGate.WaitAsync(workToken).ConfigureAwait(false);
                        try
                        {
                            string[] currentRoots;
                            string[] codeRoots;
                            IEmbeddingService currentService;
                            IndexRequest approvedDocRequest;
                            IndexRequest approvedCodeRequest;
                            await lifecycle.WaitAsync(workToken).ConfigureAwait(false);
                            try
                            {
                                ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
                                currentRoots = (settings.Folders ?? new List<string>()).Where(root => IsAuthorizedResult(root, false)).ToArray();
                                codeRoots = (settings.CodeFolders ?? new List<string>()).Where(root => IsAuthorizedResult(root, true)).ToArray();
                                currentService = GetEmbeddings();
                                approvedDocRequest = BuildApprovedIndexRequest(new IndexRequest(currentRoots));
                                approvedCodeRequest = BuildApprovedIndexRequest(new IndexRequest(codeRoots, Code: true));
                            }
                            finally { lifecycle.Release(); }
                            if (currentRoots.Length == 0)
                            {
                                rebuildStatus = "failed: no authorized folders";
                                return;
                            }
                            var currentInfo = await currentService.GetInfoAsync(workToken).ConfigureAwait(false);
                            var dictionary = NativeSegmenter.Fingerprint(Array.Empty<string>());
                            var stageCodeDb = codeRoots.Length > 0 || File.Exists(Path.Combine(IndexDirectory, "code.sqlite"));
                            var generation = currentInfo.ProfileId[..Math.Min(12, currentInfo.ProfileId.Length)] + "-" + dictionary[..8] + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                            NativeMediaProcessClient? mediaClient = GetMediaClient();
                            var outcome = await ExecuteGenerationRebuildAsync(
                                generation,
                                "Manual rebuild and native media shutdown failed.",
                                async stagingRoot =>
                                {
                                    await StageDatabaseAsync(Path.Combine(stagingRoot, "index.sqlite"), approvedDocRequest, runIndexer: true,
                                        currentInfo, dictionary, generation, currentService, mediaClient, progress: null, workToken).ConfigureAwait(false);
                                    if (stageCodeDb)
                                    {
                                        await StageDatabaseAsync(Path.Combine(stagingRoot, "code.sqlite"), approvedCodeRequest, runIndexer: codeRoots.Length > 0,
                                            currentInfo, dictionary, generation, currentService, mediaClient: null, progress: null, workToken).ConfigureAwait(false);
                                    }
                                },
                                currentRoots,
                                codeRoots,
                                mediaClient,
                                workToken).ConfigureAwait(false);

                            rebuildStatus = outcome.Switched
                                ? "done: rebuilt with " + currentRoots.Length + " root(s); previous generation kept as " + Path.GetFileName(outcome.PreviousDirectory ?? "none")
                                : "failed: " + (outcome.Detail ?? "unknown");
                        }
                        finally { backfillGate.Release(); }
                    }, stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    rebuildStatus = stopToken.IsCancellationRequested
                        ? "cancelled: shutdown in progress"
                        : "cancelled: indexing paused";
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or ObjectDisposedException or UnauthorizedAccessException or TimeoutException or SqliteException or AggregateException)
                {
                    rebuildStatus = "failed: " + error.GetType().Name + ": " + error.Message;
                }
                finally
                {
                    Interlocked.Exchange(ref rebuildRunning, 0);
                    if (acquiredReconfig)
                    {
                        try { if (stopping == 0) await ConfigureWatchingAsync().ConfigureAwait(false); }
                        catch (OperationCanceledException) when (stopping != 0 || lifetimeStop.IsCancellationRequested) { }
                        finally { reconfiguration.Release(); }
                    }
                }
            }, CancellationToken.None);
            Volatile.Write(ref rebuildTask, task);
            return "started";
        }
        finally
        {
            if (!handedOff) Interlocked.Exchange(ref rebuildRunning, 0);
        }
    }

    private async Task<RebuildOutcome> ExecuteGenerationRebuildAsync(
        string generation,
        string mediaShutdownFailureMessage,
        Func<string, Task> stageAction,
        string[] expectedDocRoots,
        string[] expectedCodeRoots,
        NativeMediaProcessClient? mediaClient,
        CancellationToken token)
    {
        Exception? rebuildFailure = null;
        try
        {
            return await IndexRebuildCoordinator.RebuildAsync(IndexDirectory, generation, stageAction, async database =>
            {
                bool isCodeDb = string.Equals(Path.GetFileName(database), "code.sqlite", StringComparison.OrdinalIgnoreCase);
                if (!isCodeDb && expectedDocRoots.Length == 0) return new[] { "empty-doc-scope" };
                if (isCodeDb && expectedCodeRoots.Length == 0) return new[] { "empty-code-scope" };
                // The probe must come from the staged data itself: a hardcoded word would fail whenever the
                // corpus simply does not contain it, blocking a perfectly good rebuild.
                await using var probe = new SqliteIndexRepository(database);
                await probe.InitializeAsync(token).ConfigureAwait(false);
                var files = await probe.ReadFileHeadersAsync(token).ConfigureAwait(false);
                if (files.Count == 0) return Array.Empty<string>();
                var sample = files.FirstOrDefault(file => file.State == "done");
                if (sample is null) return new[] { "files:" + files.Count };
                var term = Path.GetFileNameWithoutExtension(sample.Path);
                if (term.Length < 2) return new[] { "files:" + files.Count };
                var hits = await probe.KeywordSearchAsync(term, 3, token).ConfigureAwait(false);
                return hits.Count == 0 ? new[] { "files:" + files.Count } : new[] { "keyword:" + hits.Count };
            }, token, swapGuard: performSwitch => ExecuteProtectedRebuildSwapAsync(performSwitch, token), retireAbsentCodeDb: expectedCodeRoots.Length == 0).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            rebuildFailure = error;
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
                    if (rebuildFailure is not null)
                        throw new AggregateException(mediaShutdownFailureMessage, rebuildFailure, cleanup);
                    throw;
                }
            }
        }
    }

private MaintenanceJobStore JobStore => new(dataDirectory);

/// <summary>Returns the grant the user created, or null when maintenance is not authorized.</summary>
    public Task<string?> GetMaintenanceGrantAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(MaintenanceJobStore.ReadGrant(dataDirectory));

/// <summary>Creates the grant explicitly; only the user's click produces this file.</summary>
    public async Task<string?> GrantMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        var grantId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var payload = JsonSerializer.Serialize(new { grantId, createdUtc = DateTime.UtcNow.ToString("o"), scope = "index_directory" });
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, "maintenance-grant.json");
        await MaintenanceJobStore.WriteProtectedFileAsync(path, payload, overwrite: true, cancellationToken, failClosedOnAclError: true).ConfigureAwait(false);
        return grantId;
    }

public Task RevokeMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(dataDirectory, "maintenance-grant.json");
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

/// <summary>
    /// Claims maintenance requests left by the bridge and records an outcome for each. A request runs only when
    /// the grant still matches and the path is inside an authorized root; everything else is recorded as refused
    /// with its reason instead of being dropped silently.
    /// </summary>
    public async Task<IReadOnlyList<string>> DrainMaintenanceJobsAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref migrationRunning) != 0) return Array.Empty<string>();
        var outcomes = new List<string>();
        while (JobStore.ClaimNext() is { } job)
        {
            // The grant is the user's standing authorization; a request made under an older or revoked grant is refused.
            if (MaintenanceJobStore.ReadGrant(dataDirectory) is not { } grant || !string.Equals(grant, job.GrantId, StringComparison.Ordinal))
            {
                await JobStore.CompleteAsync(job, false, "refused: the maintenance grant was revoked or does not match this request", cancellationToken).ConfigureAwait(false);
                outcomes.Add(job.Id + ": refused (no matching maintenance grant)");
                continue;
            }
            if (!IsAuthorizedResult(job.Root, false) && !IsAuthorizedResult(job.Root, true))
            {
                await JobStore.CompleteAsync(job, false, "refused: the path is outside the authorized folders", cancellationToken).ConfigureAwait(false);
                outcomes.Add(job.Id + ": refused (outside authorized folders)");
                continue;
            }
            bool isCodeJob = !IsAuthorizedResult(job.Root, false) && IsAuthorizedResult(job.Root, true);
            // Accepted means it really runs: the request goes through the same manual indexing path the UI uses.
            try
            {
                if (await RebuildNeededAsync(cancellationToken).ConfigureAwait(false))
                {
                    await JobStore.CompleteAsync(job, false,
                        "needs_rebuild: the index generation no longer matches the model or lexicon; rebuild it from Settings, then retry",
                        cancellationToken).ConfigureAwait(false);
                    outcomes.Add(job.Id + ": needs_rebuild");
                    continue;
                }
                var before = await CountIndexedFilesAsync(job.Root, cancellationToken, code: isCodeJob).ConfigureAwait(false);
                await IndexCoreAsync(new IndexRequest([job.Root], Code: isCodeJob), null, allowRebuild: false, cancellationToken).ConfigureAwait(false);
                var after = await CountIndexedFilesAsync(job.Root, cancellationToken, code: isCodeJob).ConfigureAwait(false);
                var added = after - before;
                var detail = "accepted: " + after + " file(s) indexed under the request, " + added + " new";
                await JobStore.CompleteAsync(job, true, detail, cancellationToken).ConfigureAwait(false);
                outcomes.Add(job.Id + ": " + detail);
            }
            catch (Exception error) when (error is OperationCanceledException or IndexingInterruptedException)
            {
                JobStore.RequeueClaimed(job);
                throw;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException or System.Data.Common.DbException or TimeoutException)
            {
                await JobStore.CompleteAsync(job, false, "accepted but indexing failed: " + error.Message, cancellationToken).ConfigureAwait(false);
                outcomes.Add(job.Id + ": accepted, indexing failed (" + error.GetType().Name + ")");
            }
        }
        return outcomes;
    }

/// <summary>
    /// Processes bridge requests without a click, but only while the user's maintenance grant exists, indexing is not paused
    /// and nothing else is running. Without a grant the loop does nothing, so an agent cannot start indexing on its own.
    /// </summary>
    private async Task WarmSearchCachesIdleAsync(CancellationToken ct)
    {
        if (stopping != 0 || disposed || readOnlyRepositories || !settings.SetUp) return;
        if (!TryEnterReader(out var lease)) return;
        using (lease)
        {
            var sw = Stopwatch.StartNew();
            var stores = await GetRepositoriesAsync(ct).ConfigureAwait(false);
            if (stores.Count == 0 || stores[0] is not SqliteIndexRepository docRepo) return;
            bool warmed = await docRepo.WarmSearchCachesIfReadyAsync(ct).ConfigureAwait(false);
            if (warmed)
            {
                var profile = await docRepo.GetMetaAsync("profile_id", ct).ConfigureAwait(false);
                bool warmVec = !string.IsNullOrWhiteSpace(profile) && docRepo.HasWarmVectorsForProfile(profile);
                AppLog.Info($"Startup search cache warmup completed in {sw.ElapsedMilliseconds} ms (warmVec={warmVec}).");
            }
        }
    }

    private void StartMaintenanceLoop()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                int swept = SqliteIndexRepository.SweepOrphanVecBinScratchFiles(IndexDirectory);
                if (swept > 0) AppLog.Info($"Startup maintenance cleaned {swept} stale .vecbin scratch file(s).");
                await Task.Delay(TimeSpan.FromSeconds(2), lifetimeStop.Token).ConfigureAwait(false);
                await WarmSearchCachesIdleAsync(lifetimeStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Warn("Startup search cache warmup skipped.", ex);
            }
        });

        maintenanceLoop = Task.Run(async () =>
        {
            var nextIdleBackfillRetryUtc = DateTimeOffset.MinValue;
            var nextIdleVacuumRetryUtc = DateTimeOffset.MinValue;
            var nextVecBinUpgradeRetryUtc = DateTimeOffset.MinValue;
            var nextLexBinRetryUtc = DateTimeOffset.MinValue;
            try
            {
                using var timer = new PeriodicTimer(maintenancePoll);
                while (await timer.WaitForNextTickAsync(lifetimeStop.Token).ConfigureAwait(false))
                {
                    if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || Volatile.Read(ref rebuildRunning) != 0
                        || indexing.State != IndexingControlState.Running) continue;

                    // Idle page reclamation and periodic .vecbin.delta compaction
                    if (!indexing.HasWork && DateTimeOffset.UtcNow >= nextIdleVacuumRetryUtc)
                    {
                        try
                        {
                            if (await reconfiguration.WaitAsync(0, lifetimeStop.Token).ConfigureAwait(false))
                            {
                                try
                                {
                                    if (stopping == 0 && Volatile.Read(ref migrationRunning) == 0 && Volatile.Read(ref rebuildRunning) == 0)
                                    {
                                        using var runLock = AcquireRunLock();
                                        if (runLock is not null)
                                        {
                                            var repos = await GetRepositoriesAsync(lifetimeStop.Token).ConfigureAwait(false);
                                            foreach (var repo in repos)
                                            {
                                                if (repo is SqliteIndexRepository sqliteRepo)
                                                {
                                                    var reclaimed = await sqliteRepo.IncrementalVacuumAsync(500, minFreelistPages: 2048, lifetimeStop.Token).ConfigureAwait(false);
                                                    if (reclaimed > 0) AppLog.Info($"Idle maintenance reclaimed {reclaimed} database pages.");
                                                }
                                            }
                                            _ = await RunIdleVecBinMaintenanceCoreAsync(repos, lifetimeStop.Token).ConfigureAwait(false);
                                            nextIdleVacuumRetryUtc = DateTimeOffset.UtcNow.AddMinutes(30);
                                        }
                                    }
                                }
                                finally { reconfiguration.Release(); }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            nextIdleVacuumRetryUtc = DateTimeOffset.UtcNow.AddMinutes(30);
                        }
                    }

                    if (!indexing.HasWork && DateTimeOffset.UtcNow >= nextVecBinUpgradeRetryUtc)
                    {
                        try
                        {
                            _ = await TryUpgradeLegacyVecBinsIdleAsync(lifetimeStop.Token).ConfigureAwait(false);
                            nextVecBinUpgradeRetryUtc = DateTimeOffset.UtcNow.AddMinutes(5);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            nextVecBinUpgradeRetryUtc = DateTimeOffset.UtcNow.AddMinutes(5);
                            AppLog.Warn("Idle .vecbin v3 upgrade tick failed; backing off 5 minutes.", ex);
                        }
                    }

                    if (!indexing.HasWork && DateTimeOffset.UtcNow >= nextLexBinRetryUtc)
                    {
                        try
                        {
                            int rebuilt = await RunIdleLexBinMaintenanceCoreAsync(lifetimeStop.Token).ConfigureAwait(false);
                            nextLexBinRetryUtc = DateTimeOffset.UtcNow.AddMinutes(rebuilt > 0 ? 15 : 5);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            nextLexBinRetryUtc = DateTimeOffset.UtcNow.AddMinutes(15);
                            AppLog.Warn("Idle .lexbin maintenance tick failed; backing off 15 minutes.", ex);
                        }
                    }

                    if (DateTimeOffset.UtcNow >= nextIdleBackfillRetryUtc)
                    {
                        try
                        {
                            await RunIdleBackfillTickAsync(256, lifetimeStop.Token).ConfigureAwait(false);
                        }
                        catch (IndexingPausedException)
                        {
                            // Indexing was paused concurrently; yield without error backoff.
                        }
                        catch (OperationCanceledException) when (stopping == 0 && !lifetimeStop.IsCancellationRequested)
                        {
                            // Preempted by user pause, interactive query, or generation rebuild; keep maintenance loop alive.
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            nextIdleBackfillRetryUtc = DateTimeOffset.UtcNow.AddMinutes(5);
                            AppLog.Warn("Idle vector backfill tick failed; backing off 5 minutes.", ex);
                        }
                    }

                    if (indexing.HasWork || MaintenanceJobStore.ReadGrant(dataDirectory) is null) continue;
                    var inbox = JobStore.Inbox;
                    if (!Directory.Exists(inbox) || Directory.GetFiles(inbox, "*.json").Length == 0) continue;
                    try
                    {
                        var outcomes = await DrainMaintenanceJobsAsync(lifetimeStop.Token).ConfigureAwait(false);
                        AppLog.Info("maintenance requests processed: " + string.Join("; ", outcomes));
                    }
                    catch (OperationCanceledException) when (stopping != 0 || lifetimeStop.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Maintenance inbox drain tick failed.", ex);
                    }
                }
            }
            catch (OperationCanceledException) when (stopping != 0) { }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.Data.Common.DbException)
            {
                AppLog.Error("maintenance loop stopped", error);
            }
        });
    }

    internal async Task<int> RunIdleVecBinMaintenanceOnceAsync(CancellationToken cancellationToken = default)
    {
        if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || Volatile.Read(ref rebuildRunning) != 0
            || indexing.State != IndexingControlState.Running || indexing.HasWork)
            return 0;

        await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || Volatile.Read(ref rebuildRunning) != 0
                || indexing.State != IndexingControlState.Running || indexing.HasWork)
                return 0;

            using var runLock = AcquireRunLock();
            if (runLock is null)
                return 0;

            var repos = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            return await RunIdleVecBinMaintenanceCoreAsync(repos, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            reconfiguration.Release();
        }
    }

    private async Task<int> RunIdleVecBinMaintenanceCoreAsync(IReadOnlyList<IIndexRepository> repos, CancellationToken cancellationToken)
    {
        if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || Volatile.Read(ref rebuildRunning) != 0
            || indexing.State != IndexingControlState.Running || indexing.HasWork)
            return 0;
        if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref nextIdleVecBinRefreshAllowedUtcTicks))
            return 0;

        int refreshed = 0;
        foreach (var repo in repos)
        {
            if (repo is not SqliteIndexRepository sqliteRepo) continue;
            var reason = await sqliteRepo.InspectVecBinIdleMaintenanceAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reason == VecBinIdleMaintenanceReason.None) continue;

            if (reason != VecBinIdleMaintenanceReason.DeltaCompaction
                && (await sqliteRepo.ReadPendingEmbeddingSegmentsAsync(1, 0, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                continue;
            }

            if (await sqliteRepo.RefreshVecBinAsync(cancellationToken).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref nextIdleVecBinRefreshAllowedUtcTicks, DateTimeOffset.UtcNow.Add(IdleVecBinRefreshCooldown).UtcTicks);
                try { _ = await sqliteRepo.WarmSearchCachesIfReadyAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { AppLog.Warn("Post-refresh .vecbin cache warmup skipped.", ex); }
                AppLog.Info($"Idle maintenance refreshed .vecbin ({reason}): {sqliteRepo.DatabasePath}.vecbin");
                refreshed++;
            }
            else
            {
                Interlocked.Exchange(ref nextIdleVecBinRefreshAllowedUtcTicks, DateTimeOffset.UtcNow.Add(FailedVecBinRefreshBackoff).UtcTicks);
                AppLog.Warn($"Idle .vecbin maintenance skipped ({reason}, locked or concurrent write); deferring.");
                break;
            }
        }
        return refreshed;
    }

    internal async Task<int> RunIdleLexBinMaintenanceCoreAsync(CancellationToken cancellationToken = default)
    {
        if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || Volatile.Read(ref rebuildRunning) != 0
            || indexing.State != IndexingControlState.Running || indexing.HasWork
            || !isOnAcPower())
            return 0;

        if (!await reconfiguration.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return 0;
        try
        {
            using var runLock = AcquireRunLock();
            if (runLock is null)
                return 0;

            var repos = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            int refreshed = 0;
            foreach (var repo in repos)
            {
                if (repo is not SqliteIndexRepository sqliteRepo) continue;
                if (!await sqliteRepo.InspectLexBinIdleMaintenanceNeededAsync(cancellationToken).ConfigureAwait(false))
                    continue;
                if (await sqliteRepo.RefreshLexBinAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    AppLog.Info($"Idle maintenance refreshed .lexbin: {sqliteRepo.DatabasePath}.lexbin");
                    refreshed++;
                }
            }
            return refreshed;
        }
        finally
        {
            reconfiguration.Release();
        }
    }

    internal async Task<int> TryUpgradeLegacyVecBinsIdleAsync(CancellationToken cancellationToken = default)
    {
        if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || Volatile.Read(ref rebuildRunning) != 0
            || indexing.State != IndexingControlState.Running || indexing.HasWork)
            return 0;

        using var runLock = AcquireRunLock();
        if (runLock is null)
            return 0;

        var repos = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
        EmbeddingInfo? resolvedHostInfo = null;
        bool triedHostInfo = false;
        int upgraded = 0;

        foreach (var repo in repos)
        {
            if (repo is not SqliteIndexRepository sqliteRepo) continue;
            if (!sqliteRepo.TryInspectVecBin(out var hdr) || hdr.Version is not (1 or 2)) continue;

            var dbProfile = await sqliteRepo.GetMetaAsync("profile_id", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(dbProfile)) continue;
            var dbEmbInfo = await sqliteRepo.GetMetaAsync("embedding_info", cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(dbEmbInfo))
            {
                if (!triedHostInfo)
                {
                    triedHostInfo = true;
                    try
                    {
                        IEmbeddingService? service = null;
                        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            if (!disposed && stopping == 0)
                                service = GetEmbeddings();
                        }
                        finally { lifecycle.Release(); }

                        if (service is IHostEmbeddingService hostEmb && hostEmb.TryGetVerifiedIdentity(out var cached))
                            resolvedHostInfo = cached;
                        else if (service is IHostEmbeddingService hostStart)
                            resolvedHostInfo = await hostStart.GetOrStartInfoAsync(interactive: false, cancellationToken).ConfigureAwait(false);
                        else if (service is not null)
                            resolvedHostInfo = await service.GetInfoAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AppLog.Warn("Failed to resolve embedding_info during idle .vecbin v3 upgrade check.", ex);
                    }
                }

                if (resolvedHostInfo is { } hostInfo
                    && string.Equals(hostInfo.Model, "onnx-community/embeddinggemma-2-ONNX", StringComparison.Ordinal)
                    && (string.Equals(hostInfo.ProfileId, dbProfile, StringComparison.Ordinal)
                        || FilePolicy.IsCompatibleProfile(hostInfo.ProfileId, dbProfile)))
                {
                    _ = await sqliteRepo.BackfillEmbeddingInfoIfMissingAsync(hostInfo, cancellationToken).ConfigureAwait(false);
                }
            }

            if (await sqliteRepo.TryUpgradeVecBinToV3Async(cancellationToken).ConfigureAwait(false))
            {
                upgraded++;
                AppLog.Info($"Upgraded legacy .vecbin v{hdr.Version} to v3 MRL-256 ({hdr.Count} vectors): {sqliteRepo.DatabasePath}.vecbin");
            }
        }
        return upgraded;
    }

    internal async Task<int> RunIdleBackfillTickAsync(int maxSegments = 128, CancellationToken cancellationToken = default)
    {
        if (stopping != 0 || Volatile.Read(ref migrationRunning) != 0 || indexing.State != IndexingControlState.Running
            || Volatile.Read(ref rebuildRunning) != 0 || backfillGate.CurrentCount == 0)
            return 0;
        var nowLocal = DateTime.Now;
        if (settings.IndexHoursOn && !BackgroundIndexCoordinator.IsScheduledTime(settings.IndexHours, nowLocal.Hour * 60 + nowLocal.Minute))
            return 0;
        if (background is not { } coord) return 0;

        var budgets = coord.BudgetController.ComputeBudgets();
        var backfillBudget = budgets.FirstOrDefault(b => b.Class == "Backfill");
        bool npuQuietAc = backfillBudget?.State == "active:npu-quiet";
        bool npuQuietBattery = backfillBudget?.State == "active:npu-quiet-battery";
        bool npuQuiet = npuQuietAc || npuQuietBattery;
        if (backfillBudget is not { InferenceConcurrency: > 0 }
            || (backfillBudget.State != "active" && !npuQuiet))
            return 0;

        var qStatus = await coord.GetIndexingQueueStatusAsync(cancellationToken).ConfigureAwait(false);
        long queuedBacklog = (long)qStatus.Pending + qStatus.Stabilizing + qStatus.Ready;
        bool fastFirstBacklog = !npuQuiet && settings.DeferComplexParse && queuedBacklog >= FilePolicy.BacklogDeferInlineThreshold;
        if (!fastFirstBacklog && (indexing.HasWork || queuedBacklog != 0 || qStatus.Running != 0))
            return 0;

        var stores = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
        bool hasPending = false;
        foreach (var store in stores)
        {
            if ((await store.ReadPendingEmbeddingSegmentsAsync(1, 0, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                hasPending = true;
                break;
            }
        }
        if (!hasPending) return 0;

        int effectiveMax = npuQuietBattery
            ? Math.Min(maxSegments, 64)
            : npuQuietAc
                ? Math.Max(maxSegments, 256)
                : (fastFirstBacklog ? Math.Max(maxSegments, 2048) : maxSegments);
        return await BackfillMissingEmbeddingsCoreAsync(effectiveMax, null, npuQuiet ? 64 : 256, npuQuiet, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs in-place embedding backfill for legacy text-only segments without re-parsing files from disk.
    /// Uses the active inference accelerator (DirectML GPU or NPU) to generate embeddings at maximum speed.
    /// </summary>
    public Task<int> BackfillMissingEmbeddingsAsync(
        int maxSegments = 0,
        IProgress<(int Processed, int Remaining)>? progress = null,
        CancellationToken cancellationToken = default) =>
        BackfillMissingEmbeddingsCoreAsync(maxSegments, progress, batchSize: 256, preferNpuQuiet: false, cancellationToken);

    private async Task<int> BackfillMissingEmbeddingsCoreAsync(
        int maxSegments,
        IProgress<(int Processed, int Remaining)>? progress,
        int batchSize,
        bool preferNpuQuiet,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        if (Volatile.Read(ref migrationRunning) != 0)
            throw new InvalidOperationException("Stop or wait for index migration before running vector backfill.");
        ArgumentOutOfRangeException.ThrowIfNegative(maxSegments);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
        batchSize = Math.Clamp(batchSize, 1, 256);
        int totalProcessed = 0;

        var backfillRunCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        try
        {
            await indexing.RunConcurrentAsync(async token =>
            {
                if (Volatile.Read(ref migrationRunning) != 0)
                    throw new InvalidOperationException("Stop or wait for index migration before running vector backfill.");
                await backfillGate.WaitAsync(token).ConfigureAwait(false);
                lock (backfillCancelSync)
                {
                    if (backfillPreemptions > 0)
                        backfillRunCts.Cancel();
                    activeBackfillCts = backfillRunCts;
                }
                backfillRunCts.Token.ThrowIfCancellationRequested();
                try
                {
                    var runToken = token;
                    runToken.ThrowIfCancellationRequested();

                using var runLock = AcquireRunLock()
                    ?? throw new IOException("Another WinSight process is currently indexing this data directory.");
                IIndexRepository[] stores;
                IEmbeddingService service;
                await lifecycle.WaitAsync(runToken).ConfigureAwait(false);
                try
                {
                    ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
                    stores = (await GetRepositoriesAsync(runToken).ConfigureAwait(false)).ToArray();
                    service = GetEmbeddings();
                }
                finally { lifecycle.Release(); }

                var info = service is IHostEmbeddingService client
                    ? await client.GetOrStartInfoAsync(interactive: false, runToken).ConfigureAwait(false)
                    : await service.GetInfoAsync(runToken).ConfigureAwait(false);
                if (info == null || !info.Capabilities.Contains("text", StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Embedding service is not available or does not support text.");
                progress?.Report((0, -1));

                foreach (var repo in stores)
                {
                    var currentProfile = await repo.GetMetaAsync("profile_id", runToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(currentProfile))
                    {
                        await repo.SetMetaAsync("profile_id", info.ProfileId, runToken).ConfigureAwait(false);
                        if (repo is SqliteIndexRepository srNew)
                            _ = await srNew.BackfillEmbeddingInfoIfMissingAsync(info, runToken).ConfigureAwait(false);
                    }
                    else if (!FilePolicy.IsCompatibleProfile(currentProfile, info.ProfileId))
                    {
                        throw new InvalidOperationException($"Active embedding profile '{info.ProfileId}' is incompatible with index profile '{currentProfile}'. Rebuild the index before backfilling vectors.");
                    }
                    else if (repo is SqliteIndexRepository srExisting)
                    {
                        _ = await srExisting.BackfillEmbeddingInfoIfMissingAsync(info, runToken).ConfigureAwait(false);
                    }
                }

                int batchesRun = 0;
                int failedItems = 0;
                int vectorsSinceVecBin = 0;
                int nextVecBinThreshold = 500_000;
                int vectorsSinceCheckpoint = 0;
                const int walCheckpointInterval = 32_768;
                int lastLoggedTotal = 0;
                int scheduledSegments = 0;
                long totalModelCalls = 0;
                var totalWatch = Stopwatch.StartNew();
                var heartbeatWatch = Stopwatch.StartNew();
                string? firstFailure = null;
                const int commitBatchSize = 2048;
                const int maxPromptCacheEntries = 32_768;
                var promptVecCache = new Dictionary<string, float[]>(StringComparer.Ordinal);
                var promptCacheOrder = new Queue<string>(maxPromptCacheEntries);
                var pendingUpdates = new List<SegmentVectorUpdate>(commitBatchSize);
                Task? inflightFlush = null;

                async Task TryRefreshVecBinAsync(IIndexRepository targetRepo, CancellationToken ct)
                {
                    if (targetRepo is not SqliteIndexRepository sqliteRepo) return;
                    try
                    {
                        if (await sqliteRepo.RefreshVecBinAsync(ct).ConfigureAwait(false))
                        {
                            Interlocked.Exchange(ref nextIdleVecBinRefreshAllowedUtcTicks, DateTimeOffset.UtcNow.Add(IdleVecBinRefreshCooldown).UtcTicks);
                            AppLog.Info($"Vector backfill refreshed .vecbin snapshot at {totalProcessed} vectors.");
                        }
                        else
                        {
                            Interlocked.Exchange(ref nextIdleVecBinRefreshAllowedUtcTicks, DateTimeOffset.UtcNow.Add(FailedVecBinRefreshBackoff).UtcTicks);
                            AppLog.Warn("Background .vecbin refresh did not swap snapshot (locked or concurrent write); deferring.");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Interlocked.Exchange(ref nextIdleVecBinRefreshAllowedUtcTicks, DateTimeOffset.UtcNow.Add(FailedVecBinRefreshBackoff).UtcTicks);
                        AppLog.Warn("Background .vecbin refresh skipped due to transient error.", ex);
                    }
                    vectorsSinceVecBin = 0;
                    nextVecBinThreshold = Math.Min(1_000_000, nextVecBinThreshold * 2);
                }

                async Task FlushSnapshotAsync(IIndexRepository targetRepo, List<SegmentVectorUpdate> snapshot, int batchSegmentCount, bool checkVecBin, CancellationToken ct)
                {
                    if (snapshot.Count == 0) return;
                    int saved = await targetRepo.SaveBackfilledVectorsAsync(snapshot, ct).ConfigureAwait(false);
                    if (saved > 0)
                    {
                        totalProcessed += saved;
                        vectorsSinceVecBin += saved;
                        vectorsSinceCheckpoint += saved;
                        progress?.Report((totalProcessed, batchSegmentCount));
                        if (vectorsSinceCheckpoint >= walCheckpointInterval && targetRepo is SqliteIndexRepository ckRepo)
                        {
                            vectorsSinceCheckpoint = 0;
                            try { await ckRepo.CheckpointWalAsync(truncate: false, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Warn("Periodic backfill WAL checkpoint skipped.", ex); }
                        }
                        if (totalProcessed - lastLoggedTotal >= 5000 || heartbeatWatch.Elapsed >= TimeSpan.FromMinutes(5))
                        {
                            double avgRate = totalProcessed / Math.Max(0.1, totalWatch.Elapsed.TotalSeconds);
                            double intervalRate = (totalProcessed - lastLoggedTotal) / Math.Max(0.1, heartbeatWatch.Elapsed.TotalSeconds);
                            AppLog.Info($"Vector backfill heartbeat: processed={totalProcessed}, interval_rate={intervalRate:F2} vec/s, avg_rate={avgRate:F2} vec/s, model_calls={totalModelCalls}");
                            lastLoggedTotal = totalProcessed;
                            heartbeatWatch.Restart();
                        }
                        if (checkVecBin && vectorsSinceVecBin >= nextVecBinThreshold)
                            await TryRefreshVecBinAsync(targetRepo, ct).ConfigureAwait(false);
                    }
                }

                async Task EnqueueFlushAsync(IIndexRepository targetRepo, int batchSegmentCount, bool waitForCompletion, CancellationToken ct)
                {
                    if (inflightFlush is not null)
                    {
                        await inflightFlush.ConfigureAwait(false);
                        inflightFlush = null;
                    }
                    if (pendingUpdates.Count == 0) return;
                    var snapshot = new List<SegmentVectorUpdate>(pendingUpdates);
                    pendingUpdates.Clear();
                    var task = FlushSnapshotAsync(targetRepo, snapshot, batchSegmentCount, checkVecBin: true, ct);
                    if (waitForCompletion)
                        await task.ConfigureAwait(false);
                    else
                        inflightFlush = task;
                }

                foreach (var repo in stores)
                {
                    long afterId = 0;
                    Task<IReadOnlyList<PendingEmbeddingSegment>>? prefetchTask = null;
                    bool repoCompletedNormally = false;
                    bool repoExhausted = false;
                    vectorsSinceVecBin = 0;
                    vectorsSinceCheckpoint = 0;
                    try
                    {
                        while (!runToken.IsCancellationRequested)
                        {
                            if (maxSegments > 0 && scheduledSegments >= maxSegments) break;
                            int defaultBatch = maxSegments == 0 && batchesRun == 0 ? 64 : 4096;
                            int remainingBudget = maxSegments > 0 ? maxSegments - scheduledSegments : defaultBatch;
                            int queryLimit = Math.Min(remainingBudget, defaultBatch);
                            if (queryLimit <= 0) break;

                            IReadOnlyList<PendingEmbeddingSegment> segments;
                            if (prefetchTask is not null)
                            {
                                segments = await prefetchTask.ConfigureAwait(false);
                                prefetchTask = null;
                            }
                            else
                            {
                                segments = await repo.ReadPendingEmbeddingSegmentsAsync(queryLimit, afterId, runToken).ConfigureAwait(false);
                            }
                            if (segments.Count == 0)
                            {
                                repoExhausted = true;
                                break;
                            }
                            // Advance cursor before grouping/length-sorting so keyset pagination never skips or loops.
                            afterId = segments[^1].Id;
                            if (batchesRun == 0)
                            {
                                progress?.Report((totalProcessed, segments.Count));
                            }
                            batchesRun++;

                            if (segments.Count == queryLimit)
                            {
                                int nextRemaining = maxSegments > 0 ? Math.Max(0, maxSegments - scheduledSegments - segments.Count) : 4096;
                                int nextLimit = Math.Min(nextRemaining, 4096);
                                if (nextLimit > 0)
                                    prefetchTask = repo.ReadPendingEmbeddingSegmentsAsync(nextLimit, afterId, runToken);
                            }

                            var groups = BackfillCoalescer.BuildGroups(segments);
                            foreach (var chunk in groups.Chunk(batchSize))
                            {
                                runToken.ThrowIfCancellationRequested();

                                // Exact-prompt dedup across & within chunks: resolve cached or repeated prompts without extra inference IPC.
                                var cachedOrDedupResults = new float[]?[chunk.Length];
                                var uniqueInputs = new List<EmbeddingInput>(chunk.Length);
                                var uniquePromptToSlot = new Dictionary<string, int>(chunk.Length, StringComparer.Ordinal);
                                var chunkToUniqueSlot = new int[chunk.Length];
                                for (int cIdx = 0; cIdx < chunk.Length; cIdx++)
                                {
                                    string prompt = chunk[cIdx].Prompt;
                                    if (promptVecCache.TryGetValue(prompt, out var hitVec))
                                    {
                                        cachedOrDedupResults[cIdx] = hitVec;
                                        chunkToUniqueSlot[cIdx] = -1;
                                    }
                                    else if (uniquePromptToSlot.TryGetValue(prompt, out int slot))
                                    {
                                        chunkToUniqueSlot[cIdx] = slot;
                                    }
                                    else
                                    {
                                        slot = uniqueInputs.Count;
                                        uniquePromptToSlot[prompt] = slot;
                                        uniqueInputs.Add(new EmbeddingInput("text", prompt));
                                        chunkToUniqueSlot[cIdx] = slot;
                                    }
                                }

                                IReadOnlyList<EmbeddingResult> results = Array.Empty<EmbeddingResult>();
                                if (uniqueInputs.Count > 0)
                                {
                                    // Yield briefly only when a new-file indexing run is actively waiting to enter workGate.
                                    if (Volatile.Read(ref activeNewFileIndexWaiting) > 0)
                                    {
                                        for (int y = 0; y < 2 && Volatile.Read(ref activeNewFileIndexWaiting) > 0; y++)
                                        {
                                            await Task.Delay(25, runToken).ConfigureAwait(false);
                                        }
                                    }

                                    var inputsArray = uniqueInputs.ToArray();
                                    const int maxPreemptRetries = 3;
                                    int preemptRetries = 0;
                                    while (true)
                                    {
                                        runToken.ThrowIfCancellationRequested();
                                        var preemptToken = preemptRetries < maxPreemptRetries
                                            ? (background?.BudgetController.BackfillInferenceToken ?? CancellationToken.None)
                                            : CancellationToken.None;
                                        try
                                        {
                                            if (service is InferenceHostClient hostClient)
                                            {
                                                results = await hostClient.EmbedAsync(inputsArray, runToken, preemptToken, maxTextBatch: batchSize, preferNpuQuiet: preferNpuQuiet).ConfigureAwait(false);
                                            }
                                            else
                                            {
                                                using var embedCts = CancellationTokenSource.CreateLinkedTokenSource(runToken, preemptToken);
                                                results = await service.EmbedAsync(inputsArray, embedCts.Token).ConfigureAwait(false);
                                            }
                                            break;
                                        }
                                        catch (OperationCanceledException) when (!runToken.IsCancellationRequested && preemptToken.IsCancellationRequested)
                                        {
                                            preemptRetries++;
                                            AppLog.Info("Backfill chunk yielded to interactive search query; resuming after brief backoff.");
                                            await Task.Delay(100, runToken).ConfigureAwait(false);
                                        }
                                    }
                                    if (results.Count != inputsArray.Length)
                                        throw new InvalidDataException($"Embedding service returned {results.Count} results for {inputsArray.Length} inputs.");
                                    totalModelCalls += inputsArray.Length;
                                }

                                int batchOk = 0;
                                for (int i = 0; i < chunk.Length; i++)
                                {
                                    float[]? vec = cachedOrDedupResults[i];
                                    string? itemErr = null;
                                    if (vec is null)
                                    {
                                        int uSlot = chunkToUniqueSlot[i];
                                        var res = results[uSlot];
                                        itemErr = res.Error;
                                        if (itemErr is null && res.Vector is { } freshVec)
                                        {
                                            vec = freshVec;
                                            if (!promptVecCache.ContainsKey(chunk[i].Prompt))
                                            {
                                                if (promptVecCache.Count >= maxPromptCacheEntries && promptCacheOrder.TryDequeue(out var oldestPrompt))
                                                    promptVecCache.Remove(oldestPrompt);
                                                promptVecCache[chunk[i].Prompt] = freshVec;
                                                promptCacheOrder.Enqueue(chunk[i].Prompt);
                                            }
                                        }
                                    }
                                    if (itemErr is null && vec is not null)
                                    {
                                        foreach (var seg in chunk[i].Segments)
                                        {
                                            pendingUpdates.Add(new SegmentVectorUpdate(seg.Id, seg.FileId, vec));
                                            scheduledSegments++;
                                            batchOk++;
                                        }
                                    }
                                    else
                                    {
                                        foreach (var seg in chunk[i].Segments)
                                        {
                                            failedItems++;
                                            firstFailure ??= itemErr ?? "Embedding vector is missing.";
                                            AppLog.Warn($"Vector backfill failed for segment {seg.Id}: {itemErr ?? "empty vector"}");
                                        }
                                    }
                                }

                                if (batchOk == 0 && pendingUpdates.Count == 0 && inflightFlush is null && failedItems > 0)
                                {
                                    throw new InvalidOperationException($"Embedding backfill failed ({failedItems} segment(s)): {firstFailure}");
                                }

                                if (pendingUpdates.Count >= commitBatchSize || (maxSegments > 0 && scheduledSegments >= maxSegments))
                                {
                                    await EnqueueFlushAsync(repo, segments.Count, waitForCompletion: false, runToken).ConfigureAwait(false);
                                }
                            }
                            await EnqueueFlushAsync(repo, segments.Count, waitForCompletion: maxSegments > 0, runToken).ConfigureAwait(false);
                            repoCompletedNormally = !runToken.IsCancellationRequested;
                        }
                    }
                    finally
                    {
                        if (prefetchTask is not null)
                        {
                            try { await prefetchTask.ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { }
                            prefetchTask = null;
                        }
                        if (inflightFlush is not null)
                        {
                            try { await inflightFlush.ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Warn("Backfill inflight flush failed.", ex); }
                            inflightFlush = null;
                        }
                        if (pendingUpdates.Count > 0)
                        {
                            try { await EnqueueFlushAsync(repo, pendingUpdates.Count, waitForCompletion: true, CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Warn("Backfill trailing flush failed.", ex); }
                        }
                        bool isFullBackfillRun = maxSegments == 0;
                        bool idleRefreshAllowed = DateTimeOffset.UtcNow.UtcTicks >= Interlocked.Read(ref nextIdleVecBinRefreshAllowedUtcTicks);
                        bool needsInitialVecBin = repo is SqliteIndexRepository srCheck
                            && !string.IsNullOrEmpty(srCheck.DatabasePath)
                            && !File.Exists(srCheck.DatabasePath + ".vecbin");
                        bool missingDeltaForTrailing = vectorsSinceVecBin > 0
                            && (isFullBackfillRun || (repoExhausted && idleRefreshAllowed))
                            && repoCompletedNormally
                            && repo is SqliteIndexRepository srDelta
                            && !string.IsNullOrEmpty(srDelta.DatabasePath)
                            && !File.Exists(srDelta.DatabasePath + ".vecbin.delta");
                        if ((needsInitialVecBin && vectorsSinceVecBin > 0 && (isFullBackfillRun || idleRefreshAllowed))
                            || missingDeltaForTrailing
                            || (repoCompletedNormally && vectorsSinceVecBin >= 250_000))
                        {
                            try { await TryRefreshVecBinAsync(repo, CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OperationCanceledException) { AppLog.Warn("Backfill trailing .vecbin refresh failed.", ex); }
                        }
                        if (repo is SqliteIndexRepository srFinal && totalProcessed > 0)
                        {
                            try { await srFinal.CheckpointWalAsync(truncate: true, CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Warn("Backfill trailing WAL checkpoint skipped.", ex); }
                        }
                    }
                }

                runToken.ThrowIfCancellationRequested();

                if (failedItems > 0)
                {
                    throw new InvalidOperationException($"Vector backfill finished with {failedItems} failed segment(s): {firstFailure}");
                }
            }
            finally
            {
                backfillGate.Release();
            }
        }, backfillRunCts.Token).ConfigureAwait(false);

        return totalProcessed;
        }
        finally
        {
            lock (backfillCancelSync)
            {
                if (ReferenceEquals(activeBackfillCts, backfillRunCts))
                    activeBackfillCts = null;
            }
            backfillRunCts.Dispose();
        }
    }

    public async Task<StorageMetrics?> GetStorageMetricsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        var dbPath = Path.Combine(IndexDirectory, "index.sqlite");
        long dbBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        var repo = (await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false))[0];
        long totalSegs = 0, embeddedSegs = 0;
        if (repo is SqliteIndexRepository sqliteRepo)
        {
            (totalSegs, embeddedSegs) = await sqliteRepo.GetSegmentVectorCountsAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            embeddedSegs = await repo.CountVectorsAsync(cancellationToken).ConfigureAwait(false);
            totalSegs = embeddedSegs;
        }

        string cacheDir = Path.Combine(dataDirectory, "source-preview", "cache");
        long cacheBytes = 0;
        int cacheFiles = 0;
        if (Directory.Exists(cacheDir))
        {
            foreach (var f in new DirectoryInfo(cacheDir).EnumerateFiles("*.png"))
            {
                cacheFiles++;
                cacheBytes += f.Length;
            }
        }
        return new StorageMetrics(dbBytes, totalSegs, embeddedSegs, cacheBytes, cacheFiles);
    }

    public Task<int> RunVectorBackfillAsync(int maxSegments = 0, IProgress<(int Processed, int Remaining)>? progress = null, CancellationToken cancellationToken = default) =>
        BackfillMissingEmbeddingsAsync(maxSegments, progress, cancellationToken);

    public Task<int> ClearPreviewCacheAsync(CancellationToken cancellationToken = default)
    {
        RasterLruCache.Clear();
        string cacheDir = Path.Combine(dataDirectory, "source-preview", "cache");
        int deleted = 0;
        if (Directory.Exists(cacheDir))
        {
            foreach (var file in Directory.EnumerateFiles(cacheDir, "*.png"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { File.Delete(file); deleted++; } catch { }
            }
        }
        return Task.FromResult(deleted);
    }

    public async Task<int> CompactDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(stopping != 0, this);
            if (Volatile.Read(ref migrationRunning) != 0)
                throw new InvalidOperationException("Stop or wait for index migration before compacting the database.");
            using var runLock = AcquireRunLock()
                ?? throw new IOException("Another WinSight process is currently indexing this data directory.");
            var repos = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            int reclaimed = 0;
            foreach (var repo in repos)
            {
                if (repo is SqliteIndexRepository sqliteRepo)
                    reclaimed += await sqliteRepo.CompactStorageAsync(50000, cancellationToken).ConfigureAwait(false);
            }
            return reclaimed;
        }
        finally { reconfiguration.Release(); }
    }

    public async Task<IReadOnlyList<DatabaseMaintenanceReport>> MaintainDatabasesAsync(
        bool upgradeVecBinSq4 = true,
        bool fullVacuum = true,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(stopping != 0, this);
            if (Volatile.Read(ref migrationRunning) != 0)
                throw new InvalidOperationException("Stop or wait for index migration before maintaining databases.");
            using var runLock = AcquireRunLock()
                ?? throw new IOException("Another WinSight process is currently indexing this data directory.");
            var repos = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            var reports = new List<DatabaseMaintenanceReport>(repos.Count);
            foreach (var repo in repos)
            {
                if (repo is SqliteIndexRepository sqliteRepo)
                {
                    var st = await sqliteRepo.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                    if (st.Files == 0) continue;
                    onProgress?.Invoke($"Maintaining database: {sqliteRepo.DatabasePath} ({st.Files:N0} files)...");
                    var report = await sqliteRepo.MaintainAndUpgradeStorageAsync(upgradeVecBinSq4, fullVacuum, onProgress, cancellationToken).ConfigureAwait(false);
                    reports.Add(report);
                }
            }
            return reports;
        }
        finally { reconfiguration.Release(); }
    }

    internal sealed record LexBinSidecarRefreshResult(
        string DatabasePath,
        bool Built,
        long LexBinBytes,
        long MetaBinBytes,
        int MetaVersion,
        long LexEpoch,
        double ElapsedMs);

    internal async Task<IReadOnlyList<LexBinSidecarRefreshResult>> RefreshLexBinSidecarsAsync(
        int minDf = LexBinIndex.DefaultMinDf,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        await reconfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(stopping != 0, this);
            if (Volatile.Read(ref migrationRunning) != 0)
                throw new InvalidOperationException("Stop or wait for index migration before maintaining databases.");
            using var runLock = AcquireRunLock()
                ?? throw new IOException("Another WinSight process is currently indexing this data directory.");
            var repos = await GetRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            var results = new List<LexBinSidecarRefreshResult>(repos.Count);
            foreach (var repo in repos)
            {
                if (repo is not SqliteIndexRepository sqliteRepo) continue;
                await sqliteRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
                var st = await sqliteRepo.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                if (st.Files == 0) continue;
                onProgress?.Invoke($"Refreshing .lexbin + .metabin (minDf={minDf}): {sqliteRepo.DatabasePath} ({st.Files:N0} files)...");
                var sw = Stopwatch.StartNew();
                bool built = await sqliteRepo.RefreshLexBinAsync(minDf: minDf, cancellationToken: cancellationToken).ConfigureAwait(false);
                sw.Stop();
                string lexPath = sqliteRepo.DatabasePath + ".lexbin";
                string metaPath = sqliteRepo.DatabasePath + ".metabin";
                long lexBytes = File.Exists(lexPath) ? new FileInfo(lexPath).Length : 0L;
                long metaBytes = File.Exists(metaPath) ? new FileInfo(metaPath).Length : 0L;
                int metaVersion = 0;
                long metaEpoch = 0;
                if (SegmentMetaMmap.TryOpen(metaPath, out var openedMeta) && openedMeta is not null)
                {
                    using (openedMeta)
                    {
                        metaVersion = openedMeta.FormatVersion;
                        metaEpoch = openedMeta.LexEpoch;
                    }
                }
                results.Add(new LexBinSidecarRefreshResult(
                    sqliteRepo.DatabasePath,
                    built,
                    lexBytes,
                    metaBytes,
                    metaVersion,
                    metaEpoch,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 1)));
            }
            return results;
        }
        finally { reconfiguration.Release(); }
    }

    internal async Task<(bool Built, int TermCount, long FileBytes, double ElapsedMs)> ExportMainLexBinAsync(
        string targetPath,
        int minDf = LexBinIndex.DefaultMinDf,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        var docRepo = await GetRepositoryAsync(code: false, cancellationToken).ConfigureAwait(false);
        if (docRepo is SqliteIndexRepository sqliteRepo)
            return await sqliteRepo.ExportLexBinAsync(targetPath, minDf, cancellationToken).ConfigureAwait(false);
        return (false, 0, 0, 0);
    }

    public async Task<int> CountFolderFilesAsync(string root, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(root)) return 0;
        return await CountIndexedFilesAsync(root, cancellationToken).ConfigureAwait(false);
    }
}


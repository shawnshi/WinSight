using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Storage;

// Queue-semantics tests that actually run. They use a real SQLite repository and real files in a sandbox
// directory, with shortened quiet/max-wait windows so the real code paths execute quickly.
internal static class IncrementalQueueBehaviourTests
{
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        static string Sandbox(string root)
        {
            // Short names keep the SQLite path well inside the legacy MAX_PATH limit of the fixture root.
            var path = Path.Combine(root, "s" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(path);
            return path;
        }

        await test("S1-Q1 temporary names never enter the queue", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q1.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();

            foreach (var name in new[] { "draft.tmp", "part.part", "big.crdownload", "~$locked.docx" })
            {
                var path = Path.Combine(sandbox, name);
                await File.WriteAllTextAsync(path, "x");
                await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Created);
                Require(await repo.GetTaskAsync(path) is null, name + " must not be queued.");
            }
            var real = Path.Combine(sandbox, "real.txt");
            await File.WriteAllTextAsync(real, "x");
            await queue.EnqueueEventAsync(real, sandbox, false, WatcherChangeTypes.Created);
            Require(await repo.GetTaskAsync(real) is not null, "Ordinary file must be queued.");
        });

        await test("S1-Q2 repeated events coalesce onto one task and keep the first sighting", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q2.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();
            var path = Path.Combine(sandbox, "coalesce.txt");
            await File.WriteAllTextAsync(path, "one");
            await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Created);
            var first = await repo.GetTaskAsync(path);
            await Task.Delay(120);
            await File.WriteAllTextAsync(path, "two");
            await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Changed);
            await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Changed);
            var coalesced = await repo.GetTaskAsync(path);
            Require(coalesced is not null, "Repeated events must leave one task for the path.");
            Require(coalesced!.SeenUtc == first!.SeenUtc, "Coalescing must keep the first sighting time.");
            Require(coalesced.Kind is "Update" or "Add", "Coalesced task must stay an add/update.");
            Require((await repo.GetTaskCountsAsync()).Values.Sum() == 1, "Exactly one task row may exist after coalescing.");
        });

        await test("S1-Q3 rename with a live target is a move carrying the old path", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q3.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();
            var oldPath = Path.Combine(sandbox, "before.txt");
            var newPath = Path.Combine(sandbox, "after.txt");
            await File.WriteAllTextAsync(newPath, "moved");
            await queue.EnqueueEventAsync(newPath, sandbox, false, WatcherChangeTypes.Renamed, oldPath);
            var task = await repo.GetTaskAsync(newPath);
            Require(task is not null, "Rename must queue the destination.");
            Require(task!.Kind == "Move", "Rename with a live target must be a Move.");
            Require(string.Equals(task.Tombstone, FilePolicy.Normalize(oldPath), StringComparison.OrdinalIgnoreCase), "Move must carry the tombstone.");
        });

        await test("S1-Q4 rename without a target becomes delete plus add", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q4.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();
            var oldPath = Path.Combine(sandbox, "gone.txt");
            var newPath = Path.Combine(sandbox, "never.txt");
            await queue.EnqueueEventAsync(newPath, sandbox, false, WatcherChangeTypes.Renamed, oldPath);
            var deletion = await repo.GetTaskAsync(oldPath);
            var addition = await repo.GetTaskAsync(newPath);
            Require(deletion is not null && deletion.Kind == "Delete", "Missing rename target must delete the old path.");
            Require(addition is not null && addition.Kind == "Add", "Missing rename target must add the new path.");
        });

        await test("S1-Q5 watcher overflow is counted and reconciled by diff, not by re-extract", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q5.sqlite"));
            await repo.InitializeAsync();
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            var extracted = 0;
            await using var queue = new IncrementalIndexQueue(repo,
                indexPaths: (roots, paths, code, token) => { Interlocked.Add(ref extracted, paths.Count); return Task.CompletedTask; },
                quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();

            // One file already indexed with matching size/mtime, one brand new file.
            var known = Path.Combine(sandbox, "known.txt");
            await File.WriteAllTextAsync(known, "known");
            var info = new FileInfo(known);
            await repo.UpsertFileAsync(new IndexedFile(0, FilePolicy.Normalize(known), "doc", info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0,
                "done", null, null, [new IndexSegment("chunk", "text", 1, null, "known", null)]));
            var fresh = Path.Combine(sandbox, "fresh.txt");
            await File.WriteAllTextAsync(fresh, "fresh");

            queue.OnWatcherError(sandbox, new InternalBufferOverflowException());
            Require(queue.WatcherOverflows == 1, "Overflow must be counted.");

            await queue.ReconcileRootAsync(sandbox, false);
            var freshTask = await repo.GetTaskAsync(fresh);
            var knownTask = await repo.GetTaskAsync(known);
            Require(freshTask is not null && freshTask.Reason == "reconcile_backfill", "New file must be queued by reconciliation.");
            Require(knownTask is null, "A file whose size and mtime already match the index must not be re-queued.");
        });
        await test("S1-Q6 settling waits for quiet, then requires a stable second sample", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q6.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(400), maxWait: TimeSpan.FromSeconds(5));
            await queue.InitializeAsync();
            var path = Path.Combine(sandbox, "settling.txt");
            await File.WriteAllTextAsync(path, "settled");
            await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Created);

            var task = await repo.GetTaskAsync(path);
            Require(task is not null && task.State == "Stabilizing", "A fresh event must start in Stabilizing.");
            Require(!await queue.CheckStabilizationAsync(task!), "A task inside its quiet window must not be released early.");

            await Task.Delay(450);
            task = await repo.GetTaskAsync(path);
            Require(await queue.CheckStabilizationAsync(task!), "A quiet, stable file must be released.");
            var ready = await repo.GetTaskAsync(path);
            Require(ready!.State == "Ready" && ready.Reason is null, "Released task must be Ready without a caveat.");
        });

        await test("S1-Q7 continuous writes are still released at the maximum wait", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q7.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(200), maxWait: TimeSpan.FromMilliseconds(700));
            await queue.InitializeAsync();
            var path = Path.Combine(sandbox, "growing.log");
            await File.WriteAllTextAsync(path, "0");
            await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Created);

            // A real writer keeps touching the file during the whole sampling window, otherwise the
            // stability gate would legitimately release the task instead of running into the max wait.
            using var writing = new CancellationTokenSource();
            var writer = Task.Run(async () =>
            {
                while (!writing.IsCancellationRequested)
                {
                    try { await File.AppendAllTextAsync(path, new string('x', 64), writing.Token); }
                    catch (OperationCanceledException) { return; }
                    catch (IOException) { }
                    await Task.Delay(40, CancellationToken.None);
                }
            });

            var deadline = DateTime.UtcNow.AddSeconds(4);
            var released = false;
            try
            {
                while (DateTime.UtcNow < deadline && !released)
                {
                    var task = await repo.GetTaskAsync(path);
                    if (task is null) break;
                    released = await queue.CheckStabilizationAsync(task);
                }
            }
            finally
            {
                await writing.CancelAsync();
                await writer;
            }
            Require(released, "Continuous writes must not defer past the maximum wait.");
            var settled = await repo.GetTaskAsync(path);
            Require(settled!.State == "Ready" && settled.Reason == "still-changing", "Maximum-wait release must be marked still-changing, saw state=" + settled.State + " reason=" + (settled.Reason ?? "<null>") + " attempts=" + settled.Attempts);
        });

        await test("S1-Q8 an exclusively held file backs off and is released after the handle closes", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q8.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(5));
            await queue.InitializeAsync();
            var path = Path.Combine(sandbox, "locked.txt");
            await File.WriteAllTextAsync(path, "locked");
            await queue.EnqueueEventAsync(path, sandbox, false, WatcherChangeTypes.Created);
            await Task.Delay(80);

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var task = await repo.GetTaskAsync(path);
                Require(!await queue.CheckStabilizationAsync(task!), "A held file must not be released.");
                var waiting = await repo.GetTaskAsync(path);
                Require(waiting!.State == "Stabilizing" && waiting.Reason == "locked" && waiting.Attempts == 1, "A sharing violation must record one locked attempt and back off.");
                Require(waiting.DueUtc > DateTimeOffset.UtcNow, "The retry must be scheduled in the future.");
            }

            await Task.Delay(600);
            var retry = await repo.GetTaskAsync(path);
            Require(await queue.CheckStabilizationAsync(retry!), "After the handle closes the task must be released.");
            Require((await repo.GetTaskAsync(path))!.State == "Ready", "Released task must be Ready.");
        });

        await test("S1-Q9 exceeding the retry budget defers the task instead of spinning", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "q9.sqlite"));
            await repo.InitializeAsync();
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(50), maxWait: TimeSpan.FromSeconds(5));
            await queue.InitializeAsync();
            var path = Path.Combine(sandbox, "stuck.txt");
            await File.WriteAllTextAsync(path, "stuck");
            await repo.EnqueueIndexTaskAsync(new IndexTask(FilePolicy.Normalize(path), sandbox, false, "Update", null, "Stabilizing", 5, DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(-1)));

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var task = await repo.GetTaskAsync(path);
                Require(!await queue.CheckStabilizationAsync(task!), "A sixth violation must not be retried again.");
            }
            var deferred = await repo.GetTaskAsync(path);
            Require(deferred!.State == "Deferred" && deferred.Reason == "locked" && deferred.Attempts == 6, "The budget must end in Deferred(locked).");
        });

        await test("S1-P1-TOMBSTONE-FAILED-RETRY deletes move tombstone under indexPaths, retries due Failed tasks below max, and advances embedding backfill cursor", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "p1.sqlite"));
            await repo.InitializeAsync();
            var processedPaths = new List<string>();
            await using var queue = new IncrementalIndexQueue(
                repo,
                indexPaths: (roots, paths, code, token) =>
                {
                    processedPaths.AddRange(paths);
                    return Task.CompletedTask;
                },
                quietPeriod: TimeSpan.FromMilliseconds(20),
                maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();

            var oldPath = Path.Combine(sandbox, "oldname.txt");
            var newPath = Path.Combine(sandbox, "newname.txt");
            var normOld = FilePolicy.Normalize(oldPath);
            var normNew = FilePolicy.Normalize(newPath);
            await File.WriteAllTextAsync(oldPath, "payload");
            await repo.UpsertFileAsync(new IndexedFile(0, normOld, "doc", 7, 1, "done", null, null,
                [new IndexSegment("chunk", "none", 1, null, "payload", null), new IndexSegment("chunk", "none", 2, null, "second", null)]));

            File.Move(oldPath, newPath);
            await queue.EnqueueEventAsync(newPath, sandbox, false, WatcherChangeTypes.Renamed, oldPath: oldPath);
            await Task.Delay(50);
            Require(await queue.ProcessReadyTasksAsync(10) >= 1, "Move task should process once stabilized.");
            Require(processedPaths.Contains(normNew, StringComparer.OrdinalIgnoreCase), "indexPaths should receive the moved destination path.");
            Require(await repo.GetFileAsync(normOld) is null, "Old tombstone file entry must be removed from files table when indexPaths handles Move.");
            Require(await repo.GetTaskAsync(normOld) is null && await repo.GetTaskAsync(normNew) is null, "Move tasks must be acked.");

            var retryPath = FilePolicy.Normalize(Path.Combine(sandbox, "failed-retryable.txt"));
            var terminalPath = FilePolicy.Normalize(Path.Combine(sandbox, "failed-terminal.txt"));
            await File.WriteAllTextAsync(retryPath, "retry me");
            var past = DateTimeOffset.UtcNow.AddSeconds(-5);
            await repo.EnqueueIndexTaskAsync(new IndexTask(retryPath, sandbox, false, "Update", null, "Failed", 1, past, past, "transient"));
            await repo.EnqueueIndexTaskAsync(new IndexTask(terminalPath, sandbox, false, "Update", null, "Failed", 8, past, past, "terminal"));

            var due = await repo.ReadDueTasksAsync(10);
            Require(due.Any(t => t.Path == retryPath), "Due Failed task with attempts < 8 must be read for retry.");
            Require(!due.Any(t => t.Path == terminalPath), "Terminal Failed task with attempts >= 8 must not be read as due.");

            Require(await queue.ProcessReadyTasksAsync(10) == 1, "Retryable Failed task should be retried once due.");
            Require(await repo.GetTaskAsync(retryPath) is null, "Recovered Failed task must be acked.");
            var stillTerminal = await repo.GetTaskAsync(terminalPath);
            Require(stillTerminal is not null && stillTerminal.State == "Failed" && stillTerminal.Attempts == 8, "Terminal Failed task must remain Failed.");
            Require(await repo.CountRetryableFailedTasksAsync() == 0, "Retryable Failed count must be 0 when only Attempts == 8 Failed remains.");
            await File.WriteAllTextAsync(terminalPath, "terminal content");
            await queue.ReconcileRootAsync(sandbox, false, force: true);
            stillTerminal = await repo.GetTaskAsync(terminalPath);
            Require(stillTerminal is not null && stillTerminal.State == "Failed" && stillTerminal.Attempts == 8, "ReconcileRootAsync must preserve State == Failed && Attempts == 8.");

            await repo.UpsertFileAsync(new IndexedFile(0, normNew, "doc", 7, 1, "partial", null, null,
                [new IndexSegment("chunk", "none", 1, null, "alpha", null), new IndexSegment("chunk", "none", 2, null, "beta", null)]));
            var page1 = await repo.ReadPendingEmbeddingSegmentsAsync(1, 0);
            Require(page1.Count == 1, "First cursor page must return 1 pending segment.");
            var page2 = await repo.ReadPendingEmbeddingSegmentsAsync(1, page1[^1].Id);
            Require(page2.Count == 1 && page2[0].Id > page1[0].Id, "Cursor page 2 must strictly advance past page 1 id.");
            var page3 = await repo.ReadPendingEmbeddingSegmentsAsync(1, page2[^1].Id);
            Require(page3.Count == 0, "Cursor page 3 must terminate cleanly when past all pending segments.");
        });

        await test("S1-P1-SCHED-BATCH-STABILIZE-AND-PRUNE 20 concurrent new files settle in one 300ms batch, reset Attempts on lock recovery, and cap burst maps", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "sched.sqlite"));
            await repo.InitializeAsync();
            var indexedBatches = new List<string>();
            string? throwForPath = null;
            await using var queue = new IncrementalIndexQueue(
                repo,
                indexPaths: (roots, paths, code, token) =>
                {
                    if (throwForPath is not null && paths.Any(p => string.Equals(p, throwForPath, StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("simulated transient parse failure");
                    lock (indexedBatches) indexedBatches.AddRange(paths);
                    return Task.CompletedTask;
                },
                quietPeriod: TimeSpan.FromMilliseconds(20),
                maxWait: TimeSpan.FromSeconds(10));
            await queue.InitializeAsync();

            var files = new List<string>(20);
            var pastDue = DateTimeOffset.UtcNow.AddSeconds(-1);
            for (int i = 0; i < 20; i++)
            {
                var p = Path.Combine(sandbox, $"batch-{i:D2}.txt");
                await File.WriteAllTextAsync(p, $"payload-{i}");
                files.Add(FilePolicy.Normalize(p));
                await repo.EnqueueIndexTaskAsync(new IndexTask(files[i], sandbox, false, "Add", null, "Stabilizing", 0, pastDue, DateTimeOffset.UtcNow));
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var processed = await queue.ProcessReadyTasksAsync(50, batchSize: 16);
            sw.Stop();

            Require(processed == 20, $"Expected 20 processed files, got {processed}.");
            Require(indexedBatches.Count == 20, $"Expected 20 delivered paths, got {indexedBatches.Count}.");
            Require(sw.ElapsedMilliseconds < 2500, $"Batch stabilization should share one ~300ms delay (took {sw.ElapsedMilliseconds}ms, serial would be >6000ms).");

            // BLOCKER-5 regression: task with Attempts=4, Reason='locked' that stabilizes cleanly must reset in-memory Attempts=0
            // so a subsequent single extraction error transitions to Failed(Attempts=1), NOT premature terminal Attempts=8.
            var recovered = Path.Combine(sandbox, "recovered-after-lock.txt");
            await File.WriteAllTextAsync(recovered, "recovered");
            var normRecovered = FilePolicy.Normalize(recovered);
            await repo.EnqueueIndexTaskAsync(new IndexTask(normRecovered, sandbox, false, "Update", null, "Stabilizing", 4, pastDue, DateTimeOffset.UtcNow, "locked"));
            throwForPath = normRecovered;
            await queue.ProcessReadyTasksAsync(10, batchSize: 1);
            throwForPath = null;
            var afterFail = await repo.GetTaskAsync(normRecovered);
            Require(afterFail is not null && afterFail.State == "Failed" && afterFail.Attempts == 1,
                $"Expected Failed(Attempts=1) after lock-recovery stabilization reset, got State={afterFail?.State}, Attempts={afterFail?.Attempts}.");

            // Verify expired pendingDeletes (>2s) are pruned on subsequent Created event.
            var staleDelete = Path.Combine(sandbox, "stale-deleted.txt");
            await queue.EnqueueEventAsync(staleDelete, sandbox, false, WatcherChangeTypes.Deleted);
            var pendingDeletesField = typeof(IncrementalIndexQueue).GetField("pendingDeletes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var pendingDeletesMap = pendingDeletesField.GetValue(queue)!;
            var countProp = pendingDeletesMap.GetType().GetProperty("Count")!;
            Require((int)countProp.GetValue(pendingDeletesMap)! >= 1, "Deleted event should enter pendingDeletes.");

            await Task.Delay(2100);
            var triggerCreate = Path.Combine(sandbox, "trigger-prune.txt");
            await File.WriteAllTextAsync(triggerCreate, "new");
            await queue.EnqueueEventAsync(triggerCreate, sandbox, false, WatcherChangeTypes.Created);
            Require((int)countProp.GetValue(pendingDeletesMap)! == 0, "Expired pendingDeletes entry should be pruned on subsequent Created event.");

            // MAJOR-6 regression: rapid <5s delete burst must be bounded by MaxTransientEntries (<= 1024).
            for (int i = 0; i < 1100; i++)
            {
                await queue.EnqueueEventAsync(Path.Combine(sandbox, $"burst-del-{i}.txt"), sandbox, false, WatcherChangeTypes.Deleted);
            }
            int burstCount = (int)countProp.GetValue(pendingDeletesMap)!;
            Require(burstCount <= 1024, $"Expected burst pendingDeletes capped <= 1024, got {burstCount}.");
        });

        await test("S1-P2-DETERMINISTIC-FAILURE-AND-LEGACY-SNAPSHOT reconcile skips unchanged deterministic failures, retries on change, and upgrades legacy Office snapshots", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "detfail.sqlite"));
            await repo.InitializeAsync();
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await using var queue = new IncrementalIndexQueue(repo, quietPeriod: TimeSpan.FromMilliseconds(20), maxWait: TimeSpan.FromSeconds(2));
            await queue.InitializeAsync();

            var deniedPath = Path.Combine(sandbox, "denied.pdf");
            await File.WriteAllTextAsync(deniedPath, "locked");
            var deniedInfo = new FileInfo(deniedPath);
            var deniedMtime = new DateTimeOffset(deniedInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;
            var normDenied = FilePolicy.Normalize(deniedPath);
            await repo.UpsertFileAsync(new IndexedFile(0, normDenied, "pdf", deniedInfo.Length, deniedMtime,
                "failed", "IOException: Cannot open safe path (5): " + normDenied, null, []));

            var legacyDocPath = Path.Combine(sandbox, "legacy.doc");
            await File.WriteAllTextAsync(legacyDocPath, "legacy");
            var legacyInfo = new FileInfo(legacyDocPath);
            var legacyMtime = new DateTimeOffset(legacyInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;
            var normLegacy = FilePolicy.Normalize(legacyDocPath);
            await repo.UpsertFileAsync(new IndexedFile(0, normLegacy, "doc", legacyInfo.Length, legacyMtime,
                "done", null, "{\"title\":\"legacy\"}", [new IndexSegment("chunk", "none", 1, null, "legacy", null)]));

            await queue.ReconcileRootAsync(sandbox, false, force: true);
            Require(await repo.GetTaskAsync(normDenied) is null, "Unchanged deterministic Error 5 failure must not be re-enqueued on reconcile.");
            Require(await repo.GetTaskAsync(normLegacy) is not null, "Legacy .doc missing sourceSha256V1 must be queued for snapshot upgrade.");

            await Task.Delay(50);
            await File.WriteAllTextAsync(deniedPath, "updated content with different length");
            await queue.ReconcileRootAsync(sandbox, false, force: true);
            Require(await repo.GetTaskAsync(normDenied) is not null, "Modified deterministic failure file must be re-enqueued on reconcile.");
        });

        await test("SLICE3-SAFE-SAVE-DELETE-RECOVERED-AS-UPDATE", async () =>
        {
            var sandbox = Sandbox(root);
            await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "safesave.sqlite"));
            await repo.InitializeAsync();
            var reindexed = new List<string>();
            await using var queue = new IncrementalIndexQueue(
                repo,
                indexPaths: (_, paths, _, _) => { reindexed.AddRange(paths); return Task.CompletedTask; },
                quietPeriod: TimeSpan.FromMilliseconds(20),
                maxWait: TimeSpan.FromSeconds(5));
            await queue.InitializeAsync();

            var docPath = Path.Combine(sandbox, "report.docx");
            await File.WriteAllTextAsync(docPath, "safe-save updated content");
            var normDoc = FilePolicy.Normalize(docPath);
            var docInfo = new FileInfo(docPath);
            double docMtime = (docInfo.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
            await repo.UpsertFileAsync(new IndexedFile(0, normDoc, "doc", docInfo.Length, docMtime,
                "done", null, null, [new IndexSegment("chunk", "none", 1, null, "safe-save updated content", null)]));

            // Simulate Safe-Save: Delete event queued even though the replaced file now exists on disk.
            await repo.EnqueueIndexTaskAsync(new IndexTask(
                normDoc, sandbox, false, "Delete", null, "Stabilizing", 0,
                DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow.AddMilliseconds(-500)));
            int count = await queue.ProcessReadyTasksAsync(10, batchSize: 10);
            Require(count >= 1, $"Expected converted update task to be processed, count={count}.");
            Require(reindexed.Any(p => string.Equals(FilePolicy.Normalize(p), normDoc, StringComparison.OrdinalIgnoreCase)),
                "Safe-save replacement must be routed to indexPaths as Update rather than deleted.");
            var headers = await repo.ReadFileHeadersByPathsAsync([normDoc]);
            Require(headers.Count == 1, "Existing file must remain in the index after safe-save Delete recovery.");
        });

        await test("FILEPOLICY-NORMALIZE-ENUMERATED-PATH-CONTRACT", () =>
        {
            Require(
                string.Equals(FilePolicy.NormalizeEnumeratedPath(@"\\?\D:\OneDrive\sub\file.txt"), @"D:\OneDrive\sub\file.txt", StringComparison.OrdinalIgnoreCase),
                "Drive-letter extended-length prefix must normalize cleanly for enumerated paths.");
            Require(
                string.Equals(FilePolicy.NormalizeEnumeratedPath(@"\\?\UNC\server\share\a.txt"), @"\\server\share\a.txt", StringComparison.OrdinalIgnoreCase),
                "UNC extended-length prefix must normalize cleanly for enumerated paths.");

            foreach (var rejected in new[]
            {
                @"\\.\COM1",
                @"\??\C:\file.txt",
                @"\\?\Volume{12345678-1234-1234-1234-1234567890ab}\file.txt",
                @"\\?\GLOBALROOT\Device\Harddisk0\a.txt"
            })
            {
                bool threw = false;
                try { _ = FilePolicy.NormalizeEnumeratedPath(rejected); }
                catch (ArgumentException) { threw = true; }
                Require(threw, $"NormalizeEnumeratedPath must still reject device/volume/NT namespace path: {rejected}");
            }

            bool strictThrew = false;
            try { _ = FilePolicy.Normalize(@"\\?\D:\OneDrive\sub\file.txt"); }
            catch (ArgumentException) { strictThrew = true; }
            Require(strictThrew, "Strict FilePolicy.Normalize must continue to reject \\\\?\\ extended-length paths.");
            return Task.CompletedTask;
        });

        await test("RECONCILE-LONG-PATH-EXCEEDING-MAX-PATH-SUCCEEDS", async () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var sandbox = Sandbox(root);
            var extSandbox = @"\\?\" + Path.GetFullPath(sandbox);
            try
            {
                await using var repo = new SqliteIndexRepository(Path.Combine(sandbox, "longpath.sqlite"));
                await repo.InitializeAsync();
                await using var queue = new IncrementalIndexQueue(repo, null, null);
                await queue.InitializeAsync();

                var deepExt = Path.Combine(extSandbox, new string('a', 90), new string('b', 90), new string('c', 90));
                Directory.CreateDirectory(deepExt);
                var deepFileExt = Path.Combine(deepExt, "long-note.txt");
                await File.WriteAllTextAsync(deepFileExt, "long path content");
                var cleanLongPath = deepFileExt[4..];
                Require(cleanLongPath.Length > 270, $"Expected >270-char path, got {cleanLongPath.Length}.");

                await queue.ReconcileRootsAsync([sandbox], code: false, force: true);
                var enqueued = await repo.GetTaskAsync(cleanLongPath);
                Require(enqueued is not null, "Long-path file (>270 chars) must be reconciled and enqueued cleanly.");
                Require(!enqueued!.Path.StartsWith(@"\\?\", StringComparison.Ordinal), "Enqueued path must not carry \\\\?\\ prefix.");
            }
            finally
            {
                try { if (Directory.Exists(extSandbox)) Directory.Delete(extSandbox, recursive: true); } catch { }
            }
        });
    }


    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Storage;

if (args.Length >= 1 && args[0] == "--preview-stdio")
{
    return await RunFakePreviewWorkerAsync(args);
}
if (args.Length >= 2 && args[0] == "--perf-bench")
{
    return await PerfBench.RunAsync(args[1]);
}

var root = Path.Combine(Path.GetTempPath(), "WinSight.Native.Runtime.Tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var results = new List<object>();
var failed = 0;
try
{
    await Test("CONFIG-ROUNDTRIP", async () =>
    {
        var store = new JsonSettingsStore(Path.Combine(root, "roundtrip", "settings.json"));
        var settings = await store.LoadAsync();
        Check(!File.Exists(store.SettingsPath), "Reading defaults must not save or import legacy settings.");
        Check(settings.IndexHours.Start == 60 && settings.IndexHours.End == 420, "Hours must retain minute units.");
        Check(settings.Folders.Count == 0 && !settings.OpenAtLogin, "No default directory or autostart authorization.");
        settings.Folders.Add(Path.Combine(root, "authorized"));
        settings.Theme = "Dark";
        await store.SaveAsync(settings);
        var loaded = await store.LoadAsync();
        Check(loaded.Theme == "Dark" && loaded.Folders.SequenceEqual(settings.Folders), "Saved settings must reload.");
        settings.Theme = "Light";
        await store.SaveAsync(settings);
        Check(File.Exists(store.SettingsPath + ".previous"), "Atomic replacement must preserve a recovery copy.");
        Check((await store.LoadAsync()).Theme == "Light", "Replacement must take effect.");
    });
    await Test("CONFIG-MALFORMED-NOT-DEFAULT", async () =>
    {
        var path = Path.Combine(root, "malformed.json");
        await File.WriteAllTextAsync(path, "{bad");
        await Throws<JsonException>(() => new JsonSettingsStore(path).LoadAsync());
        Check(await File.ReadAllTextAsync(path) == "{bad", "Bad input must not be overwritten.");
    });
    await Test("CONFIG-DUPLICATE", async () =>
    {
        var path = Path.Combine(root, "duplicate.json");
        await File.WriteAllTextAsync(path, "{\"version\":1,\"version\":1}");
        await Throws<InvalidDataException>(() => new JsonSettingsStore(path).LoadAsync());
    });
    await Test("CONFIG-NEWER-VERSION", async () =>
    {
        var path = Path.Combine(root, "newer.json");
        await File.WriteAllTextAsync(path, "{\"version\":99}");
        await Throws<InvalidDataException>(() => new JsonSettingsStore(path).LoadAsync());
    });
    await Test("CONFIG-INVALID-SAVE-PRESERVES-OLD", async () =>
    {
        var store = new JsonSettingsStore(Path.Combine(root, "preserve.json"));
        await store.SaveAsync(new AppSettings());
        var before = await File.ReadAllBytesAsync(store.SettingsPath);
        await Throws<InvalidDataException>(() => store.SaveAsync(new AppSettings { Folders = ["relative"] }));
        var after = await File.ReadAllBytesAsync(store.SettingsPath);
        Check(before.SequenceEqual(after), "Invalid save changed prior data.");
        await Throws<InvalidDataException>(() => store.SaveAsync(new AppSettings { IndexHours = new() { Start = 1440 } }));
    });
    await Test("CONFIG-SIZE-BOUND", async () =>
    {
        var path = Path.Combine(root, "huge.json");
        await File.WriteAllBytesAsync(path, new byte[1024 * 1024 + 1]);
        await Throws<InvalidDataException>(() => new JsonSettingsStore(path).LoadAsync());
    });
    await Test("CONFIG-CANCELLATION", async () =>
    {
        var store = new JsonSettingsStore(Path.Combine(root, "cancel.json"));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Throws<OperationCanceledException>(() => store.SaveAsync(new AppSettings(), canceled.Token));
        Check(!File.Exists(store.SettingsPath), "Canceled save committed.");
    });
    await Test("SEARCH-AUTHORIZER-MATCHES-SLOW-CHECK", async () =>
    {
        var data = Path.Combine(root, "authorizer");
        var a = Path.Combine(root, "scope-a");
        var b = Path.Combine(root, "scope-b");
        var settings = new AppSettings
        {
            Folders = [a, Path.Combine(a, "sub", "keep"), b + Path.DirectorySeparatorChar],
            Skipped = [Path.Combine(a, "sub"), b, Path.Combine(b, "private")],
            CodeFolders = [Path.Combine(root, "code")],
        };
        await new JsonSettingsStore(Path.Combine(data, "settings.json")).SaveAsync(settings);
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(data));
        var candidates = new[]
        {
            a, Path.Combine(a, "x.txt"), Path.Combine(a, "sub", "x.txt"), Path.Combine(a, "sub", "keep", "y.txt"),
            Path.Combine(a, "SUB", "Keep", "Y.TXT"), Path.Combine(a, "subtle", "z.txt"), Path.Combine(a + "x", "z.txt"),
            Path.Combine(b, "x.txt"), Path.Combine(b, "private", "x.txt"), Path.Combine(root, "elsewhere", "x.txt"),
            Path.Combine(data, "index", "index.sqlite"), Path.Combine(data, "x.txt"), a + "/forward/slash.txt",
            Path.Combine(a, "dir", "..", "sub", "x.txt"), Path.Combine(a, ".hidden", "x.txt"), Path.Combine(root, "code", "main.cs"),
            a + Path.DirectorySeparatorChar,
        };
        foreach (var code in new[] { false, true })
        {
            var fast = backend.CreateAuthorizer(code);
            foreach (var path in candidates)
                Check(fast(path) == backend.IsAuthorizedResult(path, code), $"Authorizer differs for {path} (code={code}).");
        }
        Check(!backend.CreateAuthorizer(false)(Path.Combine(a, "sub", "x.txt")) && backend.CreateAuthorizer(false)(Path.Combine(a, "sub", "keep", "y.txt")),
            "Nested root must override its ancestor's skip.");
    });
    await Test("RUNTIME-NO-ROOT-NO-MODEL", async () =>
    {
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(Path.Combine(root, "runtime")));
        var response = await backend.SearchAsync(new SearchRequest("test"));
        Check(response.Hits.Count == 0 && response.Notice is not null && !response.SemanticAvailable,
            "Unconfigured app must not load a model or discover personal roots.");
        await Throws<UnauthorizedAccessException>(() => backend.IndexAsync(new IndexRequest([root])));
    });
    await Test("RUNTIME-DISPOSE", async () =>
    {
        var backend = await DesktopBackend.CreateAsync(new DesktopOptions(Path.Combine(root, "dispose")));
        await backend.DisposeAsync();
        await backend.DisposeAsync();
        await Throws<ObjectDisposedException>(() => backend.SearchAsync(new SearchRequest("test")));
    });
    await Test("SCHEDULE-MINUTES-CROSS-MIDNIGHT", () =>
    {
        var night = new IndexHours { Start = 22 * 60, End = 6 * 60 };
        Check(BackgroundIndexCoordinator.IsScheduledTime(night, 23 * 60), "Late-night interval omitted.");
        Check(BackgroundIndexCoordinator.IsScheduledTime(night, 0), "Midnight interval omitted.");
        Check(!BackgroundIndexCoordinator.IsScheduledTime(night, 6 * 60), "End of interval must be exclusive.");
        Check(!BackgroundIndexCoordinator.IsScheduledTime(night, 12 * 60), "Daytime included in night schedule.");
        Check(BackgroundIndexCoordinator.IsScheduledTime(new IndexHours { Start = 60, End = 60 }, 0), "Equal bounds mean all day.");
        return Task.CompletedTask;
    });
    await Test("WATCHER-REAL-SYNTHETIC-FILE-EVENT", async () =>
    {
        var watched = Path.Combine(root, "watched");
        Directory.CreateDirectory(watched);
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        await using var watcher = new BackgroundIndexCoordinator(new AppSettings { Folders = [watched], ProcessorOnly = false },
            (request, token) =>
            {
                Check(request.Roots.SequenceEqual(new[] { watched }), "Watcher widened roots.");
                if (Interlocked.Increment(ref count) == 1) initial.TrySetResult();
                else changed.TrySetResult();
                return Task.CompletedTask;
            }, errors.Enqueue, debounce: TimeSpan.FromMilliseconds(40));
        await initial.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await File.WriteAllTextAsync(Path.Combine(watched, "synthetic.txt"), "synthetic watcher event");
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(errors.IsEmpty, "Synthetic watcher reported a failure.");
    });
    await QueueWatcherCases.RunAsync(root, Test);
    await MemoryPressureCases.RunAsync(root, Test);
    await BudgetPreemptionCases.RunAsync(root, Test);
    await Test("WATCHER-DISPOSE-CANCELS-INFLIGHT", async () =>
    {
        var watched = Path.Combine(root, "watch-dispose");
        Directory.CreateDirectory(watched);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BackgroundIndexCoordinator(new AppSettings { Folders = [watched], ProcessorOnly = false },
            async (request, token) => { started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); },
            error => throw new InvalidOperationException("Unexpected watcher error.", error),
            debounce: TimeSpan.FromMilliseconds(1));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await watcher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await watcher.DisposeAsync(); }
    });
    await Test("RUNTIME-NAME-LONGTEXT-CODE-ROOTS", async () =>
    {
        var data = Path.Combine(root, "e2e-data");
        var documents = Path.Combine(root, "e2e-documents");
        var code = Path.Combine(root, "e2e-code");
        Directory.CreateDirectory(documents);
        Directory.CreateDirectory(code);
        var document = Path.Combine(documents, "uniquefilenamemarker.txt");
        var source = Path.Combine(code, "source.cs");
        var text = new string('x', 700) + " zephyrfinaltoken";
        await File.WriteAllTextAsync(document, text);
        await File.WriteAllTextAsync(source, "beacon");
        await using (var repository = new SqliteIndexRepository(Path.Combine(data, "index", "index.sqlite")))
        {
            await repository.InitializeAsync();
            await repository.UpsertFileAsync(new IndexedFile(0, document, "doc", text.Length, 1, "done", null, null,
                [new IndexSegment("chunk", "none", null, null, text)]));
        }
        await using (var repository = new SqliteIndexRepository(Path.Combine(data, "index", "code.sqlite")))
        {
            await repository.InitializeAsync();
            await repository.UpsertFileAsync(new IndexedFile(0, source, "code", 6, 1, "done", null, null,
                [new IndexSegment("lines", "none", 1, 1, "beacon")]));
        }
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(data));
        var settings = await backend.LoadSettingsAsync();
        settings.Folders = [documents]; settings.CodeFolders = [code]; settings.SetUp = true;
        await backend.SaveSettingsAsync(settings);
        var named = await backend.SearchAsync(new SearchRequest("uniquefilenamemarker", Mode: SearchMode.Keyword));
        Check(named.Hits.Any(hit => hit.Path == document), "Repository-owned filename index was lost.");
        var longText = await backend.SearchAsync(new SearchRequest("zephyrfinaltoken", Mode: SearchMode.Keyword));
        Check(longText.Hits.Any(hit => hit.Path == document), "Full chunk body was truncated before FTS storage.");
        var codeHits = await backend.SearchAsync(new SearchRequest("code: beacon", Mode: SearchMode.Keyword));
        Check(codeHits.Hits.Any(hit => hit.Path == source), "code: request was not routed to code.sqlite.");
        var ordinary = await backend.SearchAsync(new SearchRequest("beacon", Mode: SearchMode.Keyword));
        Check(ordinary.Hits.Count == 0, "Code index leaked into ordinary document search.");
        await Throws<UnauthorizedAccessException>(() => backend.SearchAsync(new SearchRequest("test", Mode: SearchMode.Keyword,
            Root: documents + "-sibling")));
        settings.Folders.Clear(); settings.CodeFolders.Clear();
        await backend.SaveSettingsAsync(settings);
        var revoked = await backend.SearchAsync(new SearchRequest("zephyrfinaltoken", Mode: SearchMode.Keyword));
        Check(revoked.Hits.Count == 0, "Revoked root remained searchable.");
    });
    await ReviewRegressions.RunAsync(Test, root);
    await OperabilityRegressions.RunAsync(Test, root);
    await SettingsRevisionRegressions.RunAsync(Test, root);
    await WsRegressions.RunAsync(Test, root, args.FirstOrDefault());
    await Test("PHASE1-REBUILD-HONORS-EXCLUSIONS", async () =>
    {
        var rbRoot = Path.Combine(root, "p1-rebuild");
        var data = Path.Combine(rbRoot, "data");
        var docs = Path.Combine(rbRoot, "docs");
        var skippedDir = Path.Combine(docs, "excluded");
        Directory.CreateDirectory(skippedDir);
        var allowed = FilePolicy.Normalize(Path.Combine(docs, "allowed.txt"));
        var skipped = FilePolicy.Normalize(Path.Combine(skippedDir, "secret.txt"));
        var ignoredExt = FilePolicy.Normalize(Path.Combine(docs, "ignored.log"));
        await File.WriteAllTextAsync(allowed, "allowed rebuild token");
        await File.WriteAllTextAsync(skipped, "excluded secret token");
        await File.WriteAllTextAsync(ignoredExt, "ignored extension token");

        await using (var seed = new SqliteIndexRepository(Path.Combine(data, "index", "index.sqlite")))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", "stale-profile");
            await seed.UpsertFileAsync(new IndexedFile(0, allowed, "doc", 21, 1, "done", null, null, [new("chunk", "none", 1, null, "old")]));
        }

        var backend = await DesktopBackend.CreateAsync(new DesktopOptions(data, EnableBackgroundIndexing: false));
        try
        {
            typeof(DesktopBackend).GetField("embeddings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(backend, new Phase1FakeEmbeddings("fresh-profile"));
            await backend.SaveSettingsAsync(new AppSettings
            {
                Folders = [docs],
                Skipped = [skippedDir],
                SkipTypes = ["log"],
                SetUp = true,
                BackgroundIndexingEnabled = false,
                ProcessorOnly = false
            });
            Check(await backend.RebuildNeededAsync(), "Stale profile must require rebuild before StartRebuildAsync.");
            await backend.StartRebuildAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!timeout.IsCancellationRequested && (await backend.RebuildNeededAsync() || backend.RebuildStatus.StartsWith("running", StringComparison.OrdinalIgnoreCase)))
                await Task.Delay(25, timeout.Token);
            Check(!await backend.RebuildNeededAsync(), $"Rebuild did not complete cleanly (status={backend.RebuildStatus}).");
            var allowedHits = await backend.SearchAsync(new SearchRequest("allowed", Mode: SearchMode.Keyword));
            var skippedHits = await backend.SearchAsync(new SearchRequest("secret", Mode: SearchMode.Keyword));
            var ignoredHits = await backend.SearchAsync(new SearchRequest("ignored", Mode: SearchMode.Keyword));
            Check(allowedHits.Hits.Any(h => string.Equals(h.Path, allowed, StringComparison.OrdinalIgnoreCase)), "Rebuild lost allowed document.");
            Check(skippedHits.Hits.Count == 0, "Rebuild indexed Skipped directory content.");
            Check(ignoredHits.Hits.Count == 0, "Rebuild indexed SkipTypes extension content.");
        }
        finally
        {
            await backend.DisposeAsync();
        }
    });
    await Test("PHASE1-MCP-SNIPPET-REAL-PATHS", async () =>
    {
        var mcpRoot = Path.Combine(root, "p1-mcp-snippet");
        var data = Path.Combine(mcpRoot, "data");
        var customIdx = Path.Combine(mcpRoot, "custom-idx");
        Directory.CreateDirectory(customIdx);
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(data, EnableBackgroundIndexing: false));
        await backend.SaveSettingsAsync(new AppSettings
        {
            Folders = [mcpRoot],
            IndexDirectory = customIdx,
            EnableMcpServer = true,
            BackgroundIndexingEnabled = false,
            SetUp = true
        });
        var snippet = await backend.GetMcpClientConfigSnippetAsync("stdio");
        Check(!snippet.Contains("WinSightIndex", StringComparison.OrdinalIgnoreCase), "Snippet leaked hardcoded WinSightIndex placeholder: " + snippet);
        Check(snippet.Contains(customIdx.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase) || snippet.Contains(customIdx, StringComparison.OrdinalIgnoreCase), "Snippet missing configured IndexDirectory: " + snippet);
        Check(snippet.Contains(data.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase) || snippet.Contains(data, StringComparison.OrdinalIgnoreCase), "Snippet missing --data-dir path: " + snippet);
        Check(snippet.Contains("--stdio", StringComparison.Ordinal), "Snippet missing --stdio flag: " + snippet);
    });
    await Test("PHASE1-BG-RECONCILE-MEDIA-UPGRADE", async () =>
    {
        var medRoot = Path.Combine(root, "p1-media-upgrade");
        Directory.CreateDirectory(medRoot);
        var wav = FilePolicy.Normalize(Path.Combine(medRoot, "clip.wav"));
        var mp4 = FilePolicy.Normalize(Path.Combine(medRoot, "clip.mp4"));
        var doc = FilePolicy.Normalize(Path.Combine(medRoot, "note.txt"));
        await File.WriteAllBytesAsync(wav, new byte[64]);
        await File.WriteAllBytesAsync(mp4, new byte[64]);
        await File.WriteAllTextAsync(doc, "unchanged doc");
        double wavMtime = (new FileInfo(wav).LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
        double mp4Mtime = (new FileInfo(mp4).LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
        double docMtime = (new FileInfo(doc).LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;

        await using var repo = new SqliteIndexRepository(Path.Combine(medRoot, "upgrade.sqlite"));
        await repo.InitializeAsync();
        await repo.UpsertFileAsync(new IndexedFile(0, wav, "audio", 64, wavMtime, "skipped", "Media sampling is disabled; metadata only.", null, []));
        await repo.UpsertFileAsync(new IndexedFile(0, mp4, "video", 64, mp4Mtime, "skipped", "Unsupported: native audio windows/video frame extraction is not implemented; no whole-file or filename-only semantic fallback.", null, []));
        await repo.UpsertFileAsync(new IndexedFile(0, doc, "doc", 13, docMtime, "done", null, null, []));

        await using var queue = new IncrementalIndexQueue(repo) { AuthorizedRoots = [medRoot] };
        await queue.InitializeAsync();
        await queue.ReconcileRootsAsync([medRoot], code: false, force: false, requireStabilization: true);
        Check(await repo.GetTaskAsync(wav) is not null, "Background reconcile must enqueue legacy skipped audio row needing media sampling upgrade.");
        Check(await repo.GetTaskAsync(mp4) is not null, "Background reconcile must enqueue deferred ContentExtractor skipped video row needing media sampling upgrade.");
        Check(await repo.GetTaskAsync(doc) is null, "Unchanged doc row must not be needlessly re-enqueued.");
    });
    await Test("PHASE1-PREVIEW-CLIENT-CONCURRENT-RESET-AND-STALE-READLOOP", async () =>
    {
        var hostExe = ResolveSelfHostExecutable();
        var previewWs = Path.Combine(root, "preview-reset-ws");
        Directory.CreateDirectory(previewWs);
        await using var client = new PreviewServerClient(hostExe, previewWs);

        int pid1 = ParsePidPayload(await client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)), "ok:");
        Check(IsProcessAlive(pid1), $"Worker {pid1} should be alive after startup.");

        var unexpected = new ConcurrentBag<Exception>();
        int stopHammer = 0;
        int startedCount = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hammerTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            bool signaled = false;
            while (Volatile.Read(ref stopHammer) == 0)
            {
                if (!signaled)
                {
                    signaled = true;
                    if (Interlocked.Increment(ref startedCount) == 8)
                        allStarted.TrySetResult();
                }
                try
                {
                    await client.InvokeForTestAsync("slow-ping", "req", TimeSpan.FromSeconds(5));
                }
                catch (IOException)
                {
                    // Expected across the reset boundary.
                }
                catch (Exception ex)
                {
                    unexpected.Add(ex);
                    break;
                }
            }
        })).ToArray();

        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        await Throws<TimeoutException>(() => client.InvokeForTestAsync("hang", "req", TimeSpan.FromMilliseconds(250)));
        await Task.Delay(100);
        Volatile.Write(ref stopHammer, 1);
        await Task.WhenAll(hammerTasks);

        if (!unexpected.IsEmpty)
            throw new InvalidOperationException($"Concurrent preview reset threw unexpected exception(s): {string.Join("; ", unexpected.Select(e => $"{e.GetType().Name}: {e.Message}"))}");
        Check(!IsProcessAlive(pid1), $"Timed-out preview worker {pid1} should have exited before reset returned.");

        var postReset = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5))));
        var postPids = postReset.Select(p => ParsePidPayload(p, "ok:")).ToArray();
        Check(postPids.All(p => p != pid1 && p == postPids[0]),
            $"All 8 post-reset calls must succeed on a single replacement worker (old={pid1}, got={string.Join(",", postPids)}).");

        await client.DisposeAsync();
        Check(!IsProcessAlive(postPids[0]), $"Replacement worker {postPids[0]} leaked after DisposeAsync.");
    });
    await Test("PHASE1-PREVIEW-CLIENT-CONCURRENT-DISPOSE-NO-RACE", async () =>
    {
        var hostExe = ResolveSelfHostExecutable();
        var previewWs = Path.Combine(root, "preview-dispose-ws");
        Directory.CreateDirectory(previewWs);
        var client = new PreviewServerClient(hostExe, previewWs);

        int pid1 = ParsePidPayload(await client.InvokeForTestAsync("slow-quit-arm", "req", TimeSpan.FromSeconds(5)), "armed:");
        Check(IsProcessAlive(pid1), $"Armed worker {pid1} should be alive.");

        var unexpected = new ConcurrentBag<Exception>();
        int stopHammer = 0;
        int startedCount = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loops = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            bool signaled = false;
            while (Volatile.Read(ref stopHammer) == 0)
            {
                if (!signaled)
                {
                    signaled = true;
                    if (Interlocked.Increment(ref startedCount) == 8)
                        allStarted.TrySetResult();
                }
                try
                {
                    await client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5));
                }
                catch (ObjectDisposedException)
                {
                    // Clean shutdown rejection.
                }
                catch (IOException)
                {
                    // Clean teardown rejection for in-flight calls.
                }
                catch (Exception ex)
                {
                    unexpected.Add(ex);
                    break;
                }
            }
        })).ToArray();

        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        var disposeTask = client.DisposeAsync().AsTask();
        await Task.Delay(250);
        Volatile.Write(ref stopHammer, 1);
        await Task.WhenAll(loops);
        await disposeTask;

        if (!unexpected.IsEmpty)
            throw new InvalidOperationException($"Concurrent preview dispose threw unexpected exception(s): {string.Join("; ", unexpected.Select(e => $"{e.GetType().Name}: {e.Message}"))}");
        await Throws<ObjectDisposedException>(() => client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)));
        Check(!IsProcessAlive(pid1), $"Worker {pid1} still alive after DisposeAsync.");
    });
    await Test("PHASE1-PREVIEW-CLIENT-UNEXPECTED-EXIT-RECOVERY", async () =>
    {
        var hostExe = ResolveSelfHostExecutable();
        var previewWs = Path.Combine(root, "preview-crash-ws");
        Directory.CreateDirectory(previewWs);
        await using var client = new PreviewServerClient(hostExe, previewWs);

        int pid1 = ParsePidPayload(await client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)), "ok:");
        await Throws<IOException>(() => client.InvokeForTestAsync("malformed-ok", "req", TimeSpan.FromSeconds(2)));
        await Throws<IOException>(() => client.InvokeForTestAsync("crash", "req", TimeSpan.FromSeconds(5)));
        Check(await WaitForProcessExitAsync(pid1, 3000), $"Crashed worker {pid1} failed to exit.");

        int pid2 = ParsePidPayload(await client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)), "ok:");
        Check(pid2 != pid1 && IsProcessAlive(pid2), $"Client did not recover cleanly onto a new worker after crash (old={pid1}, new={pid2}).");

        await client.DisposeAsync();
        Check(!IsProcessAlive(pid2), $"Recovered worker {pid2} leaked after DisposeAsync.");
    });
    await Test("PHASE1-PREVIEW-CLIENT-STARTUP-HANG-DISPOSE-NO-DEADLOCK", async () =>
    {
        var hostExe = ResolveSelfHostExecutable();
        var previewWs = Path.Combine(root, "preview-hang-dispose-ws");
        Directory.CreateDirectory(previewWs);
        var pidFile = Path.Combine(previewWs, "hung.pid");
        var client = new PreviewServerClient(hostExe, previewWs, TimeSpan.FromSeconds(15), ["--hang-startup", pidFile]);

        var invokeTask = client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(15));
        var deadline = Environment.TickCount64 + 3000;
        while (!File.Exists(pidFile) && Environment.TickCount64 < deadline)
            await Task.Delay(15);
        Check(File.Exists(pidFile), "Hung startup worker never created pidFile.");
        int hungPid = int.Parse(await File.ReadAllTextAsync(pidFile), CultureInfo.InvariantCulture);
        Check(IsProcessAlive(hungPid), $"Hung startup worker {hungPid} should be alive before DisposeAsync.");

        await Task.Delay(50);
        var d1 = client.DisposeAsync().AsTask();
        var d2 = client.DisposeAsync().AsTask();
        await Task.WhenAll(d1, d2).WaitAsync(TimeSpan.FromSeconds(4));

        await Throws<ObjectDisposedException>(() => invokeTask);
        Check(!IsProcessAlive(hungPid), $"Hung startup worker {hungPid} leaked after DisposeAsync.");
    });
    await Test("PHASE1-PREVIEW-CLIENT-STARTUP-TIMEOUT-THROWS-TIMEOUTEXCEPTION", async () =>
    {
        var hostExe = ResolveSelfHostExecutable();
        var previewWs = Path.Combine(root, "preview-hang-timeout-ws");
        Directory.CreateDirectory(previewWs);
        var pidFile = Path.Combine(previewWs, "hung-timeout.pid");
        await using var client = new PreviewServerClient(hostExe, previewWs, TimeSpan.FromMilliseconds(350), ["--hang-startup", pidFile]);

        await Throws<TimeoutException>(() => client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(4)));
        Check(File.Exists(pidFile), "Hung timeout worker never created pidFile.");
        int hungPid = int.Parse(await File.ReadAllTextAsync(pidFile), CultureInfo.InvariantCulture);
        Check(!IsProcessAlive(hungPid), $"Timed-out startup worker {hungPid} leaked.");
    });
    await Test("P2-PREVIEW-CLIENT-IDLE-RETIREMENT", async () =>
    {
        var hostExe = ResolveSelfHostExecutable();
        var previewWs = Path.Combine(root, "preview-idle-retire-ws");
        Directory.CreateDirectory(previewWs);
        await using var client = new PreviewServerClient(
            hostExe,
            previewWs,
            TimeSpan.FromSeconds(15),
            idleTimeoutOverride: TimeSpan.FromMilliseconds(220));

        int pid1 = ParsePidPayload(await client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)), "ok:");
        Check(IsProcessAlive(pid1), $"Preview worker {pid1} should be alive initially.");

        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (IsProcessAlive(pid1))
            await Task.Delay(30, waitCts.Token);

        int pid2 = ParsePidPayload(await client.InvokeForTestAsync("ping", "req", TimeSpan.FromSeconds(5)), "ok:");
        Check(pid2 != pid1 && IsProcessAlive(pid2), $"Expected fresh preview worker after idle retirement (old={pid1}, new={pid2}).");
    });
    await Test("VECTOR-CONTRACT", () =>
    {
        var valid = new float[768]; valid[0] = 1;
        VectorContract.Validate(valid);
        ExpectInvalid(new float[767]);
        ExpectInvalid(new float[768]);
        valid[0] = float.NaN; ExpectInvalid(valid);
        valid[0] = 5; ExpectInvalid(valid);
        return Task.CompletedTask;
    });
    await Test("PHASE2-DIAGNOSTICS-REDACT-UNICODE-AND-SHORT-CJK", () =>
    {
        var sample = "profile=\"C:\\Users\\张伟\\docs\" escaped=\"C:\\\\Users\\\\\\u5f20\\u4f1f\\\\docs\" upper=\"\\u5F20\\u4F1F\" machine=\"WORKSTATION-01\"";
        var redacted = DiagnosticsBundle.Redact(sample, @"C:\Users\张伟", "张伟", "WORKSTATION-01");
        Check(!redacted.Contains("张伟", StringComparison.Ordinal), "Raw 2-char CJK user name leaked: " + redacted);
        Check(!redacted.Contains("\\u5f20", StringComparison.OrdinalIgnoreCase), "Escaped CJK user name leaked: " + redacted);
        Check(!redacted.Contains("WORKSTATION-01", StringComparison.OrdinalIgnoreCase), "Machine name leaked: " + redacted);
        return Task.CompletedTask;
    });
    await Test("PHASE2-WATCHING-RECONFIG-AWAITED", async () =>
    {
        var caseDir = Path.Combine(root, "watching-reconfig");
        var dataDir = Path.Combine(caseDir, "data");
        var folder = Path.Combine(caseDir, "docs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(folder);
        var store = new JsonSettingsStore(Path.Combine(dataDir, "settings.json"));
        await store.SaveAsync(new AppSettings
        {
            Folders = [folder],
            IndexDirectory = Path.Combine(caseDir, "index"),
            SetUp = true,
            BackgroundIndexingEnabled = true
        });
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(dataDir, EnableBackgroundIndexing: true));
        var s1 = await backend.LoadSettingsAsync();
        s1.Theme = "Dark";
        await backend.SaveSettingsAsync(s1);
        var s2 = await backend.LoadSettingsAsync();
        s2.Theme = "Light";
        await backend.SaveSettingsAsync(s2);
        var loaded = await backend.LoadSettingsAsync();
        Check(loaded.Theme == "Light", "Consecutive reconfig did not persist cleanly.");
        var queueStatus = await backend.GetIndexingQueueStatusAsync();
        Check(queueStatus.UsnState != "background-disabled", $"Watching did not re-arm cleanly after consecutive reconfig: {queueStatus.UsnState}");
    });
    await Test("PHASE3-UPDATECHECKER-SSRF-BLOCK", async () =>
    {
        var blocked = new[]
        {
            "127.0.0.1", "10.0.0.1", "172.16.0.1", "172.31.255.254", "192.168.1.1",
            "169.254.169.254", "100.64.0.1", "0.0.0.0", "224.0.0.1", "255.255.255.255",
            "::1", "::", "::127.0.0.1", "::0.0.0.0", "fe80::1", "fc00::1", "fd12::1",
            "::ffff:127.0.0.1", "::ffff:169.254.169.254",
            "64:ff9b::10.0.0.1", "64:ff9b:1::1", "2002:0a00:0001::1"
        };
        foreach (var raw in blocked)
        {
            var addr = System.Net.IPAddress.Parse(raw);
            Check(WinSight.Core.Updates.UpdateChecker.IsBlockedAddress(addr), $"Expected blocked IP {raw}");
        }
        var allowed = new[] { "1.1.1.1", "93.184.216.34", "2606:2800:220:1::1" };
        foreach (var raw in allowed)
        {
            var addr = System.Net.IPAddress.Parse(raw);
            Check(!WinSight.Core.Updates.UpdateChecker.IsBlockedAddress(addr), $"Public IP unexpectedly blocked: {raw}");
        }
        using var handler = WinSight.Core.Updates.UpdateChecker.CreateSafeHandler();
        Check(!handler.UseProxy && handler.Proxy is null, "UpdateChecker handler must disable proxies to avoid bypassing ConnectCallback.");
        var res = await WinSight.Core.Updates.UpdateChecker.CheckAsync("https://127.0.0.1:44444/feed.json", "1.3.0");
        Check(!res.Checked && !res.UpdateAvailable, "Loopback HTTPS check should fail safely.");
    });
    await Test("PHASE3-JSON-SETTINGS-CONCURRENT-READ-REPLACE", async () =>
    {
        var caseDir = Path.Combine(root, "settings-fileshare");
        Directory.CreateDirectory(caseDir);
        var settingsPath = Path.Combine(caseDir, "settings.json");
        var store = new JsonSettingsStore(settingsPath);
        await store.SaveAsync(new AppSettings { Theme = "Dark" });

        // Open a read handle matching JsonSettingsStore.LoadAsync (FileShare.Read | FileShare.Delete)
        using var heldReader = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var next = await store.LoadAsync();
        next.Theme = "Light";
        await store.SaveAsync(next);
        var updated = await store.LoadAsync();
        Check(updated.Theme == "Light" && updated.Revision == 2, "Settings replace failed while reader held delete-shared handle.");
    });
    await Test("PHASE3-SAVE-SETTINGS-ENGINE-RESET-ACCELERATOR", async () =>
    {
        var caseDir = Path.Combine(root, "accel-reset");
        Directory.CreateDirectory(caseDir);
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(caseDir, EnableBackgroundIndexing: false));
        AppSettings? eventSettings = null;
        backend.SettingsSaved += s => eventSettings = s;

        // Open repositories via CountFolderFilesAsync so engine reset must physically close/clear open handles.
        _ = await backend.CountFolderFilesAsync(caseDir);
        var reposField = typeof(DesktopBackend).GetField("repositories", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var repos = (System.Collections.IList)reposField.GetValue(backend)!;
        Check(repos.Count > 0, "Expected open repository before engine reset.");

        // While indexing controller has active work, engine-reset settings changes must fail closed.
        var indexingField = typeof(DesktopBackend).GetField("indexing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var controller = (IndexingController)indexingField.GetValue(backend)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeWork = controller.RunConcurrentAsync(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }, CancellationToken.None);
        await entered.Task;
        var sBlocked = await backend.LoadSettingsAsync();
        sBlocked.Accelerator = "cpu";
        await Throws<InvalidOperationException>(() => backend.SaveSettingsAsync(sBlocked));
        release.TrySetResult();
        await activeWork;

        var s = await backend.LoadSettingsAsync();
        s.Accelerator = "cpu";
        await backend.SaveSettingsAsync(s);
        var loaded = await backend.LoadSettingsAsync();
        var embeddingsField = typeof(DesktopBackend).GetField("embeddings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Check(loaded.Accelerator == "cpu" && eventSettings?.Accelerator == "cpu", "Accelerator update did not persist or notify cleanly.");
        Check(repos.Count == 0 && embeddingsField.GetValue(backend) is null, "Accelerator change did not release repositories/embeddings.");
        _ = await backend.CountFolderFilesAsync(caseDir);
        Check(repos.Count > 0, "Backend failed to reopen repositories cleanly after engine reset.");
    });
    await Test("PHASE3-MIGRATE-INDEX-SERIALIZED", async () =>
    {
        var caseDir = Path.Combine(root, "migrate-serialized");
        var dataDir = Path.Combine(caseDir, "data");
        var oldIndex = Path.Combine(caseDir, "index-old");
        var newIndex = Path.Combine(caseDir, "index-new");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(oldIndex);
        await using (var repo = new SqliteIndexRepository(Path.Combine(oldIndex, "index.sqlite")))
        {
            await repo.InitializeAsync();
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/mig/doc.txt", "doc", 10, 1, "done", null, null,
                [new("chunk", "none", 1, null, "migration content")]));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var store = new JsonSettingsStore(Path.Combine(dataDir, "settings.json"));
        await store.SaveAsync(new AppSettings { IndexDirectory = oldIndex, SetUp = true, BackgroundIndexingEnabled = false });

        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(dataDir, EnableBackgroundIndexing: false));

        // Simulate in-flight migration flag and verify all mutating paths fail closed without racing.
        var migField = typeof(DesktopBackend).GetField("migrationRunning", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        migField.SetValue(backend, 1);
        try
        {
            var nested = await backend.MigrateIndexAsync(newIndex);
            Check(nested is { Phase: "Refused" }, $"Expected Refused for concurrent MigrateIndexAsync, got {nested?.Phase}");
            await Throws<InvalidOperationException>(() => backend.IndexAsync(new IndexRequest([caseDir])));
            await Throws<InvalidOperationException>(() => backend.ResetFailedFilesAsync());
            await Throws<InvalidOperationException>(() => backend.CompactDatabaseAsync());
            await Throws<InvalidOperationException>(() => backend.BackfillMissingEmbeddingsAsync());
        }
        finally
        {
            migField.SetValue(backend, 0);
        }

        var outcome = await backend.MigrateIndexAsync(newIndex);
        Check(outcome is { Phase: "Switched" }, $"Expected Switched outcome, got {outcome?.Phase}: {outcome?.Detail}");
        var after = await backend.LoadSettingsAsync();
        Check(string.Equals(after.IndexDirectory, newIndex, StringComparison.OrdinalIgnoreCase),
            $"Settings IndexDirectory did not update to {newIndex}: {after.IndexDirectory}");
    });
    await Test("PHASE2-SECOND-FULL-INDEX-SHORTCIRCUITS-WITH-STRIPPED-HEADERS", async () =>
    {
        var caseDir = Path.Combine(root, "idx-shortcircuit");
        var docsDir = Path.Combine(caseDir, "docs");
        Directory.CreateDirectory(docsDir);
        await File.WriteAllTextAsync(Path.Combine(docsDir, "alpha.txt"), "First indexed document about clinical workflow.");
        await File.WriteAllTextAsync(Path.Combine(docsDir, "beta.txt"), "Second indexed document about hospital integration.");

        var dbPath = Path.Combine(caseDir, "index.sqlite");
        await using var repo = new SqliteIndexRepository(dbPath);
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "phase2-idx-profile");

        var extractor = new Phase2CountingAnchorExtractor(new ContentExtractor());
        await using var embeddings = new Phase1FakeEmbeddings("phase2-idx-profile");
        var indexing = new IndexingService(repo, extractor, embeddings);

        await indexing.IndexAsync(new IndexRequest([docsDir], DeferComplexParse: false));
        Check(extractor.Calls == 2, $"Expected 2 extractor calls on initial pass, got {extractor.Calls}.");

        var headers = await repo.ReadFileHeadersAsync();
        Check(headers.Count == 2, $"Expected 2 headers, got {headers.Count}.");
        foreach (var h in headers)
        {
            Check(h.Info is not null && !h.Info.Contains("_sourceAnchorsV1", StringComparison.Ordinal),
                "Header Info missing or still contains _sourceAnchorsV1.");
        }

        await indexing.IndexAsync(new IndexRequest([docsDir], DeferComplexParse: false));
        Check(extractor.Calls == 2, $"Expected 2nd pass to short-circuit with stripped headers, got Calls={extractor.Calls}.");
    });

    await Test("IDLE-VECBIN-V3-UPGRADE-WITH-EMBEDDING-INFO-BACKFILL", async () =>
    {
        var caseDir = Path.Combine(root, "idle-vecbin-v3");
        Directory.CreateDirectory(caseDir);
        var dbPath = Path.Combine(caseDir, "index", "index.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var gemmaProfile = "idle-upgrade-gemma-prof";
        await using (var seed = new SqliteIndexRepository(dbPath))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", gemmaProfile);
            await seed.SetMetaAsync("vector_encoding", "int8");
            var v = new float[768];
            v[0] = 1f;
            for (int i = 0; i < 4; i++)
            {
                await seed.UpsertFileAsync(new IndexedFile(0, Path.Combine(caseDir, $"legacy_{i}.txt"), "doc", 32, 100 + i, "done", null, null,
                    [new IndexSegment("chunk", "text", 1, null, $"legacy text segment {i}", v)]));
            }
            // Seed v2 (768d) without embedding_info, simulating pre-Phase2 on-disk storage
            Check(await seed.RefreshVecBinAsync(), "Seed v2 .vecbin failed.");
        }
        var vbPath = dbPath + ".vecbin";
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var beforeHdr) && beforeHdr.Version == 2,
            "Expected seeded v2 .vecbin before idle upgrade.");

        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(caseDir, EnableBackgroundIndexing: false));
        typeof(DesktopBackend).GetField("embeddings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(backend, new Phase1FakeEmbeddings(gemmaProfile, "onnx-community/embeddinggemma-2-ONNX"));

        int upgraded = await backend.TryUpgradeLegacyVecBinsIdleAsync();
        Check(upgraded == 1, $"Expected TryUpgradeLegacyVecBinsIdleAsync to upgrade 1 repository, got {upgraded}.");
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var afterHdr) && afterHdr.Version == 3 && afterHdr.StoredDimension == 256,
            "Idle upgrade did not convert legacy v2 .vecbin to v3 MRL-256.");

        int secondRun = await backend.TryUpgradeLegacyVecBinsIdleAsync();
        Check(secondRun == 0, $"Expected idempotent second pass upgraded=0, got {secondRun}.");
    });

    await Test("PERF-12-BACKFILL-EXACT-PROMPT-DEDUP", async () =>
    {
        var caseDir = Path.Combine(root, "perf12-backfill-dedup");
        var docsDir = Path.Combine(caseDir, "docs");
        Directory.CreateDirectory(Path.Combine(docsDir, "dirA"));
        Directory.CreateDirectory(Path.Combine(docsDir, "dirB"));
        Directory.CreateDirectory(Path.Combine(caseDir, "index"));
        await new JsonSettingsStore(Path.Combine(caseDir, "settings.json")).SaveAsync(new AppSettings
        {
            Folders = [docsDir],
            SetUp = true,
            BackgroundIndexingEnabled = false
        });

        var dbPath = Path.Combine(caseDir, "index", "index.sqlite");
        await using (var seed = new SqliteIndexRepository(dbPath))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", "dedup-prof");
            // Same filename ("shared.txt") -> identical FilePolicy title, plus 3 repeated identical segments each (6 segments total, 2 distinct prompts).
            foreach (var sub in new[] { "dirA", "dirB" })
            {
                string fPath = Path.Combine(docsDir, sub, "shared.txt").Replace('\\', '/');
                await seed.UpsertFileAsync(new IndexedFile(0, fPath, "doc", 100, 10, "partial", FilePolicy.DeferredBackfillOnlyDetail, null,
                    [
                        new IndexSegment("chunk", "none", 1, null, "duplicate boilerplate clause alpha", null),
                        new IndexSegment("chunk", "none", 2, null, "duplicate boilerplate clause alpha", null),
                        new IndexSegment("chunk", "none", 3, null, "unique clause beta", null)
                    ]));
            }
        }

        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(caseDir, EnableBackgroundIndexing: false));
        var countingEmb = new Phase1CountingFakeEmbeddings("dedup-prof");
        typeof(DesktopBackend).GetField("embeddings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(backend, countingEmb);

        int processed = await backend.BackfillMissingEmbeddingsAsync(maxSegments: 0);
        Check(processed == 6, $"Expected all 6 deferred segments processed, got {processed}.");
        // Non-generic folders ("dirA", "dirB") emit distinct structural context tags ("[dirA]" vs "[dirB]"), so 6 segments collapse to 4 unique prompts.
        Check(countingEmb.EmbedItems == 4, $"Distinct-context dedup must embed 4 unique prompts across 6 segments, got {countingEmb.EmbedItems}.");

        // Generic container folders ("documents", "files") omit structural tags, so identical titles/excerpts across directories collapse to 2 unique prompts.
        var genericCaseDir = Path.Combine(root, "perf12-backfill-dedup-generic");
        var genericDocsDir = Path.Combine(genericCaseDir, "docs");
        Directory.CreateDirectory(Path.Combine(genericDocsDir, "documents"));
        Directory.CreateDirectory(Path.Combine(genericDocsDir, "files"));
        Directory.CreateDirectory(Path.Combine(genericCaseDir, "index"));
        await new JsonSettingsStore(Path.Combine(genericCaseDir, "settings.json")).SaveAsync(new AppSettings
        {
            Folders = [genericDocsDir],
            SetUp = true,
            BackgroundIndexingEnabled = false
        });

        var genericDbPath = Path.Combine(genericCaseDir, "index", "index.sqlite");
        await using (var seedGeneric = new SqliteIndexRepository(genericDbPath))
        {
            await seedGeneric.InitializeAsync();
            await seedGeneric.SetMetaAsync("profile_id", "dedup-prof");
            foreach (var sub in new[] { "documents", "files" })
            {
                string fPath = Path.Combine(genericDocsDir, sub, "shared.txt").Replace('\\', '/');
                await seedGeneric.UpsertFileAsync(new IndexedFile(0, fPath, "doc", 100, 10, "partial", FilePolicy.DeferredBackfillOnlyDetail, null,
                    [
                        new IndexSegment("chunk", "none", 1, null, "duplicate boilerplate clause alpha", null),
                        new IndexSegment("chunk", "none", 2, null, "duplicate boilerplate clause alpha", null),
                        new IndexSegment("chunk", "none", 3, null, "unique clause beta", null)
                    ]));
            }
        }

        await using var genericBackend = await DesktopBackend.CreateAsync(new DesktopOptions(genericCaseDir, EnableBackgroundIndexing: false));
        var genericCountingEmb = new Phase1CountingFakeEmbeddings("dedup-prof");
        typeof(DesktopBackend).GetField("embeddings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(genericBackend, genericCountingEmb);

        int genericProcessed = await genericBackend.BackfillMissingEmbeddingsAsync(maxSegments: 0);
        Check(genericProcessed == 6, $"Expected all 6 generic-folder deferred segments processed, got {genericProcessed}.");
        Check(genericCountingEmb.EmbedItems == 2, $"Generic-folder exact-prompt dedup must embed only 2 unique prompts across 6 segments, got {genericCountingEmb.EmbedItems}.");
    });

    await Test("PATH-AB-BACKFILL-COALESCER-AND-TIERED-REPRESENTATIVE", async () =>
    {
        Check(BackfillCoalescer.IsArchivePath(@"D:\OneDrive\90-99 归档\2024\report.pdf"), "Chinese archive directory must match.");
        Check(BackfillCoalescer.IsArchivePath(@"C:\data\Archive\sub\book.docx"), "English Archive directory must match.");
        Check(BackfillCoalescer.IsArchivePath(@"C:\data\old_archives\sheet.xlsx"), "Directory containing 'archive' must match.");
        Check(!BackfillCoalescer.IsArchivePath(@"C:\data\archive_notes.txt"), "Filename containing 'archive' must NOT trigger archive folder tier.");
        Check(!BackfillCoalescer.IsArchivePath(@"C:\docs\dirA\shared.txt"), "Normal directory must NOT trigger archive folder tier.");

        // 1. Standard tier (<16 non-archive): chunks remain 1:1; short cells coalesce up to 24
        var stdChunks = Enumerable.Range(1, 3)
            .Select(i => new PendingEmbeddingSegment(i, 1, @"C:\docs\small.txt", "small", $"distinct chunk content #{i}", "chunk"))
            .ToArray();
        Check(BackfillCoalescer.BuildGroups(stdChunks).Count == 3, "Standard <16 non-archive chunks must stay 1:1.");

        var stdCells = Enumerable.Range(1, 20)
            .Select(i => new PendingEmbeddingSegment(100 + i, 2, @"C:\docs\mini.xlsx", "mini", $"R{i}:10", "cells"))
            .ToArray();
        var stdCellGroups = BackfillCoalescer.BuildGroups(stdCells);
        Check(stdCellGroups.Count == 1 && stdCellGroups[0].Segments.Length == 20,
            $"20 short cells must coalesce into 1 group, got {stdCellGroups.Count}.");

        // 2. Mega-fragment tier (>=16 non-archive): cells=64, chunk=24, page=8, single-window body caps & stratified head/tail
        static string BodyOf(string prompt)
        {
            int idx = prompt.IndexOf(" | text: ", StringComparison.Ordinal);
            return idx >= 0 ? prompt[(idx + 9)..] : prompt;
        }
        var megaCells = Enumerable.Range(0, 128)
            .Select(i => new PendingEmbeddingSegment(1000 + i, 10, @"C:\docs\mega.xlsx", "mega",
                new string('x', 40) + $"_CELL_{i:D3}", "cells"))
            .ToArray();
        var megaCellGroups = BackfillCoalescer.BuildGroups(megaCells);
        Check(megaCellGroups.Count == 2 && megaCellGroups.All(g => g.Segments.Length == 64),
            $"128 mega cells must coalesce into 2x64 groups, got {megaCellGroups.Count}.");
        foreach (var g in megaCellGroups)
        {
            string b = BodyOf(g.Prompt);
            Check(b.Length <= BackfillCoalescer.StandardLatinBodyBudget, $"Latin mega cell body exceeded budget: {b.Length}");
            Check(b.Contains("_CELL_000") || b.Contains("_CELL_064"), "Mega cell digest must include block head.");
            Check(b.Contains("_CELL_063") || b.Contains("_CELL_127"), "Mega cell digest must include block tail.");
        }

        var megaCjkChunks = Enumerable.Range(0, 48)
            .Select(i => new PendingEmbeddingSegment(2000 + i, 11, @"C:\docs\big.docx", "big",
                $"第{i}段医疗信息化系统架构说明" + new string('文', 80), "chunk"))
            .ToArray();
        var megaChunkGroups = BackfillCoalescer.BuildGroups(megaCjkChunks);
        Check(megaChunkGroups.Count == 2 && megaChunkGroups.All(g => g.Segments.Length == 24),
            $"48 mega chunks must coalesce into 2x24 groups, got {megaChunkGroups.Count}.");
        foreach (var g in megaChunkGroups)
        {
            string b = BodyOf(g.Prompt);
            Check(b.Length <= BackfillCoalescer.StandardCjkBodyBudget, $"CJK mega chunk body exceeded budget: {b.Length}");
        }

        var megaPages = Enumerable.Range(0, 16)
            .Select(i => new PendingEmbeddingSegment(3000 + i, 12, @"C:\docs\spec.pdf", "spec",
                $"Page {i} specification body " + new string('a', 300), "page"))
            .ToArray();
        var megaPageGroups = BackfillCoalescer.BuildGroups(megaPages);
        Check(megaPageGroups.Count == 2 && megaPageGroups.All(g => g.Segments.Length == 8),
            $"16 mega pages must coalesce into 2x8 groups, got {megaPageGroups.Count}.");

        // 3. Archive tier (>=4 in archive folder): cells=128, chunk=64, page=32 with tighter single-window budgets
        var archCells = Enumerable.Range(0, 128)
            .Select(i => new PendingEmbeddingSegment(4000 + i, 20, @"D:\OneDrive\90-99 归档\old.xlsx", "old",
                $"归档表格第{i}行数据内容记录", "cells"))
            .ToArray();
        var archCellGroups = BackfillCoalescer.BuildGroups(archCells);
        Check(archCellGroups.Count == 1 && archCellGroups[0].Segments.Length == 128,
            $"128 archive cells must coalesce into 1 group, got {archCellGroups.Count}.");
        Check(BodyOf(archCellGroups[0].Prompt).Length <= BackfillCoalescer.ArchiveCjkBodyBudget,
            "Archive CJK body must respect ArchiveCjkBodyBudget.");

        var archChunks = Enumerable.Range(0, 64)
            .Select(i => new PendingEmbeddingSegment(5000 + i, 21, @"D:\OneDrive\90-99 归档\old.docx", "olddoc",
                $"Archive clause {i} " + new string('b', 100), "chunk"))
            .ToArray();
        var archChunkGroups = BackfillCoalescer.BuildGroups(archChunks);
        Check(archChunkGroups.Count == 1 && archChunkGroups[0].Segments.Length == 64,
            $"64 archive chunks must coalesce into 1 group, got {archChunkGroups.Count}.");
        Check(BodyOf(archChunkGroups[0].Prompt).Length <= BackfillCoalescer.ArchiveLatinBodyBudget,
            "Archive Latin body must respect ArchiveLatinBodyBudget.");

        var archPages = Enumerable.Range(0, 32)
            .Select(i => new PendingEmbeddingSegment(6000 + i, 22, @"D:\OneDrive\90-99 归档\old.pdf", "oldpdf",
                $"归档文档第{i}页正文" + new string('字', 120), "page"))
            .ToArray();
        var archPageGroups = BackfillCoalescer.BuildGroups(archPages);
        Check(archPageGroups.Count == 1 && archPageGroups[0].Segments.Length == 32,
            $"32 archive pages must coalesce into 1 group, got {archPageGroups.Count}.");

        // 4. End-to-end BackfillMissingEmbeddingsAsync on 128 mega cells + 64 archive chunks (192 segments -> <= 3 model calls)
        var caseDir = Path.Combine(root, "path-ab-e2e");
        var docsDir = Path.Combine(caseDir, "docs");
        var archDir = Path.Combine(docsDir, "90-99 归档");
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(archDir);
        Directory.CreateDirectory(Path.Combine(caseDir, "index"));
        string megaPath = Path.Combine(docsDir, "mega_ledger.xlsx").Replace('\\', '/');
        string archPath = Path.Combine(archDir, "old_report.docx").Replace('\\', '/');
        await File.WriteAllTextAsync(megaPath, "placeholder");
        await File.WriteAllTextAsync(archPath, "placeholder");
        var settings = new AppSettings { SetUp = true, Folders = [docsDir], BackgroundIndexingEnabled = false };
        await new JsonSettingsStore(Path.Combine(caseDir, "settings.json")).SaveAsync(settings);

        var dbPath = Path.Combine(caseDir, "index", "index.sqlite");
        await using (var seed = new SqliteIndexRepository(dbPath))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", "pathab-prof");
            await seed.UpsertFileAsync(new IndexedFile(0, megaPath, "doc", 100, 10, "partial", FilePolicy.DeferredBackfillOnlyDetail, null,
                Enumerable.Range(1, 128).Select(i => new IndexSegment("cells", "none", i, null, $"row {i} account amount {i * 10} " + new string('z', 40), null)).ToArray()));
            await seed.UpsertFileAsync(new IndexedFile(0, archPath, "doc", 100, 10, "partial", FilePolicy.DeferredBackfillOnlyDetail, null,
                Enumerable.Range(1, 64).Select(i => new IndexSegment("chunk", "none", i, null, $"归档历史条款第{i}条 " + new string('文', 80), null)).ToArray()));
        }

        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(caseDir, EnableBackgroundIndexing: false));
        var countingEmb = new Phase1CountingFakeEmbeddings("pathab-prof");
        typeof(DesktopBackend).GetField("embeddings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(backend, countingEmb);

        int processed = await backend.BackfillMissingEmbeddingsAsync(maxSegments: 0);
        Check(processed == 192, $"Expected all 192 segments backfilled, got {processed}.");
        Check(countingEmb.EmbedItems <= 3, $"Expected <= 3 model calls across 192 segments (>=64x reduction), got {countingEmb.EmbedItems}.");

        await using (var verifyRepo = new SqliteIndexRepository(dbPath, readOnly: true))
        {
            await verifyRepo.InitializeAsync();
            var fMega = await verifyRepo.GetFileAsync(megaPath);
            var fArch = await verifyRepo.GetFileAsync(archPath);
            Check(fMega?.State == "done" && fArch?.State == "done",
                $"Both files must promote to 'done' after backfill, got mega={fMega?.State}, arch={fArch?.State}.");
        }
    });

    await Test("PERF-13-PNG-SINGLEPASS-SECURITY", async () =>
    {
        var caseDir = Path.Combine(root, "perf13-png");
        Directory.CreateDirectory(caseDir);
        static byte[] BuildPng(int w, int h, Func<byte[], byte[]> mutateZlib, bool corruptCrc = false)
        {
            static uint Crc(ReadOnlySpan<byte> data)
            {
                uint c = uint.MaxValue;
                foreach (byte b in data)
                {
                    c ^= b;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
                }
                return ~c;
            }
            static void Chunk(Stream s, string type, byte[] data, bool flipCrc = false)
            {
                Span<byte> hdr = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(hdr, data.Length);
                Encoding.ASCII.GetBytes(type, hdr.Slice(4, 4));
                s.Write(hdr);
                s.Write(data);
                byte[] crcInput = new byte[4 + data.Length];
                hdr.Slice(4, 4).CopyTo(crcInput);
                data.CopyTo(crcInput.AsSpan(4));
                uint sum = Crc(crcInput) ^ (flipCrc ? 1u : 0u);
                Span<byte> sumBytes = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(sumBytes, sum);
                s.Write(sumBytes);
            }
            using var zMs = new MemoryStream();
            using (var z = new System.IO.Compression.ZLibStream(zMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] row = new byte[1 + w * 3];
                for (int x = 0; x < w; x++) { row[1 + x * 3] = (byte)x; row[2 + x * 3] = (byte)(x * 3); }
                for (int y = 0; y < h; y++) z.Write(row);
            }
            byte[] zlibBytes = mutateZlib(zMs.ToArray());
            using var outMs = new MemoryStream();
            outMs.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            byte[] ihdr = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
            ihdr[8] = 8; ihdr[9] = 2;
            Chunk(outMs, "IHDR", ihdr);
            Chunk(outMs, "IDAT", zlibBytes, corruptCrc);
            Chunk(outMs, "IEND", []);
            return outMs.ToArray();
        }

        string validPath = Path.Combine(caseDir, "valid_1600.png");
        await File.WriteAllBytesAsync(validPath, BuildPng(1600, 1200, z => z));
        using (var fs = new FileStream(validPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            WinSight.Infrastructure.Media.NativeMediaPng.ValidateDocumentPage(fs, 1600, 1200, 1600, CancellationToken.None);

        foreach (int trail in new[] { 1, 4, 16 })
        {
            string p = Path.Combine(caseDir, $"trail_{trail}.png");
            await File.WriteAllBytesAsync(p, BuildPng(64, 64, z => [.. z, .. new byte[trail]]));
            using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read);
            bool threw = false;
            try { WinSight.Infrastructure.Media.NativeMediaPng.ValidateDocumentPage(fs, 64, 64, 1600, CancellationToken.None); }
            catch (InvalidDataException ex)
            {
                threw = ex.StackTrace?.Contains("ValidateScanlines", StringComparison.Ordinal) == true;
            }
            Check(threw, $"Trailing {trail}-byte zlib payload must fail in ValidateScanlines.");
        }

        string badCrcPath = Path.Combine(caseDir, "bad_crc.png");
        await File.WriteAllBytesAsync(badCrcPath, BuildPng(64, 64, z => z, corruptCrc: true));
        using (var fs = new FileStream(badCrcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Throws<InvalidDataException>(() => { WinSight.Infrastructure.Media.NativeMediaPng.ValidateDocumentPage(fs, 64, 64, 1600, CancellationToken.None); return Task.CompletedTask; });

        string badAdlerPath = Path.Combine(caseDir, "bad_adler.png");
        await File.WriteAllBytesAsync(badAdlerPath, BuildPng(64, 64, z => { var c = (byte[])z.Clone(); c[^1] ^= 0x55; return c; }));
        using (var fs = new FileStream(badAdlerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Throws<InvalidDataException>(() => { WinSight.Infrastructure.Media.NativeMediaPng.ValidateDocumentPage(fs, 64, 64, 1600, CancellationToken.None); return Task.CompletedTask; });

        // Bad filter byte (filter = 5) in raw scanline
        string badFilterPath = Path.Combine(caseDir, "bad_filter.png");
        using (var badZ = new MemoryStream())
        {
            using (var zs = new System.IO.Compression.ZLibStream(badZ, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                byte[] badRow = new byte[1 + 64 * 3];
                badRow[0] = 5; // invalid filter
                for (int y = 0; y < 64; y++) zs.Write(badRow);
            }
            byte[] bfZlib = badZ.ToArray();
            await File.WriteAllBytesAsync(badFilterPath, BuildPng(64, 64, _ => bfZlib));
            using var fs = new FileStream(badFilterPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            bool threw = false;
            try { WinSight.Infrastructure.Media.NativeMediaPng.ValidateDocumentPage(fs, 64, 64, 1600, CancellationToken.None); }
            catch (InvalidDataException ex)
            {
                threw = ex.StackTrace?.Contains("ValidateScanlines", StringComparison.Ordinal) == true;
            }
            Check(threw, "Bad scanline filter byte must fail in ValidateScanlines.");
        }
    });

    await Test("PERF-ADLER32-AVX2-PARITY", () =>
    {
        static void ScalarAdler32(ReadOnlySpan<byte> data, ref uint a, ref uint b, ref int nmaxRemaining)
        {
            foreach (byte d in data)
            {
                a += d;
                b += a;
                if (--nmaxRemaining == 0)
                {
                    a %= 65521;
                    b %= 65521;
                    nmaxRemaining = 5552;
                }
            }
        }
        var rng = new Random(42);
        int[] lengths = [0, 1, 7, 8, 31, 32, 33, 63, 64, 5551, 5552, 5553, 65536];
        foreach (int len in lengths)
        {
            var buf = new byte[len];
            rng.NextBytes(buf);
            uint sa = 1, sb = 0, va = 1, vb = 0;
            int sn = 5552, vn = 5552;
            ScalarAdler32(buf, ref sa, ref sb, ref sn);
            WinSight.Infrastructure.Media.NativeMediaPng.UpdateAdler32(buf, ref va, ref vb, ref vn);
            sa %= 65521; sb %= 65521; va %= 65521; vb %= 65521;
            Check(sa == va && sb == vb && sn == vn, $"Adler32 single-call mismatch at len={len}: scalar=({sa},{sb},{sn}) vs simd=({va},{vb},{vn}).");

            // Also test chunked streaming across NMAX boundaries
            if (len >= 128)
            {
                uint ca = 1, cb = 0;
                int cn = 5552;
                int pos = 0;
                while (pos < len)
                {
                    int take = Math.Min(len - pos, 137);
                    WinSight.Infrastructure.Media.NativeMediaPng.UpdateAdler32(buf.AsSpan(pos, take), ref ca, ref cb, ref cn);
                    pos += take;
                }
                ca %= 65521; cb %= 65521;
                Check(sa == ca && sb == cb && sn == cn, $"Adler32 chunked mismatch at len={len}.");
            }
        }
        return Task.CompletedTask;
    });

    await Test("PERF-HAMMING-CUTOFF-PARITY", () =>
    {
        var rng = new Random(1337);
        var a = new ulong[CompactVectorIndex.BinaryWords];
        var b = new ulong[CompactVectorIndex.BinaryWords];
        int[] cutoffs = [0, 100, 384, 768];
        for (int trial = 0; trial < 200; trial++)
        {
            for (int w = 0; w < CompactVectorIndex.BinaryWords; w++)
            {
                a[w] = unchecked((ulong)rng.NextInt64());
                b[w] = unchecked((ulong)rng.NextInt64());
            }
            int exact = 0;
            for (int w = 0; w < CompactVectorIndex.BinaryWords; w++)
                exact += System.Numerics.BitOperations.PopCount(a[w] ^ b[w]);
            foreach (int cutoff in cutoffs)
            {
                int approx = CompactVectorIndex.HammingDistanceWithCutoff(a, b, cutoff);
                if (exact < cutoff)
                    Check(approx == exact, $"HammingDistanceWithCutoff missed exact < cutoff ({exact} vs {approx}, cutoff={cutoff}).");
                else
                    Check(approx >= cutoff, $"HammingDistanceWithCutoff returned < cutoff ({approx} < {cutoff}) when exact={exact}.");
            }
        }
        return Task.CompletedTask;
    });

    await InvariantRegressionCases.RunAsync(root, Test);
}
finally
{
    Console.WriteLine(JsonSerializer.Serialize(new { suite = "runtime", passed = results.Count - failed,
        failed, assertions = results }, new JsonSerializerOptions { WriteIndented = true }));
    Directory.Delete(root, recursive: true);
}
return failed == 0 ? 0 : 1;

async Task Test(string id, Func<Task> action)
{
    try { await action(); results.Add(new { id, passed = true }); }
    catch (Exception error)
    {
        failed++;
        results.Add(new { id, passed = false, error = error.GetType().Name + ": " + error.Message });
    }
}
static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}
static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
static void ExpectInvalid(float[] vector)
{
    try { VectorContract.Validate(vector); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Invalid vector accepted.");
}
static string ResolveSelfHostExecutable()
{
    var procPath = Environment.ProcessPath;
    if (!string.IsNullOrEmpty(procPath)
        && !string.Equals(Path.GetFileNameWithoutExtension(procPath), "dotnet", StringComparison.OrdinalIgnoreCase)
        && File.Exists(procPath))
    {
        return procPath;
    }
    var appHost = Path.Combine(AppContext.BaseDirectory, "WinSight.Runtime.Tests.exe");
    if (File.Exists(appHost))
        return appHost;
    throw new FileNotFoundException("Unable to resolve WinSight.Runtime.Tests apphost executable.", appHost);
}
static int ParsePidPayload(string payload, string prefix)
{
    Check(payload.StartsWith(prefix, StringComparison.Ordinal), $"Unexpected worker payload '{payload}'.");
    int pid = int.Parse(payload[prefix.Length..], System.Globalization.CultureInfo.InvariantCulture);
    Check(pid > 0, $"Invalid PID in payload '{payload}'.");
    return pid;
}
static bool IsProcessAlive(int pid)
{
    try
    {
        using var proc = Process.GetProcessById(pid);
        return !proc.HasExited;
    }
    catch (ArgumentException) { return false; }
    catch (InvalidOperationException) { return false; }
}
static async Task<bool> WaitForProcessExitAsync(int pid, int timeoutMs)
{
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
        if (!IsProcessAlive(pid)) return true;
        await Task.Delay(15);
    }
    return !IsProcessAlive(pid);
}
static async Task<int> RunFakePreviewWorkerAsync(string[] workerArgs)
{
    Console.InputEncoding = new UTF8Encoding(false);
    Console.OutputEncoding = new UTF8Encoding(false);
    if (workerArgs is ["--preview-stdio", "--hang-startup", var pidFile])
    {
        var tmpPid = pidFile + ".tmp";
        await File.WriteAllTextAsync(tmpPid, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        File.Move(tmpPid, pidFile, overwrite: true);
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }
    using var stdoutGate = new SemaphoreSlim(1, 1);
    await Console.Out.WriteLineAsync("{\"ready\":true}");
    await Console.Out.FlushAsync();

    int quitDelayMs = 0;
    int pid = Environment.ProcessId;
    var inflight = new ConcurrentBag<Task>();

    string? line;
    while ((line = await Console.In.ReadLineAsync()) is not null)
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        long id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
        string op = root.TryGetProperty("op", out var opEl) ? opEl.GetString() ?? string.Empty : string.Empty;

        switch (op)
        {
            case "quit":
                if (quitDelayMs > 0) await Task.Delay(quitDelayMs);
                return 0;
            case "crash":
                return 1;
            case "hang":
                break;
            case "malformed-ok":
                await WriteRawAsync(stdoutGate, JsonSerializer.Serialize(new { id, ok = true }));
                break;
            case "slow-quit-arm":
                quitDelayMs = 600;
                await WriteReplyAsync(stdoutGate, id, $"armed:{pid}");
                break;
            case "slow-ping":
                inflight.Add(Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(50);
                        await WriteReplyAsync(stdoutGate, id, $"ok:{pid}");
                    }
                    catch { }
                }));
                break;
            default:
                inflight.Add(Task.Run(async () =>
                {
                    try
                    {
                        await WriteReplyAsync(stdoutGate, id, $"ok:{pid}");
                    }
                    catch { }
                }));
                break;
        }
    }
    return 0;

    static Task WriteReplyAsync(SemaphoreSlim gate, long replyId, string payload) =>
        WriteRawAsync(gate, JsonSerializer.Serialize(new { id = replyId, ok = true, payload }));

    static async Task WriteRawAsync(SemaphoreSlim gate, string json)
    {
        await gate.WaitAsync();
        try
        {
            await Console.Out.WriteLineAsync(json);
            await Console.Out.FlushAsync();
        }
        finally
        {
            gate.Release();
        }
    }
}

internal sealed class Phase1FakeEmbeddings(string profileId, string modelName = "fake-model") : IEmbeddingService
{
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new EmbeddingInfo(profileId, 768, "test", modelName, "rev1", "cpu", "validated", ["text"]));
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<EmbeddingResult>>(inputs.Select(_ =>
        {
            var vec = new float[768];
            vec[0] = 1f;
            return new EmbeddingResult(vec);
        }).ToArray());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class Phase1CountingFakeEmbeddings(string profileId) : IEmbeddingService
{
    private int embedItems;
    internal int EmbedItems => Volatile.Read(ref embedItems);
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new EmbeddingInfo(profileId, 768, "test", "fake-model", "rev1", "cpu", "validated", ["text"]));
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
    {
        Interlocked.Add(ref embedItems, inputs.Count);
        return Task.FromResult<IReadOnlyList<EmbeddingResult>>(inputs.Select(_ =>
        {
            var vec = new float[768];
            vec[0] = 1f;
            return new EmbeddingResult(vec);
        }).ToArray());
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class Phase2CountingAnchorExtractor(IContentExtractor inner) : IContentExtractor
{
    private int calls;
    internal int Calls => Volatile.Read(ref calls);
    public bool CanExtract(string path, bool code) => inner.CanExtract(path, code);
    public async Task<ExtractionResult> ExtractAsync(string path, bool code, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls);
        var res = await inner.ExtractAsync(path, code, cancellationToken);
        var anchor = new SourceAnchor(new SourceLocation("pdf-page", Page: 1), "body", [new SearchField("project", "PRJ-1")]);
        var stamped = res.Segments.Select(s => s with { Source = anchor }).ToArray();
        return res with { Segments = stamped };
    }
}

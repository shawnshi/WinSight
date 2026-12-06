using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Core.Updates;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Storage;

internal static class InvariantRegressionCases
{
    internal static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        await test("INV-IB4B-SETTINGS-DEVICE-PATHS-REJECTED", () =>
        {
            foreach (var bad in new[] { @"\\?\C:\docs", @"\\.\C:\docs", @"\\?\UNC\server\share", @"\\.\GLOBALROOT\Device\HarddiskVolume1" })
            {
                bool threw = false;
                try { JsonSettingsStore.Validate(new AppSettings { Folders = [bad] }); }
                catch (InvalidDataException) { threw = true; }
                Check(threw, $"JsonSettingsStore.Validate must reject device/extended path: {bad}");
            }
            return Task.CompletedTask;
        });

        await test("INV-IA8-MAINTENANCE-JOB-STORE-CAP-QUARANTINE-REQUEUE", async () =>
        {
            var dataDir = Path.Combine(root, "inv-ia8");
            var store = new MaintenanceJobStore(dataDir);
            Directory.CreateDirectory(store.Inbox);

            // Corrupt JSON in inbox must be quarantined rather than wedging ClaimNext
            var badFile = Path.Combine(store.Inbox, "000-corrupt.json");
            await File.WriteAllTextAsync(badFile, "{not-valid-json");
            var req1 = await store.SubmitAsync(@"C:\docs\valid", "grant-1");
            var claimed = store.ClaimNext();
            Check(claimed is not null && claimed.Id == req1.Id, "Corrupt JSON must be quarantined so valid job can still be claimed.");
            Check(!File.Exists(badFile), "Corrupt inbox JSON must be quarantined out of inbox.");

            // RequeueClaimed must restore job to inbox
            store.RequeueClaimed(claimed!);
            var reclaimed = store.ClaimNext();
            Check(reclaimed is not null && reclaimed.Id == claimed!.Id, "RequeueClaimed must return claimed job back to inbox.");
            await store.CompleteAsync(reclaimed!, accepted: true, detail: "ok");

            // Fill inbox to 256 cap and ensure 257th throws
            for (int i = 0; i < 256; i++)
                await File.WriteAllTextAsync(Path.Combine(store.Inbox, $"fill-{i:D3}.json"), "{}");
            bool capRejected = false;
            try { await store.SubmitAsync(@"C:\docs\overflow", "grant-1"); }
            catch (InvalidOperationException) { capRejected = true; }
            Check(capRejected, "MaintenanceJobStore must enforce 256 inbox cap.");
        });

        await test("INV-IB5-CLIENT-CONFIG-HTTP-REPLACE-EXISTING", async () =>
        {
            var dir = Path.Combine(root, "inv-ib5");
            Directory.CreateDirectory(dir);
            var cfg = Path.Combine(dir, "mcp.json");
            var bridge = Path.Combine(dir, "winsight-mcp.exe");
            await File.WriteAllBytesAsync(bridge, []);
            await File.WriteAllTextAsync(cfg, """
            {
              "mcpServers": {
                "winsight": {
                  "url": "http://127.0.0.1:4999/mcp/",
                  "headers": { "Authorization": "Bearer ${WINSIGHT_MCP_TOKEN}" }
                }
              }
            }
            """);
            var assistant = new ClientConfigAssistant();
            var blocked = await assistant.PreviewAsync(cfg, bridge, ClientTransport.Http, httpPort: 5000, replaceExisting: false);
            Check(blocked.Blocked, "HTTP mismatch without replaceExisting must be blocked.");
            var allowed = await assistant.PreviewAsync(cfg, bridge, ClientTransport.Http, httpPort: 5000, replaceExisting: true);
            Check(!allowed.Blocked, $"HTTP mismatch with replaceExisting=true must be allowed, got: {allowed.BlockReason}");
        });

        await test("INV-IA4-ID2-ID3-COORDINATOR-SCOPES-POWER-MEMORY", async () =>
        {
            var dir = Path.Combine(root, "inv-coord");
            var sharedRoot = Path.Combine(dir, "shared");
            Directory.CreateDirectory(sharedRoot);
            var sampleFile = Path.Combine(sharedRoot, "shared.md");
            await File.WriteAllTextAsync(sampleFile, "shared doc and code content");

            await using var docRepo = new SqliteIndexRepository(Path.Combine(dir, "doc.sqlite"));
            await using var codeRepo = new SqliteIndexRepository(Path.Combine(dir, "code.sqlite"));
            await docRepo.InitializeAsync();
            await codeRepo.InitializeAsync();

            var settings = new AppSettings
            {
                Folders = [sharedRoot],
                CodeFolders = [sharedRoot],
                ProcessorOnly = true
            };
            bool acPower = false;
            var lowMemSignals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(acPower, false, 90),
                idleTime: () => TimeSpan.Zero,
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 100UL * 1024 * 1024, CommitPercent: 95.0));

            int docProcessed = 0, codeProcessed = 0;
            await using var coord = new BackgroundIndexCoordinator(
                settings,
                (_, _) => Task.CompletedTask,
                _ => { },
                debounce: TimeSpan.FromMilliseconds(20),
                policyPoll: TimeSpan.FromMilliseconds(40),
                repository: docRepo,
                codeRepository: codeRepo,
                hostSignals: lowMemSignals,
                indexPaths: async (_, paths, isCode, ct) =>
                {
                    if (isCode) Interlocked.Add(ref codeProcessed, paths.Count);
                    else Interlocked.Add(ref docProcessed, paths.Count);
                    var repo = isCode ? codeRepo : docRepo;
                    await repo.AckTasksAsync(paths, ct);
                });

            await Task.Delay(150);
            Check(Volatile.Read(ref docProcessed) == 0 && Volatile.Read(ref codeProcessed) == 0,
                "I-D3: Coordinator must stay idle when injected HostSignals reports IsAcPower=false with ProcessorOnly=true.");

            // Flip AC power true under severe memory pressure (I-D2) + overlapping doc/code roots (I-A4)
            acPower = true;
            coord.RequestReconciliation();
            var deadline = Environment.TickCount64 + 4000;
            while ((Volatile.Read(ref docProcessed) == 0 || Volatile.Read(ref codeProcessed) == 0) && Environment.TickCount64 < deadline)
                await Task.Delay(25);
            Check(Volatile.Read(ref docProcessed) > 0 && Volatile.Read(ref codeProcessed) > 0,
                $"I-D2/I-A4: Expected both doc ({docProcessed}) and code ({codeProcessed}) queues drained under memory pressure.");
        });

        await test("INV-B19-UPDATE-CHECKER-REDIRECT-AND-USERINFO", async () =>
        {
            using var redirHandler = new MockRedirectHandler(_ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                r.Headers.Location = new Uri("http://insecure.example.org/feed.json");
                return r;
            });
            var resHttp = await UpdateChecker.CheckAsync("https://updates.example.org/feed.json", "1.0.0", redirHandler);
            Check(!resHttp.Checked && !resHttp.UpdateAvailable, "HTTP redirect target must be rejected.");

            using var userinfoHandler = new MockRedirectHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"version":"9.9.9","url":"https://user:pass@updates.example.org/app.exe"}""", Encoding.UTF8, "application/json")
                });
            var resUserinfo = await UpdateChecker.CheckAsync("https://updates.example.org/feed.json", "1.0.0", userinfoHandler);
            Check(!resUserinfo.Checked && !resUserinfo.UpdateAvailable, "DownloadUrl containing userinfo must be rejected.");

            using var loopbackHandler = new MockRedirectHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"version":"9.9.9","url":"https://127.0.0.1/app.exe"}""", Encoding.UTF8, "application/json")
                });
            var resLoopback = await UpdateChecker.CheckAsync("https://updates.example.org/feed.json", "1.0.0", loopbackHandler);
            Check(!resLoopback.Checked && !resLoopback.UpdateAvailable, "Loopback IP DownloadUrl must be rejected.");
        });

        await test("INV-B20-DIAGNOSTICS-REDACT-FEED-AND-URLENCODED", async () =>
        {
            var dataDir = Path.Combine(root, "inv-b20");
            Directory.CreateDirectory(dataDir);
            await File.WriteAllTextAsync(Path.Combine(dataDir, "settings.json"),
                """{"updateFeedUrl":"https://alice:secretToken@internal.example.org/feed.json"}""");
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var encodedProfile = Uri.EscapeDataString(profile);
            var zipPath = Path.Combine(root, "inv-b20.zip");
            DiagnosticsBundle.Create(dataDir, zipPath, new Dictionary<string, string>
            {
                ["extra.txt"] = "uri=" + encodedProfile
            });
            using var zip = ZipFile.OpenRead(zipPath);
            using var settingsReader = new StreamReader(zip.GetEntry("settings.json")!.Open());
            var scrubbed = await settingsReader.ReadToEndAsync();
            Check(!scrubbed.Contains("secretToken", StringComparison.Ordinal) && !scrubbed.Contains("alice", StringComparison.Ordinal),
                $"updateFeedUrl credentials leaked in diagnostics bundle: {scrubbed}");
            using var extraReader = new StreamReader(zip.GetEntry("extra.txt")!.Open());
            var extraText = await extraReader.ReadToEndAsync();
            Check(!extraText.Contains(encodedProfile, StringComparison.OrdinalIgnoreCase) || encodedProfile.Length < 4,
                "URL-encoded user profile path must be redacted in diagnostics bundle.");
        });
    }

    private sealed class MockRedirectHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

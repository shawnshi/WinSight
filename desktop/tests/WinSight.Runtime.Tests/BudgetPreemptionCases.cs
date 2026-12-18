using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Storage;

internal static class BudgetPreemptionCases
{
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        await test("S2-BUDGET-AC-IDLE AC with idle >= 5min grants backfill 2/1 and complex 1/0", () =>
        {
            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(6),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            var controller = new ResourceBudgetController(signals);
            var budgets = controller.ComputeBudgets();

            Require(budgets.Count == 4, "Expected 4 budget states.");
            var query = budgets.First(b => b.Class == "InteractiveQuery");
            Require(query.ExtractConcurrency == 1 && query.InferenceConcurrency == 1 && query.State == "active",
                "InteractiveQuery should be 1/1 active.");

            var newFile = budgets.First(b => b.Class == "NewFileIndex");
            Require(newFile.ExtractConcurrency == 1 && newFile.InferenceConcurrency == 1 && newFile.State == "active",
                "NewFileIndex should be 1/1 active.");

            var backfill = budgets.First(b => b.Class == "Backfill");
            Require(backfill.ExtractConcurrency == 2 && backfill.InferenceConcurrency == 1 && backfill.State == "active",
                "Backfill should be 2/1 active under AC + idle.");

            var complex = budgets.First(b => b.Class == "ComplexParse");
            Require(complex.ExtractConcurrency == 1 && complex.InferenceConcurrency == 0 && complex.State == "active",
                "ComplexParse should be 1/0 active under AC + idle.");

            return Task.CompletedTask;
        });

        await test("S2-BUDGET-AC-ACTIVE AC with active user (<5min idle) pauses backfill and complex parse", () =>
        {
            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(1),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            var controller = new ResourceBudgetController(signals);
            var budgets = controller.ComputeBudgets();

            var backfill = budgets.First(b => b.Class == "Backfill");
            Require(backfill.ExtractConcurrency == 0 && backfill.InferenceConcurrency == 0 && backfill.State == "paused:idle",
                "Backfill should be paused:idle when user is active.");

            var complex = budgets.First(b => b.Class == "ComplexParse");
            Require(complex.ExtractConcurrency == 0 && complex.InferenceConcurrency == 0 && complex.State == "paused:idle",
                "ComplexParse should be paused:idle when user is active.");

            return Task.CompletedTask;
        });

        await test("S2-BUDGET-BATTERY Battery stops backfill and complex parse with paused:battery", () =>
        {
            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: false, IsBatterySaver: false, BatteryPercent: 75),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            var controller = new ResourceBudgetController(signals);
            var budgets = controller.ComputeBudgets();

            var newFile = budgets.First(b => b.Class == "NewFileIndex");
            Require(newFile.ExtractConcurrency == 1 && newFile.InferenceConcurrency == 1 && newFile.State == "active",
                "NewFileIndex should remain 1/1 active on battery.");

            var backfill = budgets.First(b => b.Class == "Backfill");
            Require(backfill.ExtractConcurrency == 0 && backfill.InferenceConcurrency == 0 && backfill.State == "paused:battery",
                "Backfill should be paused:battery on battery power.");

            var complex = budgets.First(b => b.Class == "ComplexParse");
            Require(complex.ExtractConcurrency == 0 && complex.InferenceConcurrency == 0 && complex.State == "paused:battery",
                "ComplexParse should be paused:battery on battery power.");

            return Task.CompletedTask;
        });

        await test("S2-BUDGET-ENERGY-SAVER Saver or low battery (<20%) pauses with paused:power", () =>
        {
            // Case A: Saver active
            var saverSignals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: false, IsBatterySaver: true, BatteryPercent: 50),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            var saverController = new ResourceBudgetController(saverSignals);
            var saverBudgets = saverController.ComputeBudgets();

            var backfillA = saverBudgets.First(b => b.Class == "Backfill");
            Require(backfillA.State == "paused:power", "Saver must yield paused:power for backfill.");
            var complexA = saverBudgets.First(b => b.Class == "ComplexParse");
            Require(complexA.State == "paused:power", "Saver must yield paused:power for complex parse.");

            // Case B: Low battery < 20%
            var lowBatterySignals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: false, IsBatterySaver: false, BatteryPercent: 15),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            var lowBatteryController = new ResourceBudgetController(lowBatterySignals);
            var lowBatteryBudgets = lowBatteryController.ComputeBudgets();

            var backfillB = lowBatteryBudgets.First(b => b.Class == "Backfill");
            Require(backfillB.State == "paused:power", "Low battery < 20% must yield paused:power for backfill.");
            var complexB = lowBatteryBudgets.First(b => b.Class == "ComplexParse");
            Require(complexB.State == "paused:power", "Low battery < 20% must yield paused:power for complex parse.");

            return Task.CompletedTask;
        });

        await test("S2-BUDGET-MEMORY-PRESSURE Memory pressure halves non-interactive concurrency and appends :memory", () =>
        {
            var memoryPressureFired = false;
            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 500UL * 1024 * 1024, CommitPercent: 88.0));

            var controller = new ResourceBudgetController(signals, onMemoryPressure: () => { memoryPressureFired = true; });
            var budgets = controller.ComputeBudgets();

            Require(memoryPressureFired, "Memory pressure callback must be invoked.");

            var query = budgets.First(b => b.Class == "InteractiveQuery");
            Require(query.ExtractConcurrency == 1 && query.InferenceConcurrency == 1 && query.State == "active",
                "InteractiveQuery is interactive and must NOT be halved or tagged :memory.");

            var newFile = budgets.First(b => b.Class == "NewFileIndex");
            Require(newFile.ExtractConcurrency == 0 && newFile.InferenceConcurrency == 0 && newFile.State == "active:memory",
                "NewFileIndex 1/1 must halve to 0/0 and append :memory.");

            var backfill = budgets.First(b => b.Class == "Backfill");
            Require(backfill.ExtractConcurrency == 1 && backfill.InferenceConcurrency == 0 && backfill.State == "active:memory",
                "Backfill 2/1 must halve to 1/0 and append :memory.");

            var complex = budgets.First(b => b.Class == "ComplexParse");
            Require(complex.ExtractConcurrency == 0 && complex.InferenceConcurrency == 0 && complex.State == "active:memory",
                "ComplexParse 1/0 must halve to 0/0 and append :memory.");

            return Task.CompletedTask;
        });

        await test("S2-PREEMPTION-SEARCH-CANCELS-BACKFILL-INFERENCE Interactive query cancels inflight backfill inference token", () =>
        {
            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            var controller = new ResourceBudgetController(signals);
            var tokenBefore = controller.BackfillInferenceToken;
            Require(!tokenBefore.IsCancellationRequested, "Token should be live before preemption.");

            controller.PreemptForInteractiveQuery();

            Require(tokenBefore.IsCancellationRequested, "Inflight backfill token must be canceled by interactive query.");
            var tokenAfter = controller.BackfillInferenceToken;
            Require(!tokenAfter.IsCancellationRequested, "Fresh backfill token must be live after preemption.");

            return Task.CompletedTask;
        });

        await test("P1-BUDGET-HARDWARE-TIERS scales idle concurrency for Standard and Workstation hardware", () =>
        {
            const ulong GiB = 1024UL * 1024 * 1024;
            var stdSignals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * GiB, CommitPercent: 40.0),
                hardwareProfile: () => new SystemHardwareProfile(TotalPhysicalBytes: 16UL * GiB, LogicalProcessorCount: 8));
            var stdBudgets = new ResourceBudgetController(stdSignals).ComputeBudgets();
            var stdBackfill = stdBudgets.First(b => b.Class == "Backfill");
            var stdComplex = stdBudgets.First(b => b.Class == "ComplexParse");
            Require(stdBackfill.ExtractConcurrency == 3 && stdComplex.ExtractConcurrency == 2,
                $"Expected Standard tier 3/2, got {stdBackfill.ExtractConcurrency}/{stdComplex.ExtractConcurrency}.");

            var wsSignals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 12UL * GiB, CommitPercent: 40.0),
                hardwareProfile: () => new SystemHardwareProfile(TotalPhysicalBytes: 32UL * GiB, LogicalProcessorCount: 20));
            var wsBudgets = new ResourceBudgetController(wsSignals).ComputeBudgets();
            var wsBackfill = wsBudgets.First(b => b.Class == "Backfill");
            var wsComplex = wsBudgets.First(b => b.Class == "ComplexParse");
            Require(wsBackfill.ExtractConcurrency == 4 && wsComplex.ExtractConcurrency == 3,
                $"Expected Workstation tier 4/3, got {wsBackfill.ExtractConcurrency}/{wsComplex.ExtractConcurrency}.");

            return Task.CompletedTask;
        });

        await test("P1-BUDGET-NPU-QUIET enables active:npu-quiet on healthy AC and falls back to paused:idle under memory/commit limits", () =>
        {
            const ulong GiB = 1024UL * 1024 * 1024;
            bool npuAvailable = true;
            ulong availMem = 8UL * GiB;
            double commitPct = 55.0;

            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(1),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: availMem, CommitPercent: commitPct),
                hardwareProfile: () => new SystemHardwareProfile(TotalPhysicalBytes: 32UL * GiB, LogicalProcessorCount: 20),
                npuQuietAvailable: () => npuAvailable);
            var controller = new ResourceBudgetController(signals);

            var healthy = controller.ComputeBudgets();
            var backfillHealthy = healthy.First(b => b.Class == "Backfill");
            var complexHealthy = healthy.First(b => b.Class == "ComplexParse");
            Require(backfillHealthy.ExtractConcurrency == 1 && backfillHealthy.InferenceConcurrency == 1 && backfillHealthy.State == "active:npu-quiet",
                $"Expected active:npu-quiet 1/1, got {backfillHealthy.ExtractConcurrency}/{backfillHealthy.InferenceConcurrency} {backfillHealthy.State}.");
            Require(complexHealthy.State == "paused:idle", "ComplexParse must stay paused:idle during active user NPU quiet backfill.");

            // Low available RAM (< 4 GiB) must fall back to paused:idle
            availMem = 3UL * GiB;
            var lowAvail = controller.ComputeBudgets().First(b => b.Class == "Backfill");
            Require(lowAvail.State == "paused:idle" && lowAvail.InferenceConcurrency == 0,
                $"Expected paused:idle below 4 GiB, got {lowAvail.State}.");

            // High commit (>= 75%) must fall back to paused:idle
            availMem = 8UL * GiB;
            commitPct = 76.0;
            var highCommit = controller.ComputeBudgets().First(b => b.Class == "Backfill");
            Require(highCommit.State == "paused:idle" && highCommit.InferenceConcurrency == 0,
                $"Expected paused:idle at commit >= 75%, got {highCommit.State}.");

            return Task.CompletedTask;
        });

        await test("S2-BATTERY-PRIORITIZE-RECENT-SMALL-FILES Prioritizes recent small files on battery", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var dir = Path.Combine(root, "prio-test");
            Directory.CreateDirectory(dir);

            var oldLarge = Path.Combine(dir, "old-large.txt");
            var recentLarge = Path.Combine(dir, "recent-large.txt");
            var recentSmall = Path.Combine(dir, "recent-small.txt");

            File.WriteAllBytes(oldLarge, new byte[50000]);
            File.SetLastWriteTimeUtc(oldLarge, DateTime.UtcNow.AddHours(-2));

            File.WriteAllBytes(recentLarge, new byte[50000]);
            File.SetLastWriteTimeUtc(recentLarge, DateTime.UtcNow);

            File.WriteAllBytes(recentSmall, new byte[1000]);
            File.SetLastWriteTimeUtc(recentSmall, DateTime.UtcNow);

            var tasks = new List<IndexTask>
            {
                new IndexTask(oldLarge, dir, false, "Add", null, "Ready", 0, now, now),
                new IndexTask(recentLarge, dir, false, "Add", null, "Ready", 0, now, now),
                new IndexTask(recentSmall, dir, false, "Add", null, "Ready", 0, now, now)
            };

            var prioritized = IncrementalIndexQueue.PrioritizeRecentSmallFiles(tasks);

            Require(prioritized[0].Path == recentSmall, "Recent small file should come first.");
            Require(prioritized[1].Path == recentLarge, "Recent large file should come second.");
            Require(prioritized[2].Path == oldLarge, "Old large file should come last.");

            return Task.CompletedTask;
        });

        await test("S2-RESUME-FORCES-RECONCILE Resume forces root reconcile and updates LastReconcileUtc", async () =>
        {
            var watched = Path.Combine(root, "resume-watch");
            Directory.CreateDirectory(watched);
            var preFile = Path.Combine(watched, "pre.txt");
            await File.WriteAllTextAsync(preFile, "pre");

            await using var repo = new SqliteIndexRepository(Path.Combine(root, "resume-test.sqlite"));
            await repo.InitializeAsync();

            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            await using var coordinator = new BackgroundIndexCoordinator(
                new AppSettings { Folders = [watched], ProcessorOnly = false },
                (request, token) => Task.CompletedTask,
                error => { },
                debounce: TimeSpan.FromMilliseconds(40),
                repository: repo,
                hostSignals: signals);

            // Wait for initial reconcile
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && coordinator.Queue?.LastReconcileUtc is null)
            {
                await Task.Delay(50);
            }

            var firstReconcile = coordinator.Queue?.LastReconcileUtc;
            Require(firstReconcile is not null, "Queue should have completed initial reconcile.");

            await Task.Delay(100);
            var resumeFile = Path.Combine(watched, "missed-on-resume.txt");
            await File.WriteAllTextAsync(resumeFile, "missed");

            // Explicitly trigger resume
            await coordinator.HandleResumeAsync();

            var secondReconcile = coordinator.Queue?.LastReconcileUtc;
            Require(secondReconcile is not null && secondReconcile > firstReconcile,
                "Resume must force a new reconcile pass.");

            var task = await repo.GetTaskAsync(FilePolicy.Normalize(resumeFile));
            Require(task is not null, "Forced reconcile on resume must have enqueued the missed file.");
        });

        await test("S2-QUEUE-STATUS-REAL-COUNTS Returns accurate counts, overflows, dropped, and budgets", async () =>
        {
            var dir = Path.Combine(root, "status-test");
            Directory.CreateDirectory(dir);
            await using var repo = new SqliteIndexRepository(Path.Combine(root, "status-test.sqlite"));
            await repo.InitializeAsync();

            var now = DateTimeOffset.UtcNow;
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "p1.txt"), dir, false, "Add", null, "Pending", 0, now, now));
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "s1.txt"), dir, false, "Add", null, "Stabilizing", 0, now, now));
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "r1.txt"), dir, false, "Add", null, "Ready", 0, now, now));
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "r2.txt"), dir, false, "Add", null, "Ready", 0, now, now));
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "run1.txt"), dir, false, "Add", null, "Running", 0, now, now));
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "f1.txt"), dir, false, "Add", null, "Failed", 0, now, now));
            await repo.EnqueueIndexTaskAsync(new IndexTask(Path.Combine(dir, "d1.txt"), dir, false, "Add", null, "Deferred", 0, now, now));

            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100),
                idleTime: () => TimeSpan.FromMinutes(10),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: 8UL * 1024 * 1024 * 1024, CommitPercent: 40.0));

            await using var coordinator = new BackgroundIndexCoordinator(
                new AppSettings { Folders = [dir], ProcessorOnly = false },
                (request, token) => Task.CompletedTask,
                error => { },
                repository: repo,
                hostSignals: signals);

            coordinator.Queue?.OnWatcherError(dir, new Exception("synthetic overflow"));

            var status = await coordinator.GetIndexingQueueStatusAsync();

            Require(status.Pending == 1, $"Expected Pending=1, got {status.Pending}");
            Require(status.Stabilizing == 1, $"Expected Stabilizing=1, got {status.Stabilizing}");
            Require(status.Ready == 2, $"Expected Ready=2, got {status.Ready}");
            Require(status.Running == 1, $"Expected Running=1, got {status.Running}");
            Require(status.Failed == 1, $"Expected Failed=1, got {status.Failed}");
            Require(status.Deferred == 1, $"Expected Deferred=1, got {status.Deferred}");
            Require(status.WatcherOverflows == 1, $"Expected WatcherOverflows=1, got {status.WatcherOverflows}");
            // The status must expose the queue's real USN state, not a placeholder.
            Require(!string.IsNullOrWhiteSpace(status.UsnState) && status.UsnState != "not-implemented",
                $"Expected a real USN state, got {status.UsnState}");
            Require(status.Budgets.Count == 4, $"Expected 4 budgets, got {status.Budgets.Count}");
        });

        await test("P2-BUDGET-BATTERY-NPU-QUIET gates battery NPU quiet backfill behind opt-in, >=60% charge, no saver, and healthy RAM", () =>
        {
            const ulong GiB = 1024UL * 1024 * 1024;
            bool allowBatteryNpu = false;
            bool isSaver = false;
            int batteryPct = 80;
            ulong availMem = 8UL * GiB;
            double commitPct = 50.0;
            bool npuAvailable = true;

            var signals = new HostSignals(
                powerStatus: () => new SystemPowerInfo(IsAcPower: false, IsBatterySaver: isSaver, BatteryPercent: batteryPct),
                idleTime: () => TimeSpan.FromMinutes(1),
                memoryStatus: () => new SystemMemoryInfo(AvailablePhysicalBytes: availMem, CommitPercent: commitPct),
                hardwareProfile: () => new SystemHardwareProfile(TotalPhysicalBytes: 32UL * GiB, LogicalProcessorCount: 20),
                npuQuietAvailable: () => npuAvailable);

            var controller = new ResourceBudgetController(signals, allowBatteryNpuQuietBackfill: () => allowBatteryNpu);

            var defaultOff = controller.ComputeBudgets().First(b => b.Class == "Backfill");
            Require(defaultOff.State == "paused:battery" && defaultOff.InferenceConcurrency == 0,
                $"Opt-in default off must stay paused:battery, got {defaultOff.State}.");

            allowBatteryNpu = true;
            var batteryActive = controller.ComputeBudgets();
            var bfActive = batteryActive.First(b => b.Class == "Backfill");
            var cpActive = batteryActive.First(b => b.Class == "ComplexParse");
            Require(bfActive.ExtractConcurrency == 1 && bfActive.InferenceConcurrency == 1 && bfActive.State == "active:npu-quiet-battery",
                $"Expected active:npu-quiet-battery 1/1, got {bfActive.ExtractConcurrency}/{bfActive.InferenceConcurrency} {bfActive.State}.");
            Require(cpActive.State == "paused:battery" && cpActive.ExtractConcurrency == 0,
                $"ComplexParse must remain paused:battery, got {cpActive.State}.");

            batteryPct = 59;
            var lowCharge = controller.ComputeBudgets().First(b => b.Class == "Backfill");
            Require(lowCharge.State == "paused:battery" && lowCharge.InferenceConcurrency == 0,
                $"Charge 59% must stay paused:battery, got {lowCharge.State}.");

            batteryPct = 85;
            isSaver = true;
            var saverOn = controller.ComputeBudgets().First(b => b.Class == "Backfill");
            Require(saverOn.State == "paused:power" && saverOn.InferenceConcurrency == 0,
                $"Battery saver active must pause with paused:power, got {saverOn.State}.");

            isSaver = false;
            availMem = 3UL * GiB;
            var lowRam = controller.ComputeBudgets().First(b => b.Class == "Backfill");
            Require(lowRam.State == "paused:battery" && lowRam.InferenceConcurrency == 0,
                $"Available RAM < 4 GiB must stay paused:battery, got {lowRam.State}.");

            return Task.CompletedTask;
        });

        await test("P2-ADMISSION-PREFLIGHT-LEDGER enforces cross-host RAM budget, 16GB/8GB OCR scaling, and 50% NPU shared cap", () =>
        {
            const ulong MiB = 1024UL * 1024;
            const ulong GiB = 1024UL * MiB;

            // 1. Healthy 32 GB workstation: admits 2 OCR workers with trim not needed
            var wsSnap = CrossHostMemoryAdmission.Evaluate(
                new SystemMemoryInfo(12UL * GiB, 45.0),
                new SystemHardwareProfile(32UL * GiB, 20),
                new ResidentHostState(EmbeddingActive: true, RerankerActive: false, OcrWorkerSlots: 0, PreviewServerActive: false, NpuQuietActive: false),
                requestedExtraBytes: 520UL * MiB);
            Require(wsSnap.RecommendedOcrWorkers == 2 && !wsSnap.TrimRecommended && wsSnap.Verdict == "admitted",
                $"Expected 32GB workstation admitted/2 OCR, got {wsSnap.Verdict}/{wsSnap.RecommendedOcrWorkers}.");
            Require(wsSnap.NpuSharedCapBytes == 16UL * GiB,
                $"Expected 16 GiB 50% NPU shared cap, got {wsSnap.NpuSharedCapBytes}.");

            // 2. 8 GB constrained host forces single OCR worker even before pressure
            var constrainedSnap = CrossHostMemoryAdmission.Evaluate(
                new SystemMemoryInfo(4UL * GiB, 55.0),
                new SystemHardwareProfile(8UL * GiB, 8),
                new ResidentHostState(EmbeddingActive: false, RerankerActive: false, OcrWorkerSlots: 0, PreviewServerActive: false, NpuQuietActive: false));
            Require(constrainedSnap.RecommendedOcrWorkers == 1 && constrainedSnap.Verdict == "degrade-single-ocr",
                $"Expected 8GB constrained degrade-single-ocr/1, got {constrainedSnap.Verdict}/{constrainedSnap.RecommendedOcrWorkers}.");

            // 3. 16 GB host with Embedding + Reranker warm and 1.5 GiB available requesting 520 MiB OCR -> trim-before-admit & 1 OCR
            var tightSnap = CrossHostMemoryAdmission.Evaluate(
                new SystemMemoryInfo(1536UL * MiB, 84.0),
                new SystemHardwareProfile(16UL * GiB, 12),
                new ResidentHostState(EmbeddingActive: true, RerankerActive: true, OcrWorkerSlots: 0, PreviewServerActive: false, NpuQuietActive: false),
                requestedExtraBytes: 520UL * MiB);
            Require(tightSnap.TrimRecommended && tightSnap.RecommendedOcrWorkers == 1 && tightSnap.Verdict == "trim-before-admit",
                $"Expected tight host trim-before-admit/1, got {tightSnap.Verdict}/{tightSnap.RecommendedOcrWorkers} (trim={tightSnap.TrimRecommended}).");

            // 4. NPU request exceeding 50% shared memory cap on 32 GB (16 GiB limit) is denied
            var npuDenied = CrossHostMemoryAdmission.Evaluate(
                new SystemMemoryInfo(16UL * GiB, 35.0),
                new SystemHardwareProfile(32UL * GiB, 20),
                new ResidentHostState(EmbeddingActive: true, RerankerActive: false, OcrWorkerSlots: 0, PreviewServerActive: false, NpuQuietActive: true),
                requestedNpuBytes: 16UL * GiB);
            Require(npuDenied.Verdict == "denied-npu-shared-cap" && !npuDenied.TrimRecommended,
                $"Expected denied-npu-shared-cap, got {npuDenied.Verdict}.");

            return Task.CompletedTask;
        });

        await test("P2-NPU-DRIVER-BASELINE-PARSE evaluates four-part driver versions and probes host safely", () =>
        {
            Require(HostSignals.EvaluateAmdXdna2Baseline("AMD", @"PCI\VEN_1022&DEV_17F0", "32.0.20102.4480") == true,
                "32.0.20102.4480 must meet >= 32.0.203.311 baseline.");
            Require(HostSignals.EvaluateAmdXdna2Baseline("AMD", @"PCI\VEN_1022&DEV_17F0", "32.0.203.311") == true,
                "Exact 32.0.203.311 baseline must pass.");
            Require(HostSignals.EvaluateAmdXdna2Baseline("AMD", @"PCI\VEN_1022&DEV_17F0", "32.0.203.310") == false,
                "32.0.203.310 must fail baseline check.");
            Require(HostSignals.EvaluateAmdXdna2Baseline("Intel Corporation", @"PCI\VEN_8086&DEV_7D1D", "32.0.100.1234") is null,
                "Non-AMD NPU must return null baseline verdict.");
            Require(HostSignals.CompareFourPartVersion("invalid-ver", 32, 0, 203, 311) is null,
                "Malformed driver version must return null.");

            var hostProbe = HostSignals.ProbeNpuDriverDiagnostic();
            Require(hostProbe is not null && !string.IsNullOrWhiteSpace(hostProbe.Status) && !string.IsNullOrWhiteSpace(hostProbe.DeviceName),
                "Host NPU diagnostic probe must return a non-empty status without throwing.");

            return Task.CompletedTask;
        });

        await test("P2-SETTINGS-BATTERY-NPU-QUIET-ROUNDTRIP defaults legacy settings to false and persists true", async () =>
        {
            var settingsPath = Path.Combine(root, "battery-npu-settings.json");
            await File.WriteAllTextAsync(settingsPath, """
            {
              "version": 1,
              "revision": 3,
              "folders": [],
              "skipped": [],
              "skipTypes": [],
              "codeFolders": [],
              "codeSkipped": []
            }
            """);

            var store = new WinSight.Infrastructure.Configuration.JsonSettingsStore(settingsPath);
            var loadedLegacy = await store.LoadAsync();
            Require(!loadedLegacy.AllowBatteryNpuQuietBackfill,
                "Legacy settings without allowBatteryNpuQuietBackfill must default to false.");

            loadedLegacy.AllowBatteryNpuQuietBackfill = true;
            await store.SaveAsync(loadedLegacy);

            var reloaded = await store.LoadAsync();
            Require(reloaded.AllowBatteryNpuQuietBackfill,
                "AllowBatteryNpuQuietBackfill=true must persist across roundtrip.");
        });
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

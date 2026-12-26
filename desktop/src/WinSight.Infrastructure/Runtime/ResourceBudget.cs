using WinSight.Core;

namespace WinSight.Infrastructure.Runtime;

public enum HardwareTier
{
    Constrained,
    Standard,
    Workstation
}

public sealed record ResidentHostState(
    bool EmbeddingActive,
    bool RerankerActive,
    int OcrWorkerSlots,
    bool PreviewServerActive,
    bool NpuQuietActive);

public static class CrossHostMemoryAdmission
{
    private const ulong MiB = 1024UL * 1024;
    private const ulong GiB = 1024UL * MiB;

    public const ulong EmbeddingTextResidentBytes = 440UL * MiB;
    public const ulong RerankerResidentBytes = 640UL * MiB;
    public const ulong OcrWorkerSlotBytes = 260UL * MiB;
    public const ulong PreviewServerBytes = 120UL * MiB;
    // Calibrated against actual host measurements:
    // b4_s128 NPU quiet session ~480 MiB; full s256 co-process adds ~2.17 GiB (2220 MiB).
    public const ulong NpuQuietSessionBytes = 480UL * MiB;
    public const ulong NpuS256ResidentBytes = 2220UL * MiB;
    public const ulong WebView2ReserveBytes = 280UL * MiB;

    public static long ComputeRecommendedSqliteReaderMmapBytes(ulong totalPhysicalBytes, ulong availablePhysicalBytes)
    {
        if (totalPhysicalBytes == 0 || availablePhysicalBytes < 2UL * GiB)
            return 0L;
        if (availablePhysicalBytes < 4UL * GiB || totalPhysicalBytes < 16UL * GiB)
            return (long)(256UL * MiB);
        if (totalPhysicalBytes < 32UL * GiB)
            return (long)(512UL * MiB);
        return (long)(1024UL * MiB);
    }

    public static MemoryAdmissionSnapshot Evaluate(
        SystemMemoryInfo memory,
        SystemHardwareProfile hardware,
        ResidentHostState resident,
        ulong requestedExtraBytes = 0,
        ulong requestedNpuBytes = 0,
        ulong mmapBudgetBytes = 0,
        bool webView2Active = false)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(resident);

        var activeHosts = new List<ResidentHostEstimate>(5);
        ulong estimatedResident = 0;
        ulong currentNpuBytes = 0;

        if (resident.EmbeddingActive)
        {
            activeHosts.Add(new ResidentHostEstimate("EmbeddingHost", (long)EmbeddingTextResidentBytes, 1));
            estimatedResident += EmbeddingTextResidentBytes;
        }
        if (resident.RerankerActive)
        {
            activeHosts.Add(new ResidentHostEstimate("RerankerGraph", (long)RerankerResidentBytes, 1));
            estimatedResident += RerankerResidentBytes;
        }
        int ocrSlots = Math.Max(0, resident.OcrWorkerSlots);
        if (ocrSlots > 0)
        {
            ulong ocrBytes = (ulong)ocrSlots * OcrWorkerSlotBytes;
            activeHosts.Add(new ResidentHostEstimate("OcrHostPool", (long)ocrBytes, ocrSlots));
            estimatedResident += ocrBytes;
        }
        if (resident.PreviewServerActive)
        {
            activeHosts.Add(new ResidentHostEstimate("PreviewHost", (long)PreviewServerBytes, 1));
            estimatedResident += PreviewServerBytes;
        }
        if (resident.NpuQuietActive)
        {
            activeHosts.Add(new ResidentHostEstimate("NpuQuietSession", (long)NpuQuietSessionBytes, 1));
            estimatedResident += NpuQuietSessionBytes;
            currentNpuBytes += NpuQuietSessionBytes;
        }
        if (webView2Active)
        {
            activeHosts.Add(new ResidentHostEstimate("WebView2Preview", (long)WebView2ReserveBytes, 1));
            estimatedResident += WebView2ReserveBytes;
        }
        if (mmapBudgetBytes > 0)
        {
            // Cap accounting for OS-reclaimable reader mmap working set at 25% of budget
            ulong activeMmapEstimate = mmapBudgetBytes / 4;
            activeHosts.Add(new ResidentHostEstimate("SqliteReaderMmap", (long)activeMmapEstimate, 1));
            estimatedResident += activeMmapEstimate;
        }

        ulong totalPhysical = hardware.TotalPhysicalBytes;
        ulong npuSharedCap = totalPhysical / 2;
        ulong osFloor = totalPhysical > 0
            ? Math.Clamp(totalPhysical / 8, 2UL * GiB, 4UL * GiB)
            : 2UL * GiB;
        ulong staticBudget = totalPhysical > osFloor ? totalPhysical - osFloor : 0UL;
        ulong dynamicTotal = memory.AvailablePhysicalBytes + estimatedResident;
        ulong dynamicBudget = dynamicTotal > 1UL * GiB ? dynamicTotal - 1UL * GiB : 0UL;
        ulong safeResidentBudget = totalPhysical > 0 ? Math.Min(staticBudget, dynamicBudget) : dynamicBudget;
        ulong remainingHeadroom = safeResidentBudget > estimatedResident ? safeResidentBudget - estimatedResident : 0UL;

        int recommendedOcrWorkers = (totalPhysical > 0 && totalPhysical < 12UL * GiB)
            || memory.AvailablePhysicalBytes < 3UL * GiB
            || memory.CommitPercent >= 80.0
            || remainingHeadroom < 520UL * MiB
            ? 1
            : 2;

        bool npuDenied = requestedNpuBytes > 0
            && npuSharedCap > 0
            && (currentNpuBytes + requestedNpuBytes) > npuSharedCap;

        bool trimRecommended = !npuDenied
            && (requestedExtraBytes > remainingHeadroom
                || memory.AvailablePhysicalBytes < 2UL * GiB
                || memory.CommitPercent >= 82.0);

        string verdict = npuDenied
            ? "denied-npu-shared-cap"
            : trimRecommended
                ? "trim-before-admit"
                : recommendedOcrWorkers < 2
                    ? "degrade-single-ocr"
                    : "admitted";

        return new MemoryAdmissionSnapshot(
            TotalPhysicalBytes: totalPhysical,
            AvailablePhysicalBytes: memory.AvailablePhysicalBytes,
            CommitPercent: Math.Round(memory.CommitPercent, 2),
            NpuSharedCapBytes: npuSharedCap,
            OsFloorBytes: osFloor,
            SafeResidentBudgetBytes: safeResidentBudget,
            EstimatedResidentBytes: estimatedResident,
            RemainingHeadroomBytes: remainingHeadroom,
            RecommendedOcrWorkers: recommendedOcrWorkers,
            TrimRecommended: trimRecommended,
            Verdict: verdict,
            ActiveHosts: activeHosts);
    }
}

public sealed class ResourceBudgetController
{
    public const int MinBatteryPercentForNpuQuiet = 60;
    private const ulong GiB = 1024UL * 1024 * 1024;
    private readonly HostSignals hostSignals;
    private readonly Action? onMemoryPressure;
    private readonly Func<bool>? allowBatteryNpuQuietBackfill;
    private readonly object sync = new();
    private CancellationTokenSource backfillInferenceCts = new();
    private CancellationTokenSource complexParseInferenceCts = new();
    private bool severeMemoryPressureActive;

    public HostSignals HostSignals => hostSignals;

    public static HardwareTier ClassifyTier(ulong totalPhysicalBytes, int logicalProcessorCount)
    {
        if (totalPhysicalBytes >= 24UL * GiB && logicalProcessorCount >= 8)
            return HardwareTier.Workstation;
        if (totalPhysicalBytes >= 12UL * GiB && logicalProcessorCount >= 6)
            return HardwareTier.Standard;
        return HardwareTier.Constrained;
    }

    public ResourceBudgetController(
        HostSignals hostSignals,
        Action? onMemoryPressure = null,
        Func<bool>? allowBatteryNpuQuietBackfill = null)
    {
        this.hostSignals = hostSignals ?? throw new ArgumentNullException(nameof(hostSignals));
        this.onMemoryPressure = onMemoryPressure;
        this.allowBatteryNpuQuietBackfill = allowBatteryNpuQuietBackfill;
    }

    private static bool SafeReadFlag(Func<bool>? flagProvider)
    {
        if (flagProvider is null) return false;
        try { return flagProvider(); }
        catch { return false; }
    }

    public CancellationToken BackfillInferenceToken
    {
        get { lock (sync) return backfillInferenceCts.Token; }
    }

    public CancellationToken ComplexParseInferenceToken
    {
        get { lock (sync) return complexParseInferenceCts.Token; }
    }

    public void PreemptForInteractiveQuery()
    {
        CancellationTokenSource oldBackfill;
        CancellationTokenSource oldComplex;
        lock (sync)
        {
            oldBackfill = backfillInferenceCts;
            oldComplex = complexParseInferenceCts;
            backfillInferenceCts = new();
            complexParseInferenceCts = new();
        }
        oldBackfill.Cancel();
        oldComplex.Cancel();
    }

    public IReadOnlyList<IndexBudgetState> ComputeBudgets()
    {
        var power = hostSignals.GetPowerInfo();
        var idle = hostSignals.GetIdleTime();
        var memory = hostSignals.GetMemoryInfo();
        var hardware = hostSignals.GetHardwareProfile();
        var tier = ClassifyTier(hardware.TotalPhysicalBytes, hardware.LogicalProcessorCount);

        bool hasMemoryPressure = memory.AvailablePhysicalBytes < 1024UL * 1024 * 1024 || memory.CommitPercent > 85.0;
        bool triggerReleaseCallback = false;
        bool enterSevere = memory.AvailablePhysicalBytes < 512UL * 1024 * 1024 || memory.CommitPercent >= 92.0;
        bool recoverNormal = memory.AvailablePhysicalBytes >= 1024UL * 1024 * 1024 && memory.CommitPercent <= 85.0;
        lock (sync)
        {
            if (enterSevere)
            {
                if (!severeMemoryPressureActive)
                {
                    severeMemoryPressureActive = true;
                    triggerReleaseCallback = true;
                }
            }
            else if (recoverNormal)
            {
                severeMemoryPressureActive = false;
            }
        }
        if (triggerReleaseCallback)
        {
            try
            {
                onMemoryPressure?.Invoke();
            }
            catch { }
        }

        bool isAc = power.IsAcPower;
        bool isLowBatteryOrSaver = power.IsBatterySaver || power.BatteryPercent < 20;
        bool isIdle = isAc && idle >= TimeSpan.FromMinutes(5);

        // 1. InteractiveQuery: highest priority, always active 1/1, not halved by memory pressure
        var interactiveState = new IndexBudgetState("InteractiveQuery", 1, 1, "active");

        // Base concurrency and state for NewFileIndex, Backfill, ComplexParse
        int newFileExtract = 1;
        int newFileInference = 1;
        string newFileState = "active";

        int backfillExtract;
        int backfillInference;
        string backfillState;

        int complexExtract;
        int complexInference;
        string complexState;

        if (!isAc)
        {
            if (isLowBatteryOrSaver)
            {
                backfillExtract = 0;
                backfillInference = 0;
                backfillState = "paused:power";

                complexExtract = 0;
                complexInference = 0;
                complexState = "paused:power";
            }
            else if (SafeReadFlag(allowBatteryNpuQuietBackfill)
                && power.BatteryPercent >= MinBatteryPercentForNpuQuiet
                && hardware.NpuQuietAvailable
                && !hasMemoryPressure
                && memory.AvailablePhysicalBytes >= 4UL * GiB
                && memory.CommitPercent < 75.0)
            {
                backfillExtract = 1;
                backfillInference = 1;
                backfillState = "active:npu-quiet-battery";

                complexExtract = 0;
                complexInference = 0;
                complexState = "paused:battery";
            }
            else
            {
                backfillExtract = 0;
                backfillInference = 0;
                backfillState = "paused:battery";

                complexExtract = 0;
                complexInference = 0;
                complexState = "paused:battery";
            }
        }
        else
        {
            if (isLowBatteryOrSaver)
            {
                backfillExtract = 0;
                backfillInference = 0;
                backfillState = "paused:power";

                complexExtract = 0;
                complexInference = 0;
                complexState = "paused:power";
            }
            else if (isIdle)
            {
                (backfillExtract, complexExtract) = tier switch
                {
                    HardwareTier.Workstation => (4, 3),
                    HardwareTier.Standard => (3, 2),
                    _ => (2, 1)
                };
                backfillInference = 1;
                backfillState = "active";

                complexInference = 0;
                complexState = "active";
            }
            else if (hardware.NpuQuietAvailable
                && !hasMemoryPressure
                && memory.AvailablePhysicalBytes >= 4UL * GiB
                && memory.CommitPercent < 75.0)
            {
                backfillExtract = 1;
                backfillInference = 1;
                backfillState = "active:npu-quiet";

                complexExtract = 0;
                complexInference = 0;
                complexState = "paused:idle";
            }
            else
            {
                backfillExtract = 0;
                backfillInference = 0;
                backfillState = "paused:idle";

                complexExtract = 0;
                complexInference = 0;
                complexState = "paused:idle";
            }
        }

        if (hasMemoryPressure)
        {
            if (newFileState.StartsWith("active", StringComparison.Ordinal))
            {
                newFileExtract /= 2;
                newFileInference /= 2;
            }
            newFileState += ":memory";

            if (backfillState.StartsWith("active", StringComparison.Ordinal))
            {
                backfillExtract /= 2;
                backfillInference /= 2;
            }
            backfillState += ":memory";

            if (complexState.StartsWith("active", StringComparison.Ordinal))
            {
                complexExtract /= 2;
                complexInference /= 2;
            }
            complexState += ":memory";
        }

        return new List<IndexBudgetState>
        {
            interactiveState,
            new IndexBudgetState("NewFileIndex", newFileExtract, newFileInference, newFileState),
            new IndexBudgetState("Backfill", backfillExtract, backfillInference, backfillState),
            new IndexBudgetState("ComplexParse", complexExtract, complexInference, complexState)
        };
    }
}

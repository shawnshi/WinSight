using WinSight.Core;

namespace WinSight.Infrastructure.Runtime;

public enum HardwareTier
{
    Constrained,
    Standard,
    Workstation
}

public sealed class ResourceBudgetController
{
    private const ulong GiB = 1024UL * 1024 * 1024;
    private readonly HostSignals hostSignals;
    private readonly Action? onMemoryPressure;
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

    public ResourceBudgetController(HostSignals hostSignals, Action? onMemoryPressure = null)
    {
        this.hostSignals = hostSignals ?? throw new ArgumentNullException(nameof(hostSignals));
        this.onMemoryPressure = onMemoryPressure;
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

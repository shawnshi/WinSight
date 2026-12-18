using System.Text.Json;

namespace WinSight.InferenceHost;

internal static class EpPlacementPolicy
{
    private static readonly string[] NonComputeOpPrefixes =
    [
        "Memcpy", "Identity", "Cast", "Shape", "Reshape", "Transpose",
        "Squeeze", "Unsqueeze", "Gather", "QuantizeLinear", "DequantizeLinear"
    ];

    internal static bool HasComputePlacement(string tracePath, string targetEp)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(tracePath));
        foreach (var node in document.RootElement.EnumerateArray())
        {
            if (!node.TryGetProperty("args", out var args)
                || !args.TryGetProperty("provider", out var provider)
                || !args.TryGetProperty("op_name", out var operation))
            {
                continue;
            }
            var providerStr = provider.GetString() ?? "";
            if (!MatchesProvider(providerStr, targetEp))
                continue;
            var op = operation.GetString() ?? "";
            if (!string.IsNullOrWhiteSpace(op)
                && !NonComputeOpPrefixes.Any(prefix => op.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool MatchesProvider(string traceProvider, string targetEp)
    {
        if (string.Equals(traceProvider, targetEp, StringComparison.OrdinalIgnoreCase))
            return true;
        if ((targetEp.Contains("DirectML", StringComparison.OrdinalIgnoreCase) || targetEp.Contains("Dml", StringComparison.OrdinalIgnoreCase))
            && (traceProvider.Contains("DirectML", StringComparison.OrdinalIgnoreCase) || traceProvider.Contains("Dml", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    internal static (List<int> NpuIndices, List<int> GpuIndices) PartitionHeterogeneousTextBatch(
        long[]?[] tokenized,
        string?[] errors,
        int maxNpuWindowTokens = 256,
        bool keepSmallOnNpu = true,
        int minNpuTokens = 1,
        int? maxNpuQuota = null)
    {
        var valid = new List<int>(tokenized.Length);
        for (int i = 0; i < tokenized.Length; i++)
        {
            if (errors[i] is null && tokenized[i] is not null)
                valid.Add(i);
        }

        if (keepSmallOnNpu && valid.Count < 4)
            return (valid, new List<int>());
        if (!keepSmallOnNpu && valid.Count < 8)
            return (new List<int>(), valid);

        int npuQuota = Math.Max(0, maxNpuQuota ?? Math.Clamp(valid.Count / 5, 1, 8));
        var singleWindow = new List<int>(valid.Count);
        foreach (int idx in valid)
        {
            int len = tokenized[idx]!.Length;
            if (len >= minNpuTokens && len <= maxNpuWindowTokens)
                singleWindow.Add(idx);
        }

        // Longest single-window sequences closest to static s256 go to XDNA 2 NPU to minimize waste;
        // short sequences (<=128) stay on bucketed DirectML GPU (b=32).
        singleWindow.Sort((a, b) =>
        {
            int cmp = tokenized[b]!.Length.CompareTo(tokenized[a]!.Length);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        int takeNpu = Math.Min(npuQuota, singleWindow.Count);
        var npuSet = new HashSet<int>(takeNpu);
        var npuIndices = new List<int>(takeNpu);
        for (int i = 0; i < takeNpu; i++)
        {
            int idx = singleWindow[i];
            npuSet.Add(idx);
            npuIndices.Add(idx);
        }
        npuIndices.Sort();

        var gpuIndices = new List<int>(valid.Count - npuIndices.Count);
        foreach (int idx in valid)
        {
            if (!npuSet.Contains(idx))
                gpuIndices.Add(idx);
        }

        return (npuIndices, gpuIndices);
    }

    internal static int BucketBatchSize(int count, int maxBatchSize = 32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchSize, 1);
        int bucket = count switch
        {
            <= 1 => 1,
            <= 2 => 2,
            <= 4 => 4,
            <= 8 => 8,
            <= 16 => 16,
            <= 32 => 32,
            <= 64 => 64,
            _ => count
        };
        return Math.Min(bucket, maxBatchSize);
    }

    internal static int LargestPowerOfTwoAtMost(int count, int maxBatchSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchSize, 1);
        int cap = Math.Min(count, maxBatchSize);
        int p = 1;
        while ((p << 1) <= cap) p <<= 1;
        return p;
    }

    internal static int SnapDynamicBatchSize(int count, int maxBatchSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchSize, 1);
        int cap = Math.Min(count, maxBatchSize);
        return cap switch
        {
            >= 64 => 64,
            >= 32 => 32,
            >= 16 => 16,
            >= 8 => 8,
            >= 4 => 4,
            >= 2 => 2,
            _ => 1
        };
    }

    internal static bool ShouldEnableAutoNpuCoProcess(int totalJobs, int longJobs) =>
        longJobs >= 16 || totalJobs >= 96;

    internal sealed class WorkStealingTextQueue
    {
        private readonly record struct Entry(int JobIndex, int ValidTokens, int SeqBucket);
        private readonly object gate = new();
        private readonly List<Entry> shortMedJobs;
        private readonly List<Entry> longJobs;
        private int shortHead;
        private int shortTail;
        private int longHead;
        private int longTail;

        internal WorkStealingTextQueue(IEnumerable<(int JobIndex, int ValidTokens, int SeqBucket)> jobs)
        {
            var sList = new List<Entry>();
            var lList = new List<Entry>();
            foreach (var (jobIndex, validTokens, seqBucket) in jobs)
            {
                var entry = new Entry(jobIndex, validTokens, seqBucket);
                if (validTokens <= 128)
                    sList.Add(entry);
                else
                    lList.Add(entry);
            }

            static int CompareEntries(Entry a, Entry b)
            {
                int cmp = a.SeqBucket.CompareTo(b.SeqBucket);
                if (cmp != 0) return cmp;
                cmp = a.ValidTokens.CompareTo(b.ValidTokens);
                return cmp != 0 ? cmp : a.JobIndex.CompareTo(b.JobIndex);
            }

            sList.Sort(CompareEntries);
            lList.Sort(CompareEntries);
            shortMedJobs = sList;
            longJobs = lList;
            shortTail = sList.Count - 1;
            longTail = lList.Count - 1;
        }

        internal int RemainingCount
        {
            get
            {
                lock (gate)
                {
                    return Math.Max(0, shortTail - shortHead + 1) + Math.Max(0, longTail - longHead + 1);
                }
            }
        }

        internal bool TryDequeueForNpu(bool hasBatched128, bool hasS256, bool allowPartialB4, out bool isBatched128, List<int> jobIndices)
        {
            jobIndices.Clear();
            isBatched128 = false;
            lock (gate)
            {
                int shortAvail = shortTail - shortHead + 1;
                int longAvail = longTail - longHead + 1;

                // Prioritize long 256-token windows first where NPU X2 shines vs DirectML, avoiding <=128 bucket contention.
                if (hasS256 && longAvail > 0)
                {
                    jobIndices.Add(longJobs[longTail--].JobIndex);
                    return true;
                }

                if (hasBatched128 && shortAvail >= 4)
                {
                    int start = shortTail - 3;
                    for (int i = start; i <= shortTail; i++)
                        jobIndices.Add(shortMedJobs[i].JobIndex);
                    shortTail -= 4;
                    isBatched128 = true;
                    return true;
                }

                // In pure-NPU fallback or tail-draining mode, drain remaining <=128 windows on B=4 (padded) or S=256.
                if (hasBatched128 && allowPartialB4 && shortAvail > 0)
                {
                    int take = Math.Min(4, shortAvail);
                    int start = shortTail - take + 1;
                    for (int i = start; i <= shortTail; i++)
                        jobIndices.Add(shortMedJobs[i].JobIndex);
                    shortTail -= take;
                    isBatched128 = true;
                    return true;
                }

                if (hasS256 && allowPartialB4 && shortAvail > 0)
                {
                    jobIndices.Add(shortMedJobs[shortTail--].JobIndex);
                    return true;
                }

                return false;
            }
        }

        internal bool TryDequeueForGpu(out int seqBucket, List<int> jobIndices)
        {
            jobIndices.Clear();
            seqBucket = 0;
            lock (gate)
            {
                int shortAvail = shortTail - shortHead + 1;
                if (shortAvail > 0)
                {
                    seqBucket = shortMedJobs[shortHead].SeqBucket;
                    int maxBatch = seqBucket <= 64 ? 64 : 32;
                    int sameBucket = 0;
                    int limit = Math.Min(shortAvail, maxBatch);
                    while (sameBucket < limit && shortMedJobs[shortHead + sameBucket].SeqBucket == seqBucket)
                        sameBucket++;
                    int take = SnapDynamicBatchSize(sameBucket, maxBatch);
                    for (int i = 0; i < take; i++)
                        jobIndices.Add(shortMedJobs[shortHead++].JobIndex);
                    return true;
                }

                int longAvail = longTail - longHead + 1;
                if (longAvail > 0)
                {
                    seqBucket = longJobs[longHead].SeqBucket;
                    const int maxBatch = 16;
                    int sameBucket = 0;
                    int limit = Math.Min(longAvail, maxBatch);
                    while (sameBucket < limit && longJobs[longHead + sameBucket].SeqBucket == seqBucket)
                        sameBucket++;
                    int take = SnapDynamicBatchSize(sameBucket, maxBatch);
                    for (int i = 0; i < take; i++)
                        jobIndices.Add(longJobs[longHead++].JobIndex);
                    return true;
                }

                return false;
            }
        }
    }
}

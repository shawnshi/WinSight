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
}

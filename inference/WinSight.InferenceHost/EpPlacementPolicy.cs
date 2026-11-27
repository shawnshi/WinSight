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
}

namespace WinSight.InferenceHost;

internal static class InputSignature
{
    internal static bool IsDynamicGraph(string graph) =>
        graph is "model_q4.onnx" or "vision_encoder_q4.onnx" or "audio_encoder_q4.onnx";

    internal static string Build(string graph, IEnumerable<(string Name, char TypeCode, int[] Dims)> inputs, int? rows)
    {
        bool isDynamic = IsDynamicGraph(graph);
        var parts = inputs.Select(input => input.Name + "=" + input.TypeCode + ":" + FormatDims(isDynamic, input.Name, input.Dims));
        return string.Join(";", parts) + ";expectedRows=" + FormatRows(isDynamic, rows);
    }

    internal static string FormatRows(bool isDynamic, int? rows) =>
        isDynamic
            ? (rows.HasValue ? (rows.Value > 0 ? "+" : "0") : "null")
            : (rows?.ToString() ?? "");

    internal static string FormatDims(bool isDynamic, string inputName, ReadOnlySpan<int> dims)
    {
        if (!isDynamic)
            return string.Join(",", dims.ToArray());

        bool dynamicSeqAxis1 = inputName is "input_ids" or "attention_mask" or "pixel_values" or "pixel_position_ids" or "input_features" or "input_features_mask";
        bool dynamicFeatureAxis0 = inputName is "image_features" or "video_features" or "audio_features";
        var tokens = new string[dims.Length];
        for (int i = 0; i < dims.Length; i++)
        {
            if (dynamicSeqAxis1 && i == 1 && dims[i] > 0) tokens[i] = "*";
            else if (dynamicFeatureAxis0 && i == 0) tokens[i] = dims[i] > 0 ? "+" : "0";
            else tokens[i] = dims[i].ToString();
        }
        return string.Join(",", tokens);
    }
}

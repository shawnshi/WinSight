using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace WinSight.InferenceHost;

// One owner, one request at a time. Media preprocessing remains outside this graph boundary.
internal sealed class EmbeddingEngine : IDisposable
{
    internal const int Dimension = 768;
    internal const int MaxTokens = 8192;
    private static readonly DenseTensor<float> EmptyFeatureTensor = new(Array.Empty<float>(), new[] { 0, 512 });

    private long[]? scratchPaddedIds256;
    private long[]? scratchMask256;
    private float[]? scratchStaticVisionPixels;
    private long[]? scratchStaticVisionPos;
    private float[]? scratchStaticAudioFeats;
    private bool[]? scratchStaticAudioMask;
    private float[]? scratchStaticAudioFuseFeats;
    private float[]? scratchStaticImageFeats;
    private long[]? scratchImageSeqIds;
    private long[]? scratchImageMask;

    private readonly ModelManifest models;
    private readonly NativeTokenizer tokenizer;
    private readonly ExecutionProviderManager providers;
    private readonly bool hasIntelQ32Graph;
    private readonly bool hasIntelD256Graph;
    private readonly bool hasRyzenD256Graph;
    private string RyzenDynamicTextGraph => (hasRyzenFp16 && providers.IsRyzenFp16DynamicTextActive)
        ? "model_text_d256_fp16.onnx"
        : "model_text_d256.onnx";
    private readonly bool hasRyzenFp16;
    private int bulkGpuActive;
    private bool disposed;
    internal string Profile { get; }
    internal bool IsModernPlatform => models.IsModernPlatform;
    internal bool SupportsBatchedText => hasRyzenD256Graph || hasIntelD256Graph;
    internal string QuantizationProfile => providers.IsRyzenNpuTextActive
        ? "a16w8-npu"
        : models.IsRyzenAI && providers.IsRyzenFp16DynamicTextActive && providers.IsRyzenNpuVisionConfigured
        ? "fp16-dml+a16w8-npu"
        : models.IsRyzenAI && providers.IsRyzenFp16DynamicTextActive
        ? "fp16-dml"
        : models.IsRyzenAI && providers.IsRyzenNpuVisionConfigured
        ? "fp32-dml+a16w8-npu"
        : models.IsRyzenAI ? "fp32-static" : models.IsIntelOpenVINO ? "int8-fp32" : "q4";
    internal bool TextLoaded => models.IsRyzenAI
        ? (providers.Loaded("model_text_s256_npu_a16w8.onnx") || providers.Loaded("model_text_d256_fp16.onnx") || providers.Loaded("model_text_d256.onnx") || providers.Loaded("model_text_s256.onnx"))
        : models.IsIntelOpenVINO
        ? (providers.Loaded("model_text_d256.onnx") || providers.Loaded("model_text_q32.onnx"))
        : providers.Loaded("model_q4.onnx");
    internal bool VisionLoaded => models.IsModernPlatform
        ? (providers.Loaded("vision_trunk_140_npu_a16w8.onnx") || providers.Loaded("vision_encoder_static_140.onnx"))
        : providers.Loaded("vision_encoder_q4.onnx");
    internal bool AudioLoaded => models.IsModernPlatform ? providers.Loaded("audio_encoder_10s.onnx") : providers.Loaded("audio_encoder_q4.onnx");
    internal string Preference { get; }
    internal bool ProviderDownloadsAllowed { get; }
    internal string RequestedProvider => FormatRequestedProvider(Preference);
    internal long ProviderEpoch => providers.Epoch;
    internal object ProviderStatus => providers.Status;
    internal string? PerformanceProfile => providers.PerformanceIdentity(Profile);
    internal string? PerformanceForBatch(long expectedEpoch) => providers.PerformanceIdentity(Profile, expectedEpoch);

    internal static string FormatRequestedProvider(string preference) => preference switch
    {
        "cpu" => "CPUExecutionProvider",
        "auto" => "device-auto-with-real-model-gates",
        "discrete-gpu" => "device-discrete-gpu-with-real-model-gates",
        "npu" => "device-npu-with-real-model-gates",
        "gpu" or "dml" => "device-gpu-with-real-model-gates",
        _ => throw new ArgumentException($"Unknown device preference: {preference}")
    };

    internal EmbeddingEngine(string modelRoot, string mediaPreprocessorVersion = "unbound", string? manifestPath = null, string preference = "auto")
    {
        models = new ModelManifest(modelRoot, manifestPath, preference);
        try
        {
            Profile = models.Profile(mediaPreprocessorVersion);
            tokenizer = NativeTokenizer.Load(models.TokenizerJson);
            Preference = preference;
            ProviderDownloadsAllowed = false;
            hasIntelQ32Graph = models.IsIntelOpenVINO && File.Exists(models.Graph("model_text_q32.onnx"));
            hasIntelD256Graph = models.IsIntelOpenVINO && File.Exists(models.Graph("model_text_d256.onnx"));
            hasRyzenFp16 = models.IsRyzenAI && File.Exists(models.Graph("model_text_d256_fp16.onnx"));
            bool hasRyzenFp32 = models.IsRyzenAI && File.Exists(models.Graph("model_text_d256.onnx"));
            hasRyzenD256Graph = hasRyzenFp16 || hasRyzenFp32;
            providers = new ExecutionProviderManager(models, preference);
        }
        catch
        {
            models.Dispose();
            throw;
        }
    }

    internal EmbeddingEngine(string modelRoot, string mediaPreprocessorVersion, string? manifestPath, bool automaticProviders)
        : this(modelRoot, mediaPreprocessorVersion, manifestPath, automaticProviders ? "auto" : "cpu")
    {
    }

    internal void BeginBulkWork(int itemCount = 1)
    {
        Interlocked.Increment(ref bulkGpuActive);
        if (itemCount >= 8 && models.IsRyzenAI && providers.IsRyzenFp16DynamicTextActive)
        {
            string cpuGraph = providers.HasGraphSlot("model_text_d256.onnx") ? "model_text_d256.onnx" : "model_text_s256.onnx";
            providers.BeginWarmCpuSlot(cpuGraph);
        }
    }
    internal void EndBulkWork() => Interlocked.Decrement(ref bulkGpuActive);

    internal float[] EmbedText(string input)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Text must not be empty");
        if (input.Length > 65536 || System.Text.Encoding.UTF8.GetByteCount(input) > 65536)
            throw new ArgumentException("Text exceeds 64 KiB UTF8");
        long[] ids = tokenizer.Encode(input);
        if (ids.Length is <= 0 or > MaxTokens)
            throw new ArgumentException($"Token count must be 1..{MaxTokens}; truncation is not implicit");
        if (HasMediaPlaceholderToken(ids))
            throw new ArgumentException("Media placeholder tokens are not valid text-only input");

        return EmbedTokenizedText(ids);
    }

    internal float[] EmbedTextInteractiveFastLane(string input)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Text must not be empty");
        if (input.Length > 65536 || System.Text.Encoding.UTF8.GetByteCount(input) > 65536)
            throw new ArgumentException("Text exceeds 64 KiB UTF8");
        long[] ids = tokenizer.Encode(input);
        if (ids.Length is <= 0 or > MaxTokens)
            throw new ArgumentException($"Token count must be 1..{MaxTokens}; truncation is not implicit");
        if (HasMediaPlaceholderToken(ids))
            throw new ArgumentException("Media placeholder tokens are not valid text-only input");

        if (Volatile.Read(ref bulkGpuActive) == 0 || !models.IsRyzenAI)
            return EmbedTokenizedText(ids);

        // Dual-lane fast path: while GPU/NPU bulk batch holds DirectML/VitisAI, run the short interactive query concurrently on the pre-warmed independent CPU graph slot.
        bool useDynamicCpu = providers.HasGraphSlot("model_text_d256.onnx");
        string cpuGraph = useDynamicCpu ? "model_text_d256.onnx" : "model_text_s256.onnx";
        if (!providers.IsCpuSlotReady(cpuGraph))
        {
            providers.BeginWarmCpuSlot(cpuGraph);
            return EmbedTokenizedText(ids);
        }
        var windows = TextWindowing.ExtractWindows(ids);
        if (windows.Count == 1)
        {
            var w = windows[0];
            int seqLen = useDynamicCpu ? BucketSeqLen(w.ValidCount) : TextWindowing.WindowSeqLen;
            var bIds = new long[seqLen];
            var bMask = new long[seqLen];
            Array.Copy(w.Ids, 0, bIds, 0, w.ValidCount);
            Array.Fill(bMask, 1L, 0, w.ValidCount);
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds, new[] { 1, seqLen })),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask, new[] { 1, seqLen }))
            };
            var res = providers.RunOnCpuDirect(cpuGraph, inputs, "sentence_embedding", expectedRows: 1);
            return NormalizeInPlace(res.Values);
        }

        var accum = new float[Dimension];
        foreach (var w in windows)
        {
            int seqLen = useDynamicCpu ? BucketSeqLen(w.ValidCount) : TextWindowing.WindowSeqLen;
            var bIds = new long[seqLen];
            var bMask = new long[seqLen];
            Array.Copy(w.Ids, 0, bIds, 0, w.ValidCount);
            Array.Fill(bMask, 1L, 0, w.ValidCount);
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds, new[] { 1, seqLen })),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask, new[] { 1, seqLen }))
            };
            var res = providers.RunOnCpuDirect(cpuGraph, inputs, "sentence_embedding", expectedRows: 1);
            var vec = NormalizeInPlace(res.Values);
            float weight = w.Weight;
            for (int c = 0; c < Dimension; c++) accum[c] += vec[c] * weight;
        }
        return NormalizeInPlace(accum);
    }

    private float[] EmbedTokenizedText(long[] ids)
    {
        if (models.IsRyzenAI)
        {
            if (providers.IsRyzenNpuTextActive)
            {
                return EmbedTextStaticWindow(ids, "model_text_s256_npu_a16w8.onnx", graph32: null);
            }
            if (hasRyzenD256Graph)
            {
                return EmbedTextBucketedDynamic(ids);
            }
            return EmbedTextStaticWindow(ids, "model_text_s256.onnx", graph32: null);
        }
        if (models.IsIntelOpenVINO)
        {
            return EmbedTextStaticWindow(ids, "model_text_d256.onnx", hasIntelQ32Graph ? "model_text_q32.onnx" : null);
        }

        return Embed(ids, [], "text");
    }

    private static int BucketSeqLen(int validTokens) => validTokens switch
    {
        <= 32 => 32,
        <= 64 => 64,
        <= 96 => 96,
        <= 128 => 128,
        <= 192 => 192,
        _ => TextWindowing.WindowSeqLen
    };

    private float[] EmbedTextBucketedDynamic(long[] ids)
    {
        var windows = TextWindowing.ExtractWindows(ids);
        if (windows.Count == 1)
        {
            var w = windows[0];
            int seqLen = BucketSeqLen(w.ValidCount);
            var bIds = ArrayPool<long>.Shared.Rent(seqLen);
            var bMask = ArrayPool<long>.Shared.Rent(seqLen);
            try
            {
                Array.Clear(bIds, 0, seqLen);
                Array.Clear(bMask, 0, seqLen);
                Array.Copy(w.Ids, 0, bIds, 0, w.ValidCount);
                Array.Fill(bMask, 1L, 0, w.ValidCount);
                var inputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds.AsMemory(0, seqLen), new[] { 1, seqLen })),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask.AsMemory(0, seqLen), new[] { 1, seqLen }))
                };
                var dynamicGraph = models.IsRyzenAI ? RyzenDynamicTextGraph : "model_text_d256.onnx";
                GraphResult res;
                try
                {
                    res = providers.Run(dynamicGraph, inputs, "sentence_embedding", expectedRows: 1, allowCpuFallback: dynamicGraph != "model_text_d256_fp16.onnx");
                }
                catch (Exception ex) when (dynamicGraph == "model_text_d256_fp16.onnx" && ex is OnnxRuntimeException or InvalidDataException)
                {
                    Console.Error.WriteLine($"FP16 dynamic text fallback to FP32: {ex.GetType().Name}: {ex.Message}");
                    res = providers.Run("model_text_d256.onnx", inputs, "sentence_embedding", expectedRows: 1);
                }
                return NormalizeInPlace(res.Values);
            }
            finally
            {
                ArrayPool<long>.Shared.Return(bIds);
                ArrayPool<long>.Shared.Return(bMask);
            }
        }

        var accum = new float[Dimension];
        RunDynamicWindowBatch(windows.Select((w, _) => (0, w)), [accum]);
        return NormalizeInPlace(accum);
    }

    internal void EmbedTextBatch(string?[] rawInputs, string?[] errors, Span<byte> outputBytes)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int count = rawInputs.Length;
        var tokenized = new long[count][];
        var pendingTexts = new List<string>(count);
        var pendingIndices = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            if (errors[i] is not null) continue;
            var input = rawInputs[i];
            if (string.IsNullOrWhiteSpace(input))
            {
                errors[i] = "ArgumentException: Text must not be empty";
                Console.Error.WriteLine($"Item {i} failed: ArgumentException");
                continue;
            }
            if (input.Length > 65536 || System.Text.Encoding.UTF8.GetByteCount(input) > 65536)
            {
                errors[i] = "ArgumentException: Text exceeds 64 KiB UTF8";
                Console.Error.WriteLine($"Item {i} failed: ArgumentException");
                continue;
            }
            pendingTexts.Add(input);
            pendingIndices.Add(i);
        }

        if (pendingTexts.Count > 0)
        {
            long[][] batchEncoded;
            try
            {
                batchEncoded = tokenizer.EncodeBatch(pendingTexts);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                // Fallback per-item if batch encoding hits a single malformed UTF-16/UTF-8 edge case.
                batchEncoded = new long[pendingTexts.Count][];
                for (int p = 0; p < pendingTexts.Count; p++)
                {
                    try
                    {
                        batchEncoded[p] = tokenizer.Encode(pendingTexts[p]);
                    }
                    catch (Exception itemEx) when (itemEx is ArgumentException or InvalidDataException)
                    {
                        int itemIdx = pendingIndices[p];
                        errors[itemIdx] = $"{itemEx.GetType().Name}: {itemEx.Message}";
                        Console.Error.WriteLine($"Item {itemIdx} failed: {itemEx.GetType().Name}");
                    }
                }
            }

            for (int p = 0; p < pendingIndices.Count; p++)
            {
                int itemIdx = pendingIndices[p];
                if (errors[itemIdx] is not null) continue;
                var ids = batchEncoded[p];
                try
                {
                    if (ids.Length is <= 0 or > MaxTokens)
                        throw new ArgumentException($"Token count must be 1..{MaxTokens}; truncation is not implicit");
                    if (HasMediaPlaceholderToken(ids))
                        throw new ArgumentException("Media placeholder tokens are not valid text-only input");
                    tokenized[itemIdx] = ids;
                }
                catch (ArgumentException ex)
                {
                    errors[itemIdx] = $"{ex.GetType().Name}: {ex.Message}";
                    Console.Error.WriteLine($"Item {itemIdx} failed: {ex.GetType().Name}");
                }
            }
        }

        bool npuPrimary = models.IsRyzenAI && providers.IsRyzenNpuTextActive;
        bool npuCoProcess = !npuPrimary && models.IsRyzenAI && providers.HasRyzenNpuTextCoProcessor && providers.HasDirectMlDynamicTextSlot && count >= 16;

        if (npuPrimary || npuCoProcess)
        {
            if (providers.HasDirectMlDynamicTextSlot)
            {
                var (npuIndices, gpuIndices) = npuPrimary
                    ? EpPlacementPolicy.PartitionHeterogeneousTextBatch(tokenized, errors, TextWindowing.WindowSeqLen)
                    : EpPlacementPolicy.PartitionHeterogeneousTextBatch(
                        tokenized,
                        errors,
                        TextWindowing.WindowSeqLen,
                        keepSmallOnNpu: false,
                        minNpuTokens: 129,
                        maxNpuQuota: Math.Clamp(count / 8, 1, 6));

                if (gpuIndices.Count > 0 && (!npuCoProcess || npuIndices.Count > 0))
                {
                    var npuFallbackIndices = new List<int>();
                    float[][]? npuResults = npuIndices.Count == 0 ? null : new float[npuIndices.Count][];
                    Task npuTask = npuIndices.Count == 0
                        ? Task.CompletedTask
                        : Task.Run(() =>
                        {
                            for (int pos = 0; pos < npuIndices.Count; pos++)
                            {
                                int idx = npuIndices[pos];
                                try
                                {
                                    npuResults![pos] = EmbedTextStaticWindow(tokenized[idx]!, "model_text_s256_npu_a16w8.onnx", graph32: null);
                                }
                                catch (Exception ex) when (npuCoProcess && ex is OnnxRuntimeException or InvalidDataException or IOException)
                                {
                                    Console.Error.WriteLine($"NPU co-processor rerouting item {idx} to DirectML: {ex.GetType().Name}: {ex.Message}");
                                    npuFallbackIndices.Add(idx);
                                }
                                catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                                    or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                                {
                                    errors[idx] = $"{ex.GetType().Name}: {ex.Message}";
                                    Console.Error.WriteLine($"Item {idx} failed: {ex.GetType().Name}");
                                }
                            }
                        });

                    var gpuAccums = new float[count][];
                    var gpuJobs = new List<(int ItemIndex, TextWindowing.WindowSlice Window)>(gpuIndices.Count * 2);
                    foreach (int idx in gpuIndices)
                    {
                        gpuAccums[idx] = new float[Dimension];
                        foreach (var w in TextWindowing.ExtractWindows(tokenized[idx]!))
                            gpuJobs.Add((idx, w));
                    }

                    if (gpuJobs.Count > 0)
                    {
                        var gpuFallbackItems = new HashSet<int>();
                        foreach (var bucketGroup in gpuJobs.GroupBy(j => BucketSeqLen(j.Window.ValidCount)))
                        {
                            RunDynamicWindowBatch(bucketGroup, gpuAccums, bucketGroup.Key, gpuFallbackItems);
                        }
                        foreach (int itemIdx in gpuFallbackItems)
                        {
                            try
                            {
                                gpuAccums[itemIdx] = EmbedTextBucketedDynamic(tokenized[itemIdx]!);
                            }
                            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                                or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                            {
                                errors[itemIdx] = $"{ex.GetType().Name}: {ex.Message}";
                                Console.Error.WriteLine($"Item {itemIdx} failed: {ex.GetType().Name}");
                            }
                        }
                    }

                    foreach (int idx in gpuIndices)
                    {
                        if (errors[idx] is not null || gpuAccums[idx] is null) continue;
                        var vec = NormalizeInPlace(gpuAccums[idx]);
                        WriteVectorLittleEndian(outputBytes.Slice(idx * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
                    }

                    npuTask.GetAwaiter().GetResult();
                    if (npuResults is not null)
                    {
                        for (int pos = 0; pos < npuIndices.Count; pos++)
                        {
                            var vec = npuResults[pos];
                            if (vec is null) continue;
                            int idx = npuIndices[pos];
                            WriteVectorLittleEndian(outputBytes.Slice(idx * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
                        }
                    }
                    if (npuFallbackIndices.Count > 0)
                    {
                        foreach (int idx in npuFallbackIndices)
                        {
                            try
                            {
                                var vec = EmbedTextBucketedDynamic(tokenized[idx]!);
                                WriteVectorLittleEndian(outputBytes.Slice(idx * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
                            }
                            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                                or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                            {
                                errors[idx] = $"{ex.GetType().Name}: {ex.Message}";
                                Console.Error.WriteLine($"Item {idx} failed: {ex.GetType().Name}");
                            }
                        }
                    }
                    return;
                }
            }

            if (npuPrimary)
            {
                for (int i = 0; i < count; i++)
                {
                    if (errors[i] is not null || tokenized[i] is null) continue;
                    try
                    {
                        var vec = EmbedTextStaticWindow(tokenized[i]!, "model_text_s256_npu_a16w8.onnx", graph32: null);
                        WriteVectorLittleEndian(outputBytes.Slice(i * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                        or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                    {
                        errors[i] = $"{ex.GetType().Name}: {ex.Message}";
                        Console.Error.WriteLine($"Item {i} failed: {ex.GetType().Name}");
                    }
                }
                return;
            }
        }

        var accums = new float[count][];
        var jobs = new List<(int ItemIndex, TextWindowing.WindowSlice Window)>();
        for (int i = 0; i < count; i++)
        {
            if (errors[i] is not null || tokenized[i] is null) continue;
            accums[i] = new float[Dimension];
            foreach (var w in TextWindowing.ExtractWindows(tokenized[i]))
                jobs.Add((i, w));
        }

        if (jobs.Count > 0)
        {
            var fallbackItems = new HashSet<int>();
            // Group by sequence-length bucket so short windows avoid 256-token attention padding.
            foreach (var bucketGroup in jobs.GroupBy(j => BucketSeqLen(j.Window.ValidCount)))
            {
                RunDynamicWindowBatch(bucketGroup, accums, bucketGroup.Key, fallbackItems);
            }
            foreach (int itemIdx in fallbackItems)
            {
                try
                {
                    accums[itemIdx] = EmbedTextBucketedDynamic(tokenized[itemIdx]);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                    or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                {
                    errors[itemIdx] = $"{ex.GetType().Name}: {ex.Message}";
                    Console.Error.WriteLine($"Item {itemIdx} failed: {ex.GetType().Name}");
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (errors[i] is not null || accums[i] is null) continue;
            var vec = NormalizeInPlace(accums[i]);
            WriteVectorLittleEndian(outputBytes.Slice(i * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
        }
    }

    internal static void WriteVectorLittleEndian(Span<byte> dest, float[] vector)
    {
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(vector.AsSpan()).CopyTo(dest);
            return;
        }
        for (int col = 0; col < vector.Length; col++)
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(col * sizeof(float), sizeof(float)), vector[col]);
    }

    private void RunDynamicWindowBatch(
        IEnumerable<(int ItemIndex, TextWindowing.WindowSlice Window)> windowJobs,
        float[][] accums,
        int? forcedSeqLen = null,
        HashSet<int>? fallbackItems = null)
    {
        // Larger DirectML batches amortize kernel launch and CPU-GPU sync overhead; fallbackItems catches any OOM/runtime error per item.
        int maxBatchSize = forcedSeqLen is <= 64 ? 64 : forcedSeqLen is <= 128 ? 32 : 16;
        foreach (var batch in windowJobs.Chunk(maxBatchSize))
        {
            if (fallbackItems is not null && batch.All(x => fallbackItems.Contains(x.ItemIndex))) continue;
            int b = batch.Length;
            int paddedB = EpPlacementPolicy.BucketBatchSize(b, maxBatchSize);
            int seqLen = forcedSeqLen ?? BucketSeqLen(batch.Max(x => x.Window.ValidCount));
            int elemCount = paddedB * seqLen;
            var bIds = ArrayPool<long>.Shared.Rent(elemCount);
            var bMask = ArrayPool<long>.Shared.Rent(elemCount);
            try
            {
                Array.Clear(bIds, 0, elemCount);
                Array.Clear(bMask, 0, elemCount);
                for (int r = 0; r < b; r++)
                {
                    int vc = Math.Min(seqLen, batch[r].Window.ValidCount);
                    Array.Copy(batch[r].Window.Ids, 0, bIds, r * seqLen, vc);
                    Array.Copy(batch[r].Window.Mask, 0, bMask, r * seqLen, vc);
                }
                int vc0 = Math.Min(seqLen, batch[0].Window.ValidCount);
                for (int r = b; r < paddedB; r++)
                {
                    Array.Copy(batch[0].Window.Ids, 0, bIds, r * seqLen, vc0);
                    Array.Copy(batch[0].Window.Mask, 0, bMask, r * seqLen, vc0);
                }
                var inputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds.AsMemory(0, elemCount), new[] { paddedB, seqLen })),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask.AsMemory(0, elemCount), new[] { paddedB, seqLen }))
                };
                try
                {
                    var dynamicGraph = models.IsRyzenAI ? RyzenDynamicTextGraph : "model_text_d256.onnx";
                    GraphResult res;
                    try
                    {
                        res = providers.Run(dynamicGraph, inputs, "sentence_embedding", expectedRows: paddedB, allowCpuFallback: dynamicGraph != "model_text_d256_fp16.onnx");
                    }
                    catch (Exception ex) when (dynamicGraph == "model_text_d256_fp16.onnx" && ex is OnnxRuntimeException or InvalidDataException)
                    {
                        Console.Error.WriteLine($"FP16 dynamic text batch fallback to FP32: {ex.GetType().Name}: {ex.Message}");
                        res = providers.Run("model_text_d256.onnx", inputs, "sentence_embedding", expectedRows: paddedB);
                    }
                    for (int r = 0; r < b; r++)
                    {
                        if (fallbackItems is not null && fallbackItems.Contains(batch[r].ItemIndex)) continue;
                        var rowSpan = res.Values.AsSpan(r * Dimension, Dimension);
                        double sum = 0;
                        for (int c = 0; c < Dimension; c++) sum += (double)rowSpan[c] * rowSpan[c];
                        float inv = (float)(1.0 / Math.Max(1e-12, Math.Sqrt(sum)));
                        float weight = batch[r].Window.Weight;
                        var accum = accums[batch[r].ItemIndex];
                        for (int c = 0; c < Dimension; c++)
                            accum[c] += rowSpan[c] * inv * weight;
                    }
                }
                catch (Exception ex) when (fallbackItems is not null && ex is OnnxRuntimeException or InvalidDataException or IOException)
                {
                    Console.Error.WriteLine($"Batched text window run failed (b={b}, padded={paddedB}, seq={seqLen}): {ex.GetType().Name}: {ex.Message}");
                    foreach (var entry in batch)
                        fallbackItems.Add(entry.ItemIndex);
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(bIds);
                ArrayPool<long>.Shared.Return(bMask);
            }
        }
    }

    private float[] EmbedTextStaticWindow(long[] ids, string graph256, string? graph32) =>
        TextWindowing.RunStaticWindow(
            ids,
            Dimension,
            (winIds, winMask) =>
            {
                var inputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(winIds, new[] { 1, TextWindowing.WindowSeqLen })),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(winMask, new[] { 1, TextWindowing.WindowSeqLen }))
                };
                return providers.Run(graph256, inputs, "sentence_embedding").Values;
            },
            graph32 is null
                ? null
                : (winIds32, winMask32) =>
                {
                    var inputs = new[]
                    {
                        NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(winIds32, new[] { 1, 32 })),
                        NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(winMask32, new[] { 1, 32 }))
                    };
                    return providers.Run(graph32, inputs, "sentence_embedding").Values;
                });

    private static float[] NormalizeInPlace(float[] vec) => TextWindowing.NormalizeInPlace(vec);

    internal static int CountValidPatches(ReadOnlySpan<long> positions)
    {
        int count = 0;
        for (int i = 0; i < positions.Length; i += 2)
        {
            if (positions[i] >= 0) count++;
        }
        return count;
    }

    private static bool HasMediaPlaceholderToken(ReadOnlySpan<long> ids)
    {
        foreach (var id in ids)
        {
            if (id is 258880 or 258881 or 258884) return true;
        }
        return false;
    }

    private static bool AllFinite(ReadOnlySpan<float> values)
    {
        foreach (var v in values)
        {
            if (!float.IsFinite(v)) return false;
        }
        return true;
    }

    private static bool ValidPositionsRange(ReadOnlySpan<long> positions)
    {
        foreach (var pos in positions)
        {
            if (pos is < -1 or >= 10240) return false;
        }
        return true;
    }

    private static int CountToken(ReadOnlySpan<long> ids, long target)
    {
        int count = 0;
        foreach (var id in ids)
        {
            if (id == target) count++;
        }
        return count;
    }

    internal float[] EncodeVision(float[] pixels, long[] positions, int patchCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (models.IsModernPlatform)
        {
            if (patchCount > 0 && (pixels.Length < patchCount * 768 || positions.Length < patchCount * 2))
                throw new ArgumentException("Vision pixel/position buffers are smaller than patchCount.");
            if (!AllFinite(pixels) || !ValidPositionsRange(positions))
                throw new ArgumentException("Invalid vision pixels or positions");
            var validCount = CountValidPatches(positions);
            if (validCount <= 0 || validCount % 9 != 0 || validCount > 1260)
                throw new ArgumentException("Static vision encoder requires 1..1260 valid patches divisible by 9");
            if (pixels.Length < validCount * 768 || positions.Length < validCount * 2)
                throw new ArgumentException("Vision pixel/position buffers are smaller than valid patch count");

            var staticPixels = scratchStaticVisionPixels ??= new float[1260 * 768];
            int copyPixels = Math.Min(pixels.Length, staticPixels.Length);
            Array.Copy(pixels, staticPixels, copyPixels);
            if (copyPixels < staticPixels.Length) Array.Clear(staticPixels, copyPixels, staticPixels.Length - copyPixels);

            var staticPos = scratchStaticVisionPos ??= new long[1260 * 2];
            Array.Fill(staticPos, -1L);
            Array.Copy(positions, staticPos, Math.Min(positions.Length, staticPos.Length));

            var npuInputs = new[] {
                NamedOnnxValue.CreateFromTensor("pixel_values", new DenseTensor<float>(staticPixels, new[] { 1, 1260, 768 })),
                NamedOnnxValue.CreateFromTensor("pixel_position_ids", new DenseTensor<long>(staticPos, new[] { 1, 1260, 2 }))
            };
            GraphResult res;
            if (models.IsRyzenAI && providers.IsRyzenNpuVisionConfigured)
            {
                try
                {
                    res = EncodeVisionRyzenNpuSplit(npuInputs);
                }
                catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException)
                {
                    Console.Error.WriteLine($"Vision NPU split fallback to CPU: {ex.GetType().Name}: {ex.Message}");
                    res = providers.Run("vision_encoder_static_140.onnx", npuInputs, "image_features");
                }
            }
            else
            {
                res = providers.Run("vision_encoder_static_140.onnx", npuInputs, "image_features");
            }
            int tokenCount = validCount / 9;
            int expectedFloats = tokenCount * 512;
            if (res.Values.Length < expectedFloats)
                throw new InvalidDataException("Static vision encoder returned fewer features than valid tokens");
            return res.Values.Length == expectedFloats ? res.Values : res.Values[..expectedFloats];
        }

        if (patchCount is <= 0 or > 10080 || patchCount % 9 != 0 || pixels.Length != patchCount * 768 || positions.Length != patchCount * 2)
            throw new ArgumentException("Vision requires 1..10080 patches, divisible by 9, with 768 pixels and 2 positions per patch");
        if (!AllFinite(pixels) || !ValidPositionsRange(positions))
            throw new ArgumentException("Invalid vision pixels or positions");
        var inputs = new[] {
            NamedOnnxValue.CreateFromTensor("pixel_values", new DenseTensor<float>(pixels, new[] { 1, patchCount, 768 })),
            NamedOnnxValue.CreateFromTensor("pixel_position_ids", new DenseTensor<long>(positions, new[] { 1, patchCount, 2 }))
        };
        var validPatches = CountValidPatches(positions);
        if (validPatches <= 0 || validPatches % 9 != 0) throw new ArgumentException("Invalid unpadded vision patch count");
        return Encode("vision_encoder_q4.onnx", inputs, validPatches / 9);
    }

    private GraphResult EncodeVisionRyzenNpuSplit(NamedOnnxValue[] staticInputs)
    {
        string[] preOutputs = ["add_86", "cat_2", "unsqueeze_5", "expand", "unsqueeze", "_to_copy_3"];
        var pre = providers.RunMultiOutput("vision_pre_140.onnx", staticInputs, preOutputs);

        static DenseTensor<float> FloatTensor(ExecutionProviderManager.MultiTensorOutput t) =>
            new(t.FloatValues ?? throw new InvalidDataException("Expected float tensor output"), t.Shape);
        static DenseTensor<bool> BoolTensor(ExecutionProviderManager.MultiTensorOutput t) =>
            new(t.BoolValues ?? throw new InvalidDataException("Expected bool tensor output"), t.Shape);

        var trunkInputs = new[]
        {
            NamedOnnxValue.CreateFromTensor("add_86", FloatTensor(pre["add_86"])),
            NamedOnnxValue.CreateFromTensor("cat_2", FloatTensor(pre["cat_2"])),
            NamedOnnxValue.CreateFromTensor("unsqueeze_5", FloatTensor(pre["unsqueeze_5"])),
            NamedOnnxValue.CreateFromTensor("expand", FloatTensor(pre["expand"]))
        };
        var trunk = providers.Run("vision_trunk_140_npu_a16w8.onnx", trunkInputs, "add_6590", allowCpuFallback: false);

        var postInputs = new[]
        {
            NamedOnnxValue.CreateFromTensor("add_6590", new DenseTensor<float>(trunk.Values, trunk.Shape)),
            NamedOnnxValue.CreateFromTensor("unsqueeze", BoolTensor(pre["unsqueeze"])),
            NamedOnnxValue.CreateFromTensor("_to_copy_3", FloatTensor(pre["_to_copy_3"]))
        };
        return providers.Run("vision_post_140.onnx", postInputs, "image_features");
    }

    internal float[] EmbedAudio(float[] features, bool[] mask, int frameCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!models.IsModernPlatform || frameCount <= 999)
        {
            var rows = EncodeAudio(features, mask, frameCount);
            return EmbedFeatures(rows, "audio");
        }
        if (frameCount is <= 0 or > 3000 || features.Length != frameCount * 128 || mask.Length != frameCount || !AllFinite(features))
            throw new ArgumentException("Audio requires 1..3000 frames with 128 features and one mask per frame");
        var accum = new float[Dimension];
        long totalValidFrames = 0;
        for (int offset = 0; offset < frameCount; offset += 999)
        {
            int take = Math.Min(999, frameCount - offset);
            int validSliceFrames = 0;
            for (int f = 0; f < take; f++)
            {
                if (mask[offset + f]) validSliceFrames++;
            }
            if (validSliceFrames == 0) continue;
            var sliceFeats = new float[take * 128];
            Array.Copy(features, offset * 128, sliceFeats, 0, take * 128);
            var sliceMask = new bool[take];
            Array.Copy(mask, offset, sliceMask, 0, take);
            var rows = EncodeAudio(sliceFeats, sliceMask, take);
            var vec = EmbedFeatures(rows, "audio");
            float weight = validSliceFrames;
            for (int i = 0; i < Dimension; i++)
                accum[i] += vec[i] * weight;
            totalValidFrames += validSliceFrames;
        }
        if (totalValidFrames == 0) throw new ArgumentException("Audio mask is empty");
        return NormalizeInPlace(accum);
    }

    internal float[] EncodeAudio(float[] features, bool[] mask, int frameCount)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (models.IsModernPlatform)
        {
            var staticFeats = scratchStaticAudioFeats ??= new float[999 * 128];
            var staticMask = scratchStaticAudioMask ??= new bool[999];
            MediaAudio.FillStaticAudioWindow(features, mask, staticFeats, staticMask);
            bool hasValidFrame = false;
            foreach (var valid in staticMask)
            {
                if (valid) { hasValidFrame = true; break; }
            }
            if (!hasValidFrame) throw new ArgumentException("Audio mask is empty");

            var cpuInputs = new[] {
                NamedOnnxValue.CreateFromTensor("input_features", new DenseTensor<float>(staticFeats, new[] { 1, 999, 128 })),
                NamedOnnxValue.CreateFromTensor("input_features_mask", new DenseTensor<bool>(staticMask, new[] { 1, 999 }))
            };
            var res = providers.Run("audio_encoder_10s.onnx", cpuInputs, "audio_features");
            return res.Values;
        }

        if (frameCount is <= 0 or > 3000 || features.Length != frameCount * 128 || mask.Length != frameCount || !AllFinite(features))
            throw new ArgumentException("Audio requires 1..3000 frames with 128 features and one mask per frame");
        bool anyValid = false;
        foreach (var valid in mask)
        {
            if (valid) { anyValid = true; break; }
        }
        if (!anyValid) throw new ArgumentException("Audio mask is empty");
        var foundPadding = false;
        foreach (var valid in mask)
        {
            if (!valid) foundPadding = true;
            else if (foundPadding) throw new ArgumentException("Audio mask must use contiguous right padding");
        }
        var inputs = new[] {
            NamedOnnxValue.CreateFromTensor("input_features", new DenseTensor<float>(features, new[] { 1, frameCount, 128 })),
            NamedOnnxValue.CreateFromTensor("input_features_mask", new DenseTensor<bool>(mask, new[] { 1, frameCount }))
        };
        int expectedRows = 0;
        int strideBlocks = (frameCount + 3) / 4;
        for (int i = 0; i < strideBlocks; i++)
        {
            if (mask[i * 4]) expectedRows++;
        }
        var rows = Encode("audio_encoder_q4.onnx", inputs, expectedRows);
        if (rows.Length != expectedRows * 512) throw new InvalidDataException("Audio encoder row count does not match stride-4 mask");
        return rows;
    }

    private float[] Encode(string graph, NamedOnnxValue[] inputs, int expectedRows)
    {
        var result = providers.Run(graph, inputs, expectedRows: expectedRows);
        if (result.Shape.Length != 2 || result.Shape[1] != 512 || result.Shape[0] <= 0)
            throw new InvalidDataException("Media encoder did not return [rows,512]");
        var rows = result.Values;
        if (!AllFinite(rows)) throw new InvalidDataException("Non-finite media features");
        return rows;
    }

    internal float[] EmbedFeatures(float[] rows, string kind)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (kind is not ("image" or "video" or "audio")) throw new ArgumentException("kind must be image, video or audio");
        if (rows.Length == 0 || rows.Length % 512 != 0 || rows.Length / 512 > MaxTokens - 4 || !AllFinite(rows))
            throw new ArgumentException("Expected nonempty finite feature rows with 512 columns");

        if (models.IsModernPlatform)
        {
            if (kind is "image" or "video")
            {
                const int seqLen = 144;
                int nValid = Math.Clamp(rows.Length / 512, 1, 140);
                var seqIds = scratchImageSeqIds ??= new long[seqLen];
                seqIds[0] = 2;
                seqIds[1] = 255999;
                for (int i = 0; i < nValid; i++) seqIds[2 + i] = 258880;
                seqIds[2 + nValid] = 258882;
                seqIds[3 + nValid] = 1;
                if (nValid + 4 < seqLen) Array.Clear(seqIds, nValid + 4, seqLen - (nValid + 4));

                var mask = scratchImageMask ??= new long[seqLen];
                int maskCount = Math.Min(nValid + 4, seqLen);
                Array.Fill(mask, 1L, 0, maskCount);
                if (maskCount < seqLen) Array.Clear(mask, maskCount, seqLen - maskCount);

                var staticFeats = scratchStaticImageFeats ??= new float[140 * 512];
                int copyFeats = Math.Min(rows.Length, staticFeats.Length);
                Array.Copy(rows, staticFeats, copyFeats);
                if (copyFeats < staticFeats.Length) Array.Clear(staticFeats, copyFeats, staticFeats.Length - copyFeats);

                var inputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(seqIds, new[] { 1, seqLen })),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, new[] { 1, seqLen })),
                    NamedOnnxValue.CreateFromTensor("image_features", new DenseTensor<float>(staticFeats, new[] { 140, 512 }))
                };

                string primaryGraph = models.IsRyzenAI && providers.HasDirectMlGraph("model_image_s144_fp16.onnx")
                    ? "model_image_s144_fp16.onnx"
                    : (models.IsRyzenAI ? "model_image_s144.onnx" : "model_image_140.onnx");
                GraphResult result;
                try
                {
                    result = providers.Run(primaryGraph, inputs, "sentence_embedding", allowCpuFallback: primaryGraph != "model_image_s144_fp16.onnx");
                }
                catch (Exception ex) when (primaryGraph == "model_image_s144_fp16.onnx" && ex is OnnxRuntimeException or InvalidDataException)
                {
                    Console.Error.WriteLine($"FP16 image fusion fallback to FP32: {ex.GetType().Name}: {ex.Message}");
                    result = providers.Run("model_image_s144.onnx", inputs, "sentence_embedding");
                }
                return NormalizeInPlace(result.Values);
            }
            else
            {
                var seqIds = scratchPaddedIds256 ??= new long[MediaAudio.StaticAudioSeqLen];
                var mask = scratchMask256 ??= new long[MediaAudio.StaticAudioSeqLen];
                var staticFeats = scratchStaticAudioFuseFeats ??= new float[MediaAudio.StaticAudioSlots * MediaAudio.AudioFeatureDim];
                _ = MediaAudio.PrepareStaticAudioFusionInputs(rows, seqIds, mask, staticFeats);

                var inputs = new[]
                {
                    NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(seqIds, new[] { 1, MediaAudio.StaticAudioSeqLen })),
                    NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, new[] { 1, MediaAudio.StaticAudioSeqLen })),
                    NamedOnnxValue.CreateFromTensor("audio_features", new DenseTensor<float>(staticFeats, new[] { MediaAudio.StaticAudioSlots, MediaAudio.AudioFeatureDim }))
                };

                string primaryAudioGraph = models.IsRyzenAI && providers.HasDirectMlGraph("model_audio_10s_fp16.onnx")
                    ? "model_audio_10s_fp16.onnx"
                    : "model_audio_10s.onnx";
                GraphResult result;
                try
                {
                    result = providers.Run(primaryAudioGraph, inputs, "sentence_embedding", allowCpuFallback: primaryAudioGraph != "model_audio_10s_fp16.onnx");
                }
                catch (Exception ex) when (primaryAudioGraph == "model_audio_10s_fp16.onnx" && ex is OnnxRuntimeException or InvalidDataException)
                {
                    Console.Error.WriteLine($"FP16 audio fusion fallback to FP32: {ex.GetType().Name}: {ex.Message}");
                    result = providers.Run("model_audio_10s.onnx", inputs, "sentence_embedding");
                }
                return NormalizeInPlace(result.Values);
            }
        }

        var marker = kind switch { "image" => "<|image|>", "video" => "<|video|>", _ => "<|audio|>" };
        // Pinned processor expands media-only input with begin/end markers, then applies tokenizer BOS/EOS.
        var prompt = (kind == "audio" ? "<|audio>" : "<|image>")
            + string.Concat(Enumerable.Repeat(marker, rows.Length / 512))
            + (kind == "audio" ? "<audio|>" : "<image|>");
        long[] markerIds = tokenizer.Encode(prompt);
        return Embed(markerIds, rows, kind);
    }

    private float[] Embed(long[] ids, float[] rows, string kind)
    {
        if (ids.Length is <= 0 or > MaxTokens) throw new ArgumentException($"Token count must be 1..{MaxTokens}; truncation is not implicit");
        int expectedCount = rows.Length / 512;
        if (CountToken(ids, 258880L) != (kind == "image" ? expectedCount : 0)
            || CountToken(ids, 258881L) != (kind == "audio" ? expectedCount : 0)
            || CountToken(ids, 258884L) != (kind == "video" ? expectedCount : 0))
            throw new InvalidDataException("Media token/feature count mismatch");

        var maskArr = ArrayPool<long>.Shared.Rent(ids.Length);
        try
        {
            Array.Fill(maskArr, 1L, 0, ids.Length);
            var inputs = new NamedOnnxValue[] {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, new[] { 1, ids.Length })),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(maskArr.AsMemory(0, ids.Length), new[] { 1, ids.Length })),
                NamedOnnxValue.CreateFromTensor("image_features", kind == "image" ? new DenseTensor<float>(rows, new[] { expectedCount, 512 }) : EmptyFeatureTensor),
                NamedOnnxValue.CreateFromTensor("video_features", kind == "video" ? new DenseTensor<float>(rows, new[] { expectedCount, 512 }) : EmptyFeatureTensor),
                NamedOnnxValue.CreateFromTensor("audio_features", kind == "audio" ? new DenseTensor<float>(rows, new[] { expectedCount, 512 }) : EmptyFeatureTensor)
            };
            var result = providers.Run("model_q4.onnx", inputs, "sentence_embedding");
            if (!result.Shape.SequenceEqual(new[] { 1, Dimension })) throw new InvalidDataException("Expected [1,768] sentence_embedding");
            var vector = result.Values;
            double normSq = 0;
            for (int i = 0; i < vector.Length; i++)
            {
                if (!float.IsFinite(vector[i])) throw new InvalidDataException("Embedding must be finite and L2-normalized");
                normSq += (double)vector[i] * vector[i];
            }
            if (Math.Abs(Math.Sqrt(normSq) - 1) > .001) throw new InvalidDataException("Embedding must be finite and L2-normalized");
            return vector;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(maskArr);
        }
    }

    internal int TrimIdle(TimeSpan idleThreshold)
    {
        int evicted = providers.TrimIdleSessions(idleThreshold);
        if (evicted > 0) ReleaseScratchBuffers();
        return evicted;
    }

    private void ReleaseScratchBuffers()
    {
        scratchPaddedIds256 = null;
        scratchMask256 = null;
        scratchStaticVisionPixels = null;
        scratchStaticVisionPos = null;
        scratchStaticAudioFeats = null;
        scratchStaticAudioMask = null;
        scratchStaticAudioFuseFeats = null;
        scratchStaticImageFeats = null;
        scratchImageSeqIds = null;
        scratchImageMask = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ReleaseScratchBuffers();
        // The background owner must finish before native sessions or model read locks are released.
        try { providers.Dispose(); }
        finally
        {
            try { tokenizer.Dispose(); }
            finally { models.Dispose(); }
        }
    }
}

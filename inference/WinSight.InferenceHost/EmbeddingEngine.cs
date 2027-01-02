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
    private int interactivePending;
    private long lastInteractiveQueryTick = long.MinValue;
    private static readonly bool LegacyCpuFastLaneEnabled =
        string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_LEGACY_CPU_FASTLANE"), "1", StringComparison.Ordinal);
    private long telemetryTextBatches;
    private long telemetryTextItems;
    private long telemetryTextWindows;
    private long telemetryRealTokens;
    private long telemetryPaddedTokens;
    private long telemetryTextWallTicks;
    private long telemetryDmlWindows;
    private long telemetryNpuS256Windows;
    private long telemetryNpuB4Windows;
    private long telemetryCpuWindows;
    private bool disposed;
    internal string Profile { get; }
    internal bool IsModernPlatform => models.IsModernPlatform;
    internal bool SupportsBatchedText => hasRyzenD256Graph || hasIntelD256Graph;
    internal bool SupportsNpuQuietBackfill => providers.IsRyzenNpuQuietBackfillReady;
    internal string QuantizationProfile
    {
        get
        {
            if (providers.IsRyzenNpuTextActive) return "a16w8-npu";
            bool hasNpuOffload = providers.IsRyzenNpuVisionConfigured
                || providers.IsRyzenNpuAudioConfigured
                || providers.HasRyzenNpuTextBatched128;
            if (models.IsRyzenAI && providers.IsRyzenFp16DynamicTextActive)
                return hasNpuOffload ? "fp16-dml+a16w8-npu" : "fp16-dml";
            if (models.IsRyzenAI && hasNpuOffload)
                return "fp32-dml+a16w8-npu";
            return models.IsRyzenAI ? "fp32-static" : models.IsIntelOpenVINO ? "int8-fp32" : "q4";
        }
    }
    internal bool TextLoaded => models.IsRyzenAI
        ? (providers.Loaded("model_text_s256_npu_a16w8.onnx") || providers.Loaded("model_text_b4_s128_npu_a16w8.onnx") || providers.Loaded("model_text_d256_fp16.onnx") || providers.Loaded("model_text_d256.onnx") || providers.Loaded("model_text_s256.onnx"))
        : models.IsIntelOpenVINO
        ? (providers.Loaded("model_text_d256.onnx") || providers.Loaded("model_text_q32.onnx"))
        : providers.Loaded("model_q4.onnx");
    internal bool VisionLoaded => models.IsModernPlatform
        ? (providers.Loaded("vision_trunk_140_npu_a16w8.onnx") || providers.Loaded("vision_encoder_static_140.onnx"))
        : providers.Loaded("vision_encoder_q4.onnx");
    internal bool AudioLoaded => models.IsModernPlatform
        ? (providers.Loaded("audio_encoder_10s_npu_a16w8.onnx") || providers.Loaded("audio_encoder_10s.onnx"))
        : providers.Loaded("audio_encoder_q4.onnx");
    internal string Preference { get; }
    internal bool ProviderDownloadsAllowed { get; }
    internal string RequestedProvider => FormatRequestedProvider(Preference);
    internal long ProviderEpoch => providers.Epoch;
    internal object ProviderStatus => providers.Status;
    internal string? PerformanceProfile => providers.PerformanceIdentity(Profile);
    internal string? PerformanceForBatch(long expectedEpoch) => providers.PerformanceIdentity(Profile, expectedEpoch);

    internal sealed record EngineTelemetrySnapshot(
        long TextBatches,
        long TextItems,
        long TextWindows,
        long RealTokens,
        long PaddedTokens,
        double TextWallMs,
        long DmlWindows,
        long NpuS256Windows,
        long NpuB4Windows,
        long CpuWindows);

    internal EngineTelemetrySnapshot GetTelemetrySnapshot()
    {
        double wallMs = Interlocked.Read(ref telemetryTextWallTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return new EngineTelemetrySnapshot(
            Interlocked.Read(ref telemetryTextBatches),
            Interlocked.Read(ref telemetryTextItems),
            Interlocked.Read(ref telemetryTextWindows),
            Interlocked.Read(ref telemetryRealTokens),
            Interlocked.Read(ref telemetryPaddedTokens),
            Math.Round(wallMs, 2),
            Interlocked.Read(ref telemetryDmlWindows),
            Interlocked.Read(ref telemetryNpuS256Windows),
            Interlocked.Read(ref telemetryNpuB4Windows),
            Interlocked.Read(ref telemetryCpuWindows));
    }

    private void RecordTextBatchStart() => Interlocked.Increment(ref telemetryTextBatches);

    private void RecordTextItemDone(long elapsedTicks)
    {
        Interlocked.Increment(ref telemetryTextItems);
        Interlocked.Add(ref telemetryTextWallTicks, elapsedTicks);
    }

    private void RecordTextWindowsStats(int count, int realTokens, int paddedTokens, string epTag)
    {
        Interlocked.Add(ref telemetryTextWindows, count);
        Interlocked.Add(ref telemetryRealTokens, realTokens);
        Interlocked.Add(ref telemetryPaddedTokens, paddedTokens);
        switch (epTag)
        {
            case "dml": Interlocked.Add(ref telemetryDmlWindows, count); break;
            case "npu_s256": Interlocked.Add(ref telemetryNpuS256Windows, count); break;
            case "npu_b4": Interlocked.Add(ref telemetryNpuB4Windows, count); break;
            default: Interlocked.Add(ref telemetryCpuWindows, count); break;
        }
    }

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
            models.ReleaseTokenizerJsonBuffer();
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

    private string SelectCpuFastLaneGraph()
    {
        if (providers.HasGraphSlot("model_text_d256_q4.onnx")) return "model_text_d256_q4.onnx";
        if (providers.HasGraphSlot("model_q4.onnx")) return "model_q4.onnx";
        if (providers.HasGraphSlot("model_text_d256.onnx")) return "model_text_d256.onnx";
        return "model_text_s256.onnx";
    }

    internal void BeginBulkWork(int itemCount = 1)
    {
        Interlocked.Increment(ref bulkGpuActive);
        if (LegacyCpuFastLaneEnabled && itemCount >= 8 && models.IsRyzenAI && providers.IsRyzenFp16DynamicTextActive)
        {
            string cpuGraph = SelectCpuFastLaneGraph();
            bool isLightweightQ4 = cpuGraph is "model_text_d256_q4.onnx" or "model_q4.onnx";
            long lastTick = Volatile.Read(ref lastInteractiveQueryTick);
            bool hasRecentInteractive = lastTick != long.MinValue && (Environment.TickCount64 - lastTick) <= 300_000;
            bool eagerOverride = string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_EAGER_CPU_FASTLANE"), "1", StringComparison.Ordinal);
            if (isLightweightQ4 || hasRecentInteractive || eagerOverride)
            {
                providers.BeginWarmCpuSlot(cpuGraph);
            }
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

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        RecordTextBatchStart();
        var result = EmbedTokenizedText(ids);
        RecordTextItemDone(System.Diagnostics.Stopwatch.GetTimestamp() - start);
        return result;
    }

    internal float[] EmbedTextInteractiveFastLane(string input)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("Text must not be empty");
        if (input.Length > 65536 || System.Text.Encoding.UTF8.GetByteCount(input) > 65536)
            throw new ArgumentException("Text exceeds 64 KiB UTF8");
        Volatile.Write(ref lastInteractiveQueryTick, Environment.TickCount64);
        long[] ids = tokenizer.Encode(input);
        if (ids.Length is <= 0 or > MaxTokens)
            throw new ArgumentException($"Token count must be 1..{MaxTokens}; truncation is not implicit");
        if (HasMediaPlaceholderToken(ids))
            throw new ArgumentException("Media placeholder tokens are not valid text-only input");

        if (!LegacyCpuFastLaneEnabled)
        {
            Interlocked.Increment(ref interactivePending);
            try
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                RecordTextBatchStart();
                var res = EmbedTokenizedText(ids);
                RecordTextItemDone(System.Diagnostics.Stopwatch.GetTimestamp() - start);
                return res;
            }
            finally
            {
                Interlocked.Decrement(ref interactivePending);
            }
        }

        if (Volatile.Read(ref bulkGpuActive) == 0 || !models.IsRyzenAI)
            return EmbedTokenizedText(ids);

        // Dual-lane fast path: while GPU/NPU bulk batch holds DirectML/VitisAI, run the short interactive query concurrently on the pre-warmed independent CPU graph slot.
        string cpuGraph = SelectCpuFastLaneGraph();
        bool useDynamicCpu = cpuGraph is "model_text_d256_q4.onnx" or "model_q4.onnx" or "model_text_d256.onnx";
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
        <= 128 => 128,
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

    internal void EmbedTextBatch(string?[] rawInputs, string?[] errors, Span<byte> outputBytes, bool preferNpuQuiet = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long batchStartTick = System.Diagnostics.Stopwatch.GetTimestamp();
        RecordTextBatchStart();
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
        bool hasNpuB4S128 = models.IsRyzenAI && providers.HasRyzenNpuTextBatched128;
        bool hasNpuQuietB4S128 = models.IsRyzenAI && providers.HasRyzenNpuTextQuietBatched128;
        bool hasNpuS256 = models.IsRyzenAI && providers.HasRyzenNpuTextS256;
        bool npuOnlyQuiet = preferNpuQuiet && !npuPrimary && models.IsRyzenAI && (hasNpuQuietB4S128 || hasNpuS256);
        bool npuCoProcess = !npuPrimary && !npuOnlyQuiet && models.IsRyzenAI && (hasNpuB4S128 || providers.HasRyzenNpuTextCoProcessor) && providers.HasDirectMlDynamicTextSlot && count >= 16;

        if (npuPrimary || npuOnlyQuiet || npuCoProcess)
        {
            var allJobs = new List<(int ItemIndex, TextWindowing.WindowSlice Window)>(count);
            for (int i = 0; i < count; i++)
            {
                if (errors[i] is not null || tokenized[i] is null) continue;
                foreach (var w in TextWindowing.ExtractWindows(tokenized[i]!))
                    allJobs.Add((i, w));
            }

            if (allJobs.Count == 0)
                return;

            int longJobCount = 0;
            for (int i = 0; i < allJobs.Count; i++)
            {
                if (allJobs[i].Window.ValidCount > 128) longJobCount++;
            }

            bool useWorkStealing = !npuOnlyQuiet && providers.HasDirectMlDynamicTextSlot
                && (npuPrimary
                    ? allJobs.Count >= 4
                    : EpPlacementPolicy.ShouldEnableAutoNpuCoProcess(allJobs.Count, longJobCount));
            if (useWorkStealing)
            {
                var jobResults = new float[allJobs.Count][];
                var failedJobs = new List<int>();
                var failedGate = new object();
                var queue = new EpPlacementPolicy.WorkStealingTextQueue(
                    allJobs.Select((j, idx) => (idx, j.Window.ValidCount, BucketSeqLen(j.Window.ValidCount))));

                bool activeS256 = hasNpuS256;
                bool activeB4S128 = hasNpuB4S128;
                if (!npuPrimary)
                {
                    bool readyS256 = hasNpuS256 && providers.IsActiveSlotReady("model_text_s256_npu_a16w8.onnx");
                    bool readyB4S128 = hasNpuB4S128 && providers.IsActiveSlotReady("model_text_b4_s128_npu_a16w8.onnx");
                    bool wantS256 = hasNpuS256 && longJobCount > 0;
                    // Allow B4x128 work-stealing in mixed batches as well once enough <=128 windows exist:
                    // TryDequeueForNpu drains longJobs on s256 first, then steals <=128 from the tail while GPU drains short buckets from the head.
                    int shortMedJobCount = allJobs.Count - longJobCount;
                    bool wantB4S128 = hasNpuB4S128 && shortMedJobCount >= 32 && allJobs.Count >= 96;

                    if (wantS256 && !readyS256)
                        providers.BeginWarmActiveSlot("model_text_s256_npu_a16w8.onnx");
                    if (wantB4S128 && !readyB4S128)
                        providers.BeginWarmActiveSlot("model_text_b4_s128_npu_a16w8.onnx");

                    activeS256 = wantS256 && readyS256;
                    activeB4S128 = wantB4S128 && readyB4S128;
                }

                Task npuTask = (activeS256 || activeB4S128)
                    ? Task.Run(() =>
                    {
                        var npuChunk = new List<int>(4);
                        while (queue.TryDequeueForNpu(activeB4S128, activeS256, allowPartialB4: false, out bool isBatched128, npuChunk))
                        {
                            try
                            {
                                if (isBatched128)
                                {
                                    RunNpuBatched128(allJobs, npuChunk, jobResults);
                                }
                                else
                                {
                                    int jobIdx = npuChunk[0];
                                    jobResults[jobIdx] = RunNpuSingle256(allJobs[jobIdx].Window);
                                }
                            }
                            catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException or IOException)
                            {
                                Console.Error.WriteLine($"NPU Work-Stealing worker halting and rerouting {npuChunk.Count} job(s) to DirectML: {ex.GetType().Name}: {ex.Message}");
                                lock (failedGate)
                                    failedJobs.AddRange(npuChunk);
                                break;
                            }
                        }
                    })
                    : Task.CompletedTask;

                var gpuChunk = new List<int>(64);
                while (queue.TryDequeueForGpu(out int seqBucket, gpuChunk))
                {
                    YieldIfInteractiveWaiting();
                    RunDynamicWindowChunk(allJobs, gpuChunk, seqBucket, jobResults, failedJobs, failedGate);
                }

                npuTask.GetAwaiter().GetResult();

                if (failedJobs.Count > 0)
                {
                    foreach (int jobIdx in failedJobs)
                    {
                        int itemIdx = allJobs[jobIdx].ItemIndex;
                        if (errors[itemIdx] is not null) continue;
                        try
                        {
                            jobResults[jobIdx] = RunSingleDynamicWindow(allJobs[jobIdx].Window);
                        }
                        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                            or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                        {
                            errors[itemIdx] = $"{ex.GetType().Name}: {ex.Message}";
                            Console.Error.WriteLine($"Item {itemIdx} failed: {ex.GetType().Name}");
                        }
                    }
                }

                var wsAccums = new float[count][];
                for (int jobIdx = 0; jobIdx < allJobs.Count; jobIdx++)
                {
                    int itemIdx = allJobs[jobIdx].ItemIndex;
                    if (errors[itemIdx] is not null) continue;
                    var vec = jobResults[jobIdx];
                    if (vec is null) continue;
                    var accum = wsAccums[itemIdx] ??= new float[Dimension];
                    float weight = allJobs[jobIdx].Window.Weight;
                    for (int c = 0; c < Dimension; c++)
                        accum[c] += vec[c] * weight;
                }

                for (int i = 0; i < count; i++)
                {
                    if (errors[i] is not null || wsAccums[i] is null) continue;
                    var vec = NormalizeInPlace(wsAccums[i]);
                    WriteVectorLittleEndian(outputBytes.Slice(i * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
                    Interlocked.Increment(ref telemetryTextItems);
                }
                Interlocked.Add(ref telemetryTextWallTicks, System.Diagnostics.Stopwatch.GetTimestamp() - batchStartTick);
                return;
            }

            if (npuPrimary || npuOnlyQuiet)
            {
                var pureAccums = new float[count][];
                var jobResults = new float[allJobs.Count][];
                var failedNpuQuietJobs = npuOnlyQuiet ? new List<int>() : null;
                var queue = new EpPlacementPolicy.WorkStealingTextQueue(
                    allJobs.Select((j, idx) => (idx, j.Window.ValidCount, BucketSeqLen(j.Window.ValidCount))));
                var npuChunk = new List<int>(4);
                while (queue.TryDequeueForNpu(hasNpuB4S128, hasNpuS256, allowPartialB4: true, out bool isBatched128, npuChunk))
                {
                    try
                    {
                        if (isBatched128 && npuChunk.Count >= 2)
                        {
                            RunNpuBatched128(allJobs, npuChunk, jobResults);
                        }
                        else
                        {
                            foreach (int jobIdx in npuChunk)
                            {
                                if (hasNpuS256)
                                    jobResults[jobIdx] = RunNpuSingle256(allJobs[jobIdx].Window);
                                else if (hasNpuB4S128)
                                    RunNpuBatched128(allJobs, [jobIdx], jobResults);
                                else
                                    throw new InvalidDataException("No NPU text graph is available.");
                            }
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                        or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                    {
                        if (failedNpuQuietJobs is not null)
                        {
                            failedNpuQuietJobs.AddRange(npuChunk);
                        }
                        else
                        {
                            foreach (int jobIdx in npuChunk)
                            {
                                int itemIdx = allJobs[jobIdx].ItemIndex;
                                errors[itemIdx] ??= $"{ex.GetType().Name}: {ex.Message}";
                                Console.Error.WriteLine($"Item {itemIdx} failed: {ex.GetType().Name}");
                            }
                        }
                    }
                }

                if (failedNpuQuietJobs is { Count: > 0 })
                {
                    foreach (int jobIdx in failedNpuQuietJobs)
                    {
                        int itemIdx = allJobs[jobIdx].ItemIndex;
                        if (errors[itemIdx] is not null) continue;
                        try
                        {
                            jobResults[jobIdx] = RunSingleDynamicWindow(allJobs[jobIdx].Window);
                        }
                        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException
                            or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException)
                        {
                            errors[itemIdx] = $"{ex.GetType().Name}: {ex.Message}";
                            Console.Error.WriteLine($"Item {itemIdx} failed: {ex.GetType().Name}");
                        }
                    }
                }

                for (int jobIdx = 0; jobIdx < allJobs.Count; jobIdx++)
                {
                    int itemIdx = allJobs[jobIdx].ItemIndex;
                    if (errors[itemIdx] is not null) continue;
                    var vec = jobResults[jobIdx];
                    if (vec is null) continue;
                    var accum = pureAccums[itemIdx] ??= new float[Dimension];
                    float weight = allJobs[jobIdx].Window.Weight;
                    for (int c = 0; c < Dimension; c++)
                        accum[c] += vec[c] * weight;
                }

                for (int i = 0; i < count; i++)
                {
                    if (errors[i] is not null || pureAccums[i] is null) continue;
                    var vec = NormalizeInPlace(pureAccums[i]);
                    WriteVectorLittleEndian(outputBytes.Slice(i * Dimension * sizeof(float), Dimension * sizeof(float)), vec);
                    Interlocked.Increment(ref telemetryTextItems);
                }
                Interlocked.Add(ref telemetryTextWallTicks, System.Diagnostics.Stopwatch.GetTimestamp() - batchStartTick);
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
            // Group by sequence-length bucket and sort ascending by ValidCount inside each bucket to minimize padding waste.
            foreach (var bucketGroup in jobs.GroupBy(j => BucketSeqLen(j.Window.ValidCount)))
            {
                var sorted = bucketGroup.ToArray();
                Array.Sort(sorted, static (a, b) => a.Window.ValidCount.CompareTo(b.Window.ValidCount));
                RunDynamicWindowBatch(sorted, accums, bucketGroup.Key, fallbackItems);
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
            Interlocked.Increment(ref telemetryTextItems);
        }
        Interlocked.Add(ref telemetryTextWallTicks, System.Diagnostics.Stopwatch.GetTimestamp() - batchStartTick);
    }

    private void RunNpuBatched128(
        List<(int ItemIndex, TextWindowing.WindowSlice Window)> allJobs,
        List<int> jobIndices,
        float[][] jobResults)
    {
        const int fixedBatch = 4;
        const int fixedSeq = 128;
        const int elemCount = fixedBatch * fixedSeq;
        int validRows = Math.Min(fixedBatch, jobIndices.Count);
        var bIds = ArrayPool<long>.Shared.Rent(elemCount);
        var bMask = ArrayPool<long>.Shared.Rent(elemCount);
        try
        {
            Array.Clear(bIds, 0, elemCount);
            Array.Clear(bMask, 0, elemCount);
            for (int r = 0; r < validRows; r++)
            {
                var w = allJobs[jobIndices[r]].Window;
                int vc = Math.Min(fixedSeq, w.ValidCount);
                Array.Copy(w.Ids, 0, bIds, r * fixedSeq, vc);
                Array.Copy(w.Mask, 0, bMask, r * fixedSeq, vc);
            }
            if (validRows < fixedBatch && validRows > 0)
            {
                var w0 = allJobs[jobIndices[0]].Window;
                int vc0 = Math.Min(fixedSeq, w0.ValidCount);
                for (int r = validRows; r < fixedBatch; r++)
                {
                    Array.Copy(w0.Ids, 0, bIds, r * fixedSeq, vc0);
                    Array.Copy(w0.Mask, 0, bMask, r * fixedSeq, vc0);
                }
            }
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds.AsMemory(0, elemCount), new[] { fixedBatch, fixedSeq })),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask.AsMemory(0, elemCount), new[] { fixedBatch, fixedSeq }))
            };
            var res = providers.Run("model_text_b4_s128_npu_a16w8.onnx", inputs, "sentence_embedding", expectedRows: fixedBatch, allowCpuFallback: false);
            int realB4 = 0;
            for (int r = 0; r < validRows; r++) realB4 += Math.Min(fixedSeq, allJobs[jobIndices[r]].Window.ValidCount);
            RecordTextWindowsStats(validRows, realB4, elemCount, "npu_b4");
            for (int r = 0; r < validRows; r++)
            {
                var row = new float[Dimension];
                Array.Copy(res.Values, r * Dimension, row, 0, Dimension);
                jobResults[jobIndices[r]] = NormalizeInPlace(row);
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(bIds);
            ArrayPool<long>.Shared.Return(bMask);
        }
    }

    private float[] RunNpuSingle256(TextWindowing.WindowSlice w)
    {
        const int fixedSeq = TextWindowing.WindowSeqLen;
        var bIds = ArrayPool<long>.Shared.Rent(fixedSeq);
        var bMask = ArrayPool<long>.Shared.Rent(fixedSeq);
        try
        {
            Array.Clear(bIds, 0, fixedSeq);
            Array.Clear(bMask, 0, fixedSeq);
            int vc = Math.Min(fixedSeq, w.ValidCount);
            Array.Copy(w.Ids, 0, bIds, 0, vc);
            Array.Copy(w.Mask, 0, bMask, 0, vc);
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds.AsMemory(0, fixedSeq), new[] { 1, fixedSeq })),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask.AsMemory(0, fixedSeq), new[] { 1, fixedSeq }))
            };
            var res = providers.Run("model_text_s256_npu_a16w8.onnx", inputs, "sentence_embedding", expectedRows: 1, allowCpuFallback: false);
            RecordTextWindowsStats(1, Math.Min(fixedSeq, w.ValidCount), fixedSeq, "npu_s256");
            return NormalizeInPlace(res.Values);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(bIds);
            ArrayPool<long>.Shared.Return(bMask);
        }
    }

    private float[] RunSingleDynamicWindow(TextWindowing.WindowSlice w)
    {
        int seqLen = BucketSeqLen(w.ValidCount);
        var bIds = ArrayPool<long>.Shared.Rent(seqLen);
        var bMask = ArrayPool<long>.Shared.Rent(seqLen);
        try
        {
            Array.Clear(bIds, 0, seqLen);
            Array.Clear(bMask, 0, seqLen);
            int vc = Math.Min(seqLen, w.ValidCount);
            Array.Copy(w.Ids, 0, bIds, 0, vc);
            Array.Copy(w.Mask, 0, bMask, 0, vc);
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
                Console.Error.WriteLine($"FP16 dynamic text window fallback to FP32: {ex.GetType().Name}: {ex.Message}");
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

    private void RunDynamicWindowChunk(
        List<(int ItemIndex, TextWindowing.WindowSlice Window)> allJobs,
        List<int> jobIndices,
        int seqLen,
        float[][] jobResults,
        List<int> failedJobs,
        object failedGate)
    {
        int b = jobIndices.Count;
        int maxBatchSize = seqLen <= 64 ? 64 : seqLen <= 128 ? 32 : 16;
        int paddedB = EpPlacementPolicy.BucketBatchSize(b, maxBatchSize);
        int elemCount = paddedB * seqLen;
        var bIds = ArrayPool<long>.Shared.Rent(elemCount);
        var bMask = ArrayPool<long>.Shared.Rent(elemCount);
        try
        {
            Array.Clear(bIds, 0, elemCount);
            Array.Clear(bMask, 0, elemCount);
            for (int r = 0; r < b; r++)
            {
                var w = allJobs[jobIndices[r]].Window;
                int vc = Math.Min(seqLen, w.ValidCount);
                Array.Copy(w.Ids, 0, bIds, r * seqLen, vc);
                Array.Copy(w.Mask, 0, bMask, r * seqLen, vc);
            }
            var w0 = allJobs[jobIndices[0]].Window;
            int vc0 = Math.Min(seqLen, w0.ValidCount);
            for (int r = b; r < paddedB; r++)
            {
                Array.Copy(w0.Ids, 0, bIds, r * seqLen, vc0);
                Array.Copy(w0.Mask, 0, bMask, r * seqLen, vc0);
            }
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(bIds.AsMemory(0, elemCount), new[] { paddedB, seqLen })),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(bMask.AsMemory(0, elemCount), new[] { paddedB, seqLen }))
            };
            try
            {
                var dynamicGraph = models.IsRyzenAI ? RyzenDynamicTextGraph : "model_text_d256.onnx";
                PooledGraphResult res;
                bool usedCpuFallback = false;
                try
                {
                    res = providers.RunPooled(dynamicGraph, inputs, "sentence_embedding", expectedRows: paddedB, allowCpuFallback: dynamicGraph != "model_text_d256_fp16.onnx");
                }
                catch (Exception ex) when (dynamicGraph == "model_text_d256_fp16.onnx" && ex is OnnxRuntimeException or InvalidDataException)
                {
                    Console.Error.WriteLine($"FP16 dynamic text batch fallback to FP32: {ex.GetType().Name}: {ex.Message}");
                    res = providers.RunPooled("model_text_d256.onnx", inputs, "sentence_embedding", expectedRows: paddedB);
                    usedCpuFallback = true;
                }
                using (res)
                {
                    int realWs = 0;
                    for (int r = 0; r < b; r++) realWs += Math.Min(seqLen, allJobs[jobIndices[r]].Window.ValidCount);
                    string wsEpTag = (!usedCpuFallback && providers.HasDirectMlGraph(dynamicGraph)) ? "dml" : "cpu";
                    RecordTextWindowsStats(b, realWs, elemCount, wsEpTag);
                    for (int r = 0; r < b; r++)
                    {
                        var row = new float[Dimension];
                        res.Values.Slice(r * Dimension, Dimension).CopyTo(row);
                        jobResults[jobIndices[r]] = NormalizeInPlace(row);
                    }
                }
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException or IOException)
            {
                Console.Error.WriteLine($"Work-Stealing GPU chunk failed (b={b}, padded={paddedB}, seq={seqLen}): {ex.GetType().Name}: {ex.Message}");
                lock (failedGate)
                    failedJobs.AddRange(jobIndices);
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(bIds);
            ArrayPool<long>.Shared.Return(bMask);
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

    private void YieldIfInteractiveWaiting()
    {
        if (Volatile.Read(ref interactivePending) <= 0) return;
        for (int spin = 0; spin < 20 && Volatile.Read(ref interactivePending) > 0; spin++)
            Thread.Yield();
    }

    private void RunDynamicWindowBatch(
        IEnumerable<(int ItemIndex, TextWindowing.WindowSlice Window)> windowJobs,
        float[][] accums,
        int? forcedSeqLen = null,
        HashSet<int>? fallbackItems = null)
    {
        // Power-of-2 batching eliminates DirectML dummy-row padding waste; fallbackItems catches any OOM/runtime error per item.
        int maxBatchSize = forcedSeqLen is <= 64 ? 64 : forcedSeqLen is <= 128 ? 32 : 16;
        var items = windowJobs as IReadOnlyList<(int ItemIndex, TextWindowing.WindowSlice Window)> ?? windowJobs.ToArray();
        int cursor = 0;
        while (cursor < items.Count)
        {
            YieldIfInteractiveWaiting();
            long lastIq = Volatile.Read(ref lastInteractiveQueryTick);
            // Short 1.5s preemptive yield window instead of rigid 10s 4x throughput penalty.
            bool recentInteractive = lastIq != long.MinValue && (Environment.TickCount64 - lastIq) <= 1_500;
            int adaptiveCap = recentInteractive
                ? (forcedSeqLen is <= 64 ? 32 : forcedSeqLen is <= 128 ? 16 : 8)
                : maxBatchSize;
            int take = EpPlacementPolicy.SnapDynamicBatchSize(items.Count - cursor, adaptiveCap);
            var batch = new (int ItemIndex, TextWindowing.WindowSlice Window)[take];
            for (int i = 0; i < take; i++)
                batch[i] = items[cursor + i];
            cursor += take;
            if (fallbackItems is not null && batch.All(x => fallbackItems.Contains(x.ItemIndex))) continue;
            int b = batch.Length;
            int paddedB = b;
            int batchMaxValid = 0;
            for (int i = 0; i < b; i++)
            {
                if (batch[i].Window.ValidCount > batchMaxValid)
                    batchMaxValid = batch[i].Window.ValidCount;
            }
            int seqLen = BucketSeqLen(batchMaxValid);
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
                    PooledGraphResult res;
                    bool usedCpuFallback = false;
                    try
                    {
                        res = providers.RunPooled(dynamicGraph, inputs, "sentence_embedding", expectedRows: paddedB, allowCpuFallback: dynamicGraph != "model_text_d256_fp16.onnx");
                    }
                    catch (Exception ex) when (dynamicGraph == "model_text_d256_fp16.onnx" && ex is OnnxRuntimeException or InvalidDataException)
                    {
                        Console.Error.WriteLine($"FP16 dynamic text batch fallback to FP32: {ex.GetType().Name}: {ex.Message}");
                        res = providers.RunPooled("model_text_d256.onnx", inputs, "sentence_embedding", expectedRows: paddedB);
                        usedCpuFallback = true;
                    }
                    using (res)
                    {
                        int realDyn = 0;
                        for (int r = 0; r < b; r++) realDyn += Math.Min(seqLen, batch[r].Window.ValidCount);
                        string dynEpTag = (!usedCpuFallback && providers.HasDirectMlGraph(dynamicGraph)) ? "dml" : "cpu";
                        RecordTextWindowsStats(b, realDyn, elemCount, dynEpTag);
                        for (int r = 0; r < b; r++)
                        {
                            if (fallbackItems is not null && fallbackItems.Contains(batch[r].ItemIndex)) continue;
                            var rowSpan = res.Values.Slice(r * Dimension, Dimension);
                            double sum = 0;
                            for (int c = 0; c < Dimension; c++) sum += (double)rowSpan[c] * rowSpan[c];
                            float inv = (float)(1.0 / Math.Max(1e-12, Math.Sqrt(sum)));
                            float weight = batch[r].Window.Weight;
                            var accum = accums[batch[r].ItemIndex];
                            for (int c = 0; c < Dimension; c++)
                                accum[c] += rowSpan[c] * inv * weight;
                        }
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
            // Skip tiny trailing remainders (<=32 frames, <0.32s such as the 3-frame tail of 30s/3000-frame clips) after at least one full window to avoid +33% NPU waste.
            if (offset > 0 && take <= 32 && totalValidFrames > 0) break;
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
            if (models.IsRyzenAI && providers.IsRyzenNpuAudioConfigured)
            {
                try
                {
                    return EncodeAudioRyzenNpu(cpuInputs);
                }
                catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException)
                {
                    Console.Error.WriteLine($"Audio NPU fallback to CPU: {ex.GetType().Name}: {ex.Message}");
                }
            }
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

    private float[] EncodeAudioRyzenNpu(NamedOnnxValue[] staticInputs)
    {
        var outputs = providers.RunMultiOutput("audio_encoder_10s_npu_a16w8.onnx", staticInputs, ["linear_134", "slice_8"], allowCpuFallback: false);
        if (!outputs.TryGetValue("linear_134", out var featOut)
            || featOut.FloatValues is null
            || !featOut.Shape.SequenceEqual([1, MediaAudio.StaticAudioSlots, MediaAudio.AudioFeatureDim])
            || featOut.FloatValues.Length != MediaAudio.StaticAudioSlots * MediaAudio.AudioFeatureDim)
        {
            throw new InvalidDataException("Audio NPU encoder returned invalid linear_134 tensor shape.");
        }
        if (!outputs.TryGetValue("slice_8", out var maskOut)
            || maskOut.BoolValues is null
            || !maskOut.Shape.SequenceEqual([1, MediaAudio.StaticAudioSlots])
            || maskOut.BoolValues.Length != MediaAudio.StaticAudioSlots)
        {
            throw new InvalidDataException("Audio NPU encoder returned invalid slice_8 mask shape.");
        }

        var rawFeats = featOut.FloatValues;
        var rowMask = maskOut.BoolValues;
        int validRows = 0;
        for (int r = 0; r < MediaAudio.StaticAudioSlots; r++)
        {
            if (rowMask[r]) validRows++;
        }
        if (validRows <= 0)
            throw new InvalidDataException("Audio NPU encoder produced zero valid rows.");

        var packed = new float[validRows * MediaAudio.AudioFeatureDim];
        int dstRow = 0;
        for (int r = 0; r < MediaAudio.StaticAudioSlots; r++)
        {
            if (!rowMask[r]) continue;
            Array.Copy(rawFeats, r * MediaAudio.AudioFeatureDim, packed, dstRow * MediaAudio.AudioFeatureDim, MediaAudio.AudioFeatureDim);
            dstRow++;
        }
        if (!AllFinite(packed))
            throw new InvalidDataException("Non-finite audio NPU features.");
        return packed;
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

    internal int TrimIdle(TimeSpan idleThreshold, bool preserveInteractiveText = false)
    {
        int evicted = providers.TrimIdleSessions(idleThreshold, preserveInteractiveText);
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

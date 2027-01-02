using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace WinSight.InferenceHost;

/// <summary>
/// Optional local reranker loaded lazily from &lt;modelRoot&gt;/reranker-v3.5-ONNX/, ../reranker-v3.5-ONNX/,
/// or &lt;modelRoot&gt;/reranker/. Supports Jina v3/v3.5 listwise DirectML models and legacy cross-encoders
/// with automatic DirectML GPU -> CPU fallback and 3-minute idle eviction.
/// </summary>
internal sealed class RerankerEngine : IDisposable
{
    internal const int MaxCandidatesPerRequest = 30;
    private const int CrossEncoderBatchSize = 8;
    private const uint MicrosoftBasicRenderVendorId = 0x1414;
    private static readonly TimeSpan IdleEvictionThreshold = TimeSpan.FromMinutes(10);
    private static readonly int[] ListwiseSeqLenBuckets = { 256, 512, 640 };

    private const int MinRemainingDeadlineMs = 120;
    private readonly object gate = new();
    private readonly string? modelPath;
    private readonly string? cpuModelPath;
    private readonly string? tokenizerPath;
    private readonly string requestedDevice;
    private string architecture;
    private string preferredProvider;
    private int maxLength;
    private int maxPromptTokens;
    private int maxCandidatesPerBatch;
    private long clsTokenId;
    private long sepTokenId;
    private long padTokenId;
    private long embedTokenId;
    private long rerankTokenId;
    private long imStartTokenId;
    private long imEndTokenId;
    private bool doubleSep;
    private bool applySigmoid;
    private string inputIdsName = "input_ids";
    private string attentionMaskName = "attention_mask";
    private string positionIdsName = "position_ids";
    private string anchorIndicesName = "anchor_indices";
    private string configuredOutputName;
    private readonly Timer? idleTimer;

    private NativeTokenizer? tokenizer;
    private InferenceSession? session;
    private bool hasTokenTypeIds;
    private bool hasPositionIds;
    private bool hasAnchorIndices;
    private string resolvedOutputName;
    private string? activeProviderName;
    private int sessionLoadedFlag;
    private int warmupStarted;
    private long lastUsedTick = long.MinValue;
    private long telemetryColdSkips;
    private long telemetryBackgroundWarmups;
    private long telemetryWarmRuns;
    private long telemetryWarmWallTicks;
    private long telemetryDeadlineDrops;
    private long telemetrySupersededDrops;
    private bool disposed;

    // Pre-encoded listwise prompt template fragments populated on first load
    private long[]? headerTokens;
    private long[]? newlineTokens;
    private long[]? queryPrefixTokens;
    private long[]? assistantSuffixTokens;

    internal bool IsAvailable => !disposed && modelPath is not null && tokenizerPath is not null;
    internal bool IsLoaded => !disposed && Volatile.Read(ref sessionLoadedFlag) != 0;
    internal string? ActiveProviderName => Volatile.Read(ref activeProviderName);
    internal string Architecture => architecture;
    internal string? ModelPath => modelPath;

    internal sealed record RerankerTelemetrySnapshot(
        long ColdSkips,
        long BackgroundWarmups,
        long WarmRuns,
        double WarmWallMs,
        long DeadlineDrops,
        long SupersededDrops);

    internal RerankerTelemetrySnapshot GetTelemetrySnapshot()
    {
        double wallMs = Interlocked.Read(ref telemetryWarmWallTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return new RerankerTelemetrySnapshot(
            Interlocked.Read(ref telemetryColdSkips),
            Interlocked.Read(ref telemetryBackgroundWarmups),
            Interlocked.Read(ref telemetryWarmRuns),
            Math.Round(wallMs, 2),
            Interlocked.Read(ref telemetryDeadlineDrops),
            Interlocked.Read(ref telemetrySupersededDrops));
    }

    internal void RecordDeadlineDrop() => Interlocked.Increment(ref telemetryDeadlineDrops);
    internal void RecordSupersededDrop() => Interlocked.Increment(ref telemetrySupersededDrops);

    internal RerankerEngine(string modelRoot, string device = "auto")
    {
        requestedDevice = string.IsNullOrWhiteSpace(device) ? "auto" : device.Trim();
        architecture = "cross_encoder";
        preferredProvider = "CPU";
        maxLength = 256;
        maxPromptTokens = 640;
        maxCandidatesPerBatch = 12;
        clsTokenId = 0;
        sepTokenId = 2;
        padTokenId = 1;
        embedTokenId = 151670;
        rerankTokenId = 151671;
        imStartTokenId = 151644;
        imEndTokenId = 151645;
        doubleSep = true;
        applySigmoid = true;
        configuredOutputName = "logits";
        resolvedOutputName = "logits";

        if (string.IsNullOrWhiteSpace(modelRoot))
            return;

        string fullRoot = Path.GetFullPath(modelRoot);
        string? parentRoot = Directory.GetParent(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        var candidateDirs = new List<string>(4)
        {
            Path.Combine(fullRoot, "reranker-v3.5-ONNX"),
        };
        if (!string.IsNullOrEmpty(parentRoot))
            candidateDirs.Add(Path.Combine(parentRoot, "reranker-v3.5-ONNX"));
        candidateDirs.Add(Path.Combine(fullRoot, "reranker"));
        if (!string.IsNullOrEmpty(parentRoot))
            candidateDirs.Add(Path.Combine(parentRoot, "reranker"));

        foreach (string dir in candidateDirs)
        {
            if (TryResolveDir(dir, out string? resolvedModel, out string? resolvedCpuModel, out string? resolvedTok, out string? manifestFile))
            {
                modelPath = resolvedModel;
                cpuModelPath = resolvedCpuModel;
                tokenizerPath = resolvedTok;
                if (Path.GetFileName(dir).Contains("reranker-v3", StringComparison.OrdinalIgnoreCase))
                {
                    architecture = "jina_reranker_v3_listwise";
                    preferredProvider = "DirectML";
                    maxLength = 2048;
                    padTokenId = 151643;
                    configuredOutputName = "anchor_embeddings";
                    resolvedOutputName = "anchor_embeddings";
                }
                if (manifestFile is not null)
                    ApplyManifest(manifestFile);
                break;
            }
        }

        if (IsAvailable)
        {
            idleTimer = new Timer(_ =>
            {
                try { TrimIdle(IdleEvictionThreshold); } catch { }
            }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        }
    }

    private static bool TryResolveDir(string dir, out string? resolvedModel, out string? resolvedCpuModel, out string? resolvedTokenizer, out string? manifestFile)
    {
        resolvedModel = null;
        resolvedCpuModel = null;
        resolvedTokenizer = null;
        manifestFile = null;

        if (!Directory.Exists(dir) || ModelManifest.HasReparseAncestor(dir))
            return false;

        string manifestCandidate = Path.Combine(dir, "reranker-manifest.json");
        string? manifestModelRel = null;
        string? manifestCpuModelRel = null;
        string? manifestTokRel = null;
        if (File.Exists(manifestCandidate) && !ModelManifest.HasReparseAncestor(manifestCandidate))
        {
            manifestFile = manifestCandidate;
            try
            {
                using var stream = File.OpenRead(manifestCandidate);
                if (stream.Length <= 65536)
                {
                    using var doc = JsonDocument.Parse(stream);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("modelFile", out var mf) && mf.ValueKind == JsonValueKind.String)
                        manifestModelRel = mf.GetString();
                    if (root.TryGetProperty("cpuModelFile", out var cmf) && cmf.ValueKind == JsonValueKind.String)
                        manifestCpuModelRel = cmf.GetString();
                    if (root.TryGetProperty("tokenizerFile", out var tf) && tf.ValueKind == JsonValueKind.String)
                        manifestTokRel = tf.GetString();
                }
            }
            catch
            {
                // Keep defaults / fallback filename scan below if manifest is malformed.
            }
        }

        string tokPath = ResolveSafeSubpath(dir, manifestTokRel ?? "tokenizer.json");
        if (string.IsNullOrEmpty(tokPath) || !File.Exists(tokPath) || ModelManifest.HasReparseAncestor(tokPath))
            return false;

        if (!string.IsNullOrWhiteSpace(manifestCpuModelRel))
        {
            string cpuFull = ResolveSafeSubpath(dir, manifestCpuModelRel!);
            if (!string.IsNullOrEmpty(cpuFull) && File.Exists(cpuFull) && !ModelManifest.HasReparseAncestor(cpuFull))
                resolvedCpuModel = cpuFull;
        }
        if (resolvedCpuModel is null)
        {
            string defaultQ8 = ResolveSafeSubpath(dir, Path.Combine("onnx", "model_q8_cpu.onnx"));
            if (!string.IsNullOrEmpty(defaultQ8) && File.Exists(defaultQ8) && !ModelManifest.HasReparseAncestor(defaultQ8))
                resolvedCpuModel = defaultQ8;
        }

        var candidates = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(manifestModelRel))
            candidates.Add(manifestModelRel!);
        candidates.AddRange(new[]
        {
            Path.Combine("onnx", "model_fp16_dml.onnx"),
            Path.Combine("onnx", "model_q4_dml.onnx"),
            "model_int8.onnx",
            "model_q4.onnx",
            "model.onnx"
        });

        foreach (string rel in candidates)
        {
            string full = ResolveSafeSubpath(dir, rel);
            if (!string.IsNullOrEmpty(full) && File.Exists(full) && !ModelManifest.HasReparseAncestor(full))
            {
                resolvedModel = full;
                resolvedTokenizer = tokPath;
                return true;
            }
        }
        return false;
    }

    private static string ResolveSafeSubpath(string baseDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return string.Empty;
        string fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(baseDir, relativePath));
        return combined.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase) ? combined : string.Empty;
    }

    private void ApplyManifest(string manifestFile)
    {
        try
        {
            using var stream = File.OpenRead(manifestFile);
            if (stream.Length > 65536) return;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            if (root.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(arch.GetString()))
                architecture = arch.GetString()!;
            if (root.TryGetProperty("preferredProvider", out var prov) && prov.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prov.GetString()))
                preferredProvider = prov.GetString()!;
            if (root.TryGetProperty("maxLength", out var ml) && ml.TryGetInt32(out int mlVal) && mlVal is >= 32 and <= 4096)
                maxLength = mlVal;
            if (root.TryGetProperty("maxPromptTokens", out var mpt) && mpt.TryGetInt32(out int mptVal) && mptVal is >= 64 and <= 4096)
                maxPromptTokens = mptVal;
            if (root.TryGetProperty("maxCandidatesPerBatch", out var mcb) && mcb.TryGetInt32(out int mcbVal) && mcbVal is >= 1 and <= MaxCandidatesPerRequest)
                maxCandidatesPerBatch = mcbVal;

            if (root.TryGetProperty("clsTokenId", out var cls) && cls.TryGetInt64(out long clsVal) && clsVal >= 0)
                clsTokenId = clsVal;
            if (root.TryGetProperty("sepTokenId", out var sep) && sep.TryGetInt64(out long sepVal) && sepVal >= 0)
                sepTokenId = sepVal;
            if (root.TryGetProperty("padTokenId", out var pad) && pad.TryGetInt64(out long padVal) && padVal >= 0)
                padTokenId = padVal;
            if (root.TryGetProperty("embedTokenId", out var emb) && emb.TryGetInt64(out long embVal) && embVal >= 0)
                embedTokenId = embVal;
            if (root.TryGetProperty("rerankTokenId", out var rrk) && rrk.TryGetInt64(out long rrkVal) && rrkVal >= 0)
                rerankTokenId = rrkVal;
            if (root.TryGetProperty("imStartTokenId", out var ims) && ims.TryGetInt64(out long imsVal) && imsVal >= 0)
                imStartTokenId = imsVal;
            if (root.TryGetProperty("imEndTokenId", out var ime) && ime.TryGetInt64(out long imeVal) && imeVal >= 0)
                imEndTokenId = imeVal;

            if (root.TryGetProperty("doubleSep", out var ds) && ds.ValueKind is JsonValueKind.True or JsonValueKind.False)
                doubleSep = ds.GetBoolean();
            if (root.TryGetProperty("activation", out var act) && act.ValueKind == JsonValueKind.String)
                applySigmoid = !string.Equals(act.GetString(), "raw", StringComparison.OrdinalIgnoreCase);

            if (root.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Object)
            {
                if (inputs.TryGetProperty("inputIds", out var ii) && ii.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ii.GetString()))
                    inputIdsName = ii.GetString()!;
                if (inputs.TryGetProperty("attentionMask", out var am) && am.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(am.GetString()))
                    attentionMaskName = am.GetString()!;
                if (inputs.TryGetProperty("positionIds", out var pi) && pi.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pi.GetString()))
                    positionIdsName = pi.GetString()!;
                if (inputs.TryGetProperty("anchorIndices", out var ai) && ai.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ai.GetString()))
                    anchorIndicesName = ai.GetString()!;
            }

            if (root.TryGetProperty("outputName", out var on) && on.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(on.GetString()))
            {
                configuredOutputName = on.GetString()!;
                resolvedOutputName = configuredOutputName;
            }
        }
        catch
        {
            // Keep safe defaults if optional manifest metadata is malformed.
        }
    }

    internal void BeginBackgroundWarmup()
    {
        if (disposed || !IsAvailable || IsLoaded)
            return;
        if (Interlocked.CompareExchange(ref warmupStarted, 1, 0) != 0)
            return;
        Interlocked.Increment(ref telemetryBackgroundWarmups);

        _ = Task.Run(() =>
        {
            try
            {
                lock (gate)
                {
                    if (disposed || !IsAvailable) return;
                    EnsureLoadedLocked();
                    Volatile.Write(ref lastUsedTick, Environment.TickCount64);
                }
            }
            catch
            {
                // Best-effort warmup; next explicit cold-load call can retry or fall back.
            }
            finally
            {
                Volatile.Write(ref warmupStarted, 0);
            }
        });
    }

    internal readonly record struct RerankOutcome(double[]? Scores, string? SkipReason);

    internal double[] Score(string query, IReadOnlyList<string> candidates) =>
        Score(query, candidates, allowColdLoad: true)!;

    internal double[]? Score(string query, IReadOnlyList<string> candidates, bool allowColdLoad) =>
        ScoreWithOutcome(query, candidates, allowColdLoad, allowWarmup: true, deadlineTickMs: null).Scores;

    internal RerankOutcome ScoreWithOutcome(string query, IReadOnlyList<string> candidates, bool allowColdLoad, bool allowWarmup = true, long? deadlineTickMs = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!IsAvailable)
            throw new NotSupportedException("Reranker model is not installed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0 || candidates.Count > MaxCandidatesPerRequest)
            throw new ArgumentOutOfRangeException(nameof(candidates), $"candidates must contain 1..{MaxCandidatesPerRequest} items.");

        if (IsDeadlineNear(deadlineTickMs))
        {
            Interlocked.Increment(ref telemetryDeadlineDrops);
            return new(null, "deadline");
        }

        if (!allowColdLoad && !IsLoaded)
        {
            Interlocked.Increment(ref telemetryColdSkips);
            if (allowWarmup)
                BeginBackgroundWarmup();
            return new(null, "cold");
        }

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsDeadlineNear(deadlineTickMs))
            {
                Interlocked.Increment(ref telemetryDeadlineDrops);
                return new(null, "deadline");
            }
            if (!allowColdLoad && session is null)
            {
                Interlocked.Increment(ref telemetryColdSkips);
                if (allowWarmup)
                    BeginBackgroundWarmup();
                return new(null, "cold");
            }
            EnsureLoadedLocked();
            Volatile.Write(ref lastUsedTick, Environment.TickCount64);

            if (IsDeadlineNear(deadlineTickMs))
            {
                Interlocked.Increment(ref telemetryDeadlineDrops);
                return new(null, "deadline");
            }

            long runStart = System.Diagnostics.Stopwatch.GetTimestamp();
            double[] scores = string.Equals(architecture, "jina_reranker_v3_listwise", StringComparison.OrdinalIgnoreCase) && hasAnchorIndices
                ? ScoreListwiseLocked(query, candidates, deadlineTickMs, out bool droppedInRun)
                : ScoreCrossEncoderLocked(query, candidates, deadlineTickMs, out droppedInRun);

            if (droppedInRun)
            {
                Interlocked.Increment(ref telemetryDeadlineDrops);
                return new(null, "deadline");
            }

            Interlocked.Increment(ref telemetryWarmRuns);
            Interlocked.Add(ref telemetryWarmWallTicks, System.Diagnostics.Stopwatch.GetTimestamp() - runStart);
            Volatile.Write(ref lastUsedTick, Environment.TickCount64);
            return new(scores, null);
        }
    }

    private static bool IsDeadlineNear(long? deadlineTickMs) =>
        deadlineTickMs.HasValue && (deadlineTickMs.Value - Environment.TickCount64) < MinRemainingDeadlineMs;

    private long[][]? cachedPassageHeaderTokens;

    private long[][] GetCachedPassageHeaderTokens(int count)
    {
        if (cachedPassageHeaderTokens is null || cachedPassageHeaderTokens.Length < count)
        {
            int alloc = Math.Max(16, count);
            var headers = new string[alloc];
            for (int i = 0; i < alloc; i++)
                headers[i] = $"passage\n[{i + 1}] ";
            cachedPassageHeaderTokens = tokenizer!.EncodeBatch(headers, addSpecialTokens: false);
        }
        return cachedPassageHeaderTokens;
    }

    private double[] ScoreListwiseLocked(string query, IReadOnlyList<string> candidates, long? deadlineTickMs, out bool droppedDeadline)
    {
        droppedDeadline = false;
        var scores = new double[candidates.Count];
        long[] queryTokens = tokenizer!.Encode(query.Trim(), addSpecialTokens: false);
        const int maxQueryTokens = 64;
        if (queryTokens.Length > maxQueryTokens)
            queryTokens = queryTokens[..maxQueryTokens];

        int promptCap = Math.Min(maxPromptTokens, maxLength);
        int querySegmentLen = 1 + queryPrefixTokens!.Length + queryTokens.Length + 2 + newlineTokens!.Length;
        int fixedOverhead = headerTokens!.Length + querySegmentLen + assistantSuffixTokens!.Length;
        var cachedHeaders = GetCachedPassageHeaderTokens(Math.Min(maxCandidatesPerBatch, candidates.Count));

        for (int offset = 0; offset < candidates.Count; offset += maxCandidatesPerBatch)
        {
            int batchCount = Math.Min(maxCandidatesPerBatch, candidates.Count - offset);
            string[] sanitized = new string[batchCount];
            for (int i = 0; i < batchCount; i++)
            {
                string raw = candidates[offset + i];
                sanitized[i] = string.IsNullOrWhiteSpace(raw) ? " " : raw.Trim();
            }

            long[][] candIdsList = tokenizer.EncodeBatch(sanitized, addSpecialTokens: false);

            int totalWrapperTokens = fixedOverhead;
            for (int i = 0; i < batchCount; i++)
                totalWrapperTokens += 1 + cachedHeaders[i].Length + 2 + newlineTokens.Length; // [im_start] + header + [embed, im_end] + \n

            int effectivePromptCap = Math.Min(promptCap, batchCount <= 6 ? 320 : batchCount <= 8 ? 416 : 512);
            int perDocBudget = Math.Clamp((effectivePromptCap - totalWrapperTokens) / Math.Max(1, batchCount), 14, 96);

            var seq = new List<long>(Math.Min(effectivePromptCap, 1024));
            var anchors = new long[batchCount + 1];

            seq.AddRange(headerTokens);
            for (int i = 0; i < batchCount; i++)
            {
                seq.Add(imStartTokenId);
                seq.AddRange(cachedHeaders[i]);
                long[] docIds = candIdsList[i];
                int take = Math.Min(docIds.Length, perDocBudget);
                for (int t = 0; t < take; t++)
                    seq.Add(docIds[t]);
                anchors[i] = seq.Count;
                seq.Add(embedTokenId);
                seq.Add(imEndTokenId);
                seq.AddRange(newlineTokens);
            }

            seq.Add(imStartTokenId);
            seq.AddRange(queryPrefixTokens);
            seq.AddRange(queryTokens);
            anchors[batchCount] = seq.Count;
            seq.Add(rerankTokenId);
            seq.Add(imEndTokenId);
            seq.AddRange(newlineTokens);
            seq.AddRange(assistantSuffixTokens);

            int realSeqLen = seq.Count;
            int seqLen = BucketListwiseSeqLen(realSeqLen);
            var idsBuf = ArrayPool<long>.Shared.Rent(seqLen);
            var maskBuf = ArrayPool<long>.Shared.Rent(seqLen);
            var posBuf = ArrayPool<long>.Shared.Rent(seqLen);
            try
            {
                seq.CopyTo(idsBuf, 0);
                Array.Fill(maskBuf, 1L, 0, realSeqLen);
                for (int t = 0; t < realSeqLen; t++)
                    posBuf[t] = t;
                if (seqLen > realSeqLen)
                {
                    int padLen = seqLen - realSeqLen;
                    Array.Fill(idsBuf, padTokenId, realSeqLen, padLen);
                    Array.Fill(maskBuf, 0L, realSeqLen, padLen);
                    Array.Fill(posBuf, 0L, realSeqLen, padLen);
                }

                var inputs = new List<NamedOnnxValue>(4)
                {
                    NamedOnnxValue.CreateFromTensor(inputIdsName, new DenseTensor<long>(idsBuf.AsMemory(0, seqLen), new[] { 1, seqLen })),
                    NamedOnnxValue.CreateFromTensor(attentionMaskName, new DenseTensor<long>(maskBuf.AsMemory(0, seqLen), new[] { 1, seqLen })),
                };
                if (hasPositionIds)
                    inputs.Add(NamedOnnxValue.CreateFromTensor(positionIdsName, new DenseTensor<long>(posBuf.AsMemory(0, seqLen), new[] { 1, seqLen })));
                inputs.Add(NamedOnnxValue.CreateFromTensor(anchorIndicesName, new DenseTensor<long>(anchors.AsMemory(), new[] { anchors.Length })));

                if (IsDeadlineNear(deadlineTickMs))
                {
                    droppedDeadline = true;
                    return Array.Empty<double>();
                }

                using var results = session!.Run(inputs, new[] { resolvedOutputName });
                var outTensor = results[0].AsTensor<float>();
                var dims = outTensor.Dimensions;
                ReadOnlySpan<float> flat = outTensor is DenseTensor<float> denseOut
                    ? denseOut.Buffer.Span
                    : outTensor.ToArray();
                int numAnchors = dims.Length >= 2 ? dims[1] : anchors.Length;
                int hiddenDim = dims.Length >= 3 ? dims[2] : flat.Length / Math.Max(1, numAnchors);

                int qRowOffset = batchCount * hiddenDim;
                double qNorm = VectorNorm(flat, qRowOffset, hiddenDim);

                for (int i = 0; i < batchCount; i++)
                {
                    int dRowOffset = i * hiddenDim;
                    double dNorm = VectorNorm(flat, dRowOffset, hiddenDim);
                    if (qNorm <= 1e-12 || dNorm <= 1e-12)
                    {
                        scores[offset + i] = 0.0;
                        continue;
                    }
                    double dot = 0.0;
                    for (int h = 0; h < hiddenDim; h++)
                        dot += (double)flat[dRowOffset + h] * flat[qRowOffset + h];
                    double cos = dot / (dNorm * qNorm);
                    scores[offset + i] = double.IsFinite(cos) ? cos : 0.0;
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(idsBuf);
                ArrayPool<long>.Shared.Return(maskBuf);
                ArrayPool<long>.Shared.Return(posBuf);
            }
        }

        return scores;
    }

    private static int BucketListwiseSeqLen(int realSeqLen)
    {
        for (int i = 0; i < ListwiseSeqLenBuckets.Length; i++)
        {
            if (realSeqLen <= ListwiseSeqLenBuckets[i])
                return ListwiseSeqLenBuckets[i];
        }
        return realSeqLen;
    }

    private static double VectorNorm(ReadOnlySpan<float> buffer, int offset, int length)
    {
        double sum = 0.0;
        for (int i = 0; i < length; i++)
        {
            double v = buffer[offset + i];
            sum += v * v;
        }
        return Math.Sqrt(sum);
    }

    private double[] ScoreCrossEncoderLocked(string query, IReadOnlyList<string> candidates, long? deadlineTickMs, out bool droppedDeadline)
    {
        droppedDeadline = false;
        long[] queryIds = tokenizer!.Encode(query, addSpecialTokens: false);
        int queryLimit = Math.Max(8, maxLength / 3);
        if (queryIds.Length > queryLimit)
            queryIds = queryIds[..queryLimit];

        string[] sanitizedCandidates = new string[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
            sanitizedCandidates[i] = string.IsNullOrWhiteSpace(candidates[i]) ? " " : candidates[i];
        long[][] candIdsList = tokenizer.EncodeBatch(sanitizedCandidates, addSpecialTokens: false);

        int sepOverhead = doubleSep ? 4 : 3;
        int candMax = Math.Max(8, maxLength - queryIds.Length - sepOverhead);

        var pairSeqs = new long[candidates.Count][];
        var pairTypeIds = hasTokenTypeIds ? new long[candidates.Count][] : null;
        for (int i = 0; i < candidates.Count; i++)
        {
            long[] cIds = candIdsList[i];
            int cLen = Math.Min(cIds.Length, candMax);
            int totalLen = sepOverhead + queryIds.Length + cLen;
            var seq = new long[totalLen];
            long[]? types = pairTypeIds is not null ? new long[totalLen] : null;

            int p = 0;
            seq[p++] = clsTokenId;
            Array.Copy(queryIds, 0, seq, p, queryIds.Length);
            p += queryIds.Length;
            seq[p++] = sepTokenId;
            if (doubleSep)
                seq[p++] = sepTokenId;

            int candStart = p;
            Array.Copy(cIds, 0, seq, p, cLen);
            p += cLen;
            seq[p++] = sepTokenId;

            if (types is not null)
            {
                for (int t = candStart; t < p; t++)
                    types[t] = 1;
                pairTypeIds![i] = types;
            }
            pairSeqs[i] = seq;
        }

        var scores = new double[candidates.Count];
        for (int offset = 0; offset < candidates.Count; offset += CrossEncoderBatchSize)
        {
            int batchCount = Math.Min(CrossEncoderBatchSize, candidates.Count - offset);
            int seqLen = 0;
            for (int r = 0; r < batchCount; r++)
            {
                if (pairSeqs[offset + r].Length > seqLen)
                    seqLen = pairSeqs[offset + r].Length;
            }
            seqLen = Math.Clamp(seqLen, 1, maxLength);

            int elemCount = batchCount * seqLen;
            var idsBuf = ArrayPool<long>.Shared.Rent(elemCount);
            var maskBuf = ArrayPool<long>.Shared.Rent(elemCount);
            long[]? typeBuf = hasTokenTypeIds ? ArrayPool<long>.Shared.Rent(elemCount) : null;
            try
            {
                Array.Fill(idsBuf, padTokenId, 0, elemCount);
                Array.Clear(maskBuf, 0, elemCount);
                if (typeBuf is not null)
                    Array.Clear(typeBuf, 0, elemCount);

                for (int r = 0; r < batchCount; r++)
                {
                    var seq = pairSeqs[offset + r];
                    int copyLen = Math.Min(seq.Length, seqLen);
                    Array.Copy(seq, 0, idsBuf, r * seqLen, copyLen);
                    Array.Fill(maskBuf, 1L, r * seqLen, copyLen);
                    if (typeBuf is not null)
                        Array.Copy(pairTypeIds![offset + r], 0, typeBuf, r * seqLen, copyLen);
                }

                var inputs = hasTokenTypeIds
                    ? new[]
                    {
                        NamedOnnxValue.CreateFromTensor(inputIdsName, new DenseTensor<long>(idsBuf.AsMemory(0, elemCount), new[] { batchCount, seqLen })),
                        NamedOnnxValue.CreateFromTensor(attentionMaskName, new DenseTensor<long>(maskBuf.AsMemory(0, elemCount), new[] { batchCount, seqLen })),
                        NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(typeBuf.AsMemory(0, elemCount), new[] { batchCount, seqLen }))
                    }
                    : new[]
                    {
                        NamedOnnxValue.CreateFromTensor(inputIdsName, new DenseTensor<long>(idsBuf.AsMemory(0, elemCount), new[] { batchCount, seqLen })),
                        NamedOnnxValue.CreateFromTensor(attentionMaskName, new DenseTensor<long>(maskBuf.AsMemory(0, elemCount), new[] { batchCount, seqLen }))
                    };

                if (IsDeadlineNear(deadlineTickMs))
                {
                    droppedDeadline = true;
                    return Array.Empty<double>();
                }

                using var results = session!.Run(inputs, new[] { resolvedOutputName });
                var outTensor = results[0].AsTensor<float>();
                var dims = outTensor.Dimensions;
                var flat = outTensor.ToArray();
                int cols = dims.Length >= 2 ? dims[1] : 1;
                for (int r = 0; r < batchCount; r++)
                {
                    double raw = cols >= 2
                        ? flat[r * cols + 1] - flat[r * cols]
                        : flat[r * cols];
                    double score = applySigmoid ? 1.0 / (1.0 + Math.Exp(-Math.Clamp(raw, -40.0, 40.0))) : raw;
                    scores[offset + r] = double.IsFinite(score) ? score : 0.0;
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(idsBuf);
                ArrayPool<long>.Shared.Return(maskBuf);
                if (typeBuf is not null)
                    ArrayPool<long>.Shared.Return(typeBuf);
            }
        }

        return scores;
    }

    internal int TrimIdle(TimeSpan idleThreshold)
    {
        if (disposed || Volatile.Read(ref sessionLoadedFlag) == 0) return 0;
        long last = Volatile.Read(ref lastUsedTick);
        if (last == long.MinValue) return 0;
        if (idleThreshold > TimeSpan.Zero && Environment.TickCount64 - last < (long)idleThreshold.TotalMilliseconds)
            return 0;

        if (!Monitor.TryEnter(gate)) return 0;
        try
        {
            if (disposed || session is null) return 0;
            session.Dispose();
            session = null;
            Volatile.Write(ref sessionLoadedFlag, 0);
            Volatile.Write(ref activeProviderName, null);
            if (OperatingSystem.IsWindows())
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                if (self.WorkingSet64 > 512L * 1024 * 1024)
                    JobObjectInterop.TryTrimWorkingSet();
            }
            return 1;
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeTokenizer LoadTokenizerTransient(string path)
    {
        byte[] tokBytes = File.ReadAllBytes(path);
        return NativeTokenizer.Load(tokBytes);
    }

    private void EnsureLoadedLocked()
    {
        if (tokenizer is null)
        {
            tokenizer = LoadTokenizerTransient(tokenizerPath!);
            if (string.Equals(architecture, "jina_reranker_v3_listwise", StringComparison.OrdinalIgnoreCase))
            {
                var headerList = new List<long>(24) { imStartTokenId };
                headerList.AddRange(tokenizer.Encode(
                    "user\nYou are a search relevance evaluator. Rank the candidate passages by relevance to the query.\n",
                    addSpecialTokens: false));
                headerTokens = headerList.ToArray();
                newlineTokens = tokenizer.Encode("\n", addSpecialTokens: false);
                queryPrefixTokens = tokenizer.Encode("query\n", addSpecialTokens: false);

                var suffixList = new List<long>(12) { imEndTokenId };
                suffixList.AddRange(newlineTokens);
                suffixList.Add(imStartTokenId);
                suffixList.AddRange(tokenizer.Encode("assistant\n<think>\n\n</think>\n\n", addSpecialTokens: false));
                assistantSuffixTokens = suffixList.ToArray();
            }
        }

        if (session is null)
        {
            var backendOverride = Environment.GetEnvironmentVariable("WINSIGHT_RERANKER_BACKEND");
            bool forceCpu = string.Equals(backendOverride, "cpu", StringComparison.OrdinalIgnoreCase);
            bool allowGpu = !forceCpu
                && !string.Equals(requestedDevice, "cpu", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(preferredProvider, "CPU", StringComparison.OrdinalIgnoreCase);

            if (allowGpu)
            {
                try
                {
                    var ort = OrtEnv.Instance();
                    var dmlDevice = ort.GetEpDevices()
                        .FirstOrDefault(d => (d.EpName.Contains("Dml", StringComparison.OrdinalIgnoreCase)
                                           || d.EpName.Contains("DirectML", StringComparison.OrdinalIgnoreCase))
                                          && d.HardwareDevice.VendorId != MicrosoftBasicRenderVendorId);
                    if (dmlDevice is not null)
                    {
                        using var dmlOpts = ModelProbe.AcceleratorOptions();
                        dmlOpts.EnableMemoryPattern = false;
                        dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                        session = new InferenceSession(modelPath!, dmlOpts);
                        Volatile.Write(ref activeProviderName, "DirectML");
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
                {
                    session?.Dispose();
                    session = null;
                }
            }

            if (session is null)
            {
                string effectiveCpuPath = cpuModelPath ?? modelPath!;
                using var cpuOpts = ModelProbe.CpuOptions();
                cpuOpts.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
                cpuOpts.AppendExecutionProvider_CPU(0);
                session = new InferenceSession(effectiveCpuPath, cpuOpts);
                Volatile.Write(ref activeProviderName, cpuModelPath is not null ? "CPU-Q8" : "CPU");
            }

            hasTokenTypeIds = session.InputMetadata.ContainsKey("token_type_ids");
            hasPositionIds = session.InputMetadata.ContainsKey(positionIdsName);
            hasAnchorIndices = session.InputMetadata.ContainsKey(anchorIndicesName);
            resolvedOutputName = session.OutputMetadata.ContainsKey(configuredOutputName)
                ? configuredOutputName
                : session.OutputMetadata.Keys.FirstOrDefault() ?? configuredOutputName;
            Volatile.Write(ref sessionLoadedFlag, 1);

            if (string.Equals(activeProviderName, "DirectML", StringComparison.OrdinalIgnoreCase)
                && string.Equals(architecture, "jina_reranker_v3_listwise", StringComparison.OrdinalIgnoreCase)
                && hasAnchorIndices)
            {
                WarmupListwiseDirectMlLocked();
            }
        }
    }

    private void WarmupListwiseDirectMlLocked()
    {
        if (session is null || !hasAnchorIndices) return;
        const int seqLen = 512;
        const int dummyAnchors = 13; // 12 passages + 1 query anchor
        var idsBuf = ArrayPool<long>.Shared.Rent(seqLen);
        var maskBuf = ArrayPool<long>.Shared.Rent(seqLen);
        var posBuf = ArrayPool<long>.Shared.Rent(seqLen);
        var anchors = new long[dummyAnchors];
        try
        {
            Array.Fill(idsBuf, padTokenId, 0, seqLen);
            Array.Fill(maskBuf, 1L, 0, seqLen);
            for (int t = 0; t < seqLen; t++)
                posBuf[t] = t;
            for (int i = 0; i < dummyAnchors; i++)
                anchors[i] = Math.Min(seqLen - 1, (i + 1) * 32);

            var inputs = new List<NamedOnnxValue>(4)
            {
                NamedOnnxValue.CreateFromTensor(inputIdsName, new DenseTensor<long>(idsBuf.AsMemory(0, seqLen), new[] { 1, seqLen })),
                NamedOnnxValue.CreateFromTensor(attentionMaskName, new DenseTensor<long>(maskBuf.AsMemory(0, seqLen), new[] { 1, seqLen })),
            };
            if (hasPositionIds)
                inputs.Add(NamedOnnxValue.CreateFromTensor(positionIdsName, new DenseTensor<long>(posBuf.AsMemory(0, seqLen), new[] { 1, seqLen })));
            inputs.Add(NamedOnnxValue.CreateFromTensor(anchorIndicesName, new DenseTensor<long>(anchors.AsMemory(), new[] { anchors.Length })));

            using var _ = session.Run(inputs, new[] { resolvedOutputName });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            // Non-fatal pre-warm: first live call can still execute normally.
        }
        finally
        {
            ArrayPool<long>.Shared.Return(idsBuf);
            ArrayPool<long>.Shared.Return(maskBuf);
            ArrayPool<long>.Shared.Return(posBuf);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        idleTimer?.Dispose();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Volatile.Write(ref sessionLoadedFlag, 0);
            Volatile.Write(ref activeProviderName, null);
            try { session?.Dispose(); } catch { }
            session = null;
            try { tokenizer?.Dispose(); } catch { }
            tokenizer = null;
        }
    }
}

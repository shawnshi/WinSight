using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.ML.OnnxRuntime;

namespace WinSight.InferenceHost;

internal static class StdioServer
{
    internal const int MaxTextBatchInputs = 256;
    internal const int MaxMediaBatchInputs = 32;
    private const int MaxLineBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly object EmitLock = new();

    private sealed class ShmRing : IDisposable
    {
        private readonly MemoryMappedFile mmf;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly object writeSync = new();
        private int refCount = 1;
        private bool disposed;

        internal int SlotCount { get; }
        internal int SlotBytes { get; }

        private ShmRing(MemoryMappedFile mmf, MemoryMappedViewAccessor accessor, int slotCount, int slotBytes)
        {
            this.mmf = mmf;
            this.accessor = accessor;
            SlotCount = slotCount;
            SlotBytes = slotBytes;
        }

        internal static ShmRing Open(string name, int slotCount, int slotBytes)
        {
            if (string.IsNullOrWhiteSpace(name)
                || !name.StartsWith("Local\\WinSight_VecShm_", StringComparison.Ordinal)
                || name.Contains("..", StringComparison.Ordinal)
                || name.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Invalid shared memory ring name.");
            }
            if (slotCount is < 1 or > 4) throw new ArgumentException("slots must be in 1..4.");
            if (slotBytes is < 65536 or > 4 * 1024 * 1024) throw new ArgumentException("slot_bytes must be in 64 KiB..4 MiB.");
            long totalBytes = (long)slotCount * slotBytes;
            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? accessor = null;
            try
            {
                mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite, HandleInheritability.None);
                accessor = mmf.CreateViewAccessor(0, totalBytes, MemoryMappedFileAccess.ReadWrite);
                var created = new ShmRing(mmf, accessor, slotCount, slotBytes);
                mmf = null;
                accessor = null;
                return created;
            }
            finally
            {
                accessor?.Dispose();
                mmf?.Dispose();
            }
        }

        internal bool TryAddRef()
        {
            lock (writeSync)
            {
                if (disposed || refCount <= 0) return false;
                refCount++;
                return true;
            }
        }

        internal void Release()
        {
            lock (writeSync)
            {
                if (refCount <= 0 || --refCount > 0) return;
                disposed = true;
                accessor.Dispose();
                mmf.Dispose();
            }
        }

        internal void WriteSlot(int slot, byte[] buffer, int byteCount)
        {
            if (slot < 0 || slot >= SlotCount) throw new ArgumentException($"Invalid shm_slot {slot}.");
            if (byteCount < 0 || byteCount > SlotBytes) throw new ArgumentException($"SHM payload {byteCount} exceeds slot size {SlotBytes}.");
            lock (writeSync)
            {
                if (disposed) throw new ObjectDisposedException(nameof(ShmRing));
                accessor.WriteArray((long)slot * SlotBytes, buffer, 0, byteCount);
            }
        }

        public void Dispose()
        {
            lock (writeSync)
            {
                if (disposed) return;
                disposed = true;
                if (refCount > 0) refCount--;
                if (refCount == 0)
                {
                    accessor.Dispose();
                    mmf.Dispose();
                }
            }
        }
    }

    internal static int Run(string modelRoot, string manifestPath, bool textOnly, string device = "auto")
    {
        ProtocolStdout.Isolate();
        var clock = Stopwatch.StartNew();
        EmbeddingEngine engine;
        RerankerEngine reranker;
        try
        {
            engine = new EmbeddingEngine(modelRoot, MediaPreprocessor.ProfileVersion, manifestPath, device);
            reranker = new RerankerEngine(modelRoot, device);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Host startup failed: {error.GetType().Name}: {error.Message}");
            Emit(new { ready = false, protocol = 1, error = error.Message });
            return 1;
        }
        ShmRing? shm = null;
        var bulkChannel = Channel.CreateBounded<(JsonDocument Doc, object? Id, string Op)>(new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        var interactiveChannel = Channel.CreateUnbounded<(JsonDocument Doc, object? Id, string Op)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var rerankChannel = Channel.CreateUnbounded<(JsonDocument Doc, object? Id, long Seq, long ReceivedTick)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        long latestRerankSeq = 0;

        Task bulkWorker = Task.Run(async () =>
        {
            await foreach (var work in bulkChannel.Reader.ReadAllAsync())
            {
                try
                {
                    var req = work.Doc.RootElement;
                    if (work.Op == "trim")
                    {
                        int rerankerIdleSeconds = 600;
                        if (req.TryGetProperty("reranker_idle_seconds", out var risEl)
                            && risEl.ValueKind == JsonValueKind.Number
                            && risEl.TryGetInt32(out int parsedRis)
                            && parsedRis >= 0)
                        {
                            rerankerIdleSeconds = parsedRis;
                        }
                        int evicted = engine.TrimIdle(TimeSpan.FromSeconds(10), preserveInteractiveText: true);
                        evicted += reranker.TrimIdle(TimeSpan.FromSeconds(rerankerIdleSeconds));
                        Emit(new { id = work.Id, ok = true, evicted, reranker_loaded = reranker.IsLoaded });
                    }
                    else
                    {
                        int bulkCount = req.TryGetProperty("inputs", out var bulkIn) && bulkIn.ValueKind == JsonValueKind.Array
                            ? bulkIn.GetArrayLength()
                            : 1;
                        engine.BeginBulkWork(bulkCount);
                        try
                        {
                            var activeShm = Volatile.Read(ref shm);
                            if (activeShm is not null && !activeShm.TryAddRef()) activeShm = null;
                            try
                            {
                                EmbedBatch(engine, req, work.Id, work.Op, activeShm, fastInteractiveLane: false);
                            }
                            finally
                            {
                                activeShm?.Release();
                            }
                        }
                        finally
                        {
                            engine.EndBulkWork();
                        }
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                {
                    Emit(new { id = work.Id, ok = false, error = error.Message });
                }
                finally
                {
                    work.Doc.Dispose();
                }
            }
        });

        Task interactiveWorker = Task.Run(async () =>
        {
            await foreach (var work in interactiveChannel.Reader.ReadAllAsync())
            {
                try
                {
                    var activeShm = Volatile.Read(ref shm);
                    if (activeShm is not null && !activeShm.TryAddRef()) activeShm = null;
                    try
                    {
                        EmbedBatch(engine, work.Doc.RootElement, work.Id, "text", activeShm, fastInteractiveLane: true);
                    }
                    finally
                    {
                        activeShm?.Release();
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                {
                    Emit(new { id = work.Id, ok = false, error = error.Message });
                }
                finally
                {
                    work.Doc.Dispose();
                }
            }
        });

        Task rerankWorker = Task.Run(async () =>
        {
            await foreach (var work in rerankChannel.Reader.ReadAllAsync())
            {
                try
                {
                    if (work.Seq < Volatile.Read(ref latestRerankSeq))
                    {
                        reranker.RecordSupersededDrop();
                        Emit(new { id = work.Id, ok = true, skipped_superseded = true, scores = Array.Empty<double>() });
                        continue;
                    }
                    RerankBatch(reranker, work.Doc.RootElement, work.Id, work.ReceivedTick);
                }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                {
                    Emit(new { id = work.Id, ok = false, error = error.Message });
                }
                finally
                {
                    work.Doc.Dispose();
                }
            }
        });

        try
        {
            using var input = Console.OpenStandardInput();
            using var lineBuffer = new MemoryStream(4096);
            var readChunk = new byte[65536];
            int chunkPos = 0, chunkAvail = 0;
            var loadSeconds = clock.Elapsed.TotalSeconds;
            var capabilities = Capabilities(engine, reranker, textOnly);
            Emit(new { ready = true, info = Info(engine, reranker, loadSeconds, textOnly), capabilities, protocol = 1, shm_v1 = true, dual_lane_v1 = true });
            while (true)
            {
                var (hasLine, oversized) = ReadLine(input, readChunk, ref chunkPos, ref chunkAvail, lineBuffer);
                if (!hasLine) break;
                object? id = null;
                JsonDocument? document = null;
                var dispatched = false;
                try
                {
                    if (oversized) throw new ArgumentException("JSONL line exceeds 1 MiB");
                    var lineBytes = lineBuffer.GetBuffer();
                    var lineLength = (int)lineBuffer.Length;
                    _ = StrictUtf8.GetCharCount(lineBytes, 0, lineLength);
                    document = JsonDocument.Parse(lineBytes.AsMemory(0, lineLength), new JsonDocumentOptions { MaxDepth = 16 });
                    var request = document.RootElement;
                    if (request.ValueKind != JsonValueKind.Object) throw new ArgumentException("Request must be a JSON object");
                    if (request.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != request.EnumerateObject().Count())
                        throw new ArgumentException("Duplicate request fields");
                    if (request.TryGetProperty("id", out var requestId))
                    {
                        if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
                            throw new ArgumentException("id must be a string, number or null");
                        id = requestId.Clone();
                    }
                    if (!request.TryGetProperty("op", out var operation) || operation.ValueKind != JsonValueKind.String)
                        throw new ArgumentException("Missing string op");
                    var opStr = operation.GetString();
                    switch (opStr)
                    {
                        case "quit":
                            bulkChannel.Writer.TryComplete();
                            interactiveChannel.Writer.TryComplete();
                            rerankChannel.Writer.TryComplete();
                            Task.WhenAll(bulkWorker, interactiveWorker, rerankWorker).GetAwaiter().GetResult();
                            Emit(new { id, ok = true });
                            return 0;
                        case "info":
                            Emit(new { id, ok = true, info = Info(engine, reranker, loadSeconds, textOnly), capabilities = Capabilities(engine, reranker, textOnly), protocol = 1, shm_v1 = true, dual_lane_v1 = true });
                            break;
                        case "shm_attach":
                            if (!request.TryGetProperty("name", out var shmNameEl) || shmNameEl.ValueKind != JsonValueKind.String)
                                throw new ArgumentException("Missing string shm name");
                            if (!request.TryGetProperty("slots", out var slotsEl) || slotsEl.ValueKind != JsonValueKind.Number || !slotsEl.TryGetInt32(out int slotCount))
                                throw new ArgumentException("Missing integer slots");
                            if (!request.TryGetProperty("slot_bytes", out var slotBytesEl) || slotBytesEl.ValueKind != JsonValueKind.Number || !slotBytesEl.TryGetInt32(out int slotBytes))
                                throw new ArgumentException("Missing integer slot_bytes");
                            var nextShm = ShmRing.Open(shmNameEl.GetString()!, slotCount, slotBytes);
                            var prevShm = Interlocked.Exchange(ref shm, nextShm);
                            prevShm?.Release();
                            Emit(new { id, ok = true, shm_v1 = true });
                            break;
                        case "trim":
                            bulkChannel.Writer.TryWrite((document, id, "trim"));
                            dispatched = true;
                            break;
                        case "text":
                            bool isInteractiveFast = request.TryGetProperty("priority", out var priEl)
                                && priEl.ValueKind == JsonValueKind.String
                                && string.Equals(priEl.GetString(), "interactive", StringComparison.Ordinal)
                                && request.TryGetProperty("inputs", out var txtInputs)
                                && txtInputs.ValueKind == JsonValueKind.Array
                                && txtInputs.GetArrayLength() == 1;
                            if (isInteractiveFast)
                                interactiveChannel.Writer.TryWrite((document, id, "text"));
                            else
                                bulkChannel.Writer.TryWrite((document, id, "text"));
                            dispatched = true;
                            break;
                        case "rerank":
                            long rrSeq = Interlocked.Increment(ref latestRerankSeq);
                            long receivedTick = Environment.TickCount64;
                            rerankChannel.Writer.TryWrite((document, id, rrSeq, receivedTick));
                            dispatched = true;
                            break;
                        case "image" or "audio":
                            if (textOnly) throw new ArgumentException("Media operations are disabled in text-only mode");
                            bulkChannel.Writer.TryWrite((document, id, opStr));
                            dispatched = true;
                            break;
                        default:
                            throw new ArgumentException("Unknown operation");
                    }
                }
                catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
                {
                    Emit(new { id, ok = false, error = error.Message });
                }
                finally
                {
                    if (!dispatched) document?.Dispose();
                }
            }
            return 0;
        }
        finally
        {
            bulkChannel.Writer.TryComplete();
            interactiveChannel.Writer.TryComplete();
            rerankChannel.Writer.TryComplete();
            try { Task.WhenAll(bulkWorker, interactiveWorker, rerankWorker).GetAwaiter().GetResult(); } catch { }
            shm?.Dispose();
            reranker.Dispose();
            engine.Dispose();
        }
    }

    internal static int Run(string modelRoot, string manifestPath, bool textOnly, bool automaticProviders) =>
        Run(modelRoot, manifestPath, textOnly, automaticProviders ? "auto" : "cpu");

    private static object Capabilities(EmbeddingEngine engine, RerankerEngine reranker, bool textOnly) => new
    {
        text = true,
        image = !textOnly,
        audio = !textOnly,
        npu_quiet = engine.SupportsNpuQuietBackfill,
        rerank = reranker.IsAvailable
    };

    private static void RerankBatch(RerankerEngine reranker, JsonElement request, object? id, long receivedTick)
    {
        if (!reranker.IsAvailable)
            throw new NotSupportedException("Cross-encoder reranker model is not installed.");
        if (!request.TryGetProperty("query", out var qEl) || qEl.ValueKind != JsonValueKind.String)
            throw new ArgumentException("Missing string query.");
        var query = qEl.GetString()!;
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query must not be empty.");
        if (!request.TryGetProperty("candidates", out var cEl) || cEl.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Missing candidates array.");
        int count = cEl.GetArrayLength();
        if (count is < 1 or > RerankerEngine.MaxCandidatesPerRequest)
            throw new ArgumentException($"candidates must contain 1..{RerankerEngine.MaxCandidatesPerRequest} items.");
        var candidates = new string[count];
        int i = 0;
        foreach (var item in cEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new ArgumentException("Each candidate must be a string.");
            candidates[i++] = item.GetString()!;
        }
        bool allowColdLoad = !request.TryGetProperty("allow_cold_load", out var aclEl) || aclEl.ValueKind != JsonValueKind.False;
        bool allowWarmup = !request.TryGetProperty("allow_warmup", out var awEl) || awEl.ValueKind != JsonValueKind.False;
        long? deadlineTickMs = null;
        if (request.TryGetProperty("timeout_ms", out var tmEl)
            && tmEl.ValueKind == JsonValueKind.Number
            && tmEl.TryGetInt32(out int timeoutMs)
            && timeoutMs > 0)
        {
            deadlineTickMs = receivedTick + timeoutMs;
        }
        var outcome = reranker.ScoreWithOutcome(query, candidates, allowColdLoad, allowWarmup, deadlineTickMs);
        if (outcome.SkipReason == "deadline")
        {
            Emit(new { id, ok = true, skipped_deadline = true, scores = Array.Empty<double>() });
            return;
        }
        if (outcome.SkipReason is not null || outcome.Scores is null)
        {
            Emit(new { id, ok = true, skipped_cold = true, scores = Array.Empty<double>() });
            return;
        }
        Emit(new { id, ok = true, scores = outcome.Scores });
    }

    private static object Info(EmbeddingEngine engine, RerankerEngine reranker, double loadSeconds, bool textOnly)
    {
        using var proc = Process.GetCurrentProcess();
        var embedTel = engine.GetTelemetrySnapshot();
        var rerankTel = reranker.GetTelemetrySnapshot();
        return new
        {
            model = ModelManifest.Repository, revision = ModelManifest.Revision,
            runtime = "windows-ml-ort-" + OrtEnv.Instance().GetVersionString(), dtype = "q4", quantization_profile = engine.QuantizationProfile, dim = EmbeddingEngine.Dimension,
            text_only = textOnly,
            graph_capabilities = new[] { "text", "vision_features", "audio_features" },
            media_preprocessor = MediaPreprocessor.ProfileVersion, validation = "unverified-source-integration", profile_id = engine.Profile,
            input_contract = "raw-text-v1: callers supply query/document task prompts; no implicit truncation",
            requested_provider = engine.RequestedProvider,
            provider_downloads_allowed = engine.ProviderDownloadsAllowed,
            backend_status = engine.ProviderStatus,
            performance_profile_id = engine.PerformanceProfile,
            // Sessions are lazy: startup time is not a measured model-load time.
            load_seconds = (double?)null, startup_seconds = loadSeconds,
            sessions_loaded = new { text = engine.TextLoaded, vision = engine.VisionLoaded, audio = engine.AudioLoaded },
            process_working_set_bytes = proc.WorkingSet64,
            process_private_bytes = proc.PrivateMemorySize64,
            telemetry = new
            {
                text_batches = embedTel.TextBatches,
                text_items = embedTel.TextItems,
                text_windows = embedTel.TextWindows,
                real_tokens = embedTel.RealTokens,
                padded_tokens = embedTel.PaddedTokens,
                text_wall_ms = embedTel.TextWallMs,
                dml_windows = embedTel.DmlWindows,
                npu_s256_windows = embedTel.NpuS256Windows,
                npu_b4_windows = embedTel.NpuB4Windows,
                cpu_windows = embedTel.CpuWindows
            },
            reranker = new
            {
                available = reranker.IsAvailable,
                loaded = reranker.IsLoaded,
                provider = reranker.ActiveProviderName,
                architecture = reranker.Architecture,
                cold_skips = rerankTel.ColdSkips,
                background_warmups = rerankTel.BackgroundWarmups,
                warm_runs = rerankTel.WarmRuns,
                warm_wall_ms = rerankTel.WarmWallMs,
                deadline_drops = rerankTel.DeadlineDrops,
                superseded_drops = rerankTel.SupersededDrops
            }
        };
    }

    private static void EmbedBatch(EmbeddingEngine engine, JsonElement request, object? id, string operation, ShmRing? shm, bool fastInteractiveLane)
    {
        var budget = 280;
        if (request.TryGetProperty("budget", out var requestedBudget)
            && (requestedBudget.ValueKind != JsonValueKind.Number || !requestedBudget.TryGetInt32(out budget) || budget is < 1 or > 1120))
            throw new ArgumentException("budget must be an integer in 1..1120");
        int maxInputs = operation == "text" ? MaxTextBatchInputs : MaxMediaBatchInputs;
        if (!request.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Array || inputs.GetArrayLength() < 1 || inputs.GetArrayLength() > maxInputs)
            throw new ArgumentException($"inputs must be an array with 1..{maxInputs} items");
        var count = inputs.GetArrayLength();
        int? requestedShmSlot = null;
        if (request.TryGetProperty("shm_slot", out var shmSlotEl))
        {
            if (shmSlotEl.ValueKind != JsonValueKind.Number || !shmSlotEl.TryGetInt32(out int slotIdx))
                throw new ArgumentException("shm_slot must be an integer");
            if (shm is null || slotIdx < 0 || slotIdx >= shm.SlotCount)
                throw new ArgumentException("shm_slot requested before shm_attach or out of range");
            requestedShmSlot = slotIdx;
        }
        var epoch = engine.ProviderEpoch;
        var errors = new string?[count];
        var byteCount = count * EmbeddingEngine.Dimension * sizeof(float);
        bool useShm = requestedShmSlot.HasValue && shm is not null && byteCount <= shm.SlotBytes;
        var bytes = useShm ? ArrayPool<byte>.Shared.Rent(byteCount) : new byte[byteCount];
        try
        {
            if (useShm) bytes.AsSpan(0, byteCount).Clear();
            bool preferNpuQuiet = operation == "text"
                && !fastInteractiveLane
                && request.TryGetProperty("npu_quiet", out var nqEl)
                && nqEl.ValueKind == JsonValueKind.True;
            if (operation == "image" && count > 1 && engine.IsModernPlatform)
            {
                EmbedImageBatchPipelined(engine, inputs, budget, errors, bytes);
            }
            else if (operation == "audio" && count > 1 && engine.IsModernPlatform)
            {
                EmbedAudioBatchPipelined(engine, inputs, errors, bytes);
            }
            else if (operation == "text" && ((count > 1 && engine.SupportsBatchedText) || (preferNpuQuiet && engine.SupportsNpuQuietBackfill)))
            {
                var rawInputs = new string?[count];
                int idx = 0;
                foreach (var item in inputs.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        rawInputs[idx] = item.GetString()!;
                    else
                        errors[idx] = "ArgumentException: Input must be a string";
                    idx++;
                }
                try
                {
                    engine.EmbedTextBatch(rawInputs, errors, bytes.AsSpan(0, byteCount), preferNpuQuiet);
                }
                catch (Exception error) when (IsItemEmbeddingException(error))
                {
                    Console.Error.WriteLine($"Batched text embedding failed: {error.GetType().Name}: {error.Message}");
                    for (int i = 0; i < count; i++)
                    {
                        if (errors[i] is null)
                            errors[i] = $"{error.GetType().Name}: {error.Message}";
                    }
                }
            }
            else
            {
                var index = 0;
                foreach (var item in inputs.EnumerateArray())
                {
                    try
                    {
                        if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("Input must be a string");
                        var vector = fastInteractiveLane && operation == "text"
                            ? engine.EmbedTextInteractiveFastLane(item.GetString()!)
                            : EmbedItem(engine, operation, item.GetString()!, budget);
                        WriteVectorLittleEndian(bytes.AsSpan(index * EmbeddingEngine.Dimension * sizeof(float), EmbeddingEngine.Dimension * sizeof(float)), vector);
                    }
                    // WINML-STATIC-001: unsupported media formats are item errors, not host-fatal failures.
                    catch (Exception error) when (IsItemEmbeddingException(error))
                    {
                        errors[index] = $"{error.GetType().Name}: {error.Message}";
                        Console.Error.WriteLine($"Item {index} failed: {error.GetType().Name}");
                    }
                    index++;
                }
            }
            // Failed or partial batches are never calibration evidence, even if their route stayed unchanged.
            var succeeded = errors.All(error => error is null);
            var performanceProfile = succeeded ? engine.PerformanceForBatch(epoch) : null;
            if (useShm)
            {
                shm!.WriteSlot(requestedShmSlot!.Value, bytes, byteCount);
                Emit(new
                {
                    id,
                    ok = succeeded,
                    dim = EmbeddingEngine.Dimension,
                    count,
                    shm_slot = requestedShmSlot.Value,
                    shm_bytes = byteCount,
                    errors,
                    performance_profile_id = performanceProfile
                });
            }
            else
            {
                Emit(new
                {
                    id,
                    ok = succeeded,
                    dim = EmbeddingEngine.Dimension,
                    count,
                    vectors = Convert.ToBase64String(bytes, 0, byteCount),
                    errors,
                    performance_profile_id = performanceProfile
                });
            }
        }
        finally
        {
            if (useShm) ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static void WriteVectorLittleEndian(Span<byte> dest, float[] vector)
    {
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(vector.AsSpan()).CopyTo(dest);
            return;
        }
        for (var column = 0; column < vector.Length; column++)
            BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(column * sizeof(float), sizeof(float)), vector[column]);
    }

    private static bool IsItemEmbeddingException(Exception error) =>
        error is ArgumentException or IOException or InvalidDataException
            or NotSupportedException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OnnxRuntimeException;

    private static void EmbedImageBatchPipelined(EmbeddingEngine engine, JsonElement inputs, int budget, string?[] errors, byte[] bytes)
    {
        int count = errors.Length;
        var rawInputs = new string?[count];
        int rawIdx = 0;
        foreach (var item in inputs.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                rawInputs[rawIdx] = item.GetString()!;
            else
                errors[rawIdx] = "ArgumentException: Input must be a string";
            rawIdx++;
        }

        int effectiveBudget = Math.Min(budget, 140);
        var decodedChannel = Channel.CreateBounded<(int Index, VisionInputs? Image, string? Error)>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = true
        });
        var featuresChannel = Channel.CreateBounded<(int Index, float[]? Features, string? Error)>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = true
        });
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;

        // Stage 1 (CPU): WIC decode + separable SIMD bicubic resize + patch packing
        var decodeTask = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    var path = rawInputs[i];
                    if (path is null) continue;
                    try
                    {
                        var image = MediaPreprocessor.LoadImage(path, effectiveBudget);
                        decodedChannel.Writer.WriteAsync((i, image, null), ct).AsTask().GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception error) when (IsItemEmbeddingException(error))
                    {
                        Console.Error.WriteLine($"Item {i} failed: {error.GetType().Name}");
                        try { decodedChannel.Writer.WriteAsync((i, null, $"{error.GetType().Name}: {error.Message}"), ct).AsTask().GetAwaiter().GetResult(); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    }
                }
            }
            finally
            {
                decodedChannel.Writer.TryComplete();
            }
        });

        // Stage 2 (XDNA 2 NPU / ViT): encodes packed patches to [valid/9, 512] vision features concurrently with Stage 1 & Stage 3
        var visionTask = Task.Run(() =>
        {
            try
            {
                while (decodedChannel.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
                {
                    while (decodedChannel.Reader.TryRead(out var entry))
                    {
                        if (entry.Error is not null)
                        {
                            featuresChannel.Writer.WriteAsync((entry.Index, null, entry.Error), ct).AsTask().GetAwaiter().GetResult();
                            continue;
                        }
                        try
                        {
                            var image = entry.Image!;
                            var validPatches = EmbeddingEngine.CountValidPatches(image.Positions);
                            var features = engine.EncodeVision(image.Pixels, image.Positions, image.PatchCount);
                            if (validPatches <= 0 || validPatches % 9 != 0 || features.Length != validPatches / 9 * 512)
                                throw new InvalidDataException("Vision feature count differs from valid, unpadded patch count");
                            featuresChannel.Writer.WriteAsync((entry.Index, features, null), ct).AsTask().GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception error) when (IsItemEmbeddingException(error))
                        {
                            Console.Error.WriteLine($"Item {entry.Index} failed: {error.GetType().Name}");
                            try { featuresChannel.Writer.WriteAsync((entry.Index, null, $"{error.GetType().Name}: {error.Message}"), ct).AsTask().GetAwaiter().GetResult(); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                featuresChannel.Writer.TryComplete();
            }
        });

        // Stage 3 (Caller / DirectML GPU): multimodal fusion over featuresChannel
        try
        {
            while (featuresChannel.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (featuresChannel.Reader.TryRead(out var entry))
                {
                    if (entry.Error is not null)
                    {
                        errors[entry.Index] = entry.Error;
                        continue;
                    }
                    try
                    {
                        var vector = engine.EmbedFeatures(entry.Features!, "image");
                        WriteVectorLittleEndian(bytes.AsSpan(entry.Index * EmbeddingEngine.Dimension * sizeof(float), EmbeddingEngine.Dimension * sizeof(float)), vector);
                    }
                    catch (Exception error) when (IsItemEmbeddingException(error))
                    {
                        errors[entry.Index] = $"{error.GetType().Name}: {error.Message}";
                        Console.Error.WriteLine($"Item {entry.Index} failed: {error.GetType().Name}");
                    }
                }
            }

            decodeTask.GetAwaiter().GetResult();
            visionTask.GetAwaiter().GetResult();
        }
        finally
        {
            cts.Cancel();
            decodedChannel.Writer.TryComplete();
            featuresChannel.Writer.TryComplete();
            try { decodeTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            try { visionTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private static void EmbedAudioBatchPipelined(EmbeddingEngine engine, JsonElement inputs, string?[] errors, byte[] bytes)
    {
        int count = errors.Length;
        var rawInputs = new string?[count];
        int rawIdx = 0;
        foreach (var item in inputs.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                rawInputs[rawIdx] = item.GetString()!;
            else
                errors[rawIdx] = "ArgumentException: Input must be a string";
            rawIdx++;
        }

        var decodedChannel = Channel.CreateBounded<(int Index, AudioInputs? Audio, string? Error)>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = true
        });
        var featuresChannel = Channel.CreateBounded<(int Index, List<(float[] Rows, int Weight)>? Slices, string? Error)>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = true
        });
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;

        // Stage 1 (CPU): decode audio & compute log-Mel features
        var decodeTask = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < count; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    var path = rawInputs[i];
                    if (path is null) continue;
                    try
                    {
                        var audio = MediaPreprocessor.LoadAudio(path);
                        decodedChannel.Writer.WriteAsync((i, audio, null), ct).AsTask().GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception error) when (IsItemEmbeddingException(error))
                    {
                        Console.Error.WriteLine($"Item {i} failed: {error.GetType().Name}");
                        try { decodedChannel.Writer.WriteAsync((i, null, $"{error.GetType().Name}: {error.Message}"), ct).AsTask().GetAwaiter().GetResult(); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    }
                }
            }
            finally
            {
                decodedChannel.Writer.TryComplete();
            }
        });

        // Stage 2 (XDNA 2 NPU / Conformer): encode <=999-frame slices concurrently with Stage 1 & Stage 3
        var audioEncodeTask = Task.Run(() =>
        {
            try
            {
                while (decodedChannel.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
                {
                    while (decodedChannel.Reader.TryRead(out var entry))
                    {
                        if (entry.Error is not null)
                        {
                            featuresChannel.Writer.WriteAsync((entry.Index, null, entry.Error), ct).AsTask().GetAwaiter().GetResult();
                            continue;
                        }
                        try
                        {
                            var audio = entry.Audio!;
                            if (audio.FrameCount is <= 0 or > 3000
                                || audio.Features.Length != audio.FrameCount * 128
                                || audio.Mask.Length != audio.FrameCount)
                            {
                                throw new ArgumentException("Audio requires 1..3000 frames with 128 features and one mask per frame");
                            }

                            var slices = new List<(float[] Rows, int Weight)>();
                            if (audio.FrameCount <= 999)
                            {
                                var rows = engine.EncodeAudio(audio.Features, audio.Mask, audio.FrameCount);
                                int validFrames = 0;
                                for (int f = 0; f < audio.Mask.Length; f++)
                                    if (audio.Mask[f]) validFrames++;
                                slices.Add((rows, Math.Max(1, validFrames)));
                            }
                            else
                            {
                                for (int offset = 0; offset < audio.FrameCount; offset += 999)
                                {
                                    int take = Math.Min(999, audio.FrameCount - offset);
                                    if (offset > 0 && take <= 32 && slices.Count > 0) break;
                                    int validSliceFrames = 0;
                                    for (int f = 0; f < take; f++)
                                        if (audio.Mask[offset + f]) validSliceFrames++;
                                    if (validSliceFrames == 0) continue;
                                    var sliceFeats = new float[take * 128];
                                    Array.Copy(audio.Features, offset * 128, sliceFeats, 0, take * 128);
                                    var sliceMask = new bool[take];
                                    Array.Copy(audio.Mask, offset, sliceMask, 0, take);
                                    var rows = engine.EncodeAudio(sliceFeats, sliceMask, take);
                                    slices.Add((rows, validSliceFrames));
                                }
                                if (slices.Count == 0)
                                    throw new ArgumentException("Audio mask is empty");
                            }
                            featuresChannel.Writer.WriteAsync((entry.Index, slices, null), ct).AsTask().GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception error) when (IsItemEmbeddingException(error))
                        {
                            Console.Error.WriteLine($"Item {entry.Index} failed: {error.GetType().Name}");
                            try { featuresChannel.Writer.WriteAsync((entry.Index, null, $"{error.GetType().Name}: {error.Message}"), ct).AsTask().GetAwaiter().GetResult(); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                featuresChannel.Writer.TryComplete();
            }
        });

        // Stage 3 (Caller / DirectML GPU FP16): multimodal fusion & slice aggregation
        try
        {
            while (featuresChannel.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (featuresChannel.Reader.TryRead(out var entry))
                {
                    if (entry.Error is not null)
                    {
                        errors[entry.Index] = entry.Error;
                        continue;
                    }
                    try
                    {
                        var slices = entry.Slices!;
                        float[] vector;
                        if (slices.Count == 1)
                        {
                            vector = engine.EmbedFeatures(slices[0].Rows, "audio");
                        }
                        else
                        {
                            var accum = new float[EmbeddingEngine.Dimension];
                            foreach (var (rows, weight) in slices)
                            {
                                var sliceVec = engine.EmbedFeatures(rows, "audio");
                                for (int d = 0; d < EmbeddingEngine.Dimension; d++)
                                    accum[d] += sliceVec[d] * weight;
                            }
                            vector = TextWindowing.NormalizeInPlace(accum);
                        }
                        WriteVectorLittleEndian(bytes.AsSpan(entry.Index * EmbeddingEngine.Dimension * sizeof(float), EmbeddingEngine.Dimension * sizeof(float)), vector);
                    }
                    catch (Exception error) when (IsItemEmbeddingException(error))
                    {
                        errors[entry.Index] = $"{error.GetType().Name}: {error.Message}";
                        Console.Error.WriteLine($"Item {entry.Index} failed: {error.GetType().Name}");
                    }
                }
            }

            decodeTask.GetAwaiter().GetResult();
            audioEncodeTask.GetAwaiter().GetResult();
        }
        finally
        {
            cts.Cancel();
            decodedChannel.Writer.TryComplete();
            featuresChannel.Writer.TryComplete();
            try { decodeTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            try { audioEncodeTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private static float[] EmbedItem(EmbeddingEngine engine, string operation, string input, int budget)
    {
        if (operation == "text") return engine.EmbedText(input);
        if (operation == "image")
        {
            int effectiveBudget = engine.IsModernPlatform ? Math.Min(budget, 140) : budget;
            var image = MediaPreprocessor.LoadImage(input, effectiveBudget);
            var validPatches = EmbeddingEngine.CountValidPatches(image.Positions);
            var features = engine.EncodeVision(image.Pixels, image.Positions, image.PatchCount);
            if (validPatches <= 0 || validPatches % 9 != 0 || features.Length != validPatches / 9 * 512)
                throw new InvalidDataException("Vision feature count differs from valid, unpadded patch count");
            return engine.EmbedFeatures(features, "image");
        }
        var audio = MediaPreprocessor.LoadAudio(input);
        return engine.EmbedAudio(audio.Features, audio.Mask, audio.FrameCount);
    }

    private static (bool HasLine, bool Oversized) ReadLine(Stream input, byte[] chunk, ref int pos, ref int avail, MemoryStream buffer)
    {
        buffer.SetLength(0);
        if (buffer.Capacity > 65536) buffer.Capacity = 4096;
        var oversized = false;
        while (true)
        {
            if (pos == avail)
            {
                avail = input.Read(chunk, 0, chunk.Length);
                pos = 0;
                if (avail == 0)
                {
                    return (buffer.Length > 0 || oversized, oversized);
                }
            }
            var span = chunk.AsSpan(pos, avail - pos);
            int nl = span.IndexOf((byte)10);
            int copyCount = nl >= 0 ? nl : span.Length;
            if (!oversized && copyCount > 0)
            {
                if (buffer.Length + copyCount <= MaxLineBytes)
                {
                    buffer.Write(chunk, pos, copyCount);
                }
                else
                {
                    oversized = true;
                }
            }
            if (nl >= 0)
            {
                pos += nl + 1;
                return (true, oversized);
            }
            pos = avail;
        }
    }

    private static void Emit(object value)
    {
        var line = JsonSerializer.Serialize(value);
        lock (EmitLock)
        {
            ProtocolStdout.WriteLine(line);
        }
    }
}

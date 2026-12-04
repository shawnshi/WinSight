using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.ML.OnnxRuntime;

namespace WinSight.InferenceHost;

internal static class StdioServer
{
    private const int MaxLineBytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static int Run(string modelRoot, string manifestPath, bool textOnly, string device = "auto")
    {
        var clock = Stopwatch.StartNew();
        EmbeddingEngine engine;
        try { engine = new EmbeddingEngine(modelRoot, MediaPreprocessor.ProfileVersion, manifestPath, device); }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Host startup failed: {error.GetType().Name}: {error.Message}");
            Emit(new { ready = false, protocol = 1, error = error.Message });
            return 1;
        }
        using (engine)
        using (var input = Console.OpenStandardInput())
        using (var lineBuffer = new MemoryStream(4096))
        {
            var readChunk = new byte[65536];
            int chunkPos = 0, chunkAvail = 0;
            var loadSeconds = clock.Elapsed.TotalSeconds;
            var capabilities = new { text = true, image = !textOnly, audio = !textOnly };
            Emit(new { ready = true, info = Info(engine, loadSeconds, textOnly), capabilities, protocol = 1 });
            while (true)
            {
                var (hasLine, oversized) = ReadLine(input, readChunk, ref chunkPos, ref chunkAvail, lineBuffer);
                if (!hasLine) return 0;
                object? id = null;
                try
                {
                    if (oversized) throw new ArgumentException("JSONL line exceeds 1 MiB");
                    var lineBytes = lineBuffer.GetBuffer();
                    var lineLength = (int)lineBuffer.Length;
                    _ = StrictUtf8.GetCharCount(lineBytes, 0, lineLength);
                    using var document = JsonDocument.Parse(lineBytes.AsMemory(0, lineLength), new JsonDocumentOptions { MaxDepth = 16 });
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
                    switch (operation.GetString())
                    {
                        case "quit": Emit(new { id, ok = true }); return 0;
                        case "info": Emit(new { id, ok = true, info = Info(engine, loadSeconds, textOnly), capabilities, protocol = 1 }); break;
                        case "trim":
                            int evicted = engine.TrimIdle(TimeSpan.FromSeconds(10));
                            Emit(new { id, ok = true, evicted });
                            break;
                        case "text": EmbedBatch(engine, request, id, "text"); break;
                        case "image" or "audio":
                            if (textOnly) throw new ArgumentException("Media operations are disabled in text-only mode");
                            EmbedBatch(engine, request, id, operation.GetString()!);
                            break;
                        default: throw new ArgumentException("Unknown operation");
                    }
                }
                catch (Exception error) when (error is JsonException or ArgumentException)
                {
                    Emit(new { id, ok = false, error = error.Message });
                }
            }
        }
    }

    internal static int Run(string modelRoot, string manifestPath, bool textOnly, bool automaticProviders) =>
        Run(modelRoot, manifestPath, textOnly, automaticProviders ? "auto" : "cpu");

    private static object Info(EmbeddingEngine engine, double loadSeconds, bool textOnly) => new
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
        sessions_loaded = new { text = engine.TextLoaded, vision = engine.VisionLoaded, audio = engine.AudioLoaded }
    };

    private static void EmbedBatch(EmbeddingEngine engine, JsonElement request, object? id, string operation)
    {
        var budget = 280;
        if (request.TryGetProperty("budget", out var requestedBudget)
            && (requestedBudget.ValueKind != JsonValueKind.Number || !requestedBudget.TryGetInt32(out budget) || budget is < 1 or > 1120))
            throw new ArgumentException("budget must be an integer in 1..1120");
        int maxInputs = operation == "text" ? 192 : 32;
        if (!request.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Array || inputs.GetArrayLength() < 1 || inputs.GetArrayLength() > maxInputs)
            throw new ArgumentException($"inputs must be an array with 1..{maxInputs} items");
        var count = inputs.GetArrayLength();
        var epoch = engine.ProviderEpoch;
        var errors = new string?[count];
        var bytes = new byte[count * EmbeddingEngine.Dimension * sizeof(float)];
        if (operation == "image" && count > 1 && engine.IsModernPlatform)
        {
            EmbedImageBatchPipelined(engine, inputs, budget, errors, bytes);
        }
        else if (operation == "text" && count > 1 && engine.SupportsBatchedText)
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
                engine.EmbedTextBatch(rawInputs, errors, bytes);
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
                    var vector = EmbedItem(engine, operation, item.GetString()!, budget);
                    for (var column = 0; column < vector.Length; column++)
                        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan((index * EmbeddingEngine.Dimension + column) * sizeof(float), sizeof(float)), vector[column]);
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
        Emit(new { id, ok = succeeded, dim = EmbeddingEngine.Dimension, count,
            vectors = Convert.ToBase64String(bytes), errors, performance_profile_id = performanceProfile });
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
                        for (var column = 0; column < vector.Length; column++)
                            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan((entry.Index * EmbeddingEngine.Dimension + column) * sizeof(float), sizeof(float)), vector[column]);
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
        var rows = engine.EncodeAudio(audio.Features, audio.Mask, audio.FrameCount);
        // Encoder rows are not sentence vectors; every modality passes through the shared text graph.
        return engine.EmbedFeatures(rows, "audio");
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
        Console.WriteLine(JsonSerializer.Serialize(value));
        Console.Out.Flush();
    }
}

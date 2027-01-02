using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Win32.SafeHandles;
using RapidOcrNet;
using SkiaSharp;

namespace WinSight.OcrHost;

internal static class Program
{
    private const int StdioMaxRequestBytes = 16 * 1024;

    public static int Main(string[] args)
    {
        string phase = "request";
        try
        {
            if (args is ["--ocr-stdio"])
            {
                IsolateProtocolStdout();
                return RunStdioServer(ref phase, threadOverride: null);
            }
            if (args is ["--ocr-stdio", "--threads", var threadArg] && int.TryParse(threadArg, out int cliThreads) && cliThreads > 0)
            {
                IsolateProtocolStdout();
                return RunStdioServer(ref phase, threadOverride: cliThreads);
            }

            if (args.Length != 2 || args[0] != "inspect-ocr")
                throw new InvalidDataException("Expected inspect-ocr ABSOLUTE_REQUEST_JSON or --ocr-stdio.");

            IsolateProtocolStdout();

            using var bitmap = DecodeRequestAndBitmap(args[1], ref phase);
            phase = "models";
            using var models = PinnedModels.Open();
            phase = "engine";
            int detThreads = Math.Clamp(ResolveOcrThreadCount(models.CpuThreads), 1, 4);
            int recParallel = ResolveRecParallelism(null);
            using var detOptions = CreateStageSessionOptions(detThreads);
            using var clsOptions = CreateStageSessionOptions(1);
            using var recOptions = CreateStageSessionOptions(1);
            using var engine = new RapidOcr();
            engine.InitModels(models.ModelSet, detOptions, clsOptions, recOptions);
            byte[] output = DetectAndSerialize(bitmap, engine, models.Profile, recParallel: recParallel);
            var stdout = IsolateProtocolStdout();
            stdout.Write(output);
            stdout.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            // Process boundary: never turn input/dependency errors into successful blank OCR.
            Console.Error.WriteLine($"ocr-{phase}-error:{ex.GetType().Name}");
            return 1;
        }
    }

    internal static int ResolveOcrThreadCount(int manifestCpuThreads, string? envOverride = null)
    {
        var envValue = envOverride ?? Environment.GetEnvironmentVariable("WINSIGHT_OCR_THREADS");
        if (int.TryParse(envValue, out int parsed) && parsed > 0)
            return Math.Clamp(parsed, 1, Math.Min(8, Math.Max(1, Environment.ProcessorCount)));

        // Pin small PP-OCRv6 CNNs to P-core count (capped at 4) unless manifest/env narrows it further.
        int fallback = manifestCpuThreads > 0 ? manifestCpuThreads : 4;
        return Math.Clamp(fallback, 1, Math.Min(4, Math.Max(1, Environment.ProcessorCount)));
    }

    private static int ResolveMaxSideLen()
    {
        var envValue = Environment.GetEnvironmentVariable("WINSIGHT_OCR_MAX_SIDE");
        if (int.TryParse(envValue, out int parsed) && parsed > 0)
            return Math.Clamp(parsed, 736, 2600);
        return 1600;
    }

    private static int stdoutIsolated;
    private static Stream? isolatedStdoutStream;

    private static Stream IsolateProtocolStdout()
    {
        if (isolatedStdoutStream is not null) return isolatedStdoutStream;
        if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref stdoutIsolated, 1) == 0)
        {
            try
            {
                nint origOut = GetStdHandle(-11);
                nint origErr = GetStdHandle(-12);
                if (origOut != IntPtr.Zero && origOut != new nint(-1))
                {
                    nint proc = GetCurrentProcess();
                    if (DuplicateHandle(proc, origOut, proc, out nint dupOut, 0, false, 0x00000002)
                        && dupOut != IntPtr.Zero && dupOut != new nint(-1))
                    {
                        var handle = new SafeFileHandle(dupOut, ownsHandle: true);
                        isolatedStdoutStream = new FileStream(handle, FileAccess.Write, 4096, isAsync: false);
                        if (origErr != IntPtr.Zero && origErr != new nint(-1))
                            SetStdHandle(-11, origErr);
                        try
                        {
                            int dupCheck = _dup(1);
                            if (dupCheck >= 0) { _close(dupCheck); _dup2(2, 1); }
                        }
                        catch { }
                        try { Console.SetOut(Console.Error); } catch { }
                        return isolatedStdoutStream;
                    }
                }
            }
            catch { }
        }
        isolatedStdoutStream = Console.OpenStandardOutput();
        return isolatedStdoutStream;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetStdHandle(int nStdHandle, nint hHandle);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DuplicateHandle(nint hSourceProcessHandle, nint hSourceHandle, nint hTargetProcessHandle, out nint lpTargetHandle, uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint dwOptions);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int _dup(int fd);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int _dup2(int fd1, int fd2);
    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int _close(int fd);

    private static int ResolveRecParallelism(int? workerOverride, int detThreads = 4)
    {
        var envValue = Environment.GetEnvironmentVariable("WINSIGHT_OCR_REC_PAR");
        if (int.TryParse(envValue, out int parsed) && parsed > 0)
            return Math.Clamp(parsed, 1, 8);
        int cpuBudget = Math.Max(1, Environment.ProcessorCount - Math.Max(1, detThreads));
        if (workerOverride.HasValue)
            return Math.Clamp(workerOverride.Value, 1, Math.Min(8, cpuBudget));
        return Math.Clamp(Math.Min(Environment.ProcessorCount / 2, cpuBudget), 1, 8);
    }

    private static SessionOptions CreateStageSessionOptions(int intraThreads)
    {
        // Enable CPU memory arena only when explicitly opted in or physical RAM >= 8 GiB to bound RSS on constrained devices.
        var arenaEnv = Environment.GetEnvironmentVariable("WINSIGHT_OCR_ARENA");
        bool enableArena = arenaEnv is not null
            ? !string.Equals(arenaEnv, "0", StringComparison.Ordinal)
            : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 8L * 1024 * 1024 * 1024;
        var options = RapidOcr.GetDefaultSessionOptions(Math.Clamp(intraThreads, 1, 8));
        options.InterOpNumThreads = 1;
        options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
        options.AppendExecutionProvider_CPU(0);
        options.EnableMemoryPattern = false;
        options.EnableCpuMemArena = enableArena;
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        return options;
    }

    private static int RunStdioServer(ref string phase, int? threadOverride = null)
    {
        phase = "models";
        using var models = PinnedModels.Open();
        phase = "engine";
        int detThreads = threadOverride.HasValue
            ? Math.Clamp(threadOverride.Value, 1, 4)
            : Math.Clamp(ResolveOcrThreadCount(models.CpuThreads), 1, 4);
        int recParallel = ResolveRecParallelism(threadOverride, detThreads);
        using var detOptions = CreateStageSessionOptions(detThreads);
        using var clsOptions = CreateStageSessionOptions(1);
        using var recOptions = CreateStageSessionOptions(1);
        using var engine = new RapidOcr();
        engine.InitModels(models.ModelSet, detOptions, clsOptions, recOptions);

        using var stdin = Console.OpenStandardInput();
        var stdout = IsolateProtocolStdout();
        WriteStdoutLine(stdout, "{\"ready\":true,\"protocol\":2}"u8);

        var strictUtf8 = new UTF8Encoding(false, true);
        var readChunk = new byte[16384];
        int chunkPos = 0, chunkAvail = 0;
        using var lineBuffer = new MemoryStream(4096);

        while (true)
        {
            var (hasLine, oversized) = ReadLine(stdin, readChunk, ref chunkPos, ref chunkAvail, lineBuffer);
            if (!hasLine) return 0;

            JsonElement? idClone = null;
            string reqPhase = "request";
            try
            {
                if (oversized) throw new InvalidDataException("OCR stdio request line exceeds 16 KiB.");
                int lineLen = checked((int)lineBuffer.Length);
                var rawBuf = lineBuffer.GetBuffer();
                if (lineLen > 0 && rawBuf[lineLen - 1] == (byte)'\r') lineLen--;
                if (IsAllWhitespace(rawBuf.AsSpan(0, lineLen))) continue;

                _ = strictUtf8.GetCharCount(rawBuf, 0, lineLen);
                using var doc = JsonDocument.Parse(rawBuf.AsMemory(0, lineLen), new JsonDocumentOptions { MaxDepth = 4 });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Request must be an object.");

                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                string? op = null;
                string? requestPath = null;
                string? mapName = null;
                int? width = null;
                int? height = null;
                int? stride = null;
                int? byteLength = null;
                bool uprightHint = false;
                foreach (var prop in root.EnumerateObject())
                {
                    if (!seenKeys.Add(prop.Name)) throw new InvalidDataException("Duplicate request field.");
                    switch (prop.Name)
                    {
                        case "id":
                            if (prop.Value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String or JsonValueKind.Null))
                                throw new InvalidDataException("Invalid id.");
                            idClone = prop.Value.Clone();
                            break;
                        case "op" when prop.Value.ValueKind == JsonValueKind.String:
                            op = prop.Value.GetString();
                            break;
                        case "requestPath" when prop.Value.ValueKind == JsonValueKind.String:
                            requestPath = prop.Value.GetString();
                            break;
                        case "mapName" when prop.Value.ValueKind == JsonValueKind.String:
                            mapName = prop.Value.GetString();
                            break;
                        case "width" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int wVal):
                            width = wVal;
                            break;
                        case "height" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int hVal):
                            height = hVal;
                            break;
                        case "stride" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int sVal):
                            stride = sVal;
                            break;
                        case "byteLength" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int bVal):
                            byteLength = bVal;
                            break;
                        case "uprightHint" when prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                            uprightHint = prop.Value.GetBoolean();
                            break;
                        default:
                            throw new InvalidDataException("Unknown or invalid property.");
                    }
                }

                if (op == "quit" && requestPath is null && mapName is null)
                {
                    WriteEnvelope(stdout, idClone, ok: true, resultJson: null, error: null);
                    return 0;
                }

                SKBitmap bitmap;
                long t0 = Stopwatch.GetTimestamp();
                if (op == "inspect-ocr-shm")
                {
                    if (string.IsNullOrEmpty(mapName) || width is null || height is null || stride is null || byteLength is null)
                        throw new InvalidDataException("Expected inspect-ocr-shm with mapName, width, height, stride, byteLength.");
                    bitmap = ReadSharedMemoryBitmap(mapName, width.Value, height.Value, stride.Value, byteLength.Value, ref reqPhase);
                }
                else
                {
                    if (op != "inspect-ocr" || string.IsNullOrEmpty(requestPath))
                        throw new InvalidDataException("Expected inspect-ocr with requestPath.");
                    bitmap = DecodeRequestAndBitmap(requestPath, ref reqPhase);
                }
                long tRead = Stopwatch.GetTimestamp();
                bool collectTiming = string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_OCR_TIMING"), "1", StringComparison.Ordinal);
                using (bitmap)
                {
                    reqPhase = "engine";
                    OcrStageTiming timing = default;
                    byte[] resultJson = collectTiming
                        ? DetectAndSerializeWithTiming(bitmap, engine, models.Profile, uprightHint, recParallel, tRead - t0, out timing)
                        : DetectAndSerialize(bitmap, engine, models.Profile, uprightHint, recParallel);
                    WriteEnvelope(stdout, idClone, ok: true, resultJson: resultJson, error: null, timing: collectTiming ? timing : null);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                WriteEnvelope(stdout, idClone, ok: false, resultJson: null, error: $"ocr-{reqPhase}-error:{ex.GetType().Name}");
            }
        }
    }

    private static bool IsAllWhitespace(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                return false;
        return true;
    }

    private readonly record struct OcrStageTiming(
        double ShmReadMs,
        double PreGateMs,
        double DetMs,
        double ClsMs,
        double RecMs,
        double TotalMs,
        int Blocks,
        int Chars);

    private static void WriteEnvelope(Stream stdout, JsonElement? id, bool ok, byte[]? resultJson, string? error, OcrStageTiming? timing = null)
    {
        using var ms = new MemoryStream(resultJson is not null ? resultJson.Length + 128 : 160);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            if (id.HasValue)
            {
                writer.WritePropertyName("id");
                id.Value.WriteTo(writer);
            }
            else
            {
                writer.WriteNull("id");
            }
            writer.WriteBoolean("ok", ok);
            if (resultJson is not null)
            {
                writer.WritePropertyName("result");
                writer.WriteRawValue(resultJson, skipInputValidation: true);
            }
            if (error is not null)
                writer.WriteString("error", error);
            if (timing is { } t)
            {
                writer.WritePropertyName("telemetry");
                writer.WriteStartObject();
                writer.WriteNumber("shmReadMs", Math.Round(t.ShmReadMs, 2));
                writer.WriteNumber("preGateMs", Math.Round(t.PreGateMs, 2));
                writer.WriteNumber("detMs", Math.Round(t.DetMs, 2));
                writer.WriteNumber("clsMs", Math.Round(t.ClsMs, 2));
                writer.WriteNumber("recMs", Math.Round(t.RecMs, 2));
                writer.WriteNumber("totalMs", Math.Round(t.TotalMs, 2));
                writer.WriteNumber("blocks", t.Blocks);
                writer.WriteNumber("chars", t.Chars);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        WriteStdoutLine(stdout, ms.GetBuffer().AsSpan(0, checked((int)ms.Length)));
    }

    private static void WriteStdoutLine(Stream stdout, ReadOnlySpan<byte> payload)
    {
        stdout.Write(payload);
        stdout.WriteByte(10);
        stdout.Flush();
    }

    private static (bool HasLine, bool Oversized) ReadLine(Stream input, byte[] chunk, ref int pos, ref int avail, MemoryStream buffer)
    {
        buffer.SetLength(0);
        var oversized = false;
        while (true)
        {
            if (pos == avail)
            {
                avail = input.Read(chunk, 0, chunk.Length);
                pos = 0;
                if (avail == 0)
                    return (buffer.Length > 0 || oversized, oversized);
            }
            var span = chunk.AsSpan(pos, avail - pos);
            int nl = span.IndexOf((byte)10);
            int copyCount = nl >= 0 ? nl : span.Length;
            if (!oversized && copyCount > 0)
            {
                if (buffer.Length + copyCount <= StdioMaxRequestBytes)
                    buffer.Write(chunk, pos, copyCount);
                else
                    oversized = true;
            }
            if (nl >= 0)
            {
                pos += nl + 1;
                return (true, oversized);
            }
            pos = avail;
        }
    }

    private static SKBitmap ReadSharedMemoryBitmap(string mapName, int width, int height, int stride, int byteLength, ref string phase)
    {
        phase = "image";
        if (!mapName.StartsWith("Local\\WinSight-Ocr-", StringComparison.Ordinal) || mapName.Length > 128)
            throw new InvalidDataException("Invalid OCR shared-memory map name.");
        for (int i = "Local\\WinSight-Ocr-".Length; i < mapName.Length; i++)
        {
            char c = mapName[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                throw new InvalidDataException("Unsafe OCR shared-memory map name character.");
        }
        if (width is <= 0 or > 2600 || height is <= 0 or > 2600 || (long)width * height > 6_760_000)
            throw new InvalidDataException("Invalid shared-memory image dimensions.");
        int minSide = Math.Min(width, height);
        int maxSide = Math.Max(width, height);
        if (minSide < 8 || maxSide / (double)minSide > 30.0)
            throw new InvalidDataException("Extreme aspect-ratio image skipped for OCR safety.");
        int minRowBytes = checked(width * 4);
        if (stride < minRowBytes || stride > minRowBytes + 4096)
            throw new InvalidDataException("Invalid shared-memory stride.");
        long expectedLength = (long)stride * height;
        if (expectedLength != byteLength || byteLength <= 0 || byteLength > 32 * 1024 * 1024)
            throw new InvalidDataException("Invalid shared-memory buffer length.");

        using var mmf = MemoryMappedFile.OpenExisting(mapName, MemoryMappedFileRights.Read);
        using var view = mmf.CreateViewAccessor(0, byteLength, MemoryMappedFileAccess.Read);
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        byte[]? rented = null;
        try
        {
            rented = ArrayPool<byte>.Shared.Rent(byteLength);
            view.ReadArray(0, rented, 0, byteLength);
            int dstRowBytes = bitmap.RowBytes;
            IntPtr dstPtr = bitmap.GetPixels();
            if (stride == dstRowBytes && stride == minRowBytes)
            {
                Marshal.Copy(rented, 0, dstPtr, byteLength);
            }
            else
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(rented, y * stride, dstPtr + y * dstRowBytes, minRowBytes);
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static SKBitmap DecodeRequestAndBitmap(string rawRequestPath, ref string phase)
    {
        phase = "request";
        using var request = LockedFile.Open(rawRequestPath);
        byte[] bytes = ReadBounded(request.Stream, 64 * 1024);
        _ = new UTF8Encoding(false, true).GetString(bytes);
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        int keys = 0;
        bool protocol = false;
        string? imagePath = null;
        foreach (var item in json.RootElement.EnumerateObject())
        {
            keys++;
            switch (item.Name)
            {
                case "protocol" when !protocol && item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetInt32(out int value) && value == 2:
                    protocol = true;
                    break;
                case "imagePath" when imagePath is null && item.Value.ValueKind == JsonValueKind.String:
                    imagePath = item.Value.GetString();
                    break;
                default: throw new InvalidDataException("Unknown, duplicate or invalid property.");
            }
        }
        if (!protocol || imagePath is null || keys != 2) throw new InvalidDataException();
        string fullImage = LockedFile.ValidatePath(imagePath);
        if (!string.Equals(Path.GetDirectoryName(request.Path), Path.GetDirectoryName(fullImage), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Image must be beside request.");
        phase = "image";
        using var image = LockedFile.Open(fullImage);
        if (image.Stream.Length is <= 0 or > 32 * 1024 * 1024) throw new InvalidDataException();
        using var managed = new SKManagedStream(image.Stream, false);
        using var codec = SKCodec.Create(managed) ?? throw new InvalidDataException("Invalid image.");
        var info = codec.Info;
        if (codec.EncodedFormat != SKEncodedImageFormat.Png || info.Width is <= 0 or > 2600 || info.Height is <= 0 or > 2600 || (long)info.Width * info.Height > 6_760_000)
            throw new InvalidDataException("Invalid PNG dimensions.");
        var bitmap = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
                throw new InvalidDataException("Incomplete PNG.");
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static RapidOcrNet.OcrResult RunEngineWithGates(SKBitmap bitmap, RapidOcr engine, bool uprightHint, int recParallel, out double preGateMs)
    {
        long tGate = Stopwatch.GetTimestamp();
        int imgMinSide = Math.Min(bitmap.Width, bitmap.Height);
        int imgMaxSide = Math.Max(bitmap.Width, bitmap.Height);
        if (imgMinSide < 8 || (imgMaxSide / (double)imgMinSide) > 30.0)
        {
            preGateMs = (Stopwatch.GetTimestamp() - tGate) * 1000.0 / Stopwatch.Frequency;
            return new RapidOcrNet.OcrResult
            {
                TextBlocks = [],
                DbNetTime = 0,
                DetectTime = 0,
                StrRes = string.Empty
            };
        }
        bool enableBlankGate = !string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_OCR_BLANK_GATE"), "0", StringComparison.Ordinal);
        if (enableBlankGate && IsClearlyBlankOrUniform(bitmap))
        {
            preGateMs = (Stopwatch.GetTimestamp() - tGate) * 1000.0 / Stopwatch.Frequency;
            return new RapidOcrNet.OcrResult
            {
                TextBlocks = [],
                DbNetTime = 0,
                DetectTime = 0,
                StrRes = string.Empty
            };
        }
        preGateMs = (Stopwatch.GetTimestamp() - tGate) * 1000.0 / Stopwatch.Frequency;

        var baseOpts = RapidOcrOptions.PPOCRv6 with
        {
            MaxSideLen = ResolveMaxSideLen(),
            RecMaxDegreeOfParallelism = Math.Clamp(recParallel, 1, 8),
            MaxTextChars = 8000,
            MaxTextBlocks = 96
        };
        if (!uprightHint)
            return engine.Detect(bitmap, baseOpts);

        var result = engine.Detect(bitmap, baseOpts with { DoAngle = false });
        bool emptyText = string.IsNullOrWhiteSpace(result.StrRes);
        float meanScore = 0;
        int scoreCount = 0;
        if (!emptyText && result.TextBlocks.Length > 0)
        {
            foreach (var block in result.TextBlocks)
            {
                if (block.CharScores is null) continue;
                for (int i = 0; i < block.CharScores.Length; i++)
                {
                    meanScore += block.CharScores[i];
                    scoreCount++;
                }
            }
        }
        // Only trigger full-page angle retry when detection actually found text at very low confidence (< 0.45f)
        // — avoids doubling latency on genuinely blank or clean upright pages.
        if (result.TextBlocks.Length > 0 && !emptyText && scoreCount > 0 && (meanScore / scoreCount) < 0.45f)
            result = engine.Detect(bitmap, baseOpts with { DoAngle = true });
        return result;
    }

    private static bool IsClearlyBlankOrUniform(SKBitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        if (w < 8 || h < 8) return true;
        int bpp = bitmap.BytesPerPixel;
        if (bpp != 4 && bpp != 3 && bpp != 1) return false;
        int stride = bitmap.RowBytes;
        ReadOnlySpan<byte> pixels = bitmap.GetPixelSpan();
        if (pixels.Length < (h - 1) * stride + w * bpp) return false;

        int step = Math.Clamp(Math.Min(w, h) / 400, 1, 2);
        int cols = (w + step - 1) / step;
        int minL = 255, maxL = 0;
        int minB = 255, maxB = 0, minG = 255, maxG = 0, minR = 255, maxR = 0;
        int edgeCount = 0;
        int[] prevRow = cols <= 2048 ? new int[cols] : Array.Empty<int>();
        bool trackVert = prevRow.Length == cols;
        bool hasPrevRow = false;

        for (int y = 0; y < h; y += step)
        {
            int rowBase = y * stride;
            int prevL = -1;
            int colIdx = 0;
            for (int x = 0; x < w; x += step)
            {
                int idx = rowBase + x * bpp;
                int lum;
                if (bpp == 1)
                {
                    lum = pixels[idx];
                }
                else
                {
                    int b = pixels[idx], g = pixels[idx + 1], r = pixels[idx + 2];
                    if (b < minB) minB = b;
                    if (b > maxB) maxB = b;
                    if (g < minG) minG = g;
                    if (g > maxG) maxG = g;
                    if (r < minR) minR = r;
                    if (r > maxR) maxR = r;
                    lum = (b + (g << 1) + r) >> 2;
                }
                if (lum < minL) minL = lum;
                if (lum > maxL) maxL = lum;
                if (prevL >= 0 && Math.Abs(lum - prevL) >= 16)
                    edgeCount++;
                if (trackVert)
                {
                    if (hasPrevRow && Math.Abs(lum - prevRow[colIdx]) >= 16)
                        edgeCount++;
                    prevRow[colIdx] = lum;
                    colIdx++;
                }
                prevL = lum;
                int maxRange = bpp == 1
                    ? (maxL - minL)
                    : Math.Max(maxL - minL, Math.Max(maxB - minB, Math.Max(maxG - minG, maxR - minR)));
                if (maxRange >= 24 || (maxRange >= 14 && edgeCount > 4))
                    return false;
            }
            hasPrevRow = true;
        }
        int finalRange = bpp == 1
            ? (maxL - minL)
            : Math.Max(maxL - minL, Math.Max(maxB - minB, Math.Max(maxG - minG, maxR - minR)));
        return finalRange < 14 || (edgeCount <= 4 && finalRange < 24 && Math.Min(w, h) >= 32);
    }

    private static byte[] DetectAndSerializeWithTiming(SKBitmap bitmap, RapidOcr engine, string profile, bool uprightHint, int recParallel, long readTicks, out OcrStageTiming timing)
    {
        long tStart = Stopwatch.GetTimestamp();
        var result = RunEngineWithGates(bitmap, engine, uprightHint, recParallel, out double preGateMs);
        double clsMs = 0;
        double recMs = 0;
        foreach (var b in result.TextBlocks)
        {
            clsMs += b.AngleTime;
            recMs += b.CrnnTime;
        }
        byte[] output = SerializeOcrResult(bitmap, result, profile);
        double detectWallMs = (Stopwatch.GetTimestamp() - tStart) * 1000.0 / Stopwatch.Frequency;
        double readMs = readTicks * 1000.0 / Stopwatch.Frequency;
        timing = new OcrStageTiming(
            ShmReadMs: readMs,
            PreGateMs: preGateMs,
            DetMs: result.DbNetTime,
            ClsMs: clsMs,
            RecMs: recMs,
            TotalMs: readMs + detectWallMs,
            Blocks: result.TextBlocks.Length,
            Chars: result.StrRes.Length);
        return output;
    }

    private static byte[] DetectAndSerialize(SKBitmap bitmap, RapidOcr engine, string profile, bool uprightHint = false, int recParallel = 1)
    {
        var result = RunEngineWithGates(bitmap, engine, uprightHint, recParallel, out _);
        return SerializeOcrResult(bitmap, result, profile);
    }

    private static byte[] SerializeOcrResult(SKBitmap bitmap, RapidOcrNet.OcrResult result, string profile)
    {
        string text = result.StrRes;
        bool truncated = text.Length > 8000;
        if (truncated)
        {
            int length = char.IsHighSurrogate(text[7999]) ? 7999 : 8000;
            text = text[..length];
        }
        var regions = new List<object>();
        bool regionsTruncated = result.TextBlocks.Length > 96;
        int textOffset = 0;
        for (int i = 0; i < Math.Min(result.TextBlocks.Length, 96); i++)
        {
            var block = result.TextBlocks[i];
            if (textOffset >= text.Length) { regionsTruncated = true; break; }
            int regionLength = Math.Min(block.Text.Length, text.Length - textOffset);
            if (!text.AsSpan(textOffset, regionLength).SequenceEqual(block.Text.AsSpan(0, regionLength))) throw new InvalidDataException("OCR text/block mapping mismatch.");
            int regionStart = textOffset;
            textOffset += block.Text.Length + Environment.NewLine.Length;
            var points = result.TextBlocks[i].BoxPoints;
            if (points.Length != 4) throw new InvalidDataException("OCR block polygon must have4 points.");
            int left = Math.Clamp(points.Min(p => p.X), 0, bitmap.Width), right = Math.Clamp(points.Max(p => p.X), 0, bitmap.Width);
            int top = Math.Clamp(points.Min(p => p.Y), 0, bitmap.Height), bottom = Math.Clamp(points.Max(p => p.Y), 0, bitmap.Height);
            if (right <= left || bottom <= top) { regionsTruncated = true; continue; }
            regions.Add(new { line = i, start = regionStart, length = regionLength, left = (double)left / bitmap.Width, top = (double)top / bitmap.Height,
                width = (double)(right - left) / bitmap.Width, height = (double)(bottom - top) / bitmap.Height });
        }
        byte[] output = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = 2, engine = "RapidOcrNet", engineVersion = "4.2.0-winsight.1",
            text, truncated, regions, regionsTruncated, languages = new[] { "zh-Hans-CN", "en-US" }, modelProfile = profile
        });
        if (output.Length > 128 * 1024) throw new InvalidDataException("Output limit exceeded.");
        return output;
    }

    internal static byte[] ReadBounded(FileStream stream, int limit)
    {
        if (stream.Length is <= 0 || stream.Length > limit) throw new InvalidDataException("Input size limit.");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

internal sealed class PinnedModels : IDisposable
{
    private readonly List<LockedFile> files = [];
    public string Profile { get; private set; } = "";
    public int CpuThreads { get; private set; } = 4;
    public RapidOcrModelSet ModelSet { get; private set; } = null!;

    public static PinnedModels Open()
    {
        var owner = new PinnedModels();
        try
        {
            using var embedded = typeof(Program).Assembly.GetManifestResourceStream("WinSight.OcrHost.model-manifest.json") ?? throw new InvalidDataException();
            using var buffer = new MemoryStream();
            embedded.CopyTo(buffer);
            byte[] expected = buffer.ToArray();
            owner.Profile = Convert.ToHexStringLower(SHA256.HashData(expected));
            var manifest = LockedFile.Open(Path.Combine(AppContext.BaseDirectory, "model-manifest.json"));
            owner.files.Add(manifest);
            if (!Program.ReadBounded(manifest.Stream, 64 * 1024).AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Manifest mismatch.");
            using var doc = JsonDocument.Parse(expected);
            if (doc.RootElement.TryGetProperty("cpuThreads", out var cpuThreadsEl)
                && cpuThreadsEl.ValueKind == JsonValueKind.Number
                && cpuThreadsEl.TryGetInt32(out int parsedThreads)
                && parsedThreads > 0)
            {
                owner.CpuThreads = parsedThreads;
            }
            foreach (var item in doc.RootElement.GetProperty("files").EnumerateArray())
            {
                string relative = item.GetProperty("path").GetString()!;
                var file = LockedFile.Open(Path.Combine(AppContext.BaseDirectory, relative));
                owner.files.Add(file);
                if (file.Stream.Length != item.GetProperty("bytes").GetInt64() ||
                    !string.Equals(Convert.ToHexStringLower(SHA256.HashData(file.Stream)), item.GetProperty("sha256").GetString(), StringComparison.Ordinal))
                    throw new InvalidDataException("Model hash mismatch.");
            }
            var preset = RapidOcrModelSet.PPOCRv6Small;
            owner.ModelSet = preset with
            {
                DetModelPath = Path.Combine(AppContext.BaseDirectory, preset.DetModelPath),
                ClsModelPath = Path.Combine(AppContext.BaseDirectory, preset.ClsModelPath),
                RecModelPath = Path.Combine(AppContext.BaseDirectory, preset.RecModelPath),
                KeysPath = Path.Combine(AppContext.BaseDirectory, preset.KeysPath)
            };
            return owner;
        }
        catch { owner.Dispose(); throw; }
    }

    public void Dispose() { foreach (var file in files) file.Dispose(); }
}

internal sealed class LockedFile : IDisposable
{
    private readonly List<SafeFileHandle> directories;
    public FileStream Stream { get; }
    public string Path { get; }
    private LockedFile(string path, FileStream stream, List<SafeFileHandle> directories)
    { Path = path; Stream = stream; this.directories = directories; }

    public static string ValidatePath(string path)
    {
        if (path.Length is < 4 or > 1024 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/') ||
            path.AsSpan(2).Contains(':') || path.Contains('\0')) throw new InvalidDataException("Local absolute path required.");
        string full = System.IO.Path.GetFullPath(path);
        if (new DriveInfo(full[..3]).DriveType != DriveType.Fixed) throw new InvalidDataException("Fixed local drive required.");
        return full;
    }

    public static LockedFile Open(string path)
    {
        string full = ValidatePath(path);
        var pins = new List<SafeFileHandle>();
        SafeFileHandle? handle = null;
        try
        {
            string directory = System.IO.Path.GetDirectoryName(full)!;
            var ancestors = new Stack<string>();
            for (string? current = directory; current is not null; current = System.IO.Path.GetDirectoryName(current)) ancestors.Push(current);
            foreach (string ancestor in ancestors)
            {
                // Deny directory deletion/rename while checking and using the final file.
                var pin = OpenHandle(ancestor, 0, 3, 0x02200000);
                pins.Add(pin);
                ValidateHandle(pin, ancestor, true);
            }
            // FILE_SHARE_READ denies writers, replacement and deletion through inference.
            handle = OpenHandle(full, 0x80000000, 1, 0x08200000);
            ValidateHandle(handle, full, false);
            var stream = new FileStream(handle, FileAccess.Read);
            handle = null;
            return new LockedFile(full, stream, pins);
        }
        catch
        {
            handle?.Dispose();
            foreach (var pin in pins) pin.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenHandle(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFileW(path, access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (handle.IsInvalid) { int error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    private static void ValidateHandle(SafeFileHandle handle, string expected, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory) throw new InvalidDataException("Reparse/wrong file type.");
        var final = new StringBuilder(2048);
        uint count = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
        if (count == 0 || count >= final.Capacity) throw new InvalidDataException("Unresolved file identity.");
        string actual = final.ToString();
        if (!actual.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
            !string.Equals(actual[4..].TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("File identity changed.");
    }

    public void Dispose() { Stream.Dispose(); foreach (var pin in directories) pin.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}

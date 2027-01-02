using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace WinSight.InferenceHost;

internal sealed record GraphResult(float[] Values, int[] Shape);

internal sealed class PooledGraphResult(float[] buffer, int length, int[] shape, bool pooled) : IDisposable
{
    internal float[] Buffer => buffer;
    internal int Length => length;
    internal int[] Shape => shape;
    internal ReadOnlySpan<float> Values => buffer.AsSpan(0, length);

    public void Dispose()
    {
        if (pooled) ArrayPool<float>.Shared.Return(buffer);
    }
}

internal sealed class EpStatus
{
    public required string Name { get; init; }
    public required string State { get; set; }
    public required string InstallState { get; set; }
    public string? ReadyState { get; set; }
    public string? LibraryPath { get; set; }
}

internal sealed record CandidateDeviceInfo(
    string Ep,
    string Type,
    bool Discrete,
    uint VendorId,
    uint DeviceId,
    string Confidence,
    int Rank
);

// The catalog establishes device applicability, not model suitability. CPU owns service until each graph qualifies.
internal sealed class ExecutionProviderManager : IDisposable
{
    private sealed class Slot(Func<InferenceSession> create)
    {
        internal readonly object Gate = new();
        internal readonly Func<InferenceSession> CpuFactory = create;
        internal Lazy<InferenceSession> Cpu = new(create);
        internal int CpuReady;
        internal int CpuWarmStarted;
        internal int ActiveWarmStarted;
        internal InferenceSession? Active;
        internal OrtIoBinding? IoBinding;
        internal RunOptions? IoRunOptions;
        internal bool IoBindingUnsupported;
        internal Func<InferenceSession>? Initializer;
        internal Func<InferenceSession>? ReInitFactory;
        internal string ActiveName = "CPUExecutionProvider";
        internal string LastRunName = "CPUExecutionProvider";
        internal string? ActiveSignature;
        internal DateTime LastUsedUtc;
        internal bool Observed;
    }
    private sealed record Probe(string Graph, NamedOnnxValue[] Inputs, string Output, GraphResult Reference, int? ExpectedRows, string Signature);
    private readonly ModelManifest models;
    private readonly string preference;
    private readonly Dictionary<string, Slot> slots;
    private readonly object routeSnapshotLock = new();
    private readonly BlockingCollection<Probe> probes = new(3);
    private readonly ConcurrentDictionary<string, string> states = new();
    private readonly ConcurrentDictionary<string, EpStatus> epStatuses = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private readonly Task background;
    private readonly Timer idleEvictionTimer;
    private bool ryzenNpuTextActive;
    private bool ryzenNpuTextCoProcessorConfigured;
    private bool ryzenNpuTextBatched128Configured;
    private bool ryzenNpuTextBatched128QuietStandby;
    private bool ryzenNpuVisionConfigured;
    private bool ryzenNpuAudioConfigured;
    private long epoch;
    private int disposed;
    internal long Epoch => Interlocked.Read(ref epoch);
    internal bool IsRyzenNpuTextActive => ryzenNpuTextActive && slots.TryGetValue("model_text_s256_npu_a16w8.onnx", out var slot) && slot.Active is not null;
    internal bool HasRyzenNpuTextCoProcessor => ryzenNpuTextCoProcessorConfigured
        && slots.TryGetValue("model_text_s256_npu_a16w8.onnx", out var slot)
        && (slot.Active is not null || slot.Initializer is not null);
    internal bool HasRyzenNpuTextBatched128 => ryzenNpuTextBatched128Configured
        && slots.TryGetValue("model_text_b4_s128_npu_a16w8.onnx", out var slot)
        && (slot.Active is not null || slot.Initializer is not null);
    internal bool HasRyzenNpuTextQuietBatched128 => ryzenNpuTextBatched128QuietStandby
        && slots.TryGetValue("model_text_b4_s128_npu_a16w8.onnx", out var slot)
        && (slot.Active is not null || slot.Initializer is not null);
    internal bool HasRyzenNpuTextS256 => (ryzenNpuTextActive || ryzenNpuTextCoProcessorConfigured)
        && slots.TryGetValue("model_text_s256_npu_a16w8.onnx", out var slot)
        && (slot.Active is not null || slot.Initializer is not null);
    internal bool IsRyzenNpuQuietBackfillReady => models.IsRyzenAI
        && (HasRyzenNpuTextQuietBatched128 || HasRyzenNpuTextS256);
    internal bool IsRyzenNpuVisionConfigured => ryzenNpuVisionConfigured;
    internal bool IsRyzenNpuAudioConfigured => ryzenNpuAudioConfigured;
    internal bool HasDirectMlDynamicTextSlot =>
        (slots.TryGetValue("model_text_d256_fp16.onnx", out var fp16Slot)
            && (fp16Slot.Active is not null || fp16Slot.Initializer is not null)
            && fp16Slot.ActiveName.Contains("DirectML", StringComparison.OrdinalIgnoreCase))
        || (slots.TryGetValue("model_text_d256.onnx", out var slot)
            && (slot.Active is not null || slot.Initializer is not null)
            && slot.ActiveName.Contains("DirectML", StringComparison.OrdinalIgnoreCase));
    internal bool IsRyzenFp16DynamicTextActive =>
        slots.TryGetValue("model_text_d256_fp16.onnx", out var slot)
        && (slot.Active is not null || slot.Initializer is not null)
        && slot.ActiveName.Contains("DirectML", StringComparison.OrdinalIgnoreCase);
    internal bool HasDirectMlGraph(string graph) =>
        slots.TryGetValue(graph, out var slot)
        && (slot.Active is not null || slot.Initializer is not null)
        && slot.ActiveName.Contains("DirectML", StringComparison.OrdinalIgnoreCase);
    private static readonly bool DisableIoBinding =
        string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_DISABLE_IO_BINDING"), "1", StringComparison.Ordinal);
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "OpenVINOExecutionProvider", "VitisAIExecutionProvider", "MIGraphXExecutionProvider",
        "QNNExecutionProvider", "NvTensorRtRtxExecutionProvider", "DirectMLExecutionProvider",
        "DmlExecutionProvider", "RyzenAILightExecutionProvider", "RyzenAIExecutionProvider"
    };
    // Re-enabled after qualification moved to a child process: a faulting provider is now rejected, not fatal.
    // Kept as a named entry so it can be withdrawn again without touching the candidate logic.

    internal static string? ChildProcessOverridePath { get; set; }
    internal static TimeSpan? ChildTimeoutOverride { get; set; }

    static ExecutionProviderManager()
    {
        var envOverride = Environment.GetEnvironmentVariable("WINSIGHT_TEST_QUALIFY_CHILD");
        if (!string.IsNullOrWhiteSpace(envOverride))
            ChildProcessOverridePath = envOverride;

        var timeoutEnv = Environment.GetEnvironmentVariable("WINSIGHT_TEST_QUALIFY_TIMEOUT_MS");
        if (int.TryParse(timeoutEnv, out var ms) && ms > 0)
            ChildTimeoutOverride = TimeSpan.FromMilliseconds(ms);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    private static bool VerifyAuthenticodeSignature(string filePath)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath
        };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var trustData = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = 2,          // WTD_UI_NONE
            fdwRevocationChecks = 0, // WTD_REVOKE_NONE
            dwUnionChoice = 1,       // WTD_CHOICE_FILE
            pFile = filePtr,
            dwStateAction = 1,       // WTD_STATEACTION_VERIFY
            dwProvFlags = 0x1010     // WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
        };
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            return WinVerifyTrust(new IntPtr(-1), ref action, ref trustData) == 0;
        }
        finally
        {
            trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            try { WinVerifyTrust(new IntPtr(-1), ref action, ref trustData); } catch { }
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    internal ExecutionProviderManager(ModelManifest models, string preference = "auto")
    {
        this.models = models;
        this.preference = preference;

        InitializeCatalog();
        DiscoverInitialProviders();

        var graphList = models.IsRyzenAI
            ? new[]
            {
                "model_text_s256.onnx", "model_text_d256_fp16.onnx", "model_text_d256.onnx", "model_text_d256_q4.onnx", "model_q4.onnx",
                "model_text_s256_npu_a16w8.onnx", "model_text_b4_s128_npu_a16w8.onnx",
                "vision_encoder_static_140.onnx", "vision_pre_140.onnx", "vision_trunk_140_npu_a16w8.onnx", "vision_post_140.onnx",
                "audio_encoder_10s.onnx", "audio_encoder_10s_npu_a16w8.onnx", "model_image_s144_fp16.onnx", "model_audio_10s_fp16.onnx", "model_image_s144.onnx", "model_audio_10s.onnx"
            }
                .Where(g => g == "model_text_s256.onnx" || File.Exists(models.Graph(g))).ToArray()
            : models.IsIntelOpenVINO
            ? new[] { "model_text_d256.onnx", "model_text_q32.onnx", "vision_encoder_static_140.onnx", "audio_encoder_10s.onnx", "model_image_140.onnx", "model_audio_10s.onnx" }.Where(g => File.Exists(models.Graph(g))).ToArray()
            : new[] { "model_q4.onnx", "vision_encoder_q4.onnx", "audio_encoder_q4.onnx" };

        slots = graphList
            .ToDictionary(graph => graph, graph => new Slot(() =>
            {
                using var options = ModelProbe.CpuOptions();
                return new InferenceSession(models.Graph(graph), options);
            }));

        if (models.IsRyzenAI && preference != "cpu")
        {
            InitializeRyzenAiAcceleration();
            background = Task.CompletedTask;
        }
        else if (models.IsIntelOpenVINO && preference != "cpu")
        {
            InitializeIntelOpenVinoAcceleration();
            background = Task.CompletedTask;
        }
        else if (preference != "cpu")
            background = Task.Run(PrepareAndValidateAsync);
        else
        {
            states["preference"] = "CPU-only preference";
            background = Task.CompletedTask;
        }
        idleEvictionTimer = new Timer(_ =>
        {
            try { TrimIdleSessions(TimeSpan.FromSeconds(90)); } catch { }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private static void EnsureVitisAiRegistered(OrtEnv ort)
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string epDir = Path.Combine(baseDir, "ep");
            string vitisDir = Path.Combine(epDir, "vitisai");
            if ((Directory.Exists(epDir) && (File.GetAttributes(epDir) & FileAttributes.ReparsePoint) != 0)
                || (Directory.Exists(vitisDir) && (File.GetAttributes(vitisDir) & FileAttributes.ReparsePoint) != 0))
            {
                return;
            }
            string[] candidates =
            [
                Path.Combine(baseDir, "onnxruntime_providers_vitisai.dll"),
                Path.Combine(vitisDir, "onnxruntime_providers_vitisai.dll")
            ];

            foreach (var candidateDll in candidates)
            {
                if (!File.Exists(candidateDll)) continue;
                if ((File.GetAttributes(candidateDll) & FileAttributes.ReparsePoint) != 0) continue;
                using var pinnedRead = new FileStream(candidateDll, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!TryVerifyCatalogLibrarySignature(candidateDll, out var verifiedDll, out _, out _)) continue;
                try
                {
                    ort.RegisterExecutionProviderLibrary("VitisAIExecutionProvider", verifiedDll);
                    return;
                }
                catch (Exception ex) when (ex.Message.Contains("already registered", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }
        catch { /* Non-blocking: will fall back to catalog or DirectML */ }
    }

    private void InitializeRyzenAiAcceleration()
    {
        if (!models.IsRyzenAI) return;
        var ort = OrtEnv.Instance();
        var devices = ort.GetEpDevices();
        var dmlDevices = devices.Where(d => d.EpName.Contains("Dml", StringComparison.OrdinalIgnoreCase)).ToArray();
        var dmlDevice = SelectDirectMlDevice(dmlDevices, preference);
        var vitisDevice = devices.FirstOrDefault(d => d.EpName.Contains("VitisAI", StringComparison.OrdinalIgnoreCase))
            ?? devices.FirstOrDefault(d => d.EpName.Contains("RyzenAI", StringComparison.OrdinalIgnoreCase));
        if (vitisDevice is null)
        {
            EnsureVitisAiRegistered(ort);
            devices = ort.GetEpDevices();
            vitisDevice = devices.FirstOrDefault(d => d.EpName.Contains("VitisAI", StringComparison.OrdinalIgnoreCase))
                ?? devices.FirstOrDefault(d => d.EpName.Contains("RyzenAI", StringComparison.OrdinalIgnoreCase));
        }

        bool preferNpu = string.Equals(preference, "npu", StringComparison.OrdinalIgnoreCase);
        bool allowNpu = preferNpu || string.Equals(preference, "auto", StringComparison.OrdinalIgnoreCase);
        bool allowOnlineCompile = string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_ALLOW_ONLINE_NPU_COMPILE"), "1", StringComparison.Ordinal);
        var coprocEnv = Environment.GetEnvironmentVariable("WINSIGHT_AUTO_NPU_TEXT_COPROC");
        var slotPolicy = Environment.GetEnvironmentVariable("WINSIGHT_NPU_TEXT_SLOT");
        bool allowS256Slot = slotPolicy is not null
            ? slotPolicy.Contains("s256", StringComparison.OrdinalIgnoreCase) || string.Equals(slotPolicy, "both", StringComparison.OrdinalIgnoreCase)
            : preferNpu || string.Equals(coprocEnv, "1", StringComparison.Ordinal);
        bool allowB4Slot = slotPolicy is not null
            ? slotPolicy.Contains("b4", StringComparison.OrdinalIgnoreCase) || string.Equals(slotPolicy, "both", StringComparison.OrdinalIgnoreCase)
            : true;
        bool autoCoProcEnabled = string.Equals(coprocEnv, "1", StringComparison.Ordinal);
        bool hasTextNpu = vitisDevice != null
            && allowS256Slot
            && slots.ContainsKey("model_text_s256_npu_a16w8.onnx")
            && (HasPrecompiledX2Cache(models.VaipCacheDir, "eg2_text_s256_x2", models.Graph("model_text_s256_npu_a16w8.onnx")) || allowOnlineCompile);
        bool hasTextNpuB4S128 = vitisDevice != null
            && allowB4Slot
            && slots.ContainsKey("model_text_b4_s128_npu_a16w8.onnx")
            && (HasPrecompiledX2Cache(models.VaipCacheDir, "eg2_text_b4_s128_x2", models.Graph("model_text_b4_s128_npu_a16w8.onnx")) || allowOnlineCompile);
        // On --device auto, keep b4_s128 in lazy standby for npu_quiet backfill without eagerly spawning s256 co-proc (+2.17 GB RAM) unless explicitly opted in.
        bool allowAutoNpuTextCoProc = autoCoProcEnabled && (hasTextNpu || hasTextNpuB4S128);
        bool allowAutoNpuQuietStandby = allowNpu && hasTextNpuB4S128;
        bool hasVisionNpu = vitisDevice != null
            && slots.ContainsKey("vision_pre_140.onnx")
            && slots.ContainsKey("vision_trunk_140_npu_a16w8.onnx")
            && slots.ContainsKey("vision_post_140.onnx")
            && (HasPrecompiledX2Cache(models.VaipCacheDir, "eg2_vis_trunk_140_x2", models.Graph("vision_trunk_140_npu_a16w8.onnx")) || allowOnlineCompile);
        bool hasAudioNpu = vitisDevice != null
            && slots.ContainsKey("audio_encoder_10s_npu_a16w8.onnx")
            && (HasPrecompiledX2Cache(models.VaipCacheDir, "eg2_audio_10s_x2", models.Graph("audio_encoder_10s_npu_a16w8.onnx")) || allowOnlineCompile);

        ryzenNpuTextActive = false;
        ryzenNpuTextCoProcessorConfigured = false;
        ryzenNpuTextBatched128Configured = false;
        ryzenNpuTextBatched128QuietStandby = false;
        ryzenNpuVisionConfigured = false;
        ryzenNpuAudioConfigured = false;

        // 1A. XDNA 2 NPU (VitisAI X2 A16W8) 文本主干：
        //     - --device npu 下热加载 s256 + 惰性配置 B4x128；
        //     - --device auto 下当 B4x128 X2 缓存就绪（或显式启用协处理）时，惰性配置用于异构 Work-Stealing 批处理。
        if (hasTextNpu && vitisDevice != null && slots.TryGetValue("model_text_s256_npu_a16w8.onnx", out var npuTextSlot))
        {
            if (preferNpu)
            {
                try
                {
                    Func<InferenceSession> npuTextFactory = () =>
                    {
                        using var npuOpts = ModelProbe.AcceleratorOptions();
                        var epOpts = ResolveVitisX2Options(models.VaipCacheDir, "eg2_text_s256_x2", models.Graph("model_text_s256_npu_a16w8.onnx"));
                        npuOpts.AppendExecutionProvider(ort, new[] { vitisDevice }, epOpts);
                        return new InferenceSession(models.Graph("model_text_s256_npu_a16w8.onnx"), npuOpts);
                    };
                    var session = npuTextFactory();
                    npuTextSlot.Active = session;
                    npuTextSlot.ReInitFactory = npuTextFactory;
                    npuTextSlot.LastUsedUtc = DateTime.UtcNow;
                    npuTextSlot.ActiveName = "VitisAI NPU (XDNA 2 X2 A16W8: " + vitisDevice.HardwareDevice.DeviceId + ")";
                    npuTextSlot.LastRunName = npuTextSlot.ActiveName;
                    states["model_text_s256_npu_a16w8.onnx"] = "eligible " + npuTextSlot.ActiveName + " [XDNA 2 X2 A16W8 DPU]";
                    ryzenNpuTextActive = true;
                }
                catch (Exception ex)
                {
                    states["model_text_s256_npu_a16w8.onnx"] = "NPU X2 init fallback to DirectML/CPU: " + ex.Message;
                }
            }
            else if (allowNpu && allowAutoNpuTextCoProc)
            {
                npuTextSlot.ActiveName = "VitisAI NPU (XDNA 2 X2 A16W8: " + vitisDevice.HardwareDevice.DeviceId + ")";
                npuTextSlot.ReInitFactory = npuTextSlot.Initializer = () =>
                {
                    using var npuOpts = ModelProbe.AcceleratorOptions();
                    var epOpts = ResolveVitisX2Options(models.VaipCacheDir, "eg2_text_s256_x2", models.Graph("model_text_s256_npu_a16w8.onnx"));
                    npuOpts.AppendExecutionProvider(ort, new[] { vitisDevice }, epOpts);
                    return new InferenceSession(models.Graph("model_text_s256_npu_a16w8.onnx"), npuOpts);
                };
                states["model_text_s256_npu_a16w8.onnx"] = "eligible " + npuTextSlot.ActiveName + " [Co-Processor XDNA 2 X2 A16W8; Long-Window Batch Offload]";
                ryzenNpuTextCoProcessorConfigured = true;
            }
        }

        if (hasTextNpuB4S128 && vitisDevice != null && (preferNpu || allowAutoNpuQuietStandby || (allowNpu && allowAutoNpuTextCoProc))
            && slots.TryGetValue("model_text_b4_s128_npu_a16w8.onnx", out var npuBatched128Slot))
        {
            npuBatched128Slot.ActiveName = "VitisAI NPU (XDNA 2 X2 A16W8 B4x128: " + vitisDevice.HardwareDevice.DeviceId + ")";
            npuBatched128Slot.ReInitFactory = npuBatched128Slot.Initializer = () =>
            {
                using var npuOpts = ModelProbe.AcceleratorOptions();
                var epOpts = ResolveVitisX2Options(models.VaipCacheDir, "eg2_text_b4_s128_x2", models.Graph("model_text_b4_s128_npu_a16w8.onnx"));
                npuOpts.AppendExecutionProvider(ort, new[] { vitisDevice }, epOpts);
                return new InferenceSession(models.Graph("model_text_b4_s128_npu_a16w8.onnx"), npuOpts);
            };
            states["model_text_b4_s128_npu_a16w8.onnx"] = "eligible " + npuBatched128Slot.ActiveName + " [Lazy XDNA 2 X2 A16W8 B4x128 Work-Stealing]";
            ryzenNpuTextBatched128QuietStandby = allowAutoNpuQuietStandby || preferNpu || (allowNpu && allowAutoNpuTextCoProc);
            ryzenNpuTextBatched128Configured = preferNpu || (allowNpu && allowAutoNpuTextCoProc);
        }

        if (!preferNpu && !allowAutoNpuTextCoProc && hasTextNpuB4S128)
        {
            ryzenNpuTextBatched128Configured = false;
        }

        // 1B. GPU (DirectML) 承接: auto/gpu 模式优先热加载 FP16 动态分桶文本主干（失败自动回退 FP32），npu 模式保持惰性按需加载
        if (dmlDevice != null)
        {
            bool dynTextLoaded = false;
            if (slots.TryGetValue("model_text_d256_fp16.onnx", out var fp16DynSlot))
            {
                if (ryzenNpuTextActive)
                {
                    fp16DynSlot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                    fp16DynSlot.ReInitFactory = fp16DynSlot.Initializer = () =>
                    {
                        using var dmlOpts = ModelProbe.AcceleratorOptions();
                        dmlOpts.EnableMemoryPattern = !string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_DML_MEM_PATTERN"), "0", StringComparison.Ordinal);
                        dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                        return new InferenceSession(models.Graph("model_text_d256_fp16.onnx"), dmlOpts);
                    };
                    states["model_text_d256_fp16.onnx"] = "eligible " + fp16DynSlot.ActiveName + " [Co-Processor FP16; Batch Text with NPU]";
                }
                else
                {
                    try
                    {
                        Func<InferenceSession> fp16DynFactory = () =>
                        {
                            using var dmlOpts = ModelProbe.AcceleratorOptions();
                            dmlOpts.EnableMemoryPattern = !string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_DML_MEM_PATTERN"), "0", StringComparison.Ordinal);
                            dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                            return new InferenceSession(models.Graph("model_text_d256_fp16.onnx"), dmlOpts);
                        };
                        var session = fp16DynFactory();
                        fp16DynSlot.Active = session;
                        fp16DynSlot.ReInitFactory = fp16DynFactory;
                        fp16DynSlot.LastUsedUtc = DateTime.UtcNow;
                        fp16DynSlot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                        fp16DynSlot.LastRunName = fp16DynSlot.ActiveName;
                        states["model_text_d256_fp16.onnx"] = "eligible " + fp16DynSlot.ActiveName + " [Batched Dynamic FP16 Strategy B]";
                        dynTextLoaded = true;
                    }
                    catch (Exception ex)
                    {
                        states["model_text_d256_fp16.onnx"] = "DML FP16 init fallback to d256 FP32: " + ex.Message;
                    }
                }
            }

            if (slots.TryGetValue("model_text_d256.onnx", out var dynTextSlot))
            {
                if (dynTextLoaded || ryzenNpuTextActive)
                {
                    dynTextSlot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                    dynTextSlot.ReInitFactory = dynTextSlot.Initializer = () =>
                    {
                        using var dmlOpts = ModelProbe.AcceleratorOptions();
                        dmlOpts.EnableMemoryPattern = false;
                        dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                        return new InferenceSession(models.Graph("model_text_d256.onnx"), dmlOpts);
                    };
                    states["model_text_d256.onnx"] = "eligible " + dynTextSlot.ActiveName + (dynTextLoaded ? " [Lazy FP32 Fallback]" : " [Co-Processor; Batch Text with NPU]");
                }
                else
                {
                    try
                    {
                        Func<InferenceSession> dynTextFactory = () =>
                        {
                            using var dmlOpts = ModelProbe.AcceleratorOptions();
                            dmlOpts.EnableMemoryPattern = false;
                            dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                            return new InferenceSession(models.Graph("model_text_d256.onnx"), dmlOpts);
                        };
                        var session = dynTextFactory();
                        dynTextSlot.Active = session;
                        dynTextSlot.ReInitFactory = dynTextFactory;
                        dynTextSlot.LastUsedUtc = DateTime.UtcNow;
                        dynTextSlot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                        dynTextSlot.LastRunName = dynTextSlot.ActiveName;
                        states["model_text_d256.onnx"] = "eligible " + dynTextSlot.ActiveName + " [Batched Dynamic Strategy B]";
                        dynTextLoaded = true;
                    }
                    catch (Exception ex)
                    {
                        states["model_text_d256.onnx"] = "DML init fallback to s256/CPU: " + ex.Message;
                    }
                }
            }

            if (slots.TryGetValue("model_text_s256.onnx", out var textSlot))
            {
                if (dynTextLoaded || ryzenNpuTextActive)
                {
                    textSlot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                    textSlot.ReInitFactory = textSlot.Initializer = () =>
                    {
                        using var dmlOpts = ModelProbe.AcceleratorOptions();
                        dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                        return new InferenceSession(models.Graph("model_text_s256.onnx"), dmlOpts);
                    };
                    states["model_text_s256.onnx"] = "eligible " + textSlot.ActiveName + " [Lazy Fallback]";
                }
                else
                {
                    try
                    {
                        Func<InferenceSession> textFactory = () =>
                        {
                            using var dmlOpts = ModelProbe.AcceleratorOptions();
                            dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                            return new InferenceSession(models.Graph("model_text_s256.onnx"), dmlOpts);
                        };
                        var session = textFactory();
                        textSlot.Active = session;
                        textSlot.ReInitFactory = textFactory;
                        textSlot.LastUsedUtc = DateTime.UtcNow;
                        textSlot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                        textSlot.LastRunName = textSlot.ActiveName;
                        states["model_text_s256.onnx"] = "eligible " + textSlot.ActiveName + " [Strategy B]";
                    }
                    catch (Exception ex)
                    {
                        states["model_text_s256.onnx"] = "DML init fallback to CPU: " + ex.Message;
                    }
                }
            }

            // 共享权重 FP16 图像/音频融合图：复用 model_fp16.onnx_data (零额外显存权重副本)，设置 ORT_DISABLE_ALL 规避静态 multimodal_merge 融合算子余弦漂移
            foreach (var graph in new[] { "model_image_s144_fp16.onnx", "model_audio_10s_fp16.onnx" })
            {
                if (!slots.TryGetValue(graph, out var slot)) continue;
                slot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                slot.ReInitFactory = slot.Initializer = () =>
                {
                    using var dmlOpts = ModelProbe.AcceleratorOptions();
                    dmlOpts.EnableMemoryPattern = false;
                    dmlOpts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                    dmlOpts.AddSessionConfigEntry("optimization.disable_specified_optimizers", "ConstantFolding");
                    dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                    return new InferenceSession(models.Graph(graph), dmlOpts);
                };
                states[graph] = "eligible " + slot.ActiveName + " [Lazy DirectML; Shared FP16 Weights + Parity Fix]";
            }

            // FP32 图像/音频融合图降级兜底（仅当 FP16 融合图不可用或校验回退时惰性激活）
            foreach (var graph in new[] { "model_image_s144.onnx", "model_audio_10s.onnx" })
            {
                if (!slots.TryGetValue(graph, out var slot)) continue;
                slot.ActiveName = "DirectML (GPU: " + dmlDevice.HardwareDevice.DeviceId + ")";
                slot.ReInitFactory = slot.Initializer = () =>
                {
                    using var dmlOpts = ModelProbe.AcceleratorOptions();
                    dmlOpts.EnableMemoryPattern = false;
                    dmlOpts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                    dmlOpts.AddSessionConfigEntry("optimization.disable_specified_optimizers", "ConstantFolding");
                    dmlOpts.AppendExecutionProvider(ort, new[] { dmlDevice }, new Dictionary<string, string>());
                    return new InferenceSession(models.Graph(graph), dmlOpts);
                };
                states[graph] = "eligible " + slot.ActiveName + " [Lazy DirectML; FP32 Fallback]";
            }
        }

        // 2. NPU 实证门禁:
        //    - 旧版 FP32->BF16 .rai 缓存因精度 (<0.999) 与在线重编译崩溃继续保持阻断；
        //    - 经清洗+显式静态形状标注的 A16W8 X2 缓存通过真实 DPU_SUBGRAPH + cos>=0.994 门禁并按需启用。
        if (ryzenNpuTextActive && vitisDevice != null)
        {
            states["eg2_text_s256_npu"] = "active: VitisAI NPU (XDNA 2 X2 A16W8: " + vitisDevice.HardwareDevice.DeviceId + ") running model_text_s256_npu_a16w8.onnx (cos >= 0.997)";
        }
        else if (hasTextNpu)
        {
            states["eg2_text_s256_npu"] = ryzenNpuTextCoProcessorConfigured
                ? "standby co-processor: XDNA 2 X2 A16W8 ready for Work-Stealing long-window text offload"
                : "standby: auto uses batched DirectML FP16 text (switch Accelerator=npu for A16W8 X2 NPU)";
        }
        else if (File.Exists(Path.Combine(models.VaipCacheDir, "eg2_text_s256", "eg2_text_s256.rai")))
        {
            states["eg2_text_s256_npu"] = "legacy BF16 skipped (cos 0.75-0.80 < 0.999); auto keeps batched DirectML text (switch Accelerator=npu for A16W8 X2 NPU)";
        }

        if (ryzenNpuTextBatched128Configured && vitisDevice != null)
        {
            states["eg2_text_b4_s128_npu"] = "active co-processor: VitisAI NPU (XDNA 2 X2 A16W8 B4x128: " + vitisDevice.HardwareDevice.DeviceId + ") Work-Stealing enabled";
        }
        else if (hasTextNpuB4S128)
        {
            states["eg2_text_b4_s128_npu"] = "standby: precompiled B4x128 X2 cache ready (disabled by preference or WINSIGHT_AUTO_NPU_TEXT_COPROC=0)";
        }

        if (allowNpu && hasVisionNpu && vitisDevice != null)
        {
            var deviceId = vitisDevice.HardwareDevice.DeviceId.ToString();
            if (slots.TryGetValue("vision_pre_140.onnx", out var preSlot))
            {
                preSlot.ActiveName = "CPUExecutionProvider (Vision Pre)";
                preSlot.ReInitFactory = preSlot.Initializer = () =>
                {
                    using var cpuOpts = ModelProbe.CpuOptions();
                    return new InferenceSession(models.Graph("vision_pre_140.onnx"), cpuOpts);
                };
                states["vision_pre_140.onnx"] = "eligible CPUExecutionProvider [Lazy Vision Split Stage 1]";
            }
            if (slots.TryGetValue("vision_trunk_140_npu_a16w8.onnx", out var trunkSlot))
            {
                trunkSlot.ActiveName = "VitisAI NPU (XDNA 2 X2 A16W8: " + deviceId + ")";
                trunkSlot.ReInitFactory = trunkSlot.Initializer = () =>
                {
                    using var npuOpts = ModelProbe.AcceleratorOptions();
                    var epOpts = ResolveVitisX2Options(models.VaipCacheDir, "eg2_vis_trunk_140_x2", models.Graph("vision_trunk_140_npu_a16w8.onnx"));
                    npuOpts.AppendExecutionProvider(ort, new[] { vitisDevice }, epOpts);
                    return new InferenceSession(models.Graph("vision_trunk_140_npu_a16w8.onnx"), npuOpts);
                };
                states["vision_trunk_140_npu_a16w8.onnx"] = "eligible " + trunkSlot.ActiveName + " [Lazy XDNA 2 X2 A16W8 DPU]";
            }
            if (slots.TryGetValue("vision_post_140.onnx", out var postSlot))
            {
                postSlot.ActiveName = "CPUExecutionProvider (Vision Post)";
                postSlot.ReInitFactory = postSlot.Initializer = () =>
                {
                    using var cpuOpts = ModelProbe.CpuOptions();
                    return new InferenceSession(models.Graph("vision_post_140.onnx"), cpuOpts);
                };
                states["vision_post_140.onnx"] = "eligible CPUExecutionProvider [Lazy Vision Split Stage 3]";
            }
            ryzenNpuVisionConfigured = true;
        }

        bool allowUnverifiedNpu = string.Equals(Environment.GetEnvironmentVariable("WINSIGHT_ALLOW_UNVERIFIED_NPU_CACHE"), "1", StringComparison.Ordinal);
        var raiPath = Path.Combine(models.VaipCacheDir, "eg2_vis_140", "eg2_vis_140.rai");
        if (slots.TryGetValue("vision_encoder_static_140.onnx", out var visSlot))
        {
            if (!ryzenNpuVisionConfigured && allowUnverifiedNpu && vitisDevice != null && File.Exists(raiPath))
            {
                var deviceId = vitisDevice.HardwareDevice.DeviceId.ToString();
                visSlot.ActiveName = "VitisAI NPU (XDNA 2 AIE: " + deviceId + ")";
                visSlot.ReInitFactory = visSlot.Initializer = () =>
                {
                    using var npuOpts = ModelProbe.CpuOptions();
                    var (resolvedConfig, resolvedCacheDir) = ResolveVitisCachePaths(models.VaiConfigFile, models.VaipCacheDir, "eg2_vis_140");
                    var epOpts = new Dictionary<string, string>
                    {
                        ["config_file"] = resolvedConfig.Replace('\\', '/'),
                        ["cache_dir"] = resolvedCacheDir.Replace('\\', '/'),
                        ["cache_key"] = "eg2_vis_140",
                        ["enable_cache_file_io_in_mem"] = "0"
                    };
                    npuOpts.AppendExecutionProvider(ort, new[] { vitisDevice }, epOpts);
                    return new InferenceSession(models.Graph("vision_encoder_static_140.onnx"), npuOpts);
                };
                states["vision_encoder_static_140.onnx"] = "eligible " + visSlot.ActiveName + " [Experimental NPU Override]";
                states["ryzenai_npu_gate"] = "VitisAI NPU (XDNA 2 AIE: " + deviceId + ") experimental override enabled (WINSIGHT_ALLOW_UNVERIFIED_NPU_CACHE=1)";
            }
            else
            {
                visSlot.ActiveName = "CPUExecutionProvider (Vision Encoder)";
                visSlot.ReInitFactory = visSlot.Initializer = () =>
                {
                    using var cpuOpts = ModelProbe.CpuOptions();
                    return new InferenceSession(models.Graph("vision_encoder_static_140.onnx"), cpuOpts);
                };
                states["vision_encoder_static_140.onnx"] = ryzenNpuVisionConfigured
                    ? "standby CPUExecutionProvider [Vision trunk routed to XDNA 2 X2 NPU]"
                    : "eligible CPUExecutionProvider [NPU BF16 cache gated: cosine < 0.999 / slower than CPU]";
            }
        }

        if (allowNpu && hasAudioNpu && vitisDevice != null && slots.TryGetValue("audio_encoder_10s_npu_a16w8.onnx", out var npuAudioSlot))
        {
            var deviceId = vitisDevice.HardwareDevice.DeviceId.ToString();
            npuAudioSlot.ActiveName = "VitisAI NPU (XDNA 2 X2 A16W8 Audio: " + deviceId + ")";
            npuAudioSlot.ReInitFactory = npuAudioSlot.Initializer = () =>
            {
                using var npuOpts = ModelProbe.AcceleratorOptions();
                var epOpts = ResolveVitisX2Options(models.VaipCacheDir, "eg2_audio_10s_x2", models.Graph("audio_encoder_10s_npu_a16w8.onnx"));
                npuOpts.AppendExecutionProvider(ort, new[] { vitisDevice }, epOpts);
                return new InferenceSession(models.Graph("audio_encoder_10s_npu_a16w8.onnx"), npuOpts);
            };
            states["audio_encoder_10s_npu_a16w8.onnx"] = "eligible " + npuAudioSlot.ActiveName + " [Lazy XDNA 2 X2 A16W8 DPU]";
            states["eg2_audio_10s_npu"] = "active: VitisAI NPU (XDNA 2 X2 A16W8 Audio: " + deviceId + ") Conformer encoder ready (123/123 MatMuls, cos >= 0.994)";
            ryzenNpuAudioConfigured = true;
        }
        else if (slots.ContainsKey("audio_encoder_10s_npu_a16w8.onnx"))
        {
            states["eg2_audio_10s_npu"] = "standby: audio_encoder_10s_npu_a16w8.onnx present (inactive by preference or missing eg2_audio_10s_x2 cache)";
        }

        if (!states.ContainsKey("ryzenai_npu_gate"))
        {
            if (vitisDevice != null && (ryzenNpuTextActive || ryzenNpuTextBatched128Configured || ryzenNpuVisionConfigured || ryzenNpuAudioConfigured))
            {
                var deviceId = vitisDevice.HardwareDevice.DeviceId.ToString();
                var parts = new List<string>(4);
                if (ryzenNpuTextActive) parts.Add("text (s256+B4x128)");
                else if (ryzenNpuTextBatched128Configured) parts.Add("B4x128 Work-Stealing text");
                if (ryzenNpuVisionConfigured) parts.Add("vision trunk (112/112 ViT MatMuls)");
                if (ryzenNpuAudioConfigured) parts.Add("audio Conformer (123/123 MatMuls)");
                states["ryzenai_npu_gate"] = $"VitisAI NPU (XDNA 2 X2 A16W8: {deviceId}) active for {string.Join(", ", parts)} (cos >= 0.994); batched text & fusion on DirectML GPU";
            }
            else if (vitisDevice != null)
            {
                var deviceId = vitisDevice.HardwareDevice.DeviceId.ToString();
                states["ryzenai_npu_gate"] = "VitisAI NPU (XDNA 2 AIE: " + deviceId + ") detected; legacy BF16 caches gated off and X2 A16W8 cache/preference inactive";
            }
            else
            {
                states["ryzenai_npu_gate"] = "VitisAI NPU not detected; text/fusion on DirectML GPU, vision/audio encoders on CPU";
            }
        }

        // 3. CPU 承接: 音频编码器 (audio_encoder_10s.onnx - 按需惰性实例化，当 XDNA 2 音频编码器就绪时作回退备用)
        if (slots.TryGetValue("audio_encoder_10s.onnx", out var audSlot))
        {
            audSlot.ActiveName = "CPUExecutionProvider (Conformer)";
            audSlot.ReInitFactory = audSlot.Initializer = () =>
            {
                using var cpuOpts = ModelProbe.CpuOptions();
                return new InferenceSession(models.Graph("audio_encoder_10s.onnx"), cpuOpts);
            };
            states["audio_encoder_10s.onnx"] = ryzenNpuAudioConfigured
                ? "standby CPUExecutionProvider [Audio encoder routed to XDNA 2 X2 NPU]"
                : "eligible CPUExecutionProvider [Lazy Strategy B]";
        }
    }

    private static bool HasPrecompiledX2Cache(string cacheDir, string cacheKey, string? modelPath = null)
    {
        if (string.IsNullOrWhiteSpace(cacheDir)) return false;
        var keyDir = Path.Combine(cacheDir, cacheKey);
        var xmodelPath = Path.Combine(keyDir, "compiled.AMD_AIE2P_4x8_CMC_Overlay.xmodel");
        var contextPath = Path.Combine(keyDir, "context.json");
        try
        {
            var xmodelInfo = new FileInfo(xmodelPath);
            var contextInfo = new FileInfo(contextPath);
            if (!xmodelInfo.Exists || xmodelInfo.Length <= 0 || !contextInfo.Exists || contextInfo.Length <= 0)
                return false;
            using (var stream = File.OpenRead(contextPath))
            using (JsonDocument.Parse(stream))
            {
            }
            var stampPath = Path.Combine(keyDir, "cache-stamp.json");
            if (File.Exists(stampPath) && !string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath))
            {
                var modelInfo = new FileInfo(modelPath);
                var expectedOrt = typeof(InferenceSession).Assembly.GetName().Version?.ToString() ?? string.Empty;
                using var stampStream = File.OpenRead(stampPath);
                using var stampDoc = JsonDocument.Parse(stampStream);
                var root = stampDoc.RootElement;
                if (root.TryGetProperty("modelSize", out var sizeProp) && sizeProp.TryGetInt64(out var stampSize) && stampSize != modelInfo.Length)
                    return false;
                if (root.TryGetProperty("modelWriteUtcTicks", out var ticksProp) && ticksProp.TryGetInt64(out var stampTicks) && stampTicks != modelInfo.LastWriteTimeUtc.Ticks)
                    return false;
                if (root.TryGetProperty("ortVersion", out var ortProp) && ortProp.ValueKind == JsonValueKind.String
                    && !string.Equals(ortProp.GetString(), expectedOrt, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static void WriteX2CacheStamp(string dstKeyDir, string modelPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath)) return;
            var modelInfo = new FileInfo(modelPath);
            var ortVersion = typeof(InferenceSession).Assembly.GetName().Version?.ToString() ?? string.Empty;
            var stampPath = Path.Combine(dstKeyDir, "cache-stamp.json");
            var tmpPath = stampPath + ".tmp";
            var json = JsonSerializer.Serialize(new
            {
                modelSize = modelInfo.Length,
                modelWriteUtcTicks = modelInfo.LastWriteTimeUtc.Ticks,
                ortVersion
            });
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, stampPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static Dictionary<string, string> ResolveVitisX2Options(string cacheDir, string cacheKey, string? modelPath = null)
    {
        string resolvedCacheDir = cacheDir;
        if (cacheDir.Contains(' ') || !IsDirectoryWritable(cacheDir))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var stageRoot = !string.IsNullOrWhiteSpace(localAppData) && !localAppData.Contains(' ')
                ? Path.Combine(localAppData, "WinSight", "Cache", "Vaip")
                : Path.Combine(Path.GetTempPath(), "WinSight_vaip_cache_stage");
            if (!stageRoot.Contains(' ') && !ModelManifest.HasReparseAncestor(stageRoot))
            {
                Directory.CreateDirectory(stageRoot);
                var srcKeyDir = Path.Combine(cacheDir, cacheKey);
                var dstKeyDir = Path.Combine(stageRoot, cacheKey);
                if (Directory.Exists(srcKeyDir))
                {
                    Directory.CreateDirectory(dstKeyDir);
                    foreach (var requiredName in new[] { "compiled.AMD_AIE2P_4x8_CMC_Overlay.xmodel", "context.json", "cache-stamp.json" })
                    {
                        var srcFile = Path.Combine(srcKeyDir, requiredName);
                        if (File.Exists(srcFile))
                            CopyIfChanged(srcFile, Path.Combine(dstKeyDir, requiredName));
                    }
                    if (!string.IsNullOrWhiteSpace(modelPath))
                        WriteX2CacheStamp(dstKeyDir, modelPath);
                    try
                    {
                        foreach (var staleTmp in Directory.EnumerateFiles(dstKeyDir, "*.tmp", SearchOption.TopDirectoryOnly))
                        {
                            try { File.Delete(staleTmp); } catch { }
                        }
                    }
                    catch { }
                }
                resolvedCacheDir = stageRoot;
            }
        }
        return new Dictionary<string, string>
        {
            ["target"] = "X2",
            ["cache_dir"] = resolvedCacheDir.Replace('\\', '/'),
            ["cache_key"] = cacheKey,
            ["enable_cache_file_io_in_mem"] = "0"
        };
    }

    private static (string ConfigFile, string CacheDir) ResolveVitisCachePaths(string configFile, string cacheDir, string cacheKey)
    {
        if (!configFile.Contains(' ') && !cacheDir.Contains(' ') && IsDirectoryWritable(cacheDir))
            return (configFile, cacheDir);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var stageRoot = !string.IsNullOrWhiteSpace(localAppData) && !localAppData.Contains(' ')
            ? Path.Combine(localAppData, "WinSight", "Cache", "Vaip")
            : Path.Combine(Path.GetTempPath(), "WinSight_vaip_cache_stage");

        if (stageRoot.Contains(' ') || ModelManifest.HasReparseAncestor(stageRoot))
            return (configFile, cacheDir);

        Directory.CreateDirectory(stageRoot);
        var stagedConfig = Path.Combine(stageRoot, "vai_ep_config.json");
        CopyIfChanged(configFile, stagedConfig);

        var srcKeyDir = Path.Combine(cacheDir, cacheKey);
        var dstKeyDir = Path.Combine(stageRoot, cacheKey);
        if (Directory.Exists(srcKeyDir))
        {
            Directory.CreateDirectory(dstKeyDir);
            foreach (var srcFile in Directory.EnumerateFiles(srcKeyDir, "*", SearchOption.TopDirectoryOnly))
            {
                CopyIfChanged(srcFile, Path.Combine(dstKeyDir, Path.GetFileName(srcFile)));
            }
        }
        return (stagedConfig, stageRoot);
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return false;
            var probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static void CopyIfChanged(string source, string destination)
    {
        if (!File.Exists(source)) return;
        var srcInfo = new FileInfo(source);
        if (File.Exists(destination))
        {
            var dstInfo = new FileInfo(destination);
            if (dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                return;
        }
        // Try zero-copy NTFS hard link first for large files (>= 1 MiB); no reparse point so HasReparseAncestor passes cleanly.
        if (srcInfo.Length >= 1024 * 1024 && OperatingSystem.IsWindows())
        {
            try
            {
                if (File.Exists(destination)) File.Delete(destination);
                if (CreateHardLinkW(destination, source, IntPtr.Zero))
                    return;
            }
            catch
            {
                // Cross-volume or policy restriction: fall back to buffered copy below.
            }
        }
        File.Copy(source, destination, overwrite: true);
        File.SetLastWriteTimeUtc(destination, srcInfo.LastWriteTimeUtc);
    }

    private void InitializeIntelOpenVinoAcceleration()
    {
        if (!models.IsIntelOpenVINO) return;
        var ort = OrtEnv.Instance();
        var devices = ort.GetEpDevices();
        var dmlDevices = devices.Where(d => d.EpName.Contains("Dml", StringComparison.OrdinalIgnoreCase)).ToArray();
        var dmlDevice = SelectDirectMlDevice(dmlDevices, preference);
        var ovDevice = devices.FirstOrDefault(d => d.EpName.Contains("OpenVINO", StringComparison.OrdinalIgnoreCase));

        // 1. GPU (DirectML or OpenVINO GPU): keep text backbones hot; lazily load image/audio fusion with idle eviction
        var gpuDevice = dmlDevice ?? ovDevice;
        if (gpuDevice != null)
        {
            foreach (var graph in new[] { "model_text_d256.onnx", "model_text_q32.onnx" })
            {
                if (!slots.TryGetValue(graph, out var slot)) continue;
                try
                {
                    using var gpuOpts = ModelProbe.AcceleratorOptions();
                    gpuOpts.AppendExecutionProvider(ort, new[] { gpuDevice }, new Dictionary<string, string>());
                    var session = new InferenceSession(models.Graph(graph), gpuOpts);
                    slot.Active = session;
                    slot.ActiveName = gpuDevice.EpName + " (GPU: " + gpuDevice.HardwareDevice.DeviceId + ")";
                    slot.LastRunName = slot.ActiveName;
                    states[graph] = "eligible " + slot.ActiveName + " [Intel Platform]";
                }
                catch (Exception ex)
                {
                    states[graph] = "GPU init fallback to CPU: " + ex.Message;
                }
            }

            foreach (var graph in new[] { "model_image_140.onnx", "model_audio_10s.onnx" })
            {
                if (!slots.TryGetValue(graph, out var slot)) continue;
                slot.ActiveName = gpuDevice.EpName + " (GPU: " + gpuDevice.HardwareDevice.DeviceId + ")";
                slot.ReInitFactory = slot.Initializer = () =>
                {
                    using var gpuOpts = ModelProbe.AcceleratorOptions();
                    gpuOpts.AppendExecutionProvider(ort, new[] { gpuDevice }, new Dictionary<string, string>());
                    return new InferenceSession(models.Graph(graph), gpuOpts);
                };
                states[graph] = "eligible " + slot.ActiveName + " [Lazy Intel Platform]";
            }
        }

        // 2. CPU: lazy vision and audio pre-encoders with ReInitFactory for idle eviction
        foreach (var graph in new[] { "vision_encoder_static_140.onnx", "audio_encoder_10s.onnx" })
        {
            if (!slots.TryGetValue(graph, out var slot)) continue;
            slot.ActiveName = "CPUExecutionProvider";
            slot.ReInitFactory = slot.Initializer = () =>
            {
                using var cpuOpts = ModelProbe.CpuOptions();
                return new InferenceSession(models.Graph(graph), cpuOpts);
            };
            states[graph] = "eligible CPUExecutionProvider [Lazy Intel Platform]";
        }
    }

    private void InitializeCatalog()
    {
        try
        {
            var catalog = Microsoft.Windows.AI.MachineLearning.ExecutionProviderCatalog.GetDefault();
            if (catalog is null)
            {
                states["catalog"] = "ExecutionProviderCatalog.GetDefault returned null";
                states["provider_install"] = "catalog unavailable: provider acquisition skipped";
                return;
            }

            // Registration into ORT is explicit: WinML only exposes the plugin's library path, and ORT 1.31
            // must be told about that DLL before the device can be enumerated or used.
            try
            {
                var registered = catalog.RegisterCertifiedAsync().AsTask().GetAwaiter().GetResult();
                states["catalog_register"] = $"RegisterCertifiedAsync reported {registered.Count} provider(s): {string.Join(", ", registered.Select(p => p.Name))}";
            }
            catch (Exception ex)
            {
                states["catalog_register"] = $"RegisterCertifiedAsync failed: {ex.GetType().Name}: {ex.Message}";
            }

            try
            {
                var catalogProviders = catalog.FindAllProviders().ToList();
                foreach (var cp in catalogProviders)
                {
                    epStatuses[cp.Name] = new EpStatus
                    {
                        Name = cp.Name,
                        State = $"catalog {cp.ReadyState}; certification={cp.Certification}",
                        InstallState = cp.ReadyState == Microsoft.Windows.AI.MachineLearning.ExecutionProviderReadyState.Ready ? "registered" :
                                      cp.ReadyState == Microsoft.Windows.AI.MachineLearning.ExecutionProviderReadyState.NotPresent ? "not-present" : "not-ready",
                        ReadyState = cp.ReadyState.ToString(),
                        LibraryPath = cp.LibraryPath
                    };
                }
                states["catalog"] = $"catalog found {catalogProviders.Count} provider(s)";
                var ortRegistrations = new List<string>();
                foreach (var provider in catalogProviders)
                {
                    if (provider.ReadyState != Microsoft.Windows.AI.MachineLearning.ExecutionProviderReadyState.Ready) continue;
                    if (string.IsNullOrWhiteSpace(provider.LibraryPath)) continue;
                    try
                    {
                        if (!TryVerifyCatalogLibrarySignature(provider.LibraryPath, out var verifiedPath, out var untrustedReason, out var accessDenied))
                        {
                            if (accessDenied)
                                throw new UnauthorizedAccessException("Access is denied.");

                            ortRegistrations.Add($"{provider.Name} rejected ({untrustedReason})");
                            if (epStatuses.TryGetValue(provider.Name, out var untrustedStatus))
                            {
                                untrustedStatus.State = $"rejected untrusted catalog EP library: {untrustedReason}";
                                untrustedStatus.InstallState = "untrusted-signature";
                                untrustedStatus.ReadyState = "UntrustedSignature";
                            }
                            continue;
                        }

                        OrtEnv.Instance().RegisterExecutionProviderLibrary(provider.Name, verifiedPath);
                        ortRegistrations.Add(provider.Name + "=" + verifiedPath);
                    }
                    catch (Exception ex) when (ex.Message.Contains("already registered", StringComparison.OrdinalIgnoreCase))
                    {
                        ortRegistrations.Add(provider.Name + " already registered by the catalog");
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException ||
                                              ex.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                                              (ex.InnerException?.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        ortRegistrations.Add(provider.Name + " (managed in WindowsApps container; hardware acceleration routed to native DirectML)");
                        if (epStatuses.TryGetValue(provider.Name, out var st))
                        {
                            st.State = "managed in WindowsApps container; hardware acceleration routed to native DirectML";
                            st.InstallState = "managed-by-os";
                            st.ReadyState = "DelegatedToDirectML";
                        }
                    }
                    catch (Exception ex)
                    {
                        ortRegistrations.Add(provider.Name + " failed: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
                states["ort_ep_libraries"] = ortRegistrations.Count == 0 ? "no ready catalog provider library to register" : string.Join("; ", ortRegistrations);
            }
            catch (Exception ex)
            {
                states["catalog"] = $"catalog FindAllProviders failed: {ex.GetType().Name}: {ex.Message}";
            }
        }
        catch (Exception ex)
        {
            states["catalog"] = $"catalog initialization failed: {ex.GetType().Name}: {ex.Message}";
            states["provider_install"] = $"catalog error: {ex.GetType().Name}: {ex.Message}; fallback to CPU";
        }
    }

    private void DiscoverInitialProviders()
    {
        try
        {
            var ort = OrtEnv.Instance();
            var available = ort.GetAvailableProviders().ToHashSet(StringComparer.Ordinal);
            IReadOnlyList<OrtEpDevice> devices;
            try { devices = ort.GetEpDevices(); } catch { devices = Array.Empty<OrtEpDevice>(); }

            epStatuses["CPUExecutionProvider"] = new EpStatus
            {
                Name = "CPUExecutionProvider",
                State = "CPU default provider",
                InstallState = "registered",
                ReadyState = "Ready"
            };

            foreach (var name in Allowed)
            {
                var matchingDeviceCount = devices.Count(d => string.Equals(d.EpName, name, StringComparison.OrdinalIgnoreCase));
                if (available.Contains(name) || matchingDeviceCount > 0)
                {
                    if (name == "QNNExecutionProvider" && RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
                    {
                        if (epStatuses.TryGetValue(name, out var status))
                        {
                            status.State = "requires native ARM64 host/tokenizer; x64 emulation is not QNN qualification";
                            status.InstallState = "unavailable";
                        }
                        else
                        {
                            epStatuses[name] = new EpStatus
                            {
                                Name = name,
                                State = "requires native ARM64 host/tokenizer; x64 emulation is not QNN qualification",
                                InstallState = "unavailable",
                                ReadyState = "NotReady"
                            };
                        }
                    }
                    else
                    {
                        if (epStatuses.TryGetValue(name, out var status))
                        {
                            status.State = matchingDeviceCount > 0 ? "registered; real-model qualification pending" : "registered (no devices enumerated)";
                            status.InstallState = "registered";
                            status.ReadyState = "Ready";
                        }
                        else
                        {
                            epStatuses[name] = new EpStatus
                            {
                                Name = name,
                                State = matchingDeviceCount > 0 ? "registered; real-model qualification pending" : "registered (no devices enumerated)",
                                InstallState = "registered",
                                ReadyState = "Ready"
                            };
                        }
                    }
                }
                else if (!epStatuses.ContainsKey(name))
                {
                    epStatuses[name] = new EpStatus
                    {
                        Name = name,
                        State = "not discovered in registered ORT providers or catalog",
                        InstallState = "not-discovered",
                        ReadyState = "NotPresent"
                    };
                }
            }

            foreach (var prov in available)
            {
                if (!epStatuses.ContainsKey(prov))
                {
                    epStatuses[prov] = new EpStatus
                    {
                        Name = prov,
                        State = "built-in ORT provider registered",
                        InstallState = "registered",
                        ReadyState = "Ready"
                    };
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            states["ort_discovery"] = $"ort discovery failed: {ex.Message}";
        }
    }

    private const uint MicrosoftBasicRenderVendorId = 0x1414;
    private const uint NvidiaVendorId = 0x10DE;

    private static OrtEpDevice? SelectDirectMlDevice(OrtEpDevice[] dmlDevices, string preference)
    {
        if (dmlDevices.Length == 0) return null;
        var hardware = dmlDevices.Where(d => d.HardwareDevice.VendorId != MicrosoftBasicRenderVendorId).ToArray();
        var pool = hardware.Length > 0 ? hardware : dmlDevices;
        if (string.Equals(preference, "discrete-gpu", StringComparison.OrdinalIgnoreCase))
        {
            return pool.FirstOrDefault(d => ClassifyCandidate(d).Discrete)
                ?? pool.FirstOrDefault(d => d.HardwareDevice.VendorId == NvidiaVendorId)
                ?? pool.FirstOrDefault();
        }
        return pool.OrderBy(d => ClassifyCandidate(d).Rank).FirstOrDefault();
    }

    private static CandidateDeviceInfo ClassifyCandidate(OrtEpDevice device)
    {
        var ep = device.EpName;
        var hwType = device.HardwareDevice.Type;
        var vendorId = device.HardwareDevice.VendorId;
        var deviceId = device.HardwareDevice.DeviceId;

        // DirectML=通用 DX GPU，原生支持 INT4 MatMulNBits 块量化算子；剔除软件 WARP (0x1414) 避免抢占真实硬件显卡
        if (ep.Contains("DirectML", StringComparison.OrdinalIgnoreCase) || ep.Contains("Dml", StringComparison.OrdinalIgnoreCase))
        {
            if (vendorId == MicrosoftBasicRenderVendorId)
                return new CandidateDeviceInfo(ep, "GPU", false, vendorId, deviceId, "software", 10);
            bool likelyDiscrete = vendorId == NvidiaVendorId;
            return new CandidateDeviceInfo(ep, "GPU", likelyDiscrete, vendorId, deviceId, "known", 0);
        }

        // Hardware device reports NPU, or EP is known NPU EP
        if (hwType == OrtHardwareDeviceType.NPU || ep.Contains("QNN", StringComparison.OrdinalIgnoreCase) || ep.Contains("RyzenAI", StringComparison.OrdinalIgnoreCase))
            return new CandidateDeviceInfo(ep, "NPU", false, vendorId, deviceId, "known", 1);

        // NvTensorRtRtx=NVIDIA 独显
        if (ep.Contains("NvTensorRtRtx", StringComparison.OrdinalIgnoreCase))
            return new CandidateDeviceInfo(ep, "GPU", true, vendorId, deviceId, "known", 0);

        // VitisAI/MIGraphX=AMD 独显 (when not NPU)
        if (ep.Contains("VitisAI", StringComparison.OrdinalIgnoreCase) || ep.Contains("MIGraphX", StringComparison.OrdinalIgnoreCase))
            return new CandidateDeviceInfo(ep, "GPU", true, vendorId, deviceId, "known", 2);

        // OpenVINO=Intel
        if (ep.Contains("OpenVINO", StringComparison.OrdinalIgnoreCase))
            return new CandidateDeviceInfo(ep, "GPU", false, vendorId, deviceId, "unknown", 2);

        if (hwType == OrtHardwareDeviceType.GPU)
            return new CandidateDeviceInfo(ep, "GPU", false, vendorId, deviceId, "unknown", 3);

        return new CandidateDeviceInfo(ep, "CPU", false, vendorId, deviceId, "known", 4);
    }


    private static bool MatchesPreference(CandidateDeviceInfo candidate, string preference) => preference switch
    {
        "cpu" => false,
        "npu" => candidate.Type is "NPU" or "GPU",
        "gpu" or "dml" => candidate.Type == "GPU",
        "discrete-gpu" => candidate.Type is "GPU",
        "auto" => candidate.Type is "GPU" or "NPU",
        _ => false
    };

    private object[] GetCandidateDevicesSnapshot()
    {
        if (preference == "cpu") return Array.Empty<object>();
        try
        {
            return OrtEnv.Instance().GetEpDevices()
                .Where(device => Allowed.Contains(device.EpName)
                    && (device.EpName != "QNNExecutionProvider" || RuntimeInformation.ProcessArchitecture == Architecture.Arm64))
                .Select(ClassifyCandidate)
                .Where(candidate => MatchesPreference(candidate, preference))
                .OrderBy(candidate => candidate.Rank)
                .ThenBy(candidate => candidate.Ep)
                .Select(c => (object)new
                {
                    ep = c.Ep,
                    type = c.Type,
                    discrete = c.Discrete,
                    vendor_id = c.VendorId,
                    device_id = c.DeviceId,
                    confidence = c.Confidence
                }).ToArray();
        }
        catch
        {
            return Array.Empty<object>();
        }
    }

    internal bool Loaded(string graph) => slots.TryGetValue(graph, out var slot) && (slot.Active is not null || slot.Cpu.IsValueCreated);
    internal object Status
    {
        get
        {
            var candidates = GetCandidateDevicesSnapshot();
            var providersList = epStatuses.Values.OrderBy(p => p.Name).Select(p => (object)new
            {
                name = p.Name,
                state = p.State,
                install_state = p.InstallState,
                ready_state = p.ReadyState,
                library_path = p.LibraryPath
            }).ToList();

            foreach (var kvp in states.OrderBy(p => p.Key))
            {
                if (!epStatuses.ContainsKey(kvp.Key))
                {
                    var installState = kvp.Key == "catalog" || kvp.Value.StartsWith("CPU-only") ? "skipped" : "unavailable";
                    providersList.Add(new
                    {
                        name = kvp.Key,
                        state = kvp.Value,
                        install_state = installState
                    });
                }
            }

            long statusEpoch;
            object[] graphsSnapshot;
            lock (routeSnapshotLock)
            {
                statusEpoch = Epoch;
                graphsSnapshot = slots.OrderBy(pair => pair.Key).Select(pair => (object)new
                {
                    graph = pair.Key,
                    eligible_candidate = pair.Value.ActiveName,
                    last_execution = pair.Value.LastRunName,
                    qualified_input_contract = pair.Value.ActiveSignature,
                    preference = preference,
                    candidate_devices = candidates
                }).ToArray();
            }

            return new
            {
                epoch = statusEpoch,
                providers = providersList.ToArray(),
                graphs = graphsSnapshot
            };
        }
    }
    // WML-EP-002: bind both snapshot reads to the caller's batch epoch, not just to each other.
    // Lock ordering invariant: slot.Gate is ALWAYS acquired before routeSnapshotLock, never inside routeSnapshotLock.
    internal string? PerformanceIdentity(string embeddingProfile, long? expectedEpoch = null)
    {
        long before;
        string[] names;
        lock (routeSnapshotLock)
        {
            before = Epoch;
            if (expectedEpoch.HasValue && expectedEpoch.Value != before) return null;
            names = slots.OrderBy(pair => pair.Key)
                .Select(pair => pair.Key + "=" + pair.Value.LastRunName)
                .ToArray();
        }
        var value = ModelManifest.Hash(System.Text.Encoding.UTF8.GetBytes("performance-v2\n" + embeddingProfile
            + "\nepoch=" + before + "\n" + string.Join("\n", names)));
        return before == Epoch ? value : null;
    }

    internal sealed record MultiTensorOutput(float[]? FloatValues, bool[]? BoolValues, int[] Shape);

    internal Dictionary<string, MultiTensorOutput> RunMultiOutput(string graph, NamedOnnxValue[] inputs, string[] outputs, bool allowCpuFallback = true)
    {
        var slot = slots[graph];
        lock (slot.Gate)
        {
            slot.LastUsedUtc = DateTime.UtcNow;
            if (slot.Active is null && slot.Initializer is not null)
            {
                try
                {
                    slot.Active = slot.Initializer();
                    lock (routeSnapshotLock)
                        slot.ActiveSignature = Signature(graph, inputs, null);
                }
                catch (Exception ex)
                {
                    states[graph] = allowCpuFallback
                        ? "Lazy initialization fallback to CPU: " + ex.Message
                        : "Lazy initialization failed: " + ex.Message;
                    slot.Active = null;
                    lock (routeSnapshotLock)
                    {
                        slot.ActiveName = "CPUExecutionProvider";
                        slot.ActiveSignature = null;
                    }
                    if (!allowCpuFallback) throw;
                }
                finally
                {
                    slot.Initializer = null;
                }
            }

            if (slot.Active is not null)
            {
                try
                {
                    var activeRes = ExecuteMulti(slot.Active, inputs, outputs);
                    StampRoute(slot, slot.ActiveName);
                    return activeRes;
                }
                catch (Exception error) when (error is OnnxRuntimeException or InvalidDataException)
                {
                    states[graph] = allowCpuFallback
                        ? "CPU fallback: " + error.GetType().Name + ": " + error.Message
                        : "Accelerator failed: " + error.GetType().Name + ": " + error.Message;
                    DisposeIoBinding(slot);
                    slot.Active.Dispose();
                    slot.Active = null;
                    lock (routeSnapshotLock)
                    {
                        slot.ActiveName = "CPUExecutionProvider";
                        slot.ActiveSignature = null;
                        Interlocked.Increment(ref epoch);
                    }
                    if (!allowCpuFallback) throw;
                }
            }

            if (!allowCpuFallback)
                throw new InvalidDataException($"Accelerator session unavailable for {graph}");

            var cpu = slot.Cpu.Value;
            StampRoute(slot, "CPUExecutionProvider");
            return ExecuteMulti(cpu, inputs, outputs);
        }
    }

    private static Dictionary<string, MultiTensorOutput> ExecuteMulti(InferenceSession session, NamedOnnxValue[] inputs, string[] outputs)
    {
        using var results = session.Run(inputs, outputs);
        var map = new Dictionary<string, MultiTensorOutput>(outputs.Length, StringComparer.Ordinal);
        foreach (var item in results)
        {
            if (item.Value is Tensor<bool> boolTensor)
                map[item.Name] = new MultiTensorOutput(null, boolTensor.ToArray(), boolTensor.Dimensions.ToArray());
            else
            {
                var floatTensor = item.AsTensor<float>();
                map[item.Name] = new MultiTensorOutput(floatTensor.ToArray(), null, floatTensor.Dimensions.ToArray());
            }
        }
        return map;
    }

    internal GraphResult Run(string graph, NamedOnnxValue[] inputs, string? output = null, int? expectedRows = null, bool allowCpuFallback = true)
    {
        using var pooled = RunCore(graph, inputs, output, expectedRows, allowCpuFallback, usePool: false);
        return new GraphResult(pooled.Buffer, pooled.Shape);
    }

    internal PooledGraphResult RunPooled(string graph, NamedOnnxValue[] inputs, string? output = null, int? expectedRows = null, bool allowCpuFallback = true) =>
        RunCore(graph, inputs, output, expectedRows, allowCpuFallback, usePool: true);

    private PooledGraphResult RunCore(string graph, NamedOnnxValue[] inputs, string? output, int? expectedRows, bool allowCpuFallback, bool usePool)
    {
        var slot = slots[graph];
        var signature = Signature(graph, inputs, expectedRows);
        PooledGraphResult result;
        lock (slot.Gate)
        {
            slot.LastUsedUtc = DateTime.UtcNow;
            // Trigger lazy accelerator initialization on first invocation
            if (slot.Active is null && slot.Initializer is not null)
            {
                try
                {
                    slot.Active = slot.Initializer();
                    lock (routeSnapshotLock)
                        slot.ActiveSignature = signature;
                }
                catch (Exception ex)
                {
                    states[graph] = "Lazy initialization fallback to CPU: " + ex.Message;
                    slot.Active = null;
                    lock (routeSnapshotLock)
                    {
                        slot.ActiveName = "CPUExecutionProvider";
                        slot.ActiveSignature = null;
                    }
                    if (!allowCpuFallback)
                        throw new InvalidDataException($"Accelerated execution failed for '{graph}' during initialization.", ex);
                }
                finally
                {
                    slot.Initializer = null;
                }
            }

            // Never materialize the duplicate CPU InferenceSession unless the accelerator is absent or fails.
            if (slot.Active is not null && (slot.ActiveSignature == signature || slot.ActiveSignature is null))
            {
                try
                {
                    var activeOutput = output ?? slot.Active.OutputMetadata.Keys.Single();
                    bool useIoBinding = !slot.IoBindingUnsupported
                        && !DisableIoBinding
                        && slot.ActiveName.Contains("DirectML", StringComparison.OrdinalIgnoreCase);
                    var accelerated = useIoBinding
                        ? ExecuteWithBinding(slot, slot.Active, inputs, activeOutput, usePool)
                        : Execute(slot.Active, inputs, activeOutput, usePool: usePool);
                    if (!ValidResult(graph, accelerated.Values, accelerated.Shape, expectedRows))
                    {
                        accelerated.Dispose();
                        throw new InvalidDataException("EP output contract failed");
                    }
                    StampRoute(slot, slot.ActiveName);
                    return accelerated;
                }
                catch (Exception error) when (error is OnnxRuntimeException or InvalidDataException)
                {
                    states[graph] = "CPU fallback: " + error.GetType().Name + ": " + error.Message;
                    DisposeIoBinding(slot);
                    slot.Active.Dispose();
                    slot.Active = null;
                    lock (routeSnapshotLock)
                    {
                        slot.ActiveName = "CPUExecutionProvider";
                        slot.ActiveSignature = null;
                        Interlocked.Increment(ref epoch);
                    }
                    if (!allowCpuFallback) throw;
                }
            }
            if (!allowCpuFallback)
                throw new InvalidDataException($"Accelerated execution provider is unavailable for '{graph}'.");
            var cpu = slot.Cpu.Value;
            output ??= cpu.OutputMetadata.Keys.Single();
            // WML-EP-003: count the attempted route even when execution/output validation fails.
            StampRoute(slot, "CPUExecutionProvider");
            result = Execute(cpu, inputs, output, usePool: usePool);
            // WML-EP-001: CPU retry and candidate use the same complete, input-dependent output contract.
            if (!ValidResult(graph, result.Values, result.Shape, expectedRows))
            {
                result.Dispose();
                throw new InvalidDataException("CPU output contract failed");
            }
            if (!slot.Observed && !background.IsCompleted)
            {
                slot.Observed = true;
                try
                {
                    var copy = inputs.Select(Clone).ToArray();
                    var refCopy = usePool ? new GraphResult(result.Values.ToArray(), result.Shape) : new GraphResult(result.Buffer, result.Shape);
                    if (!probes.TryAdd(new Probe(graph, copy, output, refCopy, expectedRows, signature)))
                        states[graph] = "CPU: qualification queue full";
                }
                catch (ArgumentException error) { states[graph] = "CPU: sample unavailable: " + error.Message; }
            }
        }
        return result;
    }

    internal bool HasGraphSlot(string graph) => slots.ContainsKey(graph);

    internal bool IsActiveSlotReady(string graph) =>
        slots.TryGetValue(graph, out var slot) && Volatile.Read(ref slot.Active) is not null;

    internal void BeginWarmActiveSlot(string graph)
    {
        if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested) return;
        if (!slots.TryGetValue(graph, out var slot)) return;
        if (Volatile.Read(ref slot.Active) is not null || slot.Initializer is null) return;
        if (Interlocked.CompareExchange(ref slot.ActiveWarmStarted, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested) return;
            lock (slot.Gate)
            {
                if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested
                    || slot.Active is not null || slot.Initializer is null)
                {
                    return;
                }
                try
                {
                    var session = slot.Initializer();
                    if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested)
                    {
                        session.Dispose();
                        return;
                    }
                    // Warm XRT/ORT execution buffers off the critical path before publishing Active.
                    if (graph is "model_text_s256_npu_a16w8.onnx" or "model_text_b4_s128_npu_a16w8.onnx")
                    {
                        int rows = graph == "model_text_b4_s128_npu_a16w8.onnx" ? 4 : 1;
                        int seq = graph == "model_text_b4_s128_npu_a16w8.onnx" ? 128 : 256;
                        var wIds = new long[rows * seq];
                        var wMask = new long[rows * seq];
                        for (int r = 0; r < rows; r++)
                        {
                            wIds[r * seq] = 2;
                            wIds[r * seq + 1] = 1;
                            wMask[r * seq] = 1;
                            wMask[r * seq + 1] = 1;
                        }
                        var warmInputs = new[]
                        {
                            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(wIds, new[] { rows, seq })),
                            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(wMask, new[] { rows, seq }))
                        };
                        using var _ = session.Run(warmInputs, new[] { "sentence_embedding" });
                    }
                    Volatile.Write(ref slot.Active, session);
                    slot.LastUsedUtc = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    states[graph] = "Background NPU warm failed: " + ex.Message;
                    Volatile.Write(ref slot.Active, null);
                }
                finally
                {
                    slot.Initializer = null;
                }
            }
        });
    }

    internal bool IsCpuSlotReady(string graph) =>
        slots.TryGetValue(graph, out var slot) && Volatile.Read(ref slot.CpuReady) != 0;

    internal void BeginWarmCpuSlot(string graph)
    {
        if (!slots.TryGetValue(graph, out var slot)
            || Volatile.Read(ref disposed) != 0
            || stopping.IsCancellationRequested
            || Volatile.Read(ref slot.CpuReady) != 0
            || Interlocked.CompareExchange(ref slot.CpuWarmStarted, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                lock (slot.Gate)
                {
                    if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested) return;
                    var cpu = slot.Cpu.Value;
                    if (Volatile.Read(ref disposed) != 0 || stopping.IsCancellationRequested) return;
                    int seqLen = graph is "model_text_d256.onnx" or "model_text_d256_q4.onnx" or "model_q4.onnx" ? 32 : 256;
                    var ids = new long[seqLen];
                    ids[0] = 2;
                    ids[1] = 1;
                    var mask = new long[seqLen];
                    mask[0] = 1;
                    mask[1] = 1;
                    var dummyInputs = new[]
                    {
                        NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, new[] { 1, seqLen })),
                        NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, new[] { 1, seqLen }))
                    };
                    _ = Execute(cpu, dummyInputs, "sentence_embedding");
                    slot.LastUsedUtc = DateTime.UtcNow;
                    Volatile.Write(ref slot.CpuReady, 1);
                }
            }
            catch
            {
                Interlocked.Exchange(ref slot.CpuWarmStarted, 0);
            }
        });
    }

    internal GraphResult RunOnCpuDirect(string graph, NamedOnnxValue[] inputs, string? output = null, int? expectedRows = null)
    {
        var slot = slots[graph];
        lock (slot.Gate)
        {
            slot.LastUsedUtc = DateTime.UtcNow;
            var cpu = slot.Cpu.Value;
            Volatile.Write(ref slot.CpuReady, 1);
            output ??= cpu.OutputMetadata.Keys.Single();
            StampRoute(slot, "CPUExecutionProvider");
            using var raw = Execute(cpu, inputs, output);
            var result = new GraphResult(raw.Buffer, raw.Shape);
            if (!ValidResult(graph, result, expectedRows)) throw new InvalidDataException("CPU output contract failed");
            return result;
        }
    }

    private async Task PrepareAndValidateAsync()
    {
        try
        {
            foreach (var probe in probes.GetConsumingEnumerable(stopping.Token))
            {
                if (stopping.IsCancellationRequested) return;
                var candidates = OrtEnv.Instance().GetEpDevices()
                    .Where(device => Allowed.Contains(device.EpName)
                        && (device.EpName != "QNNExecutionProvider" || RuntimeInformation.ProcessArchitecture == Architecture.Arm64))
                    .Select(device => (Device: device, Info: ClassifyCandidate(device)))
                    .Where(pair => MatchesPreference(pair.Info, preference))
                    .OrderBy(pair => pair.Info.Rank)
                    .ThenBy(pair => pair.Info.Ep)
                    .Take(8).ToArray();

                if (candidates.Length == 0)
                {
                    states[probe.Graph] = $"CPU fallback: no applicable registered device for preference '{preference}'";
                    continue;
                }

                var qualified = false;
                foreach (var pair in candidates)
                {
                    if (stopping.IsCancellationRequested) return;
                    if (Qualify(probe, pair.Device))
                    {
                        qualified = true;
                        break;
                    }
                }
                if (!qualified && !states.ContainsKey(probe.Graph))
                    states[probe.Graph] = $"CPU fallback: no applicable registered device qualified for '{probe.Graph}'";
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            states["background"] = $"CPU retained: {error.GetType().Name}: {error.Message} (0x{error.HResult:X8})";
        }
    }

    private bool Qualify(Probe probe, OrtEpDevice device)
    {
        var slot = slots[probe.Graph];
        var label = device.EpName + ":" + device.HardwareDevice.Type + ":" + device.HardwareDevice.DeviceId;
        states[probe.Graph] = "qualifying " + label;

        // Check input size limit before serialization
        long totalInputBytes = probe.Inputs.Sum(input => input.Value switch
        {
            Tensor<float> f => (long)f.Length * 4,
            Tensor<long> l => (long)l.Length * 8,
            Tensor<bool> b => (long)b.Length * 1,
            _ => 0
        });
        if (totalInputBytes > 8 * 1024 * 1024)
        {
            states[probe.Graph + "/" + label] = "rejected: probe too large";
            return false;
        }

        // Measure CPU baseline in parent process
        double cpuTime;
        using (var cpuRunOptions = new RunOptions())
        {
            try
            {
                lock (slot.Gate)
                {
                    cpuTime = Median(slot.Cpu.Value, probe, cpuRunOptions);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
            {
                states[probe.Graph + "/" + label] = $"rejected: CPU baseline failed: {error.GetType().Name}: {error.Message}";
                return false;
            }
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "WinSight-qualify-" + Guid.NewGuid().ToString("N"));
        IntPtr jobHandle = IntPtr.Zero;
        try
        {
            Directory.CreateDirectory(tempDir);
            var inputsPath = Path.Combine(tempDir, "inputs.bin");
            try
            {
                EpQualificationChild.WriteTensorFile(inputsPath, probe.Inputs);
            }
            catch (Exception ex)
            {
                states[probe.Graph + "/" + label] = $"rejected: probe too large: {ex.Message}";
                return false;
            }

            var requestPath = Path.Combine(tempDir, "request.json");
            var resultPath = Path.Combine(tempDir, "result.json");

            var request = new EpQualificationRequest
            {
                Graph = probe.Graph,
                ModelPath = models.Graph(probe.Graph),
                EpName = device.EpName,
                DeviceType = device.HardwareDevice.Type.ToString(),
                DeviceId = device.HardwareDevice.DeviceId,
                VendorId = device.HardwareDevice.VendorId,
                OutputName = probe.Output,
                ExpectedRows = probe.ExpectedRows,
                ReferenceValues = probe.Reference.Values,
                ReferenceShape = probe.Reference.Shape,
                CpuMedianMs = cpuTime,
                InputsPath = inputsPath,
                ProviderInstallAllowed = false
            };

            File.WriteAllText(requestPath, JsonSerializer.Serialize(request, new JsonSerializerOptions { WriteIndented = false }));

            var hostExe = ChildProcessOverridePath ?? Environment.ProcessPath
                ?? throw new InvalidOperationException("Host executable path is unavailable");

            var timeout = ChildTimeoutOverride ?? TimeSpan.FromSeconds(120);

            try
            {
                jobHandle = JobObjectInterop.TryCreateKillOnCloseJob();
            }
            catch { }

            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = hostExe,
                ArgumentList = { "--qualify-probe", requestPath, resultPath },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            process.Start();

            // Drain concurrently: a native fault prints a multi-kilobyte stack, and a full pipe would
            // block the child before exit and turn a real rejection into a false timeout.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (jobHandle != IntPtr.Zero)
            {
                try { JobObjectInterop.AssignProcess(jobHandle, process.Handle); } catch { }
            }

            bool exited = process.WaitForExit((int)timeout.TotalMilliseconds);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                process.WaitForExit(5000);
                states[probe.Graph + "/" + label] = $"rejected: qualification timed out after {(int)timeout.TotalSeconds}s";
                return false;
            }

            if (process.ExitCode != 0)
            {
                var stderr = stderrTask.GetAwaiter().GetResult();
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit code 0x{process.ExitCode:X8}" : stderr.Trim();
                states[probe.Graph + "/" + label] = $"rejected: process exited with code 0x{process.ExitCode:X8}: {detail}";
                return false;
            }

            if (!File.Exists(resultPath))
            {
                states[probe.Graph + "/" + label] = "rejected: qualification result missing";
                return false;
            }

            EpQualificationResult? result;
            try
            {
                result = JsonSerializer.Deserialize<EpQualificationResult>(File.ReadAllText(resultPath));
            }
            catch (Exception ex)
            {
                states[probe.Graph + "/" + label] = $"rejected: corrupt qualification result: {ex.Message}";
                return false;
            }

            if (result is null)
            {
                states[probe.Graph + "/" + label] = "rejected: null qualification result";
                return false;
            }

            if (!result.Qualified)
            {
                states[probe.Graph + "/" + label] = $"rejected: {result.Reason}";
                return false;
            }

            // Gates validation on result (allow fixed kernel-launch overhead on tiny <200ms probes)
            double maxAllowedMs = result.CpuMedianMs < 200.0 ? Math.Max(result.CpuMedianMs * 0.95, result.CpuMedianMs + 50.0) : result.CpuMedianMs * 0.95;
            if (result.Cosine < 0.999 || result.EpMedianMs > maxAllowedMs)
            {
                states[probe.Graph + "/" + label] = "rejected: gate validation failed";
                return false;
            }

            // Session activation in parent
            InferenceSession? candidate = null;
            try
            {
                using var options = ModelProbe.AcceleratorOptions();
                options.EnableMemoryPattern = false;
                options.AppendExecutionProvider(OrtEnv.Instance(), new[] { device }, new Dictionary<string, string>());
                candidate = new InferenceSession(models.Graph(probe.Graph), options);

                lock (slot.Gate)
                {
                    if (stopping.IsCancellationRequested)
                    {
                        candidate.Dispose();
                        return false;
                    }
                    slot.Active = candidate;
                    lock (routeSnapshotLock)
                    {
                        slot.ActiveName = label;
                        slot.ActiveSignature = probe.Signature;
                        Interlocked.Increment(ref epoch);
                    }
                    candidate = null;
                    states[probe.Graph] = $"eligible {label} for observed input contract; cosine>=0.999; warm median CPU={result.CpuMedianMs:F3}ms EP={result.EpMedianMs:F3}ms";
                }
                return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
            {
                states[probe.Graph + "/" + label] = $"rejected: session activation failed: {error.GetType().Name}: {error.Message}";
                return false;
            }
            finally
            {
                candidate?.Dispose();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            states[probe.Graph + "/" + label] = $"rejected: {error.GetType().Name}: {error.Message} (0x{error.HResult:X8})";
            return false;
        }
        finally
        {
            try { JobObjectInterop.Close(jobHandle); } catch { }
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException error) { Console.Error.WriteLine("EP temp cleanup: " + error.Message); }
        }
    }

    private static double Median(InferenceSession session, Probe probe, RunOptions runOptions)
    {
        Execute(session, probe.Inputs, probe.Output, runOptions).Dispose(); // Both sides warm the same real input.
        var values = new double[3];
        for (var index = 0; index < values.Length; index++)
        {
            var watch = Stopwatch.StartNew();
            using var rawOut = Execute(session, probe.Inputs, probe.Output, runOptions);
            var output = new GraphResult(rawOut.Buffer, rawOut.Shape);
            if (!ValidResult(probe.Graph, output, probe.ExpectedRows) || !Equivalent(probe.Reference, output))
                throw new InvalidDataException("Repeated model agreement failed");
            values[index] = watch.Elapsed.TotalMilliseconds;
        }
        Array.Sort(values);
        return values[1];
    }

    internal static bool ValidResult(string graph, GraphResult result, int? expectedRows) =>
        ValidResult(graph, result.Values, result.Shape, expectedRows);

    internal static bool ValidResult(string graph, ReadOnlySpan<float> values, int[] shape, int? expectedRows)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (!float.IsFinite(values[i])) return false;
        }
        if (graph is "model_q4.onnx" or "model_text_s256.onnx" or "model_text_s256_npu_a16w8.onnx" or "model_text_b4_s128_npu_a16w8.onnx" or "model_text_d256_fp16.onnx" or "model_text_d256.onnx" or "model_text_q32.onnx" or "model_image_s144_fp16.onnx" or "model_image_s144.onnx" or "model_image_140.onnx" or "model_audio_10s_fp16.onnx" or "model_audio_10s.onnx")
        {
            int rows = expectedRows ?? 1;
            if (!shape.SequenceEqual(new[] { rows, 768 }) || values.Length != rows * 768)
                return false;
            for (int r = 0; r < rows; r++)
            {
                double normSq = 0;
                int offset = r * 768;
                for (int c = 0; c < 768; c++)
                {
                    double v = values[offset + c];
                    normSq += v * v;
                }
                if (Math.Abs(Math.Sqrt(normSq) - 1.0) > .05)
                    return false;
            }
            return true;
        }
        if (graph == "vision_trunk_140_npu_a16w8.onnx")
            return shape.SequenceEqual(new[] { 1, 1260, 768 }) && values.Length == 1260 * 768;
        return shape.Length == 2 && shape[0] > 0 && shape[1] == 512
            && (!expectedRows.HasValue || shape[0] == expectedRows.Value);
    }

    private void StampRoute(Slot slot, string name)
    {
        if (Volatile.Read(ref slot.LastRunName) == name) return;
        lock (routeSnapshotLock)
        {
            if (slot.LastRunName == name) return;
            Volatile.Write(ref slot.LastRunName, name);
            Interlocked.Increment(ref epoch);
        }
    }

    internal static string Signature(string graph, NamedOnnxValue[] inputs, int? rows)
    {
        bool isDynamic = InputSignature.IsDynamicGraph(graph) || graph is "model_text_d256.onnx" or "model_text_d256_fp16.onnx";
        var parts = inputs.Select(input =>
        {
            if (input.Value is Tensor<float> floatTensor)
                return input.Name + "=f:" + InputSignature.FormatDims(isDynamic, input.Name, floatTensor.Dimensions);
            if (input.Value is Tensor<long> longTensor)
                return input.Name + "=i:" + (graph is "model_text_d256.onnx" or "model_text_d256_fp16.onnx" ? "*,*" : InputSignature.FormatDims(isDynamic, input.Name, longTensor.Dimensions));
            if (input.Value is Tensor<int> intTensor)
                return input.Name + "=i32:" + InputSignature.FormatDims(isDynamic, input.Name, intTensor.Dimensions);
            if (input.Value is Tensor<bool> boolTensor)
                return input.Name + "=b:" + InputSignature.FormatDims(isDynamic, input.Name, boolTensor.Dimensions);
            throw new ArgumentException("unsupported graph input type");
        });
        return string.Join(";", parts) + ";expectedRows=" + InputSignature.FormatRows(isDynamic, rows);
    }

    private static bool Equivalent(GraphResult cpu, GraphResult other)
    {
        if (!cpu.Shape.SequenceEqual(other.Shape) || cpu.Values.Length == 0 || cpu.Values.Length != other.Values.Length) return false;
        double dot = 0, a = 0, b = 0, difference = 0;
        for (var i = 0; i < cpu.Values.Length; i++)
        {
            if (!float.IsFinite(cpu.Values[i]) || !float.IsFinite(other.Values[i])) return false;
            dot += (double)cpu.Values[i] * other.Values[i];
            a += (double)cpu.Values[i] * cpu.Values[i];
            b += (double)other.Values[i] * other.Values[i];
            var delta = (double)cpu.Values[i] - other.Values[i];
            difference += delta * delta;
        }
        return a == 0 || b == 0 ? cpu.Values.SequenceEqual(other.Values)
            : dot / Math.Sqrt(a * b) >= .999 && Math.Sqrt(difference / a) <= .01;
    }

    internal static bool HasComputePlacement(string trace, string name) =>
        EpPlacementPolicy.HasComputePlacement(trace, name);

    private static bool MatchesProvider(string traceProvider, string targetEp) =>
        EpPlacementPolicy.MatchesProvider(traceProvider, targetEp);

    private static NamedOnnxValue Clone(NamedOnnxValue value) => value.Value switch
    {
        Tensor<float> tensor when tensor.Length <= 8_000_000 => NamedOnnxValue.CreateFromTensor(value.Name, new DenseTensor<float>(tensor.ToArray(), tensor.Dimensions.ToArray())),
        Tensor<long> tensor when tensor.Length <= 8_000_000 => NamedOnnxValue.CreateFromTensor(value.Name, new DenseTensor<long>(tensor.ToArray(), tensor.Dimensions.ToArray())),
        Tensor<int> tensor when tensor.Length <= 8_000_000 => NamedOnnxValue.CreateFromTensor(value.Name, new DenseTensor<int>(tensor.ToArray(), tensor.Dimensions.ToArray())),
        Tensor<bool> tensor when tensor.Length <= 8_000_000 => NamedOnnxValue.CreateFromTensor(value.Name, new DenseTensor<bool>(tensor.ToArray(), tensor.Dimensions.ToArray())),
        _ => throw new ArgumentException("unsupported or oversized qualification sample tensor")
    };

    private static void DisposeIoBinding(Slot slot)
    {
        try { slot.IoBinding?.Dispose(); } catch { }
        slot.IoBinding = null;
        try { slot.IoRunOptions?.Dispose(); } catch { }
        slot.IoRunOptions = null;
    }

    private static long[] ToLongDims(ReadOnlySpan<int> dims) => dims.Length switch
    {
        1 => [dims[0]],
        2 => [dims[0], dims[1]],
        3 => [dims[0], dims[1], dims[2]],
        _ => Array.ConvertAll(dims.ToArray(), static d => (long)d)
    };

    private static int[] ToIntShape(long[] dims) => dims.Length switch
    {
        1 => [checked((int)dims[0])],
        2 => [checked((int)dims[0]), checked((int)dims[1])],
        3 => [checked((int)dims[0]), checked((int)dims[1]), checked((int)dims[2])],
        _ => Array.ConvertAll(dims, static d => checked((int)d))
    };

    private static PooledGraphResult ExecuteWithBinding(Slot slot, InferenceSession session, NamedOnnxValue[] inputs, string output, bool usePool = false)
    {
        OrtIoBinding? binding;
        try
        {
            binding = slot.IoBinding ??= session.CreateIoBinding();
        }
        catch (OnnxRuntimeException)
        {
            slot.IoBindingUnsupported = true;
            DisposeIoBinding(slot);
            return Execute(session, inputs, output, usePool: usePool);
        }

        var ownedOrtValues = new List<OrtValue>(inputs.Length);
        try
        {
            foreach (var input in inputs)
            {
                OrtValue ov = input.Value switch
                {
                    DenseTensor<long> lt => OrtValue.CreateTensorValueFromMemory(
                        OrtMemoryInfo.DefaultInstance,
                        lt.Buffer,
                        ToLongDims(lt.Dimensions)),
                    DenseTensor<float> ft => OrtValue.CreateTensorValueFromMemory(
                        OrtMemoryInfo.DefaultInstance,
                        ft.Buffer,
                        ToLongDims(ft.Dimensions)),
                    DenseTensor<bool> bt => OrtValue.CreateTensorValueFromMemory(
                        OrtMemoryInfo.DefaultInstance,
                        bt.Buffer,
                        ToLongDims(bt.Dimensions)),
                    DenseTensor<int> it => OrtValue.CreateTensorValueFromMemory(
                        OrtMemoryInfo.DefaultInstance,
                        it.Buffer,
                        ToLongDims(it.Dimensions)),
                    _ => throw new NotSupportedException($"Unsupported tensor type for OrtIoBinding: {input.Name}")
                };
                ownedOrtValues.Add(ov);
                binding.BindInput(input.Name, ov);
            }

            binding.BindOutputToDevice(output, OrtMemoryInfo.DefaultInstance);
            var runOptions = slot.IoRunOptions ??= new RunOptions();
            using var boundOutputs = session.RunWithBoundResults(runOptions, binding);
            var outVal = boundOutputs[0];
            var shape = ToIntShape(outVal.GetTensorTypeAndShape().Shape);
            var span = outVal.GetTensorDataAsSpan<float>();
            var buf = usePool ? ArrayPool<float>.Shared.Rent(span.Length) : new float[span.Length];
            span.CopyTo(buf);
            return new PooledGraphResult(buf, span.Length, shape, usePool);
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or NotSupportedException)
        {
            slot.IoBindingUnsupported = true;
            try { binding.ClearBoundInputs(); binding.ClearBoundOutputs(); } catch { }
            DisposeIoBinding(slot);
            return Execute(session, inputs, output, usePool: usePool);
        }
        finally
        {
            try { binding.ClearBoundInputs(); binding.ClearBoundOutputs(); } catch { }
            foreach (var ov in ownedOrtValues)
                ov.Dispose();
        }
    }

    private static PooledGraphResult Execute(InferenceSession session, NamedOnnxValue[] inputs, string output, RunOptions? options = null, bool usePool = false)
    {
        using var results = options is null ? session.Run(inputs, new[] { output }) : session.Run(inputs, new[] { output }, options);
        var tensor = results.Single().AsTensor<float>();
        int len = checked((int)tensor.Length);
        var shape = tensor.Dimensions.ToArray();
        if (!usePool) return new PooledGraphResult(tensor.ToArray(), len, shape, pooled: false);
        var buf = ArrayPool<float>.Shared.Rent(len);
        if (tensor is DenseTensor<float> dt)
            dt.Buffer.Span.CopyTo(buf);
        else
            tensor.ToArray().AsSpan().CopyTo(buf);
        return new PooledGraphResult(buf, len, shape, pooled: true);
    }

    internal int TrimIdleSessions(TimeSpan idleThreshold, bool preserveInteractiveText = false)
    {
        int evicted = 0;
        var now = DateTime.UtcNow;
        foreach (var (graph, slot) in slots)
        {
            // Keep primary text retrieval backbone hot during bursts; evict auxiliary CPU fast-lane or heavy multimodal graphs when idle
            if (graph is "model_text_d256_q4.onnx" or "model_q4.onnx" or "model_text_d256.onnx" && models.IsRyzenAI && IsRyzenFp16DynamicTextActive)
            {
                lock (slot.Gate)
                {
                    if (Volatile.Read(ref slot.CpuReady) != 0 && (now - slot.LastUsedUtc) >= idleThreshold)
                    {
                        Volatile.Write(ref slot.CpuReady, 0);
                        try { if (slot.Cpu.IsValueCreated) slot.Cpu.Value.Dispose(); } catch { }
                        slot.Cpu = new Lazy<InferenceSession>(slot.CpuFactory);
                        Interlocked.Exchange(ref slot.CpuWarmStarted, 0);
                        evicted++;
                    }
                }
                continue;
            }
            // Keep active primary retrieval text backbone hot for up to 5 minutes of inactivity, then evict and allow lazy ReInitFactory rebuild;
            // secondary lazy co-processor graphs (e.g. NPU B4x128 or standby GPU/NPU slots) evict after idleThreshold.
            string? primaryTextGraph = ryzenNpuTextActive
                ? "model_text_s256_npu_a16w8.onnx"
                : IsRyzenFp16DynamicTextActive
                    ? "model_text_d256_fp16.onnx"
                    : null;
            bool isPrimaryTextGraph = string.Equals(graph, primaryTextGraph, StringComparison.Ordinal)
                || (primaryTextGraph is null && slot.ReInitFactory is null
                    && graph is "model_text_s256.onnx" or "model_text_s256_npu_a16w8.onnx" or "model_text_d256_fp16.onnx" or "model_text_d256.onnx" or "model_text_q32.onnx" or "model_q4.onnx");
            if (isPrimaryTextGraph && idleThreshold > TimeSpan.Zero && (preserveInteractiveText || slot.ReInitFactory is null || (now - slot.LastUsedUtc) < TimeSpan.FromMinutes(10)))
                continue;
            lock (slot.Gate)
            {
                if (slot.Active is not null && slot.ReInitFactory is not null && (now - slot.LastUsedUtc) >= idleThreshold)
                {
                    DisposeIoBinding(slot);
                    try { slot.Active.Dispose(); } catch { }
                    slot.Active = null;
                    lock (routeSnapshotLock)
                        slot.ActiveSignature = null;
                    slot.Initializer = slot.ReInitFactory;
                    Interlocked.Exchange(ref slot.ActiveWarmStarted, 0);
                    evicted++;
                }
            }
        }
        if (evicted > 0)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: false, compacting: true);
            if (OperatingSystem.IsWindows())
            {
                using var self = Process.GetCurrentProcess();
                if (self.WorkingSet64 > 512L * 1024 * 1024)
                    JobObjectInterop.TryTrimWorkingSet();
            }
        }
        return evicted;
    }

    private static readonly HashSet<string> TrustedCatalogOrgs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft Corporation",
        "Advanced Micro Devices",
        "Advanced Micro Devices, Inc.",
        "AMD (Advanced Micro Devices, Inc.)",
        "Intel Corporation",
        "NVIDIA Corporation",
        "Qualcomm Technologies, Inc.",
        "Qualcomm Incorporated"
    };

    internal static bool TryVerifyCatalogLibrarySignature(string rawPath, out string verifiedPath, out string? untrustedReason, out bool accessDenied)
    {
        verifiedPath = string.Empty;
        untrustedReason = null;
        accessDenied = false;

        if (!OperatingSystem.IsWindows())
        {
            untrustedReason = "unsupported OS";
            return false;
        }
        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath) || rawPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            untrustedReason = "relative or UNC path forbidden";
            return false;
        }

        string full = Path.GetFullPath(rawPath);
        try
        {
            var current = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (!string.IsNullOrEmpty(current))
            {
                if ((File.Exists(current) || Directory.Exists(current))
                    && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                {
                    untrustedReason = $"reparse point in path '{current}'";
                    return false;
                }
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                    break;
                current = parent;
            }
            if (!File.Exists(full))
            {
                untrustedReason = "library file not found";
                return false;
            }
            using (File.OpenRead(full)) { }
        }
        catch (UnauthorizedAccessException)
        {
            accessDenied = true;
            return false;
        }
        catch (Exception ex)
        {
            untrustedReason = ex.Message;
            return false;
        }

        var info = new CatalogTrustFile { Size = (uint)Marshal.SizeOf<CatalogTrustFile>(), Path = full };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<CatalogTrustFile>());
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var data = new CatalogTrustData { Size = (uint)Marshal.SizeOf<CatalogTrustData>(), UI = 2, Union = 1, File = ptr, Action = 1, Flags = 0x1010 };
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            int verify = CatalogWinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (verify == unchecked((int)0x80070005))
            {
                accessDenied = true;
                return false;
            }
            if (verify != 0)
            {
                untrustedReason = $"WinVerifyTrust failed (0x{verify:X8})";
                return false;
            }

            try
            {
#pragma warning disable SYSLIB0057
                using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(full));
#pragma warning restore SYSLIB0057
                bool trusted = false;
                foreach (var rdn in signer.SubjectName.EnumerateRelativeDistinguishedNames())
                {
                    if (rdn.HasMultipleElements) continue;
                    var oid = rdn.GetSingleElementType().Value;
                    var val = rdn.GetSingleElementValue()?.Trim();
                    if (string.IsNullOrEmpty(val)) continue;
                    if (string.Equals(oid, "2.5.4.10", StringComparison.Ordinal) && TrustedCatalogOrgs.Contains(val))
                    {
                        trusted = true;
                        break;
                    }
                    if (string.Equals(oid, "2.5.4.3", StringComparison.Ordinal) && string.Equals(val, "Microsoft Windows", StringComparison.OrdinalIgnoreCase))
                    {
                        trusted = true;
                        break;
                    }
                }
                if (!trusted)
                {
                    untrustedReason = $"untrusted publisher '{signer.Subject}'";
                    return false;
                }
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                return false;
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidOperationException)
            {
                untrustedReason = $"certificate read failed ({ex.Message})";
                return false;
            }

            verifiedPath = full;
            return true;
        }
        finally
        {
            data.Action = 2;
            CatalogWinVerifyTrust(new IntPtr(-1), ref action, ref data);
            Marshal.DestroyStructure<CatalogTrustFile>(ptr);
            Marshal.FreeHGlobal(ptr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogTrustFile
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.LPWStr)]
        internal string Path;
        internal IntPtr Handle, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CatalogTrustData
    {
        internal uint Size;
        internal IntPtr Callback, Sip;
        internal uint UI, Revocation, Union;
        internal IntPtr File;
        internal uint Action;
        internal IntPtr State, Url;
        internal uint Flags, Context;
        internal IntPtr SignatureSettings;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", EntryPoint = "WinVerifyTrust", ExactSpelling = true, PreserveSig = true)]
    private static extern int CatalogWinVerifyTrust(IntPtr window, ref Guid action, ref CatalogTrustData data);

    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        idleEvictionTimer.Dispose();
        stopping.Cancel();
        probes.CompleteAdding();
        // Join before disposing sessions/model read locks; parent process timeout is the hard stop for a stuck native EP.
        background.GetAwaiter().GetResult();
        foreach (var slot in slots.Values)
        {
            lock (slot.Gate)
            {
                Volatile.Write(ref slot.CpuReady, 0);
                DisposeIoBinding(slot);
                slot.Active?.Dispose();
                if (slot.Cpu.IsValueCreated) slot.Cpu.Value.Dispose();
            }
        }
        probes.Dispose();
        stopping.Dispose();
    }
}

internal static class JobObjectInterop
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    internal static void EnsureKillOnCloseJob(ref IntPtr jobHandle)
    {
        if (jobHandle != IntPtr.Zero) return;
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return;
        if (!SetJobKillOnClose(handle, enabled: true))
        {
            CloseHandle(handle);
            return;
        }
        if (Interlocked.CompareExchange(ref jobHandle, handle, IntPtr.Zero) != IntPtr.Zero)
            CloseHandle(handle);
    }

    internal static void DetachAndCloseJob(ref IntPtr jobHandle)
    {
        var handle = Interlocked.Exchange(ref jobHandle, IntPtr.Zero);
        if (handle == IntPtr.Zero) return;
        SetJobKillOnClose(handle, enabled: false);
        CloseHandle(handle);
    }

    internal static IntPtr TryCreateKillOnCloseJob()
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return IntPtr.Zero;
        if (!SetJobKillOnClose(handle, enabled: true))
        {
            CloseHandle(handle);
            return IntPtr.Zero;
        }
        return handle;
    }

    internal static bool AssignProcess(IntPtr jobHandle, IntPtr processHandle) =>
        jobHandle != IntPtr.Zero && AssignProcessToJobObject(jobHandle, processHandle);

    internal static void Close(IntPtr jobHandle)
    {
        if (jobHandle != IntPtr.Zero) CloseHandle(jobHandle);
    }

    private static bool SetJobKillOnClose(IntPtr jobHandle, bool enabled)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = enabled ? JobObjectLimitKillOnJobClose : 0u;
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            return SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

    internal static void TryTrimWorkingSet()
    {
        try { _ = SetProcessWorkingSetSizeEx(Process.GetCurrentProcess().Handle, (nint)(-1), (nint)(-1), 0); }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryLimit, PeakJobMemoryLimit;
    }
}

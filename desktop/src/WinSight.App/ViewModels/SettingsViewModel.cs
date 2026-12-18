using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using WinSight.App.Services;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.ViewModels;

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly IDesktopBackend backend;
    private readonly HotkeyService? hotkeyService;
    private readonly SemaphoreSlim saveGate = new(1, 1);
    private AppSettings settings;

    private string hotkey = "Control+Shift+Space";
    private bool backgroundIndexingEnabled;
    private bool indexHoursOn;
    private int indexHoursStart = 60;
    private int indexHoursEnd = 420;
    private bool processorOnly = true;
    private string trayClick = "panel";
    private string theme = "Default";
    private string codeEditor = "default";
    private bool openAtLogin;
    private string updateFeedUrl = "";
    private string accelerator = "auto";
    private bool installExecutionProviders = true;
    private bool generatePageImages;
    private bool enableMcpServer;
    private bool allowBatteryNpuQuietBackfill;
    private bool hasHotkeyConflict;
    private string? hotkeyConflictMessage;
    private string statusMessage = string.Empty;

    private bool backgroundIndexingTouched;
    private long backgroundEditRevision;

    public string Hotkey
    {
        get => hotkey;
        set => SetProperty(ref hotkey, value);
    }

    public bool BackgroundIndexingEnabled
    {
        get => backgroundIndexingEnabled;
        set
        {
            if (SetProperty(ref backgroundIndexingEnabled, value))
            {
                backgroundIndexingTouched = true;
                backgroundEditRevision++;
            }
        }
    }

    public bool IndexHoursOn
    {
        get => indexHoursOn;
        set => SetProperty(ref indexHoursOn, value);
    }

    public int IndexHoursStart
    {
        get => indexHoursStart;
        set => SetProperty(ref indexHoursStart, Math.Clamp(value, 0, 1439));
    }

    public int IndexHoursEnd
    {
        get => indexHoursEnd;
        set => SetProperty(ref indexHoursEnd, Math.Clamp(value, 0, 1439));
    }

    public string IndexHoursStartFormatted => $"{IndexHoursStart / 60:D2}:{IndexHoursStart % 60:D2}";
    public string IndexHoursEndFormatted => $"{IndexHoursEnd / 60:D2}:{IndexHoursEnd % 60:D2}";

    public bool ProcessorOnly
    {
        get => processorOnly;
        set => SetProperty(ref processorOnly, value);
    }

    public string TrayClick
    {
        get => trayClick;
        set => SetProperty(ref trayClick, value);
    }

    public string Theme
    {
        get => theme;
        set => SetProperty(ref theme, value);
    }

    public string CodeEditor
    {
        get => codeEditor;
        set => SetProperty(ref codeEditor, value);
    }

    public bool OpenAtLogin
    {
        get => openAtLogin;
        set => SetProperty(ref openAtLogin, value);
    }

    public string UpdateFeedUrl
    {
        get => updateFeedUrl;
        set => SetProperty(ref updateFeedUrl, value ?? "");
    }

    public string Accelerator
    {
        get => accelerator;
        set => SetProperty(ref accelerator, value);
    }

    public bool InstallExecutionProviders
    {
        get => installExecutionProviders;
        set => SetProperty(ref installExecutionProviders, value);
    }

    public bool GeneratePageImages
    {
        get => generatePageImages;
        set => SetProperty(ref generatePageImages, value);
    }

    public bool EnableMcpServer
    {
        get => enableMcpServer;
        set => SetProperty(ref enableMcpServer, value);
    }

    public bool AllowBatteryNpuQuietBackfill
    {
        get => allowBatteryNpuQuietBackfill;
        set => SetProperty(ref allowBatteryNpuQuietBackfill, value);
    }

    public bool HasHotkeyConflict
    {
        get => hasHotkeyConflict;
        set => SetProperty(ref hasHotkeyConflict, value);
    }

    public string? HotkeyConflictMessage
    {
        get => hotkeyConflictMessage;
        set => SetProperty(ref hotkeyConflictMessage, value);
    }

    public string StatusMessage
    {
        get => statusMessage;
        private set
        {
            if (SetProperty(ref statusMessage, value))
                OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(statusMessage);

    public SettingsViewModel(IDesktopBackend backend, AppSettings? initialSettings = null, HotkeyService? hotkeyService = null)
    {
        this.backend = backend;
        this.hotkeyService = hotkeyService;
        this.settings = initialSettings ?? new AppSettings();
        LoadFromSettings(this.settings);
    }

    public async Task InitializeAsync()
    {
        try
        {
            settings = await backend.LoadSettingsAsync();
            LoadFromSettings(settings);
            backgroundIndexingTouched = false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取设置失败：{ex.Message}";
        }
    }

    private void LoadFromSettings(AppSettings s)
    {
        hotkey = s.Hotkey;
        backgroundIndexingEnabled = s.BackgroundIndexingEnabled;
        indexHoursOn = s.IndexHoursOn;
        indexHoursStart = s.IndexHours.Start;
        indexHoursEnd = s.IndexHours.End;
        processorOnly = s.ProcessorOnly;
        trayClick = s.TrayClick;
        theme = s.Theme;
        codeEditor = s.CodeEditor;
        openAtLogin = s.OpenAtLogin;
        updateFeedUrl = s.UpdateFeedUrl ?? "";
        accelerator = s.Accelerator;
        installExecutionProviders = s.InstallExecutionProviders;
        generatePageImages = s.GeneratePageImages;
        enableMcpServer = s.EnableMcpServer;
        allowBatteryNpuQuietBackfill = s.AllowBatteryNpuQuietBackfill;

        OnPropertyChanged(nameof(Hotkey));
        OnPropertyChanged(nameof(BackgroundIndexingEnabled));
        OnPropertyChanged(nameof(IndexHoursOn));
        OnPropertyChanged(nameof(IndexHoursStart));
        OnPropertyChanged(nameof(IndexHoursEnd));
        OnPropertyChanged(nameof(IndexHoursStartFormatted));
        OnPropertyChanged(nameof(IndexHoursEndFormatted));
        OnPropertyChanged(nameof(ProcessorOnly));
        OnPropertyChanged(nameof(TrayClick));
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(CodeEditor));
        OnPropertyChanged(nameof(OpenAtLogin));
        OnPropertyChanged(nameof(UpdateFeedUrl));
        OnPropertyChanged(nameof(Accelerator));
        OnPropertyChanged(nameof(InstallExecutionProviders));
        OnPropertyChanged(nameof(GeneratePageImages));
        OnPropertyChanged(nameof(EnableMcpServer));
        OnPropertyChanged(nameof(AllowBatteryNpuQuietBackfill));
    }

    public async Task<bool> SaveAsync()
    {
        var input = new
        {
            Hotkey = hotkey,
            BackgroundIndexing = backgroundIndexingEnabled,
            BackgroundTouched = backgroundIndexingTouched,
            BackgroundRevision = backgroundEditRevision,
            HoursOn = indexHoursOn,
            HoursStart = indexHoursStart,
            HoursEnd = indexHoursEnd,
            ProcessorOnly = processorOnly,
            TrayClick = trayClick,
            Theme = theme,
            CodeEditor = codeEditor,
            OpenAtLogin = openAtLogin,
            UpdateFeedUrl = updateFeedUrl,
            Accelerator = accelerator,
            InstallExecutionProviders = installExecutionProviders,
            GeneratePageImages = generatePageImages,
            EnableMcpServer = enableMcpServer,
            AllowBatteryNpuQuietBackfill = allowBatteryNpuQuietBackfill
        };
        await saveGate.WaitAsync();
        string? previousHotkey = null;
        long appliedRevision = -1;
        bool bindingApplied = false;
        void ResetRequestedHotkey()
        {
            if (hotkeyService != null && hotkey == input.Hotkey) Hotkey = hotkeyService.CurrentHotkey;
        }
        void ReadHotkeyStatus()
        {
            if (hotkeyService == null) return;
            HasHotkeyConflict = hotkeyService.HasConflict;
            HotkeyConflictMessage = hotkeyService.ConflictMessage;
        }
        try
        {
            try { HotkeyService.ParseHotkey(input.Hotkey); }
            catch (ArgumentException error)
            {
                HasHotkeyConflict = true;
                HotkeyConflictMessage = error.Message;
                StatusMessage = "快捷键格式无效：" + error.Message;
                ResetRequestedHotkey();
                return false;
            }
            // Merge preferences into a fresh grant/revision snapshot, never stale page state.
            var latest = await backend.LoadSettingsAsync();
            if (hotkeyService != null)
            {
                previousHotkey = hotkeyService.CurrentHotkey;
                if (!hotkeyService.ApplyHotkey(input.Hotkey))
                {
                    ReadHotkeyStatus();
                    StatusMessage = hotkeyService.ConflictMessage ?? "快捷键注册冲突。";
                    ResetRequestedHotkey();
                    return false;
                }
                bindingApplied = true;
                appliedRevision = hotkeyService.BindingRevision;
                ReadHotkeyStatus();
            }
            if (latest.Folders.Count == 0 && latest.CodeFolders.Count == 0)
            {
                latest.BackgroundIndexingEnabled = false;
                latest.SetUp = false;
            }
            else if (input.BackgroundTouched) latest.BackgroundIndexingEnabled = input.BackgroundIndexing;

            latest.Hotkey = input.Hotkey;
            latest.IndexHoursOn = input.HoursOn;
            latest.IndexHours.Start = input.HoursStart;
            latest.IndexHours.End = input.HoursEnd;
            latest.ProcessorOnly = input.ProcessorOnly;
            latest.TrayClick = input.TrayClick;
            latest.Theme = input.Theme;
            latest.CodeEditor = input.CodeEditor;
            latest.OpenAtLogin = input.OpenAtLogin;
            latest.UpdateFeedUrl = string.IsNullOrWhiteSpace(input.UpdateFeedUrl) ? null : input.UpdateFeedUrl.Trim();
            latest.Accelerator = input.Accelerator;
            latest.InstallExecutionProviders = input.InstallExecutionProviders;
            latest.GeneratePageImages = input.GeneratePageImages;
            latest.EnableMcpServer = input.EnableMcpServer;
            latest.AllowBatteryNpuQuietBackfill = input.AllowBatteryNpuQuietBackfill;
            await backend.SaveSettingsAsync(latest);
            settings = latest;
            if (backgroundEditRevision == input.BackgroundRevision) backgroundIndexingTouched = false;
            StatusMessage = "设置已自动保存。";
            return true;
        }
        catch (Exception error)
        {
            StatusMessage = error is InvalidOperationException && error.Message.Contains("revision conflict", StringComparison.OrdinalIgnoreCase)
                ? "设置存在并发更新冲突：" + error.Message
                : "保存失败：" + error.Message;
            if (bindingApplied && hotkeyService != null && previousHotkey != null)
            {
                // Keep exact rollback tokens expected by DesktopPolicy tests ("newer" / "closed").
                try
                {
                    if (hotkeyService.BindingRevision != appliedRevision) StatusMessage += " A newer hotkey binding was preserved.";
                    else if (!hotkeyService.ApplyHotkey(previousHotkey)) StatusMessage += " The previous hotkey could not be restored.";
                }
                catch (ObjectDisposedException) { StatusMessage += " The hotkey service closed before rollback."; }
                ReadHotkeyStatus();
            }
            ResetRequestedHotkey();
            return false;
        }
        finally { saveGate.Release(); }
    }

    public string AppVersion
    {
        get
        {
            var assembly = typeof(SettingsViewModel).Assembly;
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return string.IsNullOrWhiteSpace(informational)
                ? assembly.GetName().Version?.ToString() ?? "unknown"
                : informational;
        }
    }

    public async Task<string?> GetResourceDiagnosticsJsonAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var diag = await backend.GetResourceDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
            if (diag is null) return null;
            return JsonSerializer.Serialize(diag, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public string RepositoryUrl => "https://github.com/shawnshi/WinSight";

    // Retained for DesktopPolicy tests and shared NPU qualification formatting in StorageModelViewModel.
    private string npuSummary = "尚未执行硬件探查。";
    private IReadOnlyList<string> npuDevices = Array.Empty<string>();
    private string npuQualification = "首次加载模型后将记录路由详情。";
    private bool npuBusy;
    public string NpuSummary => npuSummary;
    public IReadOnlyList<string> NpuDevices => npuDevices;
    public string NpuQualification => npuQualification;
    public bool NpuBusy
    {
        get => npuBusy;
        private set { if (SetProperty(ref npuBusy, value)) OnPropertyChanged(nameof(CanProbeNpu)); }
    }
    public bool CanProbeNpu => !npuBusy;

    public async Task ProbeNpuAsync()
    {
        if (npuBusy) return;
        NpuBusy = true;
        npuSummary = "正在检测本机硬件加速支持…";
        OnPropertyChanged(nameof(NpuSummary));
        try
        {
            var probe = await backend.ProbeWinMlAsync();
            if (probe is null || probe.Error is { Length: > 0 })
            {
                npuSummary = "硬件加速探针暂不可用：" + (probe?.Error ?? "无可用后台服务");
                npuDevices = Array.Empty<string>();
            }
            else
            {
                var accelerated = probe.Devices.Count(d => !string.Equals(d.Type, "CPU", StringComparison.OrdinalIgnoreCase));
                npuSummary = $"ORT {probe.OrtVersion}; {probe.Devices.Count} device(s), {accelerated} accelerated; this host never downloads providers.";
                npuDevices = probe.Devices.Select(d => $"{d.Ep} · {d.Type} · device {d.DeviceId} · vendor {d.VendorId}").ToArray();
            }
            OnPropertyChanged(nameof(NpuSummary));
            OnPropertyChanged(nameof(NpuDevices));
            npuQualification = await DescribeNpuQualificationAsync();
            OnPropertyChanged(nameof(NpuQualification));
        }
        finally
        {
            NpuBusy = false;
        }
    }

    private async Task<string> DescribeNpuQualificationAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var info = await backend.GetEmbeddingInfoAsync(cts.Token);
            return FormatQualificationSummary(info.BackendStatus);
        }
        catch (OperationCanceledException)
        {
            return "推理宿主当前正忙于后台任务，未能及时返回路由状态，请稍后重试。";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or TimeoutException)
        {
            return "暂无法获取路由状态：" + error.GetType().Name + "。";
        }
    }

    internal static string FormatQualificationSummary(string? rawStatus)
    {
        if (string.IsNullOrWhiteSpace(rawStatus))
            return "No qualification text has been recorded yet; it appears after the NPU host loads a model.";

        if (!rawStatus.TrimStart().StartsWith('{'))
            return rawStatus;

        try
        {
            using var doc = JsonDocument.Parse(rawStatus);
            var root = doc.RootElement;
            var lines = new List<string>();

            if (root.TryGetProperty("graphs", out var graphs) && graphs.ValueKind == JsonValueKind.Array)
            {
                var graphEntries = new Dictionary<string, string>(StringComparer.Ordinal);
                var graphOrder = new List<string>();
                foreach (var item in graphs.EnumerateArray())
                {
                    var graphName = item.TryGetProperty("graph", out var g) ? g.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(graphName) || graphName is "model_text_s256.onnx" or "vision_pre_140.onnx" or "vision_post_140.onnx")
                        continue;

                    var eligible = item.TryGetProperty("eligible_candidate", out var ec) ? ec.GetString() ?? "" : "";
                    var lastExec = item.TryGetProperty("last_execution", out var le) ? le.GetString() ?? "" : "";
                    var route = !string.IsNullOrWhiteSpace(lastExec) && !string.Equals(lastExec, "CPUExecutionProvider", StringComparison.OrdinalIgnoreCase)
                        ? lastExec
                        : (!string.IsNullOrWhiteSpace(eligible) ? eligible : lastExec);
                    if (!string.IsNullOrWhiteSpace(route))
                    {
                        graphEntries[graphName] = route;
                        graphOrder.Add(graphName);
                    }
                }

                bool npuTextActive = graphEntries.TryGetValue("model_text_s256_npu_a16w8.onnx", out var npuTextRoute)
                    && npuTextRoute.Contains("VitisAI", StringComparison.OrdinalIgnoreCase);
                bool npuVisionActive = graphEntries.TryGetValue("vision_trunk_140_npu_a16w8.onnx", out var npuVisRoute)
                    && npuVisRoute.Contains("VitisAI", StringComparison.OrdinalIgnoreCase);

                foreach (var graphName in graphOrder)
                {
                    if (npuTextActive && graphName == "model_text_d256.onnx") continue;
                    if (!npuTextActive && graphName == "model_text_s256_npu_a16w8.onnx") continue;
                    if (npuVisionActive && graphName == "vision_encoder_static_140.onnx") continue;
                    if (!npuVisionActive && graphName == "vision_trunk_140_npu_a16w8.onnx") continue;

                    var label = graphName switch
                    {
                        "model_text_d256.onnx" => "文本主干",
                        "model_text_s256_npu_a16w8.onnx" => "文本主干 (NPU)",
                        "vision_encoder_static_140.onnx" => "视觉编码",
                        "vision_trunk_140_npu_a16w8.onnx" => "视觉主干 (NPU)",
                        "model_image_s144.onnx" => "图像融合",
                        "audio_encoder_10s.onnx" => "音频编码",
                        "model_audio_10s.onnx" => "音频融合",
                        _ => graphName
                    };
                    lines.Add($"{label} ({graphName}): {graphEntries[graphName]}");
                }
            }

            if (root.TryGetProperty("providers", out var providers) && providers.ValueKind == JsonValueKind.Array)
            {
                foreach (var prov in providers.EnumerateArray())
                {
                    var name = prov.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (name is not ("ryzenai_npu_gate" or "eg2_text_s256_npu")) continue;
                    var state = prov.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(state))
                        lines.Add(name == "ryzenai_npu_gate" ? $"NPU 门禁说明: {state}" : $"文本 NPU 说明: {state}");
                }
            }

            return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : rawStatus;
        }
        catch (JsonException)
        {
            return rawStatus;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value)) return false;
        storage = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

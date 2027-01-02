using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;

int passed = 0, failed = 0;
async Task Test(string name, Func<Task> action)
{
    try { await action(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error); }
}
void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

await Test("WS-05 strict hotkey grammar rejects fallback Space and accepts case-insensitive named keys", () =>
{
    foreach (var invalid in new[] { "", "garbage", "Ctrl", "Ctrl+garbage", "Space", "A", "Ctrl++A", "+Ctrl+A", "Ctrl+A+B", "Ctrl+Ctrl+A", "Ctrl+F25" })
    {
        bool rejected = false;
        try { HotkeyService.ParseHotkey(invalid); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "Accepted invalid hotkey: " + invalid);
    }
    Check(HotkeyService.ParseHotkey("ctrl+alt+f12") == HotkeyService.ParseHotkey("CTRL+ALT+F12"), "Function key casing changed the chord.");
    Check(HotkeyService.ParseHotkey(" Control + Shift + Space ") == (6u, 32u), "Valid Space chord changed.");
    Check(HotkeyService.ParseHotkey("Win+Alt+0") == (9u, 48u), "Valid digit chord changed.");
    return Task.CompletedTask;
});
await Test("WS-05 conflict and invalid input leave the existing registration and text intact", () =>
{
    var registrar = new Registrar();
    using var service = new HotkeyService("Ctrl+Shift+A", registrar.Register, registrar.Unregister, () => 1409);
    var original = registrar.Bindings.Single();
    int calls = registrar.RegisterCalls;
    Check(!service.ApplyHotkey("garbage") && registrar.RegisterCalls == calls, "Invalid input reached native registration.");
    Check(registrar.Bindings.Single().Equals(original), "Invalid input removed the existing binding.");
    registrar.RejectKey = (uint)'B';
    Check(!service.ApplyHotkey("Ctrl+Shift+B"), "Injected conflict was hidden.");
    Check(service.CurrentHotkey == "Ctrl+Shift+A" && registrar.Bindings.Single().Equals(original), "Conflict removed the working binding or changed its text.");
    Check(service.HasConflict && service.ConflictMessage?.Contains("preserved") == true, "Conflict was not exposed.");
    registrar.RejectKey = null;
    Check(service.ApplyHotkey("Ctrl+Shift+C") && registrar.Bindings.Count == 1, "Successful replacement leaked the old registration.");
    Check(registrar.Bindings.Single().Value.Key == 'C' && registrar.SuccessfulReplacementsWereAtomic, "Old chord was released before the replacement existed.");
    return Task.CompletedTask;
});
await Test("WS-05 release failure rolls back the spare registration; hold/resume and dispose release owned IDs", () =>
{
    var registrar = new Registrar();
    var service = new HotkeyService("Ctrl+Alt+A", registrar.Register, registrar.Unregister, () => 5);
    int originalId = registrar.Bindings.Single().Key;
    registrar.RejectUnregister = originalId;
    Check(!service.ApplyHotkey("Ctrl+Alt+B"), "Injected old-binding release failure was hidden.");
    Check(registrar.Bindings.Count == 1 && registrar.Bindings.Single().Value.Key == 'A', "Replacement was not rolled back.");
    registrar.RejectUnregister = null;
    service.HoldHotkey(true);
    Check(registrar.Bindings.Count == 0, "Focused hotkey editor retained a global binding.");
    Check(service.ApplyHotkey("Ctrl+Alt+f24") && registrar.Bindings.Count == 0, "Held binding registered before resume.");
    service.HoldHotkey(false);
    Check(registrar.Bindings.Count == 1 && registrar.Bindings.Single().Value.Key == 0x87, "Held chord was not restored.");
    service.Dispose(); service.Dispose();
    Check(registrar.Bindings.Count == 0, "Dispose leaked an owned registration.");
    return Task.CompletedTask;
});
await Test("WS-05 invalid settings never persist; power preference survives the settings merge", async () =>
{
    var backend = new SettingsBackend();
    var vm = new SettingsViewModel(backend);
    await vm.InitializeAsync();
    vm.Hotkey = "garbage";
    Check(!await vm.SaveAsync() && backend.Saves == 0, "Settings accepted an invalid hotkey.");
    vm.Hotkey = "Ctrl+Alt+f12";
    vm.ProcessorOnly = true;
    Check(await vm.SaveAsync() && backend.Saves == 1 && backend.Settings.ProcessorOnly, "Valid desktop policies were not persisted.");
    Check(backend.Settings.Folders.SequenceEqual(new[] { "C:/authorized" }), "Preference save replaced authorization roots.");
});
await Test("WS-R02 ordinary Save validates registration before committing any preferences", async () =>
{
    var registrar = new Registrar();
    using var service = new HotkeyService("Ctrl+Shift+A", registrar.Register, registrar.Unregister, () => 1409);
    var backend = new SettingsBackend();
    backend.Settings.Hotkey = "Ctrl+Shift+A";
    var vm = new SettingsViewModel(backend, hotkeyService: service);
    await vm.InitializeAsync();
    registrar.RejectKey = (uint)'B';
    vm.Hotkey = "Ctrl+Shift+B"; vm.Theme = "Dark";
    Check(!await vm.SaveAsync() && backend.Saves == 0, "Ordinary Save persisted an unregistered/conflicting chord.");
    Check(backend.Settings.Hotkey == "Ctrl+Shift+A" && backend.Settings.Theme == "Default" && service.CurrentHotkey == "Ctrl+Shift+A",
        "Rejected ordinary Save changed committed preferences or the live binding.");
    registrar.RejectKey = null; vm.Hotkey = "Ctrl+Shift+C";
    Check(await vm.SaveAsync() && backend.Settings.Hotkey == service.CurrentHotkey && service.CurrentHotkey == "Ctrl+Shift+C",
        "Ordinary Save did not activate and persist the same chord.");
});
await Test("WS-R03 queued saves serialize; an older failure cannot undo the newer successful chord", async () =>
{
    var registrar = new Registrar();
    using var service = new HotkeyService("Ctrl+Shift+A", registrar.Register, registrar.Unregister, () => 1409);
    var backend = new SettingsBackend(); backend.Settings.Hotkey = "Ctrl+Shift+A";
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.BeforeSave = async _ =>
    {
        if (backend.Saves == 1) { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(5)); throw new IOException("synthetic save failure"); }
    };
    var vm = new SettingsViewModel(backend, hotkeyService: service); await vm.InitializeAsync();
    vm.Hotkey = "Ctrl+Shift+B"; var older = vm.SaveAsync();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    vm.Hotkey = "Ctrl+Shift+C"; var newer = vm.SaveAsync();
    Check(backend.Saves == 1 && service.CurrentHotkey == "Ctrl+Shift+B", "A queued save bypassed serialization.");
    release.TrySetResult();
    Check(!await older && await newer, "Injected failure/newer success was not reported accurately.");
    Check(service.CurrentHotkey == "Ctrl+Shift+C" && backend.Settings.Hotkey == "Ctrl+Shift+C" &&
        vm.Hotkey == "Ctrl+Shift+C" && registrar.Bindings.Count == 1, "Older rollback overwrote the newer binding or its persisted value.");
});
await Test("WS-R03 rollback does not overwrite a newer binding owned outside the pending save", async () =>
{
    var registrar = new Registrar();
    using var service = new HotkeyService("Ctrl+Shift+A", registrar.Register, registrar.Unregister, () => 1409);
    var backend = new SettingsBackend(); backend.Settings.Hotkey = "Ctrl+Shift+A";
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.BeforeSave = async _ => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(5)); throw new IOException("synthetic late failure"); };
    var vm = new SettingsViewModel(backend, hotkeyService: service); await vm.InitializeAsync();
    vm.Hotkey = "Ctrl+Shift+B"; var pending = vm.SaveAsync();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(service.ApplyHotkey("Ctrl+Shift+C"), "Newer owner could not update the binding.");
    release.TrySetResult();
    Check(!await pending && service.CurrentHotkey == "Ctrl+Shift+C" && registrar.Bindings.Count == 1 &&
        backend.Settings.Hotkey == "Ctrl+Shift+A" && vm.StatusMessage.Contains("newer"), "Failed save silently rolled back a newer owner.");
});
await Test("WS-R03 closing the registrar during a failed save is reported without an escaping rollback exception", async () =>
{
    var registrar = new Registrar();
    using var service = new HotkeyService("Ctrl+Shift+A", registrar.Register, registrar.Unregister, () => 1409);
    var backend = new SettingsBackend(); backend.Settings.Hotkey = "Ctrl+Shift+A";
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    backend.BeforeSave = async _ => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(5)); throw new IOException("synthetic closed save"); };
    var vm = new SettingsViewModel(backend, hotkeyService: service); await vm.InitializeAsync();
    vm.Hotkey = "Ctrl+Shift+B"; var pending = vm.SaveAsync();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); service.Dispose(); release.TrySetResult();
    Check(!await pending && vm.StatusMessage.Contains("closed") && registrar.Bindings.Count == 0, "Disposed rollback escaped or retained a binding.");
});
await Test("OPS-AUTOSTART launch flag is parsed and an ordinary launch is not quiet", () =>
{
    var data = Path.Combine(Path.GetTempPath(), "winsight-parser");
    Check(CommandLineParser.TryParse(["--autostart", "--data-dir", data], out var dir, out var smoke, out var toggle, out var autostart, out var error) && autostart && !smoke && !toggle && dir == data && error is null, "--autostart with a data directory must parse.");
    Check(CommandLineParser.TryParse([], out _, out _, out _, out var quiet, out _) && !quiet, "A launch without the flag must show the window.");
    Check(CommandLineParser.TryParse(["--AUTOSTART"], out _, out _, out _, out var upper, out _) && upper, "The flag is case-insensitive like the others.");
    Check(CommandLineParser.TryParse(["--autostart", "--toggle"], out _, out _, out var both, out var withToggle, out _) && both && withToggle, "Flags combine.");
    Check(!CommandLineParser.TryParse(["--autostart=1"], out _, out _, out _, out _, out var bad) && bad!.StartsWith("Unknown argument", StringComparison.Ordinal), "Unknown spellings stay rejected.");
    Check(CommandLineParser.TryParse([], out _, out _, out _, out var legacy) is false || legacy is null, "The five-argument overload still works.");
    Check(CommandLineParser.DefaultDataDirectory == WinSightPaths.ResolveDefaultDataDirectory(), "Default data directory mismatch.");
    return Task.CompletedTask;
});
await Test("WS-SETTINGS save roundtrips accelerator, theme, trayClick and codeEditor", async () =>
{
    var backend = new SettingsBackend();
    var vm = new SettingsViewModel(backend);
    await vm.InitializeAsync();
    vm.Theme = "Dark";
    vm.Accelerator = "gpu";
    vm.TrayClick = "window";
    vm.CodeEditor = "vscode";
    var saved = await vm.SaveAsync();
    Check(saved, "SaveAsync failed: " + vm.StatusMessage);
    Check(backend.Settings.Theme == "Dark", "Theme did not persist.");
    Check(backend.Settings.Accelerator == "gpu", "Accelerator did not persist.");
    Check(backend.Settings.TrayClick == "window", "TrayClick did not persist.");
    Check(backend.Settings.CodeEditor == "vscode", "CodeEditor did not persist.");
});
await Test("WS-NPU FormatQualificationSummary formats per-modality routes and preserves plain-text fallback", () =>
{
    const string jsonStatus = """
    {
      "epoch": 2,
      "providers": [
        { "name": "CPUExecutionProvider", "state": "CPU default provider" },
        { "name": "eg2_text_s256_npu", "state": "skipped: empirical gate rejected (cosine 0.75-0.80 < 0.999, margin collapse); using DirectML batched text" },
        { "name": "ryzenai_npu_gate", "state": "VitisAI NPU (XDNA 2 AIE: 6128) ready, gated off for EmbeddingGemma FP32 graphs" }
      ],
      "graphs": [
        { "graph": "model_text_d256.onnx", "eligible_candidate": "DirectML (GPU: 5390)", "last_execution": "DirectML (GPU: 5390)" },
        { "graph": "model_text_s256.onnx", "eligible_candidate": "DirectML (GPU: 5390)", "last_execution": "CPUExecutionProvider" },
        { "graph": "vision_encoder_static_140.onnx", "eligible_candidate": "CPUExecutionProvider (Vision Encoder)", "last_execution": "CPUExecutionProvider" },
        { "graph": "model_image_s144.onnx", "eligible_candidate": "DirectML (GPU: 5390)", "last_execution": "CPUExecutionProvider" },
        { "graph": "audio_encoder_10s.onnx", "eligible_candidate": "CPUExecutionProvider (Conformer)", "last_execution": "CPUExecutionProvider" },
        { "graph": "model_audio_10s.onnx", "eligible_candidate": "DirectML (GPU: 5390)", "last_execution": "CPUExecutionProvider" }
      ]
    }
    """;
    var formatted = SettingsViewModel.FormatQualificationSummary(jsonStatus);
    Check(formatted.Contains("文本主干 (model_text_d256.onnx): DirectML (GPU: 5390)", StringComparison.Ordinal), "Missing text route: " + formatted);
    Check(!formatted.Contains("model_text_s256.onnx", StringComparison.Ordinal), "Fallback s256 graph should be elided: " + formatted);
    Check(formatted.Contains("视觉编码 (vision_encoder_static_140.onnx): CPUExecutionProvider (Vision Encoder)", StringComparison.Ordinal), "Missing vision route: " + formatted);
    Check(formatted.Contains("图像融合 (model_image_s144.onnx): DirectML (GPU: 5390)", StringComparison.Ordinal), "Missing image fusion route: " + formatted);
    Check(formatted.Contains("音频编码 (audio_encoder_10s.onnx): CPUExecutionProvider (Conformer)", StringComparison.Ordinal), "Missing audio encoder route: " + formatted);
    Check(formatted.Contains("音频融合 (model_audio_10s.onnx): DirectML (GPU: 5390)", StringComparison.Ordinal), "Missing audio fusion route: " + formatted);
    Check(formatted.Contains("NPU 门禁说明: VitisAI NPU (XDNA 2 AIE: 6128)", StringComparison.Ordinal), "Missing NPU gate note: " + formatted);
    Check(formatted.Contains("文本 NPU 说明: skipped:", StringComparison.Ordinal), "Missing text NPU gate note: " + formatted);
    Check(SettingsViewModel.FormatQualificationSummary("plain backend verdict") == "plain backend verdict", "Plain-text status was modified.");
    Check(SettingsViewModel.FormatQualificationSummary("  ")!.Contains("No qualification text", StringComparison.Ordinal), "Empty status missing default.");
    Check(SettingsViewModel.FormatQualificationSummary("{broken-json") == "{broken-json", "Invalid JSON should fall back verbatim.");
    return Task.CompletedTask;
});
await Test("WS-NPU FormatQualificationSummary prioritizes active X2 NPU text/vision routes and hides glue splits", () =>
{
    var npuStatus = """
    {
      "providers": [
        { "name": "ryzenai_npu_gate", "state": "VitisAI NPU (XDNA 2 X2 A16W8: 6128) active for text & vision trunk DPU offload (cos >= 0.996); fusion on DirectML GPU" },
        { "name": "eg2_text_s256_npu", "state": "active: VitisAI NPU (XDNA 2 X2 A16W8: 6128) running model_text_s256_npu_a16w8.onnx (cos >= 0.997)" }
      ],
      "graphs": [
        { "graph": "model_text_s256_npu_a16w8.onnx", "eligible_candidate": "VitisAI NPU (XDNA 2 X2 A16W8: 6128)", "last_execution": "VitisAI NPU (XDNA 2 X2 A16W8: 6128)" },
        { "graph": "model_text_d256.onnx", "eligible_candidate": "DirectML (GPU: 5390)", "last_execution": "CPUExecutionProvider" },
        { "graph": "vision_pre_140.onnx", "eligible_candidate": "CPUExecutionProvider (Vision Pre)", "last_execution": "CPUExecutionProvider" },
        { "graph": "vision_trunk_140_npu_a16w8.onnx", "eligible_candidate": "VitisAI NPU (XDNA 2 X2 A16W8: 6128)", "last_execution": "VitisAI NPU (XDNA 2 X2 A16W8: 6128)" },
        { "graph": "vision_post_140.onnx", "eligible_candidate": "CPUExecutionProvider (Vision Post)", "last_execution": "CPUExecutionProvider" },
        { "graph": "vision_encoder_static_140.onnx", "eligible_candidate": "CPUExecutionProvider (Vision Encoder)", "last_execution": "CPUExecutionProvider" }
      ]
    }
    """;
    var formatted = SettingsViewModel.FormatQualificationSummary(npuStatus);
    Check(formatted.Contains("文本主干 (NPU) (model_text_s256_npu_a16w8.onnx): VitisAI NPU (XDNA 2 X2 A16W8: 6128)", StringComparison.Ordinal), "Missing NPU text route: " + formatted);
    Check(formatted.Contains("视觉主干 (NPU) (vision_trunk_140_npu_a16w8.onnx): VitisAI NPU (XDNA 2 X2 A16W8: 6128)", StringComparison.Ordinal), "Missing NPU vision route: " + formatted);
    Check(!formatted.Contains("vision_pre_140.onnx", StringComparison.Ordinal) && !formatted.Contains("vision_post_140.onnx", StringComparison.Ordinal), "Helper split graphs should be hidden: " + formatted);
    Check(!formatted.Contains("model_text_d256.onnx", StringComparison.Ordinal) && !formatted.Contains("vision_encoder_static_140.onnx", StringComparison.Ordinal), "Superseded fallback graphs should be hidden: " + formatted);
    return Task.CompletedTask;
});
await Test("WS-NPU ProbeNpuAsync handles OperationCanceledException without throwing", async () =>
{
    var backend = new SettingsBackend
    {
        GetEmbeddingInfoHandler = _ => Task.FromException<EmbeddingInfo>(new OperationCanceledException("host busy"))
    };
    var vm = new SettingsViewModel(backend);
    await vm.ProbeNpuAsync();
    Check(vm.NpuQualification.Contains("未能及时返回路由状态", StringComparison.Ordinal), "Expected busy-host message, got: " + vm.NpuQualification);
    Check(!vm.NpuBusy && vm.CanProbeNpu, "ProbeNpuAsync left NpuBusy stuck true.");
});
await Test("INV-H14-CMDLINE-PARSER rejects invalid args and parses flags cleanly", () =>
{
    Check(!CommandLineParser.TryParse(["--data-dir", "relative/path"], out _, out _, out _, out _, out var relErr) && relErr is not null, "Relative --data-dir must be rejected.");
    Check(!CommandLineParser.TryParse(["--data-dir", @"C:\one", "--data-dir", @"C:\two"], out _, out _, out _, out _, out var dupErr) && dupErr is not null, "Duplicate --data-dir must be rejected.");
    Check(!CommandLineParser.TryParse([null!], out _, out _, out _, out _, out var nullErr) && nullErr is not null, "Null CLI arg must be rejected.");
    Check(CommandLineParser.TryParse(["--autostart", "--toggle", "--data-dir", @"C:\valid"], out var d, out var smoke, out var toggle, out var auto, out var okErr)
        && okErr is null && d == @"C:\valid" && !smoke && toggle && auto, "Valid CLI flags failed to parse.");
    return Task.CompletedTask;
});
await Test("WS-TRAY-01 TrayIconRegistration retries with backoff, clears stale entries, and degrades without throwing", () =>
{
    var immediateDeletes = 0;
    var immediateSleeps = new List<int>();
    var immediate = TrayIconRegistration.TryAddWithBackoff(
        () => true,
        () => immediateDeletes++,
        () => 999,
        immediateSleeps.Add);
    Check(immediate.Succeeded && immediate.Attempts == 1 && immediate.LastWin32Error == 0, "Immediate success mismatch.");
    Check(immediateDeletes == 0 && immediateSleeps.Count == 0, "Immediate success should not delete or sleep.");

    var transientCalls = 0;
    var transientDeletes = 0;
    var transientSleeps = new List<int>();
    var transient = TrayIconRegistration.TryAddWithBackoff(
        () => ++transientCalls >= 3,
        () => transientDeletes++,
        () => 1460,
        transientSleeps.Add);
    Check(transient.Succeeded && transient.Attempts == 3 && transient.LastWin32Error == 0, "Transient recovery mismatch.");
    Check(transientDeletes == 2 && transientSleeps.SequenceEqual(new[] { 100, 250 }), "Transient backoff or stale delete mismatch.");

    var persistentDeletes = 0;
    var persistentSleeps = new List<int>();
    var persistent = TrayIconRegistration.TryAddWithBackoff(
        () => false,
        () => persistentDeletes++,
        () => 1460,
        persistentSleeps.Add);
    Check(!persistent.Succeeded && persistent.Attempts == 3 && persistent.LastWin32Error == 1460, "Persistent failure result mismatch.");
    Check(persistentDeletes == 2 && persistentSleeps.SequenceEqual(new[] { 100, 250 }), "Persistent backoff or stale delete mismatch.");
    return Task.CompletedTask;
});
await Test("P1-THUMBNAIL-DISK-CACHE round-trips, enforces maxBytes, skips empty/null, and prunes oldest entries", () =>
{
    var cacheDir = Path.Combine(Path.GetTempPath(), "winsight-thumb-cache-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var cache = new ThumbnailDiskCache(cacheDir, maxBytes: 1024, maxEntries: 4, pruneTargetEntries: 2, pruneInterval: 5);
        byte[] sample = [137, 80, 78, 71, 1, 2, 3, 4];
        Check(!cache.TryGet("missing-key", out _), "Missing key should not hit.");
        cache.TryPut("empty-key", Array.Empty<byte>());
        cache.TryPut("null-key", null);
        cache.TryPut("oversized-key", new byte[1025]);
        Check(!cache.TryGet("empty-key", out _) && !cache.TryGet("null-key", out _) && !cache.TryGet("oversized-key", out _),
            "Empty, null, or oversized payloads must not persist.");

        cache.TryPut("k1", sample);
        Check(cache.TryGet("k1", out var loaded) && loaded.AsSpan().SequenceEqual(sample), "Disk cache round-trip mismatch.");

        // Add more entries with small tick gaps to exercise deterministic slab LRU/oldest-first compaction
        for (int i = 2; i <= 5; i++)
        {
            Thread.Sleep(15);
            cache.TryPut("k" + i, sample);
        }
        cache.PruneIfNeeded();
        Check(File.Exists(Path.Combine(cacheDir, "thumbs.slab")) && File.Exists(Path.Combine(cacheDir, "thumbs.idx")),
            "Slab thumbnail cache files must exist.");
        Check(Directory.GetFiles(cacheDir, "*.bin").Length == 0,
            "Slab cache must not create flat per-thumbnail .bin files.");
        Check(!cache.TryGet("k1", out _) && !cache.TryGet("k2", out _), "Oldest slab entries should have been pruned.");
        Check(cache.TryGet("k4", out _) && cache.TryGet("k5", out _), "Newest slab entries should survive pruning.");
        // Verify reload from persisted thumbs.idx + thumbs.slab works across instances
        var reloaded = new ThumbnailDiskCache(cacheDir, maxBytes: 1024, maxEntries: 4, pruneTargetEntries: 2, pruneInterval: 5);
        Check(reloaded.TryGet("k5", out var r5) && r5.AsSpan().SequenceEqual(sample), "Reloaded slab entry mismatch.");
        // Verify transparent legacy flat .bin fallback
        byte[] legacyBytes = [1, 3, 3, 7];
        File.WriteAllBytes(Path.Combine(cacheDir, ThumbnailDiskCache.ComputeFileName("legacy-k")), legacyBytes);
        Check(reloaded.TryGet("legacy-k", out var lVal) && lVal.AsSpan().SequenceEqual(legacyBytes), "Legacy .bin fallback failed.");
        return Task.CompletedTask;
    }
    finally
    {
        try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
    }
});
await Test("PHASE2-SPREADSHEET-EXCERPT-PARSER parses multi-row headers, formats TSV/Markdown, and rejects prose", () =>
{
    var sample = "项目编号: PRJ-01 | 金额: 12800.50 | 备注: 含|竖线\n项目编号: PRJ-02 | 金额: 6400.00 | 状态: 已验收";
    Check(SpreadsheetExcerptParser.TryParse(sample, out var table) && table is not null, "Tabular excerpt failed to parse.");
    Check(table!.Headers.SequenceEqual(new[] { "项目编号", "金额", "备注", "状态" }), "Merged column headers mismatch.");
    Check(table.Rows.Count == 2 && table.Rows[0][0] == "PRJ-01" && table.Rows[0][3] == "" && table.Rows[1][3] == "已验收", "Parsed row alignment mismatch.");

    var tsv = SpreadsheetExcerptParser.FormatAsTsv(table);
    Check(tsv.Contains("项目编号\t金额\t备注\t状态") && tsv.Contains("PRJ-01\t12800.50"), "TSV output mismatch.");
    var md = SpreadsheetExcerptParser.FormatAsMarkdown(table);
    Check(md.Contains("| 项目编号 | 金额 |") && md.Contains("含\\|竖线"), "Markdown escaping mismatch.");

    Check(!SpreadsheetExcerptParser.TryParse("这是一段普通 Word 正文段落，不包含表格列分隔符。", out _), "Plain prose should not parse as spreadsheet table.");
    Check(SpreadsheetExcerptParser.IsSpreadsheetPath(@"D:\test\budget.xlsx", null) && !SpreadsheetExcerptParser.IsSpreadsheetPath(@"D:\test\report.docx", null),
        "Spreadsheet path detection mismatch.");
    return Task.CompletedTask;
});
await Test("PHASE3-QUERY-TOKEN-AND-CITATION parses tokens, suggests completions, scopes folders, and formats citations", () =>
{
    var chips = QueryTokenHelper.ExtractTokens("预算 type:pdf folder1:\"北大 医院\" sheet:汇总");
    Check(chips.Count == 3, $"Expected 3 chips, got {chips.Count}.");
    Check(chips[0].DisplayLabel == "类型: PDF" && chips[1].Value == "北大 医院" && chips[2].Key == "sheet", "Extracted chip metadata mismatch.");

    var codeChips = QueryTokenHelper.ExtractTokens("code: RefreshToken");
    Check(codeChips.Count == 1 && codeChips[0].Key == "code" && codeChips[0].DisplayLabel == "代码模式", "Code prefix chip mismatch.");
    Check(QueryTokenHelper.RemoveToken("code: RefreshToken", codeChips[0].RawToken) == "RefreshToken", "Code prefix removal mismatch.");

    var removed = QueryTokenHelper.RemoveToken("预算 type:pdf folder1:\"北大 医院\" sheet:汇总", chips[1].RawToken);
    Check(removed == "预算 type:pdf sheet:汇总", $"RemoveToken mismatch: {removed}");

    var scoped = QueryTokenHelper.BuildFolderScopeQuery("预算 folder:旧目录", @"D:\OneDrive\北大 医院");
    Check(scoped == "预算 folder:\"北大 医院\"", $"BuildFolderScopeQuery mismatch: {scoped}");

    var typeSuggest = QueryTokenHelper.GetSuggestions("预算 type:p", null);
    Check(typeSuggest.Count == 1 && typeSuggest[0].ReplacementQuery == "预算 type:pdf ", "type:p suggestion mismatch.");
    Check(QueryTokenHelper.GetSuggestions("预算 type:pdf", null).Count == 0, "Completed type:pdf should not suggest redundant completion.");

    var folderSuggest = QueryTokenHelper.GetSuggestions("folder1:北", ["行政", "北大 医院", "研发中心"]);
    Check(folderSuggest.Count == 1 && folderSuggest[0].ReplacementQuery == "folder1:\"北大 医院\" ", "folder1 suggestion mismatch.");

    var dateSuggest = QueryTokenHelper.GetSuggestions("date:", null);
    Check(dateSuggest.Count == 3 && dateSuggest[0].DisplayText.StartsWith("date:", StringComparison.Ordinal), "date: suggestion mismatch.");

    var partialSuggest = QueryTokenHelper.GetSuggestions("预算 she", null);
    Check(partialSuggest.Count == 1 && partialSuggest[0].ReplacementQuery == "预算 sheet:", "Partial operator suggestion mismatch.");

    var citation = CitationFormatter.FormatCitation("采购合同.pdf", "第 3 页", "总价 128 万元\n质保期三年", @"D:\Docs\采购合同.pdf");
    Check(citation.Contains("> 总价 128 万元") && citation.Contains("——《采购合同.pdf》（第 3 页）") && citation.Contains(@"路径：D:\Docs\采购合同.pdf"),
        "Formatted citation mismatch.");
    var emptyCitation = CitationFormatter.FormatCitation("采购合同.pdf", null, null, @"D:\Docs\采购合同.pdf");
    Check(emptyCitation.StartsWith("《采购合同.pdf》", StringComparison.Ordinal) && !emptyCitation.Contains("> "),
        "Empty-excerpt citation mismatch.");
    return Task.CompletedTask;
});
await Test("PHASE4-FAILED-FILE-DIAGNOSTICS classifies root causes and exports RFC-4180 CSV", () =>
{
    var sampleRecords = new FailedFileRecord[]
    {
        new(@"D:\Docs\broken.docx", "doc", 1024, "End of Central Directory record could not be found."),
        new(@"D:\Images\photo.wmf", "image", 2048, "Unsupported image codec in WIC decoder"),
        new(@"D:\Images\fake.png", "image", 512, "Magic signature mismatch: expected PNG"),
        new(@"D:\Cloud\locked.pdf", "pdf", 4096, "Access denied / OneDrive offline file locked"),
        new(@"D:\Misc\mystery.bin", "doc", 128, "Unexpected parser state"),
        new(@"D:\Docs\bad2.xlsx", "doc", 3072, "Corrupt ZIP payload")
    };

    var (items, categories) = FailedFileDiagnosticsHelper.Classify(sampleRecords);
    Check(items.Count == 6, $"Expected 6 classified items, got {items.Count}.");
    Check(items[0].CategoryKey == "corrupted" && items[1].CategoryKey == "codec"
        && items[2].CategoryKey == "mismatch" && items[3].CategoryKey == "access"
        && items[4].CategoryKey == "other", "Root-cause categorization mismatch.");

    Check(categories[0].Key == "all" && categories[0].Count == 6, "Summary 'all' bucket mismatch.");
    Check(categories[1].Key == "corrupted" && categories[1].Count == 2, "Top failure bucket ordering mismatch.");

    var csvRecords = new[]
    {
        items[0] with { Detail = "Error with \"quotes\", comma\nand newline" }
    };
    var csv = FailedFileDiagnosticsHelper.FormatCsv(csvRecords);
    Check(csv.StartsWith("Category,FileName,Size,Path,Detail", StringComparison.Ordinal)
        && csv.Contains("\"Error with \"\"quotes\"\", comma\nand newline\""),
        "RFC-4180 CSV escaping mismatch.");
    return Task.CompletedTask;
});
await Test("PATHS-01-DATA-AND-CACHE-CONVENTIONS", () =>
{
    var tempLocal = Path.Combine(Path.GetTempPath(), "winsight-paths-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var fresh = WinSightPaths.ResolveDefaultDataDirectory(tempLocal);
        Check(fresh == Path.Combine(tempLocal, "WinSight", "Data"), "Fresh install must default to WinSight\\Data, got: " + fresh);

        var legacyDir = Path.Combine(tempLocal, "WinSight", "NativePreview");
        Directory.CreateDirectory(legacyDir);
        var legacyResolved = WinSightPaths.ResolveDefaultDataDirectory(tempLocal);
        Check(legacyResolved == legacyDir, "Existing NativePreview profile must stay active for upgrade continuity.");

        Directory.CreateDirectory(fresh);
        Check(WinSightPaths.ResolveDefaultDataDirectory(tempLocal) == fresh, "Canonical Data directory must win once present.");

        Check(WinSightPaths.ThumbnailCacheDirectory == Path.Combine(WinSightPaths.CacheRoot, "Thumbnails"), "Thumbnails cache path mismatch.");
        Check(WinSightPaths.WebView2CacheDirectory == Path.Combine(WinSightPaths.CacheRoot, "WebView2"), "WebView2 cache path mismatch.");
        Check(WinSightPaths.VaipCacheStageDirectory == Path.Combine(WinSightPaths.CacheRoot, "Vaip"), "Vaip cache path mismatch.");
        Check(WinSightPaths.SharedModelsDirectory.EndsWith(Path.Combine("WinSight", "Models"), StringComparison.Ordinal), "SharedModelsDirectory mismatch.");

        var emptyModels = Path.Combine(tempLocal, "empty-models");
        Directory.CreateDirectory(emptyModels);
        File.WriteAllText(Path.Combine(emptyModels, "config.json"), "{}");
        Check(!WinSightPaths.HasPopulatedModels(emptyModels), "Template-only models dir must not count as populated.");

        Directory.CreateDirectory(Path.Combine(emptyModels, "RyzenAI"));
        Check(WinSightPaths.HasPopulatedModels(emptyModels), "Populated RyzenAI models dir must be detected.");
    }
    finally
    {
        try { if (Directory.Exists(tempLocal)) Directory.Delete(tempLocal, recursive: true); } catch { }
    }
    return Task.CompletedTask;
});
await Test("SINGLE-INSTANCE-01-GRACEFUL-SHUTDOWN-SIGNAL", async () =>
{
    var tempData = Path.Combine(Path.GetTempPath(), "winsight-shutdown-test-" + Guid.NewGuid().ToString("N"));
    var testShutdownName = @"Local\WinSight_Shutdown_Test_" + Guid.NewGuid().ToString("N");
    Directory.CreateDirectory(tempData);
    try
    {
        Check(SingleInstanceService.TryAcquire(tempData, isToggle: false, out var instance, testShutdownName) && instance is not null,
            "Failed to acquire primary SingleInstanceService.");
        using (var acquired = instance!)
        {
            var shutdownSignaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            acquired.ShutdownRequested += () => shutdownSignaled.TrySetResult();

            Check(SingleInstanceService.TrySignalShutdown(testShutdownName), "TrySignalShutdown did not find scoped shutdown event.");
            await shutdownSignaled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Check(!SingleInstanceService.TrySignalShutdown(testShutdownName), "Shutdown event handle must be released on Dispose.");
    }
    finally
    {
        try { if (Directory.Exists(tempData)) Directory.Delete(tempData, recursive: true); } catch { }
    }
});
await Test("QUICKSEARCH-01-LONG-SENTENCE-PHASE1-BYPASS", () =>
{
    Check(!SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("医院", SearchMode.Hybrid), "Single term should run Phase 1.");
    Check(!SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("电子病历 六级", SearchMode.Hybrid), "2-term query should run Phase 1.");
    Check(SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("公立医院高质量发展与电子病历应用水平分级评价实施方案", SearchMode.Hybrid),
        "Long Chinese natural-language query (>=14 chars) in Hybrid mode should bypass blocking Phase 1.");
    Check(SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("how to optimize clinical workflow quality", SearchMode.Hybrid),
        "5+ English words in Hybrid mode should bypass blocking Phase 1.");
    Check(!SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("公立医院高质量发展与电子病历应用水平分级评价实施方案", SearchMode.Keyword),
        "Keyword mode must never skip Phase 1.");
    Check(!SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("kind:pdf 公立医院高质量发展与电子病历应用水平分级评价", SearchMode.Hybrid),
        "Structured queries with ':' should retain progressive Phase 1.");
    Check(!SearchPhasePolicy.ShouldSkipBlockingKeywordPhase("\"公立医院高质量发展\" AND 评估方案说明", SearchMode.Hybrid),
        "Quoted queries should retain progressive Phase 1.");
    return Task.CompletedTask;
});
await Test("DPI200-CLAMP-AND-A11Y-XAML-CONTRACT", () =>
{
    var cases = new (int W, int H, double Scale, int ExpectedMaxMinCol)[]
    {
        (1920, 1080, 2.0, 300),
        (1366, 768, 2.0, 220),
        (2560, 1440, 2.0, 300),
        (3840, 2160, 2.0, 300),
        (1920, 1080, 1.5, 300),
    };
    foreach (var (w, h, scale, expMinCol) in cases)
    {
        var b = WindowDpiBoundsHelper.ComputeClampedWindowBounds(0, 0, w, h - 48, 960, 640, scale);
        Check(b.Width <= w - 32 && b.Height <= (h - 48) - 32, $"Bounds overflow at {w}x{h}@{scale}x: {b}");
        Check(b.X >= 8 && b.Y >= 8 && b.X + b.Width <= w - 8 && b.Y + b.Height <= (h - 48) - 8,
            $"Window clipped off-screen at {w}x{h}@{scale}x: {b}");
        Check(b.ListColMinWidthDip == expMinCol,
            $"ListColMinWidthDip mismatch at {w}x{h}@{scale}x: got {b.ListColMinWidthDip}, expected {expMinCol}");
    }

    string? repoRoot = null;
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "desktop", "src", "WinSight.App", "app.manifest")))
        {
            repoRoot = dir.FullName;
            break;
        }
    }
    Check(repoRoot is not null, "Could not locate repository root for XAML/manifest audit.");
    string appDir = Path.Combine(repoRoot!, "desktop", "src", "WinSight.App");
    string manifest = File.ReadAllText(Path.Combine(appDir, "app.manifest"));
    Check(manifest.Contains("PerMonitorV2", StringComparison.Ordinal), "app.manifest must declare PerMonitorV2 DPI awareness.");

    string viewsDir = Path.Combine(appDir, "Views");
    var asciiNameRegex = new System.Text.RegularExpressions.Regex(@"AutomationProperties\.Name=""([A-Za-z][A-Za-z0-9\s\-_/:.]*)""");
    var iconButtonRegex = new System.Text.RegularExpressions.Regex(@"<(?:Button|ToggleButton)\b([^>]*)>\s*<FontIcon\b[^>]*/>\s*</(?:Button|ToggleButton)>", System.Text.RegularExpressions.RegexOptions.Singleline);
    foreach (var xamlPath in Directory.GetFiles(viewsDir, "*.xaml"))
    {
        string name = Path.GetFileName(xamlPath);
        string text = File.ReadAllText(xamlPath);
        var englishMatches = asciiNameRegex.Matches(text);
        Check(englishMatches.Count == 0, $"{name} has English AutomationProperties.Name: {(englishMatches.Count > 0 ? englishMatches[0].Value : "")}");
        foreach (System.Text.RegularExpressions.Match m in iconButtonRegex.Matches(text))
        {
            Check(m.Groups[1].Value.Contains("AutomationProperties.Name=", StringComparison.Ordinal),
                $"{name} has icon-only button without AutomationProperties.Name: {m.Value[..Math.Min(120, m.Value.Length)]}");
        }
    }
    string searchPage = File.ReadAllText(Path.Combine(viewsDir, "SearchPage.xaml"));
    Check(searchPage.Contains("x:Name=\"StatusLine\"", StringComparison.Ordinal) && searchPage.Contains("AutomationProperties.LiveSetting=\"Polite\"", StringComparison.Ordinal),
        "SearchPage.xaml StatusLine must announce updates with LiveSetting=\"Polite\".");
    string quickPage = File.ReadAllText(Path.Combine(viewsDir, "QuickSearchWindow.xaml"));
    Check(quickPage.Contains("AutomationProperties.LiveSetting=\"Polite\"", StringComparison.Ordinal),
        "QuickSearchWindow.xaml must declare LiveSetting=\"Polite\".");
    return Task.CompletedTask;
});
await Test("AUDIT-REGRESSIONS-SECURITY-AND-INSTANCE-ISOLATION", () =>
{
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    var renderer = File.ReadAllText(Path.Combine(root, "src", "WinSight.App", "Services", "MarkdownHtmlRenderer.cs"));
    Check(renderer.Contains("xlink:href", StringComparison.Ordinal) && renderer.Contains("SrcdocAttrRegex", StringComparison.Ordinal),
        "MarkdownHtmlRenderer must sanitize xlink:href unsafe schemes and strip srcdoc.");

    var customDir = Path.Combine(Path.GetTempPath(), "ws-inst-iso-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(customDir);
    try
    {
        Check(SingleInstanceService.TryAcquire(customDir, isToggle: false, out var inst) && inst is not null, "Custom dataDir TryAcquire failed.");
        using (inst!)
        {
            Check(!SingleInstanceService.TrySignalShutdown(SingleInstanceService.GlobalShutdownEventName),
                "Custom dataDir instance must not register the global default shutdown event.");
        }
    }
    finally
    {
        try { Directory.Delete(customDir, recursive: true); } catch { }
    }
    return Task.CompletedTask;
});
Console.WriteLine($"RESULT passed={passed} failed={failed}; controlled registrar; no system hotkey registration performed");
return failed == 0 ? 0 : 1;

sealed class Registrar
{
    internal Dictionary<int, (uint Modifiers, uint Key)> Bindings { get; } = [];
    internal uint? RejectKey;
    internal int? RejectUnregister;
    internal int RegisterCalls;
    internal bool SuccessfulReplacementsWereAtomic = true;
    internal bool Register(int id, uint modifiers, uint key)
    {
        RegisterCalls++;
        if (key == RejectKey) return false;
        if (Bindings.ContainsKey(id)) throw new InvalidOperationException("Replacement reused a live ID.");
        if (RegisterCalls > 1 && Bindings.Count == 0) SuccessfulReplacementsWereAtomic = false;
        Bindings.Add(id, (modifiers, key)); return true;
    }
    internal bool Unregister(int id) => id == RejectUnregister ? false : Bindings.Remove(id);
}

sealed class SettingsBackend : IDesktopBackend
{
    internal AppSettings Settings { get; private set; } = new() { Folders = ["C:/authorized"] };
    internal int Saves;
    internal Func<AppSettings, Task>? BeforeSave;
    internal Func<CancellationToken, Task<EmbeddingInfo>>? GetEmbeddingInfoHandler;
    private static AppSettings Clone(AppSettings settings) => System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(settings))!;
    public Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Clone(Settings));
    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Saves);
        if (BeforeSave != null) await BeforeSave(settings);
        Settings = Clone(settings);
    }
    public Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task IndexAsync(IndexRequest request, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SetIndexingPausedAsync(bool paused, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<EmbeddingInfo> GetEmbeddingInfoAsync(CancellationToken cancellationToken = default) =>
        GetEmbeddingInfoHandler is not null ? GetEmbeddingInfoHandler(cancellationToken) : throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

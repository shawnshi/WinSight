using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Core.Updates;

namespace WinSight.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }
    private readonly HotkeyService? hotkeyService;
    private readonly Action<string>? onThemeChanged;
    private readonly string? dataDirectory;
    private readonly Action? navigateToMcp;
    private bool isSyncingControls;
    private bool isRecordingHotkey;

    public SettingsPage(
        IDesktopBackend backend,
        AppSettings? settings = null,
        HotkeyService? hotkeyService = null,
        Action<string>? onThemeChanged = null,
        string? dataDirectory = null,
        Action? navigateToMcp = null)
    {
        this.dataDirectory = dataDirectory;
        this.navigateToMcp = navigateToMcp;
        ViewModel = new SettingsViewModel(backend, settings, hotkeyService);
        this.hotkeyService = hotkeyService;
        this.onThemeChanged = onThemeChanged;

        InitializeComponent();
        if (navigateToMcp is null && GoMcpConsoleButton is not null)
            GoMcpConsoleButton.Visibility = Visibility.Collapsed;

        if (hotkeyService != null)
        {
            ViewModel.HasHotkeyConflict = hotkeyService.HasConflict;
            ViewModel.HotkeyConflictMessage = hotkeyService.ConflictMessage;
            hotkeyService.HotkeyConflict += OnHotkeyConflict;
        }

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            isSyncingControls = true;
            try
            {
                try { await ViewModel.InitializeAsync(); } catch { }

                ThemeComboBox.SelectedIndex = ViewModel.Theme switch
                {
                    "Light" => 1,
                    "Dark" => 2,
                    _ => 0
                };

                TrayClickComboBox.SelectedIndex = ViewModel.TrayClick == "window" ? 1 : 0;
                CodeEditorComboBox.SelectedIndex = ViewModel.CodeEditor switch
                {
                    "vscode" => 1,
                    "cursor" => 2,
                    "windsurf" => 3,
                    "notepad++" => 4,
                    "sublime" => 5,
                    _ => 0
                };
                AcceleratorComboBox.SelectedIndex = ViewModel.Accelerator switch
                {
                    "discrete-gpu" => 1,
                    "npu" => 2,
                    "gpu" => 3,
                    "cpu" => 4,
                    _ => 0
                };

                if (StartTimePicker is not null)
                    StartTimePicker.Time = TimeSpan.FromMinutes(ViewModel.IndexHoursStart);
                if (EndTimePicker is not null)
                    EndTimePicker.Time = TimeSpan.FromMinutes(ViewModel.IndexHoursEnd);
            }
            finally
            {
                isSyncingControls = false;
            }
        }, "SettingsPage.OnLoaded");

    private async void OnAutoSaveToggled(object sender, RoutedEventArgs e)
    {
        if (isSyncingControls) return;
        await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnAutoSaveToggled");
    }

    private async void OnScheduleTimeChanged(object sender, TimePickerValueChangedEventArgs e)
    {
        if (isSyncingControls) return;
        if (ReferenceEquals(sender, StartTimePicker))
            ViewModel.IndexHoursStart = (int)e.NewTime.TotalMinutes;
        else if (ReferenceEquals(sender, EndTimePicker))
            ViewModel.IndexHoursEnd = (int)e.NewTime.TotalMinutes;
        await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnScheduleTimeChanged");
    }

    private void OnRecordHotkeyChecked(object sender, RoutedEventArgs e)
    {
        isRecordingHotkey = true;
        RecordHotkeyButton.Content = "请按下组合键…";
        HotkeyBox.Focus(FocusState.Programmatic);
    }

    private void OnRecordHotkeyUnchecked(object sender, RoutedEventArgs e)
    {
        isRecordingHotkey = false;
        RecordHotkeyButton.Content = "录制快捷键";
    }

    private async void OnHotkeyBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!isRecordingHotkey) return;
        e.Handled = true;

        var key = e.Key;
        if (key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
            or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
            or VirtualKey.LeftWindows or VirtualKey.RightWindows)
            return;

        if (key == VirtualKey.Escape)
        {
            RecordHotkeyButton.IsChecked = false;
            return;
        }

        var parts = new List<string>();
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrl) parts.Add("Control");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (parts.Count == 0) return;

        // Normalize VirtualKey digit names (Number0..Number9 / NumberPad0..NumberPad9 / D0..D9)
        // so combos like Ctrl+1 parse cleanly through HotkeyService.
        string keyName = key switch
        {
            >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((int)(key - VirtualKey.Number0)).ToString(),
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => ((int)(key - VirtualKey.NumberPad0)).ToString(),
            _ => key.ToString()
        };
        parts.Add(keyName);
        var combo = string.Join("+", parts);
        try { _ = HotkeyService.ParseHotkey(combo); }
        catch (ArgumentException)
        {
            HotkeyBox.Text = $"不支持的快捷键：{combo}";
            return;
        }
        ViewModel.Hotkey = combo;
        HotkeyBox.Text = combo;
        RecordHotkeyButton.IsChecked = false;
        await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnHotkeyBoxPreviewKeyDown");
    }

    private void OnOpenMcpConsoleClick(object sender, RoutedEventArgs e) => navigateToMcp?.Invoke();

    private async void OnCheckForUpdatesClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            try
            {
                UpdateStatus.Text = "正在检查更新…";
                UpdateLink.Visibility = Visibility.Collapsed;
                var result = await UpdateChecker.CheckAsync(ViewModel.UpdateFeedUrl, ViewModel.AppVersion);
                UpdateStatus.Text = result.Message;
                if (result.UpdateAvailable && result.DownloadUrl is not null && Uri.TryCreate(result.DownloadUrl, UriKind.Absolute, out var link))
                {
                    UpdateLink.NavigateUri = link;
                    UpdateLink.Visibility = Visibility.Visible;
                }
            }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or UriFormatException)
            {
                AppLog.Warn("update check failed", error);
                UpdateStatus.Text = "检查更新失败：" + error.Message;
            }
        }, "SettingsPage.OnCheckForUpdatesClick", msg => UpdateStatus.Text = "检查更新失败：" + msg);

    private async void OnExportDiagnosticsClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (dataDirectory is null) { DiagnosticsStatus.Text = "数据目录不可用。"; return; }
            try
            {
                DiagnosticsStatus.Text = "正在收集脱敏诊断日志…";
                var resourceJson = await ViewModel.GetResourceDiagnosticsJsonAsync();
                Dictionary<string, string>? extra = string.IsNullOrWhiteSpace(resourceJson)
                    ? null
                    : new Dictionary<string, string>(StringComparer.Ordinal) { ["resource-diagnostics.json"] = resourceJson };
                var path = await Task.Run(() => DiagnosticsBundle.Create(dataDirectory, extra: extra));
                DiagnosticsStatus.Text = "已保存至 " + path + "（仅包含日志、配置与脱敏路径，不含文档原文与索引内容）。";
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                AppLog.Error("diagnostics export failed", error);
                DiagnosticsStatus.Text = "导出失败：" + error.Message;
            }
        }, "SettingsPage.OnExportDiagnosticsClick", msg => DiagnosticsStatus.Text = "导出失败：" + msg);

    private void OnHotkeyConflict(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ViewModel.HasHotkeyConflict = hotkeyService?.HasConflict ?? true;
            ViewModel.HotkeyConflictMessage = hotkeyService?.ConflictMessage ?? message;
        });
    }

    private async void OnApplyHotkeyClick(object sender, RoutedEventArgs e)
    {
        var key = HotkeyBox.Text?.Trim();
        if (string.IsNullOrEmpty(key)) return;
        ViewModel.Hotkey = key;
        await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnApplyHotkeyClick");
    }

    private async void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeComboBox.SelectedItem is ComboBoxItem item)
        {
            string theme = (item.Tag as string) ?? "Default";
            ViewModel.Theme = theme;
            onThemeChanged?.Invoke(theme);
            if (!isSyncingControls) await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnThemeSelectionChanged");
        }
    }

    private async void OnTrayClickSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TrayClickComboBox.SelectedItem is ComboBoxItem item)
        {
            ViewModel.TrayClick = (item.Tag as string) ?? "panel";
            if (!isSyncingControls) await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnTrayClickSelectionChanged");
        }
    }

    private async void OnCodeEditorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CodeEditorComboBox.SelectedItem is ComboBoxItem item)
        {
            ViewModel.CodeEditor = (item.Tag as string) ?? "default";
            if (!isSyncingControls) await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnCodeEditorSelectionChanged");
        }
    }

    private async void OnAcceleratorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AcceleratorComboBox.SelectedItem is ComboBoxItem item)
        {
            ViewModel.Accelerator = (item.Tag as string) ?? "auto";
            if (!isSyncingControls) await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnAcceleratorSelectionChanged");
        }
    }

    private async void OnUpdateFeedLostFocus(object sender, RoutedEventArgs e)
    {
        if (isSyncingControls) return;
        await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnUpdateFeedLostFocus");
    }

    private async void OnUpdateFeedKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || isSyncingControls) return;
        e.Handled = true;
        await UiErrorGuard.RunSafeAsync(() => ViewModel.SaveAsync(), "SettingsPage.OnUpdateFeedKeyDown");
    }

    public Visibility BoolToVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}

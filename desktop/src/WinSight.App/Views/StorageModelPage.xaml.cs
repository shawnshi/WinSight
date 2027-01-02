using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;

namespace WinSight.App.Views;

public sealed partial class StorageModelPage : Page
{
    public StorageModelViewModel ViewModel { get; }
    private readonly DispatcherTimer refreshTimer;
    private readonly IntPtr windowHandle;
    private bool pickerActive;
    private bool refreshTickInFlight;

    public StorageModelPage(IDesktopBackend backend, AppSettings? settings = null, IntPtr hwnd = default)
    {
        windowHandle = hwnd;
        ViewModel = new StorageModelViewModel(backend);
        InitializeComponent();
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        refreshTimer.Tick += async (_, _) => await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (refreshTickInFlight) return;
            refreshTickInFlight = true;
            try
            {
                await ViewModel.RefreshStatusAsync(forceMetrics: false);
                refreshTimer.Interval = ViewModel.PendingCount > 0
                    ? TimeSpan.FromSeconds(2)
                    : ViewModel.IsBackfilling
                        ? TimeSpan.FromSeconds(5)
                        : TimeSpan.FromSeconds(10);
            }
            finally
            {
                refreshTickInFlight = false;
            }
        }, "StorageModelPage.RefreshTick");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            refreshTimer.Start();
            await ViewModel.RefreshStatusAsync();
        }, "StorageModelPage.OnLoaded");

    private void OnUnloaded(object sender, RoutedEventArgs e) => refreshTimer.Stop();

    private async void OnInspectModelClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.InspectModelAsync(), "StorageModelPage.OnInspectModelClick");

    private async void OnRefreshQueueClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.RefreshStatusAsync(), "StorageModelPage.OnRefreshQueueClick");

    private async void OnRetryFailedClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.RetryFailedAsync(), "StorageModelPage.OnRetryFailedClick");

    private async void OnStartBackfillClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.StartBackfillAsync(), "StorageModelPage.OnStartBackfillClick");

    private void OnStopBackfillClick(object sender, RoutedEventArgs e) => ViewModel.StopBackfill();

    private async void OnClearCacheClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                Title = "确认清理页面预览缓存？",
                Content = "清理后可释放本地缓存空间，不会修改或删除您的任何原始文件；下次预览文档时将自动按需重新生成。",
                PrimaryButtonText = "确认清理",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ViewModel.ClearPreviewCacheAsync();
        }, "StorageModelPage.OnClearCacheClick");

    private async void OnCompactDbClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.CompactDatabaseAsync(), "StorageModelPage.OnCompactDbClick");

    private async void OnBrowseMigrationTargetClick(object sender, RoutedEventArgs e)
    {
        if (pickerActive || windowHandle == IntPtr.Zero) return;
        pickerActive = true;
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            try
            {
                var picker = new FolderPicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle))
                {
                    SuggestedStartLocation = PickerLocationId.ComputerFolder
                };
                var folder = await picker.PickSingleFolderAsync();
                if (folder != null && IsLoaded)
                    ViewModel.MigrationTarget = folder.Path;
            }
            finally
            {
                pickerActive = false;
            }
        }, "StorageModelPage.OnBrowseMigrationTargetClick");
    }

    private async void OnInspectMigrationClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.InspectMigrationAsync(), "StorageModelPage.OnInspectMigrationClick");

    private async void OnMigrateIndexClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.MigrateIndexAsync(), "StorageModelPage.OnMigrateIndexClick");

    private async void OnRefreshRebuildClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.RefreshRebuildStateAsync(), "StorageModelPage.OnRefreshRebuildClick");

    private async void OnStartRebuildClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                Title = "确认重建全量索引？",
                Content = "重建期间将重新解析已授权目录中的全部内容并刷新向量索引，可能需要数分钟；您磁盘上的原始文件不会被改动。",
                PrimaryButtonText = "开始重建",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ViewModel.StartRebuildAsync();
        }, "StorageModelPage.OnStartRebuildClick");

    private async void OnProbeNpuClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.ProbeNpuAsync(), "StorageModelPage.OnProbeNpuClick");

    private async void OnFailedTileClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            await ViewModel.ToggleDiagnosticDrawerAsync();
            if (ViewModel.IsDiagnosticDrawerOpen)
                CompositionMotionHelper.PlaySubtleFadeSlide(FailedDiagnosticDrawer, 6f);
        }, "StorageModelPage.OnFailedTileClick");

    private void OnCloseDiagnosticDrawerClick(object sender, RoutedEventArgs e) =>
        ViewModel.CloseDiagnosticDrawer();

    private async void OnRefreshDiagnosticsClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.LoadFailedDiagnosticsAsync(), "StorageModelPage.OnRefreshDiagnosticsClick");

    private void OnFailureCategoryPillClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
            ViewModel.SelectFailureCategory(key);
    }

    private void OnRevealFailedFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void OnCopyFailedPathClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrWhiteSpace(path))
            UiErrorGuard.TrySetClipboardText(path, "StorageModelPage.CopyFailedPath", out _);
    }

    private void OnExportFailedCsvClick(object sender, RoutedEventArgs e)
    {
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userHome, "Downloads");
        var targetDir = Directory.Exists(downloads)
            ? downloads
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var filePath = Path.Combine(targetDir, $"WinSight-failed-files-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        if (ViewModel.ExportFailedCsv(filePath, out _) && File.Exists(filePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            }
            catch { }
        }
    }

    public double ComputePercent(int done, int total) => total > 0 ? Math.Clamp((double)done * 100 / total, 0, 100) : 0;
    public bool Invert(bool value) => !value;
    public bool HasError(string? error) => !string.IsNullOrEmpty(error);
    public Visibility BoolToVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public string FormatModelDimension(string model, int dim) => $"{model}（{dim} 维）";
}

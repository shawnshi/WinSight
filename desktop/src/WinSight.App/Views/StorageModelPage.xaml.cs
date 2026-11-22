using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;

namespace WinSight.App.Views;

public sealed partial class StorageModelPage : Page
{
    public StorageModelViewModel ViewModel { get; }
    private readonly DispatcherTimer refreshTimer;

    public StorageModelPage(IDesktopBackend backend, AppSettings? settings = null)
    {
        ViewModel = new StorageModelViewModel(backend);
        InitializeComponent();
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        refreshTimer.Tick += async (_, _) => await UiErrorGuard.RunSafeAsync(async () =>
        {
            await ViewModel.RefreshStatusAsync();
            // Back off polling interval when queue is idle to save CPU/SQLite wakeups
            refreshTimer.Interval = ViewModel.PendingCount > 0 || ViewModel.IsBackfilling
                ? TimeSpan.FromSeconds(2)
                : TimeSpan.FromSeconds(10);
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

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        refreshTimer.Stop();
    }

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
        await UiErrorGuard.RunSafeAsync(() => ViewModel.ClearPreviewCacheAsync(), "StorageModelPage.OnClearCacheClick");
    private async void OnCompactDbClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.CompactDatabaseAsync(), "StorageModelPage.OnCompactDbClick");

    public string FormatTotal(int count) => $"总计：{count}";
    public string FormatDone(int count) => $"已索引：{count}";
    public string FormatPending(int count) => $"待处理：{count}";
    public string FormatFailed(int count) => $"失败：{count}";
    public double ComputePercent(int done, int total) => total > 0 ? Math.Clamp((double)done * 100 / total, 0, 100) : 0;
    public bool Invert(bool value) => !value;
    public bool HasError(string? error) => !string.IsNullOrEmpty(error);
    public Visibility BoolToVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}

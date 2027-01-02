using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;

namespace WinSight.App.Views;

public sealed partial class McpConsolePage : Page
{
    private readonly IMcpBackend backend;

    public McpConsolePage(IMcpBackend backend)
    {
        this.backend = backend;
        ViewModel = new McpConsoleViewModel(backend);
        InitializeComponent();
        Loaded += async (_, _) => await UiErrorGuard.RunSafeAsync(async () =>
        {
            ViewModel.ProbeBridgeHealth();
            await ViewModel.RefreshAsync();
        }, "McpConsolePage.Loaded");
    }

    public McpConsoleViewModel ViewModel { get; }

    private void OnClientChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null || ClientSelector?.SelectedItem is not ComboBoxItem item) return;
        ViewModel.SelectedClient = (item.Tag as string) ?? "claude";
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.RefreshAsync(), "McpConsolePage.OnRefreshClick");

    private async void OnDrainClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.DrainAsync(), "McpConsolePage.OnDrainClick");

    private async void OnGrantMaintenanceClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                Title = "确认开启写入授权？",
                Content = "开启后，外部智能体可请求对您已授权的目录执行索引更新；仍无法访问未授权目录或修改磁盘源文件。",
                PrimaryButtonText = "确认开启",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ViewModel.GrantMaintenanceAsync();
        }, "McpConsolePage.OnGrantMaintenanceClick");

    private async void OnRevokeMaintenanceClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                Title = "确认吊销写入授权？",
                Content = "吊销后，外部智能体将无法请求更新索引目录；本地已有索引与磁盘文件均不会受到影响。",
                PrimaryButtonText = "确认吊销",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ViewModel.RevokeMaintenanceAsync();
        }, "McpConsolePage.OnRevokeMaintenanceClick");

    private async void OnCopyConfigClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.CopyConfigAsync(), "McpConsolePage.OnCopyConfigClick");

    private void OnProbeBridgeClick(object sender, RoutedEventArgs e) => ViewModel.ProbeBridgeHealth();
}

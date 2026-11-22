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
        InitializeComponent();
        ViewModel = new McpConsoleViewModel(backend);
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
        await UiErrorGuard.RunSafeAsync(() => ViewModel.GrantMaintenanceAsync(), "McpConsolePage.OnGrantMaintenanceClick");
    private async void OnRevokeMaintenanceClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.RevokeMaintenanceAsync(), "McpConsolePage.OnRevokeMaintenanceClick");
    private async void OnCopyConfigClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.CopyConfigAsync(), "McpConsolePage.OnCopyConfigClick");
    private void OnProbeBridgeClick(object sender, RoutedEventArgs e) => ViewModel.ProbeBridgeHealth();
}

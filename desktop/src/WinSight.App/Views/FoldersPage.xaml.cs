using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;

namespace WinSight.App.Views;

public sealed partial class FoldersPage : Page
{
    public FoldersViewModel ViewModel { get; }
    private readonly IntPtr windowHandle;
    private bool pickerActive;

    public FoldersPage(ISettingsBackend backend, AppSettings? settings = null, IntPtr hwnd = default)
    {
        ViewModel = new FoldersViewModel(backend, settings);
        windowHandle = hwnd;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ViewModel.InitializeAsync(), "FoldersPage.OnLoaded", msg => ViewModel.StatusMessage = $"加载失败：{msg}");

    private void OnScopeSelectorChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (ViewModel is null) return;
        ViewModel.IsCodeScope = sender.SelectedItem?.Tag as string == "code";
    }

    private async void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        if (pickerActive || !ViewModel.IsInitialized) return;
        pickerActive = true;
        AddFolderButton.IsEnabled = false;
        try
        {
            if (windowHandle == IntPtr.Zero)
                throw new InvalidOperationException("需要有效的主窗口句柄。");
            var picker = new FolderPicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle))
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };

            var folder = await picker.PickSingleFolderAsync();
            if (folder != null && IsLoaded)
            {
                await ViewModel.AddFolderAsync(folder.Path);
            }
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"选择目录失败：{ex.Message}";
        }
        finally
        {
            pickerActive = false;
            AddFolderButton.IsEnabled = true;
        }
    }

    private async void OnBrowseSkippedClick(object sender, RoutedEventArgs e)
    {
        if (pickerActive || !ViewModel.IsInitialized) return;
        pickerActive = true;
        try
        {
            if (windowHandle == IntPtr.Zero) return;
            var picker = new FolderPicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle))
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null && IsLoaded)
            {
                await ViewModel.AddSkippedAsync(folder.Path);
            }
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"浏览跳过目录失败：{ex.Message}";
        }
        finally
        {
            pickerActive = false;
        }
    }

    private void OnFoldersDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Link;
            e.DragUIOverride.Caption = ViewModel.IsCodeScope ? "授权为代码仓库" : "添加到索引目录";
        }
    }

    private async void OnFoldersDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var item in items.OfType<StorageFolder>())
            {
                await ViewModel.AddFolderAsync(item.Path);
            }
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"拖放添加目录失败：{ex.Message}";
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string path && Directory.Exists(path))
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
            catch { }
        }
    }

    private async void OnRemoveFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string path) return;
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                Title = "确认移除此索引目录？",
                Content = $"移除后 WinSight 将停止检索“{path}”中的文件；磁盘上的原始目录与文件不会被删除或改动。",
                PrimaryButtonText = "确认移除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await ViewModel.RemoveFolderAsync(path);
        }, "FoldersPage.OnRemoveFolderClick", msg => ViewModel.StatusMessage = $"移除目录失败：{msg}");
    }

    private async void OnAddSkippedClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            var text = NewSkippedBox.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (await ViewModel.AddSkippedAsync(text))
                {
                    NewSkippedBox.Text = string.Empty;
                }
            }
        }, "FoldersPage.OnAddSkippedClick", msg => ViewModel.StatusMessage = $"添加跳过目录失败：{msg}");

    private async void OnRemoveSkippedClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if ((sender as Button)?.Tag is string path)
            {
                await ViewModel.RemoveSkippedAsync(path);
            }
        }, "FoldersPage.OnRemoveSkippedClick", msg => ViewModel.StatusMessage = $"移除跳过目录失败：{msg}");

    private async void OnAddSkipTypeClick(object sender, RoutedEventArgs e) =>
        await AddSkipTypeFromInputAsync();

    private async void OnNewExtBoxKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await AddSkipTypeFromInputAsync();
    }

    private Task AddSkipTypeFromInputAsync() =>
        UiErrorGuard.RunSafeAsync(async () =>
        {
            var text = NewExtBox.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (await ViewModel.AddSkipTypeAsync(text))
                {
                    NewExtBox.Text = string.Empty;
                }
            }
        }, "FoldersPage.OnAddSkipTypeClick", msg => ViewModel.StatusMessage = $"添加跳过扩展名失败：{msg}");

    private async void OnPresetExtClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if ((sender as Button)?.Tag is string ext)
            {
                await ViewModel.AddSkipTypeAsync(ext);
            }
        }, "FoldersPage.OnPresetExtClick", msg => ViewModel.StatusMessage = $"添加预设扩展名失败：{msg}");

    private async void OnRemoveSkipTypeClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if ((sender as Button)?.Tag is string ext)
            {
                await ViewModel.RemoveSkipTypeAsync(ext);
            }
        }, "FoldersPage.OnRemoveSkipTypeClick", msg => ViewModel.StatusMessage = $"移除跳过扩展名失败：{msg}");

    public Visibility BoolToVisibility(bool v) => v ? Visibility.Visible : Visibility.Collapsed;
    public bool HasStatus(string? msg) => !string.IsNullOrWhiteSpace(msg);
}

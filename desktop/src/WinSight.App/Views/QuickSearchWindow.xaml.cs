using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;

namespace WinSight.App.Views;

public sealed partial class QuickSearchWindow : Window
{
    public QuickSearchViewModel ViewModel { get; }
    private readonly IntPtr windowHandle;
    private readonly AppWindow appWindow;
    private CancellationTokenSource? quickPreviewCts;
    private bool isExiting;

    public event Action<string, string?>? OpenInFullWindowRequested;

    public QuickSearchWindow(IDesktopBackend backend, AppSettings? settings = null, string? dataDir = null)
    {
        ViewModel = new QuickSearchViewModel(backend, dataDir);
        InitializeComponent();

        windowHandle = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(windowHandle);
        appWindow = AppWindow.GetFromWindowId(windowId);

        // True borderless rounded Spotlight HUD via OverlappedPresenter + DWM rounded corners
        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(true, false);
        }
        NativeMethods.ApplyRoundedWindowCorners(windowHandle);

        appWindow.Resize(new SizeInt32(
            NativeMethods.ScaleDipToPhysical(windowHandle, 920),
            NativeMethods.ScaleDipToPhysical(windowHandle, 580)));
        CenterOnActiveMonitor();

        // NM-UI-08: Intercept close (Alt+F4 / system close) to hide rather than destroy window
        appWindow.Closing += OnAppWindowClosing;

        if (settings != null)
        {
            ApplyTheme(settings.Theme);
        }

        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.SelectedKind);
        ViewModel.PropertyChanged += OnQuickViewModelPropertyChanged;
        Activated += OnWindowActivated;
    }

    private void OnQuickViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickSearchViewModel.SelectedKind))
            DispatcherQueue?.TryEnqueue(() => FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.SelectedKind));
    }

    private void OnRootThemeChanged(FrameworkElement sender, object args) =>
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.SelectedKind);

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!isExiting)
        {
            args.Cancel = true;
            appWindow.Hide();
        }
    }

    public void Quit()
    {
        if (isExiting) return;
        isExiting = true;
        var cts = Interlocked.Exchange(ref quickPreviewCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        Close();
    }

    private void CenterOnActiveMonitor()
    {
        DisplayArea? displayArea = null;
        if (NativeMethods.GetCursorPos(out var pt))
        {
            displayArea = DisplayArea.GetFromPoint(new PointInt32(pt.X, pt.Y), DisplayAreaFallback.Primary);
        }
        displayArea ??= DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);

        if (displayArea != null)
        {
            var workArea = displayArea.WorkArea;
            int centerX = workArea.X + workArea.Width / 2;
            int centerY = workArea.Y + workArea.Height / 2;
            int scaledW = NativeMethods.ScaleDipToMonitorPoint(centerX, centerY, 920, windowHandle);
            int scaledH = NativeMethods.ScaleDipToMonitorPoint(centerX, centerY, 580, windowHandle);
            int w = Math.Min(scaledW, Math.Max(320, workArea.Width - 32));
            int h = Math.Min(scaledH, Math.Max(240, workArea.Height - 32));
            int x = workArea.X + (workArea.Width - w) / 2;
            int y = workArea.Y + (workArea.Height - h) / 3; // vertically biased to upper third
            appWindow.Move(new PointInt32(x, y));
            appWindow.Resize(new SizeInt32(w, h));
            appWindow.Move(new PointInt32(x, y));
        }
    }

    public void ShowAndFocus()
    {
        if (isExiting) return;
        CenterOnActiveMonitor();
        appWindow.Show();
        Activate();
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    public void HidePanel()
    {
        if (isExiting) return;
        try { quickPreviewCts?.Cancel(); } catch (ObjectDisposedException) { }
        appWindow.Hide();
    }

    public void TogglePanel()
    {
        if (isExiting) return;
        if (appWindow.IsVisible) HidePanel();
        else ShowAndFocus();
    }

    public void ApplyTheme(string theme)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (isExiting) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            HidePanel();
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HidePanel();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Down && ViewModel.Hits.Count > 0)
        {
            ResultsListView.Focus(FocusState.Programmatic);
            ViewModel.SelectedIndex = 0;
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            HandleOpenAction();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.O && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            OnOpenInFullWindowClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnListViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HidePanel();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Up && ViewModel.SelectedIndex == 0)
        {
            SearchBox.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Right && ViewModel.SelectedItem is { IsSecondary: false, GroupExpanded: false, MoreCount: > 0 } closed)
        {
            ViewModel.ToggleGroup(closed);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Left && ViewModel.SelectedItem is { } open && (open.IsSecondary || open.GroupExpanded))
        {
            ViewModel.CollapseGroupOf(open);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            HandleOpenAction();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.C && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            bool shiftHeld = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (shiftHeld)
            {
                // Ctrl+Shift+C: copy excerpt text
                if (!string.IsNullOrEmpty(ViewModel.SelectedItem?.Excerpt))
                {
                    if (UiErrorGuard.TrySetClipboardText(ViewModel.SelectedItem.Excerpt, "QuickSearchWindow.CopyExcerpt", out var clipErr))
                        ViewModel.StatusText = "已复制命中摘要到剪贴板";
                    else
                        ViewModel.StatusText = "写入剪贴板失败：" + clipErr;
                }
            }
            else
            {
                // Ctrl+C: consistent with SearchPage — copy full file path
                _ = UiErrorGuard.RunSafeAsync(() => ViewModel.CopyCurrentAsync(), "QuickSearchWindow.CopyCurrent", msg => ViewModel.StatusText = "复制失败：" + msg);
            }
            e.Handled = true;
        }
    }

    private async void HandleOpenAction() =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            bool ctrlHeld = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            bool shiftHeld = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (ctrlHeld || shiftHeld)
            {
                await ViewModel.RevealCurrentAsync();
            }
            else
            {
                await ViewModel.OpenCurrentAsync();
            }
            HidePanel();
        }, "QuickSearchWindow.HandleOpenAction", msg => ViewModel.StatusText = "打开失败：" + msg);

    private async void OnItemClick(object sender, ItemClickEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (e.ClickedItem is SearchItemViewModel item)
            {
                await ViewModel.OpenHitAsync(item);
                HidePanel();
            }
        }, "QuickSearchWindow.OnItemClick", msg => ViewModel.StatusText = "打开失败：" + msg);

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Bindings.Update();
        SearchPage.ApplyQueryHighlights(QuickCanvasExcerptBlock, ViewModel.Query);
        SearchPage.ApplyQueryHighlights(QuickCodeExcerptBlock, ViewModel.Query);
        _ = UiErrorGuard.RunSafeAsync(() => UpdateQuickPreviewAsync(ViewModel.SelectedItem), "QuickSearchWindow.UpdateQuickPreview");
    }

    private async Task UpdateQuickPreviewAsync(SearchItemViewModel? selected)
    {
        if (isExiting) return;
        var nextCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref quickPreviewCts, nextCts);
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            oldCts.Dispose();
        }
        var ct = nextCts.Token;

        if (QuickDocumentRasterImage != null)
        {
            QuickDocumentRasterImage.Source = null;
            QuickDocumentRasterImage.Visibility = Visibility.Collapsed;
        }
        if (QuickDocumentCanvas != null)
            QuickDocumentCanvas.Visibility = selected?.HasTextExcerptVisibility ?? Visibility.Collapsed;
        if (QuickMetadataFallback != null)
            QuickMetadataFallback.Visibility = selected?.MetadataFallbackCardVisibility ?? Visibility.Collapsed;
        if (QuickTier2Metadata != null)
            QuickTier2Metadata.Visibility = selected?.MetadataFallbackCardVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Visible;
        if (QuickHeroImage != null) QuickHeroImage.Source = null;

        if (selected is null || selected.IsFolder) return;

        if (selected.IsImageVisibility == Visibility.Visible && File.Exists(selected.Path))
        {
            try
            {
                var bmp = await UiErrorGuard.LoadUnlockedBitmapAsync(selected.Path, 640, ct);
                if (ct.IsCancellationRequested) return;
                if (bmp is not null && QuickHeroImage != null) QuickHeroImage.Source = bmp;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { WinSight.Core.Diagnostics.AppLog.Warn("QuickSearchWindow.UpdateQuickPreviewAsync", ex); }
            return;
        }

        if (selected.IsDocumentVisibility == Visibility.Visible && QuickDocumentRasterImage != null)
        {
            ISourcePreview? preview = null;
            try
            {
                if (!ViewModel.HasCachedPreview(selected, null))
                    await Task.Delay(50, ct);
                preview = await ViewModel.PreviewAsync(selected, ct);
                if (ct.IsCancellationRequested) return;
                if (preview.SourceCurrent && preview.RasterPath is { } rasterPath && File.Exists(rasterPath))
                {
                    var bitmap = new BitmapImage();
                    await using (var file = new FileStream(rasterPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        using IRandomAccessStream stream = file.AsRandomAccessStream();
                        await bitmap.SetSourceAsync(stream);
                    }
                    if (ct.IsCancellationRequested) return;
                    QuickDocumentRasterImage.Source = bitmap;
                    QuickDocumentRasterImage.Visibility = Visibility.Visible;
                    if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = Visibility.Visible;
                    if (QuickMetadataFallback != null) QuickMetadataFallback.Visibility = Visibility.Collapsed;
                    if (QuickTier2Metadata != null) QuickTier2Metadata.Visibility = Visibility.Visible;
                    if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Collapsed;
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (preview is not null)
                {
                    try { await preview.DisposeAsync(); } catch { }
                }
            }
        }
    }

    private async void OnQuickOpenHeroClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            await ViewModel.OpenCurrentAsync();
            HidePanel();
        }, "QuickSearchWindow.OnQuickOpenHeroClick", msg => ViewModel.StatusText = "打开失败：" + msg);

    private async void OnQuickRevealClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            await ViewModel.RevealCurrentAsync();
            HidePanel();
        }, "QuickSearchWindow.OnQuickRevealClick", msg => ViewModel.StatusText = "定位失败：" + msg);

    private async void OnQuickCopyPathClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            await ViewModel.CopyCurrentAsync();
        }, "QuickSearchWindow.OnQuickCopyPathClick", msg => ViewModel.StatusText = "复制失败：" + msg);

    private async void OnQuickShareClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (ViewModel.SelectedItem is { } item)
                await ViewModel.ShareHitAsync(item, windowHandle);
        }, "QuickSearchWindow.OnQuickShareClick", msg => ViewModel.StatusText = "分享失败：" + msg);

    public Visibility BoolToVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SelectedToEmptyVisibility(object? item) => item == null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SelectedToDetailVisibility(object? item) => item != null ? Visibility.Visible : Visibility.Collapsed;

    private void OnKindPillClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not Button { Tag: string tag }) return;
        string? target = tag == "all" ? null : tag;
        if (target is null) ViewModel.SelectedKind = null;
        else ViewModel.DrillIntoKind(target);
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.SelectedKind);
    }

    private void OnBackNavClick(object sender, RoutedEventArgs e)
    {
        ViewModel.GoBack();
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.SelectedKind);
    }

    private void OnKindScrollRightClick(object sender, RoutedEventArgs e) =>
        FilterPillHelper.NudgeHorizontalScroll(KindPillScroll);

    private void OnSectionDrillClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string kind } && !string.IsNullOrEmpty(kind))
        {
            ViewModel.DrillIntoKind(kind);
            FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.SelectedKind);
        }
    }

    private void OnOpenInFullWindowClick(object sender, RoutedEventArgs e)
    {
        HidePanel();
        OpenInFullWindowRequested?.Invoke(ViewModel.Query, ViewModel.SelectedKind);
    }

    private void OnResultsContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not SearchItemViewModel item) return;
        if (args.InRecycleQueue) { item.CancelThumbnail(); return; }
        _ = item.EnsureThumbnailAsync();
    }
}

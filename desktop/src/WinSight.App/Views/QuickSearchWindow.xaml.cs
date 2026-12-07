using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
    private bool isSharing;

    public event Action<string, string?>? OpenInFullWindowRequested;

    public QuickSearchWindow(IDesktopBackend backend, AppSettings? settings = null, string? dataDir = null)
    {
        var stateDir = dataDir ?? CommandLineParser.DefaultDataDirectory;
        ViewModel = new QuickSearchViewModel(
            backend,
            dataDir,
            history: new SearchHistoryStore(SearchHistoryStore.FileIn(stateDir)));
        InitializeComponent();
        ViewModel.SetThemeAnchor(RootGrid);

        windowHandle = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(windowHandle);
        appWindow = AppWindow.GetFromWindowId(windowId);

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(true, false);
        }
        NativeMethods.ApplyRoundedWindowCorners(windowHandle);

        appWindow.Resize(new SizeInt32(
            NativeMethods.ScaleDipToPhysical(windowHandle, 980),
            NativeMethods.ScaleDipToPhysical(windowHandle, 620)));
        CenterOnActiveMonitor();

        appWindow.Closing += OnAppWindowClosing;

        if (settings != null)
            ApplyTheme(settings.Theme);

        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        ViewModel.PropertyChanged += OnQuickViewModelPropertyChanged;
        Activated += OnWindowActivated;
    }

    private void OnQuickViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(QuickSearchViewModel.SelectedKind) or nameof(QuickSearchViewModel.EffectiveSelectedKind))
            DispatcherQueue?.TryEnqueue(() => FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind));
        if (e.PropertyName == nameof(QuickSearchViewModel.SelectedItem))
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                TextHighlightHelper.ApplyTextHighlighters(QuickCanvasExcerptBlock, ViewModel.Query);
                TextHighlightHelper.ApplyTextHighlighters(QuickCodeExcerptBlock, ViewModel.Query);
                _ = UiErrorGuard.RunSafeAsync(() => UpdateQuickPreviewAsync(ViewModel.SelectedItem), "QuickSearchWindow.UpdateQuickPreview");
            });
        }
    }

    private void OnRootThemeChanged(FrameworkElement sender, object args)
    {
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        ViewModel.RefreshItemThemes();
        TextHighlightHelper.ApplyTextHighlighters(QuickCanvasExcerptBlock, ViewModel.Query);
        TextHighlightHelper.ApplyTextHighlighters(QuickCodeExcerptBlock, ViewModel.Query);
    }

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
            displayArea = DisplayArea.GetFromPoint(new PointInt32(pt.X, pt.Y), DisplayAreaFallback.Primary);
        displayArea ??= DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);

        if (displayArea != null)
        {
            var workArea = displayArea.WorkArea;
            int centerX = workArea.X + workArea.Width / 2;
            int centerY = workArea.Y + workArea.Height / 2;
            int scaledW = NativeMethods.ScaleDipToMonitorPoint(centerX, centerY, 980, windowHandle);
            int scaledH = NativeMethods.ScaleDipToMonitorPoint(centerX, centerY, 620, windowHandle);
            int w = Math.Min(scaledW, Math.Max(360, workArea.Width - 32));
            int h = Math.Min(scaledH, Math.Max(280, workArea.Height - 32));
            int x = workArea.X + (workArea.Width - w) / 2;
            int y = workArea.Y + (workArea.Height - h) / 3;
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
        if (isExiting || isSharing) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
            HidePanel();
    }

    private static bool IsModifierDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = IsModifierDown(VirtualKey.Control);
        bool shift = IsModifierDown(VirtualKey.Shift);

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(ViewModel.Query))
                ViewModel.Query = string.Empty;
            else if (ViewModel.SelectedKind is not null)
                ViewModel.SelectedKind = null;
            else
                HidePanel();
            return;
        }

        if (ctrl && e.Key is VirtualKey.K or VirtualKey.F)
        {
            e.Handled = true;
            SearchBox.Focus(FocusState.Programmatic);
            SearchBox.SelectAll();
            return;
        }

        if (ctrl && e.Key == VirtualKey.O)
        {
            e.Handled = true;
            OnOpenInFullWindowClick(this, new RoutedEventArgs());
            return;
        }

        if (ctrl && e.Key == VirtualKey.C && ViewModel.SelectedItem is not null)
        {
            // Keep standard Ctrl+C text selection working inside SearchBox when text is actively selected.
            bool copyingFromSearchBox = ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), SearchBox)
                && SearchBox.SelectionLength > 0 && !shift;
            if (!copyingFromSearchBox)
            {
                e.Handled = true;
                CopySelected(copyExcerpt: shift);
                return;
            }
        }

        if (e.Key is VirtualKey.Down or VirtualKey.Up && ViewModel.Hits.Count > 0)
        {
            e.Handled = true;
            int delta = e.Key == VirtualKey.Down ? 1 : -1;
            if (ViewModel.MoveSelection(delta) && ViewModel.SelectedItem is { } next)
                ResultsListView.ScrollIntoView(next);
            return;
        }

        if (e.Key == VirtualKey.Right && ViewModel.SelectedItem is { IsSecondary: false, GroupExpanded: false, MoreCount: > 0 } closed)
        {
            bool atEndOfSearch = ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), SearchBox)
                && SearchBox.SelectionStart < (SearchBox.Text?.Length ?? 0);
            if (!atEndOfSearch)
            {
                e.Handled = true;
                ViewModel.ToggleGroup(closed);
                return;
            }
        }

        if (e.Key == VirtualKey.Left && ViewModel.SelectedItem is { } open && (open.IsSecondary || open.GroupExpanded))
        {
            bool hasLeftChars = ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), SearchBox)
                && SearchBox.SelectionStart > 0;
            if (!hasLeftChars)
            {
                e.Handled = true;
                ViewModel.CollapseGroupOf(open);
                return;
            }
        }

        if (e.Key == VirtualKey.Enter && ViewModel.SelectedItem is not null)
        {
            e.Handled = true;
            HandleOpenAction();
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Window-level RootGrid.PreviewKeyDown handles continuous Raycast keyboard navigation while typing stays in SearchBox.
    }

    private void OnListViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Up && ViewModel.SelectedIndex <= 0)
        {
            SearchBox.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void CopySelected(bool copyExcerpt)
    {
        if (copyExcerpt)
        {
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
            _ = UiErrorGuard.RunSafeAsync(async () =>
            {
                if (await ViewModel.CopyCurrentAsync())
                    ViewModel.StatusText = "已复制完整路径到剪贴板";
            }, "QuickSearchWindow.CopyCurrent", msg => ViewModel.StatusText = "复制失败：" + msg);
        }
    }

    private async void HandleOpenAction() =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (IsModifierDown(VirtualKey.Control) || IsModifierDown(VirtualKey.Shift))
                await ViewModel.RevealCurrentAsync();
            else
                await ViewModel.OpenCurrentAsync();
            HidePanel();
        }, "QuickSearchWindow.HandleOpenAction", msg => ViewModel.StatusText = "打开失败：" + msg);

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchItemViewModel item)
        {
            var idx = ViewModel.Hits.IndexOf(item);
            if (idx >= 0) ViewModel.SelectedIndex = idx;
            SearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnResultsDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => HandleOpenAction();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            TextHighlightHelper.ApplyTextHighlighters(QuickCanvasExcerptBlock, ViewModel.Query);
            TextHighlightHelper.ApplyTextHighlighters(QuickCodeExcerptBlock, ViewModel.Query);
            _ = UiErrorGuard.RunSafeAsync(() => UpdateQuickPreviewAsync(ViewModel.SelectedItem), "QuickSearchWindow.UpdateQuickPreview");
        });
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
                if (preview.RasterPath is { } rasterPath && File.Exists(rasterPath))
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
                    if (QuickExcerptScroll != null)
                    {
                        if (!string.IsNullOrWhiteSpace(preview.Excerpt) && QuickCanvasExcerptBlock != null)
                        {
                            QuickCanvasExcerptBlock.Text = preview.Excerpt;
                            TextHighlightHelper.ApplyTextHighlighters(QuickCanvasExcerptBlock, ViewModel.Query);
                        }
                        QuickExcerptScroll.Visibility = string.IsNullOrWhiteSpace(QuickCanvasExcerptBlock?.Text)
                            ? Visibility.Collapsed
                            : Visibility.Visible;
                    }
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
            if (await ViewModel.CopyCurrentAsync())
                ViewModel.StatusText = "已复制完整路径到剪贴板";
        }, "QuickSearchWindow.OnQuickCopyPathClick", msg => ViewModel.StatusText = "复制失败：" + msg);

    private async void OnQuickShareClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is not { } item) return;
        isSharing = true;
        try
        {
            await UiErrorGuard.RunSafeAsync(
                () => ViewModel.ShareHitAsync(item, windowHandle),
                "QuickSearchWindow.OnQuickShareClick",
                msg => ViewModel.StatusText = "分享失败：" + msg);
        }
        finally { isSharing = false; }
    }

    public Visibility BoolToVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    public Visibility VisibleIfAny(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SelectedToEmptyVisibility(object? item, bool isIdle) => item == null && isIdle ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SelectedToDetailVisibility(object? item) => item != null ? Visibility.Visible : Visibility.Collapsed;

    private void OnKindPillClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not ToggleButton { Tag: string tag }) return;
        string? target = tag == "all" ? null : tag;
        if (target is null) ViewModel.SelectedKind = null;
        else ViewModel.DrillIntoKind(target);
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnBackNavClick(object sender, RoutedEventArgs e)
    {
        ViewModel.GoBack();
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
    }

    private void OnKindScrollRightClick(object sender, RoutedEventArgs e) =>
        FilterPillHelper.NudgeHorizontalScroll(KindPillScroll);

    private void OnSectionDrillClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string kind } && !string.IsNullOrEmpty(kind))
        {
            ViewModel.DrillIntoKind(kind);
            FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        }
    }

    private void OnGroupToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchItemViewModel item })
            ViewModel.ToggleGroup(item);
    }

    private void OnSyntaxChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string token }) return;
        var cur = SearchBox.Text ?? "";
        SearchBox.Text = string.IsNullOrEmpty(cur) ? token : cur.TrimEnd() + " " + token;
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectionStart = SearchBox.Text.Length;
    }

    private void OnHistoryChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string text })
        {
            SearchBox.Text = text;
            SearchBox.Focus(FocusState.Programmatic);
            SearchBox.SelectionStart = SearchBox.Text.Length;
        }
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs e) => ViewModel.History.Clear();

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectedKind = null;
        ViewModel.Query = string.Empty;
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnRetrySearchClick(object sender, RoutedEventArgs e) => ViewModel.TriggerSearch();

    private void OnOpenInFullWindowClick(object sender, RoutedEventArgs e)
    {
        HidePanel();
        OpenInFullWindowRequested?.Invoke(ViewModel.Query, ViewModel.EffectiveSelectedKind);
    }

    private void OnResultsContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not SearchItemViewModel item) return;
        if (args.InRecycleQueue) { item.CancelThumbnail(); return; }
        item.AttachThemeAnchor(RootGrid);
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root)
        {
            if (root.FindName("TierATitle") is TextBlock tierA)
                TextHighlightHelper.ApplyInlineHighlights(tierA, item.FileName, item.HighlightQuery, emphasizeBaseWeight: true);
            if (root.FindName("TierBTitle") is TextBlock tierB)
                TextHighlightHelper.ApplyInlineHighlights(tierB, item.FileName, item.HighlightQuery, emphasizeBaseWeight: false);
        }
        _ = item.EnsureThumbnailAsync();
    }
}

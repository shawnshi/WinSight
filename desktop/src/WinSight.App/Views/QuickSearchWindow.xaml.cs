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
    private bool isDragging;
    private int anchorCenterX;
    private int anchorTopY;
    private int lastWindowWidthDip;
    private int lastWindowHeightDip;
    private ParsedSpreadsheetTable? currentQuickTable;
    private readonly SandboxedWebPreviewHost quickWebPreview = new();
    private const int CapsuleWidthDip = 960;
    private const int ExpandedWidthDip = 960;
    private readonly ImeCompositionTracker imeTracker = new();
    private SearchItemViewModel? currentQuickPreviewItem;
    private const int ExpandedHeightDip = 640;

    public event Action<string, string?>? OpenInFullWindowRequested;

    public QuickSearchWindow(IDesktopBackend backend, AppSettings? settings = null, string? dataDir = null)
    {
        var stateDir = dataDir ?? CommandLineParser.DefaultDataDirectory;
        ViewModel = new QuickSearchViewModel(
            backend,
            dataDir,
            history: new SearchHistoryStore(SearchHistoryStore.FileIn(stateDir)));
        InitializeComponent();
        imeTracker.Attach(SearchBox);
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

        var initArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        if (initArea != null)
        {
            var wa = initArea.WorkArea;
            double initScale = NativeMethods.ScaleDipToPhysical(windowHandle, 1000) / 1000.0;
            var b = WindowDpiBoundsHelper.ComputeClampedWindowBounds(wa.X, wa.Y, wa.Width, wa.Height, ExpandedWidthDip, 620, initScale);
            appWindow.MoveAndResize(new RectInt32(b.X, b.Y, b.Width, b.Height));
        }
        else
        {
            appWindow.Resize(new SizeInt32(
                NativeMethods.ScaleDipToPhysical(windowHandle, ExpandedWidthDip),
                NativeMethods.ScaleDipToPhysical(windowHandle, 620)));
            CenterOnActiveMonitor();
        }

        appWindow.Closing += OnAppWindowClosing;

        if (settings != null)
            ApplyTheme(settings.Theme);

        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        FilterPillHelper.ApplyFacetCounts(KindPillPanel, ViewModel.FacetCounts, ViewModel.EffectiveSelectedKind);
        RefreshQuickQueryBar();
        _ = UiErrorGuard.RunSafeAsync(() => ViewModel.EnsureTopLevelFoldersLoadedAsync(), "QuickSearchWindow.LoadTopLevelFolders");
        ViewModel.PropertyChanged += OnQuickViewModelPropertyChanged;
        Activated += OnWindowActivated;
        UpdateWindowMode();
    }

    private void OnQuickViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickSearchViewModel.Query))
            DispatcherQueue?.TryEnqueue(RefreshQuickQueryBar);
        if (e.PropertyName is nameof(QuickSearchViewModel.SelectedKind) or nameof(QuickSearchViewModel.EffectiveSelectedKind))
            DispatcherQueue?.TryEnqueue(() =>
            {
                FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
                FilterPillHelper.ApplyFacetCounts(KindPillPanel, ViewModel.FacetCounts, ViewModel.EffectiveSelectedKind);
                UpdateWindowMode();
            });
        if (e.PropertyName == nameof(QuickSearchViewModel.FacetCounts))
            DispatcherQueue?.TryEnqueue(() => FilterPillHelper.ApplyFacetCounts(KindPillPanel, ViewModel.FacetCounts, ViewModel.EffectiveSelectedKind));
        if (e.PropertyName == nameof(QuickSearchViewModel.ViewState))
            DispatcherQueue?.TryEnqueue(UpdateWindowMode);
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
        quickWebPreview.Dispose(QuickWebHost);
        imeTracker.Detach(SearchBox);
        Close();
    }

    internal void ReleaseIdleResources(TimeSpan webViewIdleThreshold, bool forceWebView = false)
    {
        if (isExiting) return;
        bool force = forceWebView || !appWindow.IsVisible;
        quickWebPreview.ReleaseIfIdle(QuickWebHost, webViewIdleThreshold, force);
        if (force)
        {
            if (QuickDocumentRasterImage != null) QuickDocumentRasterImage.Source = null;
            if (QuickHeroImage != null) QuickHeroImage.Source = null;
        }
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
            int expandedH = NativeMethods.ScaleDipToMonitorPoint(centerX, centerY, ExpandedHeightDip, windowHandle);
            expandedH = Math.Min(expandedH, Math.Max(280, workArea.Height - 32));
            anchorCenterX = centerX;
            anchorTopY = workArea.Y + Math.Max(40, (workArea.Height - expandedH) / 3);
            lastWindowWidthDip = 0;
            lastWindowHeightDip = 0;
            UpdateWindowMode();
        }
    }

    private void UpdateWindowMode()
    {
        if (isExiting) return;
        bool capsule = ViewModel.IsIdle && string.IsNullOrEmpty(ViewModel.EffectiveSelectedKind);
        if (KindFilterRow != null)
            KindFilterRow.Visibility = capsule ? Visibility.Collapsed : Visibility.Visible;
        if (ListCol != null && DividerCol != null && PreviewCol != null)
        {
            if (capsule)
            {
                ListCol.MinWidth = 0;
                ListCol.Width = new GridLength(1, GridUnitType.Star);
                DividerCol.Width = new GridLength(0);
                PreviewCol.Width = new GridLength(0);
            }
            else
            {
                ListCol.MinWidth = 300;
                ListCol.Width = new GridLength(4.2, GridUnitType.Star);
                DividerCol.Width = new GridLength(1);
                PreviewCol.Width = new GridLength(5.8, GridUnitType.Star);
            }
        }
        if (SplitDivider != null)
            SplitDivider.Visibility = capsule ? Visibility.Collapsed : Visibility.Visible;
        if (RightStageGrid != null)
            RightStageGrid.Visibility = capsule ? Visibility.Collapsed : Visibility.Visible;

        int targetWDip = capsule ? CapsuleWidthDip : ExpandedWidthDip;
        int targetHDip = capsule ? (ViewModel.History.Items.Count > 0 ? 320 : 185) : ExpandedHeightDip;
        DisplayArea? displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
        if (displayArea is null) return;
        var workArea = displayArea.WorkArea;
        int refX = anchorCenterX != 0 ? anchorCenterX : workArea.X + workArea.Width / 2;
        int refY = anchorTopY != 0 ? anchorTopY : workArea.Y + workArea.Height / 4;
        double dpiScale = NativeMethods.ScaleDipToMonitorPoint(refX, refY, 1000, windowHandle) / 1000.0;
        var bounds = WindowDpiBoundsHelper.ComputeClampedWindowBounds(
            workArea.X, workArea.Y, workArea.Width, workArea.Height,
            targetWDip, targetHDip, dpiScale, refX, refY);
        if (ListCol != null && !capsule)
            ListCol.MinWidth = bounds.ListColMinWidthDip;
        if (targetWDip == lastWindowWidthDip && targetHDip == lastWindowHeightDip) return;
        lastWindowWidthDip = targetWDip;
        lastWindowHeightDip = targetHDip;
        appWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }

    public void ShowAndFocus()
    {
        if (isExiting) return;
        ViewModel.WarmupForInteractiveIntent();
        CenterOnActiveMonitor();
        RootGrid.Opacity = 0;
        appWindow.Show();
        Activate();
        CompositionMotionHelper.PlayPanelEntrance(RootGrid, ExpandedWidthDip);
        RootGrid.Opacity = 1;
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
        if (isExiting || isSharing || isDragging) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
            HidePanel();
    }

    private static bool IsModifierDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Guard active Chinese/CJK IME composition so Enter/Esc/Up/Down/Tab never steal input candidates.
        if (imeTracker.ShouldBypassShortcut(e)) return;

        bool ctrl = IsModifierDown(VirtualKey.Control);
        bool shift = IsModifierDown(VirtualKey.Shift);
        bool alt = IsModifierDown(VirtualKey.Menu);

        if (alt && !ctrl && !shift && e.Key == VirtualKey.R && ViewModel.HasPendingSemanticRefinement)
        {
            e.Handled = true;
            ViewModel.ApplyPendingSemanticRefinement();
            return;
        }

        if (alt && !ctrl && !shift && e.Key == VirtualKey.K && ViewModel.SelectedItem is not null)
        {
            e.Handled = true;
            ShowQuickActionsFlyout();
            return;
        }

        if (ctrl && shift && !alt && e.Key == VirtualKey.Y && ViewModel.SelectedItem is not null)
        {
            e.Handled = true;
            CopySelectedCitation();
            return;
        }

        // Preserve bare Tab for standard WCAG 2.1.2 keyboard focus traversal;
        // accept suggestions/scope folder with Alt+Tab instead.
        if (e.Key == VirtualKey.Tab && alt && !ctrl && !shift)
        {
            var suggestions = QueryTokenHelper.GetSuggestions(ViewModel.Query, ViewModel.TopLevelFolders);
            if (suggestions.Count > 0)
            {
                e.Handled = true;
                ApplyQuickSuggestion(suggestions[0].ReplacementQuery);
                return;
            }
            if (ViewModel.SelectedItem is { IsFolder: true } folder)
            {
                e.Handled = true;
                ScopeQuickIntoFolder(folder);
                return;
            }
        }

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
            ViewModel.MarkUserNavigated();
            var idx = ViewModel.Hits.IndexOf(item);
            if (idx >= 0) ViewModel.SelectedIndex = idx;
            SearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnResultsDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (FileDragHelper.ConfigureDrag(e))
            isDragging = true;
    }

    private void OnResultsDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => isDragging = false;

    private void OnApplyPendingRefinementClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ApplyPendingSemanticRefinement();
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnCopyQuickTsvClick(object sender, RoutedEventArgs e)
    {
        if (currentQuickTable is null) return;
        if (UiErrorGuard.TrySetClipboardText(SpreadsheetExcerptParser.FormatAsTsv(currentQuickTable), "QuickSearchWindow.CopyQuickTsv", out var err))
            ViewModel.StatusText = "已复制表格（TSV）到剪贴板";
        else
            ViewModel.StatusText = "复制表格失败：" + err;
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

    private int lastQuickSelectedIndex = -1;
    private long lastQuickSelectionTick;

    private async Task UpdateQuickPreviewAsync(SearchItemViewModel? selected)
    {
        if (isExiting) return;
        // Deduplicate back-to-back PropertyChanged + SelectionChanged triggers for the same item.
        if (ReferenceEquals(currentQuickPreviewItem, selected) && selected is not null)
            return;
        currentQuickPreviewItem = selected;

        var nextCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref quickPreviewCts, nextCts);
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            oldCts.Dispose();
        }
        var ct = nextCts.Token;

        // Avoid blanking cached raster frames synchronously before checking if the new item is null/folder.
        if (selected is null || selected.IsFolder)
        {
            if (QuickDocumentRasterImage != null)
            {
                QuickDocumentRasterImage.Source = null;
                QuickDocumentRasterImage.Visibility = Visibility.Collapsed;
            }
            quickWebPreview.Hide(QuickWebHost);
            currentQuickTable = null;
            if (QuickSpreadsheetCard != null)
                QuickSpreadsheetCard.Visibility = Visibility.Collapsed;
            if (QuickDocumentCanvas != null)
                QuickDocumentCanvas.Visibility = Visibility.Collapsed;
            if (QuickMetadataFallback != null)
                QuickMetadataFallback.Visibility = Visibility.Collapsed;
            if (QuickHeroImage != null) QuickHeroImage.Source = null;
            return;
        }
        quickWebPreview.Hide(QuickWebHost);
        currentQuickTable = null;
        if (QuickSpreadsheetCard != null)
            QuickSpreadsheetCard.Visibility = Visibility.Collapsed;
        if (QuickDocumentCanvas != null)
            QuickDocumentCanvas.Visibility = selected.HasTextExcerptVisibility;
        if (QuickMetadataFallback != null)
            QuickMetadataFallback.Visibility = selected.MetadataFallbackCardVisibility;
        if (QuickTier2Metadata != null)
            QuickTier2Metadata.Visibility = selected.MetadataFallbackCardVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Visible;

        long nowTick = Environment.TickCount64;
        bool rapidBurst = (nowTick - lastQuickSelectionTick) < 50;
        lastQuickSelectionTick = nowTick;

        if (SpreadsheetGridBuilder.IsSpreadsheetItem(selected)
            && SpreadsheetExcerptParser.TryParse(selected.CanvasExcerptText, out var parsedTable)
            && parsedTable is not null)
        {
            currentQuickTable = parsedTable;
            if (QuickSheetTitle != null)
                QuickSheetTitle.Text = string.IsNullOrWhiteSpace(selected.LocationDisplay) ? "工作表命中数据" : selected.LocationDisplay;
            SpreadsheetGridBuilder.Populate(QuickSpreadsheetGrid, parsedTable, ViewModel.Query, RootGrid);
            if (QuickSpreadsheetCard != null) QuickSpreadsheetCard.Visibility = Visibility.Visible;
            if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = Visibility.Collapsed;
            CompositionMotionHelper.PlaySubtleFadeSlide(QuickSpreadsheetCard, 4f);
            return;
        }

        if (selected.IsImageVisibility == Visibility.Visible && File.Exists(selected.Path))
        {
            try
            {
                if (rapidBurst && !ViewModel.HasCachedPreview(selected, null))
                    await Task.Delay(25, ct);
                var bmp = await UiErrorGuard.LoadUnlockedBitmapAsync(selected.Path, 640, ct);
                if (ct.IsCancellationRequested) return;
                if (bmp is not null && QuickHeroImage != null)
                {
                    QuickHeroImage.Source = bmp;
                    CompositionMotionHelper.PlaySubtleFadeSlide(QuickHeroImage, 4f);
                    ScheduleDirectionalQuickNeighborPrefetch(selected, ct);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { WinSight.Core.Diagnostics.AppLog.Warn("QuickSearchWindow.UpdateQuickPreviewAsync", ex); }
            return;
        }

        if (selected.IsDocumentVisibility == Visibility.Visible && QuickDocumentRasterImage != null)
        {
            ISourcePreview? preview = null;
            Task<string?>? webHtmlTask = null;
            Task<byte[]?>? thumbTask = null;
            bool placeholderShown = false;
            bool webDark = RootGrid.ActualTheme == ElementTheme.Dark;
            try
            {
                if (rapidBurst && !ViewModel.HasCachedPreview(selected, null))
                    await Task.Delay(25, ct);
                if (RichDocumentPreviewService.IsMarkdownPath(selected.Path) && File.Exists(selected.Path))
                {
                    string mdPath = selected.Path;
                    string mdQuery = ViewModel.Query;
                    string mdText = await Task.Run(() =>
                    {
                        const int maxBytes = 512 * 1024;
                        using var fs = new FileStream(mdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
                        int toRead = (int)Math.Min(fs.Length, maxBytes);
                        if (toRead <= 0) return string.Empty;
                        var buf = new byte[toRead];
                        int read = 0;
                        while (read < toRead)
                        {
                            int n = fs.Read(buf, read, toRead - read);
                            if (n == 0) break;
                            read += n;
                        }
                        return read > 0 ? MarkdownHtmlRenderer.DecodeFileBytes(buf.AsSpan(0, read).ToArray()) : string.Empty;
                    }, ct);
                    if (!ct.IsCancellationRequested && QuickExcerptScroll != null && !string.IsNullOrEmpty(mdText))
                    {
                        var nativeMd = MarkdownNativeRenderer.BuildPreviewElement(mdText, mdQuery, RootGrid, out _);
                        QuickExcerptScroll.Content = nativeMd;
                        QuickExcerptScroll.Visibility = Visibility.Visible;
                        if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = Visibility.Visible;
                    }
                }
                else if (RichDocumentPreviewService.IsHtmlPath(selected.Path) && File.Exists(selected.Path))
                {
                    string queryText = ViewModel.Query;
                    webHtmlTask = Task.Run(() => RichDocumentPreviewService.BuildPreviewHtmlAsync(selected.Path, webDark, queryText, ct), ct);
                }
                else if (QuickExcerptScroll != null && !ReferenceEquals(QuickExcerptScroll.Content, QuickCanvasExcerptBlock))
                {
                    QuickExcerptScroll.Content = QuickCanvasExcerptBlock;
                }
                var previewTask = ViewModel.PreviewAsync(selected, ct);
                if (!ViewModel.HasCachedPreview(selected, null) && UiErrorGuard.IsOoxmlPlaceholderCandidate(selected.Path))
                {
                    thumbTask = Task.Run(() => UiErrorGuard.TryExtractOoxmlThumbnailBytes(selected.Path, ct), ct);
                    var firstDone = await Task.WhenAny(previewTask, thumbTask);
                    if (firstDone == thumbTask && !previewTask.IsCompleted && !ct.IsCancellationRequested)
                    {
                        byte[]? thumbBytes = await thumbTask;
                        if (await UiErrorGuard.DecodeThumbnailBitmapAsync(thumbBytes, ct) is { } placeholderBmp
                            && !previewTask.IsCompleted && !ct.IsCancellationRequested)
                        {
                            QuickDocumentRasterImage.Source = placeholderBmp;
                            QuickDocumentRasterImage.Visibility = Visibility.Visible;
                            if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = Visibility.Visible;
                            if (QuickMetadataFallback != null) QuickMetadataFallback.Visibility = Visibility.Collapsed;
                            if (QuickTier2Metadata != null) QuickTier2Metadata.Visibility = Visibility.Visible;
                            placeholderShown = true;
                        }
                    }
                }
                preview = await previewTask;
                if (ct.IsCancellationRequested) return;
                if (preview.RasterPath is { } rasterPath && File.Exists(rasterPath))
                {
                    int decodeW = Math.Clamp((int)Math.Ceiling(520 * (RootGrid.XamlRoot?.RasterizationScale ?? 1.0)), 480, 960);
                    if (preview.PixelWidth > 0 && decodeW > preview.PixelWidth) decodeW = preview.PixelWidth;
                    var bitmap = new BitmapImage { DecodePixelWidth = decodeW, DecodePixelType = DecodePixelType.Physical };
                    await using (var file = new FileStream(rasterPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        using IRandomAccessStream stream = file.AsRandomAccessStream();
                        await bitmap.SetSourceAsync(stream);
                    }
                    if (ct.IsCancellationRequested) return;
                    QuickDocumentRasterImage.Source = bitmap;
                    QuickDocumentRasterImage.Visibility = Visibility.Visible;
                    CompositionMotionHelper.PlaySubtleFadeSlide(QuickDocumentCanvas, 4f);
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
                else
                {
                    if (placeholderShown)
                    {
                        QuickDocumentRasterImage.Source = null;
                        QuickDocumentRasterImage.Visibility = Visibility.Collapsed;
                    }
                    bool showedWeb = false;
                    if (webHtmlTask is not null)
                    {
                        string? webHtml = null;
                        try { webHtml = await webHtmlTask; }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { WinSight.Core.Diagnostics.AppLog.Warn("Parallel rich HTML preview build failed; falling back to text excerpt.", ex); }
                        if (!ct.IsCancellationRequested && webHtml is not null
                            && await quickWebPreview.ShowHtmlAsync(QuickWebHost, webHtml, webDark, ct))
                        {
                            showedWeb = true;
                            if (QuickWebHost != null) QuickWebHost.Visibility = Visibility.Visible;
                            if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = Visibility.Visible;
                            if (QuickMetadataFallback != null) QuickMetadataFallback.Visibility = Visibility.Collapsed;
                            if (QuickTier2Metadata != null) QuickTier2Metadata.Visibility = Visibility.Visible;
                            if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Collapsed;
                            CompositionMotionHelper.PlaySubtleFadeSlide(QuickDocumentCanvas, 4f);
                        }
                    }
                    if (!showedWeb)
                    {
                        string displayExcerpt = !string.IsNullOrWhiteSpace(preview.Excerpt)
                            ? preview.Excerpt
                            : (selected.CanvasExcerptText ?? string.Empty);
                        if (!string.IsNullOrWhiteSpace(displayExcerpt))
                        {
                            if (QuickCanvasExcerptBlock != null)
                            {
                                QuickCanvasExcerptBlock.Text = displayExcerpt;
                                TextHighlightHelper.ApplyTextHighlighters(QuickCanvasExcerptBlock, ViewModel.Query);
                            }
                            if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = Visibility.Visible;
                            if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Visible;
                            if (QuickMetadataFallback != null) QuickMetadataFallback.Visibility = Visibility.Collapsed;
                            if (QuickTier2Metadata != null) QuickTier2Metadata.Visibility = Visibility.Visible;
                        }
                        else if (placeholderShown)
                        {
                            if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = selected.HasTextExcerptVisibility;
                            if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Collapsed;
                            if (QuickMetadataFallback != null) QuickMetadataFallback.Visibility = selected.MetadataFallbackCardVisibility;
                            if (QuickTier2Metadata != null) QuickTier2Metadata.Visibility = selected.MetadataFallbackCardVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                        }
                    }
                }
                ScheduleDirectionalQuickNeighborPrefetch(selected, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                WinSight.Core.Diagnostics.AppLog.Warn("QuickSearchWindow.UpdateQuickPreviewAsync.Document", ex);
                if (placeholderShown && !ct.IsCancellationRequested)
                {
                    QuickDocumentRasterImage.Source = null;
                    QuickDocumentRasterImage.Visibility = Visibility.Collapsed;
                    if (QuickDocumentCanvas != null) QuickDocumentCanvas.Visibility = selected.HasTextExcerptVisibility;
                    if (QuickExcerptScroll != null) QuickExcerptScroll.Visibility = Visibility.Visible;
                    if (QuickMetadataFallback != null) QuickMetadataFallback.Visibility = selected.MetadataFallbackCardVisibility;
                    if (QuickTier2Metadata != null) QuickTier2Metadata.Visibility = selected.MetadataFallbackCardVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                }
            }
            finally
            {
                if (webHtmlTask is { IsCompleted: false } or { IsFaulted: true })
                    _ = webHtmlTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                if (thumbTask is { IsCompleted: false } or { IsFaulted: true })
                    _ = thumbTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                if (preview is not null)
                {
                    try { await preview.DisposeAsync(); } catch { }
                }
            }
        }
    }

    private void ScheduleDirectionalQuickNeighborPrefetch(SearchItemViewModel selected, CancellationToken ct)
    {
        int curIdx = ViewModel.Hits.IndexOf(selected);
        if (curIdx < 0) return;
        int dir = (lastQuickSelectedIndex >= 0 && curIdx != lastQuickSelectedIndex) ? Math.Sign(curIdx - lastQuickSelectedIndex) : 1;
        lastQuickSelectedIndex = curIdx;
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(ViewModel.SelectedItem, selected)) return;
            int queued = 0;
            for (int offset = 1; offset <= 4 && queued < 2; offset++)
            {
                int idx = curIdx + offset * dir;
                if ((uint)idx >= (uint)ViewModel.Hits.Count) break;
                var candidate = ViewModel.Hits[idx];
                if (candidate.IsFolder) continue;
                var ext = Path.GetExtension(candidate.Path).TrimStart('.').ToLowerInvariant();
                if (ext is "docx" or "doc" or "pptx" or "ppt" or "xlsx" or "xls") continue;
                ViewModel.PrefetchPreview(candidate);
                queued++;
            }
        });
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

    private void RefreshQuickQueryBar()
    {
        if (QuickTokenAndSuggestBar is null || QuickActiveTokenPanel is null || QuickSuggestPanel is null) return;
        QueryBarHelper.RenderTokenAndSuggestionBar(
            QuickTokenAndSuggestBar,
            QuickActiveTokenPanel,
            QuickSuggestPanel,
            ViewModel.Query,
            ViewModel.TopLevelFolders,
            RemoveQuickToken,
            ApplyQuickSuggestion);
    }

    private void RemoveQuickToken(string rawToken)
    {
        ViewModel.Query = QueryTokenHelper.RemoveToken(ViewModel.Query, rawToken);
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectionStart = SearchBox.Text?.Length ?? 0;
    }

    private void ApplyQuickSuggestion(string replacementQuery)
    {
        ViewModel.Query = replacementQuery;
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectionStart = SearchBox.Text?.Length ?? 0;
    }

    private void ScopeQuickIntoFolder(SearchItemViewModel folder)
    {
        ViewModel.ScopeIntoFolder(folder);
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectionStart = SearchBox.Text?.Length ?? 0;
    }

    private void CopySelectedCitation()
    {
        if (ViewModel.SelectedItem is not { } item) return;
        var text = CitationFormatter.FormatCitation(item.FileName, item.LocationDisplay, item.Excerpt, item.Path);
        if (UiErrorGuard.TrySetClipboardText(text, "QuickSearchWindow.CopyCitation", out var err))
            ViewModel.StatusText = "已复制带出处引用到剪贴板";
        else
            ViewModel.StatusText = "复制引用失败：" + err;
    }

    private void CopySelectedImage()
    {
        if (ViewModel.SelectedItem is not { } item) return;
        _ = UiErrorGuard.RunSafeAsync(async () =>
        {
            var (ok, err) = await WorkflowActionHelper.TryCopyImageBitmapAsync(item.Path);
            ViewModel.StatusText = ok ? "已复制图片到剪贴板" : $"复制图片失败：{err}";
        }, "QuickSearchWindow.CopyImage");
    }

    private void OpenSelectedTerminal()
    {
        if (ViewModel.SelectedItem is not { } item) return;
        var (ok, err) = WorkflowActionHelper.TryOpenTerminalInFolder(item.Path, item.IsFolder);
        if (ok)
        {
            ViewModel.StatusText = "已在终端中打开所在目录";
            HidePanel();
        }
        else
        {
            ViewModel.StatusText = "打开终端失败：" + err;
        }
    }

    private void OnQuickActionsClick(object sender, RoutedEventArgs e) => ShowQuickActionsFlyout();

    private void ShowQuickActionsFlyout()
    {
        if (ViewModel.SelectedItem is not { } item || QuickActionsBtn is null) return;
        var flyout = WorkflowActionHelper.BuildActionMenuFlyout(
            item,
            currentQuickTable,
            onOpen: () => OnQuickOpenHeroClick(this, new RoutedEventArgs()),
            onReveal: () => OnQuickRevealClick(this, new RoutedEventArgs()),
            onCopyPath: () => CopySelected(copyExcerpt: false),
            onCopyCitation: CopySelectedCitation,
            onCopyExcerpt: () => CopySelected(copyExcerpt: true),
            onPreview: null,
            onCopyTsv: currentQuickTable is null ? null : () => OnCopyQuickTsvClick(this, new RoutedEventArgs()),
            onCopyMarkdown: currentQuickTable is null ? null : () =>
            {
                if (currentQuickTable is null) return;
                if (UiErrorGuard.TrySetClipboardText(SpreadsheetExcerptParser.FormatAsMarkdown(currentQuickTable), "QuickSearchWindow.CopyMarkdown", out var err))
                    ViewModel.StatusText = "已复制 Markdown 表格到剪贴板";
                else
                    ViewModel.StatusText = "复制 Markdown 失败：" + err;
            },
            onCopyImage: item.IsImageVisibility == Visibility.Visible ? CopySelectedImage : null,
            onScopeFolder: item.IsFolder ? () => ScopeQuickIntoFolder(item) : null,
            onOpenTerminal: OpenSelectedTerminal,
            onShare: () => OnQuickShareClick(this, new RoutedEventArgs()));
        flyout.ShowAt(QuickActionsBtn);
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

using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.Views;

public sealed partial class SearchPage : Page
{
    public QuickSearchViewModel ViewModel { get; }
    private WeakReference<Control>? previewReturnFocus;
    private bool previewSessionOpen;
    private bool closingPreview;
    private CancellationTokenSource? heroPreviewCts;
    private readonly SearchLayoutStore layout;
    private const double CompactWidth = 700;
    private bool compact, showingDetail;
    private int heroCurrentPage = 1;
    private int? heroTotalPages;
    private SearchItemViewModel? currentHeroItem;
    private bool heroStageInitialized;
    private bool heroFitToPage = true;
    private int heroRasterPixelWidth;
    private int heroRasterPixelHeight;
    private List<SearchItemViewModel> heroFileHits = [];
    private int heroFileHitIndex;
    private int lastHeroSelectedIndex = -1;
    private long lastHeroSelectionTick;
    private ParsedSpreadsheetTable? currentHeroTable;
    private bool heroPreferTextView;
    private bool heroHasRaster;
    private bool heroHasWeb;
    private bool heroHasText;
    private readonly SandboxedWebPreviewHost heroWebPreview = new();
    private readonly ImeCompositionTracker imeTracker = new();
    private bool previewZenMode;

    /// <summary>Hosts that drive the page headlessly (tests) turn the one-time tip off.</summary>
    internal bool FirstRunTipEnabled { get; set; } = true;

    public SearchPage(IDesktopBackend backend, AppSettings? settings = null, string? dataDirectory = null, SearchLayoutStore? layoutStore = null)
    {
        var stateDirectory = dataDirectory ?? CommandLineParser.DefaultDataDirectory;
        layout = layoutStore ?? new SearchLayoutStore(SearchLayoutStore.FileIn(stateDirectory));
        ViewModel = new QuickSearchViewModel(backend, history: SearchHistoryStore.ForDirectory(stateDirectory));
        InitializeComponent();
        SourcePreview.AttachSharedWebPreviewHost(heroWebPreview);
        ViewModel.SetThemeAnchor(this);
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        FilterPillHelper.ApplyFacetCounts(KindPillPanel, ViewModel.FacetCounts, ViewModel.EffectiveSelectedKind);
        RefreshSearchQueryBar();
        _ = UiErrorGuard.RunSafeAsync(() => ViewModel.EnsureTopLevelFoldersLoadedAsync(), "SearchPage.LoadTopLevelFolders");
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickSearchViewModel.Query))
            DispatcherQueue?.TryEnqueue(RefreshSearchQueryBar);
        if (e.PropertyName == nameof(QuickSearchViewModel.IsLoading) && !ViewModel.IsLoading)
            DispatcherQueue?.TryEnqueue(AnnounceStatus);
        if (e.PropertyName is nameof(QuickSearchViewModel.SelectedKind) or nameof(QuickSearchViewModel.EffectiveSelectedKind))
            DispatcherQueue?.TryEnqueue(() =>
            {
                FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
                FilterPillHelper.ApplyFacetCounts(KindPillPanel, ViewModel.FacetCounts, ViewModel.EffectiveSelectedKind);
            });
        if (e.PropertyName == nameof(QuickSearchViewModel.FacetCounts))
            DispatcherQueue?.TryEnqueue(() => FilterPillHelper.ApplyFacetCounts(KindPillPanel, ViewModel.FacetCounts, ViewModel.EffectiveSelectedKind));
        if (e.PropertyName == nameof(QuickSearchViewModel.SelectedItem))
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                BuildHeroFileHitList(ViewModel.SelectedItem);
                UpdateHeroStage(ViewModel.SelectedItem);
            });
        }
    }

    private void AnnounceStatus()
    {
        if (StatusLine is null || string.IsNullOrEmpty(ViewModel.StatusText)) return;
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(StatusLine)
            ?? Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(StatusLine);
        peer?.RaiseNotificationEvent(
            Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationKind.ActionCompleted,
            Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationProcessing.ImportantMostRecent,
            ViewModel.StatusText, "WinSightSearchStatus");
    }

    private void OnResultsContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not SearchItemViewModel item) return;
        if (args.InRecycleQueue) { item.CancelThumbnail(); return; }
        item.AttachThemeAnchor(this);
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root)
        {
            if (root.FindName("TierATitle") is TextBlock tierA)
                TextHighlightHelper.ApplyInlineHighlights(tierA, item.RowTitle, item.HighlightQuery, emphasizeBaseWeight: true);
            if (root.FindName("TierBTitle") is TextBlock tierB)
                TextHighlightHelper.ApplyInlineHighlights(tierB, item.RowTitle, item.HighlightQuery, emphasizeBaseWeight: false);
            if (root.FindName("TierASubtitle") is TextBlock subA)
                TextHighlightHelper.ApplyInlineHighlights(subA, item.SubtitleText, item.HighlightQuery);
            if (root.FindName("TierBSubtitle") is TextBlock subB)
                TextHighlightHelper.ApplyInlineHighlights(subB, item.SubtitleText, item.HighlightQuery);
        }
        _ = item.EnsureThumbnailAsync();
    }

    private void OnFocusSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        FocusSearchBox();
    }

    internal void FocusSearchBox()
    {
        SearchBox.Focus(FocusState.Keyboard);
        InnerSearchTextBox()?.SelectAll();
    }

    private async void OnCopyAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        bool shiftHeld = IsKeyDown(VirtualKey.Shift);
        if (shiftHeld)
        {
            CopyExcerpt(ViewModel.SelectedItem);
            return;
        }
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (ViewModel.SelectedItem is { } item && await ViewModel.CopyHitAsync(item))
                ViewModel.StatusText = "已复制完整路径到剪贴板";
        }, "SearchPage.OnCopyAccelerator", ShowPreviewError);
    }

    private void OnRevealAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.SelectedItem is { } item) _ = ViewModel.RevealHitAsync(item);
    }

    private void OnResultsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            var selected = ViewModel.SelectedItem;
            UpdateHeroStage(selected);
            if (previewSessionOpen)
            {
                if (selected is not null)
                    _ = SourcePreview.ShowAsync(ViewModel, selected);
                else
                    _ = SourcePreview.ClearAsync();
            }
        });
    }

    private static readonly Windows.UI.ViewManagement.UISettings SystemUi = new();

    private void BuildHeroFileHitList(SearchItemViewModel? selected)
    {
        heroFileHits.Clear();
        heroFileHitIndex = 0;
        if (selected is null) return;

        var primary = selected.IsSecondary
            ? ViewModel.Hits.FirstOrDefault(h => !h.IsSecondary && string.Equals(h.Path, selected.Path, StringComparison.OrdinalIgnoreCase)) ?? selected
            : selected;
        heroFileHits.Add(primary);
        foreach (var more in primary.MoreHits)
            heroFileHits.Add(new SearchItemViewModel(more, null, isSecondary: true) { HighlightQuery = primary.HighlightQuery });

        if (selected.IsSecondary)
        {
            int idx = heroFileHits.FindIndex(h => h.Location == selected.Location && string.Equals(h.Excerpt, selected.Excerpt, StringComparison.Ordinal));
            if (idx >= 0) heroFileHitIndex = idx;
        }
    }

    private void UpdateHeroHitStepper()
    {
        if (HeroHitStepper is null || HeroHitText is null || HeroPrevHitBtn is null || HeroNextHitBtn is null) return;
        if (heroFileHits.Count > 1)
        {
            HeroHitStepper.Visibility = Visibility.Visible;
            HeroHitText.Text = $"命中 {heroFileHitIndex + 1} / {heroFileHits.Count}";
            HeroPrevHitBtn.IsEnabled = heroFileHitIndex > 0;
            HeroNextHitBtn.IsEnabled = heroFileHitIndex < heroFileHits.Count - 1;
        }
        else
        {
            HeroHitStepper.Visibility = Visibility.Collapsed;
        }
    }

    private void OnHeroPrevHitClick(object sender, RoutedEventArgs e)
    {
        if (heroFileHitIndex <= 0) return;
        heroFileHitIndex--;
        _ = UiErrorGuard.RunSafeAsync(() => LoadHeroStageAsync(heroFileHits[heroFileHitIndex], overridePage: null), "SearchPage.OnHeroPrevHitClick", ShowPreviewError);
    }

    private void OnHeroNextHitClick(object sender, RoutedEventArgs e)
    {
        if (heroFileHitIndex >= heroFileHits.Count - 1) return;
        heroFileHitIndex++;
        _ = UiErrorGuard.RunSafeAsync(() => LoadHeroStageAsync(heroFileHits[heroFileHitIndex], overridePage: null), "SearchPage.OnHeroNextHitClick", ShowPreviewError);
    }

    private void UpdateHeroViewModeControls()
    {
        if (HeroViewModePanel is null || HeroRasterModeBtn is null || HeroTextModeBtn is null) return;
        bool bothAvailable = (heroHasRaster || heroHasWeb) && heroHasText;
        HeroViewModePanel.Visibility = bothAvailable ? Visibility.Visible : Visibility.Collapsed;
        HeroRasterModeBtn.Content = heroHasWeb && !heroHasRaster ? "渲染" : "页图";
        HeroRasterModeBtn.IsChecked = !heroPreferTextView;
        HeroTextModeBtn.IsChecked = heroPreferTextView;

        if (bothAvailable)
        {
            if (heroHasWeb && !heroHasRaster)
            {
                if (DocumentWebHost != null)
                    DocumentWebHost.Visibility = heroPreferTextView ? Visibility.Collapsed : Visibility.Visible;
                if (DocumentExcerptScroll != null)
                    DocumentExcerptScroll.Visibility = heroPreferTextView ? Visibility.Visible : Visibility.Collapsed;
                if (HeroFitModeBtn != null)
                    HeroFitModeBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (DocumentRasterBorder != null)
                    DocumentRasterBorder.Visibility = heroPreferTextView ? Visibility.Collapsed : Visibility.Visible;
                if (DocumentExcerptScroll != null)
                    DocumentExcerptScroll.Visibility = heroPreferTextView ? Visibility.Visible : Visibility.Collapsed;
                if (HeroFitModeBtn != null)
                    HeroFitModeBtn.Visibility = heroPreferTextView ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }

    private void OnHeroRasterModeClick(object sender, RoutedEventArgs e)
    {
        heroPreferTextView = false;
        UpdateHeroViewModeControls();
        if (heroHasWeb && !heroHasRaster) SizeDocumentWebHost();
        else FitDocumentRasterToViewport();
    }

    private void OnHeroTextModeClick(object sender, RoutedEventArgs e)
    {
        heroPreferTextView = true;
        UpdateHeroViewModeControls();
    }

    private void OnCopyHeroTsvClick(object sender, RoutedEventArgs e)
    {
        if (currentHeroTable is null) return;
        if (UiErrorGuard.TrySetClipboardText(SpreadsheetExcerptParser.FormatAsTsv(currentHeroTable), "SearchPage.CopyHeroTsv", out var err))
            ViewModel.StatusText = "已复制表格（TSV）到剪贴板";
        else
            ShowPreviewError("复制表格失败：" + err);
    }

    private void OnCopyHeroMarkdownClick(object sender, RoutedEventArgs e)
    {
        if (currentHeroTable is null) return;
        if (UiErrorGuard.TrySetClipboardText(SpreadsheetExcerptParser.FormatAsMarkdown(currentHeroTable), "SearchPage.CopyHeroMarkdown", out var err))
            ViewModel.StatusText = "已复制 Markdown 表格到剪贴板";
        else
            ShowPreviewError("复制 Markdown 失败：" + err);
    }

    private void UpdateHeroStage(SearchItemViewModel? selected)
    {
        if (heroStageInitialized && !previewSessionOpen && ReferenceEquals(currentHeroItem, selected))
            return;
        heroPreferTextView = false;
        _ = UiErrorGuard.RunSafeAsync(() => LoadHeroStageAsync(selected, overridePage: null), "SearchPage.LoadHeroStageAsync", ShowPreviewError);
    }

    private async Task LoadHeroStageAsync(SearchItemViewModel? selected, int? overridePage)
    {
        heroStageInitialized = true;
        currentHeroItem = previewSessionOpen ? null : selected;
        heroPreviewCts?.Cancel();
        heroPreviewCts?.Dispose();
        heroPreviewCts = new CancellationTokenSource();
        var ct = heroPreviewCts.Token;

        UpdateHeroHitStepper();
        if (CanvasExcerptBlock != null)
            CanvasExcerptBlock.Text = selected?.CanvasExcerptText ?? string.Empty;
        ApplyQueryHighlights(CanvasExcerptBlock, ViewModel.Query);
        ApplyQueryHighlights(CodeExcerptBlock, ViewModel.Query);

        currentHeroTable = null;
        heroHasRaster = false;
        heroHasWeb = false;
        heroWebPreview.Hide(DocumentWebHost);
        heroHasText = !string.IsNullOrWhiteSpace(selected?.CanvasExcerptText);
        if (HeroSpreadsheetCard != null) HeroSpreadsheetCard.Visibility = Visibility.Collapsed;
        if (HeroViewModePanel != null) HeroViewModePanel.Visibility = Visibility.Collapsed;

        if (!overridePage.HasValue)
        {
            heroCurrentPage = 1;
            heroTotalPages = null;
            if (HeroPageStepper != null) HeroPageStepper.Visibility = Visibility.Collapsed;
        }

        if (DocumentRasterImage != null)
        {
            DocumentRasterImage.Source = null;
            DocumentRasterImage.Width = double.NaN;
            DocumentRasterImage.Height = double.NaN;
            heroRasterPixelWidth = 0;
            heroRasterPixelHeight = 0;
            if (HeroFitModeBtn != null) HeroFitModeBtn.Visibility = Visibility.Collapsed;
            if (DocumentRasterBorder != null) DocumentRasterBorder.Visibility = Visibility.Collapsed;
            else DocumentRasterImage.Visibility = Visibility.Collapsed;
            if (HeroDocumentCard != null)
                HeroDocumentCard.Padding = new Thickness(18, 14, 18, 14);
        }
        if (DocumentMetadataFallback != null)
            DocumentMetadataFallback.Visibility = selected?.MetadataFallbackCardVisibility ?? Visibility.Collapsed;
        if (DocumentExcerptScroll != null)
            DocumentExcerptScroll.Visibility = selected?.HasTextExcerptVisibility ?? Visibility.Collapsed;
        if (HeroDocumentCard != null)
            HeroDocumentCard.Visibility = selected?.IsDocumentVisibility ?? Visibility.Collapsed;
        if (HeroPreviewNotice != null) HeroPreviewNotice.Visibility = Visibility.Collapsed;
        if (PreviewLoadingPill != null) PreviewLoadingPill.Visibility = Visibility.Collapsed;

        if (selected is null || selected.IsFolder)
        {
            if (HeroPreviewImage != null) HeroPreviewImage.Source = null;
            return;
        }
        if (previewSessionOpen) return;

        long nowTick = Environment.TickCount64;
        bool rapidBurst = (nowTick - lastHeroSelectionTick) < 50;
        lastHeroSelectionTick = nowTick;

        if (!overridePage.HasValue
            && SpreadsheetGridBuilder.IsSpreadsheetItem(selected)
            && SpreadsheetExcerptParser.TryParse(selected.CanvasExcerptText, out var parsedTable)
            && parsedTable is not null)
        {
            currentHeroTable = parsedTable;
            if (HeroSheetTitle != null)
                HeroSheetTitle.Text = string.IsNullOrWhiteSpace(selected.LocationDisplay) ? "工作表命中数据" : selected.LocationDisplay;
            SpreadsheetGridBuilder.Populate(HeroSpreadsheetGrid, parsedTable, ViewModel.Query, this);
            if (HeroSpreadsheetCard != null) HeroSpreadsheetCard.Visibility = Visibility.Visible;
            if (HeroDocumentCard != null) HeroDocumentCard.Visibility = Visibility.Collapsed;
            CompositionMotionHelper.PlaySubtleFadeSlide(HeroSpreadsheetCard, 4f);
            return;
        }

        if (selected.IsImageVisibility == Visibility.Visible && File.Exists(selected.Path))
        {
            try
            {
                if (rapidBurst && !ViewModel.HasCachedPreview(selected, null))
                    await Task.Delay(25, ct);
                var bmp = await UiErrorGuard.LoadUnlockedBitmapAsync(selected.Path, 800, ct);
                if (ct.IsCancellationRequested) return;
                if (bmp is not null && HeroPreviewImage != null)
                {
                    HeroPreviewImage.Source = bmp;
                    CompositionMotionHelper.PlaySubtleFadeSlide(HeroPreviewImage, 4f);
                    ScheduleDirectionalHeroNeighborPrefetch(selected, ct);
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { AppLog.Warn("SearchPage.UpdateHeroPreviewAsync", ex); }
        }
        if (HeroPreviewImage != null) HeroPreviewImage.Source = null;

        if (selected.IsDocumentVisibility == Visibility.Visible && DocumentRasterImage != null)
        {
            ISourcePreview? preview = null;
            Task<string?>? webHtmlTask = null;
            Task<byte[]?>? thumbTask = null;
            bool placeholderShown = false;
            bool webDark = ActualTheme == ElementTheme.Dark;
            using var loadingBadgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                if (rapidBurst && !overridePage.HasValue && !ViewModel.HasCachedPreview(selected, overridePage))
                    await Task.Delay(25, ct);
                if (!overridePage.HasValue
                    && RichDocumentPreviewService.IsMarkdownPath(selected.Path)
                    && File.Exists(selected.Path))
                {
                    string mdPath = selected.Path;
                    string mdQuery = ViewModel.Query;
                    string mdText = await Task.Run(() => ReadBoundedMarkdownText(mdPath), ct);
                    if (!ct.IsCancellationRequested && DocumentExcerptScroll != null && !string.IsNullOrEmpty(mdText))
                    {
                        var nativeMd = MarkdownNativeRenderer.BuildPreviewElement(mdText, mdQuery, this, out var firstMatch);
                        DocumentExcerptScroll.Content = nativeMd;
                        DocumentExcerptScroll.Visibility = Visibility.Visible;
                        if (firstMatch is not null)
                            DispatcherQueue.TryEnqueue(() => firstMatch.StartBringIntoView());
                    }
                }
                else if (!overridePage.HasValue
                    && RichDocumentPreviewService.IsHtmlPath(selected.Path)
                    && File.Exists(selected.Path))
                {
                    string queryText = ViewModel.Query;
                    webHtmlTask = Task.Run(() => RichDocumentPreviewService.BuildPreviewHtmlAsync(selected.Path, webDark, queryText, ct), ct);
                }
                else if (DocumentExcerptScroll != null && CanvasExcerptBlock != null && !ReferenceEquals(DocumentExcerptScroll.Content, CanvasExcerptBlock))
                {
                    DocumentExcerptScroll.Content = CanvasExcerptBlock;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(250, loadingBadgeCts.Token);
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!loadingBadgeCts.IsCancellationRequested && PreviewLoadingPill != null)
                                PreviewLoadingPill.Visibility = Visibility.Visible;
                        });
                    }
                    catch (OperationCanceledException) { }
                }, loadingBadgeCts.Token);

                var previewTask = overridePage.HasValue
                    ? ViewModel.PreviewPageAsync(selected, overridePage.Value, ct)
                    : ViewModel.PreviewAsync(selected, ct);
                if (!overridePage.HasValue && !ViewModel.HasCachedPreview(selected, null)
                    && UiErrorGuard.IsOoxmlPlaceholderCandidate(selected.Path))
                {
                    thumbTask = Task.Run(() => UiErrorGuard.TryExtractOoxmlThumbnailBytes(selected.Path, ct), ct);
                    var firstDone = await Task.WhenAny(previewTask, thumbTask);
                    if (firstDone == thumbTask && !previewTask.IsCompleted && !ct.IsCancellationRequested)
                    {
                        byte[]? thumbBytes = await thumbTask;
                        if (await UiErrorGuard.DecodeThumbnailBitmapAsync(thumbBytes, ct) is { } placeholderBmp
                            && !previewTask.IsCompleted && !ct.IsCancellationRequested)
                        {
                            DocumentRasterImage.Source = placeholderBmp;
                            if (DocumentRasterBorder != null) DocumentRasterBorder.Visibility = Visibility.Visible;
                            else DocumentRasterImage.Visibility = Visibility.Visible;
                            if (DocumentExcerptScroll != null) DocumentExcerptScroll.Visibility = Visibility.Collapsed;
                            if (DocumentMetadataFallback != null) DocumentMetadataFallback.Visibility = Visibility.Collapsed;
                            placeholderShown = true;
                        }
                    }
                }
                preview = await previewTask;
                loadingBadgeCts.Cancel();
                if (PreviewLoadingPill != null) PreviewLoadingPill.Visibility = Visibility.Collapsed;
                if (ct.IsCancellationRequested) return;

                heroCurrentPage = preview.PageNumber;
                heroTotalPages = preview.TotalPages;
                UpdateHeroPageStepper();

                if (preview.RasterPath is { } rasterPath && File.Exists(rasterPath))
                {
                    double heroDipW = DocumentRasterBorder?.ActualWidth ?? 0;
                    if (heroDipW <= 0) heroDipW = HeroDocumentCard?.ActualWidth ?? 0;
                    if (heroDipW <= 0) heroDipW = 760;
                    double dpiScale = XamlRoot?.RasterizationScale ?? 1.0;
                    int maxNativeW = preview.PixelWidth > 0 ? preview.PixelWidth : 1600;
                    int decodeW = Math.Clamp((int)Math.Ceiling(heroDipW * dpiScale), 640, Math.Max(640, maxNativeW));
                    if (preview.PixelWidth > 0 && decodeW > preview.PixelWidth) decodeW = preview.PixelWidth;
                    var bitmap = new BitmapImage { DecodePixelWidth = decodeW, DecodePixelType = DecodePixelType.Physical };
                    await using (var file = new FileStream(path: rasterPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        using IRandomAccessStream stream = file.AsRandomAccessStream();
                        await bitmap.SetSourceAsync(stream);
                    }

                    if (ct.IsCancellationRequested) return;

                    DocumentRasterImage.Source = bitmap;
                    heroHasRaster = true;
                    if (DocumentRasterBorder != null) DocumentRasterBorder.Visibility = Visibility.Visible;
                    else DocumentRasterImage.Visibility = Visibility.Visible;
                    if (DocumentExcerptScroll != null) DocumentExcerptScroll.Visibility = Visibility.Collapsed;
                    if (DocumentMetadataFallback != null) DocumentMetadataFallback.Visibility = Visibility.Collapsed;
                    if (!preview.SourceCurrent && HeroPreviewNotice != null && HeroPreviewNoticeText != null && !string.IsNullOrWhiteSpace(preview.Notice))
                    {
                        HeroPreviewNoticeText.Text = preview.Notice;
                        HeroPreviewNotice.Visibility = Visibility.Visible;
                    }
                    heroRasterPixelWidth = preview.PixelWidth;
                    heroRasterPixelHeight = preview.PixelHeight;
                    if (HeroFitModeBtn != null)
                    {
                        HeroFitModeBtn.Content = heroFitToPage ? "适宽" : "整页";
                        HeroFitModeBtn.Visibility = Visibility.Visible;
                    }
                    if (HeroDocumentCard != null)
                    {
                        HeroDocumentCard.Padding = new Thickness(12, 10, 12, 10);
                    }
                    if (!string.IsNullOrWhiteSpace(preview.Excerpt) && CanvasExcerptBlock != null)
                    {
                        CanvasExcerptBlock.Text = preview.Excerpt;
                        ApplyQueryHighlights(CanvasExcerptBlock, ViewModel.Query);
                        heroHasText = true;
                    }
                    UpdateHeroViewModeControls();
                    FitDocumentRasterToViewport();
                    DocumentRasterScroll?.ChangeView(0, 0, 1.0f, true);
                    CompositionMotionHelper.PlaySubtleFadeSlide(DocumentRasterBorder, 4f);
                    if (heroTotalPages is { } max && heroCurrentPage < max)
                        ViewModel.PrefetchPreview(selected, heroCurrentPage + 1);
                    if (!overridePage.HasValue)
                        ScheduleDirectionalHeroNeighborPrefetch(selected, ct);
                }
                else
                {
                    if (placeholderShown)
                    {
                        DocumentRasterImage.Source = null;
                        if (DocumentRasterBorder != null) DocumentRasterBorder.Visibility = Visibility.Collapsed;
                        else DocumentRasterImage.Visibility = Visibility.Collapsed;
                    }
                    if (!string.IsNullOrWhiteSpace(preview.Excerpt) && CanvasExcerptBlock != null)
                    {
                        CanvasExcerptBlock.Text = preview.Excerpt;
                        ApplyQueryHighlights(CanvasExcerptBlock, ViewModel.Query);
                        heroHasText = true;
                    }
                    if (webHtmlTask is not null)
                    {
                        string? webHtml = null;
                        try { webHtml = await webHtmlTask; }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { AppLog.Warn("Parallel rich HTML preview build failed; falling back to text excerpt.", ex); }
                        if (!ct.IsCancellationRequested && webHtml is not null
                            && await heroWebPreview.ShowHtmlAsync(DocumentWebHost, webHtml, webDark, ct))
                        {
                            heroHasWeb = true;
                            if (DocumentMetadataFallback != null) DocumentMetadataFallback.Visibility = Visibility.Collapsed;
                            if (DocumentWebHost != null) DocumentWebHost.Visibility = heroPreferTextView ? Visibility.Collapsed : Visibility.Visible;
                            if (DocumentExcerptScroll != null) DocumentExcerptScroll.Visibility = heroPreferTextView ? Visibility.Visible : Visibility.Collapsed;
                            if (!preview.SourceCurrent && HeroPreviewNotice != null && HeroPreviewNoticeText != null && !string.IsNullOrWhiteSpace(preview.Notice))
                            {
                                HeroPreviewNoticeText.Text = preview.Notice;
                                HeroPreviewNotice.Visibility = Visibility.Visible;
                            }
                            SizeDocumentWebHost();
                            UpdateHeroViewModeControls();
                            CompositionMotionHelper.PlaySubtleFadeSlide(DocumentWebHost, 4f);
                        }
                    }
                    if (!heroHasWeb && !string.IsNullOrWhiteSpace(CanvasExcerptBlock?.Text))
                    {
                        if (DocumentMetadataFallback != null) DocumentMetadataFallback.Visibility = Visibility.Collapsed;
                        if (DocumentExcerptScroll != null) DocumentExcerptScroll.Visibility = Visibility.Visible;
                    }
                    else if (!heroHasWeb && placeholderShown)
                    {
                        if (DocumentMetadataFallback != null) DocumentMetadataFallback.Visibility = selected.MetadataFallbackCardVisibility;
                        if (DocumentExcerptScroll != null) DocumentExcerptScroll.Visibility = selected.HasTextExcerptVisibility;
                    }
                    if (HeroPreviewNotice != null && HeroPreviewNoticeText != null && !string.IsNullOrWhiteSpace(preview.Notice))
                    {
                        string ext = Path.GetExtension(selected.Path).TrimStart('.').ToLowerInvariant();
                        if (ext is "pdf" or "docx" or "doc" or "pptx" or "ppt" or "xlsx" or "xls")
                        {
                            HeroPreviewNoticeText.Text = preview.Notice;
                            HeroPreviewNotice.Visibility = Visibility.Visible;
                        }
                    }
                    if (!overridePage.HasValue)
                        ScheduleDirectionalHeroNeighborPrefetch(selected, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Warn("Auto hero preview load failed", ex);
                if (placeholderShown && !ct.IsCancellationRequested)
                {
                    DocumentRasterImage.Source = null;
                    if (DocumentRasterBorder != null) DocumentRasterBorder.Visibility = Visibility.Collapsed;
                    else DocumentRasterImage.Visibility = Visibility.Collapsed;
                    if (DocumentMetadataFallback != null) DocumentMetadataFallback.Visibility = selected.MetadataFallbackCardVisibility;
                    if (DocumentExcerptScroll != null) DocumentExcerptScroll.Visibility = selected.HasTextExcerptVisibility;
                }
                if (HeroPreviewNotice != null && HeroPreviewNoticeText != null)
                {
                    string ext = Path.GetExtension(selected.Path).TrimStart('.').ToLowerInvariant();
                    if (ext is "pdf" or "docx" or "doc" or "pptx" or "ppt" or "xlsx" or "xls")
                    {
                        HeroPreviewNoticeText.Text = ex.Message.Contains("Cannot open safe path (5)", StringComparison.Ordinal) || ex is UnauthorizedAccessException
                            ? "无法读取源文件（权限受限，Win32 错误 5），仅显示已索引正文。"
                            : $"页面预览加载失败（{ex.GetType().Name}）：{ex.Message}";
                        HeroPreviewNotice.Visibility = Visibility.Visible;
                    }
                }
            }
            finally
            {
                if (webHtmlTask is { IsCompleted: false } or { IsFaulted: true })
                    _ = webHtmlTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                if (thumbTask is { IsCompleted: false } or { IsFaulted: true })
                    _ = thumbTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                loadingBadgeCts.Cancel();
                if (PreviewLoadingPill != null) PreviewLoadingPill.Visibility = Visibility.Collapsed;
                if (preview is not null)
                {
                    try { await preview.DisposeAsync(); }
                    catch (Exception ex) { AppLog.Warn("Hero preview lease release failed", ex); }
                }
            }
        }
    }

    private void ScheduleDirectionalHeroNeighborPrefetch(SearchItemViewModel selected, CancellationToken ct)
    {
        int curIdx = ViewModel.Hits.IndexOf(selected);
        if (curIdx < 0) return;
        int dir = (lastHeroSelectedIndex >= 0 && curIdx != lastHeroSelectedIndex) ? Math.Sign(curIdx - lastHeroSelectedIndex) : 1;
        lastHeroSelectedIndex = curIdx;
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

    private void UpdateHeroPageStepper()
    {
        if (HeroPageStepper is null || HeroPageText is null || HeroPrevPageBtn is null || HeroNextPageBtn is null) return;
        if (heroTotalPages is > 1)
        {
            HeroPageStepper.Visibility = Visibility.Visible;
            HeroPageText.Text = $"{heroCurrentPage} / {heroTotalPages.Value}";
            HeroPrevPageBtn.IsEnabled = heroCurrentPage > 1;
            HeroNextPageBtn.IsEnabled = heroCurrentPage < heroTotalPages.Value;
        }
        else
        {
            HeroPageStepper.Visibility = Visibility.Collapsed;
        }
    }

    private void OnHeroPrevPageClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is { } selected && heroCurrentPage > 1)
            _ = UiErrorGuard.RunSafeAsync(() => LoadHeroStageAsync(selected, heroCurrentPage - 1), "SearchPage.OnHeroPrevPageClick", ShowPreviewError);
    }

    private void OnHeroNextPageClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is { } selected && heroTotalPages is { } max && heroCurrentPage < max)
            _ = UiErrorGuard.RunSafeAsync(() => LoadHeroStageAsync(selected, heroCurrentPage + 1), "SearchPage.OnHeroNextPageClick", ShowPreviewError);
    }

    private void OnDetailScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitDocumentRasterToViewport();
        SizeDocumentWebHost();
    }

    private void SizeDocumentWebHost()
    {
        if (DocumentWebHost is null || DocumentWebHost.Visibility != Visibility.Visible) return;
        double detailHeight = DetailScroll?.ActualHeight > 0
            ? DetailScroll.ActualHeight
            : Math.Max(420, (ResultsCard?.ActualHeight ?? 700) - 160);
        double reserved = HeroPreviewNotice?.Visibility == Visibility.Visible ? 96 : 64;
        double height = Math.Clamp(detailHeight - reserved, 360, 760);
        if (Math.Abs(DocumentWebHost.Height - height) > 0.5)
            DocumentWebHost.Height = height;
    }
    private void OnDocumentRasterScrollSizeChanged(object sender, SizeChangedEventArgs e) => FitDocumentRasterToViewport();

    private void OnHeroFitModeToggleClick(object sender, RoutedEventArgs e)
    {
        heroFitToPage = !heroFitToPage;
        if (HeroFitModeBtn != null)
            HeroFitModeBtn.Content = heroFitToPage ? "适宽" : "整页";
        FitDocumentRasterToViewport();
        DocumentRasterScroll?.ChangeView(0, 0, 1.0f, true);
    }

    private void FitDocumentRasterToViewport()
    {
        if (DocumentRasterImage is null || DocumentRasterScroll is null) return;
        if (DocumentRasterBorder?.Visibility != Visibility.Visible && DocumentRasterImage.Visibility != Visibility.Visible) return;

        double detailHeight = DetailScroll?.ActualHeight > 0
            ? DetailScroll.ActualHeight
            : Math.Max(420, (ResultsCard?.ActualHeight ?? 700) - 160);
        double reserved = HeroPreviewNotice?.Visibility == Visibility.Visible ? 96 : 64;
        double availRasterHeight = Math.Clamp(detailHeight - reserved, 220, 740);

        if (HeroDocumentCard != null)
            HeroDocumentCard.MaxHeight = double.PositiveInfinity;
        DocumentRasterScroll.MaxHeight = availRasterHeight;

        double rawWidth = DocumentRasterScroll.ViewportWidth > 0 ? DocumentRasterScroll.ViewportWidth : DocumentRasterScroll.ActualWidth;
        if (rawWidth <= 32) return;
        double availWidth = Math.Max(200, rawWidth - 12);

        if (heroFitToPage)
        {
            if (heroRasterPixelWidth > 0 && heroRasterPixelHeight > 0)
            {
                var (w, h) = PreviewGeometry.ComputeFitPageSize(heroRasterPixelWidth, heroRasterPixelHeight, availWidth, Math.Max(180, availRasterHeight - 8));
                DocumentRasterImage.Width = w;
                DocumentRasterImage.Height = h;
            }
            else
            {
                DocumentRasterImage.Width = double.NaN;
                DocumentRasterImage.Height = Math.Max(180, availRasterHeight - 8);
            }
        }
        else
        {
            DocumentRasterImage.Width = Math.Max(320, availWidth);
            DocumentRasterImage.Height = double.NaN;
        }
    }

    private async void OnDocumentRasterImageTapped(object sender, TappedRoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (ViewModel.SelectedItem is { } selected)
                await ShowPreviewAsync(selected, keyboard: false);
        }, "SearchPage.OnDocumentRasterImageTapped", ShowPreviewError);

    internal static void ApplyQueryHighlights(TextBlock? block, string? rawQuery) =>
        TextHighlightHelper.ApplyTextHighlighters(block, rawQuery);

    private void OnResultsDragItemsStarting(object sender, DragItemsStartingEventArgs e) =>
        FileDragHelper.ConfigureDrag(e);

    private SearchItemViewModel? CommandTarget(ExecuteRequestedEventArgs args) =>
        args.Parameter as SearchItemViewModel ?? ViewModel.SelectedItem;

    private void OnOpenCommand(XamlUICommand sender, ExecuteRequestedEventArgs args)
    {
        if (CommandTarget(args) is { } item) _ = ViewModel.OpenHitAsync(item);
    }

    private void OnRevealCommand(XamlUICommand sender, ExecuteRequestedEventArgs args)
    {
        if (CommandTarget(args) is { } item) _ = ViewModel.RevealHitAsync(item);
    }

    private async void OnPreviewCommand(XamlUICommand sender, ExecuteRequestedEventArgs args) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (CommandTarget(args) is { } item) await ShowPreviewAsync(item, keyboard: false);
        }, "SearchPage.OnPreviewCommand", ShowPreviewError);

    private async void OnCopyPathCommand(XamlUICommand sender, ExecuteRequestedEventArgs args) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (CommandTarget(args) is { } item && await ViewModel.CopyHitAsync(item))
                ViewModel.StatusText = "已复制完整路径到剪贴板";
        }, "SearchPage.OnCopyPathCommand", ShowPreviewError);

    private void OnCopyExcerptCommand(XamlUICommand sender, ExecuteRequestedEventArgs args) => CopyExcerpt(CommandTarget(args));

    private void CopyExcerpt(SearchItemViewModel? item)
    {
        if (item is null) return;
        string text = !string.IsNullOrWhiteSpace(item.Excerpt) ? item.Excerpt : item.Path;
        if (UiErrorGuard.TrySetClipboardText(text, "SearchPage.CopyExcerpt", out var clipErr))
            ViewModel.StatusText = "已复制命中摘要到剪贴板";
        else
            ShowPreviewError("写入剪贴板失败：" + clipErr);
    }

    private void CopyCitation(SearchItemViewModel? item)
    {
        if (item is null) return;
        var text = CitationFormatter.FormatCitation(item.FileName, item.LocationDisplay, item.Excerpt, item.Path);
        if (UiErrorGuard.TrySetClipboardText(text, "SearchPage.CopyCitation", out var err))
            ViewModel.StatusText = "已复制带出处引用到剪贴板";
        else
            ShowPreviewError("复制引用失败：" + err);
    }

    private void CopyImageBitmap(SearchItemViewModel? item)
    {
        if (item is null) return;
        _ = UiErrorGuard.RunSafeAsync(async () =>
        {
            var (ok, err) = await WorkflowActionHelper.TryCopyImageBitmapAsync(item.Path);
            if (ok) ViewModel.StatusText = "已复制图片到剪贴板";
            else ShowPreviewError("复制图片失败：" + err);
        }, "SearchPage.CopyImageBitmap", ShowPreviewError);
    }

    private void OpenItemTerminal(SearchItemViewModel? item)
    {
        if (item is null) return;
        var (ok, err) = WorkflowActionHelper.TryOpenTerminalInFolder(item.Path, item.IsFolder);
        if (ok) ViewModel.StatusText = "已在终端中打开所在目录";
        else ShowPreviewError("打开终端失败：" + err);
    }

    private void RefreshSearchQueryBar()
    {
        if (SearchTokenAndSuggestBar is null || SearchActiveTokenPanel is null || SearchSuggestPanel is null) return;
        QueryBarHelper.RenderTokenAndSuggestionBar(
            SearchTokenAndSuggestBar,
            SearchActiveTokenPanel,
            SearchSuggestPanel,
            ViewModel.Query,
            ViewModel.TopLevelFolders,
            RemoveSearchToken,
            ApplySearchSuggestion);
    }

    private void RemoveSearchToken(string rawToken)
    {
        ViewModel.Query = QueryTokenHelper.RemoveToken(ViewModel.Query, rawToken);
        FocusSearchBoxToEnd();
    }

    private void ApplySearchSuggestion(string replacementQuery)
    {
        ViewModel.Query = replacementQuery;
        FocusSearchBoxToEnd();
    }

    private void ScopeSearchIntoFolder(SearchItemViewModel folder)
    {
        ViewModel.ScopeIntoFolder(folder);
        FocusSearchBoxToEnd();
    }

    private void FocusSearchBoxToEnd()
    {
        SearchBox.Focus(FocusState.Programmatic);
        if (InnerSearchTextBox() is { } tb)
            tb.SelectionStart = tb.Text?.Length ?? 0;
    }

    private void OnStageActionsClick(object sender, RoutedEventArgs e) => ShowStageActionsFlyout();

    private void ShowStageActionsFlyout()
    {
        if (ViewModel.SelectedItem is not { } item || StageActionsButton is null) return;
        var flyout = WorkflowActionHelper.BuildActionMenuFlyout(
            item,
            currentHeroTable,
            onOpen: () => _ = ViewModel.OpenHitAsync(item),
            onReveal: () => _ = ViewModel.RevealHitAsync(item),
            onCopyPath: () => _ = UiErrorGuard.RunSafeAsync(async () =>
            {
                if (await ViewModel.CopyHitAsync(item))
                    ViewModel.StatusText = "已复制完整路径到剪贴板";
            }, "SearchPage.CopyPathAction", ShowPreviewError),
            onCopyCitation: () => CopyCitation(item),
            onCopyExcerpt: () => CopyExcerpt(item),
            onPreview: item.IsFolder ? null : () => _ = UiErrorGuard.RunSafeAsync(() => ShowPreviewAsync(item, keyboard: false), "SearchPage.PreviewAction", ShowPreviewError),
            onCopyTsv: currentHeroTable is null ? null : () => OnCopyHeroTsvClick(this, new RoutedEventArgs()),
            onCopyMarkdown: currentHeroTable is null ? null : () => OnCopyHeroMarkdownClick(this, new RoutedEventArgs()),
            onCopyImage: item.IsImageVisibility == Visibility.Visible ? () => CopyImageBitmap(item) : null,
            onScopeFolder: item.IsFolder ? () => ScopeSearchIntoFolder(item) : null,
            onOpenTerminal: () => OpenItemTerminal(item),
            onShare: () => _ = ViewModel.ShareHitAsync(item, WindowsShareService.ActiveWindowHandle));
        flyout.ShowAt(StageActionsButton);
    }

    private async void OnShareCommand(XamlUICommand sender, ExecuteRequestedEventArgs args) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (CommandTarget(args) is not { } item) return;
            await ViewModel.ShareHitAsync(item, WindowsShareService.ActiveWindowHandle).ConfigureAwait(true);
        }, "SearchPage.ShareCommand", ShowPreviewError);

    private void OnPageActualThemeChanged(FrameworkElement sender, object args)
    {
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
        ViewModel.RefreshItemThemes();
        ApplyQueryHighlights(CanvasExcerptBlock, ViewModel.Query);
        ApplyQueryHighlights(CodeExcerptBlock, ViewModel.Query);
        if (currentHeroTable is not null)
            SpreadsheetGridBuilder.Populate(HeroSpreadsheetGrid, currentHeroTable, ViewModel.Query, this);
    }

    public void SetInitialQuery(string query, string? kind = null)
    {
        if (kind is not null)
        {
            SelectKindBar(kind.ToLowerInvariant() switch
            {
                "doc" or "document" => "doc",
                "media" => "video",
                var other => other
            });
        }
        ViewModel.Query = query;
    }

    private void SelectKindBar(string tag)
    {
        var normalized = string.Equals(tag, "all", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(tag)
            ? null
            : tag;
        ViewModel.SelectedKind = normalized;
        FilterPillHelper.ApplyKindPillSelection(KindPillPanel, ViewModel.EffectiveSelectedKind);
    }

    private void OnKindPillClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        var target = string.Equals(tag, "all", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(tag) ? null : tag;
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

    private void OnModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null || ModeComboBox?.SelectedItem is not ComboBoxItem item) return;
        ViewModel.SelectedMode = (item.Tag as string) switch
        {
            "semantic" => SearchMode.Semantic,
            "keyword" => SearchMode.Keyword,
            _ => SearchMode.Hybrid
        };
    }

    private void OnDeepMultiHopClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        _ = UiErrorGuard.RunSafeAsync(() => ViewModel.RunDeepMultiHopAsync(), "SearchPage.OnDeepMultiHopClick", ShowPreviewError);
    }

    private void OnSyntaxChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string token }) return;
        var current = SearchBox.Text ?? "";
        SearchBox.Text = string.IsNullOrEmpty(current) ? token : current.TrimEnd() + " " + token;
        SearchBox.Focus(FocusState.Programmatic);
        if (InnerSearchTextBox() is { } tb)
            tb.SelectionStart = tb.Text.Length;
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        // Keep AutoSuggestBox popup closed while typing so Up/Down arrows smoothly drive result selection instead of getting stolen.
        sender.IsSuggestionListOpen = false;
    }

    private void OnSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string text) sender.Text = text;
    }

    private void OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is string chosen) sender.Text = chosen;
        ViewModel.RecordCurrentQuery();
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        ViewModel.History.Clear();
        SearchBox.ItemsSource = null;
    }

    public Visibility VisibleIfAny(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private TextBox? InnerSearchTextBox()
    {
        static TextBox? Find(DependencyObject root)
        {
            for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is TextBox box) return box;
                if (Find(child) is { } found) return found;
            }
            return null;
        }
        return Find(SearchBox);
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Shift)))
        {
            e.Handled = true;
            if (ViewModel.SelectedItem is { } item) _ = ViewModel.RevealHitAsync(item);
            return;
        }
        if (HasKeyModifier()) return;
        if (e.Key is VirtualKey.Down or VirtualKey.Up && ViewModel.Hits.Count > 0)
        {
            e.Handled = true;
            int delta = e.Key == VirtualKey.Down ? 1 : -1;
            if (ViewModel.MoveSelection(delta) && ViewModel.SelectedItem is { } next)
                ResultsListView.ScrollIntoView(next);
            return;
        }
        if (e.Key == VirtualKey.Enter)
        {
            ViewModel.RecordCurrentQuery();
            _ = ViewModel.OpenCurrentAsync();
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Escape && !previewSessionOpen)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
                ViewModel.Query = string.Empty;
            else if (ViewModel.SelectedKind is not null)
                ViewModel.SelectedKind = null;
            else
                return;
            e.Handled = true;
        }
    }

    private void OnResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (compact) { showingDetail = true; UpdateColumns(); }
        if (e.ClickedItem is SearchItemViewModel item)
        {
            ViewModel.MarkUserNavigated();
            var idx = ViewModel.Hits.IndexOf(item);
            if (idx >= 0) ViewModel.SelectedIndex = idx;
        }
    }

    private void OnApplyPendingRefinementClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ApplyPendingSemanticRefinement();
        FocusSearchBox();
    }

    private void OnResultsDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is { } item)
            _ = ViewModel.OpenHitAsync(item);
    }

    private void OnOpenSelectedClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedItem is { } item)
            _ = ViewModel.OpenHitAsync(item);
    }

    private void OnResultsCardSizeChanged(object sender, SizeChangedEventArgs e) => UpdateColumns();

    private void UpdateColumns()
    {
        if (ResultsCard is null || ResultsCard.ActualWidth <= 0) return;
        var width = ResultsCard.ActualWidth;
        if (previewSessionOpen && PreviewHost?.ActualWidth >= 820)
        {
            compact = false;
            showingDetail = false;
            ListColumn.MinWidth = SearchLayoutStore.MinListWidth;
            SplitterColumn.Width = new GridLength(0);
            ListSplitter.Visibility = Visibility.Collapsed;
            ResultsListView.Visibility = Visibility.Visible;
            StagePanel.Visibility = Visibility.Collapsed;
            BackToListButton.Visibility = Visibility.Collapsed;
            ListColumn.Width = new GridLength(1, GridUnitType.Star);
            StageColumn.Width = new GridLength(0);
            return;
        }

        compact = width < CompactWidth;
        if (compact)
        {
            ListColumn.MinWidth = 0;
            SplitterColumn.Width = new GridLength(0);
            ListSplitter.Visibility = Visibility.Collapsed;
            ResultsListView.Visibility = showingDetail ? Visibility.Collapsed : Visibility.Visible;
            StagePanel.Visibility = showingDetail ? Visibility.Visible : Visibility.Collapsed;
            BackToListButton.Visibility = showingDetail ? Visibility.Visible : Visibility.Collapsed;
            ListColumn.Width = showingDetail ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            StageColumn.Width = showingDetail ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }
        else
        {
            showingDetail = false;
            ListColumn.MinWidth = SearchLayoutStore.MinListWidth;
            SplitterColumn.Width = new GridLength(9);
            ListSplitter.Visibility = Visibility.Visible;
            ResultsListView.Visibility = Visibility.Visible;
            StagePanel.Visibility = Visibility.Visible;
            BackToListButton.Visibility = Visibility.Collapsed;
            if (layout.ListWidth is { } saved)
            {
                ListColumn.Width = new GridLength(SearchLayoutStore.ClampListWidth(saved, width));
                StageColumn.Width = new GridLength(1, GridUnitType.Star);
            }
            else
            {
                ListColumn.Width = new GridLength(3.8, GridUnitType.Star);
                StageColumn.Width = new GridLength(6.2, GridUnitType.Star);
            }
        }
    }

    private void OnSplitterDragged(object? sender, double delta)
    {
        if (compact || previewSessionOpen) return;
        var basis = ListColumn.Width.IsAbsolute ? ListColumn.Width.Value : ListColumn.ActualWidth;
        ListColumn.Width = new GridLength(SearchLayoutStore.ClampListWidth(basis + delta, ResultsCard.ActualWidth));
        StageColumn.Width = new GridLength(1, GridUnitType.Star);
    }

    private void OnSplitterDragCompleted(object? sender, EventArgs e)
    {
        if (!compact && !previewSessionOpen && ListColumn.Width.IsAbsolute) layout.ListWidth = ListColumn.Width.Value;
        UpdateColumns();
    }

    private void OnSplitterReset(object? sender, EventArgs e)
    {
        layout.ListWidth = null;
        UpdateColumns();
    }

    private async void OnBackToListClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ReturnToListAsync(), "SearchPage.OnBackToListClick", ShowPreviewError);

    private async Task ReturnToListAsync()
    {
        showingDetail = false;
        UpdateColumns();
        await FocusSelectedResultAsync();
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            imeTracker.Attach(InnerSearchTextBox());
            UpdateColumns();
            if (!FirstRunTipEnabled || layout.TipSeen) return;
            await Task.Delay(900);
            if (IsLoaded && !layout.TipSeen) FirstRunTip.IsOpen = true;
        }, "SearchPage.OnPageLoaded");

    private void OnFirstRunTipClosed(TeachingTip sender, TeachingTipClosedEventArgs args) => layout.TipSeen = true;

    private void OnGroupToggleClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SearchItemViewModel item) ViewModel.ToggleGroup(item);
    }

    private async void OnResultsPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || IsInteractiveChild(e.OriginalSource as DependencyObject)) return;
        if (e.Key == VirtualKey.Enter && (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Shift)))
        {
            e.Handled = true;
            if (ViewModel.SelectedItem is { } revealItem)
                await UiErrorGuard.RunSafeAsync(() => ViewModel.RevealHitAsync(revealItem), "SearchPage.OnResultsPreviewKeyDown", ShowPreviewError);
            return;
        }
        if (HasKeyModifier()) return;
        if (e.Key == VirtualKey.Up && ViewModel.SelectedIndex == 0)
        {
            e.Handled = true;
            FocusSearchBox();
            return;
        }
        if (e.Key == VirtualKey.Right && ViewModel.SelectedItem is { IsSecondary: false, GroupExpanded: false, MoreCount: > 0 } closed)
        {
            e.Handled = true;
            ViewModel.ToggleGroup(closed);
            await UiErrorGuard.RunSafeAsync(() => FocusSelectedResultAsync(), "SearchPage.OnResultsPreviewKeyDown", ShowPreviewError);
            return;
        }
        if (e.Key == VirtualKey.Left && ViewModel.SelectedItem is { } open && (open.IsSecondary || open.GroupExpanded))
        {
            e.Handled = true;
            ViewModel.CollapseGroupOf(open);
            await UiErrorGuard.RunSafeAsync(() => FocusSelectedResultAsync(), "SearchPage.OnResultsPreviewKeyDown", ShowPreviewError);
            return;
        }
        if (e.Key == VirtualKey.Space && ViewModel.SelectedItem is { } selected)
        {
            e.Handled = true;
            await UiErrorGuard.RunSafeAsync(() => ShowPreviewAsync(selected, keyboard: true), "SearchPage.OnResultsPreviewKeyDown", ShowPreviewError);
        }
        else if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await UiErrorGuard.RunSafeAsync(() => ViewModel.OpenCurrentAsync(), "SearchPage.OnResultsPreviewKeyDown", ShowPreviewError);
        }
    }

    private static bool IsKeyDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private static bool HasKeyModifier() => new[] { VirtualKey.Control, VirtualKey.Menu, VirtualKey.Shift, VirtualKey.LeftWindows, VirtualKey.RightWindows }
        .Any(IsKeyDown);

    private static bool IsInteractiveChild(DependencyObject? element)
    {
        while (element is not null && element is not ListViewItem && element is not ListView)
        {
            if (element is ButtonBase or TextBox or PasswordBox or RichEditBox or ComboBox) return true;
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private static string ReadBoundedMarkdownText(string path)
    {
        const int maxBytes = 512 * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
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
    }

    private async void OnPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Guard active Chinese/CJK IME composition so shortcuts never steal candidate selection or confirm.
        if (imeTracker.IsComposing || e.OriginalKey == ImeCompositionTracker.ProcessKey || e.Key == ImeCompositionTracker.ProcessKey) return;

        bool ctrl = IsKeyDown(VirtualKey.Control);
        bool shift = IsKeyDown(VirtualKey.Shift);
        bool alt = IsKeyDown(VirtualKey.Menu);

        if (alt && !ctrl && !shift && e.Key == VirtualKey.R && !previewSessionOpen && ViewModel.HasPendingSemanticRefinement)
        {
            e.Handled = true;
            ViewModel.ApplyPendingSemanticRefinement();
            return;
        }
        if (alt && !ctrl && !shift && e.Key == VirtualKey.K && !previewSessionOpen && ViewModel.SelectedItem is not null)
        {
            e.Handled = true;
            ShowStageActionsFlyout();
            return;
        }
        if (ctrl && shift && !alt && e.Key == VirtualKey.Y && ViewModel.SelectedItem is not null)
        {
            e.Handled = true;
            CopyCitation(ViewModel.SelectedItem);
            return;
        }
        // Keep bare Tab for standard WCAG 2.1.2 keyboard focus traversal; accept suggestions with Ctrl+Space.
        if (e.Key == VirtualKey.Space && ctrl && !alt && !shift && !previewSessionOpen)
        {
            var suggestions = QueryTokenHelper.GetSuggestions(ViewModel.Query, ViewModel.TopLevelFolders);
            if (suggestions.Count > 0)
            {
                e.Handled = true;
                ApplySearchSuggestion(suggestions[0].ReplacementQuery);
                return;
            }
            if (ViewModel.SelectedItem is { IsFolder: true } folder)
            {
                e.Handled = true;
                ScopeSearchIntoFolder(folder);
                return;
            }
        }
        if (e.Key == VirtualKey.Escape && compact && showingDetail && !previewSessionOpen && !HasKeyModifier())
        {
            e.Handled = true;
            await UiErrorGuard.RunSafeAsync(() => ReturnToListAsync(), "SearchPage.OnPagePreviewKeyDown", ShowPreviewError);
            return;
        }
        if (e.Key != VirtualKey.Escape || !previewSessionOpen || HasKeyModifier()) return;
        e.Handled = true;
        await UiErrorGuard.RunSafeAsync(() => ClosePreviewAsync(restoreFocus: true), "SearchPage.OnPagePreviewKeyDown", ShowPreviewError);
    }

    private async void OnPreviewItemClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (sender is Button { Tag: SearchItemViewModel selected } button)
                await ShowPreviewAsync(selected, button.FocusState == FocusState.Keyboard);
        }, "SearchPage.OnPreviewItemClick", ShowPreviewError);

    private void PrepareRasterHandoff()
    {
        try
        {
            var isVisible = DocumentRasterBorder?.Visibility == Visibility.Visible || DocumentRasterImage?.Visibility == Visibility.Visible;
            if (!SystemUi.AnimationsEnabled || !isVisible || DocumentRasterImage is not { Source: not null }) return;
            Microsoft.UI.Xaml.Media.Animation.ConnectedAnimationService.GetForCurrentView().PrepareToAnimate("pageRaster", DocumentRasterImage);
        }
        catch (Exception error) { AppLog.Warn("raster handoff skipped", error); }
    }

    private async Task ShowPreviewAsync(SearchItemViewModel selected, bool keyboard)
    {
        if (FocusManager.GetFocusedElement(XamlRoot) is Control focused && !IsInsidePreview(focused))
            previewReturnFocus = new WeakReference<Control>(focused);
        previewSessionOpen = true;
        heroPreviewCts?.Cancel();
        heroPreviewCts?.Dispose();
        heroPreviewCts = null;
        UpdatePreviewLayout();
        UpdateColumns();
        PrepareRasterHandoff();
        PreviewHost.IsPaneOpen = true;
        UpdateLayout();
        if (keyboard) SourcePreview.FocusCloseButton();
        try { await SourcePreview.ShowAsync(ViewModel, selected); }
        catch (Exception error) { ShowPreviewError(UiText.PreviewFailed(error.Message)); }
    }

    private async Task ClosePreviewAsync(bool restoreFocus)
    {
        if (closingPreview || (!previewSessionOpen && !PreviewHost.IsPaneOpen)) return;
        closingPreview = true;
        previewSessionOpen = false;
        try
        {
            await SourcePreview.ClearAsync();
        }
        catch (Exception error) { ShowPreviewError(UiText.PreviewCleanupFailed(error.Message)); }
        finally
        {
            previewZenMode = false;
            if (PreviewHost is not null)
            {
                PreviewHost.OpenPaneLength = Math.Clamp(PreviewHost.ActualWidth * .56, 400, 680);
                PreviewHost.IsPaneOpen = false;
            }
            UpdateColumns();
            if (IsLoaded) UpdateHeroStage(ViewModel.SelectedItem);
            closingPreview = false;
            var returnFocus = previewReturnFocus;
            previewReturnFocus = null;
            if (restoreFocus)
            {
                bool restored = returnFocus?.TryGetTarget(out var focused) == true && focused.XamlRoot == XamlRoot && focused.Focus(FocusState.Keyboard);
                if (!restored) await FocusSelectedResultAsync();
            }
        }
    }

    private bool IsInsidePreview(DependencyObject? element)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, SourcePreview)) return true;
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private async Task FocusSelectedResultAsync()
    {
        if (!IsLoaded || XamlRoot is not { } root) return;
        var selected = ViewModel.SelectedItem;
        var origin = FocusManager.GetFocusedElement(root);
        if (selected is not null) ResultsListView.ScrollIntoView(selected);
        await Task.Delay(16);
        if (!IsLoaded || XamlRoot != root || previewSessionOpen || !ReferenceEquals(selected, ViewModel.SelectedItem)
            || !ReferenceEquals(origin, FocusManager.GetFocusedElement(root))) return;
        ResultsListView.UpdateLayout();
        if (selected is not null && ResultsListView.ContainerFromItem(selected) is Control { IsLoaded: true } container)
        {
            var result = await FocusManager.TryFocusAsync(container, FocusState.Keyboard);
            if (result.Succeeded) return;
        }
        if (ViewModel.Hits.Count > 0) await FocusManager.TryFocusAsync(ResultsListView, FocusState.Keyboard);
        else await FocusManager.TryFocusAsync(SearchBox, FocusState.Keyboard);
    }

    private void ShowPreviewError(string message)
    {
        SearchNotice.Message = message;
        SearchNotice.Severity = InfoBarSeverity.Warning;
        SearchNotice.IsOpen = true;
    }

    private void UpdatePreviewLayout()
    {
        if (PreviewHost is null || PreviewHost.ActualWidth <= 0) return;
        bool overlay = PreviewHost.ActualWidth < 820;
        PreviewHost.DisplayMode = overlay ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        SourcePreview.TabFocusNavigation = overlay ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Local;
        PreviewHost.OpenPaneLength = (overlay || previewZenMode)
            ? PreviewHost.ActualWidth
            : Math.Clamp(PreviewHost.ActualWidth * .56, 400, 680);
    }

    private void OnPreviewZenModeToggled(object? sender, bool zen)
    {
        previewZenMode = zen;
        UpdatePreviewLayout();
    }

    private void OnPreviewHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdatePreviewLayout();
        if (previewSessionOpen) UpdateColumns();
    }

    private async void OnPreviewCloseRequested(object? sender, EventArgs e) =>
        await UiErrorGuard.RunSafeAsync(() => ClosePreviewAsync(restoreFocus: true), "SearchPage.OnPreviewCloseRequested", ShowPreviewError);
    private async void OnPreviewPaneClosed(SplitView sender, object args) =>
        await UiErrorGuard.RunSafeAsync(() => ClosePreviewAsync(restoreFocus: true), "SearchPage.OnPreviewPaneClosed", ShowPreviewError);
    private async void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        heroWebPreview.Dispose(DocumentWebHost);
        await UiErrorGuard.RunSafeAsync(() => ClosePreviewAsync(restoreFocus: false), "SearchPage.OnPageUnloaded");
    }
    internal bool IsPreviewOpen => PreviewHost.IsPaneOpen;
    internal SourcePreviewPane PreviewControl => SourcePreview;

    internal void ReleaseIdleResources(TimeSpan webViewIdleThreshold, bool forceWebView = false)
    {
        heroWebPreview.ReleaseIfIdle(DocumentWebHost, webViewIdleThreshold, forceWebView);
        SourcePreview?.ReleaseIdleResources(webViewIdleThreshold, forceWebView);
        if (forceWebView)
        {
            if (HeroPreviewImage != null) HeroPreviewImage.Source = null;
            if (DocumentRasterImage != null) DocumentRasterImage.Source = null;
        }
    }

    public Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public string NoResultsTitle(string query) =>
        string.IsNullOrWhiteSpace(query) ? "没有结果" : $"没有找到与“{query.Trim()}”相关的结果";

    public Visibility GetResultsVisibility(int count, bool isSearching) => count > 0 && !isSearching ? Visibility.Visible : Visibility.Collapsed;

    private void OnExampleChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string text })
        {
            ViewModel.Query = text;
            FocusSearchBox();
        }
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectedKind = null;
        ViewModel.Query = string.Empty;
        FocusSearchBox();
    }

    private void OnRetrySearchClick(object sender, RoutedEventArgs e) => ViewModel.TriggerSearch();
}

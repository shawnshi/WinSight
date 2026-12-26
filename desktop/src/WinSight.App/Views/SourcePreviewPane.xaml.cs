using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using Windows.Storage.Streams;

namespace WinSight.App.Views;
public sealed partial class SourcePreviewPane : UserControl
{
    private CancellationTokenSource? request;
    private ISourcePreview? preview;
    private QuickSearchViewModel? viewModel;
    private SearchItemViewModel? item;
    private long generation;
    private int currentPage = 1;
    private int? totalPages;
    private int lastPageNumber = 1;
    private SearchItemViewModel? lastPageItem;
    private int lastPaneSelectedIndex = -1;
    private int currentPixelWidth;
    private int currentPixelHeight;
    private string? currentRasterPath;
    private int currentRasterDecodedWidth;
    private float currentFitZoomFactor = 1.0f;
    private bool upgradingRasterToFullRes;
    private bool fitToPage = true;
    private readonly List<Rectangle> rectangles = [];
    private SandboxedWebPreviewHost webPreview = new();
    private bool isSharedWebPreview;
    private string[] currentOcrTexts = [];
    private bool[] currentRegionMatched = [];
    private static readonly FontFamily ReadingFont = new("Segoe UI Variable Text, Microsoft YaHei UI");
    private static readonly FontFamily CodeFont = new("Cascadia Code, Consolas, Segoe UI Variable");
    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? ZenModeToggled;

    public SourcePreviewPane()
    {
        InitializeComponent();
        RasterZoomScroll.ViewChanged += OnRasterZoomChanged;
    }

    internal void AttachSharedWebPreviewHost(SandboxedWebPreviewHost shared)
    {
        if (ReferenceEquals(webPreview, shared)) return;
        if (!isSharedWebPreview)
            webPreview.Dispose(WebPreviewHost);
        webPreview = shared;
        isSharedWebPreview = true;
    }

    public Task ShowAsync(QuickSearchViewModel model, SearchItemViewModel selected) =>
        ShowPageCoreAsync(model, selected, overridePage: null);

    private async Task ShowPageCoreAsync(QuickSearchViewModel model, SearchItemViewModel selected, int? overridePage)
    {
        request?.Cancel(); request?.Dispose(); request = new(); var token = request.Token; long epoch = ++generation;
        viewModel = model; item = selected; var old = preview; preview = null;
        SourceTitle.Text = selected.FileName; SourceLocation.Text = selected.LocationDisplay;
        Excerpt.FontFamily = selected.Kind.Equals("code", StringComparison.OrdinalIgnoreCase) ? CodeFont : ReadingFont;
        if (!overridePage.HasValue)
        {
            Excerpt.Text = selected.Excerpt ?? "";
            TextHighlightHelper.ApplyTextHighlighters(Excerpt, model.Query);
        }
        Notice.Text = UiText.PreviewLoading;
        ResetRaster();
        LoadingRing.Visibility = Visibility.Visible; LoadingRing.IsActive = true;
        ISourcePreview? loaded = null;
        Task<string?>? webHtmlTask = null;
        Task<byte[]?>? thumbTask = null;
        bool placeholderShown = false;
        bool webDark = ActualTheme == ElementTheme.Dark;
        if (!overridePage.HasValue
            && RichDocumentPreviewService.IsRichWebPreviewPath(selected.Path)
            && File.Exists(selected.Path))
        {
            string queryText = model.Query;
            webHtmlTask = Task.Run(() => RichDocumentPreviewService.BuildPreviewHtmlAsync(selected.Path, webDark, queryText, token), token);
        }
        try
        {
            if (old is not null) await old.DisposeAsync();
            var previewTask = overridePage.HasValue
                ? model.PreviewPageAsync(selected, overridePage.Value, token)
                : model.PreviewAsync(selected, token);
            if (!overridePage.HasValue && !model.HasCachedPreview(selected, null)
                && UiErrorGuard.IsOoxmlPlaceholderCandidate(selected.Path))
            {
                thumbTask = Task.Run(() => UiErrorGuard.TryExtractOoxmlThumbnailBytes(selected.Path, token), token);
                var firstDone = await Task.WhenAny(previewTask, thumbTask);
                if (firstDone == thumbTask && !previewTask.IsCompleted && epoch == generation && !token.IsCancellationRequested)
                {
                    byte[]? thumbBytes = await thumbTask;
                    if (await UiErrorGuard.DecodeThumbnailBitmapAsync(thumbBytes, token) is { } placeholderBmp
                        && !previewTask.IsCompleted && epoch == generation && !token.IsCancellationRequested)
                    {
                        int pw = placeholderBmp.PixelWidth > 0 ? placeholderBmp.PixelWidth : 640;
                        int ph = placeholderBmp.PixelHeight > 0 ? placeholderBmp.PixelHeight : 480;
                        PixelFrame.Width = pw; PixelFrame.Height = ph;
                        Overlay.Width = pw; Overlay.Height = ph;
                        RasterImage.Source = placeholderBmp;
                        RasterArea.Visibility = Visibility.Visible;
                        FitRasterToViewport();
                        Notice.Text = "正在展示内置缩略图，完整高清渲染生成中…";
                        placeholderShown = true;
                    }
                }
            }
            loaded = await previewTask;
            if (epoch != generation) return;

            currentPage = loaded.PageNumber;
            totalPages = loaded.TotalPages;
            currentPixelWidth = loaded.PixelWidth;
            currentPixelHeight = loaded.PixelHeight;

            if (loaded.RasterPath is { } path && File.Exists(path))
            {
                double vpW = RasterZoomScroll?.ViewportWidth ?? 0;
                if (vpW <= 0) vpW = RasterArea.ActualWidth;
                if (vpW <= 0) vpW = 900;
                double dpiScale = XamlRoot?.RasterizationScale ?? 1.0;
                int maxNativeW = loaded.PixelWidth > 0 ? loaded.PixelWidth : 1600;
                int decodeW = Math.Clamp((int)Math.Ceiling(vpW * dpiScale), 640, Math.Max(640, maxNativeW));
                if (loaded.PixelWidth > 0 && decodeW > loaded.PixelWidth) decodeW = loaded.PixelWidth;
                var bitmap = new BitmapImage { DecodePixelWidth = decodeW, DecodePixelType = DecodePixelType.Physical };
                await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    using IRandomAccessStream stream = file.AsRandomAccessStream();
                    await bitmap.SetSourceAsync(stream);
                }
                if (epoch != generation) return;
                currentRasterPath = path;
                currentRasterDecodedWidth = decodeW;
                upgradingRasterToFullRes = false;
                PixelFrame.Width = loaded.PixelWidth; PixelFrame.Height = loaded.PixelHeight;
                Overlay.Width = loaded.PixelWidth; Overlay.Height = loaded.PixelHeight;
                RasterImage.Source = bitmap;
                RasterArea.Visibility = Visibility.Visible;
                PreviewToolbar.Visibility = Visibility.Visible;
            }
            else
            {
                if (placeholderShown)
                    ResetRaster();
                if (webHtmlTask is not null)
                {
                    string? webHtml = null;
                    try { webHtml = await webHtmlTask; }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { AppLog.Warn("Parallel rich HTML preview build failed; falling back to text excerpt.", ex); }
                    if (epoch != generation) return;
                    if (webHtml is not null && await webPreview.ShowHtmlAsync(WebPreviewHost, webHtml, webDark, token))
                    {
                        if (epoch != generation) return;
                        WebPreviewHost.Visibility = Visibility.Visible;
                        FitRasterToViewport();
                    }
                }
            }
            UpdatePageStepper();
            DrawRegions(loaded, showRegions: !overridePage.HasValue || overridePage.Value == (selected.Hit.Source?.Location.Page ?? 1));
            Notice.Text = loaded.Notice;
            if (!string.IsNullOrEmpty(loaded.Excerpt) || !overridePage.HasValue)
            {
                Excerpt.Text = loaded.Excerpt;
                TextHighlightHelper.ApplyTextHighlighters(Excerpt, model.Query);
            }
            ExactOpen.IsEnabled = loaded.SourceCurrent && loaded.CanNavigate;
            preview = loaded; loaded = null;
            UpdateLayout();
            FitRasterToViewport();
            ApplyFitZoom();
            ShowRasterInViewport();
            PlayRasterHandoff();
            if (totalPages is { } max && currentPage < max)
                model.PrefetchPreview(selected, currentPage + 1);
            if (currentPage > 1 && (totalPages is null || currentPage >= totalPages.Value || (ReferenceEquals(lastPageItem, selected) && currentPage < lastPageNumber)))
                model.PrefetchPreview(selected, currentPage - 1);
            lastPageItem = selected;
            lastPageNumber = currentPage;
            if (!overridePage.HasValue)
                ScheduleDirectionalPaneNeighborPrefetch(model, selected, epoch);
        }
        catch (OperationCanceledException) { if (epoch == generation) { ResetRaster(); Notice.Text = UiText.PreviewCanceled; } }
        catch (Exception e) { if (epoch == generation) { ResetRaster(); Notice.Text = UiText.PreviewUnavailable(e.Message); } }
        finally
        {
            if (webHtmlTask is { IsCompleted: false } or { IsFaulted: true })
                _ = webHtmlTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            if (thumbTask is { IsCompleted: false } or { IsFaulted: true })
                _ = thumbTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            try { if (loaded is not null) await loaded.DisposeAsync(); } catch { }
            finally { if (epoch == generation) { LoadingRing.IsActive = false; LoadingRing.Visibility = Visibility.Collapsed; } }
        }
    }

    private void ScheduleDirectionalPaneNeighborPrefetch(QuickSearchViewModel model, SearchItemViewModel selected, long epoch)
    {
        int curIdx = model.Hits.IndexOf(selected);
        if (curIdx < 0) return;
        int dir = (lastPaneSelectedIndex >= 0 && curIdx != lastPaneSelectedIndex) ? Math.Sign(curIdx - lastPaneSelectedIndex) : 1;
        lastPaneSelectedIndex = curIdx;
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (epoch != generation || !ReferenceEquals(item, selected)) return;
            int queued = 0;
            for (int offset = 1; offset <= 4 && queued < 2; offset++)
            {
                int idx = curIdx + offset * dir;
                if ((uint)idx >= (uint)model.Hits.Count) break;
                var candidate = model.Hits[idx];
                if (candidate.IsFolder) continue;
                var ext = System.IO.Path.GetExtension(candidate.Path).TrimStart('.').ToLowerInvariant();
                if (ext is "docx" or "doc" or "pptx" or "ppt" or "xlsx" or "xls") continue;
                model.PrefetchPreview(candidate);
                queued++;
            }
        });
    }

    private void UpdatePageStepper()
    {
        if (totalPages is > 1)
        {
            PageStepperPanel.Visibility = Visibility.Visible;
            PageIndicatorText.Text = $"{currentPage} / {totalPages.Value}";
            PrevPageBtn.IsEnabled = currentPage > 1;
            NextPageBtn.IsEnabled = currentPage < totalPages.Value;
        }
        else
        {
            PageStepperPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnPrevPageClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (viewModel is not null && item is not null && currentPage > 1)
                await ShowPageCoreAsync(viewModel, item, currentPage - 1);
        }, "SourcePreviewPane.OnPrevPageClick", msg => Notice.Text = UiText.PreviewCleanupFailed(msg));

    private async void OnNextPageClick(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (viewModel is not null && item is not null && totalPages is { } max && currentPage < max)
                await ShowPageCoreAsync(viewModel, item, currentPage + 1);
        }, "SourcePreviewPane.OnNextPageClick", msg => Notice.Text = UiText.PreviewCleanupFailed(msg));

    private void ApplyFitZoom()
    {
        if (RasterZoomScroll is null || currentPixelWidth <= 0 || currentPixelHeight <= 0) return;
        double vpW = RasterZoomScroll.ViewportWidth;
        if (vpW <= 0) vpW = RasterArea.ActualWidth - 8;
        double vpH = RasterZoomScroll.ViewportHeight;
        if (vpH <= 0) vpH = RasterArea.Height - 8;
        if (vpW > 40 && vpH > 40)
        {
            float factor = PreviewGeometry.ComputeFitZoom(currentPixelWidth, currentPixelHeight, vpW, vpH, fitToPage, RasterZoomScroll.MinZoomFactor, 1.5f);
            currentFitZoomFactor = factor;
            RasterZoomScroll.ChangeView(0, 0, factor, true);
        }
    }

    private void OnRasterZoomChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (upgradingRasterToFullRes || currentRasterPath is null || currentPixelWidth <= 0 || currentRasterDecodedWidth >= currentPixelWidth)
            return;
        if (RasterZoomScroll.ZoomFactor <= currentFitZoomFactor * 1.15f)
            return;
        _ = UpgradeRasterToFullResAsync(currentRasterPath, generation);
    }

    private async Task UpgradeRasterToFullResAsync(string path, long epoch)
    {
        upgradingRasterToFullRes = true;
        try
        {
            if (epoch != generation || !File.Exists(path)) return;
            var fullBitmap = new BitmapImage();
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using IRandomAccessStream stream = file.AsRandomAccessStream();
                await fullBitmap.SetSourceAsync(stream);
            }
            if (epoch != generation) return;
            currentRasterDecodedWidth = currentPixelWidth;
            RasterImage.Source = fullBitmap;
        }
        catch
        {
            if (epoch == generation)
                upgradingRasterToFullRes = false;
        }
    }

    private void OnZoomFitPageClick(object sender, RoutedEventArgs e)
    {
        fitToPage = true;
        ApplyFitZoom();
    }

    private void OnZoomFitWidthClick(object sender, RoutedEventArgs e)
    {
        fitToPage = false;
        ApplyFitZoom();
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        if (RasterZoomScroll is null) return;
        float next = Math.Min(RasterZoomScroll.MaxZoomFactor, RasterZoomScroll.ZoomFactor * 1.25f);
        RasterZoomScroll.ChangeView(null, null, next);
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        if (RasterZoomScroll is null) return;
        float next = Math.Max(RasterZoomScroll.MinZoomFactor, RasterZoomScroll.ZoomFactor / 1.25f);
        RasterZoomScroll.ChangeView(null, null, next);
    }

    private void PlayRasterHandoff()
    {
        try { Microsoft.UI.Xaml.Media.Animation.ConnectedAnimationService.GetForCurrentView().GetAnimation("pageRaster")?.TryStart(RasterImage); }
        catch (Exception error) { AppLog.Warn("raster handoff skipped", error); }
    }

    private void DrawRegions(ISourcePreview value, bool showRegions)
    {
        Overlay.Children.Clear(); rectangles.Clear(); OcrLines.Items.Clear();
        var regions = showRegions && value.SourceCurrent && value.RasterPath is not null ? value.Source?.Regions ?? [] : [];
        var queryTerms = TextHighlightHelper.ExtractTerms(viewModel?.Query);
        currentRegionMatched = new bool[regions.Count];
        var ocrTexts = new List<string>(regions.Count);

        var baseStroke = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 59, 130, 246));
        var baseFill = new SolidColorBrush(Windows.UI.Color.FromArgb(20, 59, 130, 246));
        var hoverFill = new SolidColorBrush(Windows.UI.Color.FromArgb(48, 59, 130, 246));
        var matchStroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
        var matchFill = new SolidColorBrush(Windows.UI.Color.FromArgb(56, 245, 158, 11));

        for (int i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            int lineIndex = i;
            bool isMatch = !string.IsNullOrWhiteSpace(region.Text) && queryTerms.Count > 0
                && queryTerms.Any(t => region.Text.Contains(t, StringComparison.OrdinalIgnoreCase));
            currentRegionMatched[i] = isMatch;
            if (!string.IsNullOrWhiteSpace(region.Text))
                ocrTexts.Add(region.Text);

            var box = PreviewGeometry.Project(region, value.PixelWidth, value.PixelHeight);
            double fitScale = (RasterImage?.Width > 0 && value.PixelWidth > 0) ? RasterImage.Width / value.PixelWidth : 1.0;
            double zoom = RasterZoomScroll?.ZoomFactor > 0 ? RasterZoomScroll.ZoomFactor : 1.0;
            double effScale = Math.Max(0.1, fitScale * zoom);
            var rect = new Rectangle
            {
                Width = box.Width,
                Height = box.Height,
                RadiusX = 3,
                RadiusY = 3,
                Stroke = isMatch ? matchStroke : baseStroke,
                StrokeThickness = Math.Clamp((isMatch ? 2.5 : 1.25) / effScale, 0.75, 12.0),
                Fill = isMatch ? matchFill : baseFill,
                IsTabStop = true
            };
            if (!string.IsNullOrWhiteSpace(region.Text))
            {
                ToolTipService.SetToolTip(rect, $"点击复制：{region.Text}");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(rect, $"第 {region.Line + 1} 行 OCR 文本：{region.Text}");
            }
            rect.PointerEntered += (_, _) =>
            {
                if (OcrLines.SelectedIndex != lineIndex)
                    rect.Fill = isMatch ? matchFill : hoverFill;
            };
            rect.PointerExited += (_, _) =>
            {
                if (OcrLines.SelectedIndex != lineIndex)
                    rect.Fill = isMatch ? matchFill : baseFill;
            };
            rect.Tapped += (_, _) =>
            {
                if (lineIndex < OcrLines.Items.Count) OcrLines.SelectedIndex = lineIndex;
                if (!string.IsNullOrWhiteSpace(region.Text))
                {
                    if (UiErrorGuard.TrySetClipboardText(region.Text, "SourcePreviewPane.CopyOcrLine", out var clipErr))
                        BoxStatus.Text = $"已复制第 {region.Line + 1} 行文本到剪贴板";
                    else
                        BoxStatus.Text = $"写入剪贴板失败：{clipErr}";
                }
            };
            Canvas.SetLeft(rect, box.X); Canvas.SetTop(rect, box.Y);
            Overlay.Children.Add(rect); rectangles.Add(rect);
            OcrLines.Items.Add(new ListBoxItem { Content = $"{region.Line + 1}. {region.Text ?? UiText.OcrLineFallback}", Tag = region.Line });
        }
        currentOcrTexts = ocrTexts.ToArray();
        if (CopyAllOcrBtn != null)
            CopyAllOcrBtn.Visibility = currentOcrTexts.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OcrLines.Visibility = regions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        int matchCount = currentRegionMatched.Count(m => m);
        BoxStatus.Text = regions.Count == 0
            ? UiText.NoOcrBoxes
            : matchCount > 0
                ? $"已索引 {regions.Count} 个文字行（{matchCount} 处命中高亮）；点击图上选框可直接复制。"
                : $"已索引 {regions.Count} 个文字行位置；点击图上选框可直接复制文字。";
        Overlay.Visibility = ShowBoxes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLineSelected(object sender, SelectionChangedEventArgs e)
    {
        var baseStroke = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 59, 130, 246));
        var matchStroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
        var selectedStroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 242, 169, 0));
        for (int n = 0; n < rectangles.Count; n++)
        {
            bool sel = n == OcrLines.SelectedIndex;
            bool isMatch = n < currentRegionMatched.Length && currentRegionMatched[n];
            rectangles[n].StrokeThickness = sel ? 8 : (isMatch ? 5 : 2.5);
            rectangles[n].Stroke = sel ? selectedStroke : (isMatch ? matchStroke : baseStroke);
        }
        if (OcrLines.SelectedIndex >= 0 && OcrLines.SelectedIndex < rectangles.Count && RasterZoomScroll is not null)
        {
            var r = rectangles[OcrLines.SelectedIndex];
            float z = RasterZoomScroll.ZoomFactor;
            double targetY = Math.Max(0, Canvas.GetTop(r) * z - RasterZoomScroll.ViewportHeight * 0.35);
            double targetX = Math.Max(0, Canvas.GetLeft(r) * z - RasterZoomScroll.ViewportWidth * 0.25);
            RasterZoomScroll.ChangeView(targetX, targetY, null);
        }
    }

    private void OnCopyAllOcrClick(object sender, RoutedEventArgs e)
    {
        if (currentOcrTexts.Length == 0) return;
        string all = string.Join(Environment.NewLine, currentOcrTexts);
        if (UiErrorGuard.TrySetClipboardText(all, "SourcePreviewPane.CopyAllOcr", out var err))
            BoxStatus.Text = $"已复制全部 {currentOcrTexts.Length} 行 OCR 文字到剪贴板";
        else
            BoxStatus.Text = $"写入剪贴板失败：{err}";
    }

    private void OnZenToggleClick(object sender, RoutedEventArgs e)
    {
        bool zen = ZenToggleBtn?.IsChecked == true;
        ZenModeToggled?.Invoke(this, zen);
    }

    private void OnBoxesChanged(object sender, RoutedEventArgs e)
    {
        if (Overlay is not null) Overlay.Visibility = ShowBoxes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnExactOpen(object sender, RoutedEventArgs e)
    {
        if (viewModel is null || item is null || preview?.SourceCurrent != true || preview.CanNavigate != true) return;
        ExactOpen.IsEnabled = false; long epoch = generation;
        try { var result = await viewModel.NavigateAsync(item, request?.Token ?? default); if (epoch == generation) Notice.Text = result.Message; }
        catch (Exception error) { if (epoch == generation) Notice.Text = UiText.PreciseOpenFailed(error.Message); }
        finally { if (epoch == generation) ExactOpen.IsEnabled = preview?.SourceCurrent == true && preview.CanNavigate; }
    }

    private async void OnOpenFile(object sender, RoutedEventArgs e) =>
        await UiErrorGuard.RunSafeAsync(async () =>
        {
            if (viewModel is not null && item is not null) await viewModel.OpenHitAsync(item);
        }, "SourcePreviewPane.OnOpenFile", msg => Notice.Text = msg);

    private async void OnClose(object sender, RoutedEventArgs e)
    {
        try { await ClearAsync(); CloseRequested?.Invoke(this, EventArgs.Empty); }
        catch (Exception error) { Notice.Text = UiText.PreviewCleanupFailed(error.Message); }
    }

    public async Task ClearAsync()
    {
        ++generation; request?.Cancel(); request?.Dispose(); request = null; var old = preview; preview = null;
        if (ZenToggleBtn != null) ZenToggleBtn.IsChecked = false;
        if (isSharedWebPreview) webPreview.Detach(WebPreviewHost);
        else webPreview.Dispose(WebPreviewHost);
        ResetRaster(); LoadingRing.IsActive = false; LoadingRing.Visibility = Visibility.Collapsed;
        viewModel = null; item = null;
        if (old is not null) await old.DisposeAsync();
    }

    internal void ReleaseIdleResources(TimeSpan webViewIdleThreshold, bool forceWebView = false)
    {
        webPreview.ReleaseIfIdle(WebPreviewHost, webViewIdleThreshold, forceWebView);
        if (forceWebView) RasterImage.Source = null;
    }

    private void ResetRaster()
    {
        currentRasterPath = null; currentRasterDecodedWidth = 0; currentFitZoomFactor = 1.0f; upgradingRasterToFullRes = false;
        ExactOpen.IsEnabled = false; RasterImage.Source = null; RasterArea.Visibility = Visibility.Collapsed;
        webPreview.Hide(WebPreviewHost);
        PreviewToolbar.Visibility = Visibility.Collapsed; PageStepperPanel.Visibility = Visibility.Collapsed;
        if (CopyAllOcrBtn != null) CopyAllOcrBtn.Visibility = Visibility.Collapsed;
        currentOcrTexts = []; currentRegionMatched = [];
        Overlay.Children.Clear(); rectangles.Clear(); OcrLines.Items.Clear(); OcrLines.Visibility = Visibility.Collapsed; BoxStatus.Text = "";
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        FitRasterToViewport();
        if (RasterArea.Visibility == Visibility.Visible) ApplyFitZoom();
    }

    private void FitRasterToViewport()
    {
        if (PreviewScroll is null) return;
        if (PreviewScroll.ActualHeight > 0)
        {
            double height = Math.Clamp(PreviewScroll.ActualHeight * 0.56, 220, 560);
            if (RasterArea is not null && Math.Abs(RasterArea.Height - height) > .5) RasterArea.Height = height;
            if (WebPreviewHost is not null && Math.Abs(WebPreviewHost.Height - height) > .5) WebPreviewHost.Height = height;
        }
    }

    internal void FocusCloseButton() => ClosePreview.Focus(FocusState.Keyboard);

    internal void ShowRasterInViewport()
    {
        if (RasterArea.Visibility != Visibility.Visible) return;
        UpdateLayout();
        double offset = PreviewScroll.VerticalOffset + RasterArea.TransformToVisual(PreviewScroll).TransformPoint(new Windows.Foundation.Point()).Y;
        PreviewScroll.ChangeView(null, Math.Clamp(offset, 0, PreviewScroll.ScrollableHeight), null, true);
    }

    internal bool HasActivePreview => preview is not null;
    internal int OverlayCount => rectangles.Count;
    internal IReadOnlyList<Rectangle> OverlayRectangles => rectangles;
    internal FrameworkElement RasterFrame => PixelFrame;
}

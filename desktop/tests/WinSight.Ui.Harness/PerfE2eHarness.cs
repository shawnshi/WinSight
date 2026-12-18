using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinSight.App.Services;
using WinSight.App.ViewModels;
using WinSight.App.Views;
using WinSight.Core;

namespace WinSight.Ui.Harness;

internal sealed class PerfE2eHarnessApp : HarnessApp
{
    private readonly string outputDir;

    internal PerfE2eHarnessApp(string outputDir) : base(outputDir, automated: true)
    {
        this.outputDir = Path.GetFullPath(outputDir);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Window? window = null;
        SearchPage? page = null;
        string? fatalError = null;

        try
        {
            Directory.CreateDirectory(outputDir);
            WinSight.Core.Diagnostics.AppLog.Initialize(outputDir, "ui-perf-e2e");
            string pngA = Path.Combine(outputDir, "fixture_a_1600x1200.png");
            string pngB = Path.Combine(outputDir, "fixture_b_1600x1200.png");
            string mdA = Path.Combine(outputDir, "fixture_a.md");
            string mdB = Path.Combine(outputDir, "fixture_b.md");

            await CreatePngFixtureAsync(pngA, 1600, 1200, 40);
            await CreatePngFixtureAsync(pngB, 1600, 1200, 160);
            CreateMarkdownFixture(mdA, "医疗数字化架构评估报告 A");
            CreateMarkdownFixture(mdB, "医院信息系统信创演进规划 B");

            await using var backend = new SyntheticDesktopBackend(outputDir);
            var hitPool = BuildHitPool(outputDir, pngA, pngB, mdA, mdB);

            backend.SearchHandler = async (req, ct) =>
            {
                await Task.Delay(1, ct);
                if (req.Mode == SearchMode.Keyword)
                    return new SearchResponse(hitPool, TimeSpan.FromMilliseconds(1), false, null);
                var reordered = hitPool.Skip(1).Append(hitPool[0]).ToArray();
                return new SearchResponse(reordered, TimeSpan.FromMilliseconds(1), true, null);
            };

            string activeRaster = pngA;
            backend.PreviewHandler = async (hit, ct) =>
            {
                await Task.Delay(1, ct);
                bool isMd = hit.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
                string? raster = isMd ? null : (hit.Path.Contains("_b_", StringComparison.Ordinal) ? pngB : activeRaster);
                return new PerfPreviewFixture(raster, isMd ? "Markdown 文本摘要" : "PDF 页面 OCR 摘要", isMd ? 0 : 1600, isMd ? 0 : 1200);
            };

            page = new SearchPage(backend, null, Path.Combine(outputDir, "data")) { FirstRunTipEnabled = false };
            var captureHost = (Grid)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                "<Grid xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Background=\"{ThemeResource ApplicationPageBackgroundThemeBrush}\" />");
            captureHost.Children.Add(page);

            window = new Window { Title = "WinSight UI Perf E2E Baseline", Content = captureHost };
            window.Activate();
            await Task.Delay(250);
            await WaitForNextRenderAsync();

            var list = (ListView)page.FindName("ResultsListView");
            var previewHost = (SplitView)page.FindName("PreviewHost");
            var docRasterImage = (Image)page.FindName("DocumentRasterImage");
            var docRasterBorder = (FrameworkElement)page.FindName("DocumentRasterBorder");
            var pane = page.PreviewControl;
            var paneRasterImage = (Image)pane.FindName("RasterImage");

            // 1. Search render latency (query set -> P1+P2 Hits + Rendered frame)
            var initialHitGroupsRef = page.ViewModel.HitGroups;
            var searchTrials = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                string q = $"医院 架构 评估 {i}";
                var sw = Stopwatch.StartNew();
                page.ViewModel.Query = q;
                await UntilAsync(() => !page.ViewModel.IsLoading && page.ViewModel.Hits.Count >= 60 && list.Items.Count > 0, 5000);
                await WaitForNextRenderAsync();
                sw.Stop();
                searchTrials.Add(Math.Round(sw.Elapsed.TotalMilliseconds, 2));
            }
            bool hitGroupsInPlaceOk = ReferenceEquals(page.ViewModel.HitGroups, initialHitGroupsRef);

            // 2. Pane raster decode + first pixel (1600x1200 PNG)
            previewHost.IsPaneOpen = true;
            page.UpdateLayout();
            await WaitForNextRenderAsync();

            var paneColdMs = 0.0;
            var paneTrials = new List<double>();
            var itemA = new SearchItemViewModel(new SearchHit(9001, Path.Combine(outputDir, "doc_a.pdf"), "pdf", 0.95, "hybrid", "ctx a", 1, 1, "page"));
            var itemB = new SearchItemViewModel(new SearchHit(9002, Path.Combine(outputDir, "doc_b_img.pdf"), "pdf", 0.94, "hybrid", "ctx b", 1, 1, "page"));
            for (int i = 0; i < 5; i++)
            {
                var target = (i % 2 == 0) ? itemA : itemB;
                var sw = Stopwatch.StartNew();
                await pane.ShowAsync(page.ViewModel, target);
                await UntilAsync(() => paneRasterImage.Source is not null && paneRasterImage.ActualWidth > 0, 5000);
                await WaitForNextRenderAsync();
                sw.Stop();
                double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                if (i == 0) paneColdMs = ms;
                paneTrials.Add(ms);
            }
            await pane.ClearAsync();
            previewHost.IsPaneOpen = false;
            page.UpdateLayout();
            await WaitForNextRenderAsync();

            // 3. Hero preview latency (Selection change -> 60ms debounce + decode + Rendered frame)
            var heroTrials = new List<double>();
            for (int i = 0; i < 4; i++)
            {
                int targetIdx = i % 2 == 0 ? 0 : 1;
                activeRaster = i % 2 == 0 ? pngA : pngB;
                page.ViewModel.SelectedIndex = targetIdx == 0 ? 2 : 3;
                await Task.Delay(120);
                var sw = Stopwatch.StartNew();
                page.ViewModel.SelectedIndex = targetIdx;
                await UntilAsync(() => docRasterImage.Source is not null && docRasterBorder.Visibility == Visibility.Visible, 5000);
                await WaitForNextRenderAsync();
                sw.Stop();
                heroTrials.Add(Math.Round(sw.Elapsed.TotalMilliseconds, 2));
            }

            // 4. HTML cap checks (independent of WebView2 control timing) + WebView2 Markdown first paint
            // 580,000 CJK chars * 3 UTF-8 bytes = 1.74 MB (> 1536 KB cap), truncated to ~524k chars (< 950k char NavigateToString guard).
            string bigHtml = Path.Combine(outputDir, "big_1750kb.html");
            await File.WriteAllTextAsync(bigHtml, "<html><body><p>" + new string('中', 580_000) + "</p></body></html>", Encoding.UTF8);
            string? truncatedHtml = await RichDocumentPreviewService.BuildPreviewHtmlAsync(bigHtml, false, null, CancellationToken.None);
            bool htmlCap1536KbOk = truncatedHtml is not null && truncatedHtml.Contains("1536 KB", StringComparison.Ordinal);

            string hugeCharsHtml = Path.Combine(outputDir, "huge_chars.html");
            await File.WriteAllTextAsync(hugeCharsHtml, "<html><body><p>" + new string('x', 1_020_000) + "</p></body></html>", Encoding.UTF8);
            string? nulledHtml = await RichDocumentPreviewService.BuildPreviewHtmlAsync(hugeCharsHtml, false, null, CancellationToken.None);
            bool htmlOversizeCharsNullOk = nulledHtml is null;

            double? wvColdMs = null, wvWarmMs = null, wvPostIdleMs = null;
            string? wvError = null;
            bool paneSharedReparentOk = false;
            bool zeroRefinementDelayOk = QuickSearchViewModel.SemanticRefinementDelay == TimeSpan.Zero;
            try
            {
                int mdAIdx = -1, mdBIdx = -1;
                for (int idx = 0; idx < page.ViewModel.Hits.Count; idx++)
                {
                    if (string.Equals(page.ViewModel.Hits[idx].Path, mdA, StringComparison.OrdinalIgnoreCase)) mdAIdx = idx;
                    else if (string.Equals(page.ViewModel.Hits[idx].Path, mdB, StringComparison.OrdinalIgnoreCase)) mdBIdx = idx;
                }
                if (mdAIdx < 0 || mdBIdx < 0)
                    throw new InvalidOperationException($"Markdown fixtures missing from Hits: mdAIdx={mdAIdx}, mdBIdx={mdBIdx}");

                async Task<double> MeasureWebPreviewAsync(int hitIndex)
                {
                    var navTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Handler(SandboxedWebPreviewHost _) => navTcs.TrySetResult();
                    SandboxedWebPreviewHost.NavigationCompletedForDiagnostics += Handler;
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        page.ViewModel.SelectedIndex = hitIndex;
                        var completed = await Task.WhenAny(navTcs.Task, Task.Delay(10000));
                        if (completed != navTcs.Task)
                            throw new TimeoutException("WebView2 NavigationCompleted timed out after 10s.");
                        await WaitForNextRenderAsync();
                        sw.Stop();
                        return Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                    }
                    finally
                    {
                        SandboxedWebPreviewHost.NavigationCompletedForDiagnostics -= Handler;
                    }
                }

                wvColdMs = await MeasureWebPreviewAsync(mdAIdx);
                wvWarmMs = await MeasureWebPreviewAsync(mdBIdx);
                page.ReleaseIdleResources(TimeSpan.Zero, forceWebView: true);
                await WaitForNextRenderAsync();
                wvPostIdleMs = await MeasureWebPreviewAsync(mdAIdx);

                // Shared WebView2 reparenting from Hero DocumentWebHost -> SourcePreviewPane WebPreviewHost
                var navPaneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void PaneNavHandler(SandboxedWebPreviewHost _) => navPaneTcs.TrySetResult();
                SandboxedWebPreviewHost.NavigationCompletedForDiagnostics += PaneNavHandler;
                try
                {
                    previewHost.IsPaneOpen = true;
                    page.UpdateLayout();
                    await WaitForNextRenderAsync();
                    await pane.ShowAsync(page.ViewModel, page.ViewModel.Hits[mdAIdx]);
                    var paneDone = await Task.WhenAny(navPaneTcs.Task, Task.Delay(8000));
                    paneSharedReparentOk = paneDone == navPaneTcs.Task;
                }
                finally
                {
                    SandboxedWebPreviewHost.NavigationCompletedForDiagnostics -= PaneNavHandler;
                    await pane.ClearAsync();
                    previewHost.IsPaneOpen = false;
                    page.UpdateLayout();
                }
            }
            catch (Exception ex)
            {
                wvError = $"{ex.GetType().Name}: {ex.Message}";
            }

            bool allS4Passed = hitGroupsInPlaceOk && zeroRefinementDelayOk && paneSharedReparentOk && htmlCap1536KbOk && htmlOversizeCharsNullOk && wvError is null;
            var report = new
            {
                generatedAtUtc = DateTimeOffset.UtcNow,
                searchRender = new
                {
                    hitCount = page.ViewModel.Hits.Count,
                    trialsMs = searchTrials,
                    p50Ms = Math.Round(Percentile(searchTrials, 0.50), 2),
                    p95Ms = Math.Round(Percentile(searchTrials, 0.95), 2),
                    maxMs = searchTrials.Max()
                },
                paneRasterDecode = new
                {
                    coldMs = paneColdMs,
                    trialsMs = paneTrials,
                    p50Ms = Math.Round(Percentile(paneTrials, 0.50), 2),
                    p95Ms = Math.Round(Percentile(paneTrials, 0.95), 2)
                },
                heroPreview = new
                {
                    trialsMs = heroTrials,
                    p50Ms = Math.Round(Percentile(heroTrials, 0.50), 2),
                    p95Ms = Math.Round(Percentile(heroTrials, 0.95), 2)
                },
                webView2Markdown = new
                {
                    coldInitMs = wvColdMs,
                    warmRepeatMs = wvWarmMs,
                    postIdleReinitMs = wvPostIdleMs,
                    error = wvError
                },
                s4Checks = new
                {
                    hitGroupsInPlaceOk,
                    zeroRefinementDelayOk,
                    paneSharedReparentOk,
                    htmlCap1536KbOk,
                    htmlOversizeCharsNullOk,
                    allS4Passed
                }
            };

            await File.WriteAllTextAsync(
                Path.Combine(outputDir, "ui-perf-e2e.json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            if (!allS4Passed)
                throw new InvalidOperationException($"S4 UI E2E checks failed: hitGroups={hitGroupsInPlaceOk}, delay={zeroRefinementDelayOk}, reparent={paneSharedReparentOk}, cap={htmlCap1536KbOk}, oversize={htmlOversizeCharsNullOk}, wvErr={wvError}");
        }
        catch (Exception ex)
        {
            fatalError = ex.ToString();
            await File.WriteAllTextAsync(
                Path.Combine(outputDir, "ui-perf-e2e-error.txt"),
                fatalError);
        }
        finally
        {
            try { if (page is not null) await page.PreviewControl.ClearAsync(); } catch { }
            Environment.ExitCode = fatalError is null ? 0 : 1;
            window?.Close();
            Exit();
        }
    }

    private static SearchHit[] BuildHitPool(string root, string pngA, string pngB, string mdA, string mdB)
    {
        var list = new List<SearchHit>(60);
        list.Add(new SearchHit(1, Path.Combine(root, "grp1", "hero_a.pdf"), "pdf", 0.98, "hybrid", "医院信息化建设方案 pdf 第 1 页", 1, 1, "page"));
        list.Add(new SearchHit(2, Path.Combine(root, "grp1", "hero_b_b.pdf"), "pdf", 0.97, "hybrid", "电子病历六级评审方案 pdf 第 2 页", 2, 2, "page"));
        list.Add(new SearchHit(3, Path.Combine(root, "grp1", "filler1.txt"), "doc", 0.96, "keyword", "普通文本对照项 1", 1, 1, "chunk"));
        list.Add(new SearchHit(4, Path.Combine(root, "grp1", "filler2.txt"), "doc", 0.95, "keyword", "普通文本对照项 2", 1, 1, "chunk"));
        list.Add(new SearchHit(5, mdA, "doc", 0.94, "hybrid", "Markdown 文档预览测试 A", 1, 1, "chunk"));
        list.Add(new SearchHit(6, mdB, "doc", 0.93, "hybrid", "Markdown 文档预览测试 B", 1, 1, "chunk"));

        for (int i = 7; i <= 60; i++)
        {
            string grp = $"grp{(i % 6) + 1}";
            string p = Path.Combine(root, grp, $"document_{i:D2}.docx");
            list.Add(new SearchHit(i, p, "doc", Math.Max(0.3, 0.92 - i * 0.005), i % 2 == 0 ? "hybrid" : "keyword",
                $"公立医院高质量发展与临床辅助决策系统实施方案第 {i} 节", 1, 1, "paragraph"));
        }
        return list.ToArray();
    }

    private static async Task CreatePngFixtureAsync(string path, int width, int height, byte seed)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int idx = row + x * 4;
                pixels[idx] = (byte)((x + seed) & 0xFF);
                pixels[idx + 1] = (byte)((y + seed) & 0xFF);
                pixels[idx + 2] = (byte)(((x ^ y) + seed) & 0xFF);
                pixels[idx + 3] = 255;
            }
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var reader = stream.AsStreamForRead();
        await reader.CopyToAsync(fs);
    }

    private static void CreateMarkdownFixture(string path, string title)
    {
        var sb = new StringBuilder(42 * 1024);
        sb.AppendLine($"# {title}");
        sb.AppendLine();
        for (int i = 1; i <= 120; i++)
        {
            sb.AppendLine($"## 第 {i} 节：医院信息化与数据治理");
            sb.AppendLine("在三级公立医院高质量发展背景下，围绕电子病历应用水平六级与互联互通五乙评审标准，构建临床语义层与可审计工作流。");
            sb.AppendLine();
            if (i % 10 == 0)
            {
                sb.AppendLine("| 指标 | 目标值 | 状态 |");
                sb.AppendLine("| :--- | :--- | :--- |");
                sb.AppendLine("| 端到端时延 | <= 60ms | 进行中 |");
                sb.AppendLine();
            }
        }
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static async Task UntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("UI condition timed out.");
            await Task.Delay(15);
        }
    }

    private static Task WaitForNextRenderAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendered -= handler;
            tcs.TrySetResult();
        };
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendered += handler;
        return tcs.Task;
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(static x => x).ToArray();
        double rank = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }

    private sealed class PerfPreviewFixture(string? rasterPath, string excerpt, int w, int h) : ISourcePreview
    {
        public string Excerpt => excerpt;
        public SourceAnchor? Source => rasterPath is null ? null : new SourceAnchor(new("pdf-page", Page: 1), "ocr", Regions: new OcrTextRegion[] { new OcrTextRegion(0, 0.1, 0.1, 0.3, 0.05, excerpt) });
        public string? RasterPath => rasterPath;
        public int PixelWidth => w;
        public int PixelHeight => h;
        public string Notice => "Synthetic perf preview";
        public bool SourceCurrent => true;
        public bool CanNavigate => false;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Storage;
using Windows.Storage.FileProperties;
using WinSight.Core;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Search;

namespace WinSight.Cli;

internal sealed record PerfGateOptions(
    string Mode,
    int Iterations,
    int PreviewSamples,
    string? OutPath,
    string? QueriesFile,
    string? ThresholdsFile,
    bool Strict,
    bool Extended = false);

internal sealed record PerfGateQuerySet(
    string[] SingleTerm,
    string[] MultiTerm,
    string[] LongSentence);

internal sealed record PerfGateThresholds(
    double SingleTermKeywordP95Ms = 50.0,
    double SingleTermKeywordNoLexBinP95Ms = 300.0,
    double MultiTermKeywordP95Ms = 150.0,
    double MultiTermKeywordNoLexBinP95Ms = 600.0,
    double LongSentenceKeywordP95Ms = 250.0,
    double LongSentenceKeywordNoLexBinP95Ms = 1500.0,
    double SingleTermHybridP2P95Ms = 250.0,
    double MultiTermHybridP2P95Ms = 350.0,
    double LongSentenceHybridP2P95Ms = 450.0,
    double RerankP3P95Ms = 600.0,
    double ThumbnailColdP95Ms = 500.0,
    double ThumbnailWarmP95Ms = 15.0,
    double PreviewColdFastP95Ms = 600.0,
    double PreviewColdOfficeP95Ms = 12000.0,
    double PreviewWarmP95Ms = 50.0,
    double PeakWorkingSetMiB = 1400.0,
    double PeakPrivateMemoryMiB = 1000.0,
    double InferencePeakWorkingSetMiB = 2600.0,
    double InferencePeakPrivateMiB = 3000.0,
    double AvgCpuMsPerQuery = 350.0);

internal sealed record LatencyBucketStats(
    string Bucket,
    string Phase,
    int Runs,
    double P50Ms,
    double P95Ms,
    double MaxMs,
    double AvgMs,
    double MinMs,
    double AvgHits);

internal sealed record ThumbnailPreviewSampleStats(
    string SampleId,
    string Extension,
    long? FileSizeBytes,
    string ThumbnailMethod,
    double? ThumbnailColdMs,
    double? ThumbnailWarmMs,
    double? PreviewColdMs,
    double? PreviewWarmMs,
    bool PreviewHasRaster,
    int PreviewWidth,
    int PreviewHeight,
    string? Note);

internal sealed record ThumbnailPreviewSummary(
    int SampledFiles,
    int ThumbnailsExtracted,
    int PreviewsSucceeded,
    double? ThumbnailColdP50Ms,
    double? ThumbnailColdP95Ms,
    double? ThumbnailWarmP50Ms,
    double? ThumbnailWarmP95Ms,
    double? PreviewColdP50Ms,
    double? PreviewColdP95Ms,
    double? PreviewColdFastP95Ms,
    double? PreviewColdOfficeP95Ms,
    double? PreviewWarmP50Ms,
    double? PreviewWarmP95Ms,
    IReadOnlyList<ThumbnailPreviewSampleStats> Samples);

internal sealed record ResourceConsumptionSummary(
    double BaselineWorkingSetMiB,
    double PeakWorkingSetMiB,
    double FinalWorkingSetMiB,
    double BaselinePrivateMemoryMiB,
    double PeakPrivateMemoryMiB,
    double ManagedHeapAfterMiB,
    double TotalCpuMs,
    double AvgCpuMsPerQuery,
    int TotalQueriesExecuted,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int InferenceChildProcessesObserved,
    double InferencePeakWorkingSetMiB,
    double InferencePeakPrivateMiB,
    double InferenceTotalCpuMs);

internal sealed record PerfGateReport(
    DateTimeOffset GeneratedAtUtc,
    string Mode,
    int Iterations,
    bool Strict,
    long TotalIndexedFiles,
    long TotalIndexedSegments,
    long EmbeddedSegments,
    bool HasLexBin,
    bool HasPathBin,
    bool HasVecBin,
    bool SemanticAvailable,
    double ColdKeywordWarmupMs,
    double? ColdHybridWarmupMs,
    double? ColdRerankWarmupMs,
    IReadOnlyList<LatencyBucketStats> QueryLatency,
    ThumbnailPreviewSummary ThumbnailAndPreview,
    ResourceConsumptionSummary Resources,
    PerfGateThresholds ActiveThresholds,
    bool Passed,
    IReadOnlyList<string> Violations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExtendedPerfDiagnostics? Extended = null);

internal static class PerfGateRunner
{
    private const int ShellExtractTimeoutMs = 3000;
    private const long MaxMemoryRasterBytes = 4L * 1024 * 1024;
    private const long MaxOoxmlThumbnailBytes = 512 * 1024;

    private static readonly string[] DefaultSingleTerm =
        ["医院", "方案", "架构", "report", "pdf"];

    private static readonly string[] DefaultMultiTerm =
        ["电子病历 六级", "医院 信息化 规划", "公立医院 高质量发展 评估", "智慧医院 评审 标准", "design architecture review"];

    private static readonly string[] DefaultLongSentence =
        [
            "公立医院高质量发展与电子病历应用水平分级评价实施方案",
            "基于大模型和智能体的三甲医院临床辅助决策系统建设方案",
            "如何通过DRG医保支付改革优化医院运营成本与医疗质量管理",
            "hospital digital transformation clinical decision support architecture plan"
        ];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff" };

    private static readonly HashSet<string> OoxmlExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".pptx", ".xlsx" };

    private static readonly HashSet<string> PdfAndOfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".docx", ".pptx", ".xlsx", ".doc", ".ppt", ".xls" };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".markdown", ".txt", ".html", ".htm", ".csv", ".json", ".cs" };

    private static readonly HashSet<string> NonVisualExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".markdown", ".json", ".xml", ".yaml", ".yml", ".csv", ".log", ".ini", ".toml", ".cs", ".ts", ".js", ".py", ".rs", ".ps1" };

    internal static async Task<(PerfGateReport Report, int ExitCode)> RunAsync(
        DesktopBackend backend,
        string dataDir,
        string? appDir,
        PerfGateOptions options,
        JsonSerializerOptions jsonOptions,
        CancellationToken ct)
    {
        var totalClock = Stopwatch.StartNew();
        using var selfProc = Process.GetCurrentProcess();
        var runStartUtc = DateTime.UtcNow;
        var cpuStart = selfProc.TotalProcessorTime;
        int g0Start = GC.CollectionCount(0);
        int g1Start = GC.CollectionCount(1);
        int g2Start = GC.CollectionCount(2);

        selfProc.Refresh();
        double baselineWsMiB = BytesToMiB(selfProc.WorkingSet64);
        double baselinePrivMiB = BytesToMiB(selfProc.PrivateMemorySize64);
        double peakWsMiB = baselineWsMiB;
        double peakPrivMiB = baselinePrivMiB;
        double infPeakWsMiB = 0;
        double infPeakPrivMiB = 0;
        var observedInferencePids = new Dictionary<int, (double CpuMs, double WsMiB, double PrivMiB)>();

        void SampleResources()
        {
            selfProc.Refresh();
            double ws = BytesToMiB(selfProc.WorkingSet64);
            double priv = BytesToMiB(selfProc.PrivateMemorySize64);
            if (ws > peakWsMiB) peakWsMiB = ws;
            if (priv > peakPrivMiB) peakPrivMiB = priv;

            foreach (var hostName in new[] { "WinSight.InferenceHost", "WinSight.OcrHost", "WinSight.WinMlHost", "WinSight.FoundryHost" })
            foreach (var p in Process.GetProcessesByName(hostName))
            {
                try
                {
                    if (p.HasExited) continue;
                    bool belongsToRun = false;
                    try
                    {
                        belongsToRun = p.StartTime.ToUniversalTime() >= runStartUtc.AddSeconds(-2);
                        if (!belongsToRun && !string.IsNullOrWhiteSpace(appDir) && p.MainModule?.FileName is { } mod)
                        {
                            belongsToRun = mod.StartsWith(Path.GetFullPath(appDir), StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch
                    {
                        belongsToRun = true;
                    }

                    if (!belongsToRun) continue;
                    double iws = BytesToMiB(p.WorkingSet64);
                    double ipriv = BytesToMiB(p.PrivateMemorySize64);
                    double icpu = p.TotalProcessorTime.TotalMilliseconds;
                    if (iws > infPeakWsMiB) infPeakWsMiB = iws;
                    if (ipriv > infPeakPrivMiB) infPeakPrivMiB = ipriv;
                    if (observedInferencePids.TryGetValue(p.Id, out var prev))
                    {
                        observedInferencePids[p.Id] = (Math.Max(prev.CpuMs, icpu), Math.Max(prev.WsMiB, iws), Math.Max(prev.PrivMiB, ipriv));
                    }
                    else
                    {
                        observedInferencePids[p.Id] = (icpu, iws, ipriv);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        var settings = await backend.LoadSettingsAsync(ct).ConfigureAwait(false);
        var status = await backend.GetStatusAsync(ct).ConfigureAwait(false);
        var metrics = await backend.GetStorageMetricsAsync(ct).ConfigureAwait(false);
        var indexDir = settings.IndexDirectory ?? Path.Combine(dataDir, "index");
        bool hasLexBin = File.Exists(Path.Combine(indexDir, "index.sqlite.lexbin"));
        bool hasPathBin = File.Exists(Path.Combine(indexDir, "index.sqlite.pathbin"));
        bool hasVecBin = File.Exists(Path.Combine(indexDir, "index.sqlite.vecbin"));

        var queries = LoadQuerySet(options.QueriesFile);
        var thresholds = LoadThresholds(options.ThresholdsFile, options.Strict);

        bool runHybrid = string.Equals(options.Mode, "hybrid", StringComparison.OrdinalIgnoreCase);
        bool semanticAvailable = false;

        // 1. Warmup pass (separated from steady-state P50/P95)
        SearchStageTrace? coldKwTrace = null;
        SearchStageTrace? coldHyTrace = null;
        SearchStageTrace? coldRrTrace = null;

        var kwWarmClock = Stopwatch.StartNew();
        SearchResponse kwWarmResp;
        if (options.Extended)
        {
            using (SearchDiagnosticsContext.BeginScope(out coldKwTrace))
                kwWarmResp = await backend.SearchAsync(new SearchRequest(queries.SingleTerm[0], Limit: 50, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
        }
        else
        {
            kwWarmResp = await backend.SearchAsync(new SearchRequest(queries.SingleTerm[0], Limit: 50, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
        }
        kwWarmClock.Stop();
        double coldKeywordWarmupMs = Math.Round(kwWarmClock.Elapsed.TotalMilliseconds, 2);
        double? coldHybridWarmupMs = null;
        double? coldRerankWarmupMs = null;
        var candidateHits = new Dictionary<long, SearchHit>();

        void CollectCandidates(IReadOnlyList<SearchHit> hits)
        {
            foreach (var h in hits)
            {
                if (h.FileId > 0 && !candidateHits.ContainsKey(h.FileId))
                    candidateHits[h.FileId] = h;
            }
        }
        void CollectHit(SearchHit h)
        {
            if (h.FileId > 0 && !candidateHits.ContainsKey(h.FileId))
                candidateHits[h.FileId] = h;
        }
        CollectCandidates(kwWarmResp.Hits);
        for (int wi = 1; wi < queries.SingleTerm.Length; wi++)
        {
            var extraWarm = await backend.SearchAsync(new SearchRequest(queries.SingleTerm[wi], Limit: 50, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
            CollectCandidates(extraWarm.Hits);
        }

        if (runHybrid)
        {
            var hyWarmClock = Stopwatch.StartNew();
            SearchResponse hyWarmResp;
            if (options.Extended)
            {
                using (SearchDiagnosticsContext.BeginScope(out coldHyTrace))
                    hyWarmResp = await backend.SearchAsync(
                        new SearchRequest(queries.MultiTerm[0], Limit: 50, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
            }
            else
            {
                hyWarmResp = await backend.SearchAsync(
                    new SearchRequest(queries.MultiTerm[0], Limit: 50, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
            }
            hyWarmClock.Stop();
            coldHybridWarmupMs = Math.Round(hyWarmClock.Elapsed.TotalMilliseconds, 2);
            semanticAvailable = hyWarmResp.SemanticAvailable;
            CollectCandidates(hyWarmResp.Hits);

            if (backend.SupportsRerank)
            {
                var rrWarmClock = Stopwatch.StartNew();
                SearchResponse? refined = null;
                var warmupCandidates = new List<string>(queries.MultiTerm.Length + queries.LongSentence.Length + queries.SingleTerm.Length);
                warmupCandidates.AddRange(queries.MultiTerm);
                warmupCandidates.AddRange(queries.LongSentence);
                warmupCandidates.AddRange(queries.SingleTerm);

                for (int wi = 0; wi < warmupCandidates.Count && refined is null; wi++)
                {
                    string wq = warmupCandidates[wi];
                    SearchResponse wHits = wi == 0
                        ? hyWarmResp
                        : await backend.SearchAsync(
                            new SearchRequest(wq, Limit: 50, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
                    if (wHits.Hits.Count < 2)
                        continue;

                    rrWarmClock.Restart();
                    if (options.Extended && coldRrTrace is null)
                    {
                        using (SearchDiagnosticsContext.BeginScope(out var candidateTrace))
                        {
                            refined = await backend.RefineHitsWithRerankerAsync(
                                wq, wHits.Hits, filters: null, code: false, cancellationToken: ct, allowColdLoad: true).ConfigureAwait(false);
                            if (refined is not null)
                                coldRrTrace = candidateTrace;
                        }
                    }
                    else
                    {
                        refined = await backend.RefineHitsWithRerankerAsync(
                            wq, wHits.Hits, filters: null, code: false, cancellationToken: ct, allowColdLoad: true).ConfigureAwait(false);
                    }
                }
                rrWarmClock.Stop();
                if (refined is not null)
                    coldRerankWarmupMs = Math.Round(rrWarmClock.Elapsed.TotalMilliseconds, 2);
            }
        }
        SampleResources();

        // 2. Steady-state search benchmark
        var bucketEntries = new (string Bucket, string[] Terms)[]
        {
            ("singleTerm", queries.SingleTerm),
            ("multiTerm", queries.MultiTerm),
            ("longSentence", queries.LongSentence)
        };

        var latencyStats = new List<LatencyBucketStats>();
        int totalQueriesExecuted = 0;

        foreach (var (bucketName, termList) in bucketEntries)
        {
            var kwTimes = new List<double>();
            var kwHitCounts = new List<int>();
            var hyTimes = new List<double>();
            var hyHitCounts = new List<int>();
            var p3Times = new List<double>();
            var p3HitCounts = new List<int>();

            for (int iter = 0; iter < options.Iterations; iter++)
            {
                foreach (var q in termList)
                {
                    ct.ThrowIfCancellationRequested();
                    var swKw = Stopwatch.StartNew();
                    var kwResp = await backend.SearchAsync(new SearchRequest(q, Limit: 50, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
                    swKw.Stop();
                    kwTimes.Add(swKw.Elapsed.TotalMilliseconds);
                    kwHitCounts.Add(kwResp.Hits.Count);
                    totalQueriesExecuted++;
                    CollectCandidates(kwResp.Hits);

                    if (runHybrid)
                    {
                        var swHy = Stopwatch.StartNew();
                        var hyResp = await backend.SearchAsync(
                            new SearchRequest(q, Limit: 50, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
                        swHy.Stop();
                        hyTimes.Add(swHy.Elapsed.TotalMilliseconds);
                        hyHitCounts.Add(hyResp.Hits.Count);
                        if (hyResp.SemanticAvailable) semanticAvailable = true;
                        totalQueriesExecuted++;
                        CollectCandidates(hyResp.Hits);

                        if (hyResp.Hits.Count >= 2)
                        {
                            var swP3 = Stopwatch.StartNew();
                            var p3Resp = await backend.RefineHitsWithRerankerAsync(q, hyResp.Hits, filters: null, code: false, cancellationToken: ct).ConfigureAwait(false);
                            swP3.Stop();
                            if (p3Resp is not null)
                            {
                                p3Times.Add(swP3.Elapsed.TotalMilliseconds);
                                p3HitCounts.Add(p3Resp.Hits.Count);
                                totalQueriesExecuted++;
                            }
                        }
                    }

                    SampleResources();
                }
            }

            latencyStats.Add(BuildBucketStats(bucketName, "keyword", kwTimes, kwHitCounts));
            if (runHybrid && hyTimes.Count > 0)
                latencyStats.Add(BuildBucketStats(bucketName, "hybrid_p2", hyTimes, hyHitCounts));
            if (runHybrid && p3Times.Count > 0)
                latencyStats.Add(BuildBucketStats(bucketName, "rerank_p3", p3Times, p3HitCounts));
        }

        // 3. Thumbnail & Preview benchmark on diverse local files
        var previewSummary = await BenchmarkThumbnailsAndPreviewsAsync(
            backend, candidateHits.Values, options.PreviewSamples, ct).ConfigureAwait(false);
        SampleResources();

        ExtendedPerfDiagnostics? extendedDiagnostics = null;
        if (options.Extended)
        {
            extendedDiagnostics = await PerfGateExtendedRunner.RunAsync(
                backend,
                runHybrid,
                options.PreviewSamples,
                coldKwTrace,
                coldHyTrace,
                coldRrTrace,
                candidateHits,
                CollectHit,
                SampleResources,
                Percentile,
                ct).ConfigureAwait(false);
        }

        selfProc.Refresh();
        var cpuEnd = selfProc.TotalProcessorTime;
        double totalCpuMs = Math.Round((cpuEnd - cpuStart).TotalMilliseconds, 2);
        double avgCpuPerQuery = totalQueriesExecuted > 0 ? Math.Round(totalCpuMs / totalQueriesExecuted, 2) : 0.0;
        double finalWsMiB = BytesToMiB(selfProc.WorkingSet64);
        double managedHeapMiB = BytesToMiB(GC.GetTotalMemory(false));
        double infTotalCpuMs = Math.Round(observedInferencePids.Values.Sum(v => v.CpuMs), 2);

        var resources = new ResourceConsumptionSummary(
            BaselineWorkingSetMiB: Math.Round(baselineWsMiB, 1),
            PeakWorkingSetMiB: Math.Round(peakWsMiB, 1),
            FinalWorkingSetMiB: Math.Round(finalWsMiB, 1),
            BaselinePrivateMemoryMiB: Math.Round(baselinePrivMiB, 1),
            PeakPrivateMemoryMiB: Math.Round(peakPrivMiB, 1),
            ManagedHeapAfterMiB: Math.Round(managedHeapMiB, 1),
            TotalCpuMs: totalCpuMs,
            AvgCpuMsPerQuery: avgCpuPerQuery,
            TotalQueriesExecuted: totalQueriesExecuted,
            Gen0Collections: GC.CollectionCount(0) - g0Start,
            Gen1Collections: GC.CollectionCount(1) - g1Start,
            Gen2Collections: GC.CollectionCount(2) - g2Start,
            InferenceChildProcessesObserved: observedInferencePids.Count,
            InferencePeakWorkingSetMiB: Math.Round(infPeakWsMiB, 1),
            InferencePeakPrivateMiB: Math.Round(infPeakPrivMiB, 1),
            InferenceTotalCpuMs: infTotalCpuMs);

        // 4. Evaluate thresholds
        var violations = EvaluateThresholds(
            latencyStats, previewSummary, resources, thresholds, hasLexBin, runHybrid, options.PreviewSamples);
        if (runHybrid && backend.SupportsRerank && !latencyStats.Any(s => s.Phase == "rerank_p3" && s.Runs > 0))
            Console.Error.WriteLine("[perf-gate] WARNING: SupportsRerank is true in hybrid mode, but rerank_p3 executed 0 runs.");

        var report = new PerfGateReport(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Mode: options.Mode,
            Iterations: options.Iterations,
            Strict: options.Strict,
            TotalIndexedFiles: status.Files,
            TotalIndexedSegments: metrics?.TotalSegments ?? 0,
            EmbeddedSegments: metrics?.EmbeddedSegments ?? 0,
            HasLexBin: hasLexBin,
            HasPathBin: hasPathBin,
            HasVecBin: hasVecBin,
            SemanticAvailable: semanticAvailable,
            ColdKeywordWarmupMs: coldKeywordWarmupMs,
            ColdHybridWarmupMs: coldHybridWarmupMs,
            ColdRerankWarmupMs: coldRerankWarmupMs,
            QueryLatency: latencyStats,
            ThumbnailAndPreview: previewSummary,
            Resources: resources,
            ActiveThresholds: thresholds,
            Passed: violations.Count == 0,
            Violations: violations,
            Extended: extendedDiagnostics);

        if (!string.IsNullOrWhiteSpace(options.OutPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(options.OutPath));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(options.OutPath, JsonSerializer.Serialize(report, jsonOptions), ct).ConfigureAwait(false);
        }

        WriteStderrScorecard(report, totalClock.Elapsed);
        return (report, report.Passed ? 0 : 3);
    }

    private static async Task<ThumbnailPreviewSummary> BenchmarkThumbnailsAndPreviewsAsync(
        DesktopBackend backend,
        IEnumerable<SearchHit> candidates,
        int maxSamples,
        CancellationToken ct)
    {
        if (maxSamples <= 0)
        {
            return new ThumbnailPreviewSummary(0, 0, 0, null, null, null, null, null, null, null, null, null, null, []);
        }

        var eligible = new List<SearchHit>();
        foreach (var hit in candidates)
        {
            if (string.IsNullOrWhiteSpace(hit.Path) || hit.MatchType == "folder") continue;
            try
            {
                if (!File.Exists(hit.Path)) continue;
                var attrs = File.GetAttributes(hit.Path);
                const int cloudMask = 0x1000 | 0x40000 | 0x400000;
                if (((int)attrs & cloudMask) != 0) continue;
                eligible.Add(hit);
            }
            catch { }
        }

        // Prioritize diversity: images, OOXML, PDF, text
        var picked = new List<SearchHit>(maxSamples);
        var seenIds = new HashSet<long>();
        void TakeCategory(Func<string, bool> predicate, int count)
        {
            foreach (var h in eligible)
            {
                if (picked.Count >= maxSamples || count <= 0) break;
                if (!seenIds.Add(h.FileId)) continue;
                var ext = Path.GetExtension(h.Path);
                if (predicate(ext))
                {
                    picked.Add(h);
                    count--;
                }
                else
                {
                    seenIds.Remove(h.FileId);
                }
            }
        }

        TakeCategory(ext => ImageExtensions.Contains(ext), 2);
        TakeCategory(ext => OoxmlExtensions.Contains(ext), 2);
        TakeCategory(ext => ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase), 2);
        TakeCategory(ext => TextExtensions.Contains(ext), 2);
        TakeCategory(_ => true, maxSamples - picked.Count);

        var tempCacheDir = Path.Combine(Path.GetTempPath(), "winsight-perfgate-thumbs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempCacheDir);
        var thumbSlabPath = Path.Combine(tempCacheDir, "thumbs.slab");
        Microsoft.Win32.SafeHandles.SafeFileHandle? slabReadHandle = null;
        long slabWriteOffset = 0;

        var samples = new List<ThumbnailPreviewSampleStats>(picked.Count);
        var thumbCold = new List<double>();
        var thumbWarm = new List<double>();
        var prevCold = new List<double>();
        var prevColdFast = new List<double>();
        var prevColdOffice = new List<double>();
        var prevWarm = new List<double>();
        int thumbExtracted = 0;
        int prevSucceeded = 0;

        try
        {
            int idx = 0;
            foreach (var hit in picked)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                string ext = Path.GetExtension(hit.Path).ToLowerInvariant();
                if (string.IsNullOrEmpty(ext)) ext = "(none)";
                string method = "skipped";
                double? tCold = null;
                double? tWarm = null;
                double? pCold = null;
                double? pWarm = null;
                bool hasRaster = false;
                int pw = 0, ph = 0;
                string? note = null;

                // A. List thumbnail extraction (cold) + isolated disk cache read (warm)
                if (!NonVisualExtensions.Contains(ext))
                {
                    var swThumb = Stopwatch.StartNew();
                    byte[]? thumbBytes = null;
                    try
                    {
                        if (ImageExtensions.Contains(ext))
                        {
                            thumbBytes = TryReadDirectRasterBytes(hit.Path);
                            method = thumbBytes is not null ? "direct_raster" : "direct_oversized";
                        }
                        else if (OoxmlExtensions.Contains(ext))
                        {
                            thumbBytes = TryReadOoxmlThumbnailBytes(hit.Path);
                            if (thumbBytes is not null) method = "ooxml_embedded";
                        }

                        if (thumbBytes is null && !ImageExtensions.Contains(ext) && OperatingSystem.IsWindows())
                        {
                            thumbBytes = await TryExtractShellThumbnailBytesAsync(hit.Path, ct).ConfigureAwait(false);
                            method = thumbBytes is not null ? "shell_extract" : "none";
                        }
                    }
                    catch (Exception ex)
                    {
                        method = "error";
                        note = ex.GetType().Name;
                    }
                    swThumb.Stop();
                    tCold = Math.Round(swThumb.Elapsed.TotalMilliseconds, 2);
                    thumbCold.Add(tCold.Value);

                    if (thumbBytes is { Length: > 0 })
                    {
                        thumbExtracted++;
                        long entryOffset = slabWriteOffset;
                        using (var wfs = new FileStream(thumbSlabPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 32768))
                        {
                            wfs.Position = entryOffset;
                            await wfs.WriteAsync(thumbBytes, ct).ConfigureAwait(false);
                            slabWriteOffset = entryOffset + thumbBytes.Length;
                        }
                        slabReadHandle ??= File.OpenHandle(thumbSlabPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
                        var warmBuf = new byte[thumbBytes.Length];
                        var swWarm = Stopwatch.StartNew();
                        int totalRead = 0;
                        while (totalRead < warmBuf.Length)
                        {
                            int n = RandomAccess.Read(slabReadHandle, warmBuf.AsSpan(totalRead, warmBuf.Length - totalRead), entryOffset + totalRead);
                            if (n == 0) break;
                            totalRead += n;
                        }
                        swWarm.Stop();
                        tWarm = Math.Round(swWarm.Elapsed.TotalMilliseconds, 2);
                        thumbWarm.Add(tWarm.Value);
                    }
                }
                else
                {
                    method = "badge_nonvisual";
                }

                // B. Full right-pane preview (cold + warm cache hit) for up to 6 diverse samples
                if (idx <= 6)
                {
                    try
                    {
                        var swPrevCold = Stopwatch.StartNew();
                        await using (var preview1 = await backend.PreviewSourceAsync(hit, code: false, ct).ConfigureAwait(false))
                        {
                            swPrevCold.Stop();
                            pCold = Math.Round(swPrevCold.Elapsed.TotalMilliseconds, 2);
                            hasRaster = !string.IsNullOrEmpty(preview1.RasterPath);
                            pw = preview1.PixelWidth;
                            ph = preview1.PixelHeight;
                            if (!string.IsNullOrEmpty(preview1.Excerpt) || hasRaster)
                                prevSucceeded++;
                        }
                        prevCold.Add(pCold.Value);
                        if (PdfAndOfficeExtensions.Contains(ext) && !ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                            prevColdOffice.Add(pCold.Value);
                        else
                            prevColdFast.Add(pCold.Value);

                        var swPrevWarm = Stopwatch.StartNew();
                        await using (var preview2 = await backend.PreviewSourceAsync(hit, code: false, ct).ConfigureAwait(false))
                        {
                            swPrevWarm.Stop();
                            pWarm = Math.Round(swPrevWarm.Elapsed.TotalMilliseconds, 2);
                        }
                        prevWarm.Add(pWarm.Value);
                    }
                    catch (Exception ex)
                    {
                        note = string.IsNullOrEmpty(note) ? $"preview:{ex.GetType().Name}" : $"{note}; preview:{ex.GetType().Name}";
                    }
                }

                samples.Add(new ThumbnailPreviewSampleStats(
                    SampleId: $"sample#{idx}",
                    Extension: ext,
                    FileSizeBytes: hit.FileSize,
                    ThumbnailMethod: method,
                    ThumbnailColdMs: tCold,
                    ThumbnailWarmMs: tWarm,
                    PreviewColdMs: pCold,
                    PreviewWarmMs: pWarm,
                    PreviewHasRaster: hasRaster,
                    PreviewWidth: pw,
                    PreviewHeight: ph,
                    Note: note));
            }
        }
        finally
        {
            try { slabReadHandle?.Dispose(); } catch { }
            try { if (Directory.Exists(tempCacheDir)) Directory.Delete(tempCacheDir, recursive: true); } catch { }
        }

        return new ThumbnailPreviewSummary(
            SampledFiles: picked.Count,
            ThumbnailsExtracted: thumbExtracted,
            PreviewsSucceeded: prevSucceeded,
            ThumbnailColdP50Ms: thumbCold.Count > 0 ? Math.Round(Percentile(thumbCold, 0.50), 2) : null,
            ThumbnailColdP95Ms: thumbCold.Count > 0 ? Math.Round(Percentile(thumbCold, 0.95), 2) : null,
            ThumbnailWarmP50Ms: thumbWarm.Count > 0 ? Math.Round(Percentile(thumbWarm, 0.50), 2) : null,
            ThumbnailWarmP95Ms: thumbWarm.Count > 0 ? Math.Round(Percentile(thumbWarm, 0.95), 2) : null,
            PreviewColdP50Ms: prevCold.Count > 0 ? Math.Round(Percentile(prevCold, 0.50), 2) : null,
            PreviewColdP95Ms: prevCold.Count > 0 ? Math.Round(Percentile(prevCold, 0.95), 2) : null,
            PreviewColdFastP95Ms: prevColdFast.Count > 0 ? Math.Round(Percentile(prevColdFast, 0.95), 2) : null,
            PreviewColdOfficeP95Ms: prevColdOffice.Count > 0 ? Math.Round(Percentile(prevColdOffice, 0.95), 2) : null,
            PreviewWarmP50Ms: prevWarm.Count > 0 ? Math.Round(Percentile(prevWarm, 0.50), 2) : null,
            PreviewWarmP95Ms: prevWarm.Count > 0 ? Math.Round(Percentile(prevWarm, 0.95), 2) : null,
            Samples: samples);
    }

    private static byte[]? TryReadDirectRasterBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        long len = fs.Length;
        if (len <= 0 || len > MaxMemoryRasterBytes) return null;
        var buf = new byte[(int)len];
        int total = 0;
        while (total < buf.Length)
        {
            int n = fs.Read(buf, total, buf.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total == buf.Length ? buf : buf[..total];
    }

    private static byte[]? TryReadOoxmlThumbnailBytes(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "docProps/thumbnail.jpeg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.FullName, "docProps/thumbnail.jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.FullName, "docProps/thumbnail.png", StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.Length is <= 0 or > MaxOoxmlThumbnailBytes) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream((int)Math.Min(entry.Length, MaxOoxmlThumbnailBytes));
            s.CopyTo(ms);
            return ms.Length > 0 && ms.Length <= MaxOoxmlThumbnailBytes ? ms.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryExtractShellThumbnailBytesAsync(string path, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ShellExtractTimeoutMs);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(timeoutCts.Token).ConfigureAwait(false);
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 96, ThumbnailOptions.UseCurrentScale)
                .AsTask(timeoutCts.Token).ConfigureAwait(false);
            if (thumb is null || thumb.Type != ThumbnailType.Image || thumb.Size == 0 || thumb.Size > 2L * 1024 * 1024)
                return null;
            using var stream = thumb.AsStreamForRead();
            using var ms = new MemoryStream((int)Math.Min(thumb.Size, 2L * 1024 * 1024));
            await stream.CopyToAsync(ms, timeoutCts.Token).ConfigureAwait(false);
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<string> EvaluateThresholds(
        IReadOnlyList<LatencyBucketStats> stats,
        ThumbnailPreviewSummary preview,
        ResourceConsumptionSummary res,
        PerfGateThresholds t,
        bool hasLexBin,
        bool runHybrid,
        int requestedPreviewSamples)
    {
        var violations = new List<string>();
        LatencyBucketStats? Find(string bucket, string phase) =>
            stats.FirstOrDefault(s => s.Bucket == bucket && s.Phase == phase);

        double singleKwMax = hasLexBin ? t.SingleTermKeywordP95Ms : t.SingleTermKeywordNoLexBinP95Ms;
        double multiKwMax = hasLexBin ? t.MultiTermKeywordP95Ms : t.MultiTermKeywordNoLexBinP95Ms;
        double longKwMax = hasLexBin ? t.LongSentenceKeywordP95Ms : t.LongSentenceKeywordNoLexBinP95Ms;
        CheckLatency(Find("singleTerm", "keyword"), singleKwMax, "singleTerm.keyword P95", violations);
        CheckLatency(Find("multiTerm", "keyword"), multiKwMax, "multiTerm.keyword P95", violations);
        CheckLatency(Find("longSentence", "keyword"), longKwMax, "longSentence.keyword P95", violations);

        if (runHybrid)
        {
            CheckLatency(Find("singleTerm", "hybrid_p2"), t.SingleTermHybridP2P95Ms, "singleTerm.hybrid_p2 P95", violations);
            CheckLatency(Find("multiTerm", "hybrid_p2"), t.MultiTermHybridP2P95Ms, "multiTerm.hybrid_p2 P95", violations);
            CheckLatency(Find("longSentence", "hybrid_p2"), t.LongSentenceHybridP2P95Ms, "longSentence.hybrid_p2 P95", violations);

            foreach (var bucket in new[] { "singleTerm", "multiTerm", "longSentence" })
            {
                var p3 = Find(bucket, "rerank_p3");
                if (p3 is not null) CheckLatency(p3, t.RerankP3P95Ms, $"{bucket}.rerank_p3 P95", violations);
            }
        }

        if (requestedPreviewSamples > 0)
        {
            if (preview.ThumbnailColdP95Ms is { } tc && tc > t.ThumbnailColdP95Ms)
                violations.Add($"thumbnail.cold P95 {tc:F1}ms > {t.ThumbnailColdP95Ms:F1}ms");
            if (preview.ThumbnailWarmP95Ms is { } tw && tw > t.ThumbnailWarmP95Ms)
                violations.Add($"thumbnail.warm P95 {tw:F1}ms > {t.ThumbnailWarmP95Ms:F1}ms");
            if (preview.PreviewColdFastP95Ms is { } pcf && pcf > t.PreviewColdFastP95Ms)
                violations.Add($"preview.cold_fast P95 {pcf:F1}ms > {t.PreviewColdFastP95Ms:F1}ms");
            if (preview.PreviewColdOfficeP95Ms is { } pco && pco > t.PreviewColdOfficeP95Ms)
                violations.Add($"preview.cold_office P95 {pco:F1}ms > {t.PreviewColdOfficeP95Ms:F1}ms");
            if (preview.PreviewWarmP95Ms is { } pw && pw > t.PreviewWarmP95Ms)
                violations.Add($"preview.warm P95 {pw:F1}ms > {t.PreviewWarmP95Ms:F1}ms");
        }

        if (res.PeakWorkingSetMiB > t.PeakWorkingSetMiB)
            violations.Add($"process peak WorkingSet {res.PeakWorkingSetMiB:F1} MiB > {t.PeakWorkingSetMiB:F1} MiB");
        if (res.PeakPrivateMemoryMiB > t.PeakPrivateMemoryMiB)
            violations.Add($"process peak PrivateMemory {res.PeakPrivateMemoryMiB:F1} MiB > {t.PeakPrivateMemoryMiB:F1} MiB");
        if (res.InferencePeakWorkingSetMiB > t.InferencePeakWorkingSetMiB)
            violations.Add($"inference peak WorkingSet {res.InferencePeakWorkingSetMiB:F1} MiB > {t.InferencePeakWorkingSetMiB:F1} MiB");
        if (res.InferencePeakPrivateMiB > t.InferencePeakPrivateMiB)
            violations.Add($"inference peak PrivateMemory {res.InferencePeakPrivateMiB:F1} MiB > {t.InferencePeakPrivateMiB:F1} MiB");
        if (res.AvgCpuMsPerQuery > t.AvgCpuMsPerQuery)
            violations.Add($"avg CPU {res.AvgCpuMsPerQuery:F1} ms/query > {t.AvgCpuMsPerQuery:F1} ms/query");

        return violations;
    }

    private static void CheckLatency(LatencyBucketStats? s, double limitMs, string label, List<string> violations)
    {
        if (s is not null && s.P95Ms > limitMs)
            violations.Add($"{label} {s.P95Ms:F1}ms > {limitMs:F1}ms");
    }

    private static LatencyBucketStats BuildBucketStats(string bucket, string phase, List<double> samples, List<int> hitCounts)
    {
        return new LatencyBucketStats(
            Bucket: bucket,
            Phase: phase,
            Runs: samples.Count,
            P50Ms: Math.Round(Percentile(samples, 0.50), 2),
            P95Ms: Math.Round(Percentile(samples, 0.95), 2),
            MaxMs: Math.Round(samples.Max(), 2),
            AvgMs: Math.Round(samples.Average(), 2),
            MinMs: Math.Round(samples.Min(), 2),
            AvgHits: Math.Round(hitCounts.Count > 0 ? hitCounts.Average() : 0.0, 1));
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(static x => x).ToArray();
        double rank = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }

    private static PerfGateQuerySet LoadQuerySet(string? queriesFile)
    {
        if (string.IsNullOrWhiteSpace(queriesFile))
            return new PerfGateQuerySet(DefaultSingleTerm, DefaultMultiTerm, DefaultLongSentence);

        var raw = File.ReadAllText(queriesFile);
        var loaded = JsonSerializer.Deserialize<PerfGateQuerySet>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException($"Invalid queries JSON: {queriesFile}");
        return new PerfGateQuerySet(
            loaded.SingleTerm is { Length: > 0 } ? loaded.SingleTerm : DefaultSingleTerm,
            loaded.MultiTerm is { Length: > 0 } ? loaded.MultiTerm : DefaultMultiTerm,
            loaded.LongSentence is { Length: > 0 } ? loaded.LongSentence : DefaultLongSentence);
    }

    private static PerfGateThresholds LoadThresholds(string? thresholdsFile, bool strict)
    {
        var t = string.IsNullOrWhiteSpace(thresholdsFile)
            ? new PerfGateThresholds()
            : JsonSerializer.Deserialize<PerfGateThresholds>(File.ReadAllText(thresholdsFile), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException($"Invalid thresholds JSON: {thresholdsFile}");

        if (!strict) return t;

        return t with
        {
            SingleTermKeywordP95Ms = Math.Round(t.SingleTermKeywordP95Ms * 0.75, 1),
            SingleTermKeywordNoLexBinP95Ms = Math.Round(t.SingleTermKeywordNoLexBinP95Ms * 0.75, 1),
            MultiTermKeywordP95Ms = Math.Round(t.MultiTermKeywordP95Ms * 0.75, 1),
            MultiTermKeywordNoLexBinP95Ms = Math.Round(t.MultiTermKeywordNoLexBinP95Ms * 0.75, 1),
            LongSentenceKeywordP95Ms = Math.Round(t.LongSentenceKeywordP95Ms * 0.75, 1),
            LongSentenceKeywordNoLexBinP95Ms = Math.Round(t.LongSentenceKeywordNoLexBinP95Ms * 0.75, 1),
            SingleTermHybridP2P95Ms = Math.Round(t.SingleTermHybridP2P95Ms * 0.75, 1),
            MultiTermHybridP2P95Ms = Math.Round(t.MultiTermHybridP2P95Ms * 0.75, 1),
            LongSentenceHybridP2P95Ms = Math.Round(t.LongSentenceHybridP2P95Ms * 0.75, 1),
            RerankP3P95Ms = Math.Round(t.RerankP3P95Ms * 0.75, 1),
            ThumbnailColdP95Ms = Math.Round(t.ThumbnailColdP95Ms * 0.80, 1),
            PreviewColdFastP95Ms = Math.Round(t.PreviewColdFastP95Ms * 0.80, 1),
            PreviewColdOfficeP95Ms = Math.Round(t.PreviewColdOfficeP95Ms * 0.80, 1)
        };
    }

    private static double BytesToMiB(long bytes) => bytes / (1024.0 * 1024.0);

    private static void WriteStderrScorecard(PerfGateReport report, TimeSpan wall)
    {
        Console.Error.WriteLine($"[perf-gate] mode={report.Mode} files={report.TotalIndexedFiles} segs={report.TotalIndexedSegments} lexbin={report.HasLexBin} vecbin={report.HasVecBin} wall={wall.TotalSeconds:F1}s");
        foreach (var b in report.QueryLatency)
        {
            Console.Error.WriteLine($"  {b.Bucket,-12} {b.Phase,-10} P50={b.P50Ms,7:F2}ms P95={b.P95Ms,7:F2}ms Max={b.MaxMs,7:F2}ms AvgHits={b.AvgHits,5:F1}");
        }
        var tp = report.ThumbnailAndPreview;
        Console.Error.WriteLine($"  thumbnail    samples={tp.SampledFiles} extracted={tp.ThumbnailsExtracted} coldP95={FormatOpt(tp.ThumbnailColdP95Ms)}ms warmP95={FormatOpt(tp.ThumbnailWarmP95Ms)}ms");
        Console.Error.WriteLine($"  preview      succeeded={tp.PreviewsSucceeded} fastColdP95={FormatOpt(tp.PreviewColdFastP95Ms)}ms officeColdP95={FormatOpt(tp.PreviewColdOfficeP95Ms)}ms warmP95={FormatOpt(tp.PreviewWarmP95Ms)}ms");
        var r = report.Resources;
        Console.Error.WriteLine($"  resources    peakWS={r.PeakWorkingSetMiB:F1}MiB peakPriv={r.PeakPrivateMemoryMiB:F1}MiB cpu/query={r.AvgCpuMsPerQuery:F1}ms infPeakWS={r.InferencePeakWorkingSetMiB:F1}MiB infPeakPriv={r.InferencePeakPrivateMiB:F1}MiB");
        Console.Error.WriteLine(report.Passed
            ? "[perf-gate] PASSED all budgets."
            : "[perf-gate] FAILED: " + string.Join("; ", report.Violations));
    }

    private static string FormatOpt(double? value) => value.HasValue ? value.Value.ToString("F2") : "n/a";
}

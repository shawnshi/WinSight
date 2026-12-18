using System.Diagnostics;
using WinSight.Core;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Search;

namespace WinSight.Cli;

internal sealed record SlowQuerySample(
    string Query,
    double WallMs,
    SearchStageTrace Trace);

internal sealed record UncachedBucketStats(
    string Bucket,
    string Phase,
    int Runs,
    double P50Ms,
    double P95Ms,
    double MaxMs,
    double AvgMs,
    double AvgLifecycleWaitMs,
    double AvgReadGateWaitMs,
    double AvgSnapshotMs,
    double AvgFindWordsMs,
    double AvgCoverageMs,
    double AvgAnchorHydrateMs,
    double AvgEmbedMs,
    double AvgAnnMs,
    double AvgHydrate1Ms,
    double AvgHydrate2Ms,
    int LexBinSingleGateBlockedCount,
    Dictionary<string, int> BranchCounts,
    Dictionary<string, int> HeaderSourceCounts,
    SlowQuerySample[] SlowestSamples);

internal sealed record PostTrimWarmupStats(
    double PostTrimKeywordMs,
    SearchStageTrace PostTrimKeywordTrace,
    double? PostTrimHybridMs,
    SearchStageTrace? PostTrimHybridTrace);

internal sealed record TypingBurstResult(
    string FinalQuery,
    int Steps,
    double FinalKeystrokeMs,
    double FinalReadGateWaitMs,
    double FinalFindWordsMs,
    string FinalBranch,
    double CanceledTasksSettledMs,
    int CanceledTasksStillRunning);

internal sealed record TypingBurstSummary(
    double FinalKeystrokeP50Ms,
    double FinalKeystrokeP95Ms,
    double FinalKeystrokeMaxMs,
    double FinalReadGateWaitMaxMs,
    TypingBurstResult[] Bursts);

internal sealed record TrueColdPreviewSample(
    string Extension,
    long? FileSizeBytes,
    double TrueColdMs,
    double DiskWarmMs,
    double MemWarmMs,
    bool HasRaster,
    int PixelWidth,
    int PixelHeight,
    string? Note);

internal sealed record SequentialSweepStats(
    int ItemCount,
    string FinalExtension,
    double FinalSelectionMs,
    double CanceledTasksSettledMs,
    int CanceledTasksStillRunning);

internal sealed record TrueColdPreviewSummary(
    int SampledFiles,
    double? TrueColdFastP50Ms,
    double? TrueColdFastP95Ms,
    double? TrueColdOfficeP50Ms,
    double? TrueColdOfficeP95Ms,
    double? DiskWarmP50Ms,
    double? DiskWarmP95Ms,
    double? MemWarmP50Ms,
    double? MemWarmP95Ms,
    TrueColdPreviewSample[] Samples,
    SequentialSweepStats? SequentialSweep);

internal sealed record ExtendedPerfDiagnostics(
    SearchStageTrace? ColdKeywordWarmupTrace,
    SearchStageTrace? ColdHybridWarmupTrace,
    SearchStageTrace? ColdRerankWarmupTrace,
    UncachedBucketStats[] UncachedQueryLatency,
    PostTrimWarmupStats PostTrimWarmup,
    TypingBurstSummary TypingBurst,
    TrueColdPreviewSummary TrueColdPreview);

internal static class PerfGateExtendedRunner
{
    private static readonly string[] ExtendedSingleTerm =
    [
        "医院", "方案", "架构", "系统", "管理",
        "数据", "临床", "分析", "评估", "标准",
        "report", "pdf", "architecture", "clinical", "drg"
    ];

    private static readonly string[] ExtendedMultiTerm =
    [
        "电子病历 六级",
        "医院 信息化 规划",
        "公立医院 高质量发展 评估",
        "智慧医院 评审 标准",
        "医保 支付 改革",
        "大模型 临床 决策",
        "集成平台 互联互通 五乙",
        "医疗 数据 治理",
        "医院 运营 成本",
        "design architecture review",
        "clinical decision support",
        "hospital digital transformation"
    ];

    private static readonly string[] ExtendedLongSentence =
    [
        "公立医院高质量发展与电子病历应用水平分级评价实施方案",
        "基于大模型和智能体的三甲医院临床辅助决策系统建设方案",
        "如何通过DRG医保支付改革优化医院运营成本与医疗质量管理",
        "hospital digital transformation clinical decision support architecture plan",
        "三甲医院电子病历六级与互联互通五乙评审改造实施路线图",
        "基于AI智能体的医院临床辅助决策与病历质控平台建设规划",
        "公立医院信创替代HIS和EMR系统解耦演进技术架构方案",
        "医保DRG和DIP支付方式改革下医院精细化运营管理与成本控制策略",
        "hospital electronic medical record interoperability standard evaluation implementation guide",
        "enterprise clinical artificial intelligence agent workflow architecture and governance framework"
    ];

    private static readonly string[][] TypingBursts =
    [
        ["医", "医院", "医院 信", "医院 信息", "医院 信息化", "医院 信息化 规划"],
        ["电", "电子", "电子病历", "电子病历 六", "电子病历 六级"],
        ["公立", "公立医院", "公立医院高质量发展", "公立医院高质量发展与电子病历", "公立医院高质量发展与电子病历应用水平分级评价实施方案"],
        ["re", "rep", "repo", "report", "report arch", "report architecture"]
    ];

    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff" };
    private static readonly HashSet<string> OoxmlExt = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".pptx", ".xlsx" };
    private static readonly HashSet<string> OfficeExt = new(StringComparer.OrdinalIgnoreCase)
        { ".docx", ".pptx", ".xlsx", ".doc", ".ppt", ".xls" };
    private static readonly HashSet<string> RichExt = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".markdown", ".html", ".htm" };
    private static readonly HashSet<string> PlainExt = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".csv", ".json", ".cs" };

    internal static async Task<ExtendedPerfDiagnostics> RunAsync(
        DesktopBackend backend,
        bool runHybrid,
        int previewSamples,
        SearchStageTrace? coldKwTrace,
        SearchStageTrace? coldHyTrace,
        SearchStageTrace? coldRrTrace,
        IDictionary<long, SearchHit> candidateHits,
        Action<SearchHit> collectHit,
        Action sampleResources,
        Func<List<double>, double, double> percentile,
        CancellationToken ct)
    {
        // 1. Uncached steady-state benchmark (Limit: 60, cleared per-query caches)
        var buckets = new (string Name, string[] Queries)[]
        {
            ("singleTerm", ExtendedSingleTerm),
            ("multiTerm", ExtendedMultiTerm),
            ("longSentence", ExtendedLongSentence)
        };

        var uncachedStats = new List<UncachedBucketStats>();
        foreach (var (bucketName, queries) in buckets)
        {
            var kwSamples = new List<(string Query, double WallMs, SearchStageTrace Trace)>(queries.Length);
            var hyAfterP1Samples = new List<(string Query, double WallMs, SearchStageTrace Trace)>(queries.Length);
            var hyUiOverlapSamples = new List<(string Query, double WallMs, SearchStageTrace Trace)>(queries.Length);
            var hyUncachedSamples = new List<(string Query, double WallMs, SearchStageTrace Trace)>(queries.Length);

            foreach (var q in queries)
            {
                ct.ThrowIfCancellationRequested();
                backend.ClearPerQueryCachesForBenchmark();
                SearchStageTrace kwTrace;
                var swKw = Stopwatch.StartNew();
                SearchResponse kwResp;
                using (SearchDiagnosticsContext.BeginScope(out kwTrace))
                {
                    kwResp = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
                }
                swKw.Stop();
                kwSamples.Add((q, swKw.Elapsed.TotalMilliseconds, kwTrace));
                foreach (var h in kwResp.Hits) collectHit(h);

                if (runHybrid)
                {
                    // P2 right after P1 (reusing lexical channel + warm vectors, matching real UI flow)
                    SearchStageTrace hyAfterTrace;
                    var swHyAfter = Stopwatch.StartNew();
                    SearchResponse hyAfterResp;
                    using (SearchDiagnosticsContext.BeginScope(out hyAfterTrace))
                    {
                        hyAfterResp = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
                    }
                    swHyAfter.Stop();
                    hyAfterP1Samples.Add((q, swHyAfter.Elapsed.TotalMilliseconds, hyAfterTrace));
                    foreach (var h in hyAfterResp.Hits) collectHit(h);

                    // UI-realistic P1 + PrefetchQueryEmbedding overlap followed by P2 (cleared per-query caches)
                    backend.ClearPerQueryCachesForBenchmark();
                    backend.PrefetchQueryEmbedding(q);
                    _ = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
                    SearchStageTrace hyOverlapTrace;
                    var swHyOverlap = Stopwatch.StartNew();
                    using (SearchDiagnosticsContext.BeginScope(out hyOverlapTrace))
                    {
                        _ = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
                    }
                    swHyOverlap.Stop();
                    hyUiOverlapSamples.Add((q, swHyOverlap.Elapsed.TotalMilliseconds, hyOverlapTrace));

                    // Uncached P2 (cleared per-query caches)
                    backend.ClearPerQueryCachesForBenchmark();
                    SearchStageTrace hyUncachedTrace;
                    var swHyUncached = Stopwatch.StartNew();
                    using (SearchDiagnosticsContext.BeginScope(out hyUncachedTrace))
                    {
                        _ = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
                    }
                    swHyUncached.Stop();
                    hyUncachedSamples.Add((q, swHyUncached.Elapsed.TotalMilliseconds, hyUncachedTrace));
                }
                sampleResources();
            }

            uncachedStats.Add(AggregateBucket(bucketName, "keyword", kwSamples, percentile));
            if (runHybrid)
            {
                uncachedStats.Add(AggregateBucket(bucketName, "hybrid_p2_after_p1", hyAfterP1Samples, percentile));
                uncachedStats.Add(AggregateBucket(bucketName, "hybrid_p2_ui_overlap", hyUiOverlapSamples, percentile));
                uncachedStats.Add(AggregateBucket(bucketName, "hybrid_p2_uncached", hyUncachedSamples, percentile));
            }
        }

        // 2. Post-idle-trim warmup (K2 & K7)
        await backend.TrimIdleMemoryAsync(ct).ConfigureAwait(false);
        SearchStageTrace postTrimKwTrace;
        var swPostKw = Stopwatch.StartNew();
        using (SearchDiagnosticsContext.BeginScope(out postTrimKwTrace))
        {
            _ = await backend.SearchAsync(new SearchRequest("电子病历 六级", Limit: 60, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
        }
        swPostKw.Stop();

        double? postTrimHyMs = null;
        SearchStageTrace? postTrimHyTrace = null;
        if (runHybrid)
        {
            await backend.TrimIdleMemoryAsync(ct).ConfigureAwait(false);
            var swPostHy = Stopwatch.StartNew();
            using (SearchDiagnosticsContext.BeginScope(out postTrimHyTrace))
            {
                _ = await backend.SearchAsync(new SearchRequest("医院 信息化 规划", Limit: 60, Mode: SearchMode.Hybrid, SkipReranker: true), ct).ConfigureAwait(false);
            }
            swPostHy.Stop();
            postTrimHyMs = Math.Round(swPostHy.Elapsed.TotalMilliseconds, 2);
        }
        sampleResources();

        // 3. Typing-burst cancellation stress (K1 backend)
        var burstResults = new List<TypingBurstResult>(TypingBursts.Length);
        foreach (var burst in TypingBursts)
        {
            ct.ThrowIfCancellationRequested();
            backend.ClearPerQueryCachesForBenchmark();
            var priorTasks = new List<Task>();
            var priorCts = new List<CancellationTokenSource>();

            for (int i = 0; i < burst.Length - 1; i++)
            {
                var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                priorCts.Add(stepCts);
                string stepQ = burst[i];
                priorTasks.Add(backend.SearchAsync(new SearchRequest(stepQ, Limit: 60, Mode: SearchMode.Keyword), stepCts.Token));
                await Task.Delay(30, ct).ConfigureAwait(false);
                stepCts.Cancel();
            }

            SearchStageTrace finalTrace;
            var swFinal = Stopwatch.StartNew();
            using (SearchDiagnosticsContext.BeginScope(out finalTrace))
            {
                _ = await backend.SearchAsync(new SearchRequest(burst[^1], Limit: 60, Mode: SearchMode.Keyword), ct).ConfigureAwait(false);
            }
            swFinal.Stop();

            var swSettle = Stopwatch.StartNew();
            var allPrior = Task.WhenAll(priorTasks.Select(async t => { try { await t.ConfigureAwait(false); } catch { } }));
            await Task.WhenAny(allPrior, Task.Delay(TimeSpan.FromSeconds(10), ct)).ConfigureAwait(false);
            swSettle.Stop();
            int stillRunning = priorTasks.Count(t => !t.IsCompleted);
            foreach (var c in priorCts) c.Dispose();

            burstResults.Add(new TypingBurstResult(
                burst[^1],
                burst.Length,
                Math.Round(swFinal.Elapsed.TotalMilliseconds, 2),
                Math.Round(finalTrace.ReadGateWaitMs, 2),
                Math.Round(finalTrace.FindWordsMs, 2),
                finalTrace.FindWordsBranch,
                Math.Round(swSettle.Elapsed.TotalMilliseconds, 2),
                stillRunning));
        }

        var burstFinalTimes = burstResults.Select(b => b.FinalKeystrokeMs).ToList();
        var typingSummary = new TypingBurstSummary(
            Math.Round(percentile(burstFinalTimes, 0.50), 2),
            Math.Round(percentile(burstFinalTimes, 0.95), 2),
            Math.Round(burstFinalTimes.Max(), 2),
            Math.Round(burstResults.Max(b => b.FinalReadGateWaitMs), 2),
            burstResults.ToArray());
        sampleResources();

        // 4. True-cold vs Disk-warm vs Memory-hot Preview + Rapid Sequential Sweep
        var previewSummary = await RunTrueColdPreviewAsync(
            backend, candidateHits.Values, Math.Max(previewSamples, 18), percentile, ct).ConfigureAwait(false);
        sampleResources();

        return new ExtendedPerfDiagnostics(
            coldKwTrace,
            coldHyTrace,
            coldRrTrace,
            uncachedStats.ToArray(),
            new PostTrimWarmupStats(
                Math.Round(swPostKw.Elapsed.TotalMilliseconds, 2),
                postTrimKwTrace,
                postTrimHyMs,
                postTrimHyTrace),
            typingSummary,
            previewSummary);
    }

    private static UncachedBucketStats AggregateBucket(
        string bucket,
        string phase,
        List<(string Query, double WallMs, SearchStageTrace Trace)> samples,
        Func<List<double>, double, double> percentile)
    {
        var walls = samples.Select(s => s.WallMs).ToList();
        var branches = new Dictionary<string, int>(StringComparer.Ordinal);
        var hdrSources = new Dictionary<string, int>(StringComparer.Ordinal);
        int lexBlocked = 0;

        foreach (var s in samples)
        {
            if (s.Trace.LexBinSingleGateBlocked) lexBlocked++;
            branches[s.Trace.FindWordsBranch] = branches.GetValueOrDefault(s.Trace.FindWordsBranch) + 1;
            hdrSources[s.Trace.HeaderSource] = hdrSources.GetValueOrDefault(s.Trace.HeaderSource) + 1;
        }

        var slowest = samples
            .OrderByDescending(s => s.WallMs)
            .Take(3)
            .Select(s => new SlowQuerySample(s.Query, Math.Round(s.WallMs, 2), s.Trace))
            .ToArray();

        return new UncachedBucketStats(
            bucket,
            phase,
            samples.Count,
            Math.Round(percentile(walls, 0.50), 2),
            Math.Round(percentile(walls, 0.95), 2),
            Math.Round(walls.Max(), 2),
            Math.Round(walls.Average(), 2),
            Math.Round(samples.Average(s => s.Trace.LifecycleWaitMs), 2),
            Math.Round(samples.Average(s => s.Trace.ReadGateWaitMs), 2),
            Math.Round(samples.Average(s => s.Trace.SnapshotMs), 2),
            Math.Round(samples.Average(s => s.Trace.FindWordsMs), 2),
            Math.Round(samples.Average(s => s.Trace.CoverageMs), 2),
            Math.Round(samples.Average(s => s.Trace.AnchorHydrateMs), 2),
            Math.Round(samples.Average(s => s.Trace.EmbedMs), 2),
            Math.Round(samples.Average(s => s.Trace.AnnMs), 2),
            Math.Round(samples.Average(s => s.Trace.Hydrate1Ms), 2),
            Math.Round(samples.Average(s => s.Trace.Hydrate2Ms), 2),
            lexBlocked,
            branches,
            hdrSources,
            slowest);
    }

    private static async Task<TrueColdPreviewSummary> RunTrueColdPreviewAsync(
        DesktopBackend backend,
        IEnumerable<SearchHit> candidates,
        int maxSamples,
        Func<List<double>, double, double> percentile,
        CancellationToken ct)
    {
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

        var picked = new List<SearchHit>(maxSamples);
        var seenFiles = new HashSet<long>();
        void Take(Func<string, bool> pred, int count)
        {
            foreach (var h in eligible)
            {
                if (picked.Count >= maxSamples || count <= 0) break;
                if (!seenFiles.Add(h.FileId)) continue;
                string ext = Path.GetExtension(h.Path);
                if (pred(ext)) { picked.Add(h); count--; }
                else seenFiles.Remove(h.FileId);
            }
        }
        Take(ext => ImageExt.Contains(ext), 4);
        Take(ext => OoxmlExt.Contains(ext), 4);
        Take(ext => ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase), 4);
        Take(ext => RichExt.Contains(ext), 3);
        Take(ext => PlainExt.Contains(ext), 3);
        Take(_ => true, maxSamples - picked.Count);

        string tempPreviewDir = Path.Combine(Path.GetTempPath(), "winsight-perfgate-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempPreviewDir);
        backend.SetPreviewWorkspaceOverrideForBenchmark(tempPreviewDir);

        var results = new List<TrueColdPreviewSample>(picked.Count);
        var coldFast = new List<double>();
        var coldOffice = new List<double>();
        var diskWarm = new List<double>();
        var memWarm = new List<double>();

        try
        {
            foreach (var hit in picked)
            {
                ct.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(hit.Path).ToLowerInvariant();
                if (string.IsNullOrEmpty(ext)) ext = "(none)";
                string? note = null;
                try
                {
                    var swCold = Stopwatch.StartNew();
                    bool hasRaster;
                    int pw, ph;
                    await using (var p1 = await backend.PreviewSourceAsync(hit, code: false, ct).ConfigureAwait(false))
                    {
                        swCold.Stop();
                        hasRaster = !string.IsNullOrEmpty(p1.RasterPath);
                        pw = p1.PixelWidth;
                        ph = p1.PixelHeight;
                    }
                    double coldMs = Math.Round(swCold.Elapsed.TotalMilliseconds, 2);

                    backend.ClearPreviewMemoryCachesForBenchmark();
                    var swDisk = Stopwatch.StartNew();
                    await using (var p2 = await backend.PreviewSourceAsync(hit, code: false, ct).ConfigureAwait(false))
                    {
                        swDisk.Stop();
                    }
                    double diskMs = Math.Round(swDisk.Elapsed.TotalMilliseconds, 2);

                    var swMem = Stopwatch.StartNew();
                    await using (var p3 = await backend.PreviewSourceAsync(hit, code: false, ct).ConfigureAwait(false))
                    {
                        swMem.Stop();
                    }
                    double memMs = Math.Round(swMem.Elapsed.TotalMilliseconds, 2);

                    if (OfficeExt.Contains(ext)) coldOffice.Add(coldMs);
                    else coldFast.Add(coldMs);
                    diskWarm.Add(diskMs);
                    memWarm.Add(memMs);

                    results.Add(new TrueColdPreviewSample(ext, hit.FileSize, coldMs, diskMs, memMs, hasRaster, pw, ph, note));
                }
                catch (Exception ex)
                {
                    results.Add(new TrueColdPreviewSample(ext, hit.FileSize, 0, 0, 0, false, 0, 0, ex.GetType().Name));
                }
            }

            // Rapid sequential sweep (exposing V1 uncancelled worker queue pile-up)
            SequentialSweepStats? sweepStats = null;
            var sweepCandidates = picked
                .Where(h =>
                {
                    string e = Path.GetExtension(h.Path);
                    return e.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || ImageExt.Contains(e);
                })
                .Take(6)
                .ToList();
            if (sweepCandidates.Count >= 3)
            {
                string cacheDir = Path.Combine(tempPreviewDir, "cache");
                if (Directory.Exists(cacheDir))
                {
                    try { Directory.Delete(cacheDir, recursive: true); } catch { }
                }
                backend.ClearPreviewMemoryCachesForBenchmark();

                var priorTasks = new List<Task>();
                var priorCts = new List<CancellationTokenSource>();
                for (int i = 0; i < sweepCandidates.Count - 1; i++)
                {
                    var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    priorCts.Add(stepCts);
                    var hit = sweepCandidates[i];
                    priorTasks.Add(Task.Run(async () =>
                    {
                        await using var _ = await backend.PreviewSourceAsync(hit, code: false, stepCts.Token).ConfigureAwait(false);
                    }, stepCts.Token));
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    stepCts.Cancel();
                }

                var finalHit = sweepCandidates[^1];
                var swFinal = Stopwatch.StartNew();
                await using (var _ = await backend.PreviewSourceAsync(finalHit, code: false, ct).ConfigureAwait(false))
                {
                    swFinal.Stop();
                }

                var swSettle = Stopwatch.StartNew();
                var allPrior = Task.WhenAll(priorTasks.Select(async t => { try { await t.ConfigureAwait(false); } catch { } }));
                await Task.WhenAny(allPrior, Task.Delay(TimeSpan.FromSeconds(15), ct)).ConfigureAwait(false);
                swSettle.Stop();
                int stillRunning = priorTasks.Count(t => !t.IsCompleted);
                foreach (var c in priorCts) c.Dispose();

                sweepStats = new SequentialSweepStats(
                    sweepCandidates.Count,
                    Path.GetExtension(finalHit.Path).ToLowerInvariant(),
                    Math.Round(swFinal.Elapsed.TotalMilliseconds, 2),
                    Math.Round(swSettle.Elapsed.TotalMilliseconds, 2),
                    stillRunning);
            }

            return new TrueColdPreviewSummary(
                results.Count,
                coldFast.Count > 0 ? Math.Round(percentile(coldFast, 0.50), 2) : null,
                coldFast.Count > 0 ? Math.Round(percentile(coldFast, 0.95), 2) : null,
                coldOffice.Count > 0 ? Math.Round(percentile(coldOffice, 0.50), 2) : null,
                coldOffice.Count > 0 ? Math.Round(percentile(coldOffice, 0.95), 2) : null,
                diskWarm.Count > 0 ? Math.Round(percentile(diskWarm, 0.50), 2) : null,
                diskWarm.Count > 0 ? Math.Round(percentile(diskWarm, 0.95), 2) : null,
                memWarm.Count > 0 ? Math.Round(percentile(memWarm, 0.50), 2) : null,
                memWarm.Count > 0 ? Math.Round(percentile(memWarm, 0.95), 2) : null,
                results.ToArray(),
                sweepStats);
        }
        finally
        {
            backend.SetPreviewWorkspaceOverrideForBenchmark(null);
            try { if (Directory.Exists(tempPreviewDir)) Directory.Delete(tempPreviewDir, recursive: true); } catch { }
        }
    }
}

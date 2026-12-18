using System.Globalization;
using System.Text.Json;
using WinSight.Core;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Search;

namespace WinSight.Cli;

internal sealed record RankingEvalOptions(
    string Mode,
    string? OutPath,
    string? ComparePath,
    double MaxDrop,
    string? QueriesFile);

internal sealed record RankingOracleHit(
    long FileId,
    string Path,
    double Score,
    string MatchType);

internal sealed record RankingOracleQueryEntry(
    string Bucket,
    string Query,
    string Mode,
    RankingOracleHit[] Hits);

internal sealed record RankingOracleDocument(
    DateTimeOffset GeneratedAtUtc,
    string Mode,
    int Limit,
    RankingOracleQueryEntry[] Entries);

internal sealed record RankingQueryComparison(
    string Bucket,
    string Query,
    string Mode,
    double NdcgAt10,
    double RecallAt10,
    double Top1Agreement,
    int BaselineCount,
    int CandidateCount);

internal sealed record RankingModeSummary(
    string Mode,
    int QueryCount,
    double MacroNdcgAt10,
    double MacroRecallAt10,
    double MacroTop1Agreement,
    bool Passed);

internal sealed record RankingComparisonReport(
    DateTimeOffset GeneratedAtUtc,
    string CompareBaselinePath,
    double MaxDrop,
    bool Passed,
    RankingModeSummary[] ModeSummaries,
    RankingQueryComparison[] WorstRegressions,
    RankingQueryComparison[] Queries);

internal static class RankingEvalRunner
{
    private const int EvalLimit = 20;

    internal static readonly (string Bucket, string Query)[] DefaultQueries =
    [
        // 10 single-term
        ("singleTerm", "医院"),
        ("singleTerm", "方案"),
        ("singleTerm", "架构"),
        ("singleTerm", "临床"),
        ("singleTerm", "医保"),
        ("singleTerm", "数据"),
        ("singleTerm", "report"),
        ("singleTerm", "pdf"),
        ("singleTerm", "architecture"),
        ("singleTerm", "drg"),

        // 10 multi-term
        ("multiTerm", "电子病历 六级"),
        ("multiTerm", "医院 信息化 规划"),
        ("multiTerm", "公立医院 高质量发展 评估"),
        ("multiTerm", "智慧医院 评审 标准"),
        ("multiTerm", "医保 支付 改革"),
        ("multiTerm", "大模型 临床 决策"),
        ("multiTerm", "集成平台 互联互通 五乙"),
        ("multiTerm", "医疗 数据 治理"),
        ("multiTerm", "design architecture review"),
        ("multiTerm", "clinical decision support"),

        // 10 long-sentence
        ("longSentence", "公立医院高质量发展与电子病历应用水平分级评价实施方案"),
        ("longSentence", "基于大模型和智能体的三甲医院临床辅助决策系统建设方案"),
        ("longSentence", "如何通过DRG医保支付改革优化医院运营成本与医疗质量管理"),
        ("longSentence", "三甲医院电子病历六级与互联互通五乙评审改造实施路线图"),
        ("longSentence", "基于AI智能体的医院临床辅助决策与病历质控平台建设规划"),
        ("longSentence", "公立医院信创替代HIS和EMR系统解耦演进技术架构方案"),
        ("longSentence", "医保DRG和DIP支付方式改革下医院精细化运营管理与成本控制策略"),
        ("longSentence", "hospital digital transformation clinical decision support architecture plan"),
        ("longSentence", "hospital electronic medical record interoperability standard evaluation implementation guide"),
        ("longSentence", "enterprise clinical artificial intelligence agent workflow architecture and governance framework")
    ];

    internal static async Task<(object Report, int ExitCode)> RunAsync(
        DesktopBackend backend,
        RankingEvalOptions options,
        JsonSerializerOptions jsonOptions,
        CancellationToken ct)
    {
        bool runHybrid = string.Equals(options.Mode, "hybrid", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(options.ComparePath))
        {
            var queries = LoadQueries(options.QueriesFile);
            var modes = runHybrid ? new[] { SearchMode.Keyword, SearchMode.Hybrid } : new[] { SearchMode.Keyword };
            var entries = new List<RankingOracleQueryEntry>(queries.Length * modes.Length);

            foreach (var mode in modes)
            {
                foreach (var (bucket, query) in queries)
                {
                    ct.ThrowIfCancellationRequested();
                    var resp = await backend.SearchAsync(
                        new SearchRequest(query, Limit: EvalLimit, Mode: mode, SkipReranker: true),
                        ct).ConfigureAwait(false);
                    var hits = resp.Hits
                        .Select(h => new RankingOracleHit(h.FileId, h.Path, Math.Round(h.Score, 6), h.MatchType))
                        .ToArray();
                    entries.Add(new RankingOracleQueryEntry(bucket, query, mode.ToString().ToLowerInvariant(), hits));
                }
            }

            var oracle = new RankingOracleDocument(DateTimeOffset.UtcNow, options.Mode, EvalLimit, entries.ToArray());
            if (!string.IsNullOrWhiteSpace(options.OutPath))
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(options.OutPath));
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(options.OutPath, JsonSerializer.Serialize(oracle, jsonOptions), ct).ConfigureAwait(false);
            }

            Console.Error.WriteLine($"[eval-ranking] Captured baseline oracle: entries={oracle.Entries.Length}, mode={options.Mode}");
            return (oracle, 0);
        }

        var baselineRaw = await File.ReadAllTextAsync(options.ComparePath, ct).ConfigureAwait(false);
        var baseline = JsonSerializer.Deserialize<RankingOracleDocument>(baselineRaw, jsonOptions)
            ?? throw new InvalidDataException($"Invalid oracle JSON: {options.ComparePath}");

        var comparisons = new List<RankingQueryComparison>(baseline.Entries.Length);
        foreach (var entry in baseline.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!runHybrid && string.Equals(entry.Mode, "hybrid", StringComparison.OrdinalIgnoreCase))
                continue;

            var mode = string.Equals(entry.Mode, "hybrid", StringComparison.OrdinalIgnoreCase)
                ? SearchMode.Hybrid
                : SearchMode.Keyword;

            var resp = await backend.SearchAsync(
                new SearchRequest(entry.Query, Limit: baseline.Limit > 0 ? baseline.Limit : EvalLimit, Mode: mode, SkipReranker: true),
                ct).ConfigureAwait(false);

            var baseIds = entry.Hits.Select(h => h.FileId).Distinct().ToArray();
            var candIds = resp.Hits.Select(h => h.FileId).Distinct().ToArray();

            double ndcg = RankingMetrics.ComputeNdcgAtK(baseIds, candIds, 10);
            double recall = RankingMetrics.ComputeRecallAtK(baseIds, candIds, 10);
            double top1 = RankingMetrics.ComputeTop1Agreement(baseIds, candIds);

            comparisons.Add(new RankingQueryComparison(
                entry.Bucket,
                entry.Query,
                entry.Mode,
                Math.Round(ndcg, 6),
                Math.Round(recall, 6),
                top1,
                baseIds.Length,
                candIds.Length));
        }

        var modeSummaries = comparisons
            .GroupBy(c => c.Mode, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                double macroNdcg = Math.Round(g.Average(x => x.NdcgAt10), 6);
                double macroRecall = Math.Round(g.Average(x => x.RecallAt10), 6);
                double macroTop1 = Math.Round(g.Average(x => x.Top1Agreement), 6);
                bool ok = macroNdcg >= 1.0 - options.MaxDrop && macroRecall >= 1.0 - options.MaxDrop;
                return new RankingModeSummary(g.Key, g.Count(), macroNdcg, macroRecall, macroTop1, ok);
            })
            .ToArray();

        bool allPassed = modeSummaries.Length > 0 && modeSummaries.All(m => m.Passed);
        var worst = comparisons
            .OrderBy(c => c.NdcgAt10)
            .ThenBy(c => c.RecallAt10)
            .Take(5)
            .ToArray();

        var report = new RankingComparisonReport(
            DateTimeOffset.UtcNow,
            Path.GetFullPath(options.ComparePath),
            options.MaxDrop,
            allPassed,
            modeSummaries,
            worst,
            comparisons.ToArray());

        if (!string.IsNullOrWhiteSpace(options.OutPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(options.OutPath));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(options.OutPath, JsonSerializer.Serialize(report, jsonOptions), ct).ConfigureAwait(false);
        }

        foreach (var ms in modeSummaries)
        {
            Console.Error.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "[eval-ranking] mode={0} n={1} macroNdcg@10={2:F4} macroRecall@10={3:F4} top1={4:F4} passed={5}",
                ms.Mode, ms.QueryCount, ms.MacroNdcgAt10, ms.MacroRecallAt10, ms.MacroTop1Agreement, ms.Passed));
        }

        if (!allPassed)
        {
            Console.Error.WriteLine("[eval-ranking] Worst 5 regressed queries:");
            foreach (var w in worst)
            {
                Console.Error.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "  [{0}/{1}] nDCG@10={2:F4} Recall@10={3:F4} query='{4}'",
                    w.Mode, w.Bucket, w.NdcgAt10, w.RecallAt10, w.Query));
            }
        }

        return (report, allPassed ? 0 : 4);
    }

    private static (string Bucket, string Query)[] LoadQueries(string? queriesFile)
    {
        if (string.IsNullOrWhiteSpace(queriesFile))
            return DefaultQueries;

        var raw = File.ReadAllText(queriesFile);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            var list = new List<(string, string)>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } q)
                    list.Add(("custom", q));
            }
            if (list.Count > 0) return list.ToArray();
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var set = JsonSerializer.Deserialize<PerfGateQuerySet>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (set is not null)
            {
                var list = new List<(string, string)>();
                if (set.SingleTerm is not null) list.AddRange(set.SingleTerm.Select(q => ("singleTerm", q)));
                if (set.MultiTerm is not null) list.AddRange(set.MultiTerm.Select(q => ("multiTerm", q)));
                if (set.LongSentence is not null) list.AddRange(set.LongSentence.Select(q => ("longSentence", q)));
                if (list.Count > 0) return list.ToArray();
            }
        }
        throw new InvalidDataException($"Invalid ranking eval queries JSON: {queriesFile}");
    }
}

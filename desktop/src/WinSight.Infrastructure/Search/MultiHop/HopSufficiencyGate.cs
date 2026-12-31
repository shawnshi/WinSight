using WinSight.Core;

namespace WinSight.Infrastructure.Search.MultiHop;

public sealed record HopSufficiencyDecision(bool ShouldEarlyStop, string? Reason);

public static class HopSufficiencyGate
{
    private static readonly string[] MultiHopCues =
    [
        "关联", "对应", "附件", "明细", "根因", "原因", "条款", "单号",
        "哪个", "哪份", "具体", "详细", "引用", "实现", "源码", "代码",
        "预算", "指标", "参数", "结论", "追踪",
        "details", "attached", "clause", "ticket", "root cause", "which file",
        "implementation", "referenced", "code", "budget", "spec"
    ];

    public static bool HasMultiHopCue(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        foreach (var cue in MultiHopCues)
        {
            if (query.Contains(cue, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static HopSufficiencyDecision Evaluate(string query, IReadOnlyList<SearchHit> hop1Hits, QueryIntentProfile intent)
    {
        if (hop1Hits is null || hop1Hits.Count == 0)
            return new HopSufficiencyDecision(true, "no_hop1_hits");

        if (intent.Intent == QueryIntentKind.PathOrFilename)
            return new HopSufficiencyDecision(true, "path_or_filename_intent");

        bool hasCue = HasMultiHopCue(query);

        if (intent.Intent == QueryIntentKind.IdentifierCode && !hasCue)
        {
            var top0 = hop1Hits[0];
            string normQuery = SearchText.NormalizeLowerFast((query ?? string.Empty).Trim().Trim('"', '\''));
            bool directMatch = !string.IsNullOrEmpty(normQuery)
                && ((top0.Path?.Contains(normQuery, StringComparison.OrdinalIgnoreCase) == true)
                    || (top0.Excerpt?.Contains(normQuery, StringComparison.OrdinalIgnoreCase) == true));
            if (top0.Score >= 0.72 && directMatch)
                return new HopSufficiencyDecision(true, "direct_identifier_hit");
        }

        string safeQuery = query ?? string.Empty;
        if (BestMatchEvaluator.ShouldPromoteBestMatch(hop1Hits, safeQuery)
            && !hasCue
            && intent.Intent != QueryIntentKind.NaturalLanguageQuestion
            && hop1Hits[0].Score >= 0.75)
        {
            string stem = Path.GetFileNameWithoutExtension(hop1Hits[0].Path ?? string.Empty);
            string normQ = SearchText.NormalizeLowerFast(safeQuery.Trim().Trim('"', '\''));
            bool stemMatch = !string.IsNullOrEmpty(stem) && !string.IsNullOrEmpty(normQ)
                && SearchText.NormalizeLowerFast(stem).Contains(normQ, StringComparison.OrdinalIgnoreCase);

            // Avoid falsely early-stopping when Hop-1 only matched 1 document (or contains an explicit bridge token)
            // because the actual detail document may have zero lexical overlap with the original query.
            if (stemMatch || (hop1Hits.Count >= 2 && !HasExplicitBridgeInTopHit(safeQuery, hop1Hits[0])))
                return new HopSufficiencyDecision(true, "high_confidence_single_hop");
        }

        return new HopSufficiencyDecision(false, null);
    }

    private static bool HasExplicitBridgeInTopHit(string query, SearchHit top0)
    {
        if (string.IsNullOrWhiteSpace(top0.Excerpt)) return false;
        var signals = BridgeSignalExtractor.ExtractDeterministicSignals(
            query,
            [(top0.Path, null, top0.Excerpt)],
            maxSignals: 1);
        return signals.Count > 0;
    }
}

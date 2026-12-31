using System.Text.RegularExpressions;

namespace WinSight.Infrastructure.Search.MultiHop;

public sealed record BridgeSignal(string Term, string Kind, string ViaPath, string? ViaLocation, double Priority);

public static partial class BridgeSignalExtractor
{
    public const int MinRareEntityDf = 2;
    public const int MaxRareEntityDf = 300;
    private const int MaxCandidateTerms = 32;

    private static readonly HashSet<string> BoilerplateStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "说明", "报告", "文档", "问题", "内容", "情况", "相关", "进行", "需要", "可以",
        "已经", "通过", "使用", "系统", "数据", "工作", "管理", "方案", "项目", "文件",
        "测试", "会议", "纪要", "决定", "如下", "详见", "请见", "关于", "目前", "要求",
        "处理", "计划", "结果", "执行", "完成", "提供", "确认", "记录", "分析", "评估",
        "建议", "附件", "以及", "如果", "因为", "所以", "但是", "或者", "没有", "可能",
        "不予考虑", "功能扩充", "不予", "予以", "暂不", "原则上", "统筹推进", "进一步", "加强", "完善",
        "落实", "持续", "明确", "严格", "积极", "鼓励", "重点", "主要", "具体", "基本",
        "有关", "其他", "上述", "以下", "其中", "包括", "不得", "应当", "必须", "具备",
        "满足", "符合", "达到", "实现", "提升", "提高", "优化", "改进", "开展", "推进",
        "建立", "健全", "探索", "支持", "促进", "保障", "规范", "强化", "深化", "扩大",
        "拓展", "调整", "补充", "修订", "更新", "变更", "新增", "增加", "减少", "取消",
        "暂停", "恢复", "保持", "确保", "保证", "防止", "避免", "禁止", "严禁", "暂缓",
        "酌情", "按规定", "逐步", "稳步", "有序", "协同", "配合", "衔接", "结合", "围绕",
        "针对", "面向", "依托", "基于", "根据", "按照", "参照", "依据", "遵循", "功能",
        "扩充", "考虑",
        "note", "notes", "report", "document", "issue", "file", "data", "system", "plan",
        "test", "testing", "meeting", "details", "summary", "section", "version", "update",
        "status", "review", "project", "pending", "please", "refer", "using", "based", "with",
        "from", "that", "this", "have", "been", "were", "will", "should", "could", "would",
        "into", "about", "after", "before", "under", "between", "through", "during"
    };

    private static readonly HashSet<string> UnitSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "px", "kb", "mb", "gb", "tb", "ms", "sec", "min", "hr", "hz", "khz", "mhz", "ghz", "fps", "dpi", "bps"
    };

    // Standard codes: GB/T 39725, WS/T 445-2014, ISO/IEC 27001, YY/T 0664
    [GeneratedRegex(@"\b(?:GB|WS|YY|ISO|IEC)(?:/(?:T|Z|IEC))?\s*\d{2,6}(?:[-.]\d{1,4})?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 500)]
    private static partial Regex StandardCodeRegex();

    // Hyphenated/alphanumeric ticket, contract, defect, and project codes requiring at least one digit.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?=[A-Za-z0-9-]*\d)[A-Za-z]{1,12}\d{0,6}-[0-9A-Za-z]{1,24}(?:[-_.][0-9A-Za-z]{1,24})*(?![A-Za-z0-9_])", RegexOptions.CultureInvariant, 500)]
    private static partial Regex HyphenatedIdentifierRegex();

    // Compact error/ticket codes like E1001, BUG8841, INC419 (excluding standalone years or units like 1080p).
    [GeneratedRegex(@"\b[A-Za-z]{1,4}\d{3,8}\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex CompactCodeRegex();

    // Chinese book-title citation: 《xxx》
    [GeneratedRegex(@"《([^《》\r\n]{2,40})》", RegexOptions.CultureInvariant, 500)]
    private static partial Regex BookTitleCitationRegex();

    // Attachment reference: 附件二, 附件 3, 附件A1
    [GeneratedRegex(@"附件\s*[一二三四五六七八九十A-Za-z0-9]{1,8}", RegexOptions.CultureInvariant, 500)]
    private static partial Regex AttachmentRefRegex();

    // Explicit filename reference with common document or source-code extensions.
    [GeneratedRegex(@"[\w\u4e00-\u9fff.\-]{2,48}\.(?:pdf|docx?|xlsx?|pptx?|md|txt|csv|cs|py|ts|js|rs|go|sql|json)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 500)]
    private static partial Regex FilenameRefRegex();

    // Code symbols: snake_case and multi-word CamelCase
    [GeneratedRegex(@"\b[A-Za-z_][A-Za-z0-9_]*_[A-Za-z0-9_]{2,}\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex SnakeCaseSymbolRegex();

    [GeneratedRegex(@"\b[A-Za-z][a-z0-9]+(?:[A-Z][a-z0-9]+)+\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex CamelCaseSymbolRegex();

    // Clause references: 第14条, 第三条, §14.3, Clause 8.2
    [GeneratedRegex(@"(?:第[一二三四五六七八九十百千0-9]{1,6}条|§\s*\d+(?:\.\d+)*|\bClause\s+\d+(?:\.\d+)*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 500)]
    private static partial Regex ClauseRefRegex();

    [GeneratedRegex(@"^(?:19|20|21)\d{2}$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex CalendarYearRegex();

    [GeneratedRegex(@"[（(][^（）()]{1,16}[）)]$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex TrailingEditionTagRegex();

    public static bool IsBoilerplateStopword(string term) =>
        !string.IsNullOrWhiteSpace(term) && BoilerplateStopwords.Contains(term.Trim());

    public static string ExtractCenteredSnippet(string excerpt, string query, int maxChars = 600)
    {
        if (string.IsNullOrEmpty(excerpt)) return string.Empty;
        if (maxChars <= 0) return string.Empty;
        string trimmed = excerpt.Trim();
        if (trimmed.Length <= maxChars) return trimmed;

        var matches = FindMatchPositions(trimmed, query);
        if (matches.Count == 0)
            return trimmed[..Math.Min(maxChars, trimmed.Length)];

        int leadContext = Math.Min(96, maxChars / 4);
        if (matches.Count == 1 || maxChars < 160)
        {
            int start = Math.Max(0, matches[0] - leadContext);
            if (start + maxChars > trimmed.Length)
                start = Math.Max(0, trimmed.Length - maxChars);
            int len = Math.Min(maxChars, trimmed.Length - start);
            return trimmed.Substring(start, len);
        }

        int first = matches[0];
        int second = -1;
        for (int i = 1; i < matches.Count; i++)
        {
            if (matches[i] - first >= maxChars / 2)
            {
                second = matches[i];
                break;
            }
        }
        if (second < 0)
        {
            int start = Math.Max(0, first - leadContext);
            if (start + maxChars > trimmed.Length)
                start = Math.Max(0, trimmed.Length - maxChars);
            return trimmed.Substring(start, Math.Min(maxChars, trimmed.Length - start));
        }

        int half = (maxChars - 5) / 2;
        int halfLead = Math.Min(64, half / 3);
        int s1 = Math.Clamp(first - halfLead, 0, Math.Max(0, trimmed.Length - half));
        int s2 = Math.Clamp(second - halfLead, 0, Math.Max(0, trimmed.Length - half));
        if (s2 < s1 + half)
        {
            int start = Math.Max(0, s1);
            return trimmed.Substring(start, Math.Min(maxChars, trimmed.Length - start));
        }
        return string.Concat(
            trimmed.AsSpan(s1, Math.Min(half, trimmed.Length - s1)),
            " ... ",
            trimmed.AsSpan(s2, Math.Min(half, trimmed.Length - s2)));
    }

    public static IReadOnlyList<BridgeSignal> ExtractDeterministicSignals(
        string originalQuery,
        IEnumerable<(string Path, string? Location, string Excerpt)> evidence,
        int maxSignals = 6)
    {
        if (maxSignals <= 0) return [];

        string normQuery = NormalizeForExclusion(originalQuery);
        string compactQuery = SearchText.CollapseCjkSpaces(normQuery);
        var queryTokens = BuildNormalizedQueryTokenSet(originalQuery);

        var bestByTerm = new Dictionary<string, BridgeSignal>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string rawTerm, string kind, string viaPath, string? viaLocation, double priority)
        {
            string term = rawTerm.Trim();
            if (term.Length < 2 || term.Length > 64) return;
            if (CalendarYearRegex().IsMatch(term)) return;
            if (IsInQuery(term, normQuery, compactQuery, queryTokens)) return;

            if (bestByTerm.TryGetValue(term, out var existing) && existing.Priority >= priority)
                return;
            bestByTerm[term] = new BridgeSignal(term, kind, viaPath, viaLocation, priority);
        }

        foreach (var (path, location, excerpt) in evidence)
        {
            if (string.IsNullOrWhiteSpace(excerpt)) continue;

            // 1. Identifiers (priority = 1.0)
            foreach (Match m in StandardCodeRegex().Matches(excerpt))
                TryAdd(NormalizeWhitespace(m.Value), "identifier", path, location, 1.0);

            foreach (Match m in HyphenatedIdentifierRegex().Matches(excerpt))
            {
                string val = m.Value.TrimEnd('.', '-', '_');
                if (LooksLikeFilename(val)) continue;
                if (LooksLikeIsoDate(val)) continue;
                TryAdd(val, "identifier", path, location, 1.0);
            }

            foreach (Match m in CompactCodeRegex().Matches(excerpt))
            {
                string val = m.Value;
                if (IsLikelyUnitOrYear(val)) continue;
                TryAdd(val, "identifier", path, location, 0.96);
            }

            // 2. Citations & filenames (priority = 0.92)
            foreach (Match m in FilenameRefRegex().Matches(excerpt))
                TryAdd(m.Value, "filename", path, location, 0.94);

            foreach (Match m in BookTitleCitationRegex().Matches(excerpt))
            {
                if (m.Groups.Count > 1)
                {
                    string rawCite = m.Groups[1].Value.Trim();
                    // Trim trailing parenthetical edition tags on very long citations so Hop-2 isn't over-constrained.
                    string trimmedCite = rawCite.Length > 24
                        ? TrailingEditionTagRegex().Replace(rawCite, string.Empty).Trim()
                        : rawCite;
                    TryAdd(trimmedCite.Length >= 2 ? trimmedCite : rawCite, "citation", path, location, 0.92);
                }
            }

            foreach (Match m in AttachmentRefRegex().Matches(excerpt))
                TryAdd(NormalizeWhitespace(m.Value), "citation", path, location, 0.88);

            // 3. Code symbols (priority = 0.85)
            foreach (Match m in SnakeCaseSymbolRegex().Matches(excerpt))
            {
                string val = m.Value;
                if (val.Length >= 5 && !val.All(c => c == '_'))
                    TryAdd(val, "code_symbol", path, location, 0.86);
            }

            foreach (Match m in CamelCaseSymbolRegex().Matches(excerpt))
            {
                string val = m.Value;
                if (val.Length >= 6)
                    TryAdd(val, "code_symbol", path, location, 0.85);
            }

            // 4. Clauses (priority = 0.78)
            foreach (Match m in ClauseRefRegex().Matches(excerpt))
                TryAdd(NormalizeWhitespace(m.Value), "clause", path, location, 0.78);
        }

        if (bestByTerm.Count == 0) return [];

        // Sort highest priority first, then deduplicate edition variants of the same citation stem
        // (e.g., "...测评方案（2017年版）" and "...测评方案（2020年版）" -> keep only the latest/highest lexical variant).
        var candidates = bestByTerm.Values
            .OrderByDescending(s => s.Priority)
            .ThenByDescending(s => s.Term.Length)
            .ThenByDescending(s => s.Term, StringComparer.OrdinalIgnoreCase);

        var selected = new List<BridgeSignal>(Math.Min(maxSignals, bestByTerm.Count));
        var seenCitationStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sig in candidates)
        {
            if (sig.Kind == "citation")
            {
                string stem = TrailingEditionTagRegex().Replace(sig.Term, string.Empty).Trim();
                if (stem.Length >= 4 && !seenCitationStems.Add(stem))
                    continue;
            }
            selected.Add(sig);
            if (selected.Count >= maxSignals) break;
        }
        return selected;
    }

    public static IReadOnlyList<BridgeSignal> ExtractSalientEntitySignals(
        string originalQuery,
        IEnumerable<(string Path, string? Location, string Excerpt)> evidence,
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, int>> termDfLookup,
        HashSet<string> alreadyExtracted,
        int maxSignals = 4)
    {
        if (maxSignals <= 0) return [];

        string normQuery = NormalizeForExclusion(originalQuery);
        string compactQuery = SearchText.CollapseCjkSpaces(normQuery);
        var queryTokens = BuildNormalizedQueryTokenSet(originalQuery);

        var stats = new Dictionary<string, (int LocalTf, string RawTerm, string ViaPath, string? ViaLocation)>(StringComparer.OrdinalIgnoreCase);

        void RecordTerm(string rawTerm, string viaPath, string? viaLocation)
        {
            string term = rawTerm.Trim();
            if (term.Length < 2 || term.Length > 32) return;
            if (alreadyExtracted.Contains(term)) return;
            if (BoilerplateStopwords.Contains(term)) return;
            if (IsInQuery(term, normQuery, compactQuery, queryTokens)) return;
            if (IsPureDigitsOrPunct(term)) return;

            bool hasCjk = SearchText.ContainsCjk(term);
            if (!hasCjk && term.Length < 3) return;
            if (hasCjk && (term.Length < 2 || SearchText.IsCjkFunctionWord(term))) return;

            if (stats.TryGetValue(term, out var existing))
                stats[term] = (existing.LocalTf + 1, existing.RawTerm, existing.ViaPath, existing.ViaLocation);
            else
                stats[term] = (1, term, viaPath, viaLocation);
        }

        int docCount = 0;
        foreach (var (path, location, excerpt) in evidence)
        {
            if (docCount >= 5) break;
            if (string.IsNullOrWhiteSpace(excerpt)) continue;
            docCount++;

            var (latin, cjk) = SearchText.LexicalTerms(excerpt);
            foreach (var tok in latin)
                RecordTerm(tok, path, location);
            foreach (var tok in cjk)
                RecordTerm(tok, path, location);
        }

        if (stats.Count == 0) return [];

        var topCandidates = stats
            .OrderByDescending(kv => kv.Value.LocalTf)
            .ThenByDescending(kv => kv.Key.Length)
            .Take(MaxCandidateTerms)
            .Select(kv => kv.Value.RawTerm)
            .ToArray();

        IReadOnlyDictionary<string, int> dfs;
        try
        {
            dfs = termDfLookup(topCandidates);
        }
        catch
        {
            return [];
        }

        var scored = new List<(BridgeSignal Signal, double Score)>(Math.Min(maxSignals, topCandidates.Length));
        foreach (var term in topCandidates)
        {
            if (!dfs.TryGetValue(term, out int df)) continue;
            if (df < MinRareEntityDf || df > MaxRareEntityDf) continue;
            if (!stats.TryGetValue(term, out var info)) continue;

            double lengthBonus = Math.Min(1.3, 0.85 + info.RawTerm.Length * 0.10);
            double score = info.LocalTf * Math.Log(1.0 + ((double)MaxRareEntityDf / df)) * lengthBonus;
            double priority = Math.Clamp(0.45 + 0.30 * Math.Min(1.0, score / 8.0), 0.45, 0.75);
            scored.Add((new BridgeSignal(info.RawTerm, "entity", info.ViaPath, info.ViaLocation, priority), score));
        }

        if (scored.Count == 0) return [];

        return scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Signal.Term.Length)
            .ThenBy(x => x.Signal.Term, StringComparer.OrdinalIgnoreCase)
            .Take(maxSignals)
            .Select(x => x.Signal)
            .ToArray();
    }

    private static List<int> FindMatchPositions(string excerpt, string query)
    {
        var positions = new List<int>(4);
        if (string.IsNullOrWhiteSpace(query)) return positions;
        string trimmed = query.Trim();
        int fullIdx = excerpt.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase);
        if (fullIdx >= 0)
        {
            positions.Add(fullIdx);
            return positions;
        }

        var (latin, cjk) = SearchText.LexicalTerms(trimmed);
        void CollectTerms(string[] terms)
        {
            foreach (var tok in terms)
            {
                if (tok.Length < 2) continue;
                int tIdx = excerpt.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
                if (tIdx >= 0) positions.Add(tIdx);
            }
        }
        CollectTerms(latin);
        CollectTerms(cjk);
        if (positions.Count == 0)
        {
            foreach (var tok in trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.Length < 2) continue;
                int tIdx = excerpt.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
                if (tIdx >= 0) positions.Add(tIdx);
            }
        }
        positions.Sort();
        return positions;
    }

    private static string NormalizeForExclusion(string text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : SearchText.NormalizeLowerFast(text.Trim());

    private static HashSet<string> BuildNormalizedQueryTokenSet(string originalQuery)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(originalQuery)) return set;
        var (latin, cjk) = SearchText.LexicalTerms(originalQuery);
        foreach (var t in latin)
            if (t.Length > 0) set.Add(SearchText.NormalizeLowerFast(t));
        foreach (var t in cjk)
            if (t.Length > 0) set.Add(SearchText.NormalizeLowerFast(t));
        foreach (var t in originalQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var cleaned = t.Trim('"', '\'', '(', ')', '（', '）', '，', '。', '？', '?', '!', '！', ':', '：', ';', '；');
            if (cleaned.Length > 0) set.Add(SearchText.NormalizeLowerFast(cleaned));
        }
        return set;
    }

    private static bool IsInQuery(string term, string normQuery, string compactQuery, HashSet<string> queryTokens)
    {
        if (normQuery.Length == 0) return false;
        string normTerm = SearchText.NormalizeLowerFast(term);
        if (queryTokens.Contains(normTerm)) return true;
        if (normTerm.Length >= 3 && (normQuery.Contains(normTerm, StringComparison.OrdinalIgnoreCase)
            || compactQuery.Contains(SearchText.CollapseCjkSpaces(normTerm), StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static bool LooksLikeFilename(string value)
    {
        int dot = value.LastIndexOf('.');
        if (dot <= 0 || dot >= value.Length - 1) return false;
        string ext = value[(dot + 1)..].ToLowerInvariant();
        return ext is "pdf" or "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "md" or "txt" or "csv" or "cs" or "py" or "ts" or "js" or "rs" or "go" or "sql" or "json";
    }

    private static bool LooksLikeIsoDate(string value)
    {
        if (value.Length != 10) return false;
        return char.IsDigit(value[0]) && char.IsDigit(value[1]) && char.IsDigit(value[2]) && char.IsDigit(value[3])
            && value[4] == '-'
            && char.IsDigit(value[5]) && char.IsDigit(value[6])
            && value[7] == '-'
            && char.IsDigit(value[8]) && char.IsDigit(value[9]);
    }

    private static bool IsLikelyUnitOrYear(string val)
    {
        if (CalendarYearRegex().IsMatch(val)) return true;
        if (UnitSuffixes.Contains(val)) return true;
        // Common version tags like v100 or p123? No, keep error codes like E1001, P2000; skip pure lowercase single-char + 3 digits ending in known units
        return false;
    }

    private static bool IsPureDigitsOrPunct(string term)
    {
        foreach (char c in term)
        {
            if (char.IsLetter(c)) return false;
        }
        return true;
    }

    private static string NormalizeWhitespace(string value)
    {
        var trimmed = value.Trim();
        if (!trimmed.Contains(' ') && !trimmed.Contains('\t') && !trimmed.Contains('\n'))
            return trimmed;
        return Regex.Replace(trimmed, @"\s+", " ");
    }
}

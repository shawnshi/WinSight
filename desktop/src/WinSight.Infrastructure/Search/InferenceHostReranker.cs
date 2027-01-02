using WinSight.Core;

namespace WinSight.Infrastructure.Search;

/// <summary>
/// Cross-encoder reranker adapter delegating Stage-2 Top-K scoring over InferenceHost's interactive lane.
/// Degrades cleanly (IsAvailable=false) when no optional reranker model pack is installed.
/// </summary>
public sealed class InferenceHostReranker : ISearchReranker
{
    private const int MaxCandidateTextChars = 280;
    private const int RerankRequestTimeoutMs = 750;
    private readonly IHostRerankClient client;
    private readonly bool allowColdLoad;

    public InferenceHostReranker(IHostRerankClient client, bool allowColdLoad = false)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.allowColdLoad = allowColdLoad;
    }

    internal object CacheKey => client;

    public bool IsAvailable => client.SupportsRerank;

    public async Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(query) || candidates.Count == 0)
            return null;

        var formatted = new string[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
            formatted[i] = FormatCandidateText(query, candidates[i]);

        int timeoutMs = allowColdLoad ? Math.Max(RerankRequestTimeoutMs, 15_000) : RerankRequestTimeoutMs;
        return await client.RerankAsync(query, formatted, allowColdLoad: allowColdLoad, timeoutMs: timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    internal static string FormatCandidateText(RerankCandidate candidate)
        => FormatCandidateText(string.Empty, candidate);

    internal static string FormatCandidateText(string query, RerankCandidate candidate)
    {
        string fileName = Path.GetFileName(candidate.Path);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = candidate.Path;

        string dirName = Path.GetFileName(Path.GetDirectoryName(candidate.Path) ?? string.Empty);
        string label = !string.IsNullOrEmpty(dirName) && !dirName.EndsWith(':')
            ? $"{dirName}/{fileName}"
            : fileName;

        string meta = string.Empty;
        if (candidate.Source?.Location is { } loc)
        {
            meta = loc.Type switch
            {
                "pdf_page" or "page" when loc.Page is > 0 => $"[p.{loc.Page}]",
                "slide" when loc.Page is > 0 => $"[s.{loc.Page}]",
                "sheet" when !string.IsNullOrEmpty(loc.Sheet) => !string.IsNullOrEmpty(loc.Range) ? $"[{loc.Sheet}!{loc.Range}]" : $"[{loc.Sheet}]",
                "code" when loc.Page is > 0 => $"[L{loc.Page}]",
                _ => string.Empty
            };
        }

        string prefixBase = meta.Length > 0 ? $"{label} {meta}" : label;
        string prefix = prefixBase.Length > 72 ? prefixBase[..72] : prefixBase;

        string excerpt = candidate.Excerpt?.Trim() ?? string.Empty;
        if (excerpt.Length == 0)
            return prefix.Length <= MaxCandidateTextChars ? prefix : prefix[..MaxCandidateTextChars];

        int maxExcerpt = Math.Max(120, MaxCandidateTextChars - prefix.Length - 3);
        if (excerpt.Length <= maxExcerpt)
            return $"{prefix} | {excerpt}";

        string snippet = ExtractMultiAnchorSnippet(excerpt, query, maxExcerpt);
        return $"{prefix} | {snippet}";
    }

    private static string ExtractMultiAnchorSnippet(string excerpt, string query, int maxExcerpt)
    {
        var matches = FindMatchPositions(excerpt, query);
        if (matches.Count == 0)
            return excerpt[..Math.Min(maxExcerpt, excerpt.Length)];

        if (matches.Count == 1 || maxExcerpt < 160)
        {
            int start = Math.Max(0, matches[0] - 48);
            if (start + maxExcerpt > excerpt.Length)
                start = Math.Max(0, excerpt.Length - maxExcerpt);
            int len = Math.Min(maxExcerpt, excerpt.Length - start);
            return excerpt.Substring(start, len);
        }

        // Pack up to 2 distinct matched regions separated by " ... " when matches are far apart.
        int first = matches[0];
        int second = -1;
        for (int i = 1; i < matches.Count; i++)
        {
            if (matches[i] - first >= maxExcerpt / 2)
            {
                second = matches[i];
                break;
            }
        }
        if (second < 0)
        {
            int start = Math.Max(0, first - 48);
            if (start + maxExcerpt > excerpt.Length)
                start = Math.Max(0, excerpt.Length - maxExcerpt);
            return excerpt.Substring(start, Math.Min(maxExcerpt, excerpt.Length - start));
        }

        int half = (maxExcerpt - 5) / 2;
        int s1 = Math.Clamp(first - 32, 0, Math.Max(0, excerpt.Length - half));
        int s2 = Math.Clamp(second - 32, 0, Math.Max(0, excerpt.Length - half));
        if (s2 < s1 + half)
        {
            int start = Math.Max(0, s1);
            return excerpt.Substring(start, Math.Min(maxExcerpt, excerpt.Length - start));
        }
        return string.Concat(
            excerpt.AsSpan(s1, Math.Min(half, excerpt.Length - s1)),
            " ... ",
            excerpt.AsSpan(s2, Math.Min(half, excerpt.Length - s2)));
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

        // Use SearchText.LexicalTerms so continuous Chinese queries match segmented terms instead of defaulting to offset 0.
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
}

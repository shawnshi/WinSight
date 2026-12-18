using WinSight.Core;

namespace WinSight.Infrastructure.Search;

/// <summary>
/// Cross-encoder reranker adapter delegating Stage-2 Top-K scoring over InferenceHost's interactive lane.
/// Degrades cleanly (IsAvailable=false) when no optional reranker model pack is installed.
/// </summary>
public sealed class InferenceHostReranker : ISearchReranker
{
    private const int MaxCandidateTextChars = 140;
    private const int RerankRequestTimeoutMs = 750;
    private readonly IHostRerankClient client;

    public InferenceHostReranker(IHostRerankClient client)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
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

        return await client.RerankAsync(query, formatted, allowColdLoad: false, timeoutMs: RerankRequestTimeoutMs, cancellationToken).ConfigureAwait(false);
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

        string excerpt = candidate.Excerpt?.Trim() ?? string.Empty;
        if (excerpt.Length == 0)
            return label.Length <= MaxCandidateTextChars ? label : label[..MaxCandidateTextChars];

        string prefix = label.Length > 64 ? label[..64] : label;
        int maxExcerpt = Math.Max(64, MaxCandidateTextChars - prefix.Length - 3);
        if (excerpt.Length <= maxExcerpt)
            return $"{prefix} | {excerpt}";

        int matchIdx = FindEarliestMatchIndex(excerpt, query);
        int start = matchIdx > 24 ? Math.Min(matchIdx - 24, excerpt.Length - maxExcerpt) : 0;
        if (start < 0) start = 0;
        int len = Math.Min(maxExcerpt, excerpt.Length - start);
        string snippet = excerpt.Substring(start, len);
        return $"{prefix} | {snippet}";
    }

    private static int FindEarliestMatchIndex(string excerpt, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return -1;
        string trimmed = query.Trim();
        int idx = excerpt.IndexOf(trimmed, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return idx;

        int best = -1;
        foreach (var tok in trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length < 2) continue;
            int tIdx = excerpt.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
            if (tIdx >= 0 && (best < 0 || tIdx < best))
                best = tIdx;
        }
        return best;
    }
}

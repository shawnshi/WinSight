using WinSight.Core;

namespace WinSight.Infrastructure.Search;

/// <summary>
/// Cross-encoder reranker adapter delegating Stage-2 Top-K scoring over InferenceHost's interactive lane.
/// Degrades cleanly (IsAvailable=false) when no optional reranker model pack is installed.
/// </summary>
public sealed class InferenceHostReranker : ISearchReranker
{
    private const int MaxCandidateTextChars = 160;
    private readonly IHostRerankClient client;

    public InferenceHostReranker(IHostRerankClient client)
    {
        this.client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public bool IsAvailable => client.SupportsRerank;

    public async Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(query) || candidates.Count == 0)
            return null;

        var formatted = new string[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
            formatted[i] = FormatCandidateText(candidates[i]);

        return await client.RerankAsync(query, formatted, cancellationToken).ConfigureAwait(false);
    }

    internal static string FormatCandidateText(RerankCandidate candidate)
    {
        string fileName = Path.GetFileName(candidate.Path);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = candidate.Path;

        string excerpt = candidate.Excerpt?.Trim() ?? string.Empty;
        if (excerpt.Length == 0)
            return fileName.Length <= MaxCandidateTextChars ? fileName : fileName[..MaxCandidateTextChars];

        int reserve = Math.Min(fileName.Length, 64) + 3; // " | "
        int maxExcerpt = Math.Max(64, MaxCandidateTextChars - reserve);
        if (excerpt.Length > maxExcerpt)
            excerpt = excerpt[..maxExcerpt];

        string prefix = fileName.Length > 64 ? fileName[..64] : fileName;
        return $"{prefix} | {excerpt}";
    }
}

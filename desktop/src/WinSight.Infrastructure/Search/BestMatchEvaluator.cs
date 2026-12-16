using System.Text;
using WinSight.Core;

namespace WinSight.Infrastructure.Search;

/// <summary>
/// Confidence gates governing whether the top hit earns the elevated "最佳匹配" card
/// and when an inferred parent folder is allowed to sit above top file hits.
/// </summary>
public static class BestMatchEvaluator
{
    public static bool ShouldPromoteBestMatch(IReadOnlyList<SearchHit> primaryHits, string rawQuery)
    {
        if (primaryHits is null || primaryHits.Count == 0)
            return false;

        string cleanQuery = StripOperators(rawQuery);
        string normQuery = string.IsNullOrWhiteSpace(cleanQuery)
            ? string.Empty
            : SearchText.NormalizeLowerFast(cleanQuery);

        var top0 = primaryHits[0];
        string fileName0 = Path.GetFileName(top0.Path);
        string stem0 = Path.GetFileNameWithoutExtension(fileName0);
        string normLeaf0 = string.IsNullOrEmpty(fileName0) ? string.Empty : SearchText.NormalizeLowerFast(fileName0);
        string normStem0 = string.IsNullOrEmpty(stem0) ? string.Empty : SearchText.NormalizeLowerFast(stem0);

        if (normQuery.Length >= 2)
        {
            if (string.Equals(normStem0, normQuery, StringComparison.Ordinal)
                || string.Equals(normLeaf0, normQuery, StringComparison.Ordinal)
                || (top0.Score >= 0.50 && normStem0.StartsWith(normQuery, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        if (primaryHits.Count == 1)
            return top0.Score >= 0.45;

        var top1 = primaryHits[1];
        if (top0.Score >= 0.55 && top0.Score >= top1.Score * 1.12)
            return true;

        if (string.Equals(top0.MatchType, "hybrid", StringComparison.OrdinalIgnoreCase)
            && top0.Score >= 0.72
            && top0.Score >= top1.Score * 1.05)
        {
            return true;
        }

        return false;
    }

    public static bool ShouldPromoteSynthesizedFolder(string folderPath, SearchHit topPrimaryHit, string rawQuery)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(rawQuery))
            return false;

        string cleanQuery = StripOperators(rawQuery);
        if (cleanQuery.Length == 0)
            return false;

        string leaf = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.Equals(leaf, cleanQuery, StringComparison.OrdinalIgnoreCase))
            return false;

        string topStem = Path.GetFileNameWithoutExtension(topPrimaryHit.Path);
        return !string.Equals(topStem, cleanQuery, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripOperators(string rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return string.Empty;

        var sb = new StringBuilder(rawQuery.Length);
        foreach (var tok in rawQuery.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = tok[5..];
                if (rest.Length > 0)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(rest);
                }
                continue;
            }
            if (tok.Contains(':', StringComparison.Ordinal))
                continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(tok.Trim('"', '\''));
        }
        return sb.ToString();
    }
}

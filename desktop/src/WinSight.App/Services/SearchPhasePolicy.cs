using WinSight.Core;

namespace WinSight.App.Services;

/// <summary>
/// Pure policy helpers deciding how foreground UI search phases are scheduled.
/// Separated from WinUI view-models so headless policy suites can verify it directly.
/// </summary>
public static class SearchPhasePolicy
{
    private static readonly char[] StructuredQueryMarkers = [':', '"', '\'', '/', '\\', '*', '('];

    /// <summary>
    /// Long natural-language sentences in Hybrid mode often contain several high-DF / non-sidecar terms
    /// where a blocking serial Phase 1 Keyword query can stall for 1.8–2.9 s before Phase 2 Hybrid even starts.
    /// Skipping serial Phase 1 lets Hybrid (ANN + RRF + Phase 3 Rerank) render first results in ~200–600 ms.
    /// Short queries, non-Hybrid modes, and explicit structured/quoted/path queries still use progressive Phase 1.
    /// </summary>
    public static bool ShouldSkipBlockingKeywordPhase(string? query, SearchMode selectedMode)
    {
        if (selectedMode != SearchMode.Hybrid || string.IsNullOrWhiteSpace(query))
            return false;

        var trimmed = query.Trim();
        if (trimmed.IndexOfAny(StructuredQueryMarkers) >= 0)
            return false;

        int nonWhitespaceChars = 0;
        int wordCount = 0;
        bool inWord = false;
        foreach (char ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else
            {
                nonWhitespaceChars++;
                if (!inWord)
                {
                    inWord = true;
                    wordCount++;
                }
            }
        }

        return nonWhitespaceChars >= 14 || wordCount >= 5;
    }
}

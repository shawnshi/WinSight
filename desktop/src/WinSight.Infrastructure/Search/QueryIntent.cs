using System.Text.RegularExpressions;
using WinSight.Core;

namespace WinSight.Infrastructure.Search;

public enum QueryIntentKind
{
    IdentifierCode,
    PathOrFilename,
    NaturalLanguageQuestion,
    ShortKeyword,
    MultiTermEntity
}

public sealed record QueryIntentProfile(
    QueryIntentKind Intent,
    double SemanticWeight,
    double KeywordWeight,
    double FilenameWeight,
    double FolderWeight,
    double MinCoverage,
    double PhraseBonusWeight,
    double CoverageBonusWeight,
    double TitleBonusWeight,
    double ConsensusBonusWeight,
    double FrecencyWeight,
    double RecencyWeight,
    double RrfK = 60.0);

public static partial class QueryIntentClassifier
{
    private static readonly HashSet<string> KnownFileExtensions = new(
    [
        ".pdf", ".docx", ".doc", ".xlsx", ".xls", ".pptx", ".ppt",
        ".md", ".txt", ".csv", ".json", ".xml", ".yaml", ".yml",
        ".cs", ".py", ".ts", ".tsx", ".js", ".jsx", ".go", ".rs", ".cpp", ".h", ".sql", ".xaml",
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff",
        ".mp4", ".mov", ".mkv", ".avi", ".mp3", ".wav", ".m4a", ".zip", ".rtf", ".odt"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] QuestionCues =
    [
        "如何", "怎么", "怎样", "为什么", "为何", "区别", "对比", "比较", "哪些", "多少", "什么", "是否", "能否", "方案", "架构", "原因",
        "how ", "what ", "why ", "which ", "when ", "where ", "compare ", "difference ", "explain ", "guide "
    ];

    [GeneratedRegex(@"(?:[A-Za-z]{1,12}[-_][0-9A-Za-z]{1,24}(?:[-_.][0-9A-Za-z]{1,24})*)|(?:v?\d+(?:\.\d+){1,3})|(?:GB/T\s*\d+)|(?:\b\d{4,}\b)|(?:[a-z]+[A-Z][A-Za-z0-9]*)", RegexOptions.CultureInvariant, 500)]
    private static partial Regex IdentifierTokenRegex();

    public static QueryIntentProfile Classify(string queryText, IReadOnlyList<SearchField>? filters, IReadOnlyList<string> lexicalTokens)
    {
        var text = (queryText ?? string.Empty).Trim();
        int lexicalCount = lexicalTokens.Count;
        bool hasCjk = text.Length > 0 && SearchText.ContainsCjk(text);

        if (IsPathOrFilenameIntent(text, filters, lexicalCount))
        {
            return new QueryIntentProfile(
                QueryIntentKind.PathOrFilename,
                SemanticWeight: 0.70,
                KeywordWeight: 1.80,
                FilenameWeight: 2.40,
                FolderWeight: 1.10,
                MinCoverage: 0.50,
                PhraseBonusWeight: 0.25,
                CoverageBonusWeight: 0.20,
                TitleBonusWeight: 0.35,
                ConsensusBonusWeight: 0.08,
                FrecencyWeight: 0.10,
                RecencyWeight: 0.02,
                RrfK: 30.0);
        }

        bool isSentenceOrQuestion = IsNaturalLanguageIntent(text, lexicalCount, hasCjk);
        if (!isSentenceOrQuestion && IsIdentifierIntent(text))
        {
            return new QueryIntentProfile(
                QueryIntentKind.IdentifierCode,
                SemanticWeight: 0.65,
                KeywordWeight: 2.40,
                FilenameWeight: 2.00,
                FolderWeight: 0.60,
                MinCoverage: 0.60,
                PhraseBonusWeight: 0.42,
                CoverageBonusWeight: 0.25,
                TitleBonusWeight: 0.18,
                ConsensusBonusWeight: 0.08,
                FrecencyWeight: 0.05,
                RecencyWeight: 0.02,
                RrfK: 30.0);
        }

        if (isSentenceOrQuestion)
        {
            return new QueryIntentProfile(
                QueryIntentKind.NaturalLanguageQuestion,
                SemanticWeight: 2.10,
                KeywordWeight: 1.50,
                FilenameWeight: 1.10,
                FolderWeight: 0.45,
                MinCoverage: 0.34,
                PhraseBonusWeight: 0.24,
                CoverageBonusWeight: 0.28,
                TitleBonusWeight: 0.16,
                ConsensusBonusWeight: 0.24,
                FrecencyWeight: 0.10,
                RecencyWeight: 0.04,
                RrfK: 55.0);
        }

        if (lexicalCount <= 1)
        {
            return new QueryIntentProfile(
                QueryIntentKind.ShortKeyword,
                SemanticWeight: 0.90,
                KeywordWeight: 2.00,
                FilenameWeight: 1.80,
                FolderWeight: 0.70,
                MinCoverage: 0.50,
                PhraseBonusWeight: 0.30,
                CoverageBonusWeight: 0.20,
                TitleBonusWeight: 0.26,
                ConsensusBonusWeight: 0.12,
                FrecencyWeight: 0.09,
                RecencyWeight: 0.03,
                RrfK: 45.0);
        }

        return new QueryIntentProfile(
            QueryIntentKind.MultiTermEntity,
            SemanticWeight: 1.35,
            KeywordWeight: 1.90,
            FilenameWeight: 1.50,
            FolderWeight: 0.65,
            MinCoverage: 0.50,
            PhraseBonusWeight: 0.30,
            CoverageBonusWeight: 0.25,
            TitleBonusWeight: 0.24,
            ConsensusBonusWeight: 0.25,
            FrecencyWeight: 0.07,
            RecencyWeight: 0.03,
            RrfK: 50.0);
    }

    private static bool IsPathOrFilenameIntent(string text, IReadOnlyList<SearchField>? filters, int lexicalCount)
    {
        if (text.IndexOfAny(['\\', '/']) >= 0 && !text.Contains("GB/T", StringComparison.OrdinalIgnoreCase))
            return true;

        if (text.Length > 0)
        {
            var ext = Path.GetExtension(text.TrimEnd('"', '\''));
            if (!string.IsNullOrEmpty(ext) && KnownFileExtensions.Contains(ext))
                return true;
        }

        if (filters is { Count: > 0 } && lexicalCount <= 2)
        {
            foreach (var f in filters)
            {
                if (f.Name is "name" or "folder" or "folder1" or "folder2" or "folder3")
                    return true;
            }
        }
        return false;
    }

    private static bool IsNaturalLanguageIntent(string text, int lexicalCount, bool hasCjk)
    {
        if (text.IndexOfAny(['?', '？', '!', '！']) >= 0) return true;
        if (lexicalCount >= 2 || (hasCjk && text.Length >= 6))
        {
            foreach (var cue in QuestionCues)
            {
                if (text.Contains(cue, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        if (lexicalCount >= 5) return true;
        if (hasCjk && !text.Contains(' ') && text.Length >= 12 && lexicalCount >= 3) return true;
        return !hasCjk && lexicalCount >= 4;
    }

    private static bool IsIdentifierIntent(string text)
    {
        if (text.Length == 0) return false;
        if (text.IndexOf('"') >= 0) return true;
        return IdentifierTokenRegex().IsMatch(text);
    }
}

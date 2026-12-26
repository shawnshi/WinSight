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
        ".wps", ".et", ".dps", ".ofd", ".eml", ".epub",
        ".md", ".txt", ".csv", ".tsv", ".json", ".jsonl", ".ndjson", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".log",
        ".cs", ".csproj", ".props", ".targets", ".py", ".ts", ".tsx", ".js", ".jsx", ".go", ".rs", ".cpp", ".h", ".sql", ".xaml",
        ".sh", ".ps1", ".bat", ".cmd", ".java", ".kt", ".swift", ".rb", ".php", ".vue", ".svelte", ".css", ".scss", ".html", ".htm", ".svg",
        ".ipynb", ".onnx", ".sqlite", ".db", ".parquet",
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff",
        ".mp4", ".mov", ".mkv", ".avi", ".mp3", ".wav", ".m4a", ".zip", ".rtf", ".odt"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly string[] QuestionCues =
    [
        "如何", "怎么", "怎样", "为什么", "为何", "区别", "对比", "比较", "哪些", "多少", "什么", "是否", "能否",
        "how ", "what ", "why ", "which ", "when ", "where ", "compare ", "difference ", "explain ", "guide "
    ];

    // Require a digit in hyphenated codes so ordinary compounds (e.g., "Zero-Copy", "Local-First") stay non-identifier,
    // while codes with alphanumeric prefixes (e.g., "WS445-2014", "ICD10-I10", "HIS-2026-041", "ERR-404") match.
    // Exclude standalone 4-digit calendar years (1900..2199) so "2026 预算" is not misclassified as IdentifierCode.
    [GeneratedRegex(@"(?:\b(?=[A-Za-z0-9-]*\d)[A-Za-z]{1,12}\d{0,6}-[0-9A-Za-z]{1,24}(?:[-_.][0-9A-Za-z]{1,24})*\b)|(?:\b[A-Za-z_][A-Za-z0-9_]*_[A-Za-z0-9_]+\b)|(?:\b[A-Z]{2,4}\d{0,2}/[TZ]\s*\d+\b)|(?:\b(?!19\d{2}\b|20\d{2}\b|21\d{2}\b)\d{4,}\b)", RegexOptions.CultureInvariant, 500)]
    private static partial Regex StrongIdentifierTokenRegex();

    [GeneratedRegex(@"\bv?\d+(?:\.\d+){1,3}\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex VersionIdentifierRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(?:[a-z][A-Z]|[0-9][A-Z])[A-Za-z0-9_]*$", RegexOptions.CultureInvariant, 500)]
    private static partial Regex StandaloneCamelCaseRegex();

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
        if (!isSentenceOrQuestion && IsIdentifierIntent(text, lexicalCount, hasCjk))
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

    [GeneratedRegex(@"^(?:[A-Za-z]:[\\/]|\\\\|/|~[\\/])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex ExplicitPathPrefixRegex();

    private static bool IsPathOrFilenameIntent(string text, IReadOnlyList<SearchField>? filters, int lexicalCount)
    {
        if (text.Length > 0)
        {
            // Only treat slashes as paths when matching genuine path syntax (drive letter, UNC, leading slash, or file extension).
            // Domain ratios/pairs such as "DRG/DIP", "HIS/EMR", "C/S", "A/B" stay entity/NL queries and keep reranking enabled.
            if (text.Contains('\\') || ExplicitPathPrefixRegex().IsMatch(text))
                return true;

            var trimmed = text.TrimEnd('"', '\'');
            var ext = Path.GetExtension(trimmed);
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
        if (!hasCjk) return lexicalCount >= 4;
        if (!text.Contains(' ') && text.Length >= 14 && lexicalCount >= 4) return true;
        return lexicalCount >= 8;
    }

    private static bool IsIdentifierIntent(string text, int lexicalCount, bool hasCjk)
    {
        if (text.Length == 0) return false;
        if (text.IndexOf('"') >= 0) return true;
        if (StrongIdentifierTokenRegex().IsMatch(text)) return true;
        if (!(hasCjk && lexicalCount >= 4) && VersionIdentifierRegex().IsMatch(text)) return true;
        return !hasCjk && StandaloneCamelCaseRegex().IsMatch(text);
    }
}

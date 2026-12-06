using System.Text.RegularExpressions;

namespace WinSight.App.Services;

/// <summary>
/// Pulls an inline <c>type:</c> operator out of the query so "预算 type:pdf" filters like the type bar does,
/// and safely balances/cleans incomplete operator quotes during live as-you-type search.
/// </summary>
internal static partial class SearchOperators
{
    [GeneratedRegex(@"(?<![\w:])type:(?<value>[^\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TypeOperator();

    [GeneratedRegex(@"(?:^|\s)([\p{L}0-9]+):""([^""]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex UnterminatedQuoteAtEnd();

    public static (string Query, string? Kind) Parse(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return (query, null);
        // "code:" is a query-mode prefix owned by the backend, not a filter operator.
        if (query.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase)) return (query, null);

        string? kind = null;
        var cleaned = TypeOperator().Replace(query, match =>
        {
            if (IsInsideQuotes(query, match.Index)) return match.Value;
            var mapped = MapKind(match.Groups["value"].Value);
            if (mapped is null) return match.Value;
            kind = mapped;
            return string.Empty;
        });

        cleaned = BalanceTrailingQuote(cleaned);
        return kind is null
            ? (cleaned, null)
            : (Regex.Replace(cleaned, @"\s{2,}", " ").Trim(), kind);
    }

    public static string StripTypeOperators(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return query;
        if (query.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase)) return query;
        var cleaned = TypeOperator().Replace(query, match =>
            !IsInsideQuotes(query, match.Index) && MapKind(match.Groups["value"].Value) is not null ? string.Empty : match.Value);
        return Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
    }

    private static bool IsInsideQuotes(string text, int index)
    {
        bool inside = false;
        for (int i = 0; i < index; i++)
        {
            if (text[i] == '"') inside = !inside;
        }
        return inside;
    }

    private static string BalanceTrailingQuote(string query)
    {
        if (string.IsNullOrEmpty(query) || query.IndexOf('"') < 0) return query;
        int quotes = 0;
        foreach (var c in query) if (c == '"') quotes++;
        // Close a trailing unterminated `key:"partial` while typing so backend DocumentSearchQuery never throws mid-keystroke.
        return (quotes & 1) == 1 && UnterminatedQuoteAtEnd().IsMatch(query) ? query + "\"" : query;
    }

    public static string? MapKind(string value) => value.Trim().ToLowerInvariant() switch
    {
        "doc" or "docx" or "word" or "ppt" or "pptx" or "xls" or "xlsx" or "excel" or "文档" or "演示" or "表格" => "doc",
        "pdf" => "pdf",
        "image" or "img" or "图片" or "图像" => "image",
        "screenshot" or "截图" => "screenshot",
        "video" or "视频" => "video",
        "audio" or "音频" or "录音" => "audio",
        "code" or "代码" => "code",
        "folder" or "folders" or "dir" or "文件夹" or "目录" => "folder",
        _ => null
    };
}

using System.IO;
using System.Text.RegularExpressions;

namespace WinSight.App.Services;

internal sealed record QueryTokenChip(string RawToken, string Key, string Value, string DisplayLabel);

internal sealed record QuerySuggestion(string DisplayText, string ReplacementQuery, string Description);

/// <summary>
/// Pure helper for parsing inline query operators into removable chips, scoping into folders,
/// and generating non-intrusive inline autocomplete suggestions without touching the UI thread.
/// </summary>
internal static partial class QueryTokenHelper
{
    [GeneratedRegex(@"(?:^|\s)(?<raw>(?<key>[\p{L}0-9]+):(?:""(?<quoted>[^""]*)""|(?<plain>[^\s""]+)))", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"^\s*(?<raw>code:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingCodePrefixRegex();

    private static readonly Dictionary<string, (string CanonicalKey, string Label)> OperatorMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["type"] = ("type", "类型"),
        ["folder"] = ("folder", "目录"),
        ["目录"] = ("folder", "目录"),
        ["folder1"] = ("folder1", "一级目录"),
        ["folder2"] = ("folder2", "二级目录"),
        ["folder3"] = ("folder3", "三级目录"),
        ["sheet"] = ("sheet", "工作表"),
        ["工作表"] = ("sheet", "工作表"),
        ["amount"] = ("amount", "金额"),
        ["金额"] = ("amount", "金额"),
        ["date"] = ("date", "日期"),
        ["日期"] = ("date", "日期"),
        ["project"] = ("project", "项目"),
        ["项目"] = ("project", "项目"),
        ["项目编号"] = ("project", "项目"),
        ["项目编码"] = ("project", "项目"),
        ["version"] = ("version", "版本"),
        ["版本"] = ("version", "版本"),
        ["model"] = ("model", "型号"),
        ["型号"] = ("model", "型号"),
        ["cell"] = ("cell", "单元格"),
        ["单元格"] = ("cell", "单元格"),
        ["name"] = ("name", "文件名"),
        ["文件名"] = ("name", "文件名"),
        ["ext"] = ("ext", "扩展名")
    };

    private static readonly (string Value, string Label)[] TypeSuggestions =
    [
        ("pdf", "PDF 文档"),
        ("doc", "Office / 文档 / 表格 / 演示"),
        ("folder", "文件夹"),
        ("image", "图片"),
        ("screenshot", "屏幕截图"),
        ("code", "代码文件")
    ];

    private static readonly (string Token, string Description)[] OperatorCompletions =
    [
        ("type:", "限定文件类型 (pdf / doc / folder / image)"),
        ("folder1:", "限定一级根目录名称"),
        ("folder:", "限定路径包含目录名"),
        ("sheet:", "限定 Excel 工作表名"),
        ("amount:", "精确匹配金额数值"),
        ("date:", "按日期前缀筛选"),
        ("code: ", "切换代码检索模式"),
        ("project:", "按项目编号筛选"),
        ("version:", "按版本号筛选")
    ];

    public static IReadOnlyList<QueryTokenChip> ExtractTokens(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return [];

        var chips = new List<QueryTokenChip>();
        int scanStart = 0;

        var codeMatch = LeadingCodePrefixRegex().Match(rawQuery);
        if (codeMatch.Success)
        {
            var rawCode = codeMatch.Groups["raw"].Value;
            chips.Add(new QueryTokenChip(rawCode, "code", string.Empty, "代码模式"));
            scanStart = codeMatch.Index + codeMatch.Length;
        }

        foreach (Match match in TokenRegex().Matches(rawQuery, scanStart))
        {
            var key = match.Groups["key"].Value;
            if (!OperatorMap.TryGetValue(key, out var meta)) continue;

            var value = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value
                : match.Groups["plain"].Value;
            if (string.IsNullOrWhiteSpace(value)) continue;

            var displayVal = meta.CanonicalKey == "type" ? FormatTypeValueLabel(value) : value;
            chips.Add(new QueryTokenChip(
                match.Groups["raw"].Value,
                meta.CanonicalKey,
                value,
                $"{meta.Label}: {displayVal}"));
        }

        return chips;
    }

    public static string RemoveToken(string? rawQuery, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawQuery) || string.IsNullOrEmpty(rawToken))
            return rawQuery?.Trim() ?? string.Empty;

        int idx = rawQuery.IndexOf(rawToken, StringComparison.Ordinal);
        if (idx < 0)
            idx = rawQuery.IndexOf(rawToken, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return CollapseWhitespace(rawQuery);

        var updated = string.Concat(rawQuery.AsSpan(0, idx), " ", rawQuery.AsSpan(idx + rawToken.Length));
        return CollapseWhitespace(updated);
    }

    public static string UpsertOperator(string? rawQuery, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            return rawQuery ?? string.Empty;

        var trimmedValue = value.Trim();
        var formattedValue = trimmedValue.Any(char.IsWhiteSpace) ? $"\"{trimmedValue}\"" : trimmedValue;
        var tokenText = $"{key}:{formattedValue}";

        var canonicalTarget = OperatorMap.TryGetValue(key, out var targetMeta)
            ? targetMeta.CanonicalKey
            : key.ToLowerInvariant();

        string baseQuery = rawQuery ?? string.Empty;
        var existing = ExtractTokens(baseQuery).Where(c => string.Equals(c.Key, canonicalTarget, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var chip in existing)
            baseQuery = RemoveToken(baseQuery, chip.RawToken);

        return string.IsNullOrWhiteSpace(baseQuery)
            ? tokenText
            : $"{baseQuery.Trim()} {tokenText}";
    }

    public static string BuildFolderScopeQuery(string? rawQuery, string folderPath)
    {
        var trimmed = (folderPath ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(leaf)) leaf = trimmed;
        if (string.IsNullOrWhiteSpace(leaf)) return rawQuery ?? string.Empty;
        return UpsertOperator(rawQuery, "folder", leaf);
    }

    public static IReadOnlyList<QuerySuggestion> GetSuggestions(string? rawQuery, IReadOnlyList<string>? topLevelFolders)
    {
        if (string.IsNullOrEmpty(rawQuery) || char.IsWhiteSpace(rawQuery[^1]))
            return [];

        int lastSpace = rawQuery.LastIndexOfAny([' ', '\t', '\r', '\n']);
        string prefix = lastSpace >= 0 ? rawQuery[..(lastSpace + 1)] : string.Empty;
        string tail = lastSpace >= 0 ? rawQuery[(lastSpace + 1)..] : rawQuery;
        if (string.IsNullOrEmpty(tail)) return [];

        int colonIdx = tail.IndexOf(':');
        if (colonIdx > 0)
        {
            string opKey = tail[..colonIdx].ToLowerInvariant();
            string partialVal = tail[(colonIdx + 1)..].TrimStart('"');

            if (opKey == "type")
            {
                var list = new List<QuerySuggestion>();
                foreach (var (val, desc) in TypeSuggestions)
                {
                    if (string.Equals(val, partialVal, StringComparison.OrdinalIgnoreCase))
                        return [];
                    if (string.IsNullOrEmpty(partialVal) || val.StartsWith(partialVal, StringComparison.OrdinalIgnoreCase))
                        list.Add(new QuerySuggestion($"type:{val}", $"{prefix}type:{val} ", desc));
                }
                return list;
            }

            if (opKey is "folder1" or "folder" or "目录" && topLevelFolders is { Count: > 0 })
            {
                var list = new List<QuerySuggestion>();
                foreach (var folder in topLevelFolders)
                {
                    if (string.IsNullOrWhiteSpace(folder)) continue;
                    if (string.Equals(folder, partialVal, StringComparison.OrdinalIgnoreCase))
                        return [];
                    if (string.IsNullOrEmpty(partialVal) || folder.Contains(partialVal, StringComparison.OrdinalIgnoreCase))
                    {
                        var formatted = folder.Any(char.IsWhiteSpace) ? $"\"{folder}\"" : folder;
                        list.Add(new QuerySuggestion($"{opKey}:{folder}", $"{prefix}{opKey}:{formatted} ", $"目录筛选：{folder}"));
                        if (list.Count >= 6) break;
                    }
                }
                return list;
            }

            if (opKey is "date" or "日期")
            {
                var now = DateTime.Now;
                string[] candidates =
                [
                    now.ToString("yyyy"),
                    now.ToString("yyyy-MM"),
                    now.AddYears(-1).ToString("yyyy")
                ];
                var list = new List<QuerySuggestion>();
                foreach (var c in candidates)
                {
                    if (string.Equals(c, partialVal, StringComparison.OrdinalIgnoreCase))
                        return [];
                    if (string.IsNullOrEmpty(partialVal) || c.StartsWith(partialVal, StringComparison.OrdinalIgnoreCase))
                        list.Add(new QuerySuggestion($"{opKey}:{c}", $"{prefix}{opKey}:{c} ", $"按 {c} 筛选"));
                }
                return list;
            }

            return [];
        }

        if (tail.Length >= 2)
        {
            var list = new List<QuerySuggestion>();
            foreach (var (token, desc) in OperatorCompletions)
            {
                if (token.StartsWith(tail, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new QuerySuggestion(token.TrimEnd(), prefix + token, desc));
                    if (list.Count >= 5) break;
                }
            }
            return list;
        }

        return [];
    }

    private static string FormatTypeValueLabel(string val) => val.Trim().ToLowerInvariant() switch
    {
        "pdf" => "PDF",
        "doc" or "docx" or "word" or "ppt" or "pptx" or "xls" or "xlsx" or "excel" => "文档/表格",
        "folder" or "folders" or "dir" => "文件夹",
        "image" or "img" => "图片",
        "screenshot" => "截图",
        "code" => "代码",
        "audio" => "音频",
        "video" => "视频",
        _ => val
    };

    private static string CollapseWhitespace(string text) =>
        Regex.Replace(text, @"\s{2,}", " ").Trim();
}

using System.Text;

namespace WinSight.App.Services;

internal sealed record ParsedSpreadsheetTable(
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows);

internal static class SpreadsheetExcerptParser
{
    public static bool IsSpreadsheetPath(string? path, string? sourceLocationType)
    {
        if (string.Equals(sourceLocationType, "sheet", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xls", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".csv", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParse(string? excerpt, out ParsedSpreadsheetTable? table)
    {
        table = null;
        if (string.IsNullOrWhiteSpace(excerpt)) return false;

        var rawLines = excerpt
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Take(25)
            .ToArray();
        if (rawLines.Length == 0) return false;

        var headers = new List<string>();
        var headerIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var parsedRowMaps = new List<Dictionary<int, string>>(rawLines.Length);
        int maxColumnsSeen = 0;

        foreach (var line in rawLines)
        {
            string[] parts;
            if (line.Contains(" | ", StringComparison.Ordinal))
                parts = line.Split(" | ", StringSplitOptions.None);
            else if (line.Contains('\t'))
                parts = line.Split('\t', StringSplitOptions.None);
            else
                continue;

            if (parts.Length < 2) continue;
            maxColumnsSeen = Math.Max(maxColumnsSeen, parts.Length);

            var rowMap = new Dictionary<int, string>();
            for (int colIdx = 0; colIdx < parts.Length; colIdx++)
            {
                var segment = parts[colIdx].Trim();
                int colon = segment.IndexOf(": ", StringComparison.Ordinal);
                string header;
                string value;
                if (colon > 0 && colon <= 48)
                {
                    header = segment[..colon].Trim();
                    value = segment[(colon + 2)..].Trim();
                    if (string.IsNullOrEmpty(header))
                        header = ColumnLetter(colIdx + 1);
                }
                else
                {
                    header = ColumnLetter(colIdx + 1);
                    value = segment;
                }

                if (!headerIndex.TryGetValue(header, out int idx))
                {
                    idx = headers.Count;
                    headers.Add(header);
                    headerIndex[header] = idx;
                }
                else if (rowMap.ContainsKey(idx))
                {
                    // Disambiguate duplicate column headers within the same row
                    string unique = $"{header} ({colIdx + 1})";
                    if (!headerIndex.TryGetValue(unique, out idx))
                    {
                        idx = headers.Count;
                        headers.Add(unique);
                        headerIndex[unique] = idx;
                    }
                }
                rowMap[idx] = value;
            }

            if (rowMap.Count > 0)
                parsedRowMaps.Add(rowMap);
        }

        if (maxColumnsSeen < 2 || headers.Count < 2 || parsedRowMaps.Count == 0)
            return false;

        // Bound maximum rendered columns for UI responsiveness
        int colCount = Math.Min(headers.Count, 24);
        var finalHeaders = headers.Take(colCount).ToArray();
        var finalRows = new List<IReadOnlyList<string>>(parsedRowMaps.Count);
        foreach (var map in parsedRowMaps)
        {
            var row = new string[colCount];
            for (int c = 0; c < colCount; c++)
                row[c] = map.TryGetValue(c, out var val) ? val : string.Empty;
            finalRows.Add(row);
        }

        table = new ParsedSpreadsheetTable(finalHeaders, finalRows);
        return true;
    }

    public static string FormatAsTsv(ParsedSpreadsheetTable table)
    {
        static string CleanTsv(string s) => (s ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        var sb = new StringBuilder();
        sb.AppendLine(string.Join('\t', table.Headers.Select(CleanTsv)));
        foreach (var row in table.Rows)
            sb.AppendLine(string.Join('\t', row.Select(CleanTsv)));
        return sb.ToString().TrimEnd();
    }

    public static string FormatAsMarkdown(ParsedSpreadsheetTable table)
    {
        static string CleanMd(string s) => (s ?? string.Empty).Replace("|", "\\|").Replace('\r', ' ').Replace('\n', ' ');
        var sb = new StringBuilder();
        sb.Append("| ").Append(string.Join(" | ", table.Headers.Select(CleanMd))).AppendLine(" |");
        sb.Append("| ").Append(string.Join(" | ", table.Headers.Select(_ => "---"))).AppendLine(" |");
        foreach (var row in table.Rows)
            sb.Append("| ").Append(string.Join(" | ", row.Select(CleanMd))).AppendLine(" |");
        return sb.ToString().TrimEnd();
    }

    private static string ColumnLetter(int oneBased)
    {
        var result = string.Empty;
        int n = oneBased;
        while (n > 0)
        {
            n--;
            result = (char)('A' + n % 26) + result;
            n /= 26;
        }
        return result;
    }
}

using System.IO;
using System.Text;
using WinSight.Core;

namespace WinSight.App.Services;

public sealed record FailedFileItem(
    string Path,
    string FileName,
    string DirectoryPath,
    string Kind,
    string SizeDisplay,
    string Detail,
    string CategoryKey,
    string CategoryLabel);

public sealed record FailedCategorySummary(string Key, string Label, int Count)
{
    public string PillLabel => $"{Label} ({Count})";
}

/// <summary>
/// Pure classifier and RFC-4180 CSV exporter for failed-file diagnostic triage.
/// </summary>
internal static class FailedFileDiagnosticsHelper
{
    public static (string Key, string Label) Categorize(string? detail, string? path)
    {
        var lower = (detail ?? string.Empty).ToLowerInvariant();
        var ext = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path).ToLowerInvariant();

        if (lower.Contains("codec") || lower.Contains("wic") || lower.Contains("wmf") || lower.Contains("emf")
            || lower.Contains("heic") || lower.Contains("webp") || lower.Contains("unsupported image") || lower.Contains("decode"))
            return ("codec", "缺少编解码器 / 特殊格式");

        if (lower.Contains("mismatch") || lower.Contains("signature") || lower.Contains("magic")
            || lower.Contains("wrong extension") || lower.Contains("header"))
            return ("mismatch", "扩展名与内容不符");

        if (lower.Contains("corrupt") || lower.Contains("truncat") || lower.Contains("end of central directory")
            || lower.Contains("invalid zip") || lower.Contains("malformed") || lower.Contains("unexpected end")
            || lower.Contains("eof") || lower.Contains("crc") || lower.Contains("broken")
            || lower.Contains("damage") || lower.Contains("invalid pdf") || lower.Contains("xml"))
            return ("corrupted", "文件截断或损坏");

        if (lower.Contains("access") || lower.Contains("denied") || lower.Contains("sharing violation")
            || lower.Contains("in use") || lower.Contains("locked") || lower.Contains("not found")
            || lower.Contains("cloud") || lower.Contains("onedrive") || lower.Contains("offline"))
            return ("access", "权限不足或文件锁定");

        if (ext is ".wmf" or ".emf" or ".heic" or ".psd" or ".eps")
            return ("codec", "缺少编解码器 / 特殊格式");

        return ("other", "其他解析异常");
    }

    public static (IReadOnlyList<FailedFileItem> Items, IReadOnlyList<FailedCategorySummary> Categories) Classify(IReadOnlyList<FailedFileRecord> records)
    {
        if (records is null || records.Count == 0)
            return (Array.Empty<FailedFileItem>(), new FailedCategorySummary[] { new("all", "全部异常", 0) });

        var items = new List<FailedFileItem>(records.Count);
        var buckets = new Dictionary<string, (string Label, int Count)>(StringComparer.Ordinal);

        foreach (var rec in records)
        {
            var (catKey, catLabel) = Categorize(rec.Detail, rec.Path);
            var trimmed = rec.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fileName = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(fileName)) fileName = rec.Path;
            var dir = Path.GetDirectoryName(trimmed) ?? string.Empty;
            var detail = string.IsNullOrWhiteSpace(rec.Detail) ? "未提供具体错误摘要" : rec.Detail.Trim();

            items.Add(new FailedFileItem(
                rec.Path,
                fileName,
                dir,
                rec.Kind,
                FormatSize(rec.Size),
                detail,
                catKey,
                catLabel));

            buckets[catKey] = buckets.TryGetValue(catKey, out var cur)
                ? (catLabel, cur.Count + 1)
                : (catLabel, 1);
        }

        var categories = new List<FailedCategorySummary>(buckets.Count + 1)
        {
            new("all", "全部异常", items.Count)
        };
        categories.AddRange(buckets
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new FailedCategorySummary(kv.Key, kv.Value.Label, kv.Value.Count)));

        return (items, categories);
    }

    public static string FormatCsv(IEnumerable<FailedFileItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Category,FileName,Size,Path,Detail");
        foreach (var item in items)
        {
            sb.Append(CsvField(item.CategoryLabel)).Append(',')
              .Append(CsvField(item.FileName)).Append(',')
              .Append(CsvField(item.SizeDisplay)).Append(',')
              .Append(CsvField(item.Path)).Append(',')
              .AppendLine(CsvField(item.Detail));
        }
        return sb.ToString();
    }

    private static string CsvField(string? value)
    {
        var s = value ?? string.Empty;
        if (s.IndexOfAny([',', '"', '\r', '\n']) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F1} MB",
        >= 1024 => $"{bytes / 1024.0:F0} KB",
        >= 0 => $"{bytes} B",
        _ => "—"
    };
}

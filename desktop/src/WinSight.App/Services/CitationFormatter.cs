using System.IO;

namespace WinSight.App.Services;

/// <summary>
/// Pure citation and path directory helpers shared across QuickSearchWindow, SearchPage,
/// and DesktopPolicy unit tests.
/// </summary>
internal static class CitationFormatter
{
    public static string FormatCitation(string fileName, string? locationDisplay, string? excerpt, string fullPath)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(fullPath) : fileName.Trim();
        var locPart = string.IsNullOrWhiteSpace(locationDisplay) ? string.Empty : $"（{locationDisplay.Trim()}）";

        if (!string.IsNullOrWhiteSpace(excerpt))
        {
            var lines = excerpt
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .Select(l => $"> {l}");

            var quoteBody = string.Join(Environment.NewLine, lines);
            if (!string.IsNullOrEmpty(quoteBody))
                return $"{quoteBody}{Environment.NewLine}——《{safeName}》{locPart}{Environment.NewLine}路径：{fullPath}";
        }

        return $"《{safeName}》{locPart}{Environment.NewLine}路径：{fullPath}";
    }

    public static string? ResolveTargetDirectory(string? path, bool isFolder)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return isFolder ? path : Path.GetDirectoryName(path);
    }
}

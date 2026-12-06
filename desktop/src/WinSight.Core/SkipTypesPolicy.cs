namespace WinSight.Core;

/// <summary>
/// Normalizes, validates, and matches excluded document/media file extensions (<see cref="AppSettings.SkipTypes"/>).
/// </summary>
public static class SkipTypesPolicy
{
    private const int MaxExtensionLength = 64;
    private static readonly char[] Separators = [',', ';', '，', '、', '；', ' ', '\t', '\r', '\n'];
    private static readonly char[] InvalidExtensionChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|', '\0'];

    public static bool IsValidExtension(string? ext)
    {
        if (string.IsNullOrEmpty(ext) || ext.Length > MaxExtensionLength)
            return false;
        if (ext.IndexOfAny(InvalidExtensionChars) >= 0)
            return false;
        foreach (var ch in ext)
        {
            if (char.IsWhiteSpace(ch))
                return false;
        }
        return true;
    }

    public static IReadOnlyList<string> ParseExtensions(IEnumerable<string>? rawValues)
    {
        if (rawValues is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            foreach (var token in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
            {
                var normalized = token.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (!IsValidExtension(normalized))
                    continue;
                if (seen.Add(normalized))
                    result.Add(normalized);
            }
        }
        return result;
    }

    public static IReadOnlyList<string> ParseDisplayExtensions(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return [];
        var parsed = ParseExtensions([rawInput]);
        if (parsed.Count == 0)
            return [];
        var display = new string[parsed.Count];
        for (int i = 0; i < parsed.Count; i++)
            display[i] = "." + parsed[i];
        return display;
    }

    public static HashSet<string> ToExtensionSet(IEnumerable<string>? rawValues) =>
        new(ParseExtensions(rawValues), StringComparer.OrdinalIgnoreCase);

    public static string ExtractExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        var stripped = StripNtfsStream(path);
        var fileName = TrimTrailingDotsAndSpaces(Path.GetFileName(stripped));
        return Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
    }

    public static bool IsDeviceOrExtendedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        static bool HasPrefix(string s) =>
            s.StartsWith(@"\\?\", StringComparison.Ordinal)
            || s.StartsWith(@"\\.\", StringComparison.Ordinal)
            || s.StartsWith(@"\??\", StringComparison.Ordinal);

        if (HasPrefix(path)) return true;
        var slashNorm = path.Replace('/', '\\');
        if (HasPrefix(slashNorm)) return true;
        try
        {
            var full = Path.GetFullPath(path);
            if (HasPrefix(full)) return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
        return false;
    }

    public static string StripNtfsStream(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        int lastSep = path.LastIndexOfAny(['\\', '/']);
        int searchStart = Math.Max(lastSep + 1, 2);
        if (searchStart >= path.Length) return path;
        int colon = path.IndexOf(':', searchStart);
        return colon >= 0 ? path[..colon] : path;
    }

    public static string TrimTrailingDotsAndSpaces(string segment) =>
        string.IsNullOrEmpty(segment) ? segment : segment.TrimEnd('.', ' ');

    public static bool MatchesPath(string? path, IEnumerable<string>? rawSkipTypes)
    {
        if (rawSkipTypes is null)
            return false;
        var ext = ExtractExtension(path);
        if (ext.Length == 0)
            return false;
        return ToExtensionSet(rawSkipTypes).Contains(ext);
    }

    public static bool MatchesPath(string? path, IReadOnlySet<string> normalizedSkipExtensions)
    {
        if (normalizedSkipExtensions is null || normalizedSkipExtensions.Count == 0)
            return false;
        var ext = ExtractExtension(path);
        return ext.Length > 0 && normalizedSkipExtensions.Contains(ext);
    }
}

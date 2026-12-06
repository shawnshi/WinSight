namespace WinSight.Core;

public static class PathAuthorization
{
    public static string Canonical(string value) =>
        Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static bool IsDeviceOrExtendedPath(string? path) =>
        SkipTypesPolicy.IsDeviceOrExtendedPath(path);

    public static string StripNtfsStream(string path) =>
        SkipTypesPolicy.StripNtfsStream(path);

    public static string TrimTrailingDotsAndSpaces(string segment) =>
        SkipTypesPolicy.TrimTrailingDotsAndSpaces(segment);

    public static bool Within(string target, string root) =>
        target.Equals(root, StringComparison.OrdinalIgnoreCase)
        || (target.Length > root.Length && target.StartsWith(root, StringComparison.OrdinalIgnoreCase) && target[root.Length] is '\\' or '/');

    public static bool PathsEqual(string left, string right) =>
        Canonical(left).Equals(Canonical(right), StringComparison.OrdinalIgnoreCase);

    public static bool IsUnder(string path, string root) =>
        Within(Canonical(path), Canonical(root));

    public static bool MatchesScope(string canonicalTarget, IReadOnlyList<string>? roots, IReadOnlyList<string>? skipped)
    {
        if (roots is null || roots.Count == 0) return false;
        string[] canonSkips = skipped is { Count: > 0 }
            ? skipped.Where(s => !string.IsNullOrWhiteSpace(s)).Select(Canonical).ToArray()
            : [];
        foreach (var rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            var root = Canonical(rawRoot);
            if (!Within(canonicalTarget, root)) continue;
            bool isSkipped = false;
            foreach (var skip in canonSkips)
            {
                if (Within(skip, root) && !skip.Equals(root, StringComparison.OrdinalIgnoreCase) && Within(canonicalTarget, skip))
                {
                    isSkipped = true;
                    break;
                }
            }
            if (!isSkipped) return true;
        }
        return false;
    }
}

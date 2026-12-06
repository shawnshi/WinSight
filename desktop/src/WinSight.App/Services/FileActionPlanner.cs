using WinSight.Core;

namespace WinSight.App.Services;

public enum ActionPlanType
{
    None,
    ShellExecute,
    LaunchProcess,
    RevealInExplorer,
    CopyClipboard
}

public sealed record ActionPlan(
    bool IsAuthorized,
    string? DenialReason,
    ActionPlanType ActionType,
    string Executable,
    IReadOnlyList<string> Arguments,
    bool UseShellExecute,
    string? NoticeMessage);

public static class FileActionPlanner
{
    private static readonly HashSet<string> AllowedDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".txt", ".text", ".md", ".markdown", ".rtf", ".doc", ".dot", ".docx",
        ".xls", ".xlt", ".xlsx", ".ppt", ".pot", ".pps", ".pptx", ".odt", ".ods", ".odp",
        ".wps", ".et", ".dps", ".csv", ".tsv", ".json", ".xml", ".html", ".htm", ".log"
    };

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".bmp", ".tif", ".tiff",
        ".webp", ".heic", ".heif", ".avif", ".psd", ".tga", ".pnm", ".ppm", ".pgm",
        ".cr2", ".nef", ".arw", ".dng", ".raf", ".orf", ".rw2"
    };

    private static readonly HashSet<string> AllowedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".wave", ".m4a", ".m4b", ".flac", ".ogg", ".oga", ".opus",
        ".aac", ".aiff", ".aif", ".wma", ".amr", ".caf", ".mka",
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".flv",
        ".3gp", ".3g2", ".mpg", ".mpeg", ".m2v", ".ogv", ".mxf", ".m2ts"
    };

    private static readonly HashSet<string> BlockedExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".scr", ".msi", ".reg", ".dll", ".sys", ".hta", ".lnk",
        ".url", ".website", ".appref-ms", ".pif", ".gadget", ".cpl", ".msc", ".jar"
    };

    public static bool IsSameOrChildOf(string candidate, string parent)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(parent))
            return false;

        string normCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(normCandidate, normParent, StringComparison.OrdinalIgnoreCase))
            return true;

        string prefix = normParent + Path.DirectorySeparatorChar;
        return normCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAuthorizedByRoots(
        string path,
        IReadOnlyList<string> chosenRoots,
        IReadOnlyList<string> domainSkips)
    {
        foreach (var root in chosenRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                continue;

            if (IsSameOrChildOf(path, root))
            {
                // NM-UI-06: Root contains the file. A skip excludes the file under this root
                // ONLY if the skip is strictly located inside this chosen root.
                bool excludedInThisRoot = domainSkips.Any(skip =>
                    !string.IsNullOrWhiteSpace(skip) &&
                    Path.IsPathFullyQualified(skip) &&
                    !PathAuthorization.IsDeviceOrExtendedPath(skip) &&
                    IsSameOrChildOf(skip, root) &&
                    !IsSameOrChildOf(root, skip) &&
                    IsSameOrChildOf(path, skip));

                if (!excludedInThisRoot)
                {
                    // This chosen root authorizes the file (nested chosen roots override ancestor skips)
                    return true;
                }
            }
        }

        return false;
    }

    public static (bool Allowed, string? Reason) CheckAuthorization(
        string path,
        string kind,
        AppSettings settings,
        string? dataDir = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return (false, "Path must be non-empty and absolute.");

        if (PathAuthorization.IsDeviceOrExtendedPath(path))
            return (false, "Device paths are not permitted.");

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(PathAuthorization.StripNtfsStream(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (false, "Path is invalid.");
        }
        if (PathAuthorization.IsDeviceOrExtendedPath(normalizedPath))
            return (false, "Device paths are not permitted.");

        // NM-UI-06: Data directory and internal index folder are hard-excluded and cannot be overridden
        if (!string.IsNullOrEmpty(dataDir) && IsSameOrChildOf(normalizedPath, dataDir))
            return (false, "Access to internal preview data directory is prohibited.");

        if (!string.IsNullOrEmpty(settings.IndexDirectory) && IsSameOrChildOf(normalizedPath, settings.IndexDirectory))
            return (false, "Access to internal index directory is prohibited.");

        bool isCode = string.Equals(kind, "code", StringComparison.OrdinalIgnoreCase);

        bool isFolder = string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase);

        if (isCode)
        {
            // Code roots authorization evaluated per chosen root
            if (!IsAuthorizedByRoots(normalizedPath, settings.CodeFolders, settings.CodeSkipped))
                return (false, "File is not under any authorized code folder, or is within an excluded subfolder.");

            return (true, null);
        }
        else if (isFolder)
        {
            if (!IsAuthorizedByRoots(normalizedPath, settings.Folders, settings.Skipped))
                return (false, "Folder is not under any authorized document folder, or is within an excluded subfolder.");

            return (true, null);
        }
        else
        {
            // Document / media roots authorization evaluated per chosen root
            if (!IsAuthorizedByRoots(normalizedPath, settings.Folders, settings.Skipped))
                return (false, "File is not under any authorized document folder, or is within an excluded subfolder.");

            var ext = Path.GetExtension(PathAuthorization.TrimTrailingDotsAndSpaces(Path.GetFileName(normalizedPath)));
            if (SkipTypesPolicy.MatchesPath(path, settings.SkipTypes))
                return (false, $"File extension '{ext}' is excluded by skip types setting.");

            return (true, null);
        }
    }

    public static ActionPlan PlanOpen(
        string path,
        string kind,
        double? location,
        AppSettings settings,
        string? dataDir = null)
    {
        var (allowed, reason) = CheckAuthorization(path, kind, settings, dataDir);
        if (!allowed)
        {
            return new ActionPlan(
                IsAuthorized: false,
                DenialReason: reason,
                ActionType: ActionPlanType.None,
                Executable: string.Empty,
                Arguments: [],
                UseShellExecute: false,
                NoticeMessage: null);
        }

        var ext = Path.GetExtension(PathAuthorization.TrimTrailingDotsAndSpaces(Path.GetFileName(PathAuthorization.StripNtfsStream(path))));
        if (BlockedExecutableExtensions.Contains(ext))
        {
            return new ActionPlan(
                IsAuthorized: false,
                DenialReason: $"Direct execution of '{ext}' files is blocked for security.",
                ActionType: ActionPlanType.None,
                Executable: string.Empty,
                Arguments: [],
                UseShellExecute: false,
                NoticeMessage: null);
        }

        if (string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(path))
            {
                return new ActionPlan(
                    IsAuthorized: false,
                    DenialReason: "Target is a file, not a folder.",
                    ActionType: ActionPlanType.None,
                    Executable: string.Empty,
                    Arguments: [],
                    UseShellExecute: false,
                    NoticeMessage: null);
            }
            return new ActionPlan(
                IsAuthorized: true,
                DenialReason: null,
                ActionType: ActionPlanType.ShellExecute,
                Executable: path,
                Arguments: [],
                UseShellExecute: true,
                NoticeMessage: null);
        }

        bool isCode = string.Equals(kind, "code", StringComparison.OrdinalIgnoreCase);

        if (isCode)
        {
            // NM-UI-07 & NM-UI-10: Code files use explicit text editor with ArgumentList
            int line = location.HasValue && double.IsFinite(location.Value) && location.Value >= 1
                ? (int)Math.Clamp(location.Value, 1, 10_000_000)
                : 1;
            string editor = settings.CodeEditor ?? "default";

            if (string.Equals(editor, "vscode", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(editor, "code", StringComparison.OrdinalIgnoreCase))
            {
                return new ActionPlan(
                    IsAuthorized: true,
                    DenialReason: null,
                    ActionType: ActionPlanType.LaunchProcess,
                    Executable: "code",
                    Arguments: new string[] { "-g", $"{path}:{line}" },
                    UseShellExecute: false,
                    NoticeMessage: $"Opening in VS Code at line {line}.");
            }
            if (string.Equals(editor, "cursor", StringComparison.OrdinalIgnoreCase))
            {
                return new ActionPlan(
                    IsAuthorized: true,
                    DenialReason: null,
                    ActionType: ActionPlanType.LaunchProcess,
                    Executable: "cursor",
                    Arguments: new string[] { "-g", $"{path}:{line}" },
                    UseShellExecute: false,
                    NoticeMessage: $"Opening in Cursor at line {line}.");
            }
            if (string.Equals(editor, "windsurf", StringComparison.OrdinalIgnoreCase))
            {
                return new ActionPlan(
                    IsAuthorized: true,
                    DenialReason: null,
                    ActionType: ActionPlanType.LaunchProcess,
                    Executable: "windsurf",
                    Arguments: new string[] { "-g", $"{path}:{line}" },
                    UseShellExecute: false,
                    NoticeMessage: $"Opening in Windsurf at line {line}.");
            }
            if (string.Equals(editor, "notepad++", StringComparison.OrdinalIgnoreCase))
            {
                return new ActionPlan(
                    IsAuthorized: true,
                    DenialReason: null,
                    ActionType: ActionPlanType.LaunchProcess,
                    Executable: "notepad++.exe",
                    Arguments: new string[] { $"-n{line}", path },
                    UseShellExecute: false,
                    NoticeMessage: $"Opening in Notepad++ at line {line}.");
            }
            if (string.Equals(editor, "sublime", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(editor, "subl", StringComparison.OrdinalIgnoreCase))
            {
                return new ActionPlan(
                    IsAuthorized: true,
                    DenialReason: null,
                    ActionType: ActionPlanType.LaunchProcess,
                    Executable: "subl",
                    Arguments: new string[] { $"{path}:{line}" },
                    UseShellExecute: false,
                    NoticeMessage: $"Opening in Sublime Text at line {line}.");
            }

            // Default system notepad / text editor
            return new ActionPlan(
                IsAuthorized: true,
                DenialReason: null,
                ActionType: ActionPlanType.LaunchProcess,
                Executable: "notepad.exe",
                Arguments: new string[] { path },
                UseShellExecute: false,
                NoticeMessage: line > 1
                    ? $"Opened in default editor. (Note: line {line} navigation not supported by notepad; line locator displayed for reference.)"
                    : "Opened in default text editor.");
        }

        // Document or Media file: Check allowlist
        bool isAllowedDoc = AllowedDocumentExtensions.Contains(ext);
        bool isAllowedImg = AllowedImageExtensions.Contains(ext);
        bool isAllowedMedia = AllowedMediaExtensions.Contains(ext);

        if (!isAllowedDoc && !isAllowedImg && !isAllowedMedia)
        {
            return new ActionPlan(
                IsAuthorized: false,
                DenialReason: $"File extension '{ext}' is not in the recognized document or media allowlist.",
                ActionType: ActionPlanType.None,
                Executable: string.Empty,
                Arguments: [],
                UseShellExecute: false,
                NoticeMessage: null);
        }

        // NM-UI-10: Location annotation for PDF / media
        string? notice = null;
        if (location.HasValue && double.IsFinite(location.Value))
        {
            if (string.Equals(kind, "pdf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                int page = (int)Math.Clamp(location.Value, 1, 1_000_000);
                notice = $"Opened PDF. (Note: automatic navigation to Page {page} not supported by default Windows viewer; page locator displayed for reference.)";
            }
            else if (string.Equals(kind, "video", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "audio", StringComparison.OrdinalIgnoreCase))
            {
                double secs = Math.Clamp(location.Value, 0, TimeSpan.FromDays(7).TotalSeconds);
                var ts = TimeSpan.FromSeconds(secs);
                string timeStr = ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
                notice = $"Opened media. (Note: automatic seek to {timeStr} not supported by default Windows player; time locator displayed for reference.)";
            }
        }

        return new ActionPlan(
            IsAuthorized: true,
            DenialReason: null,
            ActionType: ActionPlanType.ShellExecute,
            Executable: path,
            Arguments: [],
            UseShellExecute: true,
            NoticeMessage: notice);
    }

    public static ActionPlan PlanReveal(
        string path,
        string kind,
        AppSettings settings,
        string? dataDir = null)
    {
        var (allowed, reason) = CheckAuthorization(path, kind, settings, dataDir);
        if (!allowed)
        {
            return new ActionPlan(
                IsAuthorized: false,
                DenialReason: reason,
                ActionType: ActionPlanType.None,
                Executable: string.Empty,
                Arguments: [],
                UseShellExecute: false,
                NoticeMessage: null);
        }

        return new ActionPlan(
            IsAuthorized: true,
            DenialReason: null,
            ActionType: ActionPlanType.RevealInExplorer,
            Executable: "explorer.exe",
            Arguments: new string[] { $"/select,\"{path}\"" },
            UseShellExecute: false,
            NoticeMessage: null);
    }

    public static ActionPlan PlanCopy(
        string path,
        string kind,
        AppSettings settings,
        string? dataDir = null)
    {
        var (allowed, reason) = CheckAuthorization(path, kind, settings, dataDir);
        if (!allowed)
        {
            return new ActionPlan(
                IsAuthorized: false,
                DenialReason: reason,
                ActionType: ActionPlanType.None,
                Executable: string.Empty,
                Arguments: [],
                UseShellExecute: false,
                NoticeMessage: null);
        }

        return new ActionPlan(
            IsAuthorized: true,
            DenialReason: null,
            ActionType: ActionPlanType.CopyClipboard,
            Executable: string.Empty,
            Arguments: new string[] { path },
            UseShellExecute: false,
            NoticeMessage: "File path copied to clipboard.");
    }
}

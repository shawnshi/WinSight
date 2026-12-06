namespace WinSight.App.Services;

public static class CommandLineParser
{
    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinSight",
        "NativePreview");

    public static bool TryParse(
        string[] args,
        out string dataDir,
        out bool isSmokeTest,
        out bool isToggle,
        out string? errorMessage) => TryParse(args, out dataDir, out isSmokeTest, out isToggle, out _, out errorMessage);

    /// <param name="isAutostart">Set by the login item: start in the tray without showing the window.</param>
    public static bool TryParse(
        string[] args,
        out string dataDir,
        out bool isSmokeTest,
        out bool isToggle,
        out bool isAutostart,
        out string? errorMessage)
    {
        dataDir = DefaultDataDirectory;
        isSmokeTest = false;
        isToggle = false;
        isAutostart = false;
        errorMessage = null;

        ArgumentNullException.ThrowIfNull(args);
        bool dataDirSeen = false;

        for (int i = 0; i < args.Length; i++)
        {
            string? rawArg = args[i];
            if (rawArg is null)
            {
                errorMessage = "Null command-line argument is not allowed.";
                return false;
            }
            string arg = rawArg;

            if (string.Equals(arg, "--data-dir", StringComparison.OrdinalIgnoreCase))
            {
                if (dataDirSeen)
                {
                    errorMessage = "Duplicate argument: --data-dir may only be specified once.";
                    return false;
                }
                if (i + 1 >= args.Length || args[i + 1] is null || args[i + 1].StartsWith('-'))
                {
                    errorMessage = "Missing value for --data-dir.";
                    return false;
                }
                string candidate = args[++i];
                if (candidate.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(candidate))
                {
                    errorMessage = "--data-dir must be an absolute path.";
                    return false;
                }
                try
                {
                    dataDir = Path.GetFullPath(candidate);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    errorMessage = "--data-dir is not a valid path.";
                    return false;
                }
                dataDirSeen = true;
            }
            else if (string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                isSmokeTest = true;
            }
            else if (string.Equals(arg, "--toggle", StringComparison.OrdinalIgnoreCase))
            {
                isToggle = true;
            }
            else if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase))
            {
                isAutostart = true;
            }
            else
            {
                errorMessage = $"Unknown argument: {arg}";
                return false;
            }
        }

        if (!Path.IsPathFullyQualified(dataDir))
        {
            errorMessage = "--data-dir must be an absolute path.";
            return false;
        }

        return true;
    }
}

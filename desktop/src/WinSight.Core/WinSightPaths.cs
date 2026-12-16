namespace WinSight.Core;

/// <summary>
/// Canonical Windows directory conventions for WinSight user data, disposable caches, and shared model assets.
/// Fresh installations use <c>%LOCALAPPDATA%\WinSight\Data</c> and <c>%LOCALAPPDATA%\WinSight\Cache</c>,
/// while seamlessly preserving an existing <c>%LOCALAPPDATA%\WinSight\NativePreview</c> profile if present.
/// </summary>
public static class WinSightPaths
{
    public const string ProductFolderName = "WinSight";
    public const string CanonicalDataFolderName = "Data";
    public const string LegacyDataFolderName = "NativePreview";
    public const string CacheFolderName = "Cache";

    public static string LocalAppRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProductFolderName);

    public static string CanonicalDataDirectory =>
        Path.Combine(LocalAppRoot, CanonicalDataFolderName);

    public static string LegacyDataDirectory =>
        Path.Combine(LocalAppRoot, LegacyDataFolderName);

    public static string CacheRoot =>
        Path.Combine(LocalAppRoot, CacheFolderName);

    public static string ThumbnailCacheDirectory =>
        Path.Combine(CacheRoot, "Thumbnails");

    public static string WebView2CacheDirectory =>
        Path.Combine(CacheRoot, "WebView2");

    public static string VaipCacheStageDirectory =>
        Path.Combine(CacheRoot, "Vaip");

    public static string SharedModelsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ProductFolderName, "Models");

    /// <summary>
    /// Resolves the default user data directory: prefers <c>WinSight\Data</c> when present, falls back to an
    /// existing legacy <c>WinSight\NativePreview</c> directory for in-place compatibility, and defaults to
    /// <c>WinSight\Data</c> on clean installations.
    /// </summary>
    public static string ResolveDefaultDataDirectory(string? localAppDataOverride = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(localAppDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataOverride;

        var root = Path.Combine(baseDir, ProductFolderName);
        var canonical = Path.Combine(root, CanonicalDataFolderName);
        if (Directory.Exists(canonical))
            return canonical;

        var legacy = Path.Combine(root, LegacyDataFolderName);
        if (Directory.Exists(legacy))
            return legacy;

        return canonical;
    }

    /// <summary>
    /// Returns true when <paramref name="directory"/> contains actual embedding/reranker model assets rather
    /// than only template JSON configuration files.
    /// </summary>
    public static bool HasPopulatedModels(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return false;

        return Directory.Exists(Path.Combine(directory, "RyzenAI"))
            || Directory.Exists(Path.Combine(directory, "IntelOpenVINO"))
            || Directory.Exists(Path.Combine(directory, "reranker-v3.5-ONNX"))
            || File.Exists(Path.Combine(directory, "onnx", "model_q4.onnx"))
            || Directory.Exists(Path.Combine(directory, "onnx"));
    }
}

using System.Text.Json;
using WinSight.Core;

namespace WinSight.Infrastructure.Extraction;

internal static class FilePolicy
{
    internal const int InlineEmbeddingCap = 8;
    internal const int BacklogDeferInlineThreshold = 1000;
    internal const string LegacySampledInlineBackfillDetail = "Semantic vectors sampled inline (64 chunks); remaining chunks queued for background vector backfill.";
    internal const string Legacy16SampledInlineBackfillDetail = "Semantic vectors sampled inline (16 chunks); remaining chunks queued for background vector backfill.";
    internal const string SampledInlineBackfillDetail = "Semantic vectors sampled inline (8 chunks); remaining chunks queued for background vector backfill.";
    internal const string DeferredBackfillOnlyDetail = "Semantic vectors deferred during backlog indexing; queued for background vector backfill.";
    internal const string SemanticUnavailableDetail = "Semantic extraction unavailable: no embedding service or required modality capability; keyword content retained.";
    /// <summary>OLE/BIFF Office files and WPS equivalents: recognised so they are reported honestly (and stay findable by name), not extracted.</summary>
    internal static readonly HashSet<string> LegacyBinaryOffice = Set("doc dot xls xlt ppt pot pps wps et dps");
    /// <summary>The legacy formats the isolated host can read; WPS (.wps/.et/.dps) stays unsupported.</summary>
    internal static readonly HashSet<string> LegacyOfficeText = Set("doc dot xls xlt ppt pot pps");
    internal static readonly HashSet<string> Documents = Set("txt text md markdown rtf docx odt html htm pptx xlsx csv tsv log doc dot xls xlt ppt pot pps wps et dps");
    internal static readonly HashSet<string> Images = Set("jpg jpeg jpe jfif png gif bmp tif tiff webp heic heif avif psd tga pnm ppm pgm cr2 nef arw dng raf orf rw2");
    internal static readonly HashSet<string> Audio = Set("mp3 m4a m4b aac wav wave flac ogg oga opus aiff aif wma amr caf mka");
    internal static readonly HashSet<string> Video = Set("mp4 m4v mov mkv webm avi wmv flv 3gp 3g2 mpg mpeg m2v ogv mxf m2ts");
    internal static readonly HashSet<string> Sources = Set("py pyi pyx c h cc cpp cxx hpp hh hxx m mm swift ts tsx mts cts js jsx mjs cjs go rs java kt kts scala groovy rb php cs fs sh bash zsh fish ps1 lua pl pm r jl dart sql vue svelte astro html htm css scss sass less gradle cmake mk proto graphql gql tf hcl nix zig hs ex exs erl clj cljs elm ml mli vim el lisp asm s metal glsl hlsl wgsl cu cuh ino v sv tex");
    private static readonly HashSet<string> CodeText = Set("md markdown rst adoc org txt yaml yml toml ipynb");
    private static readonly HashSet<string> CodeNames = Set("Makefile GNUmakefile Dockerfile Containerfile Justfile Rakefile Gemfile Podfile Brewfile Procfile Vagrantfile Jenkinsfile");
    private static readonly HashSet<string> SecretTypes = Set("pem key p12 pfx keystore jks ppk kdbx gpg asc crt cer der p8 mobileprovision");
    private static readonly string[] SecretPrefixes = ["id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", ".env", "secret", "credential", ".netrc", ".npmrc", ".pypirc", "htpasswd", ".htpasswd"];
    internal static readonly HashSet<string> SkippedFolders = Set("node_modules bower_components venv site-packages __pycache__ DerivedData Pods Carthage");
    internal static readonly HashSet<string> CodeSkippedFolders = Set("vendor vendored third_party third-party thirdparty 3rdparty external extern deps build dist out target obj coverage htmlcov generated __generated__ wandb mlruns lightning_logs");
    private static readonly HashSet<string> Packages = Set("app framework bundle plugin appex xpc kext xcodeproj xcworkspace playground photoslibrary musiclibrary tvlibrary imovielibrary fcpbundle logicx band pkg dmg noindex");
    internal static readonly string[] ProjectMarkers = [".git", "package.json", "Package.swift", "pyproject.toml", "setup.py", "requirements.txt", "Cargo.toml", "go.mod", "pom.xml", "build.gradle", "build.gradle.kts", "Gemfile", "composer.json", "CMakeLists.txt"];

    internal static HashSet<string> Set(string words) => new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    internal static string Extension(string path)
    {
        var stripped = SkipTypesPolicy.StripNtfsStream(path);
        var name = SkipTypesPolicy.TrimTrailingDotsAndSpaces(Path.GetFileName(stripped));
        return Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
    }
    internal static bool IsSecret(string path)
    {
        var stripped = SkipTypesPolicy.StripNtfsStream(path);
        var name = SkipTypesPolicy.TrimTrailingDotsAndSpaces(Path.GetFileName(stripped));
        return SecretTypes.Contains(Extension(stripped))
            || SecretPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }
    internal static string? Kind(string path, bool code)
    {
        if (IsSecret(path)) return null;
        var ext = Extension(path);
        var name = Path.GetFileName(path);
        if (code)
        {
            if (name.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".min.mjs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)
                || new[] { "license", "licence", "copying", "notice" }.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return null;
            return Sources.Contains(ext) || CodeText.Contains(ext) || CodeNames.Contains(name) || name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) ? "code" : null;
        }
        if (Documents.Contains(ext)) return "doc";
        if (ext == "pdf") return "pdf";
        if (Images.Contains(ext)) return IsScreenshot(path) ? "screenshot" : "image";
        if (Video.Contains(ext)) return "video";
        if (Audio.Contains(ext)) return "audio";
        return null;
    }
    internal static bool IsScreenshot(string path) => new[] { "Screenshot", "Screen Shot", "CleanShot", "SCR-" }.Any(p => Path.GetFileName(path).StartsWith(p, StringComparison.OrdinalIgnoreCase));
    internal static bool NeedsSourceSnapshot(string path) =>
        Extension(path) is "pdf" or "pptx" or "ppt" or "pot" or "pps" or "docx" or "doc" or "dot" or "xlsx" or "xls" or "xlt"
        || Kind(path, false) is "image" or "screenshot";
    internal static bool SkipFolder(string path, bool code) => Path.GetFileName(path).StartsWith('.') || Packages.Contains(Extension(path))
        || SkippedFolders.Contains(Path.GetFileName(path)) || (code && CodeSkippedFolders.Contains(Path.GetFileName(path)));
    internal static bool Inside(string path, string folder) => path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static bool Under(string path, string folder) => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || Inside(path, folder);
    internal static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || SkipTypesPolicy.IsDeviceOrExtendedPath(path))
            throw new ArgumentException("Only absolute, non-device filesystem paths are allowed.", nameof(path));
        var full = Path.GetFullPath(path);
        if (SkipTypesPolicy.IsDeviceOrExtendedPath(full))
            throw new ArgumentException("Only absolute, non-device filesystem paths are allowed.", nameof(path));
        return Path.TrimEndingDirectorySeparator(full);
    }

    /// <summary>
    /// Strips only Windows extended-length filesystem prefixes (<c>\\?\X:\...</c> and <c>\\?\UNC\...</c>)
    /// emitted by .NET's <c>FileSystemEntry.ToFullPath()</c> / Win32 APIs when recursing past MAX_PATH,
    /// while still rejecting device, volume-GUID, and NT namespace paths (<c>\\.\</c>, <c>\??\</c>, <c>\\?\Volume{...</c>, <c>\\?\GLOBALROOT\...</c>).
    /// </summary>
    internal static string NormalizeEnumeratedPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) && path.Length > 8)
            {
                path = @"\\" + path[8..];
            }
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
                && path.Length >= 7
                && char.IsAsciiLetter(path[4])
                && path[5] == ':'
                && (path[6] == '\\' || path[6] == '/'))
            {
                path = path[4..];
            }
        }
        return Normalize(path);
    }

    internal static bool TryNormalizeEnumeratedPath(string path, out string normalized)
    {
        try
        {
            normalized = NormalizeEnumeratedPath(path);
            return true;
        }
        catch (ArgumentException)
        {
            normalized = string.Empty;
            return false;
        }
    }
    internal static bool Unsafe(FileAttributes attributes) => (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device | (FileAttributes)0x00440000)) != 0;

    internal static bool IsCompatibleProfile(string infoProfile, string indexProfile)
    {
        if (string.Equals(infoProfile, indexProfile, StringComparison.OrdinalIgnoreCase)) return true;
        // The official EmbeddingGemma-2 ONNX model is mathematically identical between the default CPU host (c5d19a34...)
        // and the hardware-accelerated Windows ML GPU/NPU host (6058d511...):
        if ((infoProfile.StartsWith("6058d511", StringComparison.OrdinalIgnoreCase) || infoProfile.StartsWith("c5d19a34", StringComparison.OrdinalIgnoreCase)) &&
            (indexProfile.StartsWith("6058d511", StringComparison.OrdinalIgnoreCase) || indexProfile.StartsWith("c5d19a34", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    internal static string Prefix(string text, int length)
    {
        if (text.Length <= length) return text;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    internal static string Title(string path)
    {
        // Only inspect ancestors' marker existence; never read repository contents or credentials for a title.
        var folder = Path.GetDirectoryName(path);
        while (folder is not null)
        {
            if (ProjectMarkers.Any(marker => File.Exists(Path.Combine(folder, marker)) || Directory.Exists(Path.Combine(folder, marker))))
                return Path.GetFileName(folder) + "/" + Path.GetRelativePath(folder, path).Replace('\\', '/');
            folder = Path.GetDirectoryName(folder);
        }
        return Path.GetFileName(path);
    }

    internal static string ResolveEmbeddingTitle(string path, bool code, string? info)
    {
        var title = code ? Title(path) : Path.GetFileNameWithoutExtension(path);
        if (info is not null)
        {
            try
            {
                using var metadata = JsonDocument.Parse(info);
                if (metadata.RootElement.ValueKind == JsonValueKind.Object && metadata.RootElement.TryGetProperty("title", out var value)
                    && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    title = Prefix(value.GetString()!, 1024);
                }
            }
            catch (JsonException) { /* Info is opaque for third-party extractors, not necessarily JSON. */ }
        }
        return title;
    }

    internal const int DefaultMaxNonPageEmbeddingChars = 1200;

    private static readonly HashSet<string> GenericContextFolders = new(
    [
        "Users", "User", "Documents", "Desktop", "OneDrive", "Downloads",
        "Temp", "tmp", "synthetic", "documents", "files", "bin", "obj", "Debug", "Release"
    ], StringComparer.OrdinalIgnoreCase);

    internal static string FormatTextEmbeddingPrompt(string title, string excerpt, string kind, int? maxNonPageChars = DefaultMaxNonPageEmbeddingChars)
    {
        var body = kind == "page"
            ? Prefix(excerpt, 1000)
            : maxNonPageChars is int cap ? Prefix(excerpt, cap) : excerpt;
        return $"title: {title} | text: {body}";
    }

    /// <summary>
    /// Enriches the embedding prompt with compact structural context (folder path, sheet/page/part, and key fields)
    /// while strictly preserving the upstream "title: {title} | text: " prompt contract.
    /// </summary>
    internal static string FormatContextualEmbeddingPrompt(
        string title,
        string excerpt,
        string kind,
        string? filePath = null,
        SourceAnchor? source = null,
        int? maxNonPageChars = DefaultMaxNonPageEmbeddingChars)
    {
        string contextTag = BuildStructuralContextTag(title, excerpt, filePath, source);
        if (contextTag.Length == 0)
            return FormatTextEmbeddingPrompt(title, excerpt, kind, maxNonPageChars);

        int rawCap = kind == "page" ? 1000 : (maxNonPageChars ?? int.MaxValue);
        string body = rawCap == int.MaxValue
            ? excerpt
            : Prefix(excerpt, Math.Max(200, rawCap - contextTag.Length - 3));
        return $"title: {title} | text: [{contextTag}] {body}";
    }

    internal static string BuildStructuralContextTag(string title, string excerpt, string? filePath, SourceAnchor? source)
    {
        var parts = new List<string>(5);

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var segments = dir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                var meaningful = new List<string>(2);
                int inspected = 0;
                for (int i = segments.Length - 1; i >= 0 && meaningful.Count < 2 && inspected < 2; i--, inspected++)
                {
                    var seg = segments[i];
                    if (seg.Length == 0 || seg.EndsWith(':')) continue;
                    if (GenericContextFolders.Contains(seg)) continue;
                    if (seg.Equals(title, StringComparison.OrdinalIgnoreCase)) continue;
                    if (seg.StartsWith("fixtures-", StringComparison.OrdinalIgnoreCase)) continue;
                    if (seg.Length == 32 && seg.All(Uri.IsHexDigit)) continue;
                    if (Guid.TryParse(seg, out _)) continue;
                    meaningful.Add(seg);
                }
                if (meaningful.Count > 0)
                {
                    meaningful.Reverse();
                    parts.Add(string.Join('/', meaningful));
                }
            }
        }

        if (source is not null)
        {
            var loc = source.Location;
            if (!string.IsNullOrWhiteSpace(loc.Sheet))
                parts.Add("Sheet: " + loc.Sheet.Trim());
            else if (loc.Type is "slide" or "page" && loc.Page is > 0)
                parts.Add((loc.Type == "slide" ? "Slide " : "Page ") + loc.Page.Value);

            if (!string.IsNullOrWhiteSpace(loc.Part) && !loc.Part.Equals("body", StringComparison.OrdinalIgnoreCase))
                parts.Add("Part: " + loc.Part.Trim());

            if (source.Fields is { Count: > 0 })
            {
                int added = 0;
                foreach (var field in source.Fields)
                {
                    if (added >= 3) break;
                    if (field.Name is not ("project" or "version" or "model" or "date")) continue;
                    if (string.IsNullOrWhiteSpace(field.Value)) continue;
                    if (!string.IsNullOrEmpty(excerpt) && excerpt.Contains(field.Value, StringComparison.OrdinalIgnoreCase)) continue;
                    parts.Add($"{field.Name}={field.Value}");
                    added++;
                }
            }
        }

        if (parts.Count == 0) return string.Empty;
        var joined = string.Join(" | ", parts);
        return joined.Length > 160 ? Prefix(joined, 160) : joined;
    }
}

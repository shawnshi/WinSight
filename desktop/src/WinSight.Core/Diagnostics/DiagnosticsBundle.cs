using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace WinSight.Core.Diagnostics;

/// <summary>
/// Builds a support bundle: logs, crash reports, settings and a data-directory listing. Document and index content is never
/// included. User-identifying path fragments (profile directory, account name, machine name) are replaced in every text entry.
/// </summary>
public static class DiagnosticsBundle
{
    private const long MaxEntryBytes = 8L * 1024 * 1024;
    private const long MaxBundleBytes = 24L * 1024 * 1024;

    public static string Create(string dataDirectory, string? destination = null, IReadOnlyDictionary<string, string>? extra = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Path.IsPathFullyQualified(dataDirectory) || PathAuthorization.IsDeviceOrExtendedPath(dataDirectory))
            throw new ArgumentException("Data directory must be absolute.");
        var canonRoot = PathAuthorization.Canonical(dataDirectory);
        destination ??= Path.Combine(canonRoot, "diagnostics", $"winsight-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long total = 0;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                void Add(string name, string text)
                {
                    var bytes = Encoding.UTF8.GetBytes(Redact(text));
                    if (bytes.Length > MaxEntryBytes)
                    {
                        int start = bytes.Length - (int)MaxEntryBytes;
                        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
                        bytes = bytes[start..];   // keep the newest part of an oversized log without splitting UTF-8 codepoints
                    }
                    if (total + bytes.Length > MaxBundleBytes) return;
                    total += bytes.Length;
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using var output = entry.Open();
                    output.Write(bytes);
                }
                Add("README.txt", "WinSight diagnostics bundle. Contains logs, crash reports, settings and a file listing only; no document or index content. Paths are redacted.");
                Add("environment.txt", $"collected: {DateTime.UtcNow:O}{Environment.NewLine}version: {AppLog.AppVersion()}{Environment.NewLine}os: {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}{Environment.NewLine}runtime: {RuntimeInformation.FrameworkDescription}{Environment.NewLine}processors: {Environment.ProcessorCount}{Environment.NewLine}");
                foreach (var name in new[] { "settings.json", "foundry-provision.json" })
                {
                    if (ReadShared(Path.Combine(canonRoot, name), canonRoot, MaxEntryBytes) is { } text)
                        Add(name, name == "settings.json" ? ScrubSettingsJson(text) : text);
                }
                var logs = Path.Combine(canonRoot, "logs");
                if (Directory.Exists(logs) && !HasReparsePoint(logs))
                    foreach (var file in new DirectoryInfo(logs).GetFiles().Where(f => f.Extension is ".log" or ".txt").OrderByDescending(f => f.LastWriteTimeUtc))
                        if (ReadShared(file.FullName, canonRoot, MaxEntryBytes) is { } text) Add("logs/" + file.Name, text);
                Add("data-directory.txt", Listing(canonRoot));
                if (extra is not null) foreach (var (name, text) in extra) Add(Path.GetFileName(name), text);
            }
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        catch
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static string ScrubSettingsJson(string raw)
    {
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonObject obj)
            {
                string? matchedKey = null;
                foreach (var kv in obj)
                {
                    if (string.Equals(kv.Key, "updateFeedUrl", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedKey = kv.Key;
                        break;
                    }
                }
                if (matchedKey is not null && obj[matchedKey] is JsonValue val && val.TryGetValue<string>(out var urlStr)
                    && Uri.TryCreate(urlStr, UriKind.Absolute, out var uri))
                {
                    var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty, Query = string.Empty, Fragment = string.Empty };
                    obj[matchedKey] = builder.Uri.ToString();
                    return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                }
            }
        }
        catch (JsonException) { }
        return raw;
    }

    /// <summary>Replaces the profile directory, account name and machine name with neutral tokens.</summary>
    public static string Redact(string text) =>
        Redact(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.UserName, Environment.MachineName);

    internal static string Redact(string text, string? profile, string? userName, string? machineName)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!string.IsNullOrEmpty(profile))
        {
            var slash = profile.Replace('\\', '/');
            var escaped = profile.Replace("\\", "\\\\");
            var candidatesList = new List<string>
            {
                profile,
                slash,
                escaped,
                JsonEscapeNonAscii(profile),
                JsonEscapeNonAscii(slash),
                JsonEscapeNonAscii(escaped),
                Uri.EscapeDataString(profile),
                Uri.EscapeDataString(slash)
            };
            if (OperatingSystem.IsWindows())
            {
                var shortProfile = TryGetShortPath(profile);
                if (!string.IsNullOrEmpty(shortProfile))
                {
                    candidatesList.Add(shortProfile);
                    candidatesList.Add(shortProfile.Replace('\\', '/'));
                    candidatesList.Add(shortProfile.Replace("\\", "\\\\"));
                }
            }
            var candidates = candidatesList
                .Where(static s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(static s => s.Length);

            foreach (var form in candidates)
                text = text.Replace(form, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        var userDomain = OperatingSystem.IsWindows() ? Environment.UserDomainName : null;
        if (!string.IsNullOrEmpty(userDomain)
            && string.Equals(userDomain, machineName, StringComparison.OrdinalIgnoreCase))
            userDomain = null;
        foreach (var (value, token) in new[] { (userName, "<user>"), (userDomain, "<domain>"), (machineName, "<machine>") })
        {
            if (string.IsNullOrEmpty(value)) continue;
            var variants = new List<string> { value };
            var jsonEscaped = JsonEscapeNonAscii(value);
            if (!string.Equals(jsonEscaped, value, StringComparison.Ordinal))
                variants.Add(jsonEscaped);
            var urlEscaped = Uri.EscapeDataString(value);
            if (!string.Equals(urlEscaped, value, StringComparison.Ordinal))
                variants.Add(urlEscaped);

            foreach (var variant in variants.Distinct(StringComparer.Ordinal))
            {
                if (variant.Length >= 3 || (variant.Length >= 2 && variant.Any(static c => c > 0x7F)))
                {
                    // Redact standalone and underscore/digit-delimited occurrences (e.g., alice_dev, WORKPC01) while avoiding substring corruption inside unrelated words.
                    text = Regex.Replace(text, @"(?<![\p{L}])" + Regex.Escape(variant) + @"(?![\p{L}])", token, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
                }
                else if (variant.Length >= 2)
                {
                    // Short 2-char ASCII names: redact in path-segment or user-account boundary positions.
                    text = Regex.Replace(text, @"(?<=[\\/]|Users[\\/]|home[\\/]|@)" + Regex.Escape(variant) + @"(?=[\\/\s""',;:]|$)", token, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
                }
            }
        }
        // Redact UNC share prefixes (\\server\share) without disturbing escaped JSON paths.
        text = Regex.Replace(text, @"(?<!\\)\\\\[A-Za-z0-9._-]+\\[^\\/\s""',;:]+", @"\\<server>\<share>", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        return text;
    }

    internal static string JsonEscapeNonAscii(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        StringBuilder? sb = null;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c > 0x7E || c == '+' || c == '<' || c == '>' || c == '&' || c == '\'')
            {
                sb ??= new StringBuilder(value.Length + 16).Append(value, 0, i);
                sb.Append(@"\u").Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                sb?.Append(c);
            }
        }
        return sb?.ToString() ?? value;
    }

    private static bool HasReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static string? ReadShared(string path, string allowedRoot, long maxBytes)
    {
        try
        {
            using var stream = OpenRegularFile(path, allowedRoot);
            if (stream is null) return null;
            long len = stream.Length;
            long toRead = Math.Min(len, maxBytes);
            if (len > maxBytes) stream.Seek(len - toRead, SeekOrigin.Begin);
            var buf = new byte[(int)toRead];
            int offset = 0;
            while (offset < buf.Length)
            {
                int read = stream.Read(buf, offset, buf.Length - offset);
                if (read == 0) break;
                offset += read;
            }
            int start = 0;
            if (len > maxBytes)
            {
                while (start < offset && (buf[start] & 0xC0) == 0x80) start++;
            }
            return Encoding.UTF8.GetString(buf, start, offset - start);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static FileStream? OpenRegularFile(string path, string allowedRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null) return null;
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        var full = Path.GetFullPath(path);
        var native = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        var handle = CreateFileW(native, 0x80000000u /* GENERIC_READ */, 1u | 2u | 4u, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x02200000u /* BACKUP_SEMANTICS | OPEN_REPARSE_POINT */, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        try
        {
            if (!GetFileInformationByHandleEx(handle, 9, out var attr, (uint)Marshal.SizeOf<AttributeTag>()))
            {
                handle.Dispose();
                return null;
            }
            if ((attr.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device | FileAttributes.Offline)) != 0)
            {
                handle.Dispose();
                return null;
            }
            var sb = new StringBuilder(32768);
            var len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
            if (len == 0 || len >= sb.Capacity)
            {
                handle.Dispose();
                return null;
            }
            var actual = sb.ToString();
            if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) actual = @"\\" + actual[8..];
            else if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
            if (!PathAuthorization.Within(PathAuthorization.Canonical(actual), allowedRoot))
            {
                handle.Dispose();
                return null;
            }
            return new FileStream(handle, FileAccess.Read, 4096, false);
        }
        catch
        {
            handle.Dispose();
            return null;
        }
    }

    private static string? TryGetShortPath(string path)
    {
        try
        {
            var sb = new StringBuilder(1024);
            uint n = GetShortPathNameW(path, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : null;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public uint Attributes; public uint Tag; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out AttributeTag information, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    private static string Listing(string dataDirectory)
    {
        var text = new StringBuilder();
        try
        {
            foreach (var entry in new DirectoryInfo(dataDirectory).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Take(200))
                text.AppendLine(entry is FileInfo file ? $"{file.Length,14:N0}  {file.LastWriteTimeUtc:u}  {file.Name}" : $"{"<dir>",14}  {entry.LastWriteTimeUtc:u}  {entry.Name}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { text.AppendLine("listing failed: " + error.GetType().Name); }
        return text.ToString();
    }
}

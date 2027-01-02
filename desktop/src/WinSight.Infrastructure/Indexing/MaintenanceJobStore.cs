using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace WinSight.Infrastructure.Indexing;

/// <summary>A maintenance request accepted by the bridge. It is only a request: the desktop app performs the
/// work after checking its own authorization, so the bridge never writes the index itself.</summary>
public sealed record MaintenanceJobRequest(string Id, string Root, string GrantId, string RequestedUtc, string State);

/// <summary>
/// File-based hand-off between the MCP bridge and the desktop app. Jobs are written atomically, claimed by
/// moving them out of the inbox, and completed with a recorded outcome; nothing is deleted silently.
/// </summary>
public sealed class MaintenanceJobStore
{
    private readonly string jobsRoot;

    public MaintenanceJobStore(string dataDirectory) => jobsRoot = Path.Combine(dataDirectory, "bridge-jobs");

    public string Inbox => Path.Combine(jobsRoot, "inbox");
    public string Claimed => Path.Combine(jobsRoot, "claimed");
    public string Completed => Path.Combine(jobsRoot, "completed");

    private const int MaxPendingInboxJobs = 256;

    /// <summary>Records a request. The bridge calls this only after the caller proved it holds the grant.</summary>
    public async Task<MaintenanceJobRequest> SubmitAsync(string root, string grantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        Directory.CreateDirectory(jobsRoot);
        RestrictToCurrentUser(jobsRoot, isDirectory: true);
        Directory.CreateDirectory(Inbox);
        RestrictToCurrentUser(Inbox, isDirectory: true);
        if (Directory.GetFiles(Inbox, "*.json").Length >= MaxPendingInboxJobs)
            throw new InvalidOperationException("Maintenance inbox queue limit reached.");
        var id = Guid.NewGuid().ToString("N");
        var request = new MaintenanceJobRequest(id, Path.GetFullPath(root), grantId, DateTime.UtcNow.ToString("o"), "pending");
        var target = Path.Combine(Inbox, id + ".json");
        await WriteProtectedFileAsync(target, JsonSerializer.Serialize(request), overwrite: false, cancellationToken).ConfigureAwait(false);
        return request;
    }

    internal static async Task WriteProtectedFileAsync(string targetPath, string content, bool overwrite, CancellationToken cancellationToken = default, bool failClosedOnAclError = false)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            RestrictToCurrentUser(dir, isDirectory: true, failClosed: failClosedOnAclError);
        }
        var temporary = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (File.Create(temporary)) { }
            RestrictToCurrentUser(temporary, isDirectory: false, failClosed: failClosedOnAclError);
            var bytes = new UTF8Encoding(false).GetBytes(content);
            await using (var stream = new FileStream(temporary, FileMode.Truncate, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, targetPath, overwrite: overwrite);
            RestrictToCurrentUser(targetPath, isDirectory: false, failClosed: failClosedOnAclError);
        }
        catch
        {
            if (failClosedOnAclError)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
            throw;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    internal static Action<string, Exception>? OnWarning { get; set; }

    internal static void RestrictToCurrentUser(string path, bool isDirectory, bool failClosed = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { RestrictToCurrentUserWindows(path, isDirectory); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            var message = $"Failed to enforce user-only ACL on '{path}'";
            System.Diagnostics.Trace.TraceWarning($"{message}: {ex.Message}");
            OnWarning?.Invoke(message, ex);
            if (failClosed) throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictToCurrentUserWindows(string path, bool isDirectory)
    {
        var sid = WindowsIdentity.GetCurrent().User;
        if (sid is null) return;
        if (isDirectory)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
    }

    /// <summary>Claims the oldest pending job; returns null when the inbox is empty.</summary>
    public MaintenanceJobRequest? ClaimNext()
    {
        if (!Directory.Exists(Inbox)) return null;
        Directory.CreateDirectory(Claimed);
        RestrictToCurrentUser(Claimed, isDirectory: true);
        foreach (var next in Directory.GetFiles(Inbox, "*.json").OrderBy(path => path, StringComparer.Ordinal))
        {
            var claimed = Path.Combine(Claimed, Path.GetFileName(next));
            try
            {
                File.Move(next, claimed, overwrite: true);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (IOException) when (!File.Exists(next))
            {
                continue;
            }
            RestrictToCurrentUser(claimed, isDirectory: false);
            try
            {
                var parsed = JsonSerializer.Deserialize<MaintenanceJobRequest>(File.ReadAllText(claimed));
                if (parsed is not null) return parsed;
            }
            catch (JsonException)
            {
            }
            // Quarantine malformed claimed job into completed/ so it cannot permanently block draining or index migration.
            try
            {
                Directory.CreateDirectory(Completed);
                RestrictToCurrentUser(Completed, isDirectory: true);
                var quarantine = Path.Combine(Completed, Path.GetFileNameWithoutExtension(claimed) + ".corrupt.json");
                File.Move(claimed, quarantine, overwrite: true);
                RestrictToCurrentUser(quarantine, isDirectory: false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    public void RequeueClaimed(MaintenanceJobRequest request)
    {
        var source = Path.Combine(Claimed, request.Id + ".json");
        if (!File.Exists(source)) return;
        Directory.CreateDirectory(Inbox);
        RestrictToCurrentUser(Inbox, isDirectory: true);
        var dest = Path.Combine(Inbox, request.Id + ".json");
        File.Move(source, dest, overwrite: true);
        RestrictToCurrentUser(dest, isDirectory: false);
    }

    /// <summary>Records the outcome next to the claimed job so an operator can see why it did or did not run.</summary>
    public async Task CompleteAsync(MaintenanceJobRequest request, bool accepted, string detail, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Completed);
        RestrictToCurrentUser(Completed, isDirectory: true);
        var source = Path.Combine(Claimed, request.Id + ".json");
        var archived = Path.Combine(Completed, request.Id + ".json");
        if (File.Exists(source))
        {
            File.Move(source, archived, overwrite: true);
            RestrictToCurrentUser(archived, isDirectory: false);
        }
        var outcome = new { request.Id, request.Root, request.GrantId, accepted, detail, completedUtc = DateTime.UtcNow.ToString("o") };
        await WriteProtectedFileAsync(Path.Combine(Completed, request.Id + ".result.json"),
            JsonSerializer.Serialize(outcome, new JsonSerializerOptions { WriteIndented = true }),
            overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the grant the user created explicitly; absent means maintenance is not authorized.</summary>
    public static string? ReadGrant(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "maintenance-grant.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("grantId", out var id) ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

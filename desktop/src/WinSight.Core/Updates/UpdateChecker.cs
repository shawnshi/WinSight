using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace WinSight.Core.Updates;

public sealed record UpdateCheckResult(bool Checked, bool UpdateAvailable, string CurrentVersion, string? LatestVersion, string? DownloadUrl, string Message);

/// <summary>
/// Manual, opt-in update check. It runs only when the user presses the button and has configured an HTTPS feed; it never
/// downloads or installs anything and sends no identifying data (a plain GET). The feed is a small JSON document:
/// <c>{"version":"0.2.0","url":"https://example.org/WinSight-0.2.0-setup.exe"}</c>.
/// </summary>
public static class UpdateChecker
{
    private const int MaxFeedBytes = 64 * 1024;

    public static async Task<UpdateCheckResult> CheckAsync(string? feedUrl, string currentVersion, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        UpdateCheckResult Fail(string message) => new(false, false, currentVersion, null, null, message);
        if (string.IsNullOrWhiteSpace(feedUrl)) return Fail("Update checking is off: no update feed URL is configured.");
        if (!IsHttpsUrl(feedUrl)) return Fail("The update feed must be an absolute https:// URL.");
        if (!SemanticVersion.TryParse(currentVersion, out var current)) return Fail("The installed version could not be read: " + currentVersion);
        try
        {
            using var owned = handler is null ? CreateSafeHandler() : null;
            using var client = new HttpClient(handler ?? owned!, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
            var currentUri = new Uri(feedUrl, UriKind.Absolute);
            HttpResponseMessage? response = null;
            try
            {
                const int maxRedirects = 3;
                for (int hop = 0; hop <= maxRedirects; hop++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    int code = (int)response.StatusCode;
                    if (code is 301 or 302 or 303 or 307 or 308)
                    {
                        var location = response.Headers.Location;
                        response.Dispose();
                        response = null;
                        if (location is null) return Fail("The update feed returned a redirect without a Location header; refused.");
                        var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                        if (!IsHttpsUrl(nextUri.OriginalString) || !IsSafeDownloadUri(nextUri))
                            return Fail("The update feed redirected to a non-https or unsafe address; refused.");
                        if (hop == maxRedirects)
                            return Fail("The update feed exceeded the maximum number of redirects; refused.");
                        currentUri = nextUri;
                        continue;
                    }
                    break;
                }
                if (response is null) return Fail("The update feed did not return a response.");
                if (response.RequestMessage?.RequestUri is { Scheme: not "https" }) return Fail("The update feed redirected to a non-https address; refused.");
                if (response.StatusCode != HttpStatusCode.OK) return Fail($"The update feed answered {(int)response.StatusCode}.");
                if (response.Content.Headers.ContentLength is > MaxFeedBytes) return Fail("The update feed is larger than 64 KiB; refused.");
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxFeedBytes) return Fail("The update feed is larger than 64 KiB; refused.");
                }
                using var document = JsonDocument.Parse(buffer.ToArray());
                var root = document.RootElement;
                var latestText = root.TryGetProperty("version", out var versionElement) ? versionElement.GetString() : null;
                var url = root.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
                if (!SemanticVersion.TryParse(latestText, out var latest)) return Fail("The update feed has no valid version.");
                if (url is not null && (!IsHttpsUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var downloadUri) || !IsSafeDownloadUri(downloadUri)))
                    return Fail("The update feed points to a non-https or unsafe download; refused.");
                var available = SemanticVersion.Compare(latest, current) > 0;
                return new(true, available, currentVersion, latestText, url,
                    available ? $"Version {latestText} is available (installed {currentVersion})." : $"WinSight {currentVersion} is up to date.");
            }
            finally
            {
                response?.Dispose();
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException)
        {
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            return Fail("The update feed could not be read: " + error.GetType().Name + ".");
        }
    }

    public static bool IsHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && !string.IsNullOrEmpty(uri.Host)
        && string.IsNullOrEmpty(uri.UserInfo);

    private static bool IsSafeDownloadUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IsBlockedAddress(ip))
            return false;
        return true;
    }

    internal static SocketsHttpHandler CreateSafeHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        Proxy = null,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
                throw new HttpRequestException("Host did not resolve to any IP address.");
            foreach (var addr in addresses)
            {
                if (IsBlockedAddress(addr))
                    throw new HttpRequestException("Refused connection to loopback, private, link-local, or non-routable IP address.");
            }

            Exception? lastError = null;
            foreach (var addr in addresses)
            {
                var target = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
                var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    socket.Dispose();
                    lastError = ex;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw lastError ?? new HttpRequestException("Failed to connect to update host.");
        }
    };

    internal static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast)
            || address.Equals(IPAddress.None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 0
                || bytes[0] == 10
                || (bytes[0] == 100 && (bytes[1] & 0xC0) == 64)
                || bytes[0] == 127
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 198 && (bytes[1] & 0xFE) == 18)
                || bytes[0] >= 224;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                return true;
            var bytes = address.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            // Deprecated IPv4-compatible IPv6 prefix ::/96
            if (bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 0
                && bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0
                && bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                return true;
            }
            // Local NAT64 prefix 64:ff9b:1::/48 (RFC 8215)
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B
                && bytes[4] == 0x00 && bytes[5] == 0x01)
            {
                return true;
            }
            // NAT64 well-known prefix 64:ff9b::/96
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B
                && bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0
                && bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0)
            {
                return IsBlockedAddress(new IPAddress(bytes.AsSpan(12, 4)));
            }
            // 6to4 prefix 2002::/16
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                return IsBlockedAddress(new IPAddress(bytes.AsSpan(2, 4)));
            }
        }

        return false;
    }
}

/// <summary>Minimal SemVer 2 precedence: numeric core, a release outranks its prerelease, prerelease identifiers compare piecewise.</summary>
public readonly record struct SemanticVersion(int Major, int Minor, int Patch, string[] Prerelease)
{
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim().TrimStart('v', 'V');
        var plus = value.IndexOf('+');
        if (plus >= 0) value = value[..plus];
        var dash = value.IndexOf('-');
        var core = dash >= 0 ? value[..dash] : value;
        var pre = dash >= 0 ? value[(dash + 1)..].Split('.') : [];
        var parts = core.Split('.');
        if (parts.Length != 3 || pre.Any(p => p.Length == 0)) return false;
        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor) || !int.TryParse(parts[2], out var patch)) return false;
        if (major < 0 || minor < 0 || patch < 0) return false;
        version = new SemanticVersion(major, minor, patch, pre);
        return true;
    }

    public static int Compare(SemanticVersion left, SemanticVersion right)
    {
        int core = left.Major != right.Major ? left.Major.CompareTo(right.Major)
            : left.Minor != right.Minor ? left.Minor.CompareTo(right.Minor) : left.Patch.CompareTo(right.Patch);
        if (core != 0) return core;
        if (left.Prerelease.Length == 0 || right.Prerelease.Length == 0) return right.Prerelease.Length.CompareTo(left.Prerelease.Length);
        for (int i = 0; i < Math.Min(left.Prerelease.Length, right.Prerelease.Length); i++)
        {
            var a = left.Prerelease[i]; var b = right.Prerelease[i];
            bool numericA = int.TryParse(a, out var x), numericB = int.TryParse(b, out var y);
            int order = numericA && numericB ? x.CompareTo(y) : numericA ? -1 : numericB ? 1 : string.CompareOrdinal(a, b);
            if (order != 0) return order;
        }
        return left.Prerelease.Length.CompareTo(right.Prerelease.Length);
    }
}

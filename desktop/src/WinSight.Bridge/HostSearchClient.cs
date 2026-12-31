using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WinSight.Core;
using WinSight.Infrastructure.Runtime;

namespace WinSight.Bridge;

internal sealed record HostHybridAttempt(McpHostSearchResponse? Response, string? DegradedReason);

internal static class HostSearchClient
{
    private const int MaxEndpointFileBytes = 16 * 1024;
    private const int ConnectTimeoutMs = 300;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    internal static bool IsEndpointAvailable(string? dataDirectory, string databasePath) =>
        TryReadMatchingDescriptor(dataDirectory, databasePath) is not null;

    internal static async Task<HostHybridAttempt> TrySearchHybridAsync(
        string? dataDirectory,
        string databasePath,
        string query,
        string? root,
        int topK,
        CancellationToken cancellationToken)
        => await TrySendRequestAsync(dataDirectory, databasePath, query, root, topK, operation: null, maxBridgeQueries: null, includeCodeFederation: null, cancellationToken).ConfigureAwait(false);

    internal static async Task<HostHybridAttempt> TrySearchMultiHopAsync(
        string? dataDirectory,
        string databasePath,
        string query,
        string? root,
        int topK,
        int maxBridgeQueries,
        bool includeCodeFederation,
        CancellationToken cancellationToken)
        => await TrySendRequestAsync(dataDirectory, databasePath, query, root, topK, operation: "multihop", maxBridgeQueries: maxBridgeQueries, includeCodeFederation: includeCodeFederation, cancellationToken).ConfigureAwait(false);

    private static async Task<HostHybridAttempt> TrySendRequestAsync(
        string? dataDirectory,
        string databasePath,
        string query,
        string? root,
        int topK,
        string? operation,
        int? maxBridgeQueries,
        bool? includeCodeFederation,
        CancellationToken cancellationToken)
    {
        var descriptor = TryReadMatchingDescriptor(dataDirectory, databasePath);
        if (descriptor is null)
            return new HostHybridAttempt(null, "desktop_host_offline");

        try
        {
            using var pipe = new NamedPipeClientStream(".", descriptor.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(ConnectTimeoutMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                return new HostHybridAttempt(null, "desktop_host_offline");
            }

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ioCts.CancelAfter(RequestTimeout);

            var request = new McpHostSearchRequest(
                Version: McpSearchIpc.ProtocolVersion,
                Token: descriptor.Token,
                DatabasePath: databasePath,
                Query: query,
                Root: root,
                TopK: topK,
                Operation: operation,
                MaxBridgeQueries: maxBridgeQueries,
                IncludeCodeFederation: includeCodeFederation);

            var reqJson = JsonSerializer.Serialize(request, McpSearchIpc.JsonOptions);
            await McpSearchIpc.WriteFrameAsync(pipe, reqJson, ioCts.Token).ConfigureAwait(false);

            var replyJson = await McpSearchIpc.ReadFrameAsync(pipe, McpSearchIpc.MaxFrameBytes, ioCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(replyJson))
                return new HostHybridAttempt(null, "host_error");

            var response = JsonSerializer.Deserialize<McpHostSearchResponse>(replyJson, McpSearchIpc.JsonOptions);
            if (response is null)
                return new HostHybridAttempt(null, "host_error");

            if (!response.Ok)
            {
                if (string.Equals(response.ErrorCode, McpErrors.Unauthorized, StringComparison.Ordinal))
                    throw new McpException(McpErrors.Unauthorized, response.ErrorMessage ?? "MCP server is disabled in WinSight settings.");
                return new HostHybridAttempt(null, response.ErrorCode ?? "host_error");
            }

            if (!response.SemanticAvailable)
                return new HostHybridAttempt(null, "semantic_unavailable");

            return new HostHybridAttempt(response, null);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or TimeoutException)
        {
            return new HostHybridAttempt(null, "host_error");
        }
    }

    private static McpSearchEndpointDescriptor? TryReadMatchingDescriptor(string? dataDirectory, string databasePath)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(databasePath))
            return null;

        var endpointPath = Path.Combine(dataDirectory, McpSearchIpc.EndpointFileName);
        if (!File.Exists(endpointPath))
            return null;

        try
        {
            var fi = new FileInfo(endpointPath);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxEndpointFileBytes)
                return null;

            string json;
            using (var fs = new FileStream(endpointPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                json = reader.ReadToEnd();
            }

            var descriptor = JsonSerializer.Deserialize<McpSearchEndpointDescriptor>(json, McpSearchIpc.JsonOptions);
            if (descriptor is null
                || descriptor.Version != McpSearchIpc.ProtocolVersion
                || string.IsNullOrWhiteSpace(descriptor.PipeName)
                || string.IsNullOrWhiteSpace(descriptor.Token)
                || string.IsNullOrWhiteSpace(descriptor.IndexDirectory)
                || descriptor.Pid <= 0)
            {
                return null;
            }

            var dbDir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
            if (string.IsNullOrWhiteSpace(dbDir))
                return null;

            var expectedDir = PathAuthorization.Canonical(dbDir);
            var endpointDir = PathAuthorization.Canonical(descriptor.IndexDirectory);
            if (!string.Equals(expectedDir, endpointDir, StringComparison.OrdinalIgnoreCase))
                return null;

            try
            {
                using var proc = Process.GetProcessById(descriptor.Pid);
                if (proc.HasExited) return null;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return null;
            }

            return descriptor;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

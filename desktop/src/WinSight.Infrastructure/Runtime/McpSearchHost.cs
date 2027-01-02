using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Search.MultiHop;

namespace WinSight.Infrastructure.Runtime;

/// <summary>
/// Same-user named-pipe search host exposing read-only hybrid semantic+lexical queries
/// from the running desktop backend to <c>winsight-mcp</c> without loading models in the bridge.
/// </summary>
internal sealed class McpSearchHost : IAsyncDisposable
{
    private const int MaxConcurrentClients = 4;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(15);

    private readonly string dataDirectory;
    private readonly Func<string> getIndexDirectory;
    private readonly Func<bool> isMcpEnabled;
    private readonly Func<SearchRequest, CancellationToken, Task<SearchResponse>> searchAsync;
    private readonly Func<MultiHopSearchRequest, CancellationToken, Task<MultiHopSearchResponse>>? searchMultiHopAsync;
    private readonly SemaphoreSlim connectionGate = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly ConcurrentDictionary<long, Task> activeClients = new();
    private readonly CancellationTokenSource stopCts = new();

    private string? pipeName;
    private string? token;
    private byte[]? expectedTokenBytes;
    private Task? acceptLoop;
    private long clientSeq;
    private int disposed;

    internal McpSearchHost(
        string dataDirectory,
        Func<string> getIndexDirectory,
        Func<bool> isMcpEnabled,
        Func<SearchRequest, CancellationToken, Task<SearchResponse>> searchAsync,
        Func<MultiHopSearchRequest, CancellationToken, Task<MultiHopSearchResponse>>? searchMultiHopAsync = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        this.dataDirectory = Path.GetFullPath(dataDirectory);
        this.getIndexDirectory = getIndexDirectory ?? throw new ArgumentNullException(nameof(getIndexDirectory));
        this.isMcpEnabled = isMcpEnabled ?? throw new ArgumentNullException(nameof(isMcpEnabled));
        this.searchAsync = searchAsync ?? throw new ArgumentNullException(nameof(searchAsync));
        this.searchMultiHopAsync = searchMultiHopAsync;
    }

    internal string EndpointPath => Path.Combine(dataDirectory, McpSearchIpc.EndpointFileName);

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (acceptLoop is not null) return;

        pipeName = "winsight-search-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        expectedTokenBytes = Encoding.UTF8.GetBytes(token);

        var descriptor = new McpSearchEndpointDescriptor(
            Version: McpSearchIpc.ProtocolVersion,
            PipeName: pipeName,
            Token: token,
            Pid: Environment.ProcessId,
            IndexDirectory: PathAuthorization.Canonical(getIndexDirectory()),
            StartedUtc: DateTimeOffset.UtcNow.ToString("O"));

        var json = JsonSerializer.Serialize(descriptor, McpSearchIpc.JsonOptions);
        await MaintenanceJobStore.WriteProtectedFileAsync(EndpointPath, json, overwrite: true, cancellationToken, failClosedOnAclError: true).ConfigureAwait(false);

        acceptLoop = Task.Run(() => AcceptLoopAsync(pipeName, stopCts.Token), CancellationToken.None);
    }

    private async Task AcceptLoopAsync(string activePipeName, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await connectionGate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            NamedPipeServerStream server;
            try
            {
                server = CreateServer(activePipeName);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                connectionGate.Release();
                AppLog.Warn("McpSearchHost failed to create named pipe server", ex);
                break;
            }

            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                server.Dispose();
                connectionGate.Release();
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                server.Dispose();
                connectionGate.Release();
                AppLog.Warn("McpSearchHost WaitForConnectionAsync failed", ex);
                continue;
            }

            long id = Interlocked.Increment(ref clientSeq);
            var clientTask = Task.Run(() => HandleClientAsync(server, ct), CancellationToken.None);
            activeClients[id] = clientTask;
            _ = clientTask.ContinueWith(_ => activeClients.TryRemove(id, out var _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            using (server)
            {
                string? frame;
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(RequestTimeout);
                    frame = await McpSearchIpc.ReadFrameAsync(server, McpSearchIpc.MaxFrameBytes, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (InvalidDataException ex)
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "validation_error", ErrorMessage: ex.Message), ct).ConfigureAwait(false);
                    return;
                }

                if (frame is null) return;

                McpHostSearchRequest? req;
                try
                {
                    req = JsonSerializer.Deserialize<McpHostSearchRequest>(frame, McpSearchIpc.JsonOptions);
                }
                catch (JsonException)
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "validation_error", ErrorMessage: "Invalid search request payload."), ct).ConfigureAwait(false);
                    return;
                }

                if (req is null || req.Version != McpSearchIpc.ProtocolVersion)
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "validation_error", ErrorMessage: "Unsupported search IPC protocol version."), ct).ConfigureAwait(false);
                    return;
                }

                var presentedBytes = Encoding.UTF8.GetBytes(req.Token ?? string.Empty);
                if (expectedTokenBytes is null || !CryptographicOperations.FixedTimeEquals(presentedBytes, expectedTokenBytes))
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "unauthorized", ErrorMessage: "Invalid search IPC token."), ct).ConfigureAwait(false);
                    return;
                }

                if (!isMcpEnabled())
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "unauthorized", ErrorMessage: "MCP server is disabled in WinSight settings."), ct).ConfigureAwait(false);
                    return;
                }

                if (string.IsNullOrWhiteSpace(req.Query) || req.Query.Length > 4096 || req.TopK is < 1 or > 20 || string.IsNullOrWhiteSpace(req.DatabasePath))
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "validation_error", ErrorMessage: "Invalid search parameters."), ct).ConfigureAwait(false);
                    return;
                }

                string requestedDb;
                string expectedDocDb;
                string expectedCodeDb;
                try
                {
                    var currentIdxDir = getIndexDirectory();
                    requestedDb = PathAuthorization.Canonical(req.DatabasePath);
                    expectedDocDb = PathAuthorization.Canonical(Path.Combine(currentIdxDir, "index.sqlite"));
                    expectedCodeDb = PathAuthorization.Canonical(Path.Combine(currentIdxDir, "code.sqlite"));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "validation_error", ErrorMessage: "Invalid database path."), ct).ConfigureAwait(false);
                    return;
                }

                bool isCode;
                if (string.Equals(requestedDb, expectedDocDb, StringComparison.OrdinalIgnoreCase))
                    isCode = false;
                else if (string.Equals(requestedDb, expectedCodeDb, StringComparison.OrdinalIgnoreCase))
                    isCode = true;
                else
                {
                    await SendResponseSafeAsync(server, new McpHostSearchResponse(false, false, ErrorCode: "index_mismatch", ErrorMessage: "Bridge index database does not match desktop host index."), ct).ConfigureAwait(false);
                    return;
                }

                McpHostSearchResponse responsePayload;
                try
                {
                    using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    searchCts.CancelAfter(SearchTimeout);
                    bool isMultiHop = string.Equals(req.Operation, "multihop", StringComparison.OrdinalIgnoreCase);

                    IReadOnlyList<SearchHit> rawHits;
                    bool semanticAvailable;
                    string? notice;
                    bool? hop2Triggered = null;
                    IReadOnlyList<string>? bridgeQueries = null;
                    string? earlyStopReason = null;
                    MultiHopStageTimings? timings = null;

                    if (isMultiHop && searchMultiHopAsync is not null)
                    {
                        var mhResult = await searchMultiHopAsync(new MultiHopSearchRequest(
                            Query: req.Query,
                            Limit: Math.Min(60, req.TopK * 3),
                            Mode: SearchMode.Hybrid,
                            Kind: isCode ? "code" : null,
                            Root: req.Root,
                            MaxBridgeQueries: Math.Clamp(req.MaxBridgeQueries ?? 4, 1, 4),
                            IncludeCodeFederation: req.IncludeCodeFederation ?? !isCode), searchCts.Token).ConfigureAwait(false);
                        rawHits = mhResult.Hits;
                        semanticAvailable = mhResult.SemanticAvailable;
                        notice = mhResult.Notice;
                        hop2Triggered = mhResult.Hop2Triggered;
                        bridgeQueries = mhResult.BridgeQueries;
                        earlyStopReason = mhResult.EarlyStopReason;
                        timings = mhResult.Timings;
                    }
                    else
                    {
                        var searchRequest = new SearchRequest(
                            Query: req.Query,
                            Limit: Math.Min(60, req.TopK * 4),
                            Mode: SearchMode.Hybrid,
                            Kind: isCode ? "code" : null,
                            Root: req.Root);
                        var searchResult = await searchAsync(searchRequest, searchCts.Token).ConfigureAwait(false);
                        rawHits = searchResult.Hits;
                        semanticAvailable = searchResult.SemanticAvailable;
                        notice = searchResult.Notice;
                    }

                    var hits = MapHostHits(rawHits, req.Query, req.TopK);
                    responsePayload = new McpHostSearchResponse(
                        Ok: true,
                        SemanticAvailable: semanticAvailable,
                        Hits: hits,
                        Notice: notice,
                        Hop2Triggered: hop2Triggered,
                        BridgeQueries: bridgeQueries,
                        EarlyStopReason: earlyStopReason,
                        Timings: timings);
                }
                catch (UnauthorizedAccessException ex)
                {
                    responsePayload = new McpHostSearchResponse(false, false, ErrorCode: "unauthorized", ErrorMessage: ex.Message);
                }
                catch (OperationCanceledException)
                {
                    responsePayload = new McpHostSearchResponse(false, false, ErrorCode: "cancelled", ErrorMessage: "Host search was cancelled or timed out.");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    AppLog.Warn("McpSearchHost search failed", ex);
                    responsePayload = new McpHostSearchResponse(false, false, ErrorCode: "internal", ErrorMessage: ex.Message);
                }

                await SendResponseSafeAsync(server, responsePayload, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn("McpSearchHost client error", ex);
        }
        finally
        {
            connectionGate.Release();
        }
    }

    private static List<McpHostSearchHit> MapHostHits(IReadOnlyList<SearchHit> rawHits, string query, int topK)
    {
        var primaryByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var secondaryByPath = new Dictionary<string, List<McpHostSecondaryAnchor>>(StringComparer.OrdinalIgnoreCase);
        var secondaryKeysByPath = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var hits = new List<McpHostSearchHit>(topK);

        static (int? Page, int? Paragraph, string AnchorKind, string? Sheet, string? Range) ExtractLocation(SearchHit h)
        {
            var loc = h.Source?.Location;
            int? page = loc?.Page ?? (h.Location.HasValue ? (int)Math.Round(h.Location.Value) : null);
            int? paragraph = loc?.Paragraph
                ?? (h.LocationEnd.HasValue && (!h.Location.HasValue || Math.Abs(h.LocationEnd.Value - h.Location.Value) > 0.001)
                    ? (int)Math.Round(h.LocationEnd.Value)
                    : null);
            string? sheet = string.IsNullOrWhiteSpace(loc?.Sheet) ? null : loc.Sheet;
            string? range = string.IsNullOrWhiteSpace(loc?.Range) ? null : loc.Range;
            string anchorKind = h.Kind switch
            {
                "code" => "code_lines",
                "audio" or "video" => "media_time",
                _ when sheet is not null => "sheet_range",
                _ when loc?.Type is "slide" => "slide",
                _ when page is > 0 => "pdf_page",
                _ => "paragraph"
            };
            return (page, paragraph, anchorKind, sheet, range);
        }

        static string AnchorDedupKey(string kind, int? page, string? sheet, string? range, int? startLine, double? startSec) =>
            $"{kind}|{page}|{sheet}|{range}|{startLine}|{startSec}";

        foreach (var hit in rawHits)
        {
            if (string.Equals(hit.Kind, "folder", StringComparison.OrdinalIgnoreCase)) continue;
            var (page, paragraph, anchorKind, sheet, range) = ExtractLocation(hit);
            int? startLine = anchorKind == "code_lines" ? page : null;
            int? endLine = anchorKind == "code_lines" ? paragraph : null;
            double? startSec = anchorKind == "media_time" ? page : null;
            double? endSec = anchorKind == "media_time" ? paragraph : null;

            if (primaryByPath.ContainsKey(hit.Path))
            {
                if (!secondaryByPath.TryGetValue(hit.Path, out var secList))
                {
                    secList = new List<McpHostSecondaryAnchor>(3);
                    secondaryByPath[hit.Path] = secList;
                }
                if (secList.Count < 3)
                {
                    if (!secondaryKeysByPath.TryGetValue(hit.Path, out var keys))
                    {
                        keys = new HashSet<string>(StringComparer.Ordinal);
                        secondaryKeysByPath[hit.Path] = keys;
                    }
                    string k = AnchorDedupKey(anchorKind, page, sheet, range, startLine, startSec);
                    if (keys.Add(k))
                    {
                        string mini = BridgeSignalExtractor.ExtractCenteredSnippet(hit.Excerpt ?? string.Empty, query, 80)
                            .Replace('\n', ' ').Replace('\r', ' ');
                        secList.Add(new McpHostSecondaryAnchor(
                            Kind: anchorKind,
                            Page: anchorKind is "pdf_page" or "slide" ? page : null,
                            EndPage: anchorKind is "pdf_page" or "slide" ? paragraph : null,
                            Sheet: sheet,
                            Range: range,
                            StartLine: startLine,
                            EndLine: endLine,
                            StartSec: startSec,
                            EndSec: endSec,
                            Snippet: mini.Length > 0 ? mini : null));
                    }
                }
                continue;
            }

            if (hits.Count >= topK) continue;

            string excerpt = BridgeSignalExtractor.ExtractCenteredSnippet(hit.Excerpt ?? string.Empty, query, 600);
            primaryByPath[hit.Path] = hits.Count;
            if (!secondaryKeysByPath.TryGetValue(hit.Path, out var pKeys))
            {
                pKeys = new HashSet<string>(StringComparer.Ordinal);
                secondaryKeysByPath[hit.Path] = pKeys;
            }
            pKeys.Add(AnchorDedupKey(anchorKind, page, sheet, range, startLine, startSec));

            hits.Add(new McpHostSearchHit(
                Path: hit.Path,
                Kind: hit.Kind,
                Score: hit.Score,
                MatchType: hit.MatchType,
                Excerpt: excerpt,
                Page: page,
                Paragraph: paragraph,
                ModifiedTime: hit.ModifiedTime,
                FileSize: hit.FileSize,
                AnchorKind: anchorKind,
                Sheet: sheet,
                Range: range,
                Hop: hit.Provenance?.Hop,
                BridgeTerm: hit.Provenance?.BridgeTerm,
                ViaPath: hit.Provenance?.ViaPath,
                ViaLocation: hit.Provenance?.ViaLocation));
        }

        foreach (var (path, idx) in primaryByPath)
        {
            if (secondaryByPath.TryGetValue(path, out var secList) && secList.Count > 0)
                hits[idx] = hits[idx] with { SecondaryAnchors = secList };
        }
        return hits;
    }

    private static async Task SendResponseSafeAsync(NamedPipeServerStream server, McpHostSearchResponse response, CancellationToken ct)
    {
        if (!server.IsConnected) return;
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(RequestTimeout);
            var json = JsonSerializer.Serialize(response, McpSearchIpc.JsonOptions);
            try
            {
                await McpSearchIpc.WriteFrameAsync(server, json, writeCts.Token).ConfigureAwait(false);
            }
            catch (InvalidDataException) when (response.Hits is { Count: > 0 })
            {
                // Progressively trim secondary anchors, then excerpts, then tail hits to stay inside the 256 KiB IPC frame limit.
                var trimmed = response.Hits.Select(h => h with { SecondaryAnchors = null }).ToList();
                var candidate = response with { Hits = trimmed };
                json = JsonSerializer.Serialize(candidate, McpSearchIpc.JsonOptions);
                try
                {
                    await McpSearchIpc.WriteFrameAsync(server, json, writeCts.Token).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    for (int i = 0; i < trimmed.Count; i++)
                    {
                        var ex = trimmed[i].Excerpt;
                        if (ex is { Length: > 240 })
                            trimmed[i] = trimmed[i] with { Excerpt = ex[..240] };
                    }
                    candidate = response with { Hits = trimmed };
                    json = JsonSerializer.Serialize(candidate, McpSearchIpc.JsonOptions);
                    while (trimmed.Count > 1 && Encoding.UTF8.GetByteCount(json) > 250 * 1024)
                    {
                        trimmed.RemoveAt(trimmed.Count - 1);
                        candidate = response with { Hits = trimmed };
                        json = JsonSerializer.Serialize(candidate, McpSearchIpc.JsonOptions);
                    }
                    await McpSearchIpc.WriteFrameAsync(server, json, writeCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static NamedPipeServerStream CreateServer(string activePipeName)
    {
        _ = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current user has no SID.");
        return new NamedPipeServerStream(
            activePipeName,
            PipeDirection.InOut,
            MaxConcurrentClients,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        try { await stopCts.CancelAsync().ConfigureAwait(false); }
        catch { }

        if (acceptLoop is not null)
        {
            try { await acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }

        if (!activeClients.IsEmpty)
        {
            try { await Task.WhenAll([.. activeClients.Values]).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }

        TryRemoveOwnEndpointFile();

        stopCts.Dispose();
        connectionGate.Dispose();
    }

    private void TryRemoveOwnEndpointFile()
    {
        if (string.IsNullOrEmpty(pipeName)) return;
        try
        {
            if (!File.Exists(EndpointPath)) return;
            var content = File.ReadAllText(EndpointPath, Encoding.UTF8);
            var existing = JsonSerializer.Deserialize<McpSearchEndpointDescriptor>(content, McpSearchIpc.JsonOptions);
            if (existing is not null && string.Equals(existing.PipeName, pipeName, StringComparison.Ordinal))
            {
                File.Delete(EndpointPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }
}

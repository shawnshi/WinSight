using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinSight.Core;

namespace WinSight.Infrastructure.Runtime;

internal static class McpSearchIpc
{
    internal const int ProtocolVersion = 1;
    internal const string EndpointFileName = "mcp-search-endpoint.json";
    internal const int MaxFrameBytes = 256 * 1024;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static async Task WriteFrameAsync(Stream stream, string payload, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        if (body.Length > MaxFrameBytes)
            throw new InvalidDataException($"IPC frame length {body.Length} exceeds limit {MaxFrameBytes}.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string?> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        if (read != 4) throw new InvalidDataException("Truncated IPC frame header.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maxBytes)
            throw new InvalidDataException($"IPC frame length {length} is outside 1..{maxBytes}.");

        var payload = new byte[length];
        var filled = await stream.ReadAtLeastAsync(payload, length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (filled != length) throw new InvalidDataException("Truncated IPC frame body.");

        return Encoding.UTF8.GetString(payload);
    }
}

internal sealed record McpSearchEndpointDescriptor(
    int Version,
    string PipeName,
    string Token,
    int Pid,
    string IndexDirectory,
    string StartedUtc);

internal sealed record McpHostSecondaryAnchor(
    string Kind,
    int? Page = null,
    int? EndPage = null,
    string? Sheet = null,
    string? Range = null,
    int? StartLine = null,
    int? EndLine = null,
    double? StartSec = null,
    double? EndSec = null,
    string? Snippet = null);

internal sealed record McpHostSearchRequest(
    int Version,
    string Token,
    string DatabasePath,
    string Query,
    string? Root,
    int TopK,
    string? Operation = null,
    int? MaxBridgeQueries = null,
    bool? IncludeCodeFederation = null);

internal sealed record McpHostSearchHit(
    string Path,
    string Kind,
    double Score,
    string MatchType,
    string Excerpt,
    int? Page,
    int? Paragraph,
    double? ModifiedTime,
    long? FileSize,
    string? AnchorKind = null,
    string? Sheet = null,
    string? Range = null,
    IReadOnlyList<McpHostSecondaryAnchor>? SecondaryAnchors = null,
    int? Hop = null,
    string? BridgeTerm = null,
    string? ViaPath = null,
    string? ViaLocation = null);

internal sealed record McpHostSearchResponse(
    bool Ok,
    bool SemanticAvailable,
    IReadOnlyList<McpHostSearchHit>? Hits = null,
    string? Notice = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool? Hop2Triggered = null,
    IReadOnlyList<string>? BridgeQueries = null,
    string? EarlyStopReason = null,
    MultiHopStageTimings? Timings = null);

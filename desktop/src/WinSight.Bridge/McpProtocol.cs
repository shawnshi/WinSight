using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WinSight.Core;

namespace WinSight.Bridge;

public static class McpJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}

public sealed record JsonRpcResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] object? Id,
    [property: JsonPropertyName("result")] object? Result,
    [property: JsonPropertyName("error")] JsonRpcError? Error);

public sealed record JsonRpcError(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data")] object? Data = null);

public sealed record McpTextContent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text)
{
    public static McpTextContent Create(string text) => new("text", text);
}

public sealed record McpToolError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

public sealed record McpCallToolResult(
    [property: JsonPropertyName("content")] IReadOnlyList<McpTextContent> Content,
    [property: JsonPropertyName("isError")] bool IsError,
    [property: JsonPropertyName("error")] McpToolError? Error = null,
    [property: JsonPropertyName("hits")] object? Hits = null,
    [property: JsonPropertyName("file")] object? File = null,
    [property: JsonPropertyName("status")] object? Status = null,
    [property: JsonPropertyName("jobId")] string? JobId = null,
    [property: JsonPropertyName("actualMode")] string? ActualMode = null,
    [property: JsonPropertyName("semanticAvailable")] bool? SemanticAvailable = null,
    [property: JsonPropertyName("degradedReason")] string? DegradedReason = null,
    [property: JsonPropertyName("structuredContent")] object? StructuredContent = null,
    [property: JsonPropertyName("anchor")] object? Anchor = null,
    [property: JsonPropertyName("roots")] object? Roots = null,
    [property: JsonPropertyName("bridgeHints")] object? BridgeHints = null);

public sealed record McpToolDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] object InputSchema);

public sealed record McpInitializeResult(
    [property: JsonPropertyName("protocolVersion")] string ProtocolVersion,
    [property: JsonPropertyName("capabilities")] object Capabilities,
    [property: JsonPropertyName("serverInfo")] McpServerInfo ServerInfo,
    [property: JsonPropertyName("instructions")] string? Instructions = null);

public sealed record McpServerInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version = "2.0.0");

public sealed record McpToolsListResult(
    [property: JsonPropertyName("tools")] IReadOnlyList<McpToolDefinition> Tools);

public sealed record HitAnchor(
    string Kind,
    int? Page = null,
    int? EndPage = null,
    string? Sheet = null,
    string? Range = null,
    int? StartLine = null,
    int? EndLine = null,
    double? StartSec = null,
    double? EndSec = null,
    string? Channel = null);

public sealed record SecondaryHitAnchor(
    HitAnchor Anchor,
    string? Snippet = null);

public sealed record BridgeHint(
    string Term,
    string Kind,
    string ViaPath,
    string? ViaLocation = null);

public sealed record HitProvenance(
    int Hop,
    string BridgeTerm,
    string ViaPath,
    string? ViaLocation = null);

public sealed record FileHit(
    string Path,
    string Kind,
    double Score,
    string MatchType,
    string Excerpt,
    int? Page,
    int? Paragraph,
    string Version,
    HitAnchor? Anchor = null,
    IReadOnlyList<SecondaryHitAnchor>? SecondaryAnchors = null,
    IReadOnlyList<string>? MatchedQueries = null,
    HitProvenance? Provenance = null);

public sealed record FileContextResult(
    string Path,
    int StartLine,
    int LineCount,
    int LinesRead,
    int TotalLines,
    string Version,
    string Content,
    bool Truncated,
    bool TotalLinesExact = true,
    bool IndexStale = false);

public sealed record SearchFilesOutcome(
    IReadOnlyList<FileHit> Hits,
    string RequestedMode,
    string ActualMode,
    bool SemanticAvailable,
    string? DegradedReason = null,
    IReadOnlyList<BridgeHint>? BridgeHints = null,
    bool? Hop2Triggered = null,
    IReadOnlyList<string>? BridgeQueries = null,
    string? EarlyStopReason = null,
    MultiHopStageTimings? Timings = null);

public sealed record DocumentAnchorResult(
    string Path,
    string AnchorKind,
    int? Page,
    int? EndPage,
    string? Sheet,
    string? Range,
    int? StartLine,
    int? EndLine,
    double? StartSec,
    double? EndSec,
    string Version,
    string Content,
    int SegmentCount,
    bool Truncated,
    bool IndexStale);

public sealed record AuthorizedRootInfo(
    string Path,
    string Scope,
    int IndexedFileCount);

public sealed record AuthorizedRootsResult(
    IReadOnlyList<AuthorizedRootInfo> DocRoots,
    IReadOnlyList<AuthorizedRootInfo> CodeRoots,
    IReadOnlyList<string> SkippedFolders,
    IReadOnlyList<string> SkipTypes,
    bool CodeIndexMounted,
    bool PolicyEnforced);

public sealed record IndexStatusResult(
    IReadOnlyList<string> Modalities,
    int FileCount,
    int ChunkCount,
    IReadOnlyDictionary<string, int> StatusDistribution,
    bool LexicalDegraded,
    string RebuildGeneration,
    int MonitoredDirectoryCount,
    string Http,
    string State,
    bool SemanticHostOnline = false,
    bool CodeIndexMounted = false,
    int CodeFileCount = 0,
    int CodeChunkCount = 0);

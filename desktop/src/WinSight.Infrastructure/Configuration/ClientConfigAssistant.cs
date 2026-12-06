using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinSight.Infrastructure.Configuration;

/// <summary>Result of inspecting a client configuration before any write happens.</summary>
public enum ClientTransport { Stdio, Http }

public sealed record ClientConfigPlan(string Path, bool FileExists, bool AlreadyConnected, bool Blocked, string Summary,
    IReadOnlyList<string> Changes, string? BlockReason = null, string? BackupPath = null);

/// <summary>
/// Prepares and applies an MCP entry in a user-chosen client configuration. Nothing is scanned automatically:
/// the caller names the file. Writes are backed up, atomic, and never clobber a different existing entry. The
/// entry carries only the bridge path and --stdio; no token is ever written.
/// </summary>
public sealed class ClientConfigAssistant
{
    public const string ServerKey = "winsight";

    public async Task<ClientConfigPlan> PreviewAsync(string configPath, string bridgePath, ClientTransport transport = ClientTransport.Stdio, int httpPort = 0, CancellationToken cancellationToken = default,
        string? indexPath = null, string? dataDirectory = null, bool replaceExisting = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(bridgePath);
        var full = System.IO.Path.GetFullPath(configPath);
        var bridge = System.IO.Path.GetFullPath(bridgePath);
        var expectedArgs = BuildStdioArgs(indexPath, dataDirectory);
        if (!File.Exists(bridge)) return Blocked(full, false, "The bridge executable does not exist at " + bridge + ".");
        if (transport == ClientTransport.Http && httpPort is < 1024 or > 65535)
            return Blocked(full, File.Exists(full), "An HTTP entry needs a port between 1024 and 65535.");
        if (!File.Exists(full)) return new ClientConfigPlan(full, false, false, false, "A new configuration file will be created.",
            new[] { Entry(transport, bridge, httpPort, expectedArgs) });

        string text;
        try
        {
            text = await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException error)
        {
            return Blocked(full, true, "The file cannot be read: " + error.Message);
        }
        if (string.IsNullOrWhiteSpace(text)) return new ClientConfigPlan(full, true, false, false, "The file is empty; one entry will be added.",
            new[] { Entry(transport, bridge, httpPort, expectedArgs) });

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException error)
        {
            return Blocked(full, true, "The file is not valid JSON, so it will not be touched: " + error.Message);
        }
        if (root is not JsonObject document)
            return Blocked(full, true, "The configuration root is not an object; refusing to rewrite it.");

        var servers = document["mcpServers"] as JsonObject;
        var existing = servers?[ServerKey] as JsonObject;
        if (existing is null)
            return new ClientConfigPlan(full, true, false, false, "One entry will be added; existing entries are preserved.",
                new[] { Entry(transport, bridge, httpPort, expectedArgs) });

        static string? TryString(JsonNode? node) =>
            node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

        if (transport == ClientTransport.Http)
        {
            var expectedUrl = "http://127.0.0.1:" + httpPort + "/mcp/";
            var existingUrl = TryString(existing["url"]);
            var existingHeaders = existing["headers"] as JsonObject;
            var existingAuth = TryString(existingHeaders?["Authorization"]);
            if (string.Equals(existingUrl, expectedUrl, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existingAuth, "Bearer ${WINSIGHT_MCP_TOKEN}", StringComparison.Ordinal))
                return new ClientConfigPlan(full, true, true, false, "Already connected with this HTTP endpoint; nothing to change.", Array.Empty<string>());
            if (replaceExisting)
                return new ClientConfigPlan(full, true, false, false, "Existing entry will be replaced.", new[] { Entry(transport, bridge, httpPort, expectedArgs) });
            return Blocked(full, true, "mcpServers." + ServerKey + " already points somewhere else (" + (existingUrl ?? TryString(existing["command"]) ?? "unknown") + "); it will not be overwritten without an explicit decision.");
        }

        var command = TryString(existing["command"]);
        var args = existing["args"] as JsonArray;
        var sameCommand = string.Equals(command, bridge, StringComparison.OrdinalIgnoreCase);
        var sameArgs = args is not null && args.Count == expectedArgs.Length
            && Enumerable.Range(0, expectedArgs.Length).All(i => string.Equals(TryString(args[i]), expectedArgs[i], StringComparison.Ordinal));
        if (sameCommand && sameArgs)
            return new ClientConfigPlan(full, true, true, false, "Already connected with this bridge; nothing to change.", Array.Empty<string>());
        if (replaceExisting)
            return new ClientConfigPlan(full, true, false, false, "Existing entry will be replaced.", new[] { Entry(transport, bridge, httpPort, expectedArgs) });
        return Blocked(full, true, "mcpServers." + ServerKey + " already points somewhere else (" + (command ?? TryString(existing["url"]) ?? "no command") + "); it will not be overwritten without an explicit decision.");
    }

    public async Task<ClientConfigPlan> ApplyAsync(string configPath, string bridgePath, bool replaceExisting = false,
        ClientTransport transport = ClientTransport.Stdio, int httpPort = 0, CancellationToken cancellationToken = default,
        string? indexPath = null, string? dataDirectory = null)
    {
        var plan = await PreviewAsync(configPath, bridgePath, transport, httpPort, cancellationToken, indexPath, dataDirectory, replaceExisting).ConfigureAwait(false);
        if (plan.Blocked || plan.AlreadyConnected) return plan;
        var full = plan.Path;
        var bridge = System.IO.Path.GetFullPath(bridgePath);
        var expectedArgs = BuildStdioArgs(indexPath, dataDirectory);

        JsonObject document;
        if (!File.Exists(full))
        {
            document = new JsonObject();
        }
        else
        {
            var text = await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false);
            document = string.IsNullOrWhiteSpace(text) ? new JsonObject() : (JsonObject)JsonNode.Parse(text)!;
        }
        if (document["mcpServers"] is not JsonObject servers)
        {
            servers = new JsonObject();
            document["mcpServers"] = servers;
        }
        if (servers[ServerKey] is JsonObject present && !replaceExisting)
            return Blocked(full, true, "mcpServers." + ServerKey + " already exists with different content; pass replaceExisting to overwrite.");
        var argsArray = new JsonArray();
        foreach (var arg in expectedArgs) argsArray.Add(arg);
        servers[ServerKey] = transport == ClientTransport.Http
            ? new JsonObject
            {
                ["url"] = "http://127.0.0.1:" + httpPort + "/mcp/",
                // The placeholder is resolved by the client from the environment; a token is never stored here.
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer ${WINSIGHT_MCP_TOKEN}" },
            }
            : new JsonObject
            {
                ["command"] = bridge,
                ["args"] = argsArray,
            };

        string? backup = null;
        if (File.Exists(full))
        {
            backup = full + ".winsight-backup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8];
            File.Copy(full, backup, overwrite: false);
        }
        var temporary = full + ".winsight-tmp-" + Guid.NewGuid().ToString("N");
        var payload = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(temporary, payload, new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, full, overwrite: true);
        return new ClientConfigPlan(full, true, true, false, "Entry written; no token was stored.", Array.Empty<string>(), null, backup);
    }

    private static string[] BuildStdioArgs(string? indexPath, string? dataDirectory) =>
        !string.IsNullOrWhiteSpace(indexPath) && !string.IsNullOrWhiteSpace(dataDirectory)
            ? ["--index", System.IO.Path.GetFullPath(indexPath), "--data-dir", System.IO.Path.GetFullPath(dataDirectory), "--stdio"]
            : ["--stdio"];

    private static string Entry(ClientTransport transport, string bridge, int httpPort, string[] stdioArgs) =>
        transport == ClientTransport.Http
            ? "add mcpServers." + ServerKey + " -> http://127.0.0.1:" + httpPort + "/mcp/ (Authorization from WINSIGHT_MCP_TOKEN)"
            : "add mcpServers." + ServerKey + " -> " + bridge + " " + string.Join(' ', stdioArgs);

    private static ClientConfigPlan Blocked(string path, bool exists, string reason) =>
        new(path, exists, false, true, "Nothing will be written.", Array.Empty<string>(), reason);
}

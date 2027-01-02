using System.Text;

namespace WinSight.Bridge;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Enforce UTF-8 without BOM for stdio
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        string? indexPath = null;
        string? dataDirectory = null;
        string? pipeName = null;
        string? tokenEnvironment = null;
        var httpPort = 0;

        for (int i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--index" || args[i] == "-i") && i + 1 < args.Length)
            {
                indexPath = args[++i];
            }
            else if ((args[i] == "--data-dir" || args[i] == "-d") && i + 1 < args.Length)
            {
                dataDirectory = args[++i];
            }
            else if (args[i] == "--pipe" && i + 1 < args.Length)
            {
                pipeName = args[++i];
            }
            else if (args[i] == "--pipe-token-env" && i + 1 < args.Length)
            {
                tokenEnvironment = args[++i];
            }
            else if (args[i] == "--http-port" && i + 1 < args.Length)
            {
                // HTTP stays off unless a port is given explicitly.
                if (!int.TryParse(args[++i], out httpPort) || httpPort is < 1024 or > 65535)
                {
                    await Console.Error.WriteLineAsync("[winsight-mcp] --http-port must be an integer between 1024 and 65535.");
                    return 2;
                }
            }
            else if (args[i] == "--stdio")
            {
                // Stdio is the default transport when neither --pipe nor --http-port is set.
            }
            else
            {
                await Console.Error.WriteLineAsync($"[winsight-mcp] Unknown or incomplete argument: '{args[i]}'.");
                return 2;
            }
        }

        if (!string.IsNullOrWhiteSpace(pipeName) && httpPort != 0)
        {
            await Console.Error.WriteLineAsync("[winsight-mcp] --pipe and --http-port cannot be used together.");
            return 2;
        }

        if (string.IsNullOrWhiteSpace(indexPath))
        {
            indexPath = Environment.GetEnvironmentVariable("WINSIGHT_INDEX_PATH");
        }
        bool explicitIndexArg = !string.IsNullOrWhiteSpace(indexPath);

        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            dataDirectory = Environment.GetEnvironmentVariable("WINSIGHT_DATA_DIR");
        }
        bool explicitDataDirArg = !string.IsNullOrWhiteSpace(dataDirectory);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultDataDir = WinSight.Core.WinSightPaths.ResolveDefaultDataDirectory(localAppData);
        var defaultSettingsFile = Path.Combine(defaultDataDir, "settings.json");

        if (string.IsNullOrWhiteSpace(indexPath))
        {
            if (!string.IsNullOrWhiteSpace(dataDirectory))
            {
                var scopedSettings = Path.Combine(Path.GetFullPath(dataDirectory), "settings.json");
                if (File.Exists(scopedSettings))
                {
                    indexPath = TryReadIndexPathFromSettings(scopedSettings) ?? Path.Combine(Path.GetFullPath(dataDirectory), "index", "index.sqlite");
                }
                else
                {
                    indexPath = Path.Combine(Path.GetFullPath(dataDirectory), "index", "index.sqlite");
                }
            }
            else
            {
                if (File.Exists(defaultSettingsFile))
                {
                    indexPath = TryReadIndexPathFromSettings(defaultSettingsFile);
                }
                if (string.IsNullOrWhiteSpace(indexPath))
                {
                    var candidates = new[]
                    {
                        Path.Combine(localAppData, "WinSight", "Data", "index", "index.sqlite"),
                        Path.Combine(localAppData, "WinSight", "NativePreview", "index", "index.sqlite"),
                        Path.Combine(localAppData, "Programs", "WinSight Native Preview", "data", "index", "index.sqlite"),
                        Path.Combine(localAppData, "WinSight", "data", "index", "index.sqlite")
                    };
                    indexPath = candidates.FirstOrDefault(File.Exists) ?? candidates[0];
                }
            }
        }

        indexPath = Path.GetFullPath(indexPath);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            dataDirectory = ResolveDataDirectory(indexPath, defaultDataDir, defaultSettingsFile);
        }
        else
        {
            dataDirectory = Path.GetFullPath(dataDirectory);
        }

        bool requireSettingsFile = !explicitIndexArg || explicitDataDirArg;

        Console.Error.WriteLine($"[winsight-mcp] Selected index path: {indexPath}");

        var stateMachine = new McpBridgeStateMachine();
        var registry = new AllowedFileRegistry();
        string httpStatus = string.IsNullOrWhiteSpace(pipeName) && httpPort != 0 ? $"enabled (127.0.0.1:{httpPort})" : "disabled";
        using var reader = new ReadOnlyIndexReader(indexPath, registry, stateMachine, dataDirectory, requireSettingsFile, httpStatus);
        var toolsHandler = new McpToolsHandler(reader, dataDirectory);
        var server = new McpStdioServer(stateMachine, toolsHandler);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.Error.WriteLine("[winsight-mcp] SIGINT/Ctrl+C received. Initiating graceful shutdown...");
            cts.Cancel();
        };

        try
        {
            if (!string.IsNullOrWhiteSpace(pipeName))
            {
                // The pipe carries the same JSON-RPC payloads as stdio; the token is read from the environment
                // so it never appears in a command line or a log.
                var token = Environment.GetEnvironmentVariable(tokenEnvironment ?? "WINSIGHT_MCP_TOKEN");
                if (string.IsNullOrWhiteSpace(token) || token.Length < 32)
                    throw new InvalidOperationException("A session token of at least 32 characters must be supplied through the environment.");
                stateMachine.TransitionTo(McpBridgeState.Starting);
                stateMachine.TransitionTo(McpBridgeState.Running);
                Console.Error.WriteLine("[winsight-mcp] Bridge is running (named pipe transport).");
                try
                {
                    return await PipeTransport.RunAsync(pipeName, token, (line, session) => server.DispatchAsync(line, cts.Token, session), cts.Token, onClientClosed: registry.RemoveSession).ConfigureAwait(false);
                }
                finally
                {
                    stateMachine.TransitionTo(McpBridgeState.Stopping);
                    stateMachine.TransitionTo(McpBridgeState.Disabled);
                }
            }
            if (httpPort != 0)
            {
                var token = Environment.GetEnvironmentVariable(tokenEnvironment ?? "WINSIGHT_MCP_TOKEN");
                if (string.IsNullOrWhiteSpace(token) || token.Length < 32)
                    throw new InvalidOperationException("HTTP requires a session token of at least 32 characters from the environment.");
                stateMachine.TransitionTo(McpBridgeState.Starting);
                stateMachine.TransitionTo(McpBridgeState.Running);
                Console.Error.WriteLine("[winsight-mcp] Bridge is running (loopback HTTP transport).");
                try
                {
                    return await HttpTransport.RunAsync(httpPort, token, line => server.DispatchAsync(line, cts.Token, "http"), cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    stateMachine.TransitionTo(McpBridgeState.Stopping);
                    stateMachine.TransitionTo(McpBridgeState.Disabled);
                }
            }
            await server.RunAsync(cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[winsight-mcp] Fatal error: {ex}");
            return 1;
        }
    }

    private static string? TryReadIndexPathFromSettings(string settingsFile)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsFile));
            if (doc.RootElement.TryGetProperty("indexDirectory", out var dirProp) || doc.RootElement.TryGetProperty("IndexDirectory", out dirProp))
            {
                var dir = dirProp.GetString();
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    var fullDir = Path.GetFullPath(dir);
                    var docDb = Path.Combine(fullDir, "index.sqlite");
                    if (File.Exists(docDb)) return docDb;
                    var codeDb = Path.Combine(fullDir, "code.sqlite");
                    if (File.Exists(codeDb)) return codeDb;
                }
            }
        }
        catch { }
        return null;
    }

    private static string ResolveDataDirectory(string fullIndexPath, string defaultDataDir, string defaultSettingsFile)
    {
        var indexDir = Path.GetDirectoryName(fullIndexPath);
        if (indexDir is not null && File.Exists(Path.Combine(indexDir, "settings.json")))
            return indexDir;

        var parentDir = indexDir is null ? null : Directory.GetParent(indexDir)?.FullName;
        if (parentDir is not null && File.Exists(Path.Combine(parentDir, "settings.json")))
            return parentDir;

        if (indexDir is not null && File.Exists(defaultSettingsFile))
        {
            var configuredIndex = TryReadIndexPathFromSettings(defaultSettingsFile) is { } p
                ? Path.GetDirectoryName(p)
                : Path.Combine(defaultDataDir, "index");
            if (configuredIndex is not null && string.Equals(
                indexDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                configuredIndex.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            {
                return defaultDataDir;
            }
        }

        return parentDir ?? indexDir ?? fullIndexPath;
    }
}

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Search.MultiHop;
using WinSight.Infrastructure.Storage;

namespace WinSight.Bridge;

public sealed class ReadOnlyIndexReader : IDisposable
{
    private const int MaxSettingsBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16
    };

    private readonly string databasePath;
    private readonly string indexDirectory;
    private readonly string? siblingCodePath;
    private readonly string? dataDirectory;
    private readonly bool requireSettingsFile;
    private readonly string httpStatus;
    private readonly AllowedFileRegistry registry;
    private readonly McpBridgeStateMachine stateMachine;
    private readonly SemaphoreSlim queryGate = new(4, 4);
    private readonly object policySync = new();
    private (DateTime WriteUtc, long Length, AppSettings Settings)? cachedPolicy;

    public string DatabasePath => databasePath;

    public ReadOnlyIndexReader(string databasePath, AllowedFileRegistry registry, McpBridgeStateMachine stateMachine, string? dataDirectory = null, bool requireSettingsFile = false, string httpStatus = "disabled")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        this.databasePath = Path.GetFullPath(databasePath);
        this.indexDirectory = Path.GetDirectoryName(this.databasePath) ?? this.databasePath;
        this.siblingCodePath = string.Equals(Path.GetFileName(this.databasePath), "index.sqlite", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(this.indexDirectory, "code.sqlite")
            : null;
        this.dataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.GetFullPath(dataDirectory);
        this.requireSettingsFile = requireSettingsFile;
        this.httpStatus = string.IsNullOrWhiteSpace(httpStatus) ? "disabled" : httpStatus;
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
        this.stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
    }

    internal AppSettings? EnsureMcpEnabled()
    {
        var settings = TryLoadSettingsSnapshot();
        if (settings is not null && !settings.EnableMcpServer)
        {
            throw new McpException(McpErrors.Unauthorized, "MCP server is disabled in WinSight settings.");
        }
        return settings;
    }

    private AppSettings? TryLoadSettingsSnapshot()
    {
        if (dataDirectory is null)
        {
            if (requireSettingsFile)
                throw new McpException(McpErrors.Unauthorized, "WinSight policy configuration (settings.json) is missing; MCP access denied.");
            return null;
        }
        var settingsPath = Path.Combine(dataDirectory, "settings.json");
        if (!File.Exists(settingsPath))
        {
            if (requireSettingsFile)
                throw new McpException(McpErrors.Unauthorized, "WinSight policy configuration (settings.json) is missing; MCP access denied.");
            return null;
        }

        try
        {
            var fi = new FileInfo(settingsPath);
            if (!fi.Exists)
            {
                if (requireSettingsFile)
                    throw new McpException(McpErrors.Unauthorized, "WinSight policy configuration (settings.json) is missing; MCP access denied.");
                return null;
            }
            DateTime writeUtc = fi.LastWriteTimeUtc;
            long length = fi.Length;

            lock (policySync)
            {
                if (cachedPolicy is { } hit && hit.WriteUtc == writeUtc && hit.Length == length)
                    return hit.Settings;
            }

            using var stream = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = ArrayPool<byte>.Shared.Rent(MaxSettingsBytes + 1);
            try
            {
                int total = 0;
                while (total < MaxSettingsBytes + 1)
                {
                    int read = stream.Read(buffer, total, MaxSettingsBytes + 1 - total);
                    if (read == 0) break;
                    total += read;
                }
                if (total > MaxSettingsBytes)
                    throw new McpException(McpErrors.Unauthorized, "WinSight policy configuration exceeds size limit.");

                var payload = buffer.AsMemory(0, total);
                using (var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 }))
                {
                    JsonSettingsStore.RejectDuplicateProperties(doc.RootElement);
                }
                var loaded = JsonSerializer.Deserialize<AppSettings>(payload.Span, SettingsJson)
                    ?? throw new McpException(McpErrors.Unauthorized, "WinSight policy configuration is null.");
                JsonSettingsStore.Validate(loaded);

                lock (policySync)
                {
                    cachedPolicy = (writeUtc, length, loaded);
                }
                return loaded;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (McpException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new McpException(McpErrors.Unauthorized, $"WinSight policy configuration is unreadable: {ex.Message}", ex);
        }
    }

    private string? TryGetFederatedCodePath() =>
        siblingCodePath is not null && File.Exists(siblingCodePath) ? siblingCodePath : null;

    private bool IsPathAuthorized(string path, AppSettings? settings, bool? isCodeOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string target;
        try { target = PathAuthorization.Canonical(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }

        if (FilePolicy.IsSecret(target)) return false;

        if (settings is null)
        {
            if (requireSettingsFile) return false;
            var dbCanon = PathAuthorization.Canonical(databasePath);
            if (target.Equals(dbCanon, StringComparison.OrdinalIgnoreCase)
                || target.Equals(dbCanon + "-wal", StringComparison.OrdinalIgnoreCase)
                || target.Equals(dbCanon + "-shm", StringComparison.OrdinalIgnoreCase)
                || (siblingCodePath is not null && (
                    target.Equals(PathAuthorization.Canonical(siblingCodePath), StringComparison.OrdinalIgnoreCase)
                    || target.Equals(PathAuthorization.Canonical(siblingCodePath) + "-wal", StringComparison.OrdinalIgnoreCase)
                    || target.Equals(PathAuthorization.Canonical(siblingCodePath) + "-shm", StringComparison.OrdinalIgnoreCase)))
                || string.Equals(Path.GetFileName(target), "maintenance-grant.json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(target), McpSearchIpc.EndpointFileName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }

        if (PathAuthorization.Within(target, PathAuthorization.Canonical(indexDirectory))) return false;
        if (dataDirectory is not null && PathAuthorization.Within(target, PathAuthorization.Canonical(dataDirectory))) return false;
        if (settings.IndexDirectory is { Length: > 0 } configuredIndex && PathAuthorization.Within(target, PathAuthorization.Canonical(configuredIndex)))
            return false;

        bool isCodeIndex = isCodeOverride ?? string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        if (!isCodeIndex && SkipTypesPolicy.MatchesPath(target, settings.SkipTypes))
            return false;

        bool matchesScope = isCodeIndex
            ? PathAuthorization.MatchesScope(target, settings.CodeFolders, settings.CodeSkipped)
            : PathAuthorization.MatchesScope(target, settings.Folders, settings.Skipped);
        if (!matchesScope) return false;

        var roots = isCodeIndex ? settings.CodeFolders : settings.Folders;
        string? matchedRoot = null;
        foreach (var rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            string canonRoot;
            try { canonRoot = PathAuthorization.Canonical(rawRoot); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (PathAuthorization.Within(target, canonRoot) && (matchedRoot is null || canonRoot.Length > matchedRoot.Length))
                matchedRoot = canonRoot;
        }
        if (matchedRoot is null) return false;

        var dir = Path.GetDirectoryName(target);
        while (!string.IsNullOrEmpty(dir) && dir.Length > matchedRoot.Length && PathAuthorization.Within(dir, matchedRoot))
        {
            if (FilePolicy.SkipFolder(dir, isCodeIndex))
                return false;
            var parent = Path.GetDirectoryName(dir);
            if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
            dir = parent;
        }
        return true;
    }

    internal void EnsureDirectoryAuthorizedForMaintenance(string normalizedRoot)
    {
        var settings = TryLoadSettingsSnapshot();
        if (settings is null) return;
        if (PathAuthorization.Within(normalizedRoot, PathAuthorization.Canonical(indexDirectory))
            || (dataDirectory is not null && PathAuthorization.Within(normalizedRoot, PathAuthorization.Canonical(dataDirectory)))
            || (settings.IndexDirectory is { Length: > 0 } configuredIndex && PathAuthorization.Within(normalizedRoot, PathAuthorization.Canonical(configuredIndex))))
        {
            throw new McpException(McpErrors.Unauthorized, "Directory is inside protected WinSight data/index storage.");
        }
        bool authorized = PathAuthorization.MatchesScope(normalizedRoot, settings.Folders, settings.Skipped)
            || PathAuthorization.MatchesScope(normalizedRoot, settings.CodeFolders, settings.CodeSkipped);
        if (!authorized)
            throw new McpException(McpErrors.Unauthorized, "Directory is outside the authorized WinSight folders.");
    }

    private sealed class ConnectionScope(SqliteConnection connection, SemaphoreSlim gate) : IDisposable
    {
        private int released;
        internal SqliteConnection Connection { get; } = connection;

    public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            try { Connection.Dispose(); }
            finally { gate.Release(); }
        }
    }

    private ConnectionScope OpenReadOnlyConnectionScope(CancellationToken ct, string? targetDbPath = null)
    {
        queryGate.Wait(ct);
        try
        {
            return new ConnectionScope(OpenReadOnlyConnection(targetDbPath), queryGate);
        }
        catch
        {
            queryGate.Release();
            throw;
        }
    }

    private SqliteConnection OpenReadOnlyConnection(string? targetDbPath = null)
    {
        string pathToOpen = targetDbPath ?? databasePath;
        if (!File.Exists(pathToOpen))
        {
            throw new McpException(McpErrors.IndexIncompatible, $"Index database '{Path.GetFileName(pathToOpen)}' was not found.");
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = pathToOpen,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            connection.CreateCollation("WINSIGHT_PATH", StringComparer.OrdinalIgnoreCase.Compare);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA query_only=ON; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-16384; PRAGMA mmap_size=0;";
            cmd.ExecuteNonQuery();
            using var verCmd = connection.CreateCommand();
            verCmd.CommandText = "PRAGMA user_version;";
            long userVersion = Convert.ToInt64(verCmd.ExecuteScalar() ?? 0L);
            if (userVersion is not (5 or 6))
                throw new McpException(McpErrors.IndexIncompatible, $"Unsupported index schema version {userVersion}; expected 5 or 6.");
            return connection;
        }
        catch (SqliteException ex)
        {
            connection.Dispose();
            if (ex.SqliteErrorCode == 5 /* SQLITE_BUSY */ || ex.SqliteErrorCode == 6 /* SQLITE_LOCKED */)
            {
                throw new McpException(McpErrors.Busy, $"Index database is busy or locked: {ex.Message}", ex);
            }
            throw new McpException(McpErrors.IndexIncompatible, $"Index database error: {ex.Message}", ex);
        }
    }

    private static readonly char[] SegmentTrimChars =
        ['"', '\'', '“', '”', '‘', '’', '(', ')', '（', '）', '[', ']', '【', '】', '《', '》', ',', '，', '.', '。', ';', '；', ':', '：', '!', '！', '?', '？', '、'];

    private static string[] RawSegmentedTerms(string text)
    {
        if (!NativeSegmenter.IsAvailable) return [];
        var raw = NativeSegmenter.SegmentQuery(text)
            .Select(t => t.Trim(SegmentTrimChars))
            .Where(t => !string.IsNullOrWhiteSpace(t)
                && t != "AND" && t != "OR" && t != "NOT"
                && t.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var content = raw.Where(t => !SearchText.IsCjkFunctionWord(t)).ToArray();
        return content.Length != 0 ? content : raw;
    }

    private static string QuoteFtsTerm(string term) =>
        "\"" + term.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string[] SegmentedTokens(string text) =>
        RawSegmentedTerms(text).Select(QuoteFtsTerm).ToArray();

    /// <summary>Segmented FTS expression for the query; empty when the segmenter is unavailable.</summary>
    private static string SegmentedPattern(string text) => string.Join(" OR ", SegmentedTokens(text));

    private static string SegmentedAndPattern(string text)
    {
        var tokens = SegmentedTokens(text);
        return tokens.Length > 1 ? string.Join(" AND ", tokens) : "";
    }

    public Task<IndexStatusResult> GetIndexStatusAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var policySettings = EnsureMcpEnabled();
            using var scope = OpenReadOnlyConnectionScope(ct);
            var connection = scope.Connection;

            string? nativeFormat = null;
            string? generationId = null;
            string? lexiconSchema = null;

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('native_format', 'generation_id', 'lexicon_schema')";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string key = reader.GetString(0);
                    string val = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    if (key == "native_format") nativeFormat = val;
                    else if (key == "generation_id") generationId = val;
                    else if (key == "lexicon_schema") lexiconSchema = val;
                }
            }

            int fileCount = 0;
            int chunkCount = 0;
            int monitoredDirectoryCount = 0;
            var statusDistribution = new Dictionary<string, int>(StringComparer.Ordinal);
            var modalities = new List<string>();

            if (policySettings is not null)
            {
                var authorizedIds = new HashSet<long>();
                var driveRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT id, path, state FROM files";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        long id = reader.GetInt64(0);
                        string path = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        if (!IsPathAuthorized(path, policySettings)) continue;

                        authorizedIds.Add(id);
                        string st = reader.IsDBNull(2) ? "unknown" : reader.GetString(2);
                        statusDistribution[st] = statusDistribution.TryGetValue(st, out var existingCount) ? existingCount + 1 : 1;
                        fileCount++;
                        int sep = path.IndexOf('\\');
                        if (sep >= 0) driveRoots.Add(path[..(sep + 1)]);
                    }
                }

                monitoredDirectoryCount = driveRoots.Count;
                if (monitoredDirectoryCount == 0 && fileCount > 0) monitoredDirectoryCount = 1;

                if (authorizedIds.Count > 0)
                {
                    long totalChunks = 0;
                    var modalitySet = new HashSet<string>(StringComparer.Ordinal);
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT file, modality, COUNT(*) FROM segments GROUP BY file, modality";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!authorizedIds.Contains(reader.GetInt64(0))) continue;
                        totalChunks += reader.GetInt64(2);
                        if (!reader.IsDBNull(1))
                        {
                            string mod = reader.GetString(1);
                            if (mod.Length > 0) modalitySet.Add(mod);
                        }
                    }
                    chunkCount = (int)Math.Min(int.MaxValue, totalChunks);
                    modalities.AddRange(modalitySet);
                    modalities.Sort(StringComparer.Ordinal);
                }
            }
            else
            {
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT state, count(*) FROM files GROUP BY state";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string st = reader.IsDBNull(0) ? "unknown" : reader.GetString(0);
                        int count = reader.GetInt32(1);
                        statusDistribution[st] = count;
                        fileCount += count;
                    }
                }

                if (fileCount > 500)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT count(*) FROM fts_docsize";
                    chunkCount = Convert.ToInt32(cmd.ExecuteScalar());
                }
                if (chunkCount == 0 && fileCount > 0)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT count(*) FROM segments";
                    chunkCount = Convert.ToInt32(cmd.ExecuteScalar());
                }

                if (fileCount > 500)
                {
                    var kinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT DISTINCT kind FROM files WHERE state IN ('done', 'partial')";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (!reader.IsDBNull(0)) kinds.Add(reader.GetString(0));
                    }
                    if (kinds.Overlaps(["image", "screenshot"])) modalities.Add("image");
                    if (chunkCount > 0) modalities.Add("none");
                    if (kinds.Overlaps(["doc", "pdf", "code"])) modalities.Add("text");
                    if (kinds.Contains("audio")) modalities.Add("audio");
                    modalities.Sort(StringComparer.Ordinal);
                }
                else
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT DISTINCT modality FROM segments WHERE modality IS NOT NULL AND modality != '' ORDER BY modality";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        modalities.Add(reader.GetString(0));
                    }
                }

                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT count(DISTINCT substr(path, 1, instr(path, '\\'))) FROM files WHERE instr(path, '\\') > 0";
                    var res = cmd.ExecuteScalar();
                    monitoredDirectoryCount = res != null && res != DBNull.Value ? Convert.ToInt32(res) : 1;
                    if (monitoredDirectoryCount == 0 && fileCount > 0) monitoredDirectoryCount = 1;
                }
            }

            bool lexicalDegraded = !NativeSegmenter.IsAvailable || lexiconSchema != IndexRebuildCoordinator.LexiconSchema;

            bool codeIndexMounted = false;
            int codeFileCount = 0;
            int codeChunkCount = 0;
            if (TryGetFederatedCodePath() is { } fedCodePath)
            {
                try
                {
                    using var codeScope = OpenReadOnlyConnectionScope(ct, fedCodePath);
                    var codeConn = codeScope.Connection;
                    codeIndexMounted = true;
                    if (policySettings is not null)
                    {
                        var authCodeIds = new HashSet<long>();
                        using (var cmd = codeConn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT id, path, state FROM files";
                            using var rdr = cmd.ExecuteReader();
                            while (rdr.Read())
                            {
                                ct.ThrowIfCancellationRequested();
                                long id = rdr.GetInt64(0);
                                string p = rdr.IsDBNull(1) ? "" : rdr.GetString(1);
                                if (!IsPathAuthorized(p, policySettings, isCodeOverride: true)) continue;
                                authCodeIds.Add(id);
                                string st = rdr.IsDBNull(2) ? "unknown" : rdr.GetString(2);
                                statusDistribution[st] = statusDistribution.TryGetValue(st, out var ec) ? ec + 1 : 1;
                                codeFileCount++;
                            }
                        }
                        if (authCodeIds.Count > 0)
                        {
                            long totalCodeChunks = 0;
                            using var cmd = codeConn.CreateCommand();
                            cmd.CommandText = "SELECT file, modality, COUNT(*) FROM segments GROUP BY file, modality";
                            using var rdr = cmd.ExecuteReader();
                            while (rdr.Read())
                            {
                                ct.ThrowIfCancellationRequested();
                                if (!authCodeIds.Contains(rdr.GetInt64(0))) continue;
                                totalCodeChunks += rdr.GetInt64(2);
                                if (!rdr.IsDBNull(1))
                                {
                                    string mod = rdr.GetString(1);
                                    if (mod.Length > 0 && !modalities.Contains(mod, StringComparer.Ordinal))
                                        modalities.Add(mod);
                                }
                            }
                            codeChunkCount = (int)Math.Min(int.MaxValue, totalCodeChunks);
                        }
                    }
                    else
                    {
                        using (var cmd = codeConn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT state, count(*) FROM files GROUP BY state";
                            using var rdr = cmd.ExecuteReader();
                            while (rdr.Read())
                            {
                                string st = rdr.IsDBNull(0) ? "unknown" : rdr.GetString(0);
                                int c = rdr.GetInt32(1);
                                statusDistribution[st] = statusDistribution.TryGetValue(st, out var ec) ? ec + c : c;
                                codeFileCount += c;
                            }
                        }
                        using (var cmd = codeConn.CreateCommand())
                        {
                            cmd.CommandText = "SELECT count(*) FROM segments";
                            codeChunkCount = Convert.ToInt32(cmd.ExecuteScalar());
                        }
                    }
                    fileCount += codeFileCount;
                    chunkCount = (int)Math.Min(int.MaxValue, (long)chunkCount + codeChunkCount);
                    modalities.Sort(StringComparer.Ordinal);
                }
                catch (McpException) { codeIndexMounted = false; }
                catch (SqliteException) { codeIndexMounted = false; }
            }

            return new IndexStatusResult(
                Modalities: modalities,
                FileCount: fileCount,
                ChunkCount: chunkCount,
                StatusDistribution: statusDistribution,
                LexicalDegraded: lexicalDegraded,
                RebuildGeneration: generationId ?? "initial",
                MonitoredDirectoryCount: monitoredDirectoryCount,
                Http: httpStatus,
                State: stateMachine.CurrentState.ToString(),
                SemanticHostOnline: HostSearchClient.IsEndpointAvailable(dataDirectory, databasePath),
                CodeIndexMounted: codeIndexMounted,
                CodeFileCount: codeFileCount,
                CodeChunkCount: codeChunkCount
            );
        }, ct);
    }

    /// <summary>Weight of one rank in the cross-source reciprocal-rank fusion (same constant family the application uses).</summary>
    private const double RankFusionOffset = 60;
    /// <summary>Upper bound on characters scanned while locating a window and counting lines in one read.</summary>
    private const long MaxScanCharacters = 32L << 20;
    /// <summary>A single line is cut here so a minified or binary-looking file cannot allocate an unbounded string.</summary>
    private const int MaxLineCharacters = 16 * 1024;

    private sealed record LexicalRow(
        string Path,
        double Rank,
        FileHit Hit,
        double Mtime,
        long Size,
        long SegId = 0,
        List<SecondaryHitAnchor>? Secondary = null);

    /// <summary>Escapes a directory for a LIKE pattern: '%' and '_' are legal in Windows paths, '\' is the separator, so '^' escapes.</summary>
    private static string EscapeLike(string value) =>
        value.Replace("^", "^^", StringComparison.Ordinal).Replace("%", "^%", StringComparison.Ordinal).Replace("_", "^_", StringComparison.Ordinal);

    public async Task<IReadOnlyList<FileHit>> SearchFilesAsync(
        string query,
        string? mode = null,
        string? root = null,
        int topK = 8,
        CancellationToken ct = default,
        string? scope = null)
    {
        var outcome = await SearchFilesWithMetadataAsync(query, mode, root, topK, ct, scope).ConfigureAwait(false);
        return outcome.Hits;
    }

    public async Task<SearchFilesOutcome> SearchFilesWithMetadataAsync(
        string query,
        string? mode = null,
        string? root = null,
        int topK = 8,
        CancellationToken ct = default,
        string? scope = null)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(query))
        {
            throw new McpException(McpErrors.ValidationError, "Query cannot be empty or whitespace.");
        }
        if (query.Length > 4096)
        {
            throw new McpException(McpErrors.ValidationError, $"Query length ({query.Length}) exceeds maximum 4096 characters.");
        }
        if (topK < 1 || topK > 20)
        {
            throw new McpException(McpErrors.ValidationError, $"topK ({topK}) must be between 1 and 20.");
        }
        if (mode != null && mode is not ("auto" or "keyword" or "hybrid"))
        {
            throw new McpException(McpErrors.ValidationError, $"mode '{mode}' is invalid; must be 'auto', 'keyword', or 'hybrid'.");
        }
        if (scope != null && scope is not ("all" or "docs" or "code"))
        {
            throw new McpException(McpErrors.ValidationError, $"scope '{scope}' is invalid; must be 'all', 'docs', or 'code'.");
        }

        string effectiveQuery = query.Trim();
        string effectiveScope = scope ?? "all";
        if (effectiveQuery.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
        {
            effectiveScope = "code";
            effectiveQuery = effectiveQuery[5..].Trim();
            if (effectiveQuery.Length == 0)
                throw new McpException(McpErrors.ValidationError, "Query after 'code:' prefix cannot be empty.");
        }

        var policySettings = EnsureMcpEnabled();
        string requestedMode = mode ?? "auto";
        string? degradedReason = null;

        bool primaryIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        string? fedCodePath = TryGetFederatedCodePath();
        bool wantHost = requestedMode == "hybrid"
            || (requestedMode == "auto" && (HostSearchClient.IsEndpointAvailable(dataDirectory, databasePath)
                || (fedCodePath is not null && HostSearchClient.IsEndpointAvailable(dataDirectory, fedCodePath))));

        if (wantHost)
        {
            bool queryPrimary = effectiveScope != "code" || primaryIsCode;
            bool querySiblingCode = !primaryIsCode && effectiveScope != "docs" && fedCodePath is not null
                && (policySettings is null || policySettings.CodeFolders.Count > 0);

            Task<HostHybridAttempt>? docTask = queryPrimary
                ? HostSearchClient.TrySearchHybridAsync(dataDirectory, databasePath, effectiveQuery, root, topK, ct)
                : null;
            Task<HostHybridAttempt>? codeTask = querySiblingCode
                ? HostSearchClient.TrySearchHybridAsync(dataDirectory, fedCodePath!, effectiveQuery, root, topK, ct)
                : null;

            HostHybridAttempt? docAttempt = docTask is not null ? await docTask.ConfigureAwait(false) : null;
            HostHybridAttempt? codeAttempt = codeTask is not null ? await codeTask.ConfigureAwait(false) : null;

            bool docOk = docAttempt?.Response is { Ok: true, SemanticAvailable: true, Hits: not null };
            bool codeOk = codeAttempt?.Response is { Ok: true, SemanticAvailable: true, Hits: not null };

            if (docOk || codeOk)
            {
                var docHits = docOk
                    ? await Task.Run(() => VerifyAndRegisterHostHits(docAttempt!.Response!.Hits!, policySettings, root, topK, ct), ct).ConfigureAwait(false)
                    : [];
                var codeHits = codeOk
                    ? await Task.Run(() => VerifyAndRegisterHostHits(codeAttempt!.Response!.Hits!, policySettings, root, topK, ct), ct).ConfigureAwait(false)
                    : [];

                IReadOnlyList<FileHit> merged = (docHits.Count > 0 && codeHits.Count > 0)
                    ? FuseFileHitLists([docHits, codeHits], topK)
                    : (docHits.Count > 0 ? docHits : codeHits);

                var hints = ExtractBridgeHintsFromHits(effectiveQuery, merged);
                return new SearchFilesOutcome(merged, requestedMode, ActualMode: "hybrid", SemanticAvailable: true, DegradedReason: null, BridgeHints: hints);
            }

            if (requestedMode == "hybrid")
                degradedReason = docAttempt?.DegradedReason ?? codeAttempt?.DegradedReason ?? "desktop_host_offline";
        }

        var lexicalHits = await Task.Run(() => SearchLexicalFederated(policySettings, effectiveQuery, root, topK, effectiveScope, ct), ct).ConfigureAwait(false);
        var lexHints = ExtractBridgeHintsFromHits(effectiveQuery, lexicalHits);
        return new SearchFilesOutcome(lexicalHits, requestedMode, ActualMode: "keyword", SemanticAvailable: false, DegradedReason: degradedReason, BridgeHints: lexHints);
    }

    public async Task<SearchFilesOutcome> SearchFilesBatchWithMetadataAsync(
        IReadOnlyList<string> queries,
        string? mode = null,
        string? root = null,
        int topK = 8,
        CancellationToken ct = default,
        string? scope = null)
    {
        if (queries is null || queries.Count == 0)
            throw new McpException(McpErrors.ValidationError, "At least one query is required.");

        var cleaned = new List<string>(Math.Min(4, queries.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in queries)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string t = raw.Trim();
            if (t.Length > 4096)
                throw new McpException(McpErrors.ValidationError, $"Query length ({t.Length}) exceeds maximum 4096 characters.");
            if (seen.Add(t))
                cleaned.Add(t);
        }
        if (cleaned.Count == 0)
            throw new McpException(McpErrors.ValidationError, "At least one non-empty query is required.");
        if (cleaned.Count > 4)
            throw new McpException(McpErrors.ValidationError, "At most 4 queries are allowed per batch search_files call.");

        if (cleaned.Count == 1)
            return await SearchFilesWithMetadataAsync(cleaned[0], mode, root, topK, ct, scope).ConfigureAwait(false);

        int perQueryTopK = Math.Clamp(topK, 1, 20);
        var tasks = cleaned.Select(q => SearchFilesWithMetadataAsync(q, mode, root, perQueryTopK, ct, scope)).ToArray();
        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var fused = new Dictionary<string, (FileHit Hit, double Score, List<string> Matched, List<SecondaryHitAnchor> Secondary)>(comparer);
        bool anySemantic = false;
        string? degradedReason = null;

        for (int qi = 0; qi < outcomes.Length; qi++)
        {
            var outcome = outcomes[qi];
            string qText = cleaned[qi];
            if (outcome.SemanticAvailable) anySemantic = true;
            degradedReason ??= outcome.DegradedReason;

            for (int ri = 0; ri < outcome.Hits.Count; ri++)
            {
                var h = outcome.Hits[ri];
                double contrib = 1.0 / (RankFusionOffset + ri + 1);
                if (!fused.TryGetValue(h.Path, out var existing))
                {
                    var sec = h.SecondaryAnchors is { Count: > 0 } ? new List<SecondaryHitAnchor>(h.SecondaryAnchors) : new List<SecondaryHitAnchor>();
                    fused[h.Path] = (h, contrib, [qText], sec);
                }
                else
                {
                    if (!existing.Matched.Contains(qText, StringComparer.OrdinalIgnoreCase))
                        existing.Matched.Add(qText);
                    if (h.SecondaryAnchors is { Count: > 0 })
                    {
                        foreach (var s in h.SecondaryAnchors)
                        {
                            if (existing.Secondary.Count >= 3) break;
                            if (!existing.Secondary.Any(e => Equals(e.Anchor, s.Anchor)))
                                existing.Secondary.Add(s);
                        }
                    }
                    var bestHit = existing.Hit.Score >= h.Score ? existing.Hit : h;
                    fused[h.Path] = (bestHit, existing.Score + contrib, existing.Matched, existing.Secondary);
                }
            }
        }

        double maxPossible = outcomes.Length / (RankFusionOffset + 1);
        var merged = fused.Values
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Hit.Score)
            .ThenBy(x => x.Hit.Path, StringComparer.Ordinal)
            .Take(topK)
            .Select(x => x.Hit with
            {
                Score = maxPossible > 0 ? Math.Round(Math.Clamp(x.Score / maxPossible, 0.0, 1.0), 4) : 0,
                MatchedQueries = x.Matched,
                SecondaryAnchors = x.Secondary.Count > 0 ? x.Secondary : x.Hit.SecondaryAnchors
            })
            .ToArray();

        string combinedQuery = string.Join(" ", cleaned);
        var hints = ExtractBridgeHintsFromHits(combinedQuery, merged);
        string requestedMode = mode ?? "auto";
        return new SearchFilesOutcome(
            Hits: merged,
            RequestedMode: requestedMode,
            ActualMode: anySemantic ? "hybrid" : "keyword",
            SemanticAvailable: anySemantic,
            DegradedReason: anySemantic ? null : degradedReason,
            BridgeHints: hints);
    }

    public async Task<SearchFilesOutcome> SearchMultiHopWithMetadataAsync(
        string query,
        string? mode = null,
        string? root = null,
        int topK = 8,
        int maxBridgeQueries = 4,
        CancellationToken ct = default,
        string? scope = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query))
            throw new McpException(McpErrors.ValidationError, "Query cannot be empty or whitespace.");
        if (query.Length > 4096)
            throw new McpException(McpErrors.ValidationError, $"Query length ({query.Length}) exceeds maximum 4096 characters.");
        if (topK is < 1 or > 20)
            throw new McpException(McpErrors.ValidationError, $"topK ({topK}) must be between 1 and 20.");
        if (maxBridgeQueries is < 1 or > 4)
            throw new McpException(McpErrors.ValidationError, $"maxBridgeQueries ({maxBridgeQueries}) must be between 1 and 4.");
        if (mode != null && mode is not ("auto" or "keyword" or "hybrid"))
            throw new McpException(McpErrors.ValidationError, $"mode '{mode}' is invalid; must be 'auto', 'keyword', or 'hybrid'.");
        if (scope != null && scope is not ("all" or "docs" or "code"))
            throw new McpException(McpErrors.ValidationError, $"scope '{scope}' is invalid; must be 'all', 'docs', or 'code'.");

        string effectiveQuery = query.Trim();
        string effectiveScope = scope ?? "all";
        if (effectiveQuery.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
        {
            effectiveScope = "code";
            effectiveQuery = effectiveQuery[5..].Trim();
            if (effectiveQuery.Length == 0)
                throw new McpException(McpErrors.ValidationError, "Query after 'code:' prefix cannot be empty.");
        }

        var policySettings = EnsureMcpEnabled();
        string requestedMode = mode ?? "auto";
        string? degradedReason = null;

        bool primaryIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        bool includeCodeFed = effectiveScope == "all" && !primaryIsCode && TryGetFederatedCodePath() is not null;
        string targetDbForHost = effectiveScope == "code" && !primaryIsCode && TryGetFederatedCodePath() is { } fedCode
            ? fedCode
            : databasePath;

        bool wantHost = requestedMode == "hybrid"
            || (requestedMode == "auto" && HostSearchClient.IsEndpointAvailable(dataDirectory, targetDbForHost));

        if (wantHost)
        {
            var attempt = await HostSearchClient.TrySearchMultiHopAsync(
                dataDirectory, targetDbForHost, effectiveQuery, root, topK, maxBridgeQueries, includeCodeFed, ct).ConfigureAwait(false);
            if (attempt.Response is { Ok: true, SemanticAvailable: true, Hits: { } hostHits })
            {
                var verified = await Task.Run(() => VerifyAndRegisterHostHits(hostHits, policySettings, root, topK, ct), ct).ConfigureAwait(false);
                var hostHints = ExtractBridgeHintsFromHits(effectiveQuery, verified);
                return new SearchFilesOutcome(
                    verified,
                    requestedMode,
                    ActualMode: "hybrid",
                    SemanticAvailable: true,
                    DegradedReason: null,
                    BridgeHints: hostHints,
                    Hop2Triggered: attempt.Response.Hop2Triggered,
                    BridgeQueries: attempt.Response.BridgeQueries,
                    EarlyStopReason: attempt.Response.EarlyStopReason,
                    Timings: attempt.Response.Timings);
            }
            if (requestedMode == "hybrid")
                degradedReason = attempt.DegradedReason ?? "desktop_host_offline";
        }

        // Offline / keyword read-only 2-hop execution inside the MCP bridge.
        var offlineOutcome = await Task.Run(() =>
            ExecuteOfflineMultiHop(policySettings, effectiveQuery, root, topK, maxBridgeQueries, effectiveScope, ct), ct).ConfigureAwait(false);
        return offlineOutcome with { RequestedMode = requestedMode, DegradedReason = degradedReason };
    }

    private SearchFilesOutcome ExecuteOfflineMultiHop(
        AppSettings? policySettings,
        string query,
        string? root,
        int topK,
        int maxBridgeQueries,
        string effectiveScope,
        CancellationToken ct)
    {
        long tHop1 = System.Diagnostics.Stopwatch.GetTimestamp();
        var hop1Hits = SearchLexicalFederated(policySettings, query, root, Math.Max(topK, 12), effectiveScope, ct);
        var (latin, cjk) = SearchText.LexicalTerms(query);
        var intent = QueryIntentClassifier.Classify(query, null, latin.Concat(cjk).ToArray());

        var hop1AsSearchHits = hop1Hits.Select(h => new SearchHit(
            FileId: 0,
            Path: h.Path,
            Kind: h.Kind,
            Score: h.Score,
            MatchType: h.MatchType,
            Excerpt: h.Excerpt,
            Location: h.Page ?? h.Anchor?.StartLine ?? h.Anchor?.StartSec)).ToArray();

        var decision = HopSufficiencyGate.Evaluate(query, hop1AsSearchHits, intent);
        double hop1Ms = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(tHop1).TotalMilliseconds, 2);
        if (decision.ShouldEarlyStop)
        {
            var boundedEarly = hop1Hits.Take(topK).ToArray();
            return new SearchFilesOutcome(
                boundedEarly, "keyword", "keyword", false, null,
                BridgeHints: ExtractBridgeHintsFromHits(query, boundedEarly),
                Hop2Triggered: false,
                BridgeQueries: [],
                EarlyStopReason: decision.Reason,
                Timings: new MultiHopStageTimings(hop1Ms, 0, 0, 0));
        }

        long tBridge = System.Diagnostics.Stopwatch.GetTimestamp();
        var evidence = hop1Hits
            .Take(5)
            .Where(h => !string.IsNullOrWhiteSpace(h.Excerpt))
            .Select(h => (h.Path, FormatHitLocation(h.Anchor, h.Page), h.Excerpt))
            .ToArray();

        var selectedSignals = new List<BridgeSignal>(maxBridgeQueries);
        var seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sig in BridgeSignalExtractor.ExtractDeterministicSignals(query, evidence, maxBridgeQueries))
        {
            if (seenTerms.Add(sig.Term)) selectedSignals.Add(sig);
            if (selectedSignals.Count >= maxBridgeQueries) break;
        }

        int entityAllowance = selectedSignals.Count switch
        {
            0 => maxBridgeQueries,
            1 => Math.Min(1, maxBridgeQueries - 1),
            _ => 0
        };
        if (entityAllowance > 0)
        {
            var entities = BridgeSignalExtractor.ExtractSalientEntitySignals(
                query,
                evidence,
                terms => EstimateBridgeTermDfsReadOnly(terms, effectiveScope, ct),
                seenTerms,
                maxSignals: entityAllowance);
            foreach (var sig in entities)
            {
                if (seenTerms.Add(sig.Term)) selectedSignals.Add(sig);
                if (selectedSignals.Count >= maxBridgeQueries) break;
            }
        }
        double bridgeMs = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(tBridge).TotalMilliseconds, 2);

        if (selectedSignals.Count == 0)
        {
            var boundedFallback = hop1Hits.Take(topK).ToArray();
            return new SearchFilesOutcome(
                boundedFallback, "keyword", "keyword", false, null,
                BridgeHints: ExtractBridgeHintsFromHits(query, boundedFallback),
                Hop2Triggered: false,
                BridgeQueries: [],
                EarlyStopReason: "no_bridge_signals",
                Timings: new MultiHopStageTimings(hop1Ms, bridgeMs, 0, 0));
        }

        long tHop2 = System.Diagnostics.Stopwatch.GetTimestamp();

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var hop1TopPaths = hop1Hits.Take(5).Select(h => h.Path).ToHashSet(comparer);
        var fused = new Dictionary<string, (FileHit Hit, double Score, int Hop2Count, double BestPriority, HitProvenance? Prov)>(comparer);

        for (int i = 0; i < hop1Hits.Count; i++)
        {
            var h = hop1Hits[i];
            double scale = 0.55 + 0.45 * Math.Clamp(h.Score, 0.0, 1.0);
            fused[h.Path] = (h, scale / (40.0 + i + 1), 0, 0.0, null);
        }

        using var hop2Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hop2Cts.CancelAfter(1200);

        var probeResults = new (BridgeSignal Signal, IReadOnlyList<FileHit> Hits)[selectedSignals.Count];
        Parallel.For(0, selectedSignals.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, selectedSignals.Count) }, i =>
        {
            var sig = selectedSignals[i];
            if (hop2Cts.IsCancellationRequested)
            {
                probeResults[i] = (sig, []);
                return;
            }
            string probeScope = sig.Kind is "citation" or "clause" && effectiveScope == "all"
                ? "docs"
                : effectiveScope;
            try
            {
                var hits = SearchLexicalFederated(policySettings, sig.Term, root, 10, probeScope, hop2Cts.Token, fastProbe: true);
                probeResults[i] = (sig, hits);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                probeResults[i] = (sig, []);
            }
            catch (McpException) { probeResults[i] = (sig, []); }
            catch (SqliteException) { probeResults[i] = (sig, []); }
        });
        ct.ThrowIfCancellationRequested();

        foreach (var (sig, hop2Hits) in probeResults)
        {
            if (hop2Hits.Count == 0) continue;
            int rank = 0;
            foreach (var h in hop2Hits)
            {
                if (string.Equals(h.Path, sig.ViaPath, StringComparison.OrdinalIgnoreCase)) continue;
                var prov = new HitProvenance(2, sig.Term, sig.ViaPath, sig.ViaLocation);
                double contrib = (1.35 * sig.Priority) / (30.0 + rank + 1);
                bool isNovel = !hop1TopPaths.Contains(h.Path);

                if (fused.TryGetValue(h.Path, out var existing))
                {
                    double nextScore = existing.Score + contrib;
                    var bestProv = sig.Priority > existing.BestPriority ? prov : existing.Prov;
                    double bestPri = Math.Max(existing.BestPriority, sig.Priority);
                    var nextHit = isNovel && (existing.Hit.Provenance is null || sig.Priority >= existing.BestPriority)
                        ? h with { Provenance = prov }
                        : existing.Hit;
                    fused[h.Path] = (nextHit, nextScore, existing.Hop2Count + 1, bestPri, bestProv);
                }
                else
                {
                    double boost = isNovel && sig.Priority >= 0.85 ? 1.15 : 1.0;
                    fused[h.Path] = (h with { Provenance = prov }, contrib * boost, 1, sig.Priority, prov);
                }
                rank++;
            }
        }

        var rankedList = fused.Values
            .Select(x =>
            {
                double s = x.Hop2Count >= 2 && !hop1TopPaths.Contains(x.Hit.Path) ? x.Score * 1.15 : x.Score;
                var h = x.Prov is not null && x.Hit.Provenance is null && !hop1TopPaths.Contains(x.Hit.Path)
                    ? x.Hit with { Provenance = x.Prov }
                    : x.Hit;
                return (Hit: h, Score: s);
            })
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Hit.Path, StringComparer.Ordinal)
            .Take(topK)
            .ToArray();

        double maxScore = rankedList.Length > 0 && rankedList[0].Score > 0 ? rankedList[0].Score : 1.0;
        var finalHits = rankedList
            .Select(x => x.Hit with { Score = Math.Round(Math.Clamp(x.Score / maxScore, 0.0, 1.0), 4) })
            .ToArray();

        double hop2Ms = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(tHop2).TotalMilliseconds, 2);
        return new SearchFilesOutcome(
            finalHits,
            "keyword",
            "keyword",
            false,
            null,
            BridgeHints: ExtractBridgeHintsFromHits(query, finalHits),
            Hop2Triggered: true,
            BridgeQueries: selectedSignals.Select(s => s.Term).ToArray(),
            EarlyStopReason: null,
            Timings: new MultiHopStageTimings(hop1Ms, bridgeMs, hop2Ms, 0));
    }

    private IReadOnlyDictionary<string, int> EstimateBridgeTermDfsReadOnly(
        IReadOnlyList<string> terms,
        string effectiveScope,
        CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(terms.Count, StringComparer.OrdinalIgnoreCase);
        if (terms.Count == 0) return counts;

        bool primaryIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        string? fedCodePath = TryGetFederatedCodePath();
        var dbs = new List<string>(2);
        if (effectiveScope != "code" || primaryIsCode) dbs.Add(databasePath);
        if (!primaryIsCode && effectiveScope != "docs" && fedCodePath is not null) dbs.Add(fedCodePath);

        const int cap = BridgeSignalExtractor.MaxRareEntityDf + 1;
        foreach (var dbPath in dbs)
        {
            try
            {
                using var scope = OpenReadOnlyConnectionScope(ct, dbPath);
                var conn = scope.Connection;
                bool hasFtsSeg;
                using (var sc = conn.CreateCommand())
                {
                    sc.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='fts_seg'";
                    hasFtsSeg = Convert.ToInt64(sc.ExecuteScalar()) > 0;
                }
                using var ftsCmd = conn.CreateCommand();
                ftsCmd.CommandText = "SELECT COUNT(*) FROM (SELECT rowid FROM fts WHERE fts MATCH $tok LIMIT $cap)";
                var tokParam = ftsCmd.CreateParameter();
                tokParam.ParameterName = "$tok";
                ftsCmd.Parameters.Add(tokParam);
                ftsCmd.Parameters.AddWithValue("$cap", cap);

                SqliteCommand? segCmd = null;
                SqliteParameter? segParam = null;
                if (hasFtsSeg)
                {
                    segCmd = conn.CreateCommand();
                    segCmd.CommandText = "SELECT COUNT(*) FROM (SELECT rowid FROM fts_seg WHERE fts_seg MATCH $tok LIMIT $cap)";
                    segParam = segCmd.CreateParameter();
                    segParam.ParameterName = "$tok";
                    segCmd.Parameters.Add(segParam);
                    segCmd.Parameters.AddWithValue("$cap", cap);
                }
                try
                {
                    foreach (var term in terms)
                    {
                        ct.ThrowIfCancellationRequested();
                        string escaped = "\"" + term.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                        int c = 0;
                        try
                        {
                            tokParam.Value = escaped;
                            c = Convert.ToInt32(ftsCmd.ExecuteScalar() ?? 0);
                        }
                        catch (SqliteException) { }
                        if (segCmd is not null && segParam is not null && c < cap && SearchText.ContainsCjk(term))
                        {
                            try
                            {
                                segParam.Value = escaped;
                                int sc2 = Convert.ToInt32(segCmd.ExecuteScalar() ?? 0);
                                if (sc2 > c) c = sc2;
                            }
                            catch (SqliteException) { }
                        }
                        counts[term] = counts.TryGetValue(term, out int prev) ? Math.Min(cap, prev + c) : c;
                    }
                }
                finally
                {
                    segCmd?.Dispose();
                }
            }
            catch (McpException) { }
            catch (SqliteException) { }
        }
        return counts;
    }

    private static IReadOnlyList<FileHit> FuseFileHitLists(IReadOnlyList<IReadOnlyList<FileHit>> lists, int topK)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var fused = new Dictionary<string, (FileHit Hit, double Score)>(comparer);
        foreach (var list in lists)
        {
            for (int i = 0; i < list.Count; i++)
            {
                double contrib = 1.0 / (RankFusionOffset + i + 1);
                var h = list[i];
                fused[h.Path] = fused.TryGetValue(h.Path, out var existing)
                    ? (existing.Hit.Score >= h.Score ? existing.Hit : h, existing.Score + contrib)
                    : (h, contrib);
            }
        }
        double best = lists.Count / (RankFusionOffset + 1);
        return fused.Values
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Hit.Score)
            .ThenBy(x => x.Hit.Path, StringComparer.Ordinal)
            .Take(topK)
            .Select(x => x.Hit with { Score = best > 0 ? Math.Round(Math.Clamp(x.Score / best, 0.0, 1.0), 4) : 0 })
            .ToArray();
    }

    private static IReadOnlyList<BridgeHint>? ExtractBridgeHintsFromHits(string query, IReadOnlyList<FileHit> hits)
    {
        if (hits.Count == 0) return null;
        var evidence = new List<(string Path, string? Location, string Excerpt)>(hits.Count * 2);
        foreach (var h in hits.Take(5))
        {
            if (!string.IsNullOrWhiteSpace(h.Excerpt))
                evidence.Add((h.Path, FormatHitLocation(h.Anchor, h.Page), h.Excerpt));
            if (h.SecondaryAnchors is { Count: > 0 })
            {
                foreach (var sa in h.SecondaryAnchors)
                {
                    if (!string.IsNullOrWhiteSpace(sa.Snippet))
                        evidence.Add((h.Path, FormatHitLocation(sa.Anchor, sa.Anchor.Page), sa.Snippet));
                }
            }
        }
        if (evidence.Count == 0) return null;
        var signals = BridgeSignalExtractor.ExtractDeterministicSignals(query, evidence, maxSignals: 6);
        if (signals.Count == 0) return null;
        return signals.Select(s => new BridgeHint(s.Term, s.Kind, s.ViaPath, s.ViaLocation)).ToArray();
    }

    private static string? FormatHitLocation(HitAnchor? anchor, int? page) => anchor switch
    {
        { Kind: "code_lines", StartLine: > 0 } a => a.EndLine is > 0 && a.EndLine != a.StartLine ? $"L{a.StartLine}-{a.EndLine}" : $"L{a.StartLine}",
        { Kind: "media_time", StartSec: not null } a => $"{a.StartSec:F0}s" + (a.EndSec is not null ? $"-{a.EndSec:F0}s" : ""),
        { Kind: "sheet_range", Sheet: { Length: > 0 } sh } a => string.IsNullOrEmpty(a.Range) ? sh : $"{sh}!{a.Range}",
        { Page: > 0 } a => $"p.{a.Page}",
        _ => page is > 0 ? $"p.{page}" : null
    };

    private IReadOnlyList<FileHit> VerifyAndRegisterHostHits(
        IReadOnlyList<McpHostSearchHit> hostHits,
        AppSettings? policySettings,
        string? root,
        int topK,
        CancellationToken ct)
    {
        if (hostHits.Count == 0) return [];

        string? canonRoot = null;
        if (!string.IsNullOrWhiteSpace(root))
        {
            try { canonRoot = PathAuthorization.Canonical(root); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return []; }
        }

        double maxRawScore = 0;
        foreach (var h in hostHits)
        {
            if (h.Score > maxRawScore) maxRawScore = h.Score;
        }
        double divisor = maxRawScore > 1.0 ? maxRawScore : 1.0;

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var results = new List<FileHit>(Math.Min(topK, hostHits.Count));

        string? fedCodePath = TryGetFederatedCodePath();
        using var scope = OpenReadOnlyConnectionScope(ct);
        using var cmd = scope.Connection.CreateCommand();
        cmd.CommandText = "SELECT mtime, size, kind FROM files WHERE path = $path";
        var pathParam = cmd.CreateParameter();
        pathParam.ParameterName = "$path";
        cmd.Parameters.Add(pathParam);

        using var codeScope = fedCodePath is not null ? OpenReadOnlyConnectionScope(ct, fedCodePath) : null;
        using var codeCmd = codeScope?.Connection.CreateCommand();
        SqliteParameter? codePathParam = null;
        if (codeCmd is not null)
        {
            codeCmd.CommandText = "SELECT mtime, size, kind FROM files WHERE path = $path";
            codePathParam = codeCmd.CreateParameter();
            codePathParam.ParameterName = "$path";
            codeCmd.Parameters.Add(codePathParam);
        }

        foreach (var hit in hostHits)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(hit.Path)) continue;

            if (canonRoot is not null)
            {
                string canonHit;
                try { canonHit = PathAuthorization.Canonical(hit.Path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (!PathAuthorization.Within(canonHit, canonRoot)) continue;
            }

            if (!seen.Add(hit.Path)) continue;

            bool matched = false;
            double mtime = 0;
            long size = 0;
            string dbKind = hit.Kind ?? "file";

            if (IsPathAuthorized(hit.Path, policySettings, isCodeOverride: null))
            {
                pathParam.Value = hit.Path;
                using var dbReader = cmd.ExecuteReader();
                if (dbReader.Read())
                {
                    matched = true;
                    mtime = dbReader.IsDBNull(0) ? 0 : dbReader.GetDouble(0);
                    size = dbReader.IsDBNull(1) ? 0 : dbReader.GetInt64(1);
                    dbKind = dbReader.IsDBNull(2) ? dbKind : dbReader.GetString(2);
                }
            }

            if (!matched && codeCmd is not null && codePathParam is not null && IsPathAuthorized(hit.Path, policySettings, isCodeOverride: true))
            {
                codePathParam.Value = hit.Path;
                using var codeReader = codeCmd.ExecuteReader();
                if (codeReader.Read())
                {
                    matched = true;
                    mtime = codeReader.IsDBNull(0) ? 0 : codeReader.GetDouble(0);
                    size = codeReader.IsDBNull(1) ? 0 : codeReader.GetInt64(1);
                    dbKind = codeReader.IsDBNull(2) ? "code" : codeReader.GetString(2);
                }
            }

            if (!matched) continue;

            string version = FormattableString.Invariant($"{mtime:F6}:{size}");
            double normalizedScore = Math.Round(Math.Clamp(hit.Score / divisor, 0.0, 1.0), 4);
            string excerpt = hit.Excerpt ?? string.Empty;
            if (excerpt.Length > 600) excerpt = excerpt[..600];

            string effectiveKind = string.IsNullOrWhiteSpace(hit.Kind) ? dbKind : hit.Kind;
            HitAnchor anchor = effectiveKind switch
            {
                "code" => new HitAnchor("code_lines", StartLine: hit.Page, EndLine: hit.Paragraph),
                "audio" or "video" => new HitAnchor("media_time", StartSec: hit.Page, EndSec: hit.Paragraph),
                _ when !string.IsNullOrWhiteSpace(hit.Sheet) => new HitAnchor("sheet_range", Sheet: hit.Sheet, Range: hit.Range),
                _ when hit.AnchorKind == "slide" => new HitAnchor("slide", Page: hit.Page, EndPage: hit.Paragraph),
                _ => new HitAnchor(hit.Page is > 0 ? "pdf_page" : "paragraph", Page: hit.Page, EndPage: hit.Paragraph)
            };

            IReadOnlyList<SecondaryHitAnchor>? secondary = hit.SecondaryAnchors is { Count: > 0 }
                ? hit.SecondaryAnchors.Take(3).Select(sa => new SecondaryHitAnchor(
                    new HitAnchor(sa.Kind, sa.Page, sa.EndPage, sa.Sheet, sa.Range, sa.StartLine, sa.EndLine, sa.StartSec, sa.EndSec),
                    sa.Snippet)).ToArray()
                : null;

            HitProvenance? provenance = null;
            if (hit.Hop is > 1 && !string.IsNullOrWhiteSpace(hit.BridgeTerm) && !string.IsNullOrWhiteSpace(hit.ViaPath))
            {
                bool viaAuthorized = IsPathAuthorized(hit.ViaPath, policySettings, isCodeOverride: null)
                    || (fedCodePath is not null && IsPathAuthorized(hit.ViaPath, policySettings, isCodeOverride: true));
                provenance = new HitProvenance(
                    Hop: hit.Hop.Value,
                    BridgeTerm: hit.BridgeTerm,
                    ViaPath: viaAuthorized ? hit.ViaPath : "[redacted]",
                    ViaLocation: viaAuthorized ? hit.ViaLocation : null);
            }

            var fileHit = new FileHit(
                Path: hit.Path,
                Kind: effectiveKind,
                Score: normalizedScore,
                MatchType: string.IsNullOrWhiteSpace(hit.MatchType) ? "hybrid" : hit.MatchType,
                Excerpt: excerpt,
                Page: effectiveKind is "code" or "audio" or "video" ? null : hit.Page,
                Paragraph: effectiveKind is "code" or "audio" or "video" ? null : hit.Paragraph,
                Version: version,
                Anchor: anchor,
                SecondaryAnchors: secondary,
                Provenance: provenance
            );

            results.Add(fileHit);
            registry.Register(fileHit.Path, fileHit.Version, mtime, size);
            if (results.Count >= topK) break;
        }

        return results;
    }

    private IReadOnlyList<FileHit> SearchLexicalFederated(
        AppSettings? policySettings,
        string query,
        string? root,
        int topK,
        string effectiveScope,
        CancellationToken ct,
        bool fastProbe = false)
    {
        bool primaryIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        string? fedCodePath = TryGetFederatedCodePath();
        bool queryPrimary = effectiveScope != "code" || primaryIsCode;
        bool querySiblingCode = !primaryIsCode && effectiveScope != "docs" && fedCodePath is not null
            && (policySettings is null || policySettings.CodeFolders.Count > 0);

        if (queryPrimary && !querySiblingCode)
            return SearchLexicalInternal(policySettings, query, root, topK, ct, databasePath, primaryIsCode, fastProbe);
        if (!queryPrimary && querySiblingCode)
            return SearchLexicalInternal(policySettings, query, root, topK, ct, fedCodePath!, isCodeDb: true, fastProbe);
        if (!queryPrimary && !querySiblingCode)
            return [];

        var docHits = SearchLexicalInternal(policySettings, query, root, topK, ct, databasePath, isCodeDb: false, fastProbe);
        IReadOnlyList<FileHit> codeHits;
        try
        {
            codeHits = SearchLexicalInternal(policySettings, query, root, topK, ct, fedCodePath!, isCodeDb: true, fastProbe);
        }
        catch (McpException) { codeHits = []; }
        catch (SqliteException) { codeHits = []; }

        if (codeHits.Count == 0) return docHits;
        if (docHits.Count == 0) return codeHits;

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var fused = new Dictionary<string, (FileHit Hit, double Score)>(comparer);
        foreach (var list in new[] { docHits, codeHits })
        {
            for (int i = 0; i < list.Count; i++)
            {
                double contrib = 1.0 / (RankFusionOffset + i + 1);
                var h = list[i];
                fused[h.Path] = fused.TryGetValue(h.Path, out var existing)
                    ? (existing.Hit.Score >= h.Score ? existing.Hit : h, existing.Score + contrib)
                    : (h, contrib);
            }
        }
        double best = 2.0 / (RankFusionOffset + 1);
        return fused.Values
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Hit.Score)
            .ThenBy(x => x.Hit.Path, StringComparer.Ordinal)
            .Take(topK)
            .Select(x => x.Hit with { Score = best > 0 ? Math.Round(Math.Clamp(x.Score / best, 0.0, 1.0), 4) : 0 })
            .ToArray();
    }

    private IReadOnlyList<FileHit> SearchLexicalInternal(
        AppSettings? policySettings,
        string query,
        string? root,
        int topK,
        CancellationToken ct,
        string? targetDbPath = null,
        bool? isCodeDb = null,
        bool fastProbe = false)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = OpenReadOnlyConnectionScope(ct, targetDbPath);
        var connection = scope.Connection;

            // Build FTS query using shared normalization so full-width/accented/case inputs match the indexed FTS5 terms.
            string trimmed = query.Trim();
            var normalizedQuery = SearchText.Normalize(trimmed);
            var parts = (normalizedQuery.Length != 0 ? normalizedQuery : trimmed).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string ftsPattern = string.Join(" ", parts.Select(QuoteFtsTerm));

            // Two lexical channels, supporting both Schema6 unified fts(name,body,seg) and legacy Schema5 fts+fts_seg.
            bool hasFtsSeg;
            using (var schemaCmd = connection.CreateCommand())
            {
                schemaCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='fts_seg'";
                hasFtsSeg = Convert.ToInt64(schemaCmd.ExecuteScalar()) > 0;
            }

            var rawTerms = RawSegmentedTerms(trimmed);
            var quotedTerms = rawTerms.Select(QuoteFtsTerm).ToArray();
            var tier1Sources = new List<(string table, string pattern)>(2);
            var tier2Sources = new List<(string table, string pattern)>(1);
            var tier3Sources = new List<(string table, string pattern)>(1);

            string segTable = hasFtsSeg ? "fts_seg" : "fts";
            string segPrefix = hasFtsSeg ? string.Empty : "seg : ";
            if (hasFtsSeg)
            {
                if (ftsPattern.Length != 0) tier1Sources.Add(("fts", ftsPattern));
            }
            else
            {
                if (ftsPattern.Length != 0) tier1Sources.Add(("fts", $"{{name body}} : ({ftsPattern})"));
            }

            if (quotedTerms.Length > 1)
                tier1Sources.Add((segTable, $"{segPrefix}({string.Join(" AND ", quotedTerms)})"));
            else if (quotedTerms.Length == 1)
                tier1Sources.Add((segTable, $"{segPrefix}({quotedTerms[0]})"));

            if (rawTerms.Length > 2)
            {
                var contentTerms = rawTerms
                    .Where(t => !BridgeSignalExtractor.IsBoilerplateStopword(t))
                    .OrderByDescending(t => t.Length)
                    .Take(4)
                    .Select(QuoteFtsTerm)
                    .ToArray();
                if (contentTerms.Length >= 2 && contentTerms.Length < rawTerms.Length)
                    tier2Sources.Add((segTable, $"{segPrefix}({string.Join(" AND ", contentTerms)})"));
            }

            // Tier 3 selective OR (at most 3 highest-signal tokens, never unconstrained 10-term OR scans).
            var selectiveOrTerms = rawTerms
                .Where(t => t.Length >= 2 && !BridgeSignalExtractor.IsBoilerplateStopword(t))
                .OrderByDescending(t => t.Length)
                .Take(3)
                .Select(QuoteFtsTerm)
                .ToArray();
            if (selectiveOrTerms.Length == 0 && quotedTerms.Length > 0)
                selectiveOrTerms = quotedTerms.Take(3).ToArray();
            if (selectiveOrTerms.Length > 1)
                tier3Sources.Add((segTable, $"{segPrefix}({string.Join(" OR ", selectiveOrTerms)})"));

            var ranked = new List<List<LexicalRow>>(3);
            var overallUniqueFiles = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            int sqlScanLimit = fastProbe
                ? Math.Max(80, topK * 10)
                : (policySettings is not null ? Math.Max(200, topK * 25) : Math.Max(50, topK * 10));
            int earlyStopUniqueFiles = fastProbe ? Math.Max(topK * 2, 16) : Math.Max(topK * 3, 24);
            int sufficientFiles = fastProbe ? Math.Min(topK, 6) : topK;

            void RunSourceBatch(List<(string table, string pattern)> batch, bool isOrFallback)
            {
                foreach (var (table, pattern) in batch)
                {
                    var sql = new StringBuilder();
                    if (string.IsNullOrWhiteSpace(root))
                    {
                        int cteLimit = isOrFallback
                            ? Math.Max(60, topK * 8)
                            : (fastProbe ? Math.Max(80, topK * 10) : (policySettings is not null ? Math.Max(200, topK * 25) : Math.Max(150, topK * 25)));
                        sql.Append($@"
                            WITH top_matches AS (
                                SELECT rowid AS seg_id, bm25({table}) AS score
                                FROM {table}
                                WHERE {table} MATCH $ftsPattern
                                ORDER BY bm25({table})
                                LIMIT {cteLimit}
                            )
                            SELECT s.id, s.file, m.score, s.kind AS seg_kind, s.modality,
                                   s.loc, s.loc_end, s.excerpt, f.path, f.kind AS file_kind, f.mtime, f.size
                            FROM top_matches m
                            JOIN segments s ON s.id = m.seg_id
                            JOIN files f ON f.id = s.file
                            ORDER BY m.score LIMIT $scanLimit");
                    }
                    else
                    {
                        int cteLimit = isOrFallback
                            ? Math.Max(60, topK * 8)
                            : Math.Max(2000, topK * 100);
                        sql.Append($@"
                            WITH top_matches AS (
                                SELECT rowid AS seg_id, bm25({table}) AS score
                                FROM {table}
                                WHERE {table} MATCH $ftsPattern
                                ORDER BY bm25({table})
                                LIMIT {cteLimit}
                            )
                            SELECT s.id, s.file, m.score, s.kind AS seg_kind, s.modality,
                                   s.loc, s.loc_end, s.excerpt, f.path, f.kind AS file_kind, f.mtime, f.size
                            FROM top_matches m
                            JOIN segments s ON s.id = m.seg_id
                            JOIN files f ON f.id = s.file
                            WHERE (f.path LIKE $rootPattern ESCAPE '^' OR f.path LIKE $rootPatternAlt ESCAPE '^')
                            ORDER BY m.score LIMIT $scanLimit");
                    }

                    var rows = new List<LexicalRow>();
                    var primaryRowIndexByPath = new Dictionary<string, int>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    var secondaryKeysByPath = new Dictionary<string, HashSet<string>>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    try
                    {
                        using var cmd = connection.CreateCommand();
                        cmd.CommandText = sql.ToString();
                        cmd.Parameters.AddWithValue("$ftsPattern", pattern);
                        cmd.Parameters.AddWithValue("$scanLimit", sqlScanLimit);

                        if (!string.IsNullOrWhiteSpace(root))
                        {
                            string norm = root.TrimEnd('\\', '/');
                            cmd.Parameters.AddWithValue("$rootPattern", EscapeLike(norm.Replace('/', '\\')) + "\\%");
                            cmd.Parameters.AddWithValue("$rootPatternAlt", EscapeLike(norm.Replace('\\', '/')) + "/%");
                        }

                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            ct.ThrowIfCancellationRequested();

                            string path = reader.GetString(8);
                            if (!IsPathAuthorized(path, policySettings, isCodeOverride: isCodeDb)) continue;

                            long segId = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                            string segKind = reader.IsDBNull(3) ? "chunk" : reader.GetString(3);
                            string fileKind = reader.IsDBNull(9) ? "file" : reader.GetString(9);

                            int? page = null;
                            if (!reader.IsDBNull(5))
                                page = (int)Math.Round(reader.GetDouble(5));

                            int? paragraph = null;
                            if (!reader.IsDBNull(6))
                            {
                                double pEnd = reader.GetDouble(6);
                                if (reader.IsDBNull(5) || Math.Abs(pEnd - reader.GetDouble(5)) > 0.001)
                                    paragraph = (int)Math.Round(pEnd);
                            }

                            HitAnchor lexAnchor = fileKind switch
                            {
                                "code" => new HitAnchor("code_lines", StartLine: page, EndLine: paragraph),
                                "audio" or "video" => new HitAnchor("media_time", StartSec: page, EndSec: paragraph),
                                _ when segKind == "slide" => new HitAnchor("slide", Page: page, EndPage: paragraph),
                                _ => new HitAnchor(page is > 0 ? "pdf_page" : "paragraph", Page: page, EndPage: paragraph)
                            };
                            string anchorKey = $"{lexAnchor.Kind}|{page}|{paragraph}";

                            // Lazy Brotli decode: skip decompressing duplicate/saturated secondary rows completely.
                            if (primaryRowIndexByPath.TryGetValue(path, out int existingIdx))
                            {
                                var existingRow = rows[existingIdx];
                                var secList = existingRow.Secondary;
                                if (secList is null || secList.Count >= 3
                                    || !secondaryKeysByPath.TryGetValue(path, out var keySet)
                                    || !keySet.Add(anchorKey))
                                {
                                    continue;
                                }
                                string secRaw = reader.IsDBNull(7) ? "" : (StorageTextCodec.ReadString(reader, 7) ?? "");
                                string mini = BridgeSignalExtractor.ExtractCenteredSnippet(secRaw, trimmed, 80)
                                    .Replace('\n', ' ').Replace('\r', ' ');
                                secList.Add(new SecondaryHitAnchor(lexAnchor, mini.Length > 0 ? mini : null));
                                continue;
                            }

                            double bm25 = reader.GetDouble(2);
                            double mtime = reader.IsDBNull(10) ? 0 : reader.GetDouble(10);
                            long size = reader.IsDBNull(11) ? 0 : reader.GetInt64(11);
                            string rawExcerpt = reader.IsDBNull(7) ? "" : (StorageTextCodec.ReadString(reader, 7) ?? "");
                            string excerpt = BridgeSignalExtractor.ExtractCenteredSnippet(rawExcerpt, trimmed, 600);
                            string version = FormattableString.Invariant($"{mtime:F6}:{size}");
                            var hit = new FileHit(
                                Path: path,
                                Kind: fileKind,
                                Score: 0, // replaced by the fused score below
                                MatchType: "keyword",
                                Excerpt: excerpt,
                                Page: fileKind is "code" or "audio" or "video" ? null : page,
                                Paragraph: fileKind is "code" or "audio" or "video" ? null : paragraph,
                                Version: version,
                                Anchor: lexAnchor
                            );
                            primaryRowIndexByPath[path] = rows.Count;
                            overallUniqueFiles.Add(path);
                            secondaryKeysByPath[path] = new HashSet<string>(StringComparer.Ordinal) { anchorKey };
                            rows.Add(new LexicalRow(path, Math.Abs(bm25), hit, mtime, size, segId, new List<SecondaryHitAnchor>(3)));

                            if (primaryRowIndexByPath.Count >= earlyStopUniqueFiles)
                                break;
                        }
                    }
                    catch (SqliteException ex)
                    {
                        if (ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6)
                        {
                            throw new McpException(McpErrors.Busy, $"Index database busy: {ex.Message}", ex);
                        }
                        if (ex.Message.Contains("syntax error", StringComparison.OrdinalIgnoreCase)
                            || ex.Message.Contains("fts5:", StringComparison.OrdinalIgnoreCase)) continue;
                        throw new McpException(McpErrors.IndexIncompatible, $"Index search error: {ex.Message}", ex);
                    }
                    if (rows.Count > 0)
                        ranked.Add(rows);
                }
            }

            // Tier 1: Exact phrase + full conjunctive AND
            RunSourceBatch(tier1Sources, isOrFallback: false);

            // Tier 2: Content-only conjunctive AND (drops generic policy/modifier words) if Tier 1 is under-filled
            if (overallUniqueFiles.Count < sufficientFiles && tier2Sources.Count > 0)
                RunSourceBatch(tier2Sources, isOrFallback: false);

            // Tier 3: Bounded selective OR (last resort; for Hop-2 fastProbe only when Tier 1+2 returned 0 hits)
            bool needTier3 = fastProbe ? overallUniqueFiles.Count == 0 : overallUniqueFiles.Count < sufficientFiles;
            if (needTier3 && tier3Sources.Count > 0)
                RunSourceBatch(tier3Sources, isOrFallback: true);

            // Reciprocal-rank fusion across the sources: bm25 values from different FTS tables are not comparable.
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var fused = new Dictionary<string, (LexicalRow Row, double Score)>(comparer);
            foreach (var rows in ranked)
            {
                for (var index = 0; index < rows.Count; index++)
                {
                    var contribution = 1.0 / (RankFusionOffset + index + 1);
                    fused[rows[index].Path] = fused.TryGetValue(rows[index].Path, out var existing)
                        ? (existing.Row.Rank >= rows[index].Rank ? existing.Row : rows[index], existing.Score + contribution)
                        : (rows[index], contribution);
                }
            }
            double best = ranked.Count / (RankFusionOffset + 1);
            var results = new List<FileHit>(topK);
            bool hasFileAnchors = false;
            try
            {
                using var faCheck = connection.CreateCommand();
                faCheck.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='file_anchors'";
                hasFileAnchors = faCheck.ExecuteScalar() is not null;
            }
            catch (SqliteException) { }

            foreach (var (row, score) in fused.Values
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.Row.Rank)
                .ThenBy(item => item.Row.Path, StringComparer.Ordinal)
                .Take(topK))
            {
                var finalAnchor = row.Hit.Anchor;
                if (row.SegId > 0 && row.Hit.Kind == "doc" && finalAnchor?.Sheet is null)
                {
                    string ext = Path.GetExtension(row.Path).ToLowerInvariant();
                    if (ext is ".xlsx" or ".xls" or ".pptx" or ".ppt")
                    {
                        try
                        {
                            string? rawAnchorJson = null;
                            bool wrapped = true;
                            if (hasFileAnchors)
                            {
                                using var aCmd = connection.CreateCommand();
                                aCmd.CommandText = "SELECT fa.anchors_json FROM file_anchors fa JOIN files f ON f.id = fa.file_id WHERE f.path = $p";
                                aCmd.Parameters.AddWithValue("$p", row.Path);
                                rawAnchorJson = StorageTextCodec.Decode(aCmd.ExecuteScalar());
                                wrapped = false;
                            }
                            if (string.IsNullOrWhiteSpace(rawAnchorJson))
                            {
                                using var iCmd = connection.CreateCommand();
                                iCmd.CommandText = "SELECT info FROM files WHERE path = $p";
                                iCmd.Parameters.AddWithValue("$p", row.Path);
                                rawAnchorJson = iCmd.ExecuteScalar() as string;
                                wrapped = true;
                            }
                            if (!string.IsNullOrWhiteSpace(rawAnchorJson))
                            {
                                var anchors = SqliteIndexRepository.ReadAnchors(rawAnchorJson, wrappedInEnvelope: wrapped);
                                if (anchors.TryGetValue(row.SegId, out var sa) && sa.Location is { } loc)
                                {
                                    if (!string.IsNullOrWhiteSpace(loc.Sheet))
                                        finalAnchor = new HitAnchor("sheet_range", Sheet: loc.Sheet, Range: loc.Range);
                                    else if (loc.Type == "slide" && loc.Page is > 0)
                                        finalAnchor = new HitAnchor("slide", Page: loc.Page);
                                }
                            }
                        }
                        catch (SqliteException) { }
                    }
                }

                var secondary = row.Secondary is { Count: > 0 } ? row.Secondary.ToArray() : null;
                results.Add(row.Hit with
                {
                    Score = best > 0 ? Math.Round(score / best, 4) : 0,
                    Anchor = finalAnchor,
                    SecondaryAnchors = secondary
                });
                registry.Register(row.Path, row.Hit.Version, row.Mtime, row.Size);
            }
            return results;
    }

    public async Task<FileContextResult> ReadFileContextAsync(
        string path,
        int? startLine = null,
        int? lineCount = null,
        string? expectedVersion = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new McpException(McpErrors.ValidationError, "path parameter is required.");
        }

        // 1. Must be registered by search_files in this session and still authorized by current WinSight policy
        var policySettings = EnsureMcpEnabled();
        if (!registry.IsAllowed(path, out var allowedInfo))
        {
            throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is not in the referenced search set for this session.");
        }

        // 2. Must exist in SQLite index (primary or federated sibling code.sqlite)
        string resolvedDbPath = databasePath;
        bool resolvedIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        long dbFileId = 0;
        double dbMtime = 0;
        long dbSize = 0;
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            bool found = false;
            if (IsPathAuthorized(path, policySettings, isCodeOverride: resolvedIsCode))
            {
                using var scope = OpenReadOnlyConnectionScope(ct, databasePath);
                using var cmd = scope.Connection.CreateCommand();
                cmd.CommandText = "SELECT id, mtime, size FROM files WHERE path = $path";
                cmd.Parameters.AddWithValue("$path", path);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    found = true;
                    dbFileId = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                    dbMtime = reader.IsDBNull(1) ? 0 : reader.GetDouble(1);
                    dbSize = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                }
            }
            if (!found && TryGetFederatedCodePath() is { } fedCodePath && IsPathAuthorized(path, policySettings, isCodeOverride: true))
            {
                using var codeScope = OpenReadOnlyConnectionScope(ct, fedCodePath);
                using var cmd = codeScope.Connection.CreateCommand();
                cmd.CommandText = "SELECT id, mtime, size FROM files WHERE path = $path";
                cmd.Parameters.AddWithValue("$path", path);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    found = true;
                    resolvedDbPath = fedCodePath;
                    resolvedIsCode = true;
                    dbFileId = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
                    dbMtime = reader.IsDBNull(1) ? 0 : reader.GetDouble(1);
                    dbSize = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                }
            }
            if (!found)
            {
                if (!IsPathAuthorized(path, policySettings, isCodeOverride: null) && !IsPathAuthorized(path, policySettings, isCodeOverride: true))
                    throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is excluded or outside authorized WinSight folders.");
                throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is not recorded in the index database.");
            }
        }, ct).ConfigureAwait(false);

        // 3. Expected version check
        string currentVersion = FormattableString.Invariant($"{dbMtime:F6}:{dbSize}");
        if (expectedVersion != null && !VersionsMatch(expectedVersion, currentVersion))
        {
            throw new McpException(McpErrors.StaleReference, $"File reference is stale. Expected version '{expectedVersion}', current '{currentVersion}'.");
        }

        // 4. Validate startLine and lineCount
        int start = startLine ?? 1;
        int count = lineCount ?? 50;

        if (start < 1)
        {
            throw new McpException(McpErrors.ValidationError, $"startLine ({start}) must be >= 1.");
        }
        if (count < 1 || count > 200)
        {
            throw new McpException(McpErrors.ValidationError, $"lineCount ({count}) must be between 1 and 200.");
        }

        // 5. Read file safely from disk
        if (!File.Exists(path))
        {
            throw new McpException(McpErrors.StaleReference, $"File '{path}' no longer exists on disk.");
        }

        const int maxByteLimit = 64 * 1024; // 64 KiB
        var lines = new List<string>();
        long currentLine = 0;
        int linesRead = 0;
        int accumulatedBytes = 0;
        bool truncated = false;
        bool totalExact = true;
        bool indexStale;

        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        bool isDocumentContainer = ext is "pdf" or "docx" or "pptx" or "xlsx" or "doc" or "xls" or "ppt" or "odt";

        SafeFile OpenPinnedOrThrow()
        {
            try
            {
                return SafeFile.Open(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(path))
                {
                    throw new McpException(McpErrors.StaleReference, $"File '{path}' no longer exists on disk.", ex);
                }
                throw new McpException(McpErrors.ExcludedFile, $"File '{path}' failed safety checks: {ex.Message}", ex);
            }
        }

        using (var pin = OpenPinnedOrThrow())
        {
            var stream = pin.Stream!;
            // The content must be what the index described; report (do not hide) a file that changed after indexing.
            var diskVersion = FormattableString.Invariant($"{ToUnixSeconds(File.GetLastWriteTimeUtc(stream.SafeFileHandle)):F6}:{stream.Length}");
            indexStale = !VersionsMatch(diskVersion, currentVersion);
            if (expectedVersion != null && (indexStale || !VersionsMatch(diskVersion, expectedVersion)))
            {
                throw new McpException(McpErrors.StaleReference, $"File changed on disk since expected version '{expectedVersion}'.");
            }
            // Fall back to last-indexed segments even when a binary document (PDF/Office) changed on disk,
            // surfacing indexStale=true instead of throwing "The file is binary".
            if (isDocumentContainer && dbFileId > 0)
            {
                return await ReadIndexedDocumentSegmentsAsync(path, dbFileId, start, count, currentVersion, indexStale, maxByteLimit, ct, resolvedDbPath).ConfigureAwait(false);
            }
            await EnsureReadableTextAsync(stream, ct).ConfigureAwait(false);
            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[8192];
            var line = new StringBuilder();
            var lineCut = false;
            long scanned = 0;
            var previousWasCarriageReturn = false;
            var done = false;
            var lineHasContent = false;

            void EndLine()
            {
                currentLine++;
                lineHasContent = false;
                var text = line.ToString();
                line.Clear();
                var cut = lineCut;
                lineCut = false;
                if (currentLine < start || linesRead >= count) return;
                int lineBytes = Encoding.UTF8.GetByteCount(text) + 1;
                if (accumulatedBytes + lineBytes > maxByteLimit)
                {
                    truncated = true;
                    int remaining = maxByteLimit - accumulatedBytes;
                    if (remaining > 0)
                    {
                        lines.Add(TruncateUtf8Safe(text, remaining));
                        linesRead++;
                    }
                    accumulatedBytes = maxByteLimit;
                    done = true;
                    return;
                }
                if (cut) truncated = true;
                lines.Add(text);
                accumulatedBytes += lineBytes;
                linesRead++;
            }

            while (!done)
            {
                ct.ThrowIfCancellationRequested();
                var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                scanned += read;
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    if (previousWasCarriageReturn && c == '\n') { previousWasCarriageReturn = false; continue; }
                    previousWasCarriageReturn = c == '\r';
                    if (c is '\r' or '\n') { EndLine(); continue; }
                    lineHasContent = true;
                    // Only characters of lines inside the requested window are kept; the rest are merely counted.
                    if (currentLine + 1 >= start && linesRead < count)
                    {
                        if (line.Length < MaxLineCharacters) line.Append(c);
                        else lineCut = true;
                    }
                }
                if (scanned > MaxScanCharacters)
                {
                    totalExact = false;
                    done = true;
                }
                else if (linesRead >= count && scanned > MaxScanCharacters / 4)
                {
                    // The window is complete; counting the rest of a very large file is not worth unbounded I/O.
                    totalExact = false;
                    done = true;
                }
            }
            if (!done && lineHasContent) EndLine();
        }

        if (currentLine < start && !totalExact)
            throw new McpException(McpErrors.ValidationError, $"startLine ({start}) lies beyond the {MaxScanCharacters >> 20} MiB this read will scan.");

        return new FileContextResult(
            Path: path,
            StartLine: start,
            LineCount: count,
            LinesRead: linesRead,
            TotalLines: (int)Math.Min(currentLine, int.MaxValue),
            Version: currentVersion,
            Content: string.Join("\n", lines),
            Truncated: truncated,
            TotalLinesExact: totalExact,
            IndexStale: indexStale
        );
    }

    private Task<FileContextResult> ReadIndexedDocumentSegmentsAsync(string path, long fileId, int start, int count,
        string currentVersion, bool indexStale, int maxByteLimit, CancellationToken ct, string? targetDbPath = null) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        using var scope = OpenReadOnlyConnectionScope(ct, targetDbPath);
        var connection = scope.Connection;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT kind, loc, excerpt FROM segments WHERE file = $fileId AND kind != 'name' AND excerpt IS NOT NULL ORDER BY id";
        cmd.Parameters.AddWithValue("$fileId", fileId);
        using var reader = cmd.ExecuteReader();
        var allLines = new List<string>();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var segKind = reader.IsDBNull(0) ? "chunk" : reader.GetString(0);
            double? loc = reader.IsDBNull(1) ? null : reader.GetDouble(1);
            var excerpt = reader.IsDBNull(2) ? "" : (StorageTextCodec.ReadString(reader, 2) ?? "");
            if (string.IsNullOrWhiteSpace(excerpt)) continue;
            if (loc.HasValue && segKind == "page") allLines.Add($"--- [Page {(int)loc.Value}] ---");
            foreach (var rawLine in excerpt.Replace("\r\n", "\n").Split('\n'))
            {
                allLines.Add(rawLine.Length > MaxLineCharacters ? rawLine[..MaxLineCharacters] : rawLine);
            }
        }
        var lines = new List<string>();
        int accumulatedBytes = 0;
        bool truncated = false;
        for (int i = start - 1; i < allLines.Count && lines.Count < count; i++)
        {
            var text = allLines[i];
            int lineBytes = Encoding.UTF8.GetByteCount(text) + 1;
            if (accumulatedBytes + lineBytes > maxByteLimit)
            {
                truncated = true;
                int remaining = maxByteLimit - accumulatedBytes;
                if (remaining > 0)
                {
                    lines.Add(TruncateUtf8Safe(text, remaining));
                }
                accumulatedBytes = maxByteLimit;
                break;
            }
            lines.Add(text);
            accumulatedBytes += lineBytes;
        }
        return new FileContextResult(
            Path: path,
            StartLine: start,
            LineCount: count,
            LinesRead: lines.Count,
            TotalLines: allLines.Count,
            Version: currentVersion,
            Content: string.Join("\n", lines),
            Truncated: truncated,
            TotalLinesExact: true,
            IndexStale: indexStale
        );
    }, ct);

    private static string TruncateUtf8Safe(string text, int maxBytes)
    {
        if (maxBytes <= 0) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        int cut = maxBytes;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
            cut--;
        return Encoding.UTF8.GetString(bytes, 0, cut);
    }

    private static double ToUnixSeconds(DateTime utc) => (utc - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>Index versions are "mtime:size"; compare size exactly and mtime within filesystem timestamp granularity.</summary>
    private static bool VersionsMatch(string disk, string indexed)
    {
        var left = disk.Split(':');
        var right = indexed.Split(':');
        if (left.Length != 2 || right.Length != 2 || left[1] != right[1]) return false;
        return double.TryParse(left[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            && double.TryParse(right[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            && Math.Abs(a - b) < 2.0;
    }

    /// <summary>Refuses binary content: MCP clients receive text, not the bytes of a PDF, archive or database.</summary>
    private static async Task EnsureReadableTextAsync(FileStream stream, CancellationToken ct)
    {
        var sample = new byte[Math.Min(stream.Length, 8192)];
        await stream.ReadExactlyAsync(sample, ct).ConfigureAwait(false);
        var utf16 = sample.Length >= 2 && ((sample[0] == 0xFF && sample[1] == 0xFE) || (sample[0] == 0xFE && sample[1] == 0xFF));
        if (!utf16 && Array.IndexOf(sample, (byte)0) >= 0)
            throw new McpException(McpErrors.ExcludedFile, "The file is binary (for example a PDF, Office package or image); only its indexed excerpts are available through search_files.");
    }

    public async Task<DocumentAnchorResult> ReadDocumentAnchorAsync(
        string path,
        string? anchorKind = null,
        int? page = null,
        int? endPage = null,
        string? sheet = null,
        string? range = null,
        int? startLine = null,
        int? endLine = null,
        double? startSec = null,
        double? endSec = null,
        string? expectedVersion = null,
        int maxBytes = 16384,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException(McpErrors.ValidationError, "path parameter is required.");
        if (maxBytes is < 1024 or > 65536)
            throw new McpException(McpErrors.ValidationError, $"maxBytes ({maxBytes}) must be between 1024 and 65536.");
        if (page is < 1)
            throw new McpException(McpErrors.ValidationError, "page must be >= 1.");
        if (endPage.HasValue)
        {
            if (!page.HasValue)
                throw new McpException(McpErrors.ValidationError, "page is required when endPage is specified.");
            if (endPage.Value < page.Value || endPage.Value - page.Value > 9)
                throw new McpException(McpErrors.ValidationError, "endPage must satisfy page <= endPage <= page + 9.");
        }
        if (startLine is < 1)
            throw new McpException(McpErrors.ValidationError, "startLine must be >= 1.");
        if (endLine.HasValue)
        {
            if (!startLine.HasValue)
                throw new McpException(McpErrors.ValidationError, "startLine is required when endLine is specified.");
            if (endLine.Value < startLine.Value || endLine.Value - startLine.Value >= 200)
                throw new McpException(McpErrors.ValidationError, "endLine must satisfy startLine <= endLine < startLine + 200.");
        }
        if (startSec is < 0 || (endSec.HasValue && startSec.HasValue && endSec.Value < startSec.Value))
            throw new McpException(McpErrors.ValidationError, "Invalid media timestamp range.");

        var policySettings = EnsureMcpEnabled();
        if (!registry.IsAllowed(path, out _))
            throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is not in the referenced search set for this session.");

        // Resolve DB (primary or sibling code.sqlite)
        string resolvedDbPath = databasePath;
        bool resolvedIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        long dbFileId = 0;
        double dbMtime = 0;
        long dbSize = 0;
        string? fileInfo = null;
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            bool found = false;
            if (IsPathAuthorized(path, policySettings, isCodeOverride: resolvedIsCode))
            {
                using var scope = OpenReadOnlyConnectionScope(ct, databasePath);
                using var cmd = scope.Connection.CreateCommand();
                cmd.CommandText = "SELECT id, mtime, size, info FROM files WHERE path = $path";
                cmd.Parameters.AddWithValue("$path", path);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    found = true;
                    dbFileId = reader.GetInt64(0);
                    dbMtime = reader.IsDBNull(1) ? 0 : reader.GetDouble(1);
                    dbSize = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                    fileInfo = reader.IsDBNull(3) ? null : reader.GetString(3);
                }
            }
            if (!found && TryGetFederatedCodePath() is { } fedCodePath && IsPathAuthorized(path, policySettings, isCodeOverride: true))
            {
                using var codeScope = OpenReadOnlyConnectionScope(ct, fedCodePath);
                using var cmd = codeScope.Connection.CreateCommand();
                cmd.CommandText = "SELECT id, mtime, size, info FROM files WHERE path = $path";
                cmd.Parameters.AddWithValue("$path", path);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    found = true;
                    resolvedDbPath = fedCodePath;
                    resolvedIsCode = true;
                    dbFileId = reader.GetInt64(0);
                    dbMtime = reader.IsDBNull(1) ? 0 : reader.GetDouble(1);
                    dbSize = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                    fileInfo = reader.IsDBNull(3) ? null : reader.GetString(3);
                }
            }
            if (!found)
                throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is excluded or not recorded in the index database.");
        }, ct).ConfigureAwait(false);

        string currentVersion = FormattableString.Invariant($"{dbMtime:F6}:{dbSize}");
        if (expectedVersion != null && !VersionsMatch(expectedVersion, currentVersion))
            throw new McpException(McpErrors.StaleReference, $"File reference is stale. Expected version '{expectedVersion}', current '{currentVersion}'.");

        if (!File.Exists(path))
            throw new McpException(McpErrors.StaleReference, $"File '{path}' no longer exists on disk.");

        // Line-based anchor for code / plain text files delegates to bounded ReadFileContextAsync
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        bool isDocContainer = ext is "pdf" or "docx" or "pptx" or "xlsx" or "doc" or "xls" or "ppt" or "odt";
        if ((startLine.HasValue || anchorKind == "code_lines") && !isDocContainer)
        {
            int sl = startLine ?? 1;
            int lc = endLine.HasValue ? (endLine.Value - sl + 1) : 50;
            var fc = await ReadFileContextAsync(path, sl, Math.Clamp(lc, 1, 200), expectedVersion, ct).ConfigureAwait(false);
            string bounded = fc.Content;
            bool tr = fc.Truncated;
            if (Encoding.UTF8.GetByteCount(bounded) > maxBytes)
            {
                bounded = TruncateUtf8Safe(bounded, maxBytes);
                tr = true;
            }
            return new DocumentAnchorResult(
                Path: path,
                AnchorKind: "code_lines",
                Page: null,
                EndPage: null,
                Sheet: null,
                Range: null,
                StartLine: sl,
                EndLine: sl + Math.Max(0, fc.LinesRead - 1),
                StartSec: null,
                EndSec: null,
                Version: fc.Version,
                Content: bounded,
                SegmentCount: fc.LinesRead,
                Truncated: tr,
                IndexStale: fc.IndexStale);
        }

        bool indexStale;
        using (var pin = SafeFile.Open(path))
        {
            var stream = pin.Stream!;
            var diskVersion = FormattableString.Invariant($"{ToUnixSeconds(File.GetLastWriteTimeUtc(stream.SafeFileHandle)):F6}:{stream.Length}");
            indexStale = !VersionsMatch(diskVersion, currentVersion);
            if (expectedVersion != null && (indexStale || !VersionsMatch(diskVersion, expectedVersion)))
                throw new McpException(McpErrors.StaleReference, $"File changed on disk since expected version '{expectedVersion}'.");
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var scope = OpenReadOnlyConnectionScope(ct, resolvedDbPath);
            var conn = scope.Connection;

            IReadOnlyDictionary<long, SourceAnchor>? anchors = null;
            if (!string.IsNullOrWhiteSpace(sheet) || !string.IsNullOrWhiteSpace(range))
            {
                string? rawAnchorJson = fileInfo;
                bool wrappedInEnvelope = true;
                using (var tblCmd = conn.CreateCommand())
                {
                    tblCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='file_anchors'";
                    if (tblCmd.ExecuteScalar() is not null)
                    {
                        using var aCmd = conn.CreateCommand();
                        aCmd.CommandText = "SELECT anchors_json FROM file_anchors WHERE file_id = $fid";
                        aCmd.Parameters.AddWithValue("$fid", dbFileId);
                        string? j = StorageTextCodec.Decode(aCmd.ExecuteScalar());
                        if (!string.IsNullOrWhiteSpace(j))
                        {
                            rawAnchorJson = j;
                            wrappedInEnvelope = false;
                        }
                    }
                }
                anchors = SqliteIndexRepository.ReadAnchors(rawAnchorJson, wrappedInEnvelope: wrappedInEnvelope);
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, kind, loc, loc_end, excerpt FROM segments WHERE file = $fid AND kind != 'name' AND excerpt IS NOT NULL ORDER BY coalesce(loc, id), id";
            cmd.Parameters.AddWithValue("$fid", dbFileId);
            using var rdr = cmd.ExecuteReader();

            var sb = new StringBuilder();
            int existingBytes = 0;
            int segCount = 0;
            bool truncated = false;
            int effEndPage = endPage ?? page ?? 0;

            while (rdr.Read())
            {
                ct.ThrowIfCancellationRequested();
                long segId = rdr.GetInt64(0);
                string segKind = rdr.IsDBNull(1) ? "chunk" : rdr.GetString(1);
                double? loc = rdr.IsDBNull(2) ? null : rdr.GetDouble(2);
                double? locEnd = rdr.IsDBNull(3) ? loc : rdr.GetDouble(3);
                string excerpt = rdr.IsDBNull(4) ? "" : (StorageTextCodec.Decode(rdr.GetValue(4)) ?? "");
                if (string.IsNullOrWhiteSpace(excerpt)) continue;

                SourceAnchor? sa = null;
                if (anchors is not null)
                    anchors.TryGetValue(segId, out sa);

                if (page.HasValue)
                {
                    if (!loc.HasValue) continue;
                    double s = loc.Value;
                    double e = locEnd ?? s;
                    if (e < page.Value - 0.001 || s > effEndPage + 0.001) continue;
                }
                if (startSec.HasValue)
                {
                    if (!loc.HasValue) continue;
                    double s = loc.Value;
                    double e = locEnd ?? s;
                    double qEnd = endSec ?? double.MaxValue;
                    if (e < startSec.Value || s > qEnd) continue;
                }
                if (!string.IsNullOrWhiteSpace(sheet))
                {
                    string? segSheet = sa?.Location?.Sheet;
                    if (string.IsNullOrWhiteSpace(segSheet) || !string.Equals(segSheet, sheet.Trim(), StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                if (!string.IsNullOrWhiteSpace(range))
                {
                    string? segRange = sa?.Location?.Range;
                    if (string.IsNullOrWhiteSpace(segRange) || !segRange.Contains(range.Trim(), StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                string header = segKind switch
                {
                    "page" when loc.HasValue => $"--- [Page {(int)Math.Round(loc.Value)}] ---\n",
                    "slide" when loc.HasValue => $"--- [Slide {(int)Math.Round(loc.Value)}] ---\n",
                    _ when sa?.Location?.Sheet is { Length: > 0 } sh =>
                        $"--- [{sh}{(string.IsNullOrEmpty(sa.Location.Range) ? "" : "!" + sa.Location.Range)}] ---\n",
                    _ when startSec.HasValue && loc.HasValue =>
                        $"--- [{loc.Value:F0}s-{(locEnd ?? loc.Value):F0}s] ---\n",
                    _ => string.Empty
                };

                string block = header + excerpt.Trim() + "\n\n";
                int blockBytes = Encoding.UTF8.GetByteCount(block);
                if (existingBytes + blockBytes > maxBytes)
                {
                    int remaining = maxBytes - existingBytes;
                    if (remaining > 0)
                    {
                        string piece = TruncateUtf8Safe(block, remaining);
                        sb.Append(piece);
                        existingBytes += Encoding.UTF8.GetByteCount(piece);
                    }
                    truncated = true;
                    segCount++;
                    break;
                }
                sb.Append(block);
                existingBytes += blockBytes;
                segCount++;
            }

            string resolvedKind = anchorKind
                ?? (!string.IsNullOrWhiteSpace(sheet) ? "sheet_range"
                    : startSec.HasValue ? "media_time"
                    : page.HasValue ? "pdf_page"
                    : "paragraph");

            return new DocumentAnchorResult(
                Path: path,
                AnchorKind: resolvedKind,
                Page: page,
                EndPage: endPage ?? page,
                Sheet: sheet,
                Range: range,
                StartLine: null,
                EndLine: null,
                StartSec: startSec,
                EndSec: endSec,
                Version: currentVersion,
                Content: sb.ToString().TrimEnd(),
                SegmentCount: segCount,
                Truncated: truncated,
                IndexStale: indexStale);
        }, ct).ConfigureAwait(false);
    }

    public Task<AuthorizedRootsResult> ListAuthorizedRootsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var policySettings = EnsureMcpEnabled();
            var docRoots = new List<AuthorizedRootInfo>();
            var codeRoots = new List<AuthorizedRootInfo>();
            string? fedCodePath = TryGetFederatedCodePath();
            bool primaryIsCode = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);

            Dictionary<string, int> CountFilesByRoots(string dbPath, IReadOnlyList<string> roots, bool isCode)
            {
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in roots) counts[r] = 0;
                if (roots.Count == 0 || !File.Exists(dbPath)) return counts;
                try
                {
                    var canonRoots = roots.Select(r => (Raw: r, Canon: PathAuthorization.Canonical(r))).ToArray();
                    using var scope = OpenReadOnlyConnectionScope(ct, dbPath);
                    using var cmd = scope.Connection.CreateCommand();
                    cmd.CommandText = "SELECT path FROM files";
                    using var rdr = cmd.ExecuteReader();
                    while (rdr.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        string p = rdr.IsDBNull(0) ? "" : rdr.GetString(0);
                        if (!IsPathAuthorized(p, policySettings, isCodeOverride: isCode)) continue;
                        string canonFile;
                        try { canonFile = PathAuthorization.Canonical(p); }
                        catch { continue; }
                        for (int i = 0; i < canonRoots.Length; i++)
                        {
                            try
                            {
                                if (PathAuthorization.Within(canonFile, canonRoots[i].Canon))
                                    counts[canonRoots[i].Raw]++;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                return counts;
            }

            if (policySettings is not null)
            {
                var docRootList = policySettings.Folders.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var docCounts = primaryIsCode ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) : CountFilesByRoots(databasePath, docRootList, isCode: false);
                foreach (var r in docRootList)
                    docRoots.Add(new AuthorizedRootInfo(r, "docs", docCounts.GetValueOrDefault(r)));
                string codeDb = primaryIsCode ? databasePath : (fedCodePath ?? string.Empty);
                var codeRootList = policySettings.CodeFolders.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var codeCounts = codeDb.Length > 0 ? CountFilesByRoots(codeDb, codeRootList, isCode: true) : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in codeRootList)
                    codeRoots.Add(new AuthorizedRootInfo(r, "code", codeCounts.GetValueOrDefault(r)));

                var skipped = policySettings.Skipped.Concat(policySettings.CodeSkipped).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return new AuthorizedRootsResult(
                    DocRoots: docRoots,
                    CodeRoots: codeRoots,
                    SkippedFolders: skipped,
                    SkipTypes: policySettings.SkipTypes,
                    CodeIndexMounted: fedCodePath is not null || primaryIsCode,
                    PolicyEnforced: true);
            }

            var derived = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var scope = OpenReadOnlyConnectionScope(ct, databasePath))
            using (var cmd = scope.Connection.CreateCommand())
            {
                cmd.CommandText = "SELECT path FROM files";
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    string p = rdr.IsDBNull(0) ? "" : rdr.GetString(0);
                    string? dir = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir))
                        derived[dir] = derived.TryGetValue(dir, out var ec) ? ec + 1 : 1;
                }
            }
            foreach (var kv in derived.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (primaryIsCode) codeRoots.Add(new AuthorizedRootInfo(kv.Key, "code", kv.Value));
                else docRoots.Add(new AuthorizedRootInfo(kv.Key, "docs", kv.Value));
            }

            return new AuthorizedRootsResult(
                DocRoots: docRoots,
                CodeRoots: codeRoots,
                SkippedFolders: [],
                SkipTypes: [],
                CodeIndexMounted: fedCodePath is not null || primaryIsCode,
                PolicyEnforced: false);
        }, ct);
    }

    public void Dispose()
    {
        // No persistent open connection held; each query opens and disposes its own connection.
    }
}

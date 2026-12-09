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

    private bool IsPathAuthorized(string path, AppSettings? settings)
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

        bool isCodeIndex = string.Equals(Path.GetFileName(databasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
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

    private ConnectionScope OpenReadOnlyConnectionScope(CancellationToken ct)
    {
        queryGate.Wait(ct);
        try
        {
            return new ConnectionScope(OpenReadOnlyConnection(), queryGate);
        }
        catch
        {
            queryGate.Release();
            throw;
        }
    }

    private SqliteConnection OpenReadOnlyConnection()
    {
        if (!File.Exists(databasePath))
        {
            throw new McpException(McpErrors.IndexIncompatible, $"Index database '{Path.GetFileName(databasePath)}' was not found.");
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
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

    private static string[] SegmentedTokens(string text)
    {
        if (!NativeSegmenter.IsAvailable) return [];
        var raw = NativeSegmenter.SegmentQuery(text)
            .Where(t => !string.IsNullOrWhiteSpace(t) && t != "AND" && t != "OR" && t != "NOT")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var content = raw.Where(t => !SearchText.IsCjkFunctionWord(t)).ToArray();
        var selected = content.Length != 0 ? content : raw;
        return selected
            .Select(t => "\"" + t.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")
            .ToArray();
    }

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
                SemanticHostOnline: HostSearchClient.IsEndpointAvailable(dataDirectory, databasePath)
            );
        }, ct);
    }

    /// <summary>Weight of one rank in the cross-source reciprocal-rank fusion (same constant family the application uses).</summary>
    private const double RankFusionOffset = 60;
    /// <summary>Upper bound on characters scanned while locating a window and counting lines in one read.</summary>
    private const long MaxScanCharacters = 32L << 20;
    /// <summary>A single line is cut here so a minified or binary-looking file cannot allocate an unbounded string.</summary>
    private const int MaxLineCharacters = 16 * 1024;

    private sealed record LexicalRow(string Path, double Rank, FileHit Hit, double Mtime, long Size);

    /// <summary>Escapes a directory for a LIKE pattern: '%' and '_' are legal in Windows paths, '\' is the separator, so '^' escapes.</summary>
    private static string EscapeLike(string value) =>
        value.Replace("^", "^^", StringComparison.Ordinal).Replace("%", "^%", StringComparison.Ordinal).Replace("_", "^_", StringComparison.Ordinal);

    public async Task<IReadOnlyList<FileHit>> SearchFilesAsync(
        string query,
        string? mode = null,
        string? root = null,
        int topK = 8,
        CancellationToken ct = default)
    {
        var outcome = await SearchFilesWithMetadataAsync(query, mode, root, topK, ct).ConfigureAwait(false);
        return outcome.Hits;
    }

    public async Task<SearchFilesOutcome> SearchFilesWithMetadataAsync(
        string query,
        string? mode = null,
        string? root = null,
        int topK = 8,
        CancellationToken ct = default)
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
        if (mode != null && mode != "keyword" && mode != "hybrid")
        {
            throw new McpException(McpErrors.ValidationError, $"mode '{mode}' is invalid; must be 'keyword' or 'hybrid'.");
        }

        var policySettings = EnsureMcpEnabled();
        string requestedMode = mode ?? "keyword";
        string? degradedReason = null;

        if (requestedMode == "hybrid")
        {
            var attempt = await HostSearchClient.TrySearchHybridAsync(dataDirectory, databasePath, query.Trim(), root, topK, ct).ConfigureAwait(false);
            if (attempt.Response is { Ok: true, SemanticAvailable: true, Hits: { } hostHits })
            {
                var verifiedHits = await Task.Run(() => VerifyAndRegisterHostHits(hostHits, policySettings, root, topK, ct), ct).ConfigureAwait(false);
                return new SearchFilesOutcome(verifiedHits, requestedMode, ActualMode: "hybrid", SemanticAvailable: true, DegradedReason: null);
            }
            degradedReason = attempt.DegradedReason ?? "desktop_host_offline";
        }

        var lexicalHits = await Task.Run(() => SearchLexicalInternal(policySettings, query, root, topK, ct), ct).ConfigureAwait(false);
        return new SearchFilesOutcome(lexicalHits, requestedMode, ActualMode: "keyword", SemanticAvailable: false, DegradedReason: degradedReason);
    }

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

        using var scope = OpenReadOnlyConnectionScope(ct);
        using var cmd = scope.Connection.CreateCommand();
        cmd.CommandText = "SELECT mtime, size, kind FROM files WHERE path = $path";
        var pathParam = cmd.CreateParameter();
        pathParam.ParameterName = "$path";
        cmd.Parameters.Add(pathParam);

        foreach (var hit in hostHits)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(hit.Path)) continue;
            if (!IsPathAuthorized(hit.Path, policySettings)) continue;

            if (canonRoot is not null)
            {
                string canonHit;
                try { canonHit = PathAuthorization.Canonical(hit.Path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (!PathAuthorization.Within(canonHit, canonRoot)) continue;
            }

            if (!seen.Add(hit.Path)) continue;

            pathParam.Value = hit.Path;
            using var dbReader = cmd.ExecuteReader();
            if (!dbReader.Read()) continue;

            double mtime = dbReader.IsDBNull(0) ? 0 : dbReader.GetDouble(0);
            long size = dbReader.IsDBNull(1) ? 0 : dbReader.GetInt64(1);
            string dbKind = dbReader.IsDBNull(2) ? (hit.Kind ?? "file") : dbReader.GetString(2);

            string version = FormattableString.Invariant($"{mtime:F6}:{size}");
            double normalizedScore = Math.Round(Math.Clamp(hit.Score / divisor, 0.0, 1.0), 4);
            string excerpt = hit.Excerpt ?? string.Empty;
            if (excerpt.Length > 200) excerpt = excerpt[..200];

            var fileHit = new FileHit(
                Path: hit.Path,
                Kind: string.IsNullOrWhiteSpace(hit.Kind) ? dbKind : hit.Kind,
                Score: normalizedScore,
                MatchType: string.IsNullOrWhiteSpace(hit.MatchType) ? "hybrid" : hit.MatchType,
                Excerpt: excerpt,
                Page: hit.Page,
                Paragraph: hit.Paragraph,
                Version: version
            );

            results.Add(fileHit);
            registry.Register(fileHit.Path, fileHit.Version, mtime, size);
            if (results.Count >= topK) break;
        }

        return results;
    }

    private IReadOnlyList<FileHit> SearchLexicalInternal(
        AppSettings? policySettings,
        string query,
        string? root,
        int topK,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var scope = OpenReadOnlyConnectionScope(ct);
        var connection = scope.Connection;

            // Build FTS query using shared normalization so full-width/accented/case inputs match the indexed FTS5 terms.
            string trimmed = query.Trim();
            var normalizedQuery = SearchText.Normalize(trimmed);
            var parts = (normalizedQuery.Length != 0 ? normalizedQuery : trimmed).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string ftsPattern = string.Join(" ", parts.Select(p => $"\"{p.Replace("\"", "\"\"")}\""));

            // Two lexical channels, supporting both Schema6 unified fts(name,body,seg) and legacy Schema5 fts+fts_seg.
            bool hasFtsSeg;
            using (var schemaCmd = connection.CreateCommand())
            {
                schemaCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='fts_seg'";
                hasFtsSeg = Convert.ToInt64(schemaCmd.ExecuteScalar()) > 0;
            }

            var segmented = SegmentedPattern(trimmed);
            var segmentedAnd = SegmentedAndPattern(trimmed);
            var sourceList = new List<(string table, string pattern)>();
            if (hasFtsSeg)
            {
                sourceList.Add(("fts", ftsPattern));
                if (segmentedAnd.Length != 0) sourceList.Add(("fts_seg", segmentedAnd));
                if (segmented.Length != 0) sourceList.Add(("fts_seg", segmented));
            }
            else
            {
                if (ftsPattern.Length != 0) sourceList.Add(("fts", $"{{name body}} : ({ftsPattern})"));
                if (segmentedAnd.Length != 0) sourceList.Add(("fts", $"seg : ({segmentedAnd})"));
                if (segmented.Length != 0) sourceList.Add(("fts", $"seg : ({segmented})"));
            }
            var sources = sourceList.ToArray();
            var ranked = new List<List<LexicalRow>>();
            int sqlScanLimit = policySettings is not null ? Math.Max(500, topK * 50) : Math.Max(50, topK * 10);
            foreach (var (table, pattern) in sources)
            {
                var sql = new StringBuilder();
                if (string.IsNullOrWhiteSpace(root))
                {
                    int cteLimit = policySettings is not null ? Math.Max(500, topK * 50) : Math.Max(150, topK * 25);
                    sql.Append($@"
                        WITH top_matches AS (
                            SELECT rowid AS seg_id, bm25({table}) AS score
                            FROM {table}
                            WHERE {table} MATCH $ftsPattern
                            ORDER BY bm25({table})
                            LIMIT {cteLimit}
                        )
                        SELECT s.id, s.file, m.score, s.kind AS seg_kind, s.modality,
                               s.loc, s.loc_end, substr(s.excerpt, 1, 220), f.path, f.kind AS file_kind, f.mtime, f.size
                        FROM top_matches m
                        JOIN segments s ON s.id = m.seg_id
                        JOIN files f ON f.id = s.file
                        ORDER BY m.score LIMIT $scanLimit");
                }
                else
                {
                    sql.Append($@"
                        SELECT s.id, s.file, bm25({table}) AS score, s.kind AS seg_kind, s.modality,
                               s.loc, s.loc_end, substr(s.excerpt, 1, 220), f.path, f.kind AS file_kind, f.mtime, f.size
                        FROM {table}
                        JOIN segments s ON s.id = {table}.rowid
                        JOIN files f ON f.id = s.file
                        WHERE {table} MATCH $ftsPattern
                          AND (f.path LIKE $rootPattern ESCAPE '^' OR f.path LIKE $rootPatternAlt ESCAPE '^')
                        ORDER BY bm25({table}) LIMIT $scanLimit");
                }

                var rows = new List<LexicalRow>();
                var seenInSource = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                try
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = sql.ToString();
                    // Bind the pattern of the current source: the segmented iteration must not receive the
                    // literal phrase, or the segmented index is queried with the wrong expression.
                    cmd.Parameters.AddWithValue("$ftsPattern", pattern);
                    // Scan extra segments to allow file-level deduplication and policy authorization filtering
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
                        if (!IsPathAuthorized(path, policySettings)) continue;
                        if (!seenInSource.Add(path)) continue;

                        double bm25 = reader.GetDouble(2);
                        string fileKind = reader.IsDBNull(9) ? "file" : reader.GetString(9);
                        double mtime = reader.IsDBNull(10) ? 0 : reader.GetDouble(10);
                        long size = reader.IsDBNull(11) ? 0 : reader.GetInt64(11);

                        string excerpt = reader.IsDBNull(7) ? "" : reader.GetString(7);
                        if (excerpt.Length > 200) excerpt = excerpt[..200];

                        int? page = null;
                        if (!reader.IsDBNull(5))
                        {
                            page = (int)Math.Round(reader.GetDouble(5));
                        }

                        int? paragraph = null;
                        if (!reader.IsDBNull(6))
                        {
                            double pEnd = reader.GetDouble(6);
                            if (reader.IsDBNull(5) || Math.Abs(pEnd - reader.GetDouble(5)) > 0.001)
                            {
                                paragraph = (int)Math.Round(pEnd);
                            }
                        }

                        string version = FormattableString.Invariant($"{mtime:F6}:{size}");
                        var hit = new FileHit(
                            Path: path,
                            Kind: fileKind,
                            Score: 0, // replaced by the fused score below
                            MatchType: "keyword",
                            Excerpt: excerpt,
                            Page: page,
                            Paragraph: paragraph,
                            Version: version
                        );
                        // bm25() is negative and only comparable inside one FTS table; keep the magnitude as a tie-breaker.
                        rows.Add(new LexicalRow(path, Math.Abs(bm25), hit, mtime, size));
                    }
                }
                catch (SqliteException ex)
                {
                    if (ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6)
                    {
                        throw new McpException(McpErrors.Busy, $"Index database busy: {ex.Message}", ex);
                    }
                    // An expression one source cannot parse must not discard what the other source found.
                    if (ex.Message.Contains("syntax error", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("fts5:", StringComparison.OrdinalIgnoreCase)) continue;
                    throw new McpException(McpErrors.IndexIncompatible, $"Index search error: {ex.Message}", ex);
                }
                ranked.Add(rows);
            }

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
            foreach (var (row, score) in fused.Values
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.Row.Rank)
                .ThenBy(item => item.Row.Path, StringComparer.Ordinal)
                .Take(topK))
            {
                results.Add(row.Hit with { Score = best > 0 ? Math.Round(score / best, 4) : 0 });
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
        if (!IsPathAuthorized(path, policySettings))
        {
            throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is excluded or outside authorized WinSight folders.");
        }

        // 2. Must exist in SQLite index
        long dbFileId = 0;
        double dbMtime = 0;
        long dbSize = 0;
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var scope = OpenReadOnlyConnectionScope(ct);
            var connection = scope.Connection;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, mtime, size FROM files WHERE path = $path";
            cmd.Parameters.AddWithValue("$path", path);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                throw new McpException(McpErrors.ExcludedFile, $"File '{path}' is not recorded in the index database.");
            }
            dbFileId = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
            dbMtime = reader.IsDBNull(1) ? 0 : reader.GetDouble(1);
            dbSize = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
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
            if (isDocumentContainer && !indexStale && dbFileId > 0)
            {
                return await ReadIndexedDocumentSegmentsAsync(path, dbFileId, start, count, currentVersion, indexStale, maxByteLimit, ct).ConfigureAwait(false);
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
        string currentVersion, bool indexStale, int maxByteLimit, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        using var scope = OpenReadOnlyConnectionScope(ct);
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
            var excerpt = reader.IsDBNull(2) ? "" : reader.GetString(2);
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

    public void Dispose()
    {
        // No persistent open connection held; each query opens and disposes its own connection.
    }
}

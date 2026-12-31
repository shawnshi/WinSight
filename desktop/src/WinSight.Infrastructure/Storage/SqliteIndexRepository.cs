using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Storage;

internal enum VecBinIdleMaintenanceReason { None, DeltaCompaction, StaleOrMissing, UpgradeToV4 }

/// <summary>Schema6 reader/writer with unified FTS5; also supports read-only inspection of legacy Schema5 indexes.</summary>
public sealed class SqliteIndexRepository : IIndexRepository, IUsnCheckpointRepository
{
    public const string NativeFormat = "winsight-native-schema6-v1";
    internal static Action<string, Exception?>? OnWarning { get; set; }
    private const string LegacySchema5Format = "winsight-native-schema5-fp16-v1";
    private const string MarkerKey = "native_format";
    private static readonly JsonSerializerOptions MetadataJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions CompactAnchorJson = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static readonly ulong FileUnitHash = CompactVectorIndex.ComputeUnitHash("file");
    private const string Tokenizer = "porter unicode61 remove_diacritics 2 categories 'L* N* Co M*'";
    private const string EmbeddableSegmentPredicate = "kind IN ('chunk', 'page', 'cells', 'lines') AND length(trim(coalesce(excerpt,''))) > 0";
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly int readPoolSize;
    private readonly SemaphoreSlim readGate;
    private readonly SemaphoreSlim auxReadGate = new(1, 1);
    private readonly ConcurrentQueue<SqliteConnection> readPool = new();
    private readonly List<SqliteConnection> allReadConnections = new();
    private readonly object readPoolSync = new();
    private readonly object vectorCacheSync = new();
    private readonly Action<IndexInitializationStage>? initializationCheckpoint;
    private readonly bool readOnlyMode;
    private SqliteConnection? connection;
    private SqliteConnection? readConnection;
    private SqliteConnection? auxReadConnection;
    private long externalHydrationGen;
    private (long ReadVersion, long ConnVersion, CompactVectorIndex Index)? vectorCache;
    private (long ReadVersion, long ConnVersion, long VectorSeq, IReadOnlyDictionary<long, IndexedFile> Headers, Lazy<PathSearchIndex> PathIndex)? headerCache;
    private const int WordEvidenceLruCapacity = 64;
    private readonly record struct WordEvidenceCacheKey(
        string Query,
        string? Kind,
        string? Root,
        int WordLimit,
        bool NeedsSourceAnchors,
        Func<string, bool>? Authorize,
        string? FilterSignature,
        int MinCoverageBps = 0);
    private sealed class WordEvidenceKeyComparer : IEqualityComparer<WordEvidenceCacheKey>
    {
        public static readonly WordEvidenceKeyComparer Instance = new();
        public bool Equals(WordEvidenceCacheKey x, WordEvidenceCacheKey y) =>
            x.WordLimit == y.WordLimit
            && x.NeedsSourceAnchors == y.NeedsSourceAnchors
            && x.MinCoverageBps == y.MinCoverageBps
            && ReferenceEquals(x.Authorize, y.Authorize)
            && string.Equals(x.Query, y.Query, StringComparison.Ordinal)
            && string.Equals(x.Kind, y.Kind, StringComparison.Ordinal)
            && string.Equals(x.Root, y.Root, StringComparison.Ordinal)
            && string.Equals(x.FilterSignature, y.FilterSignature, StringComparison.Ordinal);

        public int GetHashCode(WordEvidenceCacheKey obj) =>
            HashCode.Combine(
                obj.Query,
                obj.Kind,
                obj.Root,
                obj.WordLimit,
                obj.NeedsSourceAnchors,
                obj.Authorize is null ? 0 : RuntimeHelpers.GetHashCode(obj.Authorize),
                obj.FilterSignature,
                obj.MinCoverageBps);
    }
    private sealed record WordEvidenceCacheEntry(
        WordEvidenceCacheKey Key,
        long ReadVersion,
        long ConnVersion,
        long LexicalSeq,
        IReadOnlyList<WordEvidence> Matches);
    private sealed record SchemaFlags(
        bool HasFileAnchorsTable,
        bool HasFileAnchorsRows,
        bool HasLegacyInfoAnchors,
        bool UnifiedFts,
        bool HasCoveringIndexes,
        bool HasSegmentsVecIndex);

    private string? cachedVectorProfileId;
    private string? lastKnownVectorProfileId;
    private bool lastKnownHasVectors;
    private (long ReadVersion, long ConnVersion, long LexicalSeq, string Query, string? Kind, string? Root, int WordLimit, bool NeedsSourceAnchors, Func<string, bool>? Authorize, IReadOnlyList<WordEvidence> Matches, string? FilterSignature)? lastWordEvidence;
    private readonly LinkedList<WordEvidenceCacheEntry> wordEvidenceLru = new();
    private readonly Dictionary<WordEvidenceCacheKey, LinkedListNode<WordEvidenceCacheEntry>> wordEvidenceByKey = new(WordEvidenceKeyComparer.Instance);
    private readonly LexHydrationCache hotCaches = new();
    private (long ReadVersion, long ConnVersion, long VectorSeq, (long SegId, long FileId, string? Excerpt)[] Rows)? emptyExcerptVecCache;
    private (long ReadVersion, long ConnVersion, long VectorSeq, long LexicalSeq, SchemaFlags Flags)? schemaFlagsCache;
    private readonly HashSet<string> dirtyVectorPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> dirtyVectorSeqs = new(StringComparer.Ordinal);
    private readonly HashSet<string> dirtyHeaderPaths = new(StringComparer.Ordinal);
    private (string Path, LexBinIndex Index)? lexBinCache;
    private SegmentMetaMmap? metaMmapCache;
    private bool metaMmapChecked;
    private long vectorWriteSeq;
    private long headerWriteSeq;
    private long lexicalWriteSeq;
    private long vectorCacheSeq;
    private int inflightVectorWrites;
    private readonly ConcurrentDictionary<long, SqliteConnection> activeReadConns = new();
    private long activeReadOpGen;
    private sealed record WriterVecFpCache(long DataVersion, string Encoding, long Epoch, long Count, long MaxId, long SumId);
    private sealed record DeltaChainTailCache(string BaseFingerprint, long DeltaLength, string TailFingerprint);
    private long lastObservedConnDataVersion = -1;
    private long lastWriteTxConnDataVersion = -1;
    private sealed record SegmentVectorCountsCache(long AuxDataVersion, long TotalSegments, long EmbeddedSegments);
    private WriterVecFpCache? cachedWriterVecFp;
    private DeltaChainTailCache? cachedDeltaChainTail;
    private SegmentVectorCountsCache? cachedSegmentVectorCounts;
    private VecBinDeltaCollector? activeDeltaCollector;
    private int inLocalWriteTx;
    private int schemaVersion;
    private PreparedUpsertStatements? cachedUpsertStmts;
    private bool writable;
    private bool disposed;
    private long previewInvalidationSeq;
    internal long PreviewInvalidationSeq => Interlocked.Read(ref previewInvalidationSeq);

    public string DatabasePath { get; }
    public bool UseInt8Quantization { get; set; }

    public SqliteIndexRepository(string databasePath) : this(databasePath, null, false) { }

    public SqliteIndexRepository(string databasePath, bool readOnly) : this(databasePath, null, readOnly) { }

    internal SqliteIndexRepository(string databasePath, Action<IndexInitializationStage>? initializationCheckpoint, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
        this.initializationCheckpoint = initializationCheckpoint;
        readOnlyMode = readOnly;
        readPoolSize = readOnly ? 1 : Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        readGate = new SemaphoreSlim(readPoolSize, readPoolSize);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => RunAsync(() => { InitializeCore(cancellationToken); return 0; }, cancellationToken);

    private void InitializeCore(CancellationToken ct)
    {
        if (Volatile.Read(ref connection) != null) return;
        ct.ThrowIfCancellationRequested();
        if (!readOnlyMode && Path.GetDirectoryName(DatabasePath) is { Length: > 0 } indexDir)
            IndexRebuildCoordinator.TryRecoverInterruptedSwitch(indexDir);
        if (!File.Exists(DatabasePath))
        {
            if (readOnlyMode) throw new FileNotFoundException("Index database does not exist.", DatabasePath);
            CreateAndPublishDatabase(ct);
        }
        var db = Open(DatabasePath, SqliteOpenMode.ReadOnly);
        SqliteConnection? readDb = null;
        SqliteConnection? auxReadDb = null;
        try
        {
            schemaVersion = ValidateSchema(db);
            string? marker = Scalar(db, null, "SELECT value FROM meta WHERE key=$key", ("$key", MarkerKey)) as string;
            if (schemaVersion == 6)
            {
                if (marker != null && marker != NativeFormat) throw new InvalidDataException("Unsupported native index format.");
                writable = !readOnlyMode && marker == NativeFormat;
            }
            else
            {
                if (marker != null && marker != LegacySchema5Format && marker != NativeFormat)
                    throw new InvalidDataException("Unsupported native index format.");
                writable = false;
            }
            if (writable)
            {
                db.Dispose();
                db = Open(DatabasePath, SqliteOpenMode.ReadWrite);
                schemaVersion = ValidateSchema(db);
                if (!Equals(Scalar(db, null, "SELECT value FROM meta WHERE key=$key", ("$key", MarkerKey)), NativeFormat))
                    throw new InvalidDataException("Index format changed while opening.");
                Execute(db, null, "PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
                Execute(db, null, """
                    CREATE TABLE IF NOT EXISTS index_tasks (
                        path TEXT PRIMARY KEY,
                        root TEXT NOT NULL,
                        code INTEGER NOT NULL,
                        kind TEXT NOT NULL,
                        tombstone TEXT,
                        state TEXT NOT NULL,
                        attempts INTEGER NOT NULL DEFAULT 0,
                        due_utc TEXT NOT NULL,
                        seen_utc TEXT NOT NULL,
                        reason TEXT
                    );
                    CREATE INDEX IF NOT EXISTS ix_index_tasks_due ON index_tasks(state, due_utc);
                    CREATE INDEX IF NOT EXISTS ix_index_tasks_seen ON index_tasks(seen_utc);
                    CREATE TABLE IF NOT EXISTS usn_checkpoints (
                        volume_serial TEXT PRIMARY KEY,
                        journal_id TEXT,
                        next_usn TEXT,
                        reconcile_utc TEXT
                    );
                    CREATE TABLE IF NOT EXISTS embedding_cache (
                        profile_id TEXT NOT NULL,
                        prompt_hash BLOB NOT NULL,
                        vec BLOB NOT NULL,
                        updated_utc TEXT NOT NULL,
                        PRIMARY KEY (profile_id, prompt_hash)
                    ) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS ocr_cache (
                        sha256 BLOB NOT NULL,
                        page_index INTEGER NOT NULL,
                        model_profile TEXT NOT NULL,
                        text TEXT NOT NULL,
                        regions_json TEXT NOT NULL,
                        truncated INTEGER NOT NULL,
                        updated_utc TEXT NOT NULL,
                        PRIMARY KEY (sha256, page_index, model_profile)
                    ) WITHOUT ROWID;
                    """);
                Execute(db, null, """
                    UPDATE index_tasks SET
                        state = CASE WHEN attempts + 1 >= 4 THEN 'Failed' ELSE 'Pending' END,
                        attempts = CASE WHEN attempts + 1 >= 4 THEN 8 ELSE attempts + 1 END
                    WHERE state = 'Running';
                    UPDATE index_tasks SET state = 'Pending' WHERE state = 'Stabilizing';
                    """);
            }
            ct.ThrowIfCancellationRequested();
            if (readOnlyMode)
            {
                readConnection = db;
                auxReadConnection = null;
                lock (readPoolSync)
                {
                    allReadConnections.Clear();
                    while (readPool.TryDequeue(out _)) { }
                    allReadConnections.Add(db);
                    readPool.Enqueue(db);
                }
                Volatile.Write(ref lastObservedConnDataVersion, -1);
                Volatile.Write(ref connection, db);
            }
            else
            {
                var openedReaders = new List<SqliteConnection>(readPoolSize);
                try
                {
                    for (int i = 0; i < readPoolSize; i++)
                    {
                        var r = Open(DatabasePath, SqliteOpenMode.ReadOnly);
                        _ = Scalar(r, null, "PRAGMA data_version");
                        openedReaders.Add(r);
                    }
                    readDb = openedReaders[0];
                    auxReadDb = Open(DatabasePath, SqliteOpenMode.ReadOnly, isAuxRead: true);
                    readConnection = readDb;
                    auxReadConnection = auxReadDb;
                    lock (readPoolSync)
                    {
                        allReadConnections.Clear();
                        while (readPool.TryDequeue(out _)) { }
                        foreach (var r in openedReaders)
                        {
                            allReadConnections.Add(r);
                            readPool.Enqueue(r);
                        }
                    }
                    Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(db, null, "PRAGMA data_version")));
                    Volatile.Write(ref connection, db);
                }
                catch
                {
                    foreach (var r in openedReaders)
                    {
                        try { r.Dispose(); } catch { }
                    }
                    readDb = null;
                    throw;
                }
            }
        }
        catch
        {
            Volatile.Write(ref connection, null);
            readConnection = null;
            auxReadConnection = null;
            lock (readPoolSync)
            {
                foreach (var r in allReadConnections)
                {
                    if (!ReferenceEquals(r, db))
                    {
                        try { r.Dispose(); } catch { }
                    }
                }
                allReadConnections.Clear();
                while (readPool.TryDequeue(out _)) { }
            }
            auxReadDb?.Dispose();
            db.Dispose();
            throw;
        }
    }

    private void CreateAndPublishDatabase(CancellationToken ct)
    {
        RefuseOrphanSidecars();
        string directory = Path.GetDirectoryName(DatabasePath)!;
        Directory.CreateDirectory(directory);
        string stagingPath = Path.Combine(directory, $".{Path.GetFileName(DatabasePath)}.{Guid.NewGuid():N}.initializing");
        // NM-BR-09: never expose the reserved empty file as the index. CreateNew owns only this private pathname.
        using (var reservation = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var staged = Open(stagingPath, SqliteOpenMode.ReadWrite))
            {
                Execute(staged, null, "PRAGMA page_size=8192; PRAGMA auto_vacuum=INCREMENTAL; PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
                using (var tx = staged.BeginTransaction(deferred: false))
                {
                    Execute(staged, tx, Schema);
                    initializationCheckpoint?.Invoke(IndexInitializationStage.SchemaCreated);
                    ct.ThrowIfCancellationRequested();
                    Execute(staged, tx, "INSERT INTO meta(key,value) VALUES($key,$value)", ("$key", MarkerKey), ("$value", NativeFormat));
                    ct.ThrowIfCancellationRequested();
                    tx.Commit();
                }
                ValidateSchema(staged);
                if (Convert.ToInt64(Scalar(staged, null, "PRAGMA wal_checkpoint(TRUNCATE)")) != 0)
                    throw new IOException("Private database checkpoint did not complete; index was not published.");
            }
            if (File.Exists(stagingPath + "-wal") || File.Exists(stagingPath + "-shm") || File.Exists(stagingPath + "-journal"))
                throw new IOException("Private database still has sidecars after closing; index was not published.");
            initializationCheckpoint?.Invoke(IndexInitializationStage.BeforePublish);
            ct.ThrowIfCancellationRequested();
            RefuseOrphanSidecars();
            try { File.Move(stagingPath, DatabasePath, overwrite: false); }
            catch (IOException) when (File.Exists(DatabasePath))
            {
                // A concurrent publisher won. InitializeCore validates that file read-only; never replace/delete it.
            }
        }
        finally
        {
            // Only paths reserved by this initializer, never DatabasePath or any target sidecars.
            File.Delete(stagingPath + "-journal");
            File.Delete(stagingPath + "-wal");
            File.Delete(stagingPath + "-shm");
            File.Delete(stagingPath);
        }
    }

    private void RefuseOrphanSidecars()
    {
        if (!File.Exists(DatabasePath) && (File.Exists(DatabasePath + "-wal") || File.Exists(DatabasePath + "-shm") || File.Exists(DatabasePath + "-journal")))
            throw new InvalidDataException("Orphan SQLite sidecars exist; refusing to create an index over them.");
    }

    private static long ComputeWriterMmapBytes(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && !path.StartsWith(':') && File.Exists(path))
            {
                long len = new FileInfo(path).Length;
                if (len >= 16L * 1024 * 1024)
                    return Math.Min(268435456L, len);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return 0L;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode, bool isAuxRead = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 30
        }.ToString());
        try
        {
            db.Open();
            try
            {
                if (mode != SqliteOpenMode.ReadOnly)
                {
                    long mmapBytes = ComputeWriterMmapBytes(path);
                    Execute(db, null, $"PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-65536; PRAGMA mmap_size={mmapBytes}; PRAGMA journal_size_limit=67108864;");
                }
                else
                {
                    var memInfo = GC.GetGCMemoryInfo();
                    ulong totalPhys = memInfo.TotalAvailableMemoryBytes > 0 ? (ulong)memInfo.TotalAvailableMemoryBytes : 0UL;
                    long availPhysSigned = memInfo.TotalAvailableMemoryBytes - memInfo.MemoryLoadBytes;
                    ulong availPhys = availPhysSigned > 0 ? (ulong)availPhysSigned : totalPhys / 2;
                    long readerMmapBytes = isAuxRead
                        ? 0L
                        : ComputeRecommendedReaderMmapBytes(totalPhys, availPhys);
                    int readCacheKb = isAuxRead
                        ? -4096
                        : (totalPhys >= 14UL * 1024 * 1024 * 1024 ? -131072 : -32768);
                    Execute(db, null, $"PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY; PRAGMA cache_size={readCacheKb};");
                    if (readerMmapBytes > 0)
                    {
                        try
                        {
                            Execute(db, null, $"PRAGMA mmap_size={readerMmapBytes};");
                        }
                        catch (SqliteException ex)
                        {
                            OnWarning?.Invoke($"SQLite reader mmap_size={readerMmapBytes} unavailable; falling back to 0.", ex);
                            try { Execute(db, null, "PRAGMA mmap_size=0;"); } catch (SqliteException) { }
                        }
                    }
                    else
                    {
                        Execute(db, null, "PRAGMA mmap_size=0;");
                    }
                }
            }
            catch (SqliteException) { }
            // Query-only collation: Windows ordinal path casing without changing the on-disk tokenizer or indexes.
            db.CreateCollation("WINSIGHT_PATH", StringComparer.OrdinalIgnoreCase.Compare);
            string? lastLiteralJson = null;
            string[] literals = [];
            string? lastMaskPath = null;
            long lastPathMask = 0;
            db.CreateFunction<object?, string?, string, long>("WINSIGHT_LITERAL_MASK", (textObj, name, json) =>
            {
                if (!string.Equals(lastLiteralJson, json, StringComparison.Ordinal))
                {
                    literals = JsonSerializer.Deserialize<string[]>(json) ?? throw new InvalidDataException("Missing literal query.");
                    lastLiteralJson = json;
                    lastMaskPath = null;
                    lastPathMask = 0;
                }
                string pathKey = name ?? "";
                if (!string.Equals(lastMaskPath, pathKey, StringComparison.Ordinal))
                {
                    lastMaskPath = pathKey;
                    lastPathMask = DocumentSearchQuery.PathLiteralMask(pathKey, literals);
                }
                return DocumentSearchQuery.LiteralMask(StorageTextCodec.Decode(textObj), null, literals, lastPathMask);
            }, isDeterministic: true);
            db.CreateFunction<object?, string?>("WINSIGHT_DECODE_TEXT", StorageTextCodec.Decode, isDeterministic: true);
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static int ValidateSchema(SqliteConnection db)
    {
        long version = Convert.ToInt64(Scalar(db, null, "PRAGMA user_version"));
        if (version is not (5 or 6))
            throw new InvalidDataException("Only schema5 and schema6 are supported; no automatic migration or clearing is permitted.");
        bool isV6 = version == 6;
        if (isV6)
        {
            try
            {
                Execute(db, null, "CREATE TABLE IF NOT EXISTS file_anchors(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, anchors_json TEXT NOT NULL)");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS files_state ON files(state,kind)");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_files_path_nocase ON files(path COLLATE NOCASE)");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS segments_file ON segments(file)");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_segments_vec ON segments(file, id, kind, modality, loc, loc_end) WHERE vec IS NOT NULL");
                Execute(db, null, $"CREATE INDEX IF NOT EXISTS ix_segments_pending_vec ON segments(id, file, kind) WHERE vec IS NULL AND {EmbeddableSegmentPredicate}");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_segments_vec_empty_excerpt ON segments(id, file) WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0)");
            }
            catch (SqliteException error) when (error.SqliteErrorCode == 8)
            {
            }
        }
        var columns = new Dictionary<string, string[]>
        {
            ["meta"] = ["key", "value"],
            ["files"] = ["id", "path", "kind", "size", "mtime", "inode", "device", "state", "detail", "info", "indexed_at"],
            ["segments"] = ["id", "file", "kind", "modality", "loc", "loc_end", "excerpt", "vec"],
            ["fts"] = isV6 ? ["name", "body", "seg"] : ["name", "body", "original"]
        };
        var types = new Dictionary<string, string[]>
        {
            ["meta"] = ["TEXT", "TEXT"],
            ["files"] = ["INTEGER", "TEXT", "TEXT", "INTEGER", "REAL", "INTEGER", "INTEGER", "TEXT", "TEXT", "TEXT", "REAL"],
            ["segments"] = ["INTEGER", "INTEGER", "TEXT", "TEXT", "REAL", "REAL", "TEXT", "BLOB"]
        };
        foreach (var entry in columns)
        {
            using var cmd = Command(db, null, $"PRAGMA table_info({entry.Key})");
            using var reader = cmd.ExecuteReader();
            var names = new List<string>();
            while (reader.Read())
            {
                int index = names.Count;
                names.Add(reader.GetString(1));
                if (entry.Key == "fts") continue;
                if (index >= types[entry.Key].Length || !reader.GetString(2).Equals(types[entry.Key][index], StringComparison.OrdinalIgnoreCase) ||
                    reader.GetInt32(5) != (index == 0 ? 1 : 0)) throw new InvalidDataException($"Unsupported {entry.Key} column types/primary key.");
                bool required = entry.Key switch { "meta" => index == 1, "files" => index is >= 1 and <= 7, _ => index is >= 1 and <= 3 };
                if ((reader.GetInt32(3) != 0) != required) throw new InvalidDataException($"Unsupported {entry.Key} nullability.");
            }
            if (!names.SequenceEqual(entry.Value)) throw new InvalidDataException($"Unsupported {entry.Key} columns.");
        }
        if (Convert.ToInt64(Scalar(db, null, "SELECT count(*) FROM pragma_foreign_key_list('segments') WHERE [table]='files' AND [from]='file' AND [to]='id' AND on_delete='CASCADE'")) != 1 ||
            Convert.ToInt64(Scalar(db, null, "SELECT count(*) FROM pragma_foreign_key_list('segments')")) != 1)
            throw new InvalidDataException("Unsupported segments foreign key.");
        if (Convert.ToInt64(Scalar(db, null, "SELECT count(*) FROM pragma_index_list('files') i WHERE i.[unique]=1 AND (SELECT count(*) FROM pragma_index_info(i.name))=1 AND (SELECT name FROM pragma_index_info(i.name))='path'")) < 1)
            throw new InvalidDataException("Missing unique file path constraint.");
        string? fts = Scalar(db, null, "SELECT sql FROM sqlite_master WHERE name='fts' AND type='table'") as string;
        if (fts == null || !fts.Contains("fts5", StringComparison.OrdinalIgnoreCase) || !fts.Contains(Tokenizer, StringComparison.Ordinal) ||
            (!isV6 && !fts.Contains("original UNINDEXED", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unsupported FTS layout/tokenizer.");
        string? segmented = Scalar(db, null, "SELECT sql FROM sqlite_master WHERE name='fts_seg' AND type='table'") as string;
        if (isV6)
        {
            if (segmented != null) throw new InvalidDataException("Schema6 forbids legacy fts_seg table.");
        }
        else if (segmented != null && !segmented.Contains("fts5", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Unsupported segmented FTS layout.");
        }
        using var objects = Command(db, null, "SELECT name,type FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'");
        using var rows = objects.ExecuteReader();
        var allowedTables = new HashSet<string>(["meta", "files", "file_anchors", "segments", "fts", "fts_data", "fts_idx", "fts_content", "fts_docsize", "fts_config", "index_tasks", "usn_checkpoints", "embedding_cache", "ocr_cache"], StringComparer.Ordinal);
        if (!isV6)
            allowedTables.UnionWith(["fts_seg", "fts_seg_data", "fts_seg_idx", "fts_seg_content", "fts_seg_docsize", "fts_seg_config"]);
        while (rows.Read())
            if (rows.GetString(1) is "trigger" or "view" || (rows.GetString(1) == "table" && !allowedTables.Contains(rows.GetString(0))))
                throw new InvalidDataException("Unknown database objects; refusing an unsafe index.");
        return (int)version;
    }

    private async Task<T> RunPreparedAsync<TPrep, T>(Func<TPrep> prepare, Func<TPrep, T> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        var prepared = await Task.Run(() => { ct.ThrowIfCancellationRequested(); return prepare(); }, ct).ConfigureAwait(false);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return action(prepared);
        }
        finally { gate.Release(); }
    }

    private async Task<T> RunAsync<T>(Func<T> action, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (readOnlyMode)
            {
                await readGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    return await Task.Run(() => { ct.ThrowIfCancellationRequested(); return action(); }, ct).ConfigureAwait(false);
                }
                finally { readGate.Release(); }
            }
            ObjectDisposedException.ThrowIf(disposed, this);
            return await Task.Run(() => { ct.ThrowIfCancellationRequested(); return action(); }, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task<T> RunReadAsync<T>(Func<T> action, CancellationToken ct)
    {
        if (Volatile.Read(ref connection) is null)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { ObjectDisposedException.ThrowIf(disposed, this); InitializeCore(ct); }
            finally { gate.Release(); }
        }
        var trace = SearchDiagnosticsContext.Current;
        if (trace is not null)
        {
            long tGate = Stopwatch.GetTimestamp();
            await readGate.WaitAsync(ct).ConfigureAwait(false);
            trace.ReadGateWaitMs += Stopwatch.GetElapsedTime(tGate).TotalMilliseconds;
        }
        else
        {
            await readGate.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await Task.Run(() => { ct.ThrowIfCancellationRequested(); return action(); }, ct).ConfigureAwait(false);
        }
        finally { readGate.Release(); }
    }

    private T Read<T>(CancellationToken ct, Func<SqliteConnection, SqliteTransaction, T> action)
    {
        InitializeCore(ct);
        using var tx = connection!.BeginTransaction(deferred: true);
        var result = action(connection, tx);
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return result;
    }

    private void AcquireAllReadSlots(CancellationToken ct)
    {
        int acquired = 0;
        try
        {
            while (acquired < readPoolSize)
            {
                readGate.Wait(ct);
                acquired++;
            }
        }
        catch
        {
            if (acquired > 0) readGate.Release(acquired);
            throw;
        }
    }

    private async Task AcquireAllReadSlotsAsync(CancellationToken ct)
    {
        int acquired = 0;
        try
        {
            while (acquired < readPoolSize)
            {
                await readGate.WaitAsync(ct).ConfigureAwait(false);
                acquired++;
            }
        }
        catch
        {
            if (acquired > 0) readGate.Release(acquired);
            throw;
        }
    }

    private void ReleaseAllReadSlots() => readGate.Release(readPoolSize);

    private void ShrinkAllReadConnections()
    {
        lock (readPoolSync)
        {
            foreach (var r in allReadConnections)
            {
                try { Execute(r, null, "PRAGMA shrink_memory;"); } catch (SqliteException) { }
            }
        }
        try { if (auxReadConnection != null) Execute(auxReadConnection, null, "PRAGMA shrink_memory;"); } catch (SqliteException) { }
    }

    private void SetAllReadConnectionsMmap(long mmapBytes)
    {
        lock (readPoolSync)
        {
            foreach (var r in allReadConnections)
            {
                try { Execute(r, null, $"PRAGMA mmap_size={mmapBytes};"); } catch (SqliteException) { }
            }
        }
    }

    internal static long ComputeRecommendedReaderMmapBytes(ulong totalPhysicalBytes, ulong availablePhysicalBytes)
    {
        const ulong GiB = 1024UL * 1024 * 1024;
        const ulong MiB = 1024UL * 1024;
        if (totalPhysicalBytes == 0 || availablePhysicalBytes < 2UL * GiB)
            return 0L;
        if (availablePhysicalBytes < 4UL * GiB || totalPhysicalBytes < 16UL * GiB)
            return (long)(256UL * MiB);
        if (totalPhysicalBytes < 32UL * GiB)
            return (long)(512UL * MiB);
        return (long)(1024UL * MiB);
    }

    private long ComputeCurrentReaderMmapBytes()
    {
        var memInfo = GC.GetGCMemoryInfo();
        ulong totalPhys = memInfo.TotalAvailableMemoryBytes > 0 ? (ulong)memInfo.TotalAvailableMemoryBytes : 0UL;
        long availPhysSigned = memInfo.TotalAvailableMemoryBytes - memInfo.MemoryLoadBytes;
        ulong availPhys = availPhysSigned > 0 ? (ulong)availPhysSigned : totalPhys / 2;
        return ComputeRecommendedReaderMmapBytes(totalPhys, availPhys);
    }

    private T ReadOnReader<T>(CancellationToken ct, Func<SqliteConnection, SqliteTransaction, T> action)
    {
        ct.ThrowIfCancellationRequested();
        SqliteConnection? leased = null;
        bool fromPool = false;
        if (readPool.TryDequeue(out leased))
        {
            fromPool = true;
        }
        var db = leased ?? readConnection ?? connection!;
        long opGen = 0;
        CancellationTokenRegistration interruptReg = default;
        if (ct.CanBeCanceled)
        {
            opGen = Interlocked.Increment(ref activeReadOpGen);
            activeReadConns[opGen] = db;
            long capturedGen = opGen;
            interruptReg = ct.Register(() =>
            {
                if (!activeReadConns.TryGetValue(capturedGen, out var target))
                    return;
                try
                {
                    if (target.Handle is { IsInvalid: false } handle)
                        SQLitePCL.raw.sqlite3_interrupt(handle);
                }
                catch { }
            });
        }
        try
        {
            using var tx = db.BeginTransaction(deferred: true);
            var result = action(db, tx);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return result;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("SQLite read interrupted by cancellation.", ex, ct);
        }
        finally
        {
            if (ct.CanBeCanceled)
            {
                activeReadConns.TryRemove(opGen, out _);
                interruptReg.Dispose();
            }
            if (fromPool && leased is not null)
            {
                readPool.Enqueue(leased);
            }
        }
    }

    private async Task<T> RunAuxReadAsync<T>(Func<SqliteConnection, SqliteTransaction, T> action, CancellationToken ct)
    {
        if (Volatile.Read(ref connection) is null)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { ObjectDisposedException.ThrowIf(disposed, this); InitializeCore(ct); }
            finally { gate.Release(); }
        }
        if (auxReadConnection is null)
            return await RunReadAsync(() => ReadOnReader(ct, action), ct).ConfigureAwait(false);
        await auxReadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var db = auxReadConnection;
                using var tx = db.BeginTransaction(deferred: true);
                var result = action(db, tx);
                ct.ThrowIfCancellationRequested();
                tx.Commit();
                return result;
            }, ct).ConfigureAwait(false);
        }
        finally { auxReadGate.Release(); }
    }

    /// <summary>What a write does to the cached decoded vectors: nothing, specific files, metadata-only, or everything.</summary>
    private enum VectorEffect { All, None, Files, MetadataOnly }

    private void Write(CancellationToken ct, Action<SqliteConnection, SqliteTransaction> action, VectorEffect effect = VectorEffect.All, params string?[] touchedPaths)
        => WriteCore(ct, (db, tx) => { action(db, tx); return (touchedPaths, effect is VectorEffect.All or VectorEffect.Files); }, effect, invalidatesLexical: effect != VectorEffect.None || touchedPaths.Length > 0);

    private void Write(CancellationToken ct, Func<SqliteConnection, SqliteTransaction, IReadOnlyCollection<string?>> action, VectorEffect effect, bool invalidatesLexical = true)
        => WriteCore(ct, (db, tx) => (action(db, tx), effect is VectorEffect.All or VectorEffect.Files), effect, invalidatesLexical);

    private void WriteWithMutationFlag(CancellationToken ct, Func<SqliteConnection, SqliteTransaction, (IReadOnlyCollection<string?> TouchedPaths, bool VectorsMutated)> action, VectorEffect effect, bool invalidatesLexical = true, bool autoAppendDelta = true)
        => WriteCore(ct, action, effect, invalidatesLexical, autoAppendDelta);

    private sealed class VecBinDeltaCollector(
        string vecBinPath,
        string profileId,
        string baseFingerprint,
        string prevFingerprint,
        string encoding,
        long currentEpoch,
        long prevCount,
        long prevMaxId,
        long prevSumId)
    {
        private readonly HashSet<long> removedFileIds = [];
        private readonly Dictionary<long, List<CompactVectorIndex.DeltaVectorRecord>> addedByFile = [];
        private readonly float[] scratch = new float[CompactVectorIndex.Dimension];
        private long removedCount;
        private long removedSumId;
        private long removedMaxId;
        private long addedCount;
        private long addedSumId;

        internal bool HasChanges => removedFileIds.Count > 0 || addedCount > 0;
        internal string VecBinPath => vecBinPath;
        internal string ProfileId => profileId;
        internal string BaseFingerprint => baseFingerprint;
        internal string PrevFingerprint => prevFingerprint;

        internal bool RecordRemovedFileVectors(SqliteConnection db, SqliteTransaction tx, long fileId)
        {
            bool hadPendingAdded = false;
            if (addedByFile.Remove(fileId, out var pendingAdded))
            {
                hadPendingAdded = pendingAdded.Count > 0;
                addedCount -= pendingAdded.Count;
                foreach (var rec in pendingAdded)
                    addedSumId -= rec.SegmentId;
            }
            if (!removedFileIds.Add(fileId))
                return hadPendingAdded;

            bool hadOldDbVecs = false;
            using var cmd = Command(db, tx, "SELECT id FROM segments WHERE file=$id AND vec IS NOT NULL", ("$id", fileId));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                hadOldDbVecs = true;
                long segId = r.GetInt64(0);
                removedCount++;
                removedSumId += segId;
                if (segId > removedMaxId) removedMaxId = segId;
            }
            if (!hadOldDbVecs)
                removedFileIds.Remove(fileId);
            return hadOldDbVecs || hadPendingAdded;
        }

        internal void RecordInsertedVector(long fileId, long segId, IndexSegment seg, byte[] encodedBlob)
        {
            var q = new sbyte[CompactVectorIndex.Dimension];
            CompactVectorIndex.QuantizeFromBlob(encodedBlob, scratch, q, out float scale);
            string ch;
            ulong uh;
            if (seg.Source is { } src)
            {
                ch = string.IsNullOrWhiteSpace(src.Channel) ? "body" : src.Channel;
                uh = CompactVectorIndex.ComputeUnitHash(ComputeUnitString(src, seg.Kind, seg.Location, seg.LocationEnd));
            }
            else
            {
                ch = seg.Modality == "image" ? "page-visual" : seg.Modality;
                uh = seg.Kind is "name" or "chunk"
                    ? FileUnitHash
                    : CompactVectorIndex.ComputeUnitHash($"{seg.Kind}:{seg.Location}:{seg.LocationEnd}");
            }
            var rec = new CompactVectorIndex.DeltaVectorRecord(segId, fileId, uh, scale, ch, q);
            if (!addedByFile.TryGetValue(fileId, out var list))
            {
                list = [];
                addedByFile[fileId] = list;
            }
            list.Add(rec);
            addedCount++;
            addedSumId += segId;
        }

        internal (long NewEpoch, long NewCount, long NewMaxId, long NewSumId, string NewFingerprint, long[] DeletedFileIds, CompactVectorIndex.DeltaVectorRecord[] Records) BuildCommitPayload(
            SqliteConnection db, SqliteTransaction tx)
        {
            long newEpoch = currentEpoch + 1;
            long newCount = prevCount - removedCount + addedCount;
            long newSumId = prevSumId - removedSumId + addedSumId;
            var records = addedCount > 0 ? new CompactVectorIndex.DeltaVectorRecord[addedCount] : [];
            int pos = 0;
            long addedMaxId = 0;
            foreach (var list in addedByFile.Values)
            {
                foreach (var rec in list)
                {
                    records[pos++] = rec;
                    if (rec.SegmentId > addedMaxId) addedMaxId = rec.SegmentId;
                }
            }
            long newMaxId;
            if (newCount == 0)
            {
                newMaxId = 0;
            }
            else if (removedMaxId < prevMaxId)
            {
                newMaxId = Math.Max(prevMaxId, addedMaxId);
            }
            else
            {
                long dbMaxId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments WHERE vec IS NOT NULL") ?? 0L);
                newMaxId = Math.Max(addedMaxId, dbMaxId);
            }
            string newFp = FormatVecFingerprint(encoding, newEpoch, newCount, newMaxId, newSumId);
            var delIds = removedFileIds.Count > 0 ? removedFileIds.ToArray() : [];
            return (newEpoch, newCount, newMaxId, newSumId, newFp, delIds, records);
        }
    }

    private VecBinDeltaCollector? TryBeginAutoDeltaCollector(SqliteConnection db, SqliteTransaction tx, long connVerBeforeTx)
    {
        if (string.IsNullOrEmpty(DatabasePath)) return null;
        string vecBinPath = DatabasePath + ".vecbin";
        if (!TryResolveDeltaChainTail(vecBinPath, out var baseHdr, out var expectedChainFp)
            || expectedChainFp is null)
        {
            return null;
        }
        if (!TryParseVecFingerprint(expectedChainFp, out var chainEnc, out long chainEpoch, out long fpCount, out long fpMaxId, out long fpSumId))
            return null;

        string? profileId = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
        if (string.IsNullOrWhiteSpace(profileId) || !string.Equals(baseHdr.ProfileId, profileId, StringComparison.Ordinal))
            return null;
        string dbEnc = Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string ?? string.Empty;
        if (!string.Equals(dbEnc, chainEnc, StringComparison.Ordinal))
            return null;
        long dbEpoch = ReadVecEpoch(db, tx);
        if (dbEpoch != chainEpoch)
            return null;

        var fpCache = Volatile.Read(ref cachedWriterVecFp);
        if (fpCache is not null
            && fpCache.DataVersion == connVerBeforeTx
            && string.Equals(fpCache.Encoding, dbEnc, StringComparison.Ordinal)
            && fpCache.Epoch == dbEpoch)
        {
            fpCount = fpCache.Count;
            fpMaxId = fpCache.MaxId;
            fpSumId = fpCache.SumId;
        }
        return new VecBinDeltaCollector(vecBinPath, profileId, baseHdr.Fingerprint, expectedChainFp, dbEnc, dbEpoch, fpCount, fpMaxId, fpSumId);
    }

    private void WriteCore(CancellationToken ct, Func<SqliteConnection, SqliteTransaction, (IReadOnlyCollection<string?> TouchedPaths, bool VectorsMutated)> action, VectorEffect effect, bool invalidatesLexical = true, bool autoAppendDelta = true)
    {
        InitializeCore(ct);
        if (!writable) throw new InvalidOperationException("Legacy schema5 index is read-only. Reindex into a new native scratch database; never overwrite the original.");
        using var tx = connection!.BeginTransaction(deferred: false);
        long connVerBeforeTx = Convert.ToInt64(Scalar(connection, tx, "PRAGMA data_version"));
        lastWriteTxConnDataVersion = connVerBeforeTx;
        long prevObservedConnVer = Interlocked.Exchange(ref lastObservedConnDataVersion, connVerBeforeTx);
        bool externalWriteObserved = prevObservedConnVer >= 0 && connVerBeforeTx != prevObservedConnVer;
        if (externalWriteObserved)
        {
            Volatile.Write(ref cachedWriterVecFp, null);
            Volatile.Write(ref cachedDeltaChainTail, null);
            CompactVectorIndex? extEvicted = null;
            lock (vectorCacheSync)
            {
                extEvicted = vectorCache?.Index;
                vectorCache = null;
                headerCache = null;
                cachedVectorProfileId = null;
                lastKnownVectorProfileId = null;
                lastKnownHasVectors = false;
                ClearWordEvidenceCacheLocked();
                Interlocked.Increment(ref externalHydrationGen);
                hotCaches.ClearHydration();
                emptyExcerptVecCache = null;
                schemaFlagsCache = null;
                vectorWriteSeq++;
                headerWriteSeq++;
                lexicalWriteSeq++;
                Interlocked.Increment(ref previewInvalidationSeq);
                vectorCacheSeq = vectorWriteSeq;
                dirtyVectorPaths.Clear();
                dirtyVectorSeqs.Clear();
                dirtyHeaderPaths.Clear();
            }
            extEvicted?.ReleaseMmap();
        }
        Volatile.Write(ref inLocalWriteTx, 1);
        activeDeltaCollector = autoAppendDelta && effect == VectorEffect.Files
            ? TryBeginAutoDeltaCollector(connection, tx, connVerBeforeTx)
            : null;
        try
        {
            if (!Equals(Scalar(connection, tx, "SELECT value FROM meta WHERE key=$key", ("$key", MarkerKey)), NativeFormat))
                throw new InvalidDataException("Native format marker changed; refusing writes.");
            var (touchedPaths, vectorsMutated) = action(connection, tx);
            ct.ThrowIfCancellationRequested();
            VectorEffect effectiveEffect = effect switch
            {
                VectorEffect.None when touchedPaths.Count > 0 => vectorsMutated ? VectorEffect.Files : VectorEffect.MetadataOnly,
                VectorEffect.Files when !vectorsMutated => VectorEffect.MetadataOnly,
                _ => effect
            };
            bool effectiveInvalidatesLexical = invalidatesLexical || (effect == VectorEffect.None && touchedPaths.Count > 0);
            // Gate concurrent WAL readers against any vector/header commit window (R2-BLK-01):
            // mark write-in-flight and advance vectorWriteSeq BEFORE tx.Commit(), then finalize dirty state AFTER Commit.
            bool updatesInMemoryCaches = effectiveEffect != VectorEffect.None;
            bool bumpsVecEpoch = effectiveEffect is VectorEffect.All or VectorEffect.Files;
            if (bumpsVecEpoch)
            {
                Execute(connection, tx, "INSERT INTO meta(key,value) VALUES('vec_epoch','1') ON CONFLICT(key) DO UPDATE SET value=CAST(COALESCE(NULLIF(meta.value,''),'0') AS INTEGER)+1");
            }
            if (effectiveInvalidatesLexical)
            {
                Execute(connection, tx, "INSERT INTO meta(key,value) VALUES('lex_epoch','1') ON CONFLICT(key) DO UPDATE SET value=CAST(COALESCE(NULLIF(meta.value,''),'0') AS INTEGER)+1");
            }
            (long NewEpoch, long NewCount, long NewMaxId, long NewSumId, string NewFingerprint, long[] DeletedFileIds, CompactVectorIndex.DeltaVectorRecord[] Records)? pendingDeltaPayload = null;
            if (bumpsVecEpoch && activeDeltaCollector is { HasChanges: true } collector)
            {
                pendingDeltaPayload = collector.BuildCommitPayload(connection, tx);
            }
            bool fineGrainedHydration = effectiveInvalidatesLexical
                && effectiveEffect != VectorEffect.All
                && touchedPaths.Count > 0
                && touchedPaths.Count <= 64;
            List<long>? mutatedFileIds = null;
            if (fineGrainedHydration)
            {
                mutatedFileIds = new List<long>(touchedPaths.Count);
                foreach (var p in touchedPaths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    var fidObj = Scalar(connection, tx, "SELECT id FROM files WHERE path=$path", ("$path", p));
                    if (fidObj is long fid)
                    {
                        mutatedFileIds.Add(fid);
                    }
                    else
                    {
                        // Deleted path or ID no longer resolvable post-action: clear full hydration safely.
                        fineGrainedHydration = false;
                        mutatedFileIds = null;
                        break;
                    }
                }
            }
            if (updatesInMemoryCaches)
            {
                lock (vectorCacheSync)
                {
                    inflightVectorWrites++;
                    vectorWriteSeq++;
                    headerWriteSeq++;
                    if (effectiveInvalidatesLexical)
                    {
                        lexicalWriteSeq++;
                        ClearWordEvidenceCacheLocked();
                        if (fineGrainedHydration && mutatedFileIds is not null)
                        {
                            hotCaches.InvalidateFiles(mutatedFileIds);
                        }
                        else
                        {
                            Interlocked.Increment(ref externalHydrationGen);
                            hotCaches.ClearHydration();
                        }
                    }
                    Interlocked.Increment(ref previewInvalidationSeq);
                }
            }
            bool committed = false;
            CompactVectorIndex? evictedIndex = null;
            try
            {
                tx.Commit();
                committed = true;
                long postCommitVer = Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version"));
                Volatile.Write(ref lastObservedConnDataVersion, postCommitVer);
                if (fineGrainedHydration)
                    hotCaches.SyncLocalDataVersion(postCommitVer);
                if (pendingDeltaPayload is { } dp && activeDeltaCollector is { } committedCollector)
                {
                    if (dp.NewCount == 0)
                    {
                        Volatile.Write(ref cachedWriterVecFp, null);
                        Volatile.Write(ref cachedDeltaChainTail, null);
                        try { if (File.Exists(committedCollector.VecBinPath + ".delta")) File.Delete(committedCollector.VecBinPath + ".delta"); } catch { }
                        try { if (File.Exists(committedCollector.VecBinPath)) File.Delete(committedCollector.VecBinPath); } catch { }
                    }
                    else
                    {
                        string dbEnc = dp.NewFingerprint[..dp.NewFingerprint.IndexOf(':')];
                        Volatile.Write(ref cachedWriterVecFp, new WriterVecFpCache(postCommitVer, dbEnc, dp.NewEpoch, dp.NewCount, dp.NewMaxId, dp.NewSumId));
                        if (CompactVectorIndex.TryAppendVecBinDelta(
                            committedCollector.VecBinPath, committedCollector.ProfileId,
                            committedCollector.PrevFingerprint, dp.NewFingerprint,
                            dp.DeletedFileIds, dp.Records))
                        {
                            try
                            {
                                var updatedDeltaInfo = new FileInfo(committedCollector.VecBinPath + ".delta");
                                Volatile.Write(ref cachedDeltaChainTail, updatedDeltaInfo.Exists
                                    ? new DeltaChainTailCache(committedCollector.BaseFingerprint, updatedDeltaInfo.Length, dp.NewFingerprint)
                                    : null);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                Volatile.Write(ref cachedDeltaChainTail, null);
                            }
                        }
                        else
                        {
                            Volatile.Write(ref cachedDeltaChainTail, null);
                        }
                    }
                }
            }
            finally
            {
                if (bumpsVecEpoch)
                    Volatile.Write(ref cachedWriterVecFp, null);
                if (updatesInMemoryCaches)
                {
                    lock (vectorCacheSync)
                    {
                        inflightVectorWrites--;
                        vectorWriteSeq++;
                        headerWriteSeq++;
                        if (effectiveInvalidatesLexical)
                        {
                            lexicalWriteSeq++;
                            ClearWordEvidenceCacheLocked();
                            if (committed && fineGrainedHydration && mutatedFileIds is not null)
                            {
                                hotCaches.InvalidateFiles(mutatedFileIds);
                            }
                            else
                            {
                                Interlocked.Increment(ref externalHydrationGen);
                                hotCaches.ClearHydration();
                            }
                        }
                        if (!committed || effectiveEffect == VectorEffect.All)
                        {
                            evictedIndex = vectorCache?.Index;
                            vectorCache = null;
                            headerCache = null;
                            cachedVectorProfileId = null;
                            lastKnownVectorProfileId = null;
                            lastKnownHasVectors = false;
                            emptyExcerptVecCache = null;
                            schemaFlagsCache = null;
                            vectorCacheSeq = vectorWriteSeq;
                            dirtyVectorPaths.Clear();
                            dirtyVectorSeqs.Clear();
                            dirtyHeaderPaths.Clear();
                        }
                        else if (effectiveEffect is VectorEffect.Files or VectorEffect.MetadataOnly)
                        {
                            emptyExcerptVecCache = null;
                            schemaFlagsCache = null;
                            if (headerCache is not null)
                            {
                                foreach (var path in touchedPaths)
                                {
                                    if (!string.IsNullOrEmpty(path))
                                        dirtyHeaderPaths.Add(path);
                                }
                                if (dirtyHeaderPaths.Count > 256)
                                {
                                    headerCache = null;
                                    dirtyHeaderPaths.Clear();
                                }
                            }
                            else
                            {
                                dirtyHeaderPaths.Clear();
                            }
                            if (vectorCache is not null)
                            {
                                foreach (var path in touchedPaths)
                                {
                                    if (!string.IsNullOrEmpty(path))
                                    {
                                        dirtyVectorPaths.Add(path);
                                        dirtyVectorSeqs[path] = vectorWriteSeq;
                                    }
                                }
                            }
                        }
                        if (inflightVectorWrites == 0)
                            Monitor.PulseAll(vectorCacheSync);
                    }
                    evictedIndex?.ReleaseMmap();
                }
            }
        }
        finally
        {
            activeDeltaCollector = null;
            Volatile.Write(ref inLocalWriteTx, 0);
        }
    }

    public Task<IReadOnlyList<IndexedFile>> ReadFilesAsync(CancellationToken cancellationToken = default) =>
        RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) => ReadFiles(db, tx, true, cancellationToken)), cancellationToken);

    public Task<IReadOnlyList<IndexedFile>> ReadFileHeadersAsync(CancellationToken cancellationToken = default) =>
        RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) => (IReadOnlyList<IndexedFile>)ReadHeaders(db, tx, cancellationToken, includeInfo: true, stripAnchors: true)), cancellationToken);

    public Task<IReadOnlyList<ReconcileFileHeader>> ReadFileReconcileHeadersAsync(CancellationToken cancellationToken = default) =>
        RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) =>
        {
            var files = new List<ReconcileFileHeader>();
            using var cmd = Command(db, tx, """
                SELECT id, path, kind, size, mtime, state, detail,
                       CASE WHEN info IS NOT NULL AND instr(info, '"native_media_revision":"native-media-sampling-v1"') > 0 THEN 1 ELSE 0 END,
                       CASE WHEN info IS NOT NULL AND instr(info, '"sourceRevision":"office-source-units-v1') > 0 THEN 1 ELSE 0 END,
                       CASE WHEN info IS NOT NULL AND instr(info, '"sourceSha256V1"') > 0 THEN 1 ELSE 0 END
                FROM files ORDER BY id
                """);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.Add(new ReconcileFileHeader(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetDouble(4),
                    reader.GetString(5),
                    Text(reader, 6),
                    reader.GetInt32(7) != 0,
                    reader.GetInt32(8) != 0,
                    reader.GetInt32(9) != 0));
            }
            return (IReadOnlyList<ReconcileFileHeader>)files;
        }), cancellationToken);

    public Task<IReadOnlyList<IndexedFile>> ReadFileHeadersByPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0) return Task.FromResult<IReadOnlyList<IndexedFile>>([]);
        return RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) => (IReadOnlyList<IndexedFile>)ReadHeaders(db, tx, cancellationToken, includeInfo: true, paths: paths, stripAnchors: true)), cancellationToken);
    }

    public Task<IndexedFile?> GetFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        return RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) => ReadFiles(db, tx, true, cancellationToken, path).SingleOrDefault()), cancellationToken);
    }

    internal Task<IndexedFile?> GetFileWithoutVectorsAsync(string path, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        return RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) => ReadFiles(db, tx, false, cancellationToken, path).SingleOrDefault()), cancellationToken);
    }

    internal Task<IndexedFile?> GetFilePreviewSnapshotAsync(string path, SourceLocation? targetLocation, CancellationToken cancellationToken = default, bool includeAnchors = true)
    {
        ValidatePath(path);
        return RunAuxReadAsync((db, tx) =>
        {
            var file = ReadHeaders(db, tx, cancellationToken, path).SingleOrDefault();
            if (file is null) return null;

            bool needAnchorLookup = includeAnchors || targetLocation is not null;
            bool hasFa = needAnchorLookup && GetSchemaFlags(db, tx).HasFileAnchorsTable;
            if (targetLocation is not null)
            {
                string? anchorsJson = hasFa
                    ? StorageTextCodec.Decode(Scalar(db, tx, "SELECT anchors_json FROM file_anchors WHERE file_id=$fid", ("$fid", file.Id)))
                    : null;
                IReadOnlyDictionary<long, SourceAnchor> fileAnchors = anchorsJson is not null
                    ? ReadAnchorsFromTable(anchorsJson)
                    : ReadAnchors(file.Info);
                var matchingIds = new List<long>();
                foreach (var kv in fileAnchors)
                {
                    if (kv.Value.Location == targetLocation)
                        matchingIds.Add(kv.Key);
                }
                if (matchingIds.Count == 0)
                    return file;

                using var segCmd = Command(db, tx,
                    "SELECT kind,modality,loc,loc_end,excerpt,NULL,id FROM segments WHERE file=$file AND id IN (SELECT value FROM json_each($sids)) ORDER BY id",
                    ("$file", file.Id), ("$sids", JsonSerializer.Serialize(matchingIds)));
                using var rows = segCmd.ExecuteReader();
                while (rows.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long segId = rows.GetInt64(6);
                    ((List<IndexSegment>)file.Segments).Add(Segment(rows, 0, false) with { Source = fileAnchors.GetValueOrDefault(segId) });
                }
                return file;
            }

            var rawSegs = new List<(long SegId, IndexSegment Seg)>(3);
            using (var segCmd = Command(db, tx,
                "SELECT kind,modality,loc,loc_end,excerpt,NULL,id FROM segments WHERE file=$file AND kind<>'name' ORDER BY id LIMIT 3",
                ("$file", file.Id)))
            using (var rows = segCmd.ExecuteReader())
            {
                while (rows.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    rawSegs.Add((rows.GetInt64(6), Segment(rows, 0, false)));
                }
            }
            if (rawSegs.Count == 0)
                return file;

            if (!includeAnchors)
            {
                foreach (var (_, seg) in rawSegs)
                    ((List<IndexSegment>)file.Segments).Add(seg);
                return file;
            }

            var segIds = new HashSet<long>(rawSegs.Count);
            foreach (var s in rawSegs) segIds.Add(s.SegId);
            string? aj = hasFa
                ? StorageTextCodec.Decode(Scalar(db, tx, "SELECT anchors_json FROM file_anchors WHERE file_id=$fid", ("$fid", file.Id)))
                : null;
            IReadOnlyDictionary<long, SourceAnchor> anchors = aj is not null
                ? ReadAnchorsFromTable(aj, segIds)
                : ReadAnchors(file.Info, segIds);
            foreach (var (segId, seg) in rawSegs)
                ((List<IndexSegment>)file.Segments).Add(seg with { Source = anchors.GetValueOrDefault(segId) });
            return file;
        }, cancellationToken);
    }

    private static List<IndexedFile> ReadHeadersWithRootInfo(SqliteConnection db, SqliteTransaction tx, CancellationToken ct, IReadOnlyCollection<string>? paths = null)
    {
        var files = new List<IndexedFile>();
        var rootJsonCache = new Dictionary<string, string>(StringComparer.Ordinal);
        string scope = paths != null ? " WHERE path IN (SELECT value FROM json_each($paths))" : "";
        using var cmd = Command(db, tx, "SELECT id,path,kind,size,mtime,state,detail,json_extract(info,'$.indexRoot') FROM files" + scope + " ORDER BY id",
            ("$paths", paths == null ? null : JsonSerializer.Serialize(paths)));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            string? rootVal = Text(reader, 7);
            string? tinyInfo = null;
            if (!string.IsNullOrEmpty(rootVal))
            {
                if (!rootJsonCache.TryGetValue(rootVal, out tinyInfo))
                {
                    tinyInfo = JsonSerializer.Serialize(new { indexRoot = rootVal });
                    rootJsonCache[rootVal] = tinyInfo;
                }
            }
            files.Add(new IndexedFile(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetDouble(4), reader.GetString(5), Text(reader, 6), tinyInfo, Array.Empty<IndexSegment>()));
        }
        return files;
    }

    private static List<IndexedFile> ReadHeaders(SqliteConnection db, SqliteTransaction tx, CancellationToken ct,
        string? path = null, IReadOnlyCollection<long>? ids = null, bool includeInfo = true, IReadOnlyCollection<string>? paths = null,
        bool stripAnchors = false)
    {
        var files = new List<IndexedFile>();
        string scope = path != null ? " WHERE path=$path"
            : ids != null ? " WHERE id IN (SELECT value FROM json_each($ids))"
            : paths != null ? " WHERE path IN (SELECT value FROM json_each($paths))"
            : "";
        string infoCol = !includeInfo
            ? "NULL"
            : stripAnchors
                ? "CASE WHEN info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 AND json_valid(info) THEN NULLIF(json_remove(info, '$._sourceAnchorsV1'), '{}') ELSE info END"
                : "info";
        using var cmd = Command(db, tx, "SELECT id,path,kind,size,mtime,state,detail," + infoCol + " FROM files" + scope + " ORDER BY id",
            ("$path", path),
            ("$ids", ids == null ? null : JsonSerializer.Serialize(ids)),
            ("$paths", paths == null ? null : JsonSerializer.Serialize(paths)));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            files.Add(new IndexedFile(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetDouble(4), reader.GetString(5), Text(reader, 6), Text(reader, 7), new List<IndexSegment>()));
        }
        if (paths != null && files.Count < paths.Count)
        {
            var matched = new HashSet<string>(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var unmatched = paths.Where(p => !matched.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (unmatched.Length > 0)
            {
                var nocaseUnmatched = unmatched.Where(p => !HasNonAsciiCasedChar(p)).ToArray();
                var unicodeUnmatched = unmatched.Where(HasNonAsciiCasedChar).ToArray();
                bool appendedFallback = false;
                void ReadFallback(string[] candidates, string collation)
                {
                    if (candidates.Length == 0) return;
                    using var ciCmd = Command(db, tx,
                        $"SELECT id,path,kind,size,mtime,state,detail,{infoCol} FROM files WHERE path COLLATE {collation} IN (SELECT value FROM json_each($unmatched)) ORDER BY id",
                        ("$unmatched", JsonSerializer.Serialize(candidates)));
                    using var ciReader = ciCmd.ExecuteReader();
                    while (ciReader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        var row = new IndexedFile(ciReader.GetInt64(0), ciReader.GetString(1), ciReader.GetString(2), ciReader.GetInt64(3), ciReader.GetDouble(4), ciReader.GetString(5), Text(ciReader, 6), Text(ciReader, 7), new List<IndexSegment>());
                        if (matched.Add(row.Path))
                        {
                            files.Add(row);
                            appendedFallback = true;
                        }
                    }
                }
                ReadFallback(nocaseUnmatched, "NOCASE");
                ReadFallback(unicodeUnmatched, "WINSIGHT_PATH");
                if (appendedFallback)
                    files.Sort(static (a, b) => a.Id.CompareTo(b.Id));
            }
        }
        return files;
    }

    private static bool HasTable(SqliteConnection db, SqliteTransaction? tx, string name) =>
        Convert.ToInt64(Scalar(db, tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$name", ("$name", name))) == 1;

    private static IReadOnlyList<IndexedFile> ReadFiles(SqliteConnection db, SqliteTransaction tx, bool vectors, CancellationToken ct,
        string? path = null, bool vectorSegmentsOnly = false, IReadOnlyCollection<string>? paths = null)
    {
        var files = ReadHeaders(db, tx, ct, path, paths: paths);
        if (files.Count == 0) return files;
        var byId = files.ToDictionary(f => f.Id);
        var anchorsJsonByFile = new Dictionary<long, string>();
        if (HasTable(db, tx, "file_anchors"))
        {
            string anchorJoin = path != null || paths != null ? " JOIN files f ON f.id=fa.file_id" : "";
            string anchorScope = path != null ? " WHERE f.path=$path"
                : paths != null ? " WHERE f.path IN (SELECT value FROM json_each($paths))"
                : "";
            using var anchorCmd = Command(db, tx, "SELECT fa.file_id, fa.anchors_json FROM file_anchors fa" + anchorJoin + anchorScope,
                ("$path", path),
                ("$paths", paths == null ? null : JsonSerializer.Serialize(paths)));
            using var anchorRows = anchorCmd.ExecuteReader();
            while (anchorRows.Read())
            {
                ct.ThrowIfCancellationRequested();
                anchorsJsonByFile[anchorRows.GetInt64(0)] = Text(anchorRows, 1) ?? string.Empty;
            }
        }
        var anchors = new Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>>();
        string join = path != null || paths != null ? " JOIN files f ON f.id=s.file" : "";
        string scope = path != null ? " WHERE f.path=$path"
            : paths != null ? " WHERE f.path IN (SELECT value FROM json_each($paths))"
            : "";
        if (vectorSegmentsOnly) scope += scope.Length == 0 ? " WHERE s.vec IS NOT NULL" : " AND s.vec IS NOT NULL";
        using var segments = Command(db, tx, "SELECT s.file,s.kind,s.modality,s.loc,s.loc_end,s.excerpt," + (vectors ? "s.vec" : "NULL") +
            ",s.id FROM segments s" + join + scope + " ORDER BY s.id",
            ("$path", path),
            ("$paths", paths == null ? null : JsonSerializer.Serialize(paths)));
        using var rows = segments.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            var fileId = rows.GetInt64(0);
            if (!byId.TryGetValue(fileId, out var file)) continue;
            if (!anchors.TryGetValue(fileId, out var fileAnchors))
                anchors[fileId] = fileAnchors = anchorsJsonByFile.TryGetValue(fileId, out var aj)
                    ? ReadAnchorsFromTable(aj)
                    : ReadAnchors(file.Info);
            ((List<IndexSegment>)file.Segments).Add(Segment(rows, 1, vectors) with { Source = fileAnchors.GetValueOrDefault(rows.GetInt64(7)) });
        }
        return files;
    }

    public Task UpsertFileAsync(IndexedFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(file.Segments);
        // Own a snapshot of mutable input arrays before crossing the async boundary.
        file = file with { Segments = file.Segments.Select(s => s with { Vector = s.Vector?.ToArray(),
            Source = PrepareSegmentAnchor(file.Kind, s) }).ToArray() };
        ValidateFile(file);
        return RunPreparedAsync(
            () => PrepareFileSegments(file),
            precomputed =>
            {
                WriteWithMutationFlag(cancellationToken, (db, tx) =>
                {
                    var (deletedDuplicates, vectorsMutated) = UpsertFileInternal(db, tx, file, cancellationToken, precomputed, stmts: GetOrCreateUpsertStatements(db, tx), deltaCollector: activeDeltaCollector);
                    if (deletedDuplicates.Count == 0) return ([file.Path], vectorsMutated);
                    deletedDuplicates.Add(file.Path);
                    return (deletedDuplicates, vectorsMutated);
                }, VectorEffect.Files);
                return 0;
            }, cancellationToken);
    }

    public Task UpsertPendingFilesAsync(IReadOnlyList<IndexedFile> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return Task.CompletedTask;

        var snapshots = new IndexedFile[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i] ?? throw new ArgumentNullException(nameof(files));
            ArgumentNullException.ThrowIfNull(file.Segments);
            if (!IsPendingMarkerOnly(file))
                throw new ArgumentException("UpsertPendingFilesAsync accepts pending marker rows only.", nameof(files));
            ValidateFile(file);
            snapshots[i] = file;
        }

        return RunAsync(() =>
        {
            WriteWithMutationFlag(cancellationToken, (db, tx) =>
            {
                var stmts = GetOrCreateUpsertStatements(db, tx);
                var touched = new List<string>(snapshots.Length);
                bool vectorsMutated = false;
                foreach (var file in snapshots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (dups, fileMutated) = UpsertFileInternal(db, tx, file, cancellationToken, stmts: stmts, deltaCollector: activeDeltaCollector);
                    if (fileMutated) vectorsMutated = true;
                    if (dups.Count > 0) touched.AddRange(dups);
                    touched.Add(file.Path);
                }
                return (touched, vectorsMutated);
            }, VectorEffect.Files);
            return 0;
        }, cancellationToken);
    }

    public Task UpsertFilesBatchAsync(IReadOnlyList<IndexedFile> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return Task.CompletedTask;

        var snapshots = new IndexedFile[files.Count];
        var pendingOnly = new bool[files.Count];
        int totalSegmentsToTokenize = 0;

        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i] ?? throw new ArgumentNullException(nameof(files));
            ArgumentNullException.ThrowIfNull(file.Segments);
            bool hasMutableVector = false;
            foreach (var s in file.Segments)
            {
                if (s.Vector is not null) { hasMutableVector = true; break; }
            }
            var snap = hasMutableVector
                ? file with { Segments = file.Segments.Select(s => s.Vector is null ? s : s with { Vector = s.Vector.ToArray() }).ToArray() }
                : file;
            ValidateFile(snap);
            snapshots[i] = snap;
            bool isPending = IsPendingMarkerOnly(snap);
            pendingOnly[i] = isPending;
            if (!isPending)
                totalSegmentsToTokenize += 1 + snap.Segments.Count(s => s.Kind != "name");
        }

        return RunPreparedAsync(
            () => PrepareSegmentsBatch(snapshots, pendingOnly, totalSegmentsToTokenize, cancellationToken),
            preparedSegments =>
            {
                WriteWithMutationFlag(cancellationToken, (db, tx) =>
                {
                    bool hasProfile = !string.IsNullOrWhiteSpace(Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string);
                    bool int8 = string.Equals(Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string, "int8", StringComparison.OrdinalIgnoreCase);
                    var stmts = GetOrCreateUpsertStatements(db, tx);
                    var touched = new HashSet<string?>(StringComparer.Ordinal);
                    bool vectorsMutated = false;
                    for (int i = 0; i < snapshots.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var file = snapshots[i];
                        var (dups, fileMutated) = UpsertFileInternal(db, tx, file, cancellationToken, preparedSegments[i], hasProfile, int8, stmts, deltaCollector: activeDeltaCollector);
                        if (fileMutated) vectorsMutated = true;
                        foreach (var dup in dups) touched.Add(dup);
                        touched.Add(file.Path);
                    }
                    return (touched.ToArray(), vectorsMutated);
                }, VectorEffect.Files);
                return 0;
            }, cancellationToken);
    }

    private static SourceAnchor NormalizeAnchorForStorage(SourceAnchor source) =>
        source with
        {
            Fields = source.Fields is { Count: > 0 } ? source.Fields.ToArray() : null,
            Regions = source.Regions is { Count: > 0 } ? source.Regions.ToArray() : null
        };

    private static SourceAnchor? PrepareSegmentAnchor(string fileKind, IndexSegment s)
    {
        if (s.Source is { } source) return NormalizeAnchorForStorage(source);
        if (s.Excerpt is not { } text) return null;
        var fields = DocumentSearchQuery.FieldsFromText(text);
        return new(
            new(fileKind is "image" or "screenshot" ? "image" : "text"),
            s.Modality == "image" ? "page-visual" : fileKind is "image" or "screenshot" ? "ocr" : "body",
            fields.Count > 0 ? fields : null);
    }

    private sealed record PreparedSegmentRow(IndexSegment Segment, string NormName, string NormBody, string SegTokens);

    private static bool HasNonAsciiCasedChar(string value)
    {
        foreach (var rune in value.EnumerateRunes())
            if (!rune.IsAscii && (Rune.ToUpperInvariant(rune) != rune || Rune.ToLowerInvariant(rune) != rune))
                return true;
        return false;
    }

    private static bool IsPendingMarkerOnly(IndexedFile file) =>
        file.State == "pending" && file.Detail is null && file.Info is null && file.Segments.Count == 0;

    private static PreparedSegmentRow PrepareSegmentRow(IndexSegment segment, string name, string? body)
    {
        if (name.Length == 0 && string.IsNullOrEmpty(body))
            return new(segment, "", "", "");
        string normName = name.Length == 0 ? "" : SearchText.Normalize(name);
        string normBody = string.IsNullOrEmpty(body) ? "" : SearchText.Normalize(body);
        string segInput = normName.Length == 0 ? normBody : normBody.Length == 0 ? normName : normName + " " + normBody;
        string segTokens = segInput.Length == 0 ? "" : SearchText.SegmentedTokensFromNormalized(segInput);
        return new(segment, normName, normBody, segTokens);
    }

    private sealed record PreparedIntermediateFile(
        IndexSegment NameSegment,
        string NormName,
        string NormNameDir,
        string NameSegInput,
        IndexSegment[] BodySegments,
        string[] NormBodies);

    private static PreparedIntermediateFile PrepareFileIntermediate(ref IndexedFile file)
    {
        // Populate missing SourceAnchors on worker threads before the SQLite write gate.
        bool anyNullAnchor = false;
        foreach (var s in file.Segments)
        {
            if (s.Source is null) { anyNullAnchor = true; break; }
        }
        if (anyNullAnchor)
        {
            string fileKind = file.Kind;
            file = file with
            {
                Segments = file.Segments.Select(s => s.Source is null ? s with { Source = PrepareSegmentAnchor(fileKind, s) } : s).ToArray()
            };
        }

        string slash = file.Path.Replace('\\', '/');
        int last = slash.LastIndexOf('/');
        var rawName = last < 0 ? slash : slash[(last + 1)..];
        var rawDir = last < 0 ? "" : slash[..last].Replace('/', ' ');
        string normName = rawName.Length == 0 ? "" : SearchText.Normalize(rawName);
        string normDir = rawDir.Length == 0 ? "" : SearchText.Normalize(rawDir);
        string nameSegInput = normName.Length == 0 ? normDir : normDir.Length == 0 ? normName : normName + " " + normDir;
        var nameSeg = new IndexSegment("name", "none", null, null, null);

        var bodyCount = file.Segments.Count(s => s.Kind != "name");
        if (bodyCount == 0)
            return new(nameSeg, normName, normDir, nameSegInput, Array.Empty<IndexSegment>(), Array.Empty<string>());

        var bodySegs = new IndexSegment[bodyCount];
        var normBodies = new string[bodyCount];
        int idx = 0;
        foreach (var s in file.Segments)
        {
            if (s.Kind == "name") continue;
            bodySegs[idx] = s;
            normBodies[idx] = string.IsNullOrEmpty(s.Excerpt) ? "" : SearchText.Normalize(s.Excerpt);
            idx++;
        }
        return new(nameSeg, normName, normDir, nameSegInput, bodySegs, normBodies);
    }

    private static (PreparedSegmentRow Name, PreparedSegmentRow[] Bodies)?[] PrepareSegmentsBatch(
        IndexedFile[] snapshots, bool[] pendingOnly, int totalSegmentsToTokenize, CancellationToken ct)
    {
        var intermediates = new PreparedIntermediateFile?[snapshots.Length];
        if (totalSegmentsToTokenize >= 8 || snapshots.Length >= 8)
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16),
                CancellationToken = ct
            };
            Parallel.For(0, snapshots.Length, parallelOptions, i =>
            {
                if (!pendingOnly[i])
                    intermediates[i] = PrepareFileIntermediate(ref snapshots[i]);
            });
        }
        else
        {
            for (int i = 0; i < snapshots.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!pendingOnly[i])
                    intermediates[i] = PrepareFileIntermediate(ref snapshots[i]);
            }
        }

        // Batch-segment all non-empty normalized inputs across the entire commit in one Rust FFI pass.
        var segInputs = new List<string>(totalSegmentsToTokenize);
        var segSlots = new List<(int FileIndex, int BodyIndex)>(totalSegmentsToTokenize);
        for (int i = 0; i < intermediates.Length; i++)
        {
            var inter = intermediates[i];
            if (inter is null) continue;
            if (inter.NameSegInput.Length > 0)
            {
                segInputs.Add(inter.NameSegInput);
                segSlots.Add((i, -1));
            }
            for (int b = 0; b < inter.NormBodies.Length; b++)
            {
                if (inter.NormBodies[b].Length > 0)
                {
                    segInputs.Add(inter.NormBodies[b]);
                    segSlots.Add((i, b));
                }
            }
        }

        var nameTokens = new string[snapshots.Length];
        var bodyTokens = new string[snapshots.Length][];
        for (int i = 0; i < intermediates.Length; i++)
        {
            if (intermediates[i] is { } inter)
            {
                nameTokens[i] = "";
                bodyTokens[i] = inter.BodySegments.Length == 0 ? Array.Empty<string>() : new string[inter.BodySegments.Length];
                Array.Fill(bodyTokens[i], "");
            }
        }

        if (segInputs.Count > 0)
        {
            var outputs = SearchText.SegmentedTokensBatchFromNormalized(segInputs);
            for (int k = 0; k < segSlots.Count; k++)
            {
                var (fi, bi) = segSlots[k];
                if (bi < 0) nameTokens[fi] = outputs[k];
                else bodyTokens[fi][bi] = outputs[k];
            }
        }

        var preparedSegments = new (PreparedSegmentRow Name, PreparedSegmentRow[] Bodies)?[snapshots.Length];
        for (int i = 0; i < intermediates.Length; i++)
        {
            if (intermediates[i] is not { } inter) continue;
            var nameRow = new PreparedSegmentRow(inter.NameSegment, inter.NormName, inter.NormNameDir, nameTokens[i]);
            var bodies = inter.BodySegments.Length == 0
                ? Array.Empty<PreparedSegmentRow>()
                : new PreparedSegmentRow[inter.BodySegments.Length];
            for (int b = 0; b < bodies.Length; b++)
                bodies[b] = new PreparedSegmentRow(inter.BodySegments[b], "", inter.NormBodies[b], bodyTokens[i][b]);
            preparedSegments[i] = (nameRow, bodies);
        }
        return preparedSegments;
    }

    private static (PreparedSegmentRow Name, PreparedSegmentRow[] Bodies) PrepareFileSegments(IndexedFile file)
    {
        string slash = file.Path.Replace('\\', '/');
        int last = slash.LastIndexOf('/');
        var nameSeg = PrepareSegmentRow(new IndexSegment("name", "none", null, null, null),
            last < 0 ? slash : slash[(last + 1)..],
            last < 0 ? "" : slash[..last].Replace('/', ' '));
        var bodyCount = file.Segments.Count(s => s.Kind != "name");
        if (bodyCount == 0) return (nameSeg, Array.Empty<PreparedSegmentRow>());
        var bodySegs = new PreparedSegmentRow[bodyCount];
        int idx = 0;
        foreach (var s in file.Segments)
        {
            if (s.Kind == "name") continue;
            bodySegs[idx++] = PrepareSegmentRow(s, "", s.Excerpt);
        }
        return (nameSeg, bodySegs);
    }

    private PreparedUpsertStatements GetOrCreateUpsertStatements(SqliteConnection db, SqliteTransaction tx)
    {
        if (cachedUpsertStmts is not null)
        {
            cachedUpsertStmts.Bind(tx);
            return cachedUpsertStmts;
        }
        cachedUpsertStmts = new PreparedUpsertStatements(db, tx, unifiedFts: schemaVersion == 6);
        return cachedUpsertStmts;
    }

    private sealed class PreparedUpsertStatements : IDisposable
    {
        private readonly SqliteCommand selectIdCmd;
        private readonly SqliteParameter pSelectIdPath;
        private readonly SqliteCommand dupAsciiCmd;
        private readonly SqliteParameter pDupAsciiPath;
        private readonly SqliteCommand dupUnicodeCmd;
        private readonly SqliteParameter pDupUnicodePath;
        private readonly SqliteCommand upsertPendingCmd;
        private readonly SqliteParameter pPendPath, pPendKind, pPendSize, pPendMtime, pPendState, pPendDetail, pPendInfo, pPendNow;
        private readonly SqliteCommand upsertFileCmd;
        private readonly SqliteParameter pFilePath, pFileKind, pFileSize, pFileMtime, pFileState, pFileDetail, pFileInfo, pFileNow;
        private readonly SqliteCommand deleteOldSegsCmd;
        private readonly SqliteParameter pDeleteOldSegsId;
        private readonly SqliteCommand segCmd;
        private readonly SqliteParameter pSegFile, pSegKind, pSegModality, pSegLoc, pSegEnd, pSegExcerpt, pSegVec;
        private readonly SqliteCommand ftsCmd;
        private readonly SqliteParameter pFtsId, pFtsName, pFtsBody;
        private readonly SqliteParameter? pFtsSeg;
        private readonly SqliteCommand? ftsSegCmd;
        private readonly SqliteParameter? pFtsSegId, pFtsSegTokens;
        private readonly SqliteCommand upsertAnchorCmd;
        private readonly SqliteParameter pAnchorUpsertId, pAnchorUpsertJson;
        private readonly SqliteCommand deleteAnchorCmd;
        private readonly SqliteParameter pAnchorDelId;

        internal PreparedUpsertStatements(SqliteConnection db, SqliteTransaction tx, bool unifiedFts = false)
        {
            selectIdCmd = db.CreateCommand();
            selectIdCmd.Transaction = tx;
            selectIdCmd.CommandText = "SELECT id FROM files WHERE path=$path";
            pSelectIdPath = selectIdCmd.Parameters.Add("$path", SqliteType.Text);
            selectIdCmd.Prepare();

            dupAsciiCmd = db.CreateCommand();
            dupAsciiCmd.Transaction = tx;
            dupAsciiCmd.CommandText = "SELECT path FROM files WHERE path COLLATE NOCASE = $path AND path <> $path";
            pDupAsciiPath = dupAsciiCmd.Parameters.Add("$path", SqliteType.Text);
            dupAsciiCmd.Prepare();

            dupUnicodeCmd = db.CreateCommand();
            dupUnicodeCmd.Transaction = tx;
            dupUnicodeCmd.CommandText = "SELECT path FROM files WHERE path COLLATE WINSIGHT_PATH = $path AND path <> $path";
            pDupUnicodePath = dupUnicodeCmd.Parameters.Add("$path", SqliteType.Text);
            dupUnicodeCmd.Prepare();

            upsertPendingCmd = db.CreateCommand();
            upsertPendingCmd.Transaction = tx;
            upsertPendingCmd.CommandText =
                "INSERT INTO files(path,kind,size,mtime,inode,device,state,detail,info,indexed_at) VALUES($path,$kind,$size,$mtime,0,0,$state,$detail,$info,$now) " +
                "ON CONFLICT(path) DO UPDATE SET kind=excluded.kind,size=excluded.size,mtime=excluded.mtime,state=excluded.state,detail=excluded.detail,info=coalesce(excluded.info,files.info),indexed_at=excluded.indexed_at";
            pPendPath = upsertPendingCmd.Parameters.Add("$path", SqliteType.Text);
            pPendKind = upsertPendingCmd.Parameters.Add("$kind", SqliteType.Text);
            pPendSize = upsertPendingCmd.Parameters.Add("$size", SqliteType.Integer);
            pPendMtime = upsertPendingCmd.Parameters.Add("$mtime", SqliteType.Real);
            pPendState = upsertPendingCmd.Parameters.Add("$state", SqliteType.Text);
            pPendDetail = upsertPendingCmd.Parameters.Add("$detail", SqliteType.Text);
            pPendInfo = upsertPendingCmd.Parameters.Add("$info", SqliteType.Text);
            pPendNow = upsertPendingCmd.Parameters.Add("$now", SqliteType.Real);
            upsertPendingCmd.Prepare();

            upsertFileCmd = db.CreateCommand();
            upsertFileCmd.Transaction = tx;
            upsertFileCmd.CommandText =
                "INSERT INTO files(path,kind,size,mtime,inode,device,state,detail,info,indexed_at) VALUES($path,$kind,$size,$mtime,0,0,$state,$detail,$info,$now) " +
                "ON CONFLICT(path) DO UPDATE SET kind=excluded.kind,size=excluded.size,mtime=excluded.mtime,state=excluded.state,detail=excluded.detail,info=excluded.info,indexed_at=excluded.indexed_at RETURNING id";
            pFilePath = upsertFileCmd.Parameters.Add("$path", SqliteType.Text);
            pFileKind = upsertFileCmd.Parameters.Add("$kind", SqliteType.Text);
            pFileSize = upsertFileCmd.Parameters.Add("$size", SqliteType.Integer);
            pFileMtime = upsertFileCmd.Parameters.Add("$mtime", SqliteType.Real);
            pFileState = upsertFileCmd.Parameters.Add("$state", SqliteType.Text);
            pFileDetail = upsertFileCmd.Parameters.Add("$detail", SqliteType.Text);
            pFileInfo = upsertFileCmd.Parameters.Add("$info", SqliteType.Text);
            pFileNow = upsertFileCmd.Parameters.Add("$now", SqliteType.Real);
            upsertFileCmd.Prepare();

            deleteOldSegsCmd = db.CreateCommand();
            deleteOldSegsCmd.Transaction = tx;
            deleteOldSegsCmd.CommandText = unifiedFts
                ? "DELETE FROM fts WHERE rowid IN (SELECT id FROM segments WHERE file=$id); DELETE FROM segments WHERE file=$id;"
                : "DELETE FROM fts WHERE rowid IN (SELECT id FROM segments WHERE file=$id); DELETE FROM fts_seg WHERE rowid IN (SELECT id FROM segments WHERE file=$id); DELETE FROM segments WHERE file=$id;";
            pDeleteOldSegsId = deleteOldSegsCmd.Parameters.Add("$id", SqliteType.Integer);
            deleteOldSegsCmd.Prepare();

            segCmd = db.CreateCommand();
            segCmd.Transaction = tx;
            segCmd.CommandText = "INSERT INTO segments(file,kind,modality,loc,loc_end,excerpt,vec) VALUES($file,$kind,$modality,$loc,$end,$excerpt,$vec) RETURNING id";
            pSegFile = segCmd.Parameters.Add("$file", SqliteType.Integer);
            pSegKind = segCmd.Parameters.Add("$kind", SqliteType.Text);
            pSegModality = segCmd.Parameters.Add("$modality", SqliteType.Text);
            pSegLoc = segCmd.Parameters.Add("$loc", SqliteType.Real);
            pSegEnd = segCmd.Parameters.Add("$end", SqliteType.Real);
            pSegExcerpt = segCmd.Parameters.Add("$excerpt", SqliteType.Text);
            pSegVec = segCmd.Parameters.Add("$vec", SqliteType.Blob);
            segCmd.Prepare();

            ftsCmd = db.CreateCommand();
            ftsCmd.Transaction = tx;
            if (unifiedFts)
            {
                ftsCmd.CommandText = "INSERT INTO fts(rowid,name,body,seg) VALUES($id,$name,$body,$seg)";
                pFtsId = ftsCmd.Parameters.Add("$id", SqliteType.Integer);
                pFtsName = ftsCmd.Parameters.Add("$name", SqliteType.Text);
                pFtsBody = ftsCmd.Parameters.Add("$body", SqliteType.Text);
                pFtsSeg = ftsCmd.Parameters.Add("$seg", SqliteType.Text);
            }
            else
            {
                ftsCmd.CommandText = "INSERT INTO fts(rowid,name,body,original) VALUES($id,$name,$body,NULL)";
                pFtsId = ftsCmd.Parameters.Add("$id", SqliteType.Integer);
                pFtsName = ftsCmd.Parameters.Add("$name", SqliteType.Text);
                pFtsBody = ftsCmd.Parameters.Add("$body", SqliteType.Text);

                ftsSegCmd = db.CreateCommand();
                ftsSegCmd.Transaction = tx;
                ftsSegCmd.CommandText = "INSERT INTO fts_seg(rowid,tokens) VALUES($id,$tokens)";
                pFtsSegId = ftsSegCmd.Parameters.Add("$id", SqliteType.Integer);
                pFtsSegTokens = ftsSegCmd.Parameters.Add("$tokens", SqliteType.Text);
                ftsSegCmd.Prepare();
            }
            ftsCmd.Prepare();

            upsertAnchorCmd = db.CreateCommand();
            upsertAnchorCmd.Transaction = tx;
            upsertAnchorCmd.CommandText = "INSERT INTO file_anchors(file_id, anchors_json) VALUES($id, $json) ON CONFLICT(file_id) DO UPDATE SET anchors_json=excluded.anchors_json";
            pAnchorUpsertId = upsertAnchorCmd.Parameters.Add("$id", SqliteType.Integer);
            pAnchorUpsertJson = upsertAnchorCmd.Parameters.Add("$json", SqliteType.Text);
            upsertAnchorCmd.Prepare();

            deleteAnchorCmd = db.CreateCommand();
            deleteAnchorCmd.Transaction = tx;
            deleteAnchorCmd.CommandText = "DELETE FROM file_anchors WHERE file_id=$id";
            pAnchorDelId = deleteAnchorCmd.Parameters.Add("$id", SqliteType.Integer);
            deleteAnchorCmd.Prepare();
        }

        internal void Bind(SqliteTransaction tx)
        {
            selectIdCmd.Transaction = tx;
            dupAsciiCmd.Transaction = tx;
            dupUnicodeCmd.Transaction = tx;
            upsertPendingCmd.Transaction = tx;
            upsertFileCmd.Transaction = tx;
            deleteOldSegsCmd.Transaction = tx;
            segCmd.Transaction = tx;
            ftsCmd.Transaction = tx;
            if (ftsSegCmd is not null) ftsSegCmd.Transaction = tx;
            upsertAnchorCmd.Transaction = tx;
            deleteAnchorCmd.Transaction = tx;
        }

        internal object? SelectFileId(string path)
        {
            pSelectIdPath.Value = path;
            return selectIdCmd.ExecuteScalar();
        }

        internal void FindCaseDuplicates(string path, bool nonAscii, List<string> target, CancellationToken ct)
        {
            var cmd = nonAscii ? dupUnicodeCmd : dupAsciiCmd;
            (nonAscii ? pDupUnicodePath : pDupAsciiPath).Value = path;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                target.Add(reader.GetString(0));
            }
        }

        internal void UpsertPending(IndexedFile file, string? cleanInfo, double nowSec)
        {
            pPendPath.Value = file.Path;
            pPendKind.Value = file.Kind;
            pPendSize.Value = file.Size;
            pPendMtime.Value = file.ModifiedTime;
            pPendState.Value = file.State;
            pPendDetail.Value = (object?)file.Detail ?? DBNull.Value;
            pPendInfo.Value = (object?)cleanInfo ?? DBNull.Value;
            pPendNow.Value = nowSec;
            upsertPendingCmd.ExecuteNonQuery();
        }

        internal long UpsertFileHeaderReturningId(IndexedFile file, string? cleanInfo, double nowSec)
        {
            pFilePath.Value = file.Path;
            pFileKind.Value = file.Kind;
            pFileSize.Value = file.Size;
            pFileMtime.Value = file.ModifiedTime;
            pFileState.Value = file.State;
            pFileDetail.Value = (object?)file.Detail ?? DBNull.Value;
            pFileInfo.Value = (object?)cleanInfo ?? DBNull.Value;
            pFileNow.Value = nowSec;
            return Convert.ToInt64(upsertFileCmd.ExecuteScalar());
        }

        internal void DeleteOldSegments(long fileId)
        {
            pDeleteOldSegsId.Value = fileId;
            deleteOldSegsCmd.ExecuteNonQuery();
        }

        internal long InsertSegment(long fileId, PreparedSegmentRow row, bool int8Quantized, out byte[]? encodedVector)
        {
            var segment = row.Segment;
            pSegFile.Value = fileId;
            pSegKind.Value = segment.Kind;
            pSegModality.Value = segment.Vector == null ? "none" : segment.Modality;
            pSegLoc.Value = (object?)segment.Location ?? DBNull.Value;
            pSegEnd.Value = (object?)segment.LocationEnd ?? DBNull.Value;
            StorageTextCodec.BindParameter(pSegExcerpt, segment.Excerpt);
            encodedVector = segment.Vector == null ? null : Encode(segment.Vector, int8Quantized);
            pSegVec.Value = (object?)encodedVector ?? DBNull.Value;
            long segmentId = Convert.ToInt64(segCmd.ExecuteScalar());
            if (row.NormName.Length == 0 && row.NormBody.Length == 0) return segmentId;
            pFtsId.Value = segmentId;
            pFtsName.Value = row.NormName;
            pFtsBody.Value = row.NormBody;
            if (pFtsSeg is not null)
                pFtsSeg.Value = row.SegTokens;
            ftsCmd.ExecuteNonQuery();
            if (ftsSegCmd is not null)
            {
                pFtsSegId!.Value = segmentId;
                pFtsSegTokens!.Value = row.SegTokens;
                ftsSegCmd.ExecuteNonQuery();
            }
            return segmentId;
        }

        internal void UpsertAnchors(long fileId, string anchorsJson)
        {
            pAnchorUpsertId.Value = fileId;
            StorageTextCodec.BindParameter(pAnchorUpsertJson, anchorsJson);
            upsertAnchorCmd.ExecuteNonQuery();
        }

        internal void DeleteAnchors(long fileId)
        {
            pAnchorDelId.Value = fileId;
            deleteAnchorCmd.ExecuteNonQuery();
        }

        public void Dispose()
        {
            selectIdCmd.Dispose();
            dupAsciiCmd.Dispose();
            dupUnicodeCmd.Dispose();
            upsertPendingCmd.Dispose();
            upsertFileCmd.Dispose();
            deleteOldSegsCmd.Dispose();
            segCmd.Dispose();
            ftsCmd.Dispose();
            ftsSegCmd?.Dispose();
            upsertAnchorCmd.Dispose();
            deleteAnchorCmd.Dispose();
        }
    }

    private static (List<string> DeletedDuplicates, bool VectorsMutated) UpsertFileInternal(SqliteConnection db, SqliteTransaction tx, IndexedFile file, CancellationToken ct,
        (PreparedSegmentRow Name, PreparedSegmentRow[] Bodies)? precomputedSegments = null,
        bool? cachedHasProfileId = null, bool? cachedInt8 = null,
        PreparedUpsertStatements? stmts = null,
        VecBinDeltaCollector? deltaCollector = null)
    {
        bool hasVectors = file.Segments.Any(s => s.Vector != null);
        if (hasVectors)
        {
            bool hasProfile = cachedHasProfileId ?? !string.IsNullOrWhiteSpace(Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string);
            if (!hasProfile)
                throw new InvalidDataException("Set profile_id before storing any vectors.");
        }
        var deletedCaseDuplicates = new List<string>();
        bool dupHadVectors = false;
        var existing = stmts is not null
            ? stmts.SelectFileId(file.Path)
            : Scalar(db, tx, "SELECT id FROM files WHERE path=$path", ("$path", file.Path));
        if (file.Id != 0 && (existing == null || Convert.ToInt64(existing) != file.Id)) throw new InvalidDataException("File ID does not belong to this path.");
        if (file.Id == 0 && existing is null)
        {
            bool nonAscii = HasNonAsciiCasedChar(file.Path);
            if (stmts is not null)
            {
                stmts.FindCaseDuplicates(file.Path, nonAscii, deletedCaseDuplicates, ct);
            }
            else
            {
                string dupSql = nonAscii
                    ? "SELECT path FROM files WHERE path COLLATE WINSIGHT_PATH = $path AND path <> $path"
                    : "SELECT path FROM files WHERE path COLLATE NOCASE = $path AND path <> $path";
                using var dupCmd = Command(db, tx, dupSql, ("$path", file.Path));
                using var dupRows = dupCmd.ExecuteReader();
                while (dupRows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    deletedCaseDuplicates.Add(dupRows.GetString(0));
                }
            }
            foreach (var dupPath in deletedCaseDuplicates)
                if (DeleteFileInternal(db, tx, dupPath, deltaCollector)) dupHadVectors = true;
        }
        string? cleanInfo = file.Info;
        if (cleanInfo?.Contains("_sourceAnchorsV1", StringComparison.Ordinal) == true)
        {
            var metaNode = JsonNode.Parse(cleanInfo)?.AsObject();
            if (metaNode is not null && metaNode.Remove("_sourceAnchorsV1"))
                cleanInfo = metaNode.Count == 0 ? null : metaNode.ToJsonString();
        }
        double nowSec = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        if (IsPendingMarkerOnly(file))
        {
            if (stmts is not null)
            {
                stmts.UpsertPending(file, cleanInfo, nowSec);
            }
            else
            {
                Execute(db, tx, "INSERT INTO files(path,kind,size,mtime,inode,device,state,detail,info,indexed_at) VALUES($path,$kind,$size,$mtime,0,0,$state,$detail,$info,$now) " +
                    "ON CONFLICT(path) DO UPDATE SET kind=excluded.kind,size=excluded.size,mtime=excluded.mtime,state=excluded.state,detail=excluded.detail,info=coalesce(excluded.info,files.info),indexed_at=excluded.indexed_at",
                    ("$path", file.Path), ("$kind", file.Kind), ("$size", file.Size), ("$mtime", file.ModifiedTime), ("$state", file.State), ("$detail", file.Detail), ("$info", cleanInfo), ("$now", nowSec));
            }
            return (deletedCaseDuplicates, dupHadVectors);
        }
        bool oldHadVectors = false;
        if (existing is not null)
        {
            long existingFileId = Convert.ToInt64(existing);
            oldHadVectors = deltaCollector is not null
                ? deltaCollector.RecordRemovedFileVectors(db, tx, existingFileId)
                : Scalar(db, tx, "SELECT 1 FROM segments WHERE file=$id AND vec IS NOT NULL LIMIT 1", ("$id", existingFileId)) is not null;
        }
        long id;
        if (stmts is not null)
        {
            id = stmts.UpsertFileHeaderReturningId(file, cleanInfo, nowSec);
            if (existing is not null)
                stmts.DeleteOldSegments(id);
        }
        else
        {
            id = Convert.ToInt64(Scalar(db, tx,
                "INSERT INTO files(path,kind,size,mtime,inode,device,state,detail,info,indexed_at) VALUES($path,$kind,$size,$mtime,0,0,$state,$detail,$info,$now) " +
                "ON CONFLICT(path) DO UPDATE SET kind=excluded.kind,size=excluded.size,mtime=excluded.mtime,state=excluded.state,detail=excluded.detail,info=excluded.info,indexed_at=excluded.indexed_at RETURNING id",
                ("$path", file.Path), ("$kind", file.Kind), ("$size", file.Size), ("$mtime", file.ModifiedTime), ("$state", file.State), ("$detail", file.Detail), ("$info", cleanInfo), ("$now", nowSec)));
            if (existing is not null)
            {
                if (HasTable(db, tx, "fts_seg"))
                    Execute(db, tx, "DELETE FROM fts WHERE rowid IN (SELECT id FROM segments WHERE file=$id); DELETE FROM fts_seg WHERE rowid IN (SELECT id FROM segments WHERE file=$id); DELETE FROM segments WHERE file=$id;", ("$id", id));
                else
                    Execute(db, tx, "DELETE FROM fts WHERE rowid IN (SELECT id FROM segments WHERE file=$id); DELETE FROM segments WHERE file=$id;", ("$id", id));
            }
        }

        PreparedUpsertStatements? ownedStmts = null;
        if (stmts is null)
            ownedStmts = new PreparedUpsertStatements(db, tx, unifiedFts: !HasTable(db, tx, "fts_seg"));
        var activeStmts = stmts ?? ownedStmts!;
        try
        {
            var (nameRow, bodyRows) = precomputedSegments ?? PrepareFileSegments(file);
            activeStmts.InsertSegment(id, nameRow, false, out _);
            var anchors = new Dictionary<long, SourceAnchor>();
            bool int8 = cachedInt8 ?? string.Equals(Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string, "int8", StringComparison.OrdinalIgnoreCase);
            foreach (var bodyRow in bodyRows)
            {
                ct.ThrowIfCancellationRequested();
                var segmentId = activeStmts.InsertSegment(id, bodyRow, int8, out var encodedVec);
                if (bodyRow.Segment.Source is { } source) anchors.Add(segmentId, source);
                if (deltaCollector is not null && encodedVec is not null)
                    deltaCollector.RecordInsertedVector(id, segmentId, bodyRow.Segment, encodedVec);
            }
            if (anchors.Count != 0)
            {
                string anchorsJson = JsonSerializer.Serialize(anchors, CompactAnchorJson);
                activeStmts.UpsertAnchors(id, anchorsJson);
            }
            else if (existing is not null)
            {
                activeStmts.DeleteAnchors(id);
            }
        }
        finally
        {
            ownedStmts?.Dispose();
        }
        return (deletedCaseDuplicates, hasVectors || oldHadVectors || dupHadVectors);
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        return RunAsync(() =>
        {
            WriteWithMutationFlag(cancellationToken, (db, tx) => ([path], DeleteFileInternal(db, tx, path, activeDeltaCollector)), VectorEffect.Files);
            return 0;
        }, cancellationToken);
    }

    public Task<int> PurgeExcludedExtensionsAsync(IReadOnlySet<string> normalizedExtensions, CancellationToken cancellationToken = default)
    {
        if (normalizedExtensions is null || normalizedExtensions.Count == 0)
            return Task.FromResult(0);
        return RunAsync(() =>
        {
            int deletedCount = 0;
            WriteWithMutationFlag(cancellationToken, (db, tx) =>
            {
                var deletedFilePaths = new List<string>();
                using (var cmd = Command(db, tx, "SELECT path FROM files"))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var path = reader.GetString(0);
                        if (SkipTypesPolicy.MatchesPath(path, normalizedExtensions))
                            deletedFilePaths.Add(path);
                    }
                }
                bool anyHadVectors = false;
                foreach (var path in deletedFilePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (DeleteFileInternal(db, tx, path, activeDeltaCollector)) anyHadVectors = true;
                }

                var deletedTaskPaths = new List<string>();
                using (var cmd = Command(db, tx, "SELECT path FROM index_tasks"))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var path = reader.GetString(0);
                        if (SkipTypesPolicy.MatchesPath(path, normalizedExtensions))
                            deletedTaskPaths.Add(path);
                    }
                }
                if (deletedTaskPaths.Count > 0)
                {
                    using var delCmd = db.CreateCommand();
                    delCmd.Transaction = tx;
                    delCmd.CommandText = "DELETE FROM index_tasks WHERE path=$path";
                    var pPath = delCmd.Parameters.Add("$path", SqliteType.Text);
                    delCmd.Prepare();
                    foreach (var taskPath in deletedTaskPaths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        pPath.Value = taskPath;
                        delCmd.ExecuteNonQuery();
                    }
                }

                deletedCount = deletedFilePaths.Count;
                return (deletedFilePaths, anyHadVectors);
            }, VectorEffect.Files, invalidatesLexical: true);
            return deletedCount;
        }, cancellationToken);
    }

    private static bool DeleteFileInternal(SqliteConnection db, SqliteTransaction tx, string path, VecBinDeltaCollector? deltaCollector = null)
    {
        bool hadVectors;
        if (deltaCollector is not null)
        {
            var delIdObj = Scalar(db, tx, "SELECT id FROM files WHERE path=$path", ("$path", path));
            hadVectors = delIdObj is not null && deltaCollector.RecordRemovedFileVectors(db, tx, Convert.ToInt64(delIdObj));
        }
        else
        {
            hadVectors = Scalar(db, tx, "SELECT 1 FROM segments s JOIN files f ON f.id=s.file WHERE f.path=$path AND s.vec IS NOT NULL LIMIT 1", ("$path", path)) is not null;
        }
        if (HasTable(db, tx, "fts_seg"))
            Execute(db, tx, "DELETE FROM fts WHERE rowid IN (SELECT s.id FROM segments s JOIN files f ON f.id=s.file WHERE f.path=$path); DELETE FROM fts_seg WHERE rowid IN (SELECT s.id FROM segments s JOIN files f ON f.id=s.file WHERE f.path=$path); DELETE FROM files WHERE path=$path;", ("$path", path));
        else
            Execute(db, tx, "DELETE FROM fts WHERE rowid IN (SELECT s.id FROM segments s JOIN files f ON f.id=s.file WHERE f.path=$path); DELETE FROM files WHERE path=$path;", ("$path", path));
        return hadVectors;
    }

    public Task ResetHangingTasksAsync(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                Execute(db, tx, """
                    UPDATE index_tasks SET
                        state = CASE WHEN attempts + 1 >= 4 THEN 'Failed' ELSE 'Pending' END,
                        attempts = CASE WHEN attempts + 1 >= 4 THEN 8 ELSE attempts + 1 END
                    WHERE state = 'Running';
                    UPDATE index_tasks SET state = 'Pending' WHERE state = 'Stabilizing';
                    """);
            }, VectorEffect.None);
            return 0;
        }, cancellationToken);

    public Task EnqueueIndexTaskAsync(IndexTask task, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ValidatePath(task.Path);
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                Execute(db, tx, """
                    INSERT INTO index_tasks(path, root, code, kind, tombstone, state, attempts, due_utc, seen_utc, reason)
                    VALUES($path, $root, $code, $kind, $tombstone, $state, $attempts, $due, $seen, $reason)
                    ON CONFLICT(path) DO UPDATE SET
                        root=excluded.root,
                        code=excluded.code,
                        kind=excluded.kind,
                        tombstone=coalesce(excluded.tombstone, index_tasks.tombstone),
                        state=excluded.state,
                        attempts=excluded.attempts,
                        due_utc=excluded.due_utc,
                        seen_utc=index_tasks.seen_utc,
                        reason=excluded.reason
                    """,
                    ("$path", task.Path),
                    ("$root", task.Root),
                    ("$code", task.Code ? 1 : 0),
                    ("$kind", task.Kind),
                    ("$tombstone", task.Tombstone),
                    ("$state", task.State),
                    ("$attempts", task.Attempts),
                    ("$due", task.DueUtc.ToString("O")),
                    ("$seen", task.SeenUtc.ToString("O")),
                    ("$reason", task.Reason));
            }, VectorEffect.None);
            return 0;
        }, cancellationToken);
    }

    /// <summary>Inserts or coalesces many tasks in one transaction; used by reconciliation.</summary>
    public Task EnqueueIndexTasksAsync(IReadOnlyList<IndexTask> tasks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0) return Task.CompletedTask;
        foreach (var task in tasks) { ArgumentNullException.ThrowIfNull(task); ValidatePath(task.Path); }
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO index_tasks(path, root, code, kind, tombstone, state, attempts, due_utc, seen_utc, reason)
                    VALUES($path, $root, $code, $kind, $tombstone, $state, $attempts, $due, $seen, $reason)
                    ON CONFLICT(path) DO UPDATE SET
                        root=excluded.root,
                        code=excluded.code,
                        kind=excluded.kind,
                        tombstone=coalesce(excluded.tombstone, index_tasks.tombstone),
                        state=CASE WHEN index_tasks.state = 'Failed' AND index_tasks.attempts >= 8 AND excluded.reason = 'reconcile_backfill' THEN index_tasks.state ELSE excluded.state END,
                        attempts=CASE WHEN index_tasks.state = 'Failed' AND index_tasks.attempts >= 8 AND excluded.reason = 'reconcile_backfill' THEN index_tasks.attempts ELSE excluded.attempts END,
                        due_utc=CASE WHEN index_tasks.state = 'Failed' AND index_tasks.attempts >= 8 AND excluded.reason = 'reconcile_backfill' THEN index_tasks.due_utc ELSE excluded.due_utc END,
                        seen_utc=CASE WHEN excluded.seen_utc < index_tasks.seen_utc THEN excluded.seen_utc ELSE index_tasks.seen_utc END,
                        reason=CASE WHEN index_tasks.state = 'Failed' AND index_tasks.attempts >= 8 AND excluded.reason = 'reconcile_backfill' THEN index_tasks.reason ELSE excluded.reason END
                    """;
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pRoot = cmd.Parameters.Add("$root", SqliteType.Text);
                var pCode = cmd.Parameters.Add("$code", SqliteType.Integer);
                var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
                var pTombstone = cmd.Parameters.Add("$tombstone", SqliteType.Text);
                var pState = cmd.Parameters.Add("$state", SqliteType.Text);
                var pAttempts = cmd.Parameters.Add("$attempts", SqliteType.Integer);
                var pDue = cmd.Parameters.Add("$due", SqliteType.Text);
                var pSeen = cmd.Parameters.Add("$seen", SqliteType.Text);
                var pReason = cmd.Parameters.Add("$reason", SqliteType.Text);
                cmd.Prepare();

                foreach (var task in tasks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pPath.Value = task.Path;
                    pRoot.Value = task.Root;
                    pCode.Value = task.Code ? 1 : 0;
                    pKind.Value = task.Kind;
                    pTombstone.Value = (object?)task.Tombstone ?? DBNull.Value;
                    pState.Value = task.State;
                    pAttempts.Value = task.Attempts;
                    pDue.Value = task.DueUtc.ToString("O");
                    pSeen.Value = task.SeenUtc.ToString("O");
                    pReason.Value = (object?)task.Reason ?? DBNull.Value;
                    cmd.ExecuteNonQuery();
                }
            }, VectorEffect.None);
            return 0;
        }, cancellationToken);
    }

    public Task AckTaskAsync(string taskPath, CancellationToken cancellationToken = default)
    {
        ValidatePath(taskPath);
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                Execute(db, tx, "DELETE FROM index_tasks WHERE path=$path", ("$path", taskPath));
            }, VectorEffect.None);
            return 0;
        }, cancellationToken);
    }

    public Task AckTasksAsync(IReadOnlyList<string> taskPaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(taskPaths);
        if (taskPaths.Count == 0) return Task.CompletedTask;
        foreach (var taskPath in taskPaths) ValidatePath(taskPath);
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM index_tasks WHERE path=$path";
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                cmd.Prepare();
                foreach (var taskPath in taskPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pPath.Value = taskPath;
                    cmd.ExecuteNonQuery();
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return 0;
        }, cancellationToken);
    }

    public Task AckTasksIfUnchangedAsync(IReadOnlyList<IndexTask> tasks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0) return Task.CompletedTask;
        foreach (var task in tasks) { ArgumentNullException.ThrowIfNull(task); ValidatePath(task.Path); }
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM index_tasks WHERE path=$path AND state=$expectedState AND due_utc=$expectedDue AND attempts=$expectedAttempts";
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pExpectedState = cmd.Parameters.Add("$expectedState", SqliteType.Text);
                var pExpectedDue = cmd.Parameters.Add("$expectedDue", SqliteType.Text);
                var pExpectedAttempts = cmd.Parameters.Add("$expectedAttempts", SqliteType.Integer);
                cmd.Prepare();
                foreach (var task in tasks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pPath.Value = task.Path;
                    pExpectedState.Value = task.State;
                    pExpectedDue.Value = task.DueUtc.ToString("O");
                    pExpectedAttempts.Value = task.Attempts;
                    cmd.ExecuteNonQuery();
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return 0;
        }, cancellationToken);
    }

    public Task<int> CountFilesUnderAsync(string root, CancellationToken cancellationToken = default)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
        return RunAuxReadAsync((db, tx) => Convert.ToInt32(Scalar(db, tx,
            "SELECT COUNT(*) FROM files WHERE path = $root COLLATE NOCASE OR substr(path, 1, $length) = $prefix COLLATE NOCASE",
            ("$root", normalized), ("$length", prefix.Length), ("$prefix", prefix)) ?? 0), cancellationToken);
    }

    public Task<long> CountVectorsAsync(CancellationToken cancellationToken = default) =>
        RunAuxReadAsync((db, tx) => Convert.ToInt64(Scalar(db, tx, "SELECT COUNT(*) FROM segments WHERE vec IS NOT NULL") ?? 0L), cancellationToken);

    internal Task<(long TotalSegments, long EmbeddedSegments)> GetSegmentVectorCountsAsync(CancellationToken cancellationToken = default) =>
        RunAuxReadAsync((db, tx) =>
        {
            bool canCacheByDataVersion = readOnlyMode || ReferenceEquals(db, auxReadConnection);
            long auxVer = 0;
            if (canCacheByDataVersion)
            {
                auxVer = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
                if (Volatile.Read(ref cachedSegmentVectorCounts) is { } hit && hit.AuxDataVersion == auxVer)
                    return (hit.TotalSegments, hit.EmbeddedSegments);
            }

            bool hasCoveringPartialIndexes = Convert.ToInt64(Scalar(db, tx,
                "SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('ix_segments_vec', 'ix_segments_pending_vec', 'ix_segments_vec_empty_excerpt')")) == 3;
            long total;
            long embedded;
            if (hasCoveringPartialIndexes)
            {
                long vecKindCount = Convert.ToInt64(Scalar(db, tx,
                    "SELECT COUNT(*) FROM segments INDEXED BY ix_segments_vec WHERE vec IS NOT NULL AND kind IN ('chunk', 'page', 'cells', 'lines')") ?? 0L);
                long vecEmptyCount = Convert.ToInt64(Scalar(db, tx,
                    "SELECT COUNT(*) FROM segments INDEXED BY ix_segments_vec_empty_excerpt WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0) AND kind IN ('chunk', 'page', 'cells', 'lines')") ?? 0L);
                embedded = Math.Max(0L, vecKindCount - vecEmptyCount);
                long pending = Convert.ToInt64(Scalar(db, tx,
                    $"SELECT COUNT(*) FROM segments INDEXED BY ix_segments_pending_vec WHERE vec IS NULL AND {EmbeddableSegmentPredicate}") ?? 0L);
                total = embedded + pending;
            }
            else
            {
                total = Convert.ToInt64(Scalar(db, tx, $"SELECT COUNT(*) FROM segments WHERE {EmbeddableSegmentPredicate}") ?? 0L);
                if (total == 0)
                {
                    if (canCacheByDataVersion)
                        Volatile.Write(ref cachedSegmentVectorCounts, new SegmentVectorCountsCache(auxVer, 0L, 0L));
                    return (0L, 0L);
                }
                bool hasPendingIndex = Convert.ToInt64(Scalar(db, tx,
                    "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_pending_vec'")) == 1;
                if (hasPendingIndex)
                {
                    long pending = Convert.ToInt64(Scalar(db, tx,
                        $"SELECT COUNT(*) FROM segments INDEXED BY ix_segments_pending_vec WHERE vec IS NULL AND {EmbeddableSegmentPredicate}") ?? 0L);
                    embedded = Math.Max(0L, total - pending);
                }
                else
                {
                    embedded = Convert.ToInt64(Scalar(db, tx, $"SELECT COUNT(*) FROM segments WHERE vec IS NOT NULL AND {EmbeddableSegmentPredicate}") ?? 0L);
                }
            }

            if (canCacheByDataVersion)
                Volatile.Write(ref cachedSegmentVectorCounts, new SegmentVectorCountsCache(auxVer, total, embedded));
            return (total, embedded);
        }, cancellationToken);

    /// <summary>Aggregated failure reasons (no paths) so the UI can explain why files did not index.</summary>
    public Task<IReadOnlyList<string>> ReadFailureSummaryAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit < 1) limit = 1;
        return RunAuxReadAsync((db, tx) =>
        {
            using var cmd = Command(db, tx, "SELECT COALESCE(detail,'failed'), COUNT(*) FROM files WHERE state IN ('failed','partial') GROUP BY COALESCE(detail,'failed') ORDER BY COUNT(*) DESC LIMIT $limit", ("$limit", limit));
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                var text = reader.IsDBNull(0) ? "failed" : reader.GetString(0);
                rows.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{reader.GetInt64(1)}x {text}"));
            }
            return (IReadOnlyList<string>)rows;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<IndexTask>> ReadDueTasksAsync(int limit, CancellationToken cancellationToken = default)
    {
        return RunAuxReadAsync((db, tx) =>
        {
            var list = new List<IndexTask>();
            var now = DateTimeOffset.UtcNow.ToString("O");
            using var cmd = Command(db, tx, """
                SELECT path, root, code, kind, tombstone, state, attempts, due_utc, seen_utc, reason
                FROM index_tasks
                WHERE due_utc <= $now AND (state IN ('Pending', 'Stabilizing', 'Ready') OR (state IN ('Failed', 'Deferred') AND attempts < 8))
                ORDER BY due_utc ASC
                LIMIT $limit
                """, ("$now", now), ("$limit", limit));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                list.Add(new IndexTask(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt32(2) != 0,
                    reader.GetString(3),
                    Text(reader, 4),
                    reader.GetString(5),
                    reader.GetInt32(6),
                    DateTimeOffset.Parse(reader.GetString(7)),
                    DateTimeOffset.Parse(reader.GetString(8)),
                    Text(reader, 9)));
            }
            return (IReadOnlyList<IndexTask>)list;
        }, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, IndexTask>> ReadTasksByPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, IndexTask>>(new Dictionary<string, IndexTask>(StringComparer.OrdinalIgnoreCase));
        foreach (var path in paths) ValidatePath(path);
        return RunAuxReadAsync((db, tx) =>
        {
            var map = new Dictionary<string, IndexTask>(StringComparer.OrdinalIgnoreCase);
            foreach (var chunk in paths.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(400))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                var placeholders = new string[chunk.Length];
                for (int i = 0; i < chunk.Length; i++)
                {
                    var name = "$p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    placeholders[i] = name;
                    cmd.Parameters.AddWithValue(name, chunk[i]);
                }
                cmd.CommandText = $"""
                    SELECT path, root, code, kind, tombstone, state, attempts, due_utc, seen_utc, reason
                    FROM index_tasks WHERE path IN ({string.Join(',', placeholders)})
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var task = new IndexTask(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetInt32(2) != 0,
                        reader.GetString(3),
                        Text(reader, 4),
                        reader.GetString(5),
                        reader.GetInt32(6),
                        DateTimeOffset.Parse(reader.GetString(7)),
                        DateTimeOffset.Parse(reader.GetString(8)),
                        Text(reader, 9));
                    map[task.Path] = task;
                }
            }
            return (IReadOnlyDictionary<string, IndexTask>)map;
        }, cancellationToken);
    }

    public Task<IndexTask?> GetTaskAsync(string path, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        return RunAuxReadAsync((db, tx) =>
        {
            using var cmd = Command(db, tx, """
                SELECT path, root, code, kind, tombstone, state, attempts, due_utc, seen_utc, reason
                FROM index_tasks WHERE path=$path
                """, ("$path", path));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new IndexTask(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2) != 0,
                reader.GetString(3),
                Text(reader, 4),
                reader.GetString(5),
                reader.GetInt32(6),
                DateTimeOffset.Parse(reader.GetString(7)),
                DateTimeOffset.Parse(reader.GetString(8)),
                Text(reader, 9));
        }, cancellationToken);
    }

    public Task UpdateTaskStateAsync(string path, string state, int attempts, DateTimeOffset dueUtc, string? reason = null, CancellationToken cancellationToken = default)
    {
        ValidatePath(path);
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                Execute(db, tx, "UPDATE index_tasks SET state=$state, attempts=$attempts, due_utc=$due, reason=$reason WHERE path=$path",
                    ("$state", state), ("$attempts", attempts), ("$due", dueUtc.ToString("O")), ("$reason", reason), ("$path", path));
            }, VectorEffect.None);
            return 0;
        }, cancellationToken);
    }

    public Task UpdateTasksStateAsync(IReadOnlyList<IndexTask> tasks, string state, DateTimeOffset dueUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0) return Task.CompletedTask;
        foreach (var task in tasks) { ArgumentNullException.ThrowIfNull(task); ValidatePath(task.Path); }
        return RunAsync(() =>
        {
            var dueStr = dueUtc.ToString("O");
            Write(cancellationToken, (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE index_tasks SET state=$state, attempts=$attempts, due_utc=$due, reason=$reason WHERE path=$path";
                var pState = cmd.Parameters.Add("$state", SqliteType.Text);
                var pAttempts = cmd.Parameters.Add("$attempts", SqliteType.Integer);
                var pDue = cmd.Parameters.Add("$due", SqliteType.Text);
                var pReason = cmd.Parameters.Add("$reason", SqliteType.Text);
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                cmd.Prepare();
                foreach (var task in tasks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pState.Value = state;
                    pAttempts.Value = task.Attempts;
                    pDue.Value = dueStr;
                    pReason.Value = (object?)task.Reason ?? DBNull.Value;
                    pPath.Value = task.Path;
                    cmd.ExecuteNonQuery();
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return 0;
        }, cancellationToken);
    }

    public Task UpdateTaskStateIfUnchangedAsync(IndexTask expected, string state, int attempts, DateTimeOffset dueUtc, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ValidatePath(expected.Path);
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                Execute(db, tx,
                    "UPDATE index_tasks SET state=$state, attempts=$attempts, due_utc=$due, reason=$reason WHERE path=$path AND state=$expectedState AND due_utc=$expectedDue AND attempts=$expectedAttempts",
                    ("$state", state),
                    ("$attempts", attempts),
                    ("$due", dueUtc.ToString("O")),
                    ("$reason", reason),
                    ("$path", expected.Path),
                    ("$expectedState", expected.State),
                    ("$expectedDue", expected.DueUtc.ToString("O")),
                    ("$expectedAttempts", expected.Attempts));
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return 0;
        }, cancellationToken);
    }

    public Task UpdateTasksStateIfUnchangedAsync(IReadOnlyList<IndexTask> tasks, string state, DateTimeOffset dueUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0) return Task.CompletedTask;
        foreach (var task in tasks) { ArgumentNullException.ThrowIfNull(task); ValidatePath(task.Path); }
        return RunAsync(() =>
        {
            var dueStr = dueUtc.ToString("O");
            Write(cancellationToken, (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE index_tasks SET state=$state, attempts=$attempts, due_utc=$due, reason=$reason WHERE path=$path AND state=$expectedState AND due_utc=$expectedDue AND attempts=$expectedAttempts";
                var pState = cmd.Parameters.Add("$state", SqliteType.Text);
                var pAttempts = cmd.Parameters.Add("$attempts", SqliteType.Integer);
                var pDue = cmd.Parameters.Add("$due", SqliteType.Text);
                var pReason = cmd.Parameters.Add("$reason", SqliteType.Text);
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pExpectedState = cmd.Parameters.Add("$expectedState", SqliteType.Text);
                var pExpectedDue = cmd.Parameters.Add("$expectedDue", SqliteType.Text);
                var pExpectedAttempts = cmd.Parameters.Add("$expectedAttempts", SqliteType.Integer);
                cmd.Prepare();
                foreach (var task in tasks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pState.Value = state;
                    pAttempts.Value = task.Attempts;
                    pDue.Value = dueStr;
                    pReason.Value = (object?)task.Reason ?? DBNull.Value;
                    pPath.Value = task.Path;
                    pExpectedState.Value = task.State;
                    pExpectedDue.Value = task.DueUtc.ToString("O");
                    pExpectedAttempts.Value = task.Attempts;
                    cmd.ExecuteNonQuery();
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return 0;
        }, cancellationToken);
    }

    public Task UpdateTaskStatesIfUnchangedAsync(
        IReadOnlyList<(IndexTask Expected, string State, int Attempts, DateTimeOffset DueUtc, string? Reason)> updates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0) return Task.CompletedTask;
        foreach (var u in updates) { ArgumentNullException.ThrowIfNull(u.Expected); ValidatePath(u.Expected.Path); }
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE index_tasks SET state=$state, attempts=$attempts, due_utc=$due, reason=$reason WHERE path=$path AND state=$expectedState AND due_utc=$expectedDue AND attempts=$expectedAttempts";
                var pState = cmd.Parameters.Add("$state", SqliteType.Text);
                var pAttempts = cmd.Parameters.Add("$attempts", SqliteType.Integer);
                var pDue = cmd.Parameters.Add("$due", SqliteType.Text);
                var pReason = cmd.Parameters.Add("$reason", SqliteType.Text);
                var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
                var pExpectedState = cmd.Parameters.Add("$expectedState", SqliteType.Text);
                var pExpectedDue = cmd.Parameters.Add("$expectedDue", SqliteType.Text);
                var pExpectedAttempts = cmd.Parameters.Add("$expectedAttempts", SqliteType.Integer);
                cmd.Prepare();
                foreach (var u in updates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pState.Value = u.State;
                    pAttempts.Value = u.Attempts;
                    pDue.Value = u.DueUtc.ToString("O");
                    pReason.Value = (object?)u.Reason ?? DBNull.Value;
                    pPath.Value = u.Expected.Path;
                    pExpectedState.Value = u.Expected.State;
                    pExpectedDue.Value = u.Expected.DueUtc.ToString("O");
                    pExpectedAttempts.Value = u.Expected.Attempts;
                    cmd.ExecuteNonQuery();
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return 0;
        }, cancellationToken);
    }

    public Task AckTaskWithUpsertIfUnchangedAsync(IndexedFile file, IndexTask expectedTask, string? tombstone = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(file.Segments);
        ArgumentNullException.ThrowIfNull(expectedTask);
        ValidatePath(expectedTask.Path);
        file = file with
        {
            Segments = file.Segments.Select(s => s with
            {
                Vector = s.Vector?.ToArray(),
                Source = PrepareSegmentAnchor(file.Kind, s)
            }).ToArray()
        };
        ValidateFile(file);
        return RunPreparedAsync(
            () => PrepareFileSegments(file),
            precomputed =>
            {
                WriteWithMutationFlag(cancellationToken, (db, tx) =>
                {
                    bool vectorsMutated = false;
                    if (!string.IsNullOrEmpty(tombstone) && !string.Equals(tombstone, file.Path, StringComparison.Ordinal))
                    {
                        if (DeleteFileInternal(db, tx, tombstone, activeDeltaCollector)) vectorsMutated = true;
                        Execute(db, tx, "DELETE FROM index_tasks WHERE path=$tombstone", ("$tombstone", tombstone));
                    }
                    var (deletedDuplicates, fileMutated) = UpsertFileInternal(db, tx, file, cancellationToken, precomputed, stmts: GetOrCreateUpsertStatements(db, tx), deltaCollector: activeDeltaCollector);
                    if (fileMutated) vectorsMutated = true;
                    Execute(db, tx,
                        "DELETE FROM index_tasks WHERE path=$taskPath AND state=$expectedState AND due_utc=$expectedDue AND attempts=$expectedAttempts",
                        ("$taskPath", expectedTask.Path),
                        ("$expectedState", expectedTask.State),
                        ("$expectedDue", expectedTask.DueUtc.ToString("O")),
                        ("$expectedAttempts", expectedTask.Attempts));
                    if (deletedDuplicates.Count == 0) return ([file.Path, tombstone], vectorsMutated);
                    deletedDuplicates.Add(file.Path);
                    if (!string.IsNullOrEmpty(tombstone)) deletedDuplicates.Add(tombstone);
                    return (deletedDuplicates, vectorsMutated);
                }, VectorEffect.Files);
                return 0;
            }, cancellationToken);
    }

    public Task AckTaskWithUpsertAsync(IndexedFile file, string taskPath, string? tombstone = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(file.Segments);
        ValidatePath(taskPath);
        file = file with { Segments = file.Segments.Select(s => s with { Vector = s.Vector?.ToArray(),
            Source = PrepareSegmentAnchor(file.Kind, s) }).ToArray() };
        ValidateFile(file);
        return RunPreparedAsync(
            () => PrepareFileSegments(file),
            precomputed =>
            {
                WriteWithMutationFlag(cancellationToken, (db, tx) =>
                {
                    bool vectorsMutated = false;
                    if (!string.IsNullOrEmpty(tombstone) && !string.Equals(tombstone, file.Path, StringComparison.Ordinal))
                    {
                        if (DeleteFileInternal(db, tx, tombstone, activeDeltaCollector)) vectorsMutated = true;
                        Execute(db, tx, "DELETE FROM index_tasks WHERE path=$tombstone", ("$tombstone", tombstone));
                    }
                    var (deletedDuplicates, fileMutated) = UpsertFileInternal(db, tx, file, cancellationToken, precomputed, stmts: GetOrCreateUpsertStatements(db, tx), deltaCollector: activeDeltaCollector);
                    if (fileMutated) vectorsMutated = true;
                    Execute(db, tx, "DELETE FROM index_tasks WHERE path=$taskPath", ("$taskPath", taskPath));
                    if (deletedDuplicates.Count == 0) return ([file.Path, tombstone], vectorsMutated);
                    deletedDuplicates.Add(file.Path);
                    if (!string.IsNullOrEmpty(tombstone)) deletedDuplicates.Add(tombstone);
                    return (deletedDuplicates, vectorsMutated);
                }, VectorEffect.Files);
                return 0;
            }, cancellationToken);
    }

    public Task AckTasksWithUpsertsAsync(IReadOnlyList<BatchFileUpsert> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) return Task.CompletedTask;

        var snapshots = new IndexedFile[items.Count];
        var taskPaths = new string[items.Count];
        var tombstones = new string?[items.Count];
        var expectedStates = new string?[items.Count];
        var expectedDues = new string?[items.Count];
        var expectedAttempts = new int?[items.Count];
        var pendingOnly = new bool[items.Count];
        int totalSegmentsToTokenize = 0;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] ?? throw new ArgumentNullException(nameof(items));
            ArgumentNullException.ThrowIfNull(item.File);
            ArgumentNullException.ThrowIfNull(item.File.Segments);
            ValidatePath(item.TaskPath);
            if (!string.IsNullOrEmpty(item.Tombstone)) ValidatePath(item.Tombstone);

            bool hasMutableVector = false;
            foreach (var s in item.File.Segments)
            {
                if (s.Vector is not null) { hasMutableVector = true; break; }
            }
            var snap = hasMutableVector
                ? item.File with { Segments = item.File.Segments.Select(s => s.Vector is null ? s : s with { Vector = s.Vector.ToArray() }).ToArray() }
                : item.File;
            ValidateFile(snap);
            snapshots[i] = snap;
            taskPaths[i] = item.TaskPath;
            tombstones[i] = item.Tombstone;
            expectedStates[i] = item.ExpectedTaskState;
            expectedDues[i] = item.ExpectedTaskDueUtc?.ToString("O");
            expectedAttempts[i] = item.ExpectedTaskAttempts;
            bool isPending = IsPendingMarkerOnly(snap);
            pendingOnly[i] = isPending;
            if (!isPending)
                totalSegmentsToTokenize += 1 + snap.Segments.Count(s => s.Kind != "name");
        }

        return RunPreparedAsync(
            () => PrepareSegmentsBatch(snapshots, pendingOnly, totalSegmentsToTokenize, cancellationToken),
            preparedSegments =>
            {
                WriteWithMutationFlag(cancellationToken, (db, tx) =>
                {
                    bool hasProfile = !string.IsNullOrWhiteSpace(Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string);
                    bool int8 = string.Equals(Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string, "int8", StringComparison.OrdinalIgnoreCase);

                    using var deleteTaskCmd = db.CreateCommand();
                    deleteTaskCmd.Transaction = tx;
                    deleteTaskCmd.CommandText = "DELETE FROM index_tasks WHERE path=$path";
                    var pDelPath = deleteTaskCmd.Parameters.Add("$path", SqliteType.Text);
                    deleteTaskCmd.Prepare();

                    using var deleteTaskCasCmd = db.CreateCommand();
                    deleteTaskCasCmd.Transaction = tx;
                    deleteTaskCasCmd.CommandText = "DELETE FROM index_tasks WHERE path=$path AND state=$expectedState AND due_utc=$expectedDue AND attempts=$expectedAttempts";
                    var pCasPath = deleteTaskCasCmd.Parameters.Add("$path", SqliteType.Text);
                    var pCasState = deleteTaskCasCmd.Parameters.Add("$expectedState", SqliteType.Text);
                    var pCasDue = deleteTaskCasCmd.Parameters.Add("$expectedDue", SqliteType.Text);
                    var pCasAttempts = deleteTaskCasCmd.Parameters.Add("$expectedAttempts", SqliteType.Integer);
                    deleteTaskCasCmd.Prepare();
                    var stmts = GetOrCreateUpsertStatements(db, tx);

                    var touched = new HashSet<string?>(StringComparer.Ordinal);
                    bool vectorsMutated = false;
                    for (int i = 0; i < snapshots.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var file = snapshots[i];
                        var tombstone = tombstones[i];
                        if (!string.IsNullOrEmpty(tombstone) && !string.Equals(tombstone, file.Path, StringComparison.Ordinal))
                        {
                            if (DeleteFileInternal(db, tx, tombstone, activeDeltaCollector)) vectorsMutated = true;
                            pDelPath.Value = tombstone;
                            deleteTaskCmd.ExecuteNonQuery();
                            touched.Add(tombstone);
                        }

                        var (deletedDuplicates, fileMutated) = UpsertFileInternal(db, tx, file, cancellationToken, preparedSegments[i], hasProfile, int8, stmts, deltaCollector: activeDeltaCollector);
                        if (fileMutated) vectorsMutated = true;
                        foreach (var dup in deletedDuplicates) touched.Add(dup);
                        touched.Add(file.Path);

                        if (expectedStates[i] is not null && expectedDues[i] is not null && expectedAttempts[i] is int expAtt)
                        {
                            pCasPath.Value = taskPaths[i];
                            pCasState.Value = expectedStates[i]!;
                            pCasDue.Value = expectedDues[i]!;
                            pCasAttempts.Value = expAtt;
                            deleteTaskCasCmd.ExecuteNonQuery();
                        }
                        else
                        {
                            pDelPath.Value = taskPaths[i];
                            deleteTaskCmd.ExecuteNonQuery();
                        }
                    }
                    return (touched.ToArray(), vectorsMutated);
                }, VectorEffect.Files);
                return 0;
            }, cancellationToken);
    }

    public bool SkipPendingMarkerForLargeBatch => true;

    public Task AckTaskWithDeleteAsync(string filePath, string taskPath, CancellationToken cancellationToken = default)
    {
        ValidatePath(filePath);
        ValidatePath(taskPath);
        return RunAsync(() =>
        {
            WriteWithMutationFlag(cancellationToken, (db, tx) =>
            {
                bool hadVec = DeleteFileInternal(db, tx, filePath, activeDeltaCollector);
                Execute(db, tx, "DELETE FROM index_tasks WHERE path=$taskPath", ("$taskPath", taskPath));
                return ([filePath], hadVec);
            }, VectorEffect.Files);
            return 0;
        }, cancellationToken);
    }

    public Task AckTasksWithDeletesAsync(IReadOnlyList<(string FilePath, string TaskPath)> deletes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deletes);
        if (deletes.Count == 0) return Task.CompletedTask;
        foreach (var d in deletes)
        {
            ValidatePath(d.FilePath);
            ValidatePath(d.TaskPath);
        }
        return RunAsync(() =>
        {
            WriteWithMutationFlag(cancellationToken, (db, tx) =>
            {
                using var delTaskCmd = db.CreateCommand();
                delTaskCmd.Transaction = tx;
                delTaskCmd.CommandText = "DELETE FROM index_tasks WHERE path=$taskPath";
                var pTaskPath = delTaskCmd.Parameters.Add("$taskPath", SqliteType.Text);
                delTaskCmd.Prepare();
                var touched = new HashSet<string?>(StringComparer.Ordinal);
                bool anyHadVec = false;
                foreach (var (filePath, taskPath) in deletes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (DeleteFileInternal(db, tx, filePath, activeDeltaCollector)) anyHadVec = true;
                    pTaskPath.Value = taskPath;
                    delTaskCmd.ExecuteNonQuery();
                    touched.Add(filePath);
                }
                return (touched.ToArray(), anyHadVec);
            }, VectorEffect.Files);
            return 0;
        }, cancellationToken);
    }

    public Task<int> TrimTasksAsync(int maxTasks = 50000, CancellationToken cancellationToken = default)
    {
        return RunAsync(() =>
        {
            var trimmed = 0;
            Write(cancellationToken, (db, tx) =>
            {
                var total = Convert.ToInt64(Scalar(db, tx, "SELECT count(*) FROM index_tasks"));
                if (total <= maxTasks) return;
                var excess = (int)(total - maxTasks);

                // 1. Backfill first
                var backfillDeleted = Execute(db, tx, """
                    DELETE FROM index_tasks WHERE path IN (
                        SELECT path FROM index_tasks
                        WHERE reason LIKE '%backfill%' OR reason LIKE '%reconcile%' OR kind = 'Reconcile'
                        ORDER BY seen_utc ASC LIMIT $limit
                    )
                    """, ("$limit", excess));
                trimmed += backfillDeleted;
                excess -= backfillDeleted;
                if (excess <= 0) return;

                // 2. Oldest Deferred next
                var deferredDeleted = Execute(db, tx, """
                    DELETE FROM index_tasks WHERE path IN (
                        SELECT path FROM index_tasks
                        WHERE state = 'Deferred'
                        ORDER BY seen_utc ASC LIMIT $limit
                    )
                    """, ("$limit", excess));
                trimmed += deferredDeleted;
                excess -= deferredDeleted;
                if (excess <= 0) return;

                // 3. Oldest remaining
                var oldestDeleted = Execute(db, tx, """
                    DELETE FROM index_tasks WHERE path IN (
                        SELECT path FROM index_tasks
                        ORDER BY seen_utc ASC LIMIT $limit
                    )
                    """, ("$limit", excess));
                trimmed += oldestDeleted;
            }, VectorEffect.None);
            return trimmed;
        }, cancellationToken);
    }

    public Task<int> CountRetryableFailedTasksAsync(CancellationToken cancellationToken = default) =>
        RunAuxReadAsync((db, tx) =>
            Convert.ToInt32(Scalar(db, tx, "SELECT COUNT(*) FROM index_tasks WHERE state IN ('Failed', 'Deferred') AND attempts < 8") ?? 0), cancellationToken);

    public Task<DateTimeOffset?> GetNextRetryableDueUtcAsync(CancellationToken cancellationToken = default) =>
        RunAuxReadAsync((db, tx) =>
        {
            var raw = Scalar(db, tx, "SELECT MIN(due_utc) FROM index_tasks WHERE state IN ('Failed', 'Deferred') AND attempts < 8") as string;
            return !string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var due)
                ? (DateTimeOffset?)due
                : null;
        }, cancellationToken);

    public Task<IReadOnlyDictionary<string, int>> GetTaskCountsAsync(CancellationToken cancellationToken = default)
    {
        return RunAuxReadAsync((db, tx) =>
        {
            var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using var cmd = Command(db, tx, "SELECT state, count(*) FROM index_tasks GROUP BY state");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                dict[reader.GetString(0)] = reader.GetInt32(1);
            }
            return (IReadOnlyDictionary<string, int>)dict;
        }, cancellationToken);
    }

    public Task SaveUsnCheckpointAsync(string volumeSerial, string journalId, string nextUsn, DateTimeOffset reconcileUtc, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeSerial);
        ArgumentException.ThrowIfNullOrWhiteSpace(journalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nextUsn);
        return RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) =>
            {
                Execute(db, tx, """
                    INSERT INTO usn_checkpoints(volume_serial, journal_id, next_usn, reconcile_utc)
                    VALUES($serial, $jid, $next, $rec)
                    ON CONFLICT(volume_serial) DO UPDATE SET
                        journal_id=excluded.journal_id,
                        next_usn=excluded.next_usn,
                        reconcile_utc=excluded.reconcile_utc
                    """,
                    ("$serial", volumeSerial),
                    ("$jid", journalId),
                    ("$next", nextUsn),
                    ("$rec", reconcileUtc.ToString("o")));
            }, VectorEffect.None);
            return 0;
        }, cancellationToken);
    }

    public Task<(string JournalId, string NextUsn, DateTimeOffset ReconcileUtc)?> GetUsnCheckpointAsync(string volumeSerial, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeSerial);
        return RunReadAsync(() =>
        {
            return ReadOnReader(cancellationToken, (db, tx) =>
            {
                using var cmd = Command(db, tx, "SELECT journal_id, next_usn, reconcile_utc FROM usn_checkpoints WHERE volume_serial=$serial", ("$serial", volumeSerial));
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    string jid = reader.GetString(0);
                    string next = reader.GetString(1);
                    DateTimeOffset rec = DateTimeOffset.Parse(reader.GetString(2));
                    return ((string JournalId, string NextUsn, DateTimeOffset ReconcileUtc)?)(jid, next, rec);
                }
                return null;
            });
        }, cancellationToken);
    }

    public Task ClearUsnCheckpointsAsync(CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            Write(cancellationToken, (db, tx) => Execute(db, tx, "DELETE FROM usn_checkpoints"), VectorEffect.None);
            return 0;
        }, cancellationToken);

    public Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) => Scalar(db, tx, "SELECT value FROM meta WHERE key=$key", ("$key", key)) as string), cancellationToken);
    }

    public Task SetMetaAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        if (key == MarkerKey) throw new InvalidOperationException("Native format marker is repository-owned.");
        if (key == "profile_id" && string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Profile must not be empty.");
        if (key == "embedding_dimension" && value != "768") throw new InvalidDataException("Dimension must be 768.");
        if (key == "embedding_info")
        {
            var info = JsonSerializer.Deserialize<EmbeddingInfo>(value, MetadataJson) ?? throw new InvalidDataException("Missing embedding info.");
            if (info.Dimension != VectorContract.Dimension || string.IsNullOrWhiteSpace(info.ProfileId)) throw new InvalidDataException("Invalid embedding info.");
        }
        bool isVectorContractKey = key is "profile_id" or "vector_encoding" or "embedding_dimension";
        bool invalidatesLexical = key is "dictionary_fingerprint" or "lexicon_schema" or "indexing_fingerprint";
        return RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            string? existingValue = Scalar(connection!, null, "SELECT value FROM meta WHERE key=$key", ("$key", key)) as string;
            string? preProfile = Scalar(connection!, null, "SELECT value FROM meta WHERE key='profile_id'") as string;
            string? preInfoJson = Scalar(connection!, null, "SELECT value FROM meta WHERE key='embedding_info'") as string;
            if (key == "profile_id")
            {
                if (preProfile != null && preProfile != value && !FilePolicy.IsCompatibleProfile(value, preProfile)
                    && Convert.ToInt64(Scalar(connection!, null, "SELECT count(*) FROM segments WHERE vec IS NOT NULL")) > 0)
                    throw new InvalidOperationException("Cannot change profile while vectors exist; create a separate new index.");
                if (preInfoJson != null)
                {
                    var existing = JsonSerializer.Deserialize<EmbeddingInfo>(preInfoJson, MetadataJson);
                    if (existing != null && existing.ProfileId != value && !FilePolicy.IsCompatibleProfile(value, existing.ProfileId))
                        throw new InvalidDataException("Profile conflicts with embedding_info.");
                }
            }
            if (key == "embedding_info" && preProfile != null)
            {
                var incoming = JsonSerializer.Deserialize<EmbeddingInfo>(value, MetadataJson);
                if (incoming != null && incoming.ProfileId != preProfile && !FilePolicy.IsCompatibleProfile(incoming.ProfileId, preProfile))
                    throw new InvalidDataException("embedding_info conflicts with profile_id.");
            }
            if (string.Equals(existingValue, value, StringComparison.Ordinal))
                return 0;

            WriteCore(cancellationToken, (db, tx) =>
            {
                string? profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
                string? infoJson = Scalar(db, tx, "SELECT value FROM meta WHERE key='embedding_info'") as string;
                if (key == "profile_id")
                {
                    if (profile != null && profile != value && !FilePolicy.IsCompatibleProfile(value, profile) && Convert.ToInt64(Scalar(db, tx, "SELECT count(*) FROM segments WHERE vec IS NOT NULL")) > 0)
                        throw new InvalidOperationException("Cannot change profile while vectors exist; create a separate new index.");
                    if (infoJson != null)
                    {
                        var existing = JsonSerializer.Deserialize<EmbeddingInfo>(infoJson, MetadataJson);
                        if (existing != null && existing.ProfileId != value && !FilePolicy.IsCompatibleProfile(value, existing.ProfileId))
                            throw new InvalidDataException("Profile conflicts with embedding_info.");
                    }
                }
                if (key == "embedding_info" && profile != null)
                {
                    var incoming = JsonSerializer.Deserialize<EmbeddingInfo>(value, MetadataJson);
                    if (incoming != null && incoming.ProfileId != profile && !FilePolicy.IsCompatibleProfile(incoming.ProfileId, profile))
                        throw new InvalidDataException("embedding_info conflicts with profile_id.");
                }
                Execute(db, tx, "INSERT INTO meta(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$key", key), ("$value", value));
                return (Array.Empty<string?>(), false);
            }, isVectorContractKey ? VectorEffect.All : VectorEffect.None, invalidatesLexical: invalidatesLexical);
            return 0;
        }, cancellationToken);
    }

    public Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default) => RunAuxReadAsync((db, tx) =>
    {
        int total = 0, done = 0, pending = 0, partial = 0, failed = 0;
        using var cmd = Command(db, tx, "SELECT state,count(*) FROM files GROUP BY state");
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = rows.GetInt32(1); total += count;
            switch (rows.GetString(0)) { case "done": done += count; break; case "pending": pending += count; break; case "partial": partial += count; break; case "failed": failed += count; break; }
        }
        return new EngineStatus(total, done, pending, partial, failed, DatabasePath, writable ? null : "Legacy schema5: read-only; native reindex required for writes.");
    }, cancellationToken);

    public Task<int> ResetFailedFilesAsync(CancellationToken ct = default) => RunAsync(() =>
    {
        var count = 0;
        var isCode = string.Equals(Path.GetFileName(DatabasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow.ToString("O");
        const string recoverablePredicate = """
            state = 'failed'
            OR (state = 'skipped' AND detail LIKE '%because the isolated reader host is unavailable%')
            OR (state = 'partial' AND (
                detail LIKE '%Vision feature count differs%'
                OR detail LIKE '%Native image inspection is not configured%'
                OR detail LIKE '%visual embedding failed%'
                OR detail LIKE '%Semantic extraction unavailable%'
                OR detail LIKE '%no embedding service%'
            ))
            """;
        Write(ct, (db, tx) =>
        {
            Execute(db, tx, $"""
                INSERT INTO index_tasks(path, root, code, kind, tombstone, state, attempts, due_utc, seen_utc, reason)
                SELECT path, coalesce(json_extract(info, '$.indexRoot'), path), $code, 'Update', NULL, 'Ready', 0, $now, $now, 'retry_failed'
                FROM files
                WHERE {recoverablePredicate}
                ON CONFLICT(path) DO UPDATE SET state='Ready', attempts=0, due_utc=$now, reason='retry_failed'
                """, ("$code", isCode ? 1 : 0), ("$now", now));

            using var cmd = Command(db, tx, $"UPDATE files SET state = 'pending', detail = NULL WHERE {recoverablePredicate}");
            int filesReset = cmd.ExecuteNonQuery();
            using var resetTasksCmd = Command(db, tx, "UPDATE index_tasks SET state = 'Ready', attempts = 0, due_utc = $now, reason = NULL WHERE state IN ('Failed', 'Deferred') AND reason IS NOT 'retry_failed'", ("$now", now));
            int tasksReset = resetTasksCmd.ExecuteNonQuery();
            count = filesReset + tasksReset;
        }, VectorEffect.All, []);
        return count;
    }, ct);

    public Task<IReadOnlyList<string>> GetFailedFilePathsAsync(CancellationToken cancellationToken = default) =>
        RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) =>
        {
            var list = new List<string>();
            using var cmd = Command(db, tx, "SELECT path FROM files WHERE state = 'failed' ORDER BY id");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(reader.GetString(0));
            return (IReadOnlyList<string>)list;
        }), cancellationToken);

    public Task<IReadOnlyList<FailedFileRecord>> ReadFailedFilesAsync(int limit = 500, CancellationToken cancellationToken = default) =>
        RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) =>
        {
            var list = new List<FailedFileRecord>();
            using var cmd = Command(db, tx, "SELECT path, kind, size, coalesce(detail, '') FROM files WHERE state = 'failed' ORDER BY id LIMIT $limit", ("$limit", Math.Clamp(limit, 1, 2000)));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(new FailedFileRecord(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? 0L : reader.GetInt64(2), reader.GetString(3)));
            return (IReadOnlyList<FailedFileRecord>)list;
        }), cancellationToken);

    public Task<IReadOnlyList<KeywordMatch>> KeywordSearchAsync(string query, int limit, CancellationToken cancellationToken = default)
    {
        ValidateQuery(query, limit);
        return RunReadAsync(() => ReadOnReader(cancellationToken, (db, tx) =>
        {
            using var lexLease = TryPinLexBin(out var lexBin);
            return (IReadOnlyList<KeywordMatch>)FindWords(db, tx, query, null, null, limit, cancellationToken, fileResults: true, lexBin: lexBin)
                .Select(w => new KeywordMatch(w.FileId, w.Rank)).ToArray();
        }), cancellationToken);
    }

    /// <summary>Releases in-memory decoded vectors and returns unneeded SQLite cache pages under system memory pressure.</summary>
    public void TrimMemory() => TrimMemory(keepMmapVectorCache: false);

    internal void TrimMemory(bool keepMmapVectorCache)
    {
        Volatile.Write(ref cachedWriterVecFp, null);
        Volatile.Write(ref cachedDeltaChainTail, null);
        CompactVectorIndex? evicted = null;
        LexBinIndex? evictedLex = null;
        lock (vectorCacheSync)
        {
            bool preserveMmap = keepMmapVectorCache && vectorCache is { } vc && vc.Index.HasMmapBacking;
            if (!keepMmapVectorCache)
            {
                vectorWriteSeq++;
                headerWriteSeq++;
                lexicalWriteSeq++;
                Interlocked.Increment(ref previewInvalidationSeq);
                evicted = vectorCache?.Index;
                vectorCache = null;
                headerCache = null;
                cachedVectorProfileId = null;
                vectorCacheSeq = vectorWriteSeq;
                dirtyVectorPaths.Clear();
                dirtyVectorSeqs.Clear();
                dirtyHeaderPaths.Clear();
                evictedLex = lexBinCache?.Index;
                lexBinCache = null;
                schemaFlagsCache = null;
            }
            else if (!preserveMmap && vectorCache is { } nonMmapVc)
            {
                vectorWriteSeq++;
                evicted = nonMmapVc.Index;
                vectorCache = null;
                cachedVectorProfileId = null;
                vectorCacheSeq = vectorWriteSeq;
                dirtyVectorPaths.Clear();
                dirtyVectorSeqs.Clear();
            }
            ClearWordEvidenceCacheLocked();
            if (!keepMmapVectorCache)
                hotCaches.ClearHydration();
            emptyExcerptVecCache = null;
        }
        evicted?.ReleaseMmap();
        evictedLex?.ReleaseMmap();
        if (gate.Wait(200))
        {
            try
            {
                if (connection != null && !disposed)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "PRAGMA shrink_memory;";
                    cmd.ExecuteNonQuery();
                }
            }
            catch { }
            finally { gate.Release(); }
        }
        if (!readOnlyMode)
        {
            int acquired = 0;
            try
            {
                while (acquired < readPoolSize && readGate.Wait(200))
                    acquired++;
                if (acquired == readPoolSize && !disposed)
                    ShrinkAllReadConnections();
            }
            catch { }
            finally
            {
                if (acquired > 0) readGate.Release(acquired);
            }
        }
        if (auxReadConnection != null && auxReadGate.Wait(200))
        {
            try
            {
                if (auxReadConnection != null && !disposed)
                {
                    using var cmd = auxReadConnection.CreateCommand();
                    cmd.CommandText = "PRAGMA shrink_memory;";
                    cmd.ExecuteNonQuery();
                }
            }
            catch { }
            finally { auxReadGate.Release(); }
        }
    }

    private static string ComputeUnitString(SourceAnchor? anchor, string kind, double? loc, double? locEnd)
    {
        if (anchor is not null)
        {
            var l = anchor.Location;
            return l.Type is "text" or "image"
                ? "file"
                : $"{l.Type}:{l.Page}:{l.Paragraph}:{l.Sheet}:{l.Range}:{l.Part}";
        }
        return kind is "name" or "chunk"
            ? "file"
            : $"{kind}:{loc}:{locEnd}";
    }

    private static string FormatVecFingerprint(string encoding, long epoch, long count, long maxId, long sumId) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{encoding}:{epoch}:{count}:{maxId}:{sumId}");

    private static long ReadVecEpoch(SqliteConnection db, SqliteTransaction tx)
    {
        string? raw = Scalar(db, tx, "SELECT value FROM meta WHERE key='vec_epoch'") as string;
        return long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long epoch)
            ? epoch
            : 0L;
    }

    private static long ReadLexEpoch(SqliteConnection db, SqliteTransaction tx)
    {
        string? raw = Scalar(db, tx, "SELECT value FROM meta WHERE key='lex_epoch'") as string;
        return long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long epoch)
            ? epoch
            : 0L;
    }

    private static bool TryParseVecFingerprintPrefix(string? fingerprint, out string encoding, out long epoch)
    {
        encoding = string.Empty;
        epoch = 0L;
        if (string.IsNullOrEmpty(fingerprint)) return false;
        int first = fingerprint.IndexOf(':');
        if (first < 0) return false;
        int second = fingerprint.IndexOf(':', first + 1);
        if (second <= first + 1) return false;
        encoding = fingerprint[..first];
        return long.TryParse(
            fingerprint.AsSpan(first + 1, second - first - 1),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out epoch);
    }

    private static bool TryParseVecFingerprint(string? fingerprint, out string encoding, out long epoch, out long count, out long maxId, out long sumId)
    {
        encoding = string.Empty;
        epoch = count = maxId = sumId = 0;
        if (string.IsNullOrEmpty(fingerprint)) return false;
        int c1 = fingerprint.IndexOf(':');
        if (c1 < 0) return false;
        int c2 = fingerprint.IndexOf(':', c1 + 1);
        int c3 = c2 > c1 ? fingerprint.IndexOf(':', c2 + 1) : -1;
        int c4 = c3 > c2 ? fingerprint.IndexOf(':', c3 + 1) : -1;
        if (c2 <= c1 + 1 || c3 <= c2 + 1 || c4 <= c3 + 1 || c4 + 1 >= fingerprint.Length)
            return false;
        encoding = fingerprint[..c1];
        var span = fingerprint.AsSpan();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.Integer;
        return long.TryParse(span.Slice(c1 + 1, c2 - c1 - 1), style, inv, out epoch)
            && long.TryParse(span.Slice(c2 + 1, c3 - c2 - 1), style, inv, out count)
            && long.TryParse(span.Slice(c3 + 1, c4 - c3 - 1), style, inv, out maxId)
            && long.TryParse(span.Slice(c4 + 1), style, inv, out sumId);
    }

    private bool TryResolveDeltaChainTail(string vecBinPath, out CompactVectorIndex.VecBinHeaderInfo baseHdr, out string? expectedChainFp)
    {
        baseHdr = default;
        expectedChainFp = null;
        if (!CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out baseHdr) || string.IsNullOrEmpty(baseHdr.ProfileId))
            return false;
        string deltaPath = vecBinPath + ".delta";
        try
        {
            var deltaInfo = new FileInfo(deltaPath);
            if (!deltaInfo.Exists || deltaInfo.Length == 0)
            {
                expectedChainFp = baseHdr.Fingerprint;
                return true;
            }
            var tailCache = Volatile.Read(ref cachedDeltaChainTail);
            if (tailCache is not null
                && string.Equals(tailCache.BaseFingerprint, baseHdr.Fingerprint, StringComparison.Ordinal)
                && tailCache.DeltaLength == deltaInfo.Length)
            {
                expectedChainFp = tailCache.TailFingerprint;
                return true;
            }
            if (CompactVectorIndex.TryInspectVecBinChain(vecBinPath, baseHdr.ProfileId, out var bFp, out var tFp, out _))
            {
                expectedChainFp = tFp;
                Volatile.Write(ref cachedDeltaChainTail, new DeltaChainTailCache(bFp, deltaInfo.Length, tFp));
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            expectedChainFp = null;
        }
        return false;
    }

    private static (string Encoding, long Epoch, long Count, long MaxId, long SumId) ReadVecFingerprintParts(SqliteConnection db, SqliteTransaction tx, bool? hasSegmentsVecIndex = null)
    {
        string encoding = Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string ?? "";
        long epoch = ReadVecEpoch(db, tx);
        bool useVecIdx = hasSegmentsVecIndex ?? (Convert.ToInt64(Scalar(db, tx, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_vec'")) == 1);
        string sql = useVecIdx
            ? "SELECT COUNT(*), COALESCE(MAX(id),0), COALESCE(SUM(id),0) FROM segments INDEXED BY ix_segments_vec WHERE vec IS NOT NULL"
            : "SELECT COUNT(*), COALESCE(MAX(id),0), COALESCE(SUM(id),0) FROM segments WHERE vec IS NOT NULL";
        using var cmd = Command(db, tx, sql);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (encoding, epoch, 0L, 0L, 0L);
        return (encoding, epoch, r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
    }

    private static string ReadVecFingerprint(SqliteConnection db, SqliteTransaction tx)
    {
        var (encoding, epoch, count, maxId, sumId) = ReadVecFingerprintParts(db, tx);
        return FormatVecFingerprint(encoding, epoch, count, maxId, sumId);
    }

    private static int ResolveVecBinStoredDimension(SqliteConnection db, SqliteTransaction tx)
    {
        var env = Environment.GetEnvironmentVariable("WINSIGHT_VECBIN_MRL");
        if (string.Equals(env, "256", StringComparison.Ordinal)) return CompactVectorIndex.MrlDimension;
        if (string.Equals(env, "768", StringComparison.Ordinal)) return CompactVectorIndex.Dimension;
        if (Scalar(db, tx, "SELECT value FROM meta WHERE key='embedding_info'") is string infoJson && !string.IsNullOrWhiteSpace(infoJson))
        {
            try
            {
                var info = JsonSerializer.Deserialize<EmbeddingInfo>(infoJson, MetadataJson);
                if (info is not null && string.Equals(info.Model, "onnx-community/embeddinggemma-2-ONNX", StringComparison.Ordinal))
                {
                    return CompactVectorIndex.MrlDimension;
                }
            }
            catch (JsonException) { }
        }
        return CompactVectorIndex.Dimension;
    }

    internal const int StreamingVecBinThreshold = 65_536;

    private static string ReadFilesFingerprint(SqliteConnection db, SqliteTransaction tx, bool hasCoveringIndexes)
    {
        string hint = hasCoveringIndexes ? " INDEXED BY ix_files_header" : "";
        using var cmd = Command(db, tx,
            $"SELECT COUNT(*), COALESCE(MAX(id),0), COALESCE(SUM(id),0), COALESCE(SUM(length(path)),0), COALESCE(SUM(CAST(mtime AS INTEGER)),0) FROM files{hint}");
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return "0:0:0:0:0";
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{r.GetInt64(0)}:{r.GetInt64(1)}:{r.GetInt64(2)}:{r.GetInt64(3)}:{r.GetInt64(4)}");
    }

    private static CompactVectorIndex? BuildCompactVectorIndex(
        SqliteConnection db,
        SqliteTransaction tx,
        CancellationToken ct,
        IReadOnlyCollection<string>? onlyPaths = null,
        string? vecBinPath = null,
        string? profileId = null,
        bool writable = false,
        bool allowLoadVecBin = true,
        bool forceStreaming = false,
        IReadOnlyDictionary<long, IndexedFile>? preloadedHeaders = null,
        Lazy<PathSearchIndex>? sharedPathIndex = null,
        bool? hasSegmentsVecIndex = null)
    {
        Dictionary<long, IndexedFile> headerDict;
        if (onlyPaths is null && preloadedHeaders is Dictionary<long, IndexedFile> readyDict)
        {
            headerDict = readyDict;
        }
        else if (onlyPaths is null && preloadedHeaders is not null)
        {
            headerDict = new Dictionary<long, IndexedFile>(preloadedHeaders);
        }
        else
        {
            var headerList = ReadHeaders(db, tx, ct, includeInfo: false, paths: onlyPaths);
            headerDict = new Dictionary<long, IndexedFile>(headerList.Count);
            foreach (var h in headerList) headerDict[h.Id] = h;
        }
        string? vecFingerprint = null;
        long expectedVecCount = -1;
        if (onlyPaths is null && !string.IsNullOrEmpty(vecBinPath) && !string.IsNullOrEmpty(profileId))
        {
            var fpParts = ReadVecFingerprintParts(db, tx, hasSegmentsVecIndex);
            expectedVecCount = fpParts.Count;
            vecFingerprint = FormatVecFingerprint(fpParts.Encoding, fpParts.Epoch, fpParts.Count, fpParts.MaxId, fpParts.SumId);
            if (allowLoadVecBin && CompactVectorIndex.TryLoadVecBinWithDelta(vecBinPath, headerDict, vecFingerprint, profileId, out var mmapped, out _) && mmapped is not null)
            {
                if (sharedPathIndex is not null && ReferenceEquals(mmapped.Files, headerDict))
                    mmapped.SetSharedPathIndex(sharedPathIndex);
                return mmapped;
            }
            if (expectedVecCount == 0)
                return new CompactVectorIndex(headerDict);
        }

        bool requiresStreaming = onlyPaths is null && vecFingerprint is not null && expectedVecCount > 0 && expectedVecCount <= int.MaxValue
            && (forceStreaming || expectedVecCount >= StreamingVecBinThreshold);
        if (requiresStreaming)
        {
            if (writable)
            {
                int storedDim = ResolveVecBinStoredDimension(db, tx);
                if (TryStreamBuildAndSaveVecBin(db, tx, ct, vecBinPath!, vecFingerprint!, profileId!, storedDim, (int)expectedVecCount)
                    && CompactVectorIndex.TryLoadVecBin(vecBinPath!, headerDict, vecFingerprint!, profileId!, out var streamedLoaded)
                    && streamedLoaded is not null)
                {
                    return streamedLoaded;
                }
                OnWarning?.Invoke($"Skipped in-memory vector fallback after streaming .vecbin build failed (vectors={expectedVecCount}).", null);
            }
            else
            {
                OnWarning?.Invoke($"Skipped in-memory vector fallback on read-only store for large index (vectors={expectedVecCount}).", null);
            }
            return null;
        }

        var index = new CompactVectorIndex(headerDict);
        AppendCompactVectors(db, tx, index, ct, onlyPaths);
        int fallbackDim = ResolveVecBinStoredDimension(db, tx);
        if (writable && vecFingerprint is not null && index.Count > 0
            && CompactVectorIndex.TrySaveVecBin(vecBinPath!, index, vecFingerprint, profileId!, fallbackDim)
            && CompactVectorIndex.TryLoadVecBin(vecBinPath!, headerDict, vecFingerprint, profileId!, out var reloaded)
            && reloaded is not null)
        {
            return reloaded;
        }
        return index;
    }

    private static bool TryStreamBuildAndSaveVecBin(
        SqliteConnection db,
        SqliteTransaction tx,
        CancellationToken ct,
        string vecBinPath,
        string vecFingerprint,
        string profileId,
        int storedDim,
        int expectedCount,
        bool useSq4 = false)
    {
        if (!TryStreamStageVecBin(db, tx, ct, vecBinPath, vecFingerprint, profileId, storedDim, expectedCount, out var stagedPath, forceV4: false, useSq4: useSq4)
            || stagedPath is null)
        {
            return false;
        }
        string? tmpPath = stagedPath;
        try
        {
            int[] retryDelaysMs = [50, 100, 200];
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Move(stagedPath, vecBinPath, overwrite: true);
                    tmpPath = null;
                    try { if (File.Exists(vecBinPath + ".delta")) File.Delete(vecBinPath + ".delta"); } catch { }
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= retryDelaysMs.Length)
                        return false;
                }
                Thread.Sleep(retryDelaysMs[attempt]);
            }
        }
        finally
        {
            if (tmpPath is not null)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static bool TryStreamStageVecBin(
        SqliteConnection db,
        SqliteTransaction tx,
        CancellationToken ct,
        string vecBinPath,
        string vecFingerprint,
        string profileId,
        int storedDim,
        int expectedCount,
        out string? stagedPath,
        bool forceV4 = false,
        bool useSq4 = false,
        bool useSq4Group32 = false)
    {
        stagedPath = null;
        bool effectiveSq4 = useSq4 || (!forceV4 && !useSq4Group32 && expectedCount >= CompactVectorIndex.IvfVectorThreshold);
        bool effectiveSq4G32 = useSq4Group32;
        if (!CompactVectorIndex.StreamingVecBinWriter.TryCreate(vecBinPath, expectedCount, storedDim, vecFingerprint, profileId, out var writer, forceV4, useSq4: effectiveSq4 && !effectiveSq4G32, useSq4Group32: effectiveSq4G32)
            || writer is null)
        {
            return false;
        }
        using (writer)
        {
            var vecFiles = new HashSet<long>();
            float[] scratch = new float[CompactVectorIndex.Dimension];
            sbyte[] quantized = new sbyte[CompactVectorIndex.Dimension];
            using (var cmd = Command(db, tx, "SELECT id, file, kind, modality, loc, loc_end, vec FROM segments WHERE vec IS NOT NULL ORDER BY id"))
            using (var rows = cmd.ExecuteReader())
            {
                while (rows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    long segId = rows.GetInt64(0);
                    long fileId = rows.GetInt64(1);
                    string kind = rows.GetString(2);
                    string modality = rows.GetString(3);
                    double? loc = Number(rows, 4);
                    double? locEnd = Number(rows, 5);
                    byte[] blob = (byte[])rows.GetValue(6);
                    CompactVectorIndex.QuantizeFromBlob(blob, scratch, quantized, out float scale);
                    string fallbackChannel = modality == "image" ? "page-visual" : modality;
                    ulong fallbackUnitHash = kind is "name" or "chunk"
                        ? FileUnitHash
                        : CompactVectorIndex.ComputeUnitHash($"{kind}:{loc}:{locEnd}");
                    byte channelId = writer.InternChannel(fallbackChannel);
                    writer.Add(segId, fileId, fallbackUnitHash, channelId, quantized, scale);
                    vecFiles.Add(fileId);
                }
            }

            if (vecFiles.Count > 0)
            {
                bool patched = writer.TryPatchAnchors(tryPatch =>
                {
                    var handledFiles = new HashSet<long>();
                    if (HasTable(db, tx, "file_anchors"))
                    {
                        using var faCmd = Command(db, tx, "SELECT fa.file_id, fa.anchors_json FROM file_anchors fa");
                        using var faRows = faCmd.ExecuteReader();
                        while (faRows.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            long fileId = faRows.GetInt64(0);
                            if (!vecFiles.Contains(fileId)) continue;
                            handledFiles.Add(fileId);
                            string anchorsJson = Text(faRows, 1) ?? string.Empty;
                            if (!TryVisitAnchorUnitsFast(anchorsJson, (sid, uh, ch) => tryPatch(sid, uh, ch), wrappedInEnvelope: false))
                            {
                                foreach (var kv in ReadAnchorUnitsOnly(anchorsJson, wrappedInEnvelope: false))
                                    tryPatch(kv.Key, kv.Value.UnitHash, kv.Value.Channel);
                            }
                        }
                    }

                    if (handledFiles.Count < vecFiles.Count)
                    {
                        using var infoCmd = Command(db, tx, "SELECT id, info FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0");
                        using var infoRows = infoCmd.ExecuteReader();
                        while (infoRows.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            long fileId = infoRows.GetInt64(0);
                            if (!vecFiles.Contains(fileId) || handledFiles.Contains(fileId)) continue;
                            string info = infoRows.GetString(1);
                            if (!TryVisitAnchorUnitsFast(info, (sid, uh, ch) => tryPatch(sid, uh, ch), wrappedInEnvelope: true))
                            {
                                foreach (var kv in ReadAnchorUnitsOnly(info))
                                    tryPatch(kv.Key, kv.Value.UnitHash, kv.Value.Channel);
                            }
                        }
                    }
                });
                if (!patched) return false;
            }

            return writer.TryFinalizeToTemp(ct, out stagedPath);
        }
    }

    private static bool TryParsePositiveInt64Utf8(ReadOnlySpan<byte> utf8, out long value)
    {
        value = 0;
        if (utf8.IsEmpty) return false;
        foreach (byte b in utf8)
        {
            uint d = (uint)(b - (byte)'0');
            if (d > 9 || value > (long.MaxValue - d) / 10) { value = 0; return false; }
            value = value * 10 + d;
        }
        return value > 0;
    }

    private static string ReadChannelString(ref Utf8JsonReader reader)
    {
        if (reader.ValueTextEquals("body"u8)) return "body";
        if (reader.ValueTextEquals("table"u8)) return "table";
        if (reader.ValueTextEquals("notes"u8)) return "notes";
        if (reader.ValueTextEquals("ocr"u8)) return "ocr";
        if (reader.ValueTextEquals("page-visual"u8)) return "page-visual";
        if (reader.ValueTextEquals("metadata"u8)) return "metadata";
        return reader.GetString()!;
    }

    private static string ReadLocTypeString(ref Utf8JsonReader reader)
    {
        if (reader.ValueTextEquals("text"u8)) return "text";
        if (reader.ValueTextEquals("image"u8)) return "image";
        if (reader.ValueTextEquals("paragraph"u8)) return "paragraph";
        if (reader.ValueTextEquals("pdf-page"u8)) return "pdf-page";
        if (reader.ValueTextEquals("slide"u8)) return "slide";
        if (reader.ValueTextEquals("sheet"u8)) return "sheet";
        return reader.GetString() ?? "";
    }

    private static bool TryParseAnchorUnitFromReader(ref Utf8JsonReader reader, out string channel, out ulong unitHash)
    {
        channel = "body";
        unitHash = 0;
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        bool hasLocation = false;
        string type = "";
        int? page = null, para = null;
        string? sheet = null, range = null, part = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) return false;
            bool isChannel = reader.ValueTextEquals("Channel"u8) || reader.ValueTextEquals("channel"u8);
            bool isLocation = !isChannel && (reader.ValueTextEquals("Location"u8) || reader.ValueTextEquals("location"u8));
            if (!reader.Read()) return false;
            if (isChannel)
            {
                if (reader.TokenType == JsonTokenType.String)
                    channel = ReadChannelString(ref reader);
                else
                    reader.Skip();
            }
            else if (isLocation && reader.TokenType == JsonTokenType.StartObject)
            {
                hasLocation = true;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) return false;
                    int fieldKind =
                        reader.ValueTextEquals("Type"u8) || reader.ValueTextEquals("type"u8) ? 1 :
                        reader.ValueTextEquals("Page"u8) || reader.ValueTextEquals("page"u8) ? 2 :
                        reader.ValueTextEquals("Paragraph"u8) || reader.ValueTextEquals("paragraph"u8) ? 3 :
                        reader.ValueTextEquals("Sheet"u8) || reader.ValueTextEquals("sheet"u8) ? 4 :
                        reader.ValueTextEquals("Range"u8) || reader.ValueTextEquals("range"u8) ? 5 :
                        reader.ValueTextEquals("Part"u8) || reader.ValueTextEquals("part"u8) ? 6 : 0;
                    if (!reader.Read()) return false;
                    switch (fieldKind)
                    {
                        case 1 when reader.TokenType == JsonTokenType.String:
                            type = ReadLocTypeString(ref reader);
                            break;
                        case 2 when reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int pv):
                            page = pv;
                            break;
                        case 3 when reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int prv):
                            para = prv;
                            break;
                        case 4 when reader.TokenType == JsonTokenType.String:
                            sheet = reader.GetString();
                            break;
                        case 5 when reader.TokenType == JsonTokenType.String:
                            range = reader.GetString();
                            break;
                        case 6 when reader.TokenType == JsonTokenType.String:
                            part = reader.GetString();
                            break;
                        default:
                            reader.Skip();
                            break;
                    }
                }
                if (reader.TokenType != JsonTokenType.EndObject) return false;
            }
            else
            {
                reader.Skip();
            }
        }
        if (reader.TokenType != JsonTokenType.EndObject) return false;
        if (!hasLocation || type is "text" or "image")
        {
            unitHash = FileUnitHash;
        }
        else
        {
            Span<char> buf = stackalloc char[128];
            unitHash = buf.TryWrite(System.Globalization.CultureInfo.InvariantCulture, $"{type}:{page}:{para}:{sheet}:{range}:{part}", out int written)
                ? CompactVectorIndex.ComputeUnitHash(buf[..written])
                : CompactVectorIndex.ComputeUnitHash($"{type}:{page}:{para}:{sheet}:{range}:{part}");
        }
        return true;
    }

    private static bool TryApplyAnchorUnitsFast(string json, CompactVectorIndex index, Dictionary<long, int> segToGlobal, bool wrappedInEnvelope = true) =>
        TryVisitAnchorUnitsFast(json, (segId, unitHash, channel) =>
        {
            if (segToGlobal.TryGetValue(segId, out int globalIdx))
                index.UpdateAnchorMeta(globalIdx, unitHash, index.InternChannel(channel));
        }, segFilter: segToGlobal.ContainsKey, wrappedInEnvelope: wrappedInEnvelope);

    private static bool TryVisitAnchorUnitsFast(string json, Action<long, ulong, string> onAnchor, Predicate<long>? segFilter = null, bool wrappedInEnvelope = true)
    {
        int byteCount = json.Length <= 32768 ? Encoding.UTF8.GetMaxByteCount(json.Length) : Encoding.UTF8.GetByteCount(json);
        byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int written = Encoding.UTF8.GetBytes(json, rented);
            var reader = new Utf8JsonReader(rented.AsSpan(0, written));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            List<(long SegId, ulong UnitHash, string Channel)>? pendingUpdates = null;
            void ReadMap(ref Utf8JsonReader r)
            {
                while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                {
                    if (r.TokenType != JsonTokenType.PropertyName || r.ValueIsEscaped)
                        throw new JsonException();
                    bool validId = TryParsePositiveInt64Utf8(r.ValueSpan, out long segId);
                    if (!r.Read()) throw new JsonException();
                    if (validId && r.TokenType == JsonTokenType.StartObject && (segFilter is null || segFilter(segId)))
                    {
                        if (!TryParseAnchorUnitFromReader(ref r, out string channel, out ulong unitHash))
                            throw new JsonException();
                        pendingUpdates ??= new List<(long, ulong, string)>();
                        pendingUpdates.Add((segId, unitHash, channel));
                    }
                    else
                    {
                        r.Skip();
                    }
                }
                if (r.TokenType != JsonTokenType.EndObject) throw new JsonException();
            }

            if (!wrappedInEnvelope)
            {
                ReadMap(ref reader);
            }
            else
            {
                bool sawAnchors = false;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) return false;
                    if (reader.ValueTextEquals("_sourceAnchorsV1"u8))
                    {
                        if (sawAnchors) return false;
                        sawAnchors = true;
                        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
                        ReadMap(ref reader);
                    }
                    else
                    {
                        if (!reader.Read()) return false;
                        reader.Skip();
                    }
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return false;
            if (pendingUpdates is not null)
            {
                foreach (var u in pendingUpdates)
                    onAnchor(u.SegId, u.UnitHash, u.Channel);
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static Dictionary<long, (string Channel, ulong UnitHash)> ReadAnchorUnitsOnly(string json, bool wrappedInEnvelope = true)
    {
        var map = new Dictionary<long, (string Channel, ulong UnitHash)>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
        JsonElement anchors;
        if (wrappedInEnvelope)
        {
            if (!doc.RootElement.TryGetProperty("_sourceAnchorsV1", out anchors) || anchors.ValueKind != JsonValueKind.Object) return map;
        }
        else
        {
            anchors = doc.RootElement;
        }
        foreach (var prop in anchors.EnumerateObject())
        {
            if (!long.TryParse(prop.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long segId) || segId <= 0)
                continue;
            var el = prop.Value;
            if (el.ValueKind != JsonValueKind.Object) continue;
            string channel = Prop(el, "Channel", "channel", out var chEl) && chEl.ValueKind == JsonValueKind.String ? chEl.GetString()! : "body";
            ulong unitHash;
            if (Prop(el, "Location", "location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                string type = Prop(locEl, "Type", "type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString()! : "";
                if (type is "text" or "image")
                {
                    unitHash = CompactVectorIndex.ComputeUnitHash("file");
                }
                else
                {
                    int? page = Prop(locEl, "Page", "page", out var pEl) && pEl.ValueKind == JsonValueKind.Number && pEl.TryGetInt32(out var pv) ? pv : null;
                    int? para = Prop(locEl, "Paragraph", "paragraph", out var prEl) && prEl.ValueKind == JsonValueKind.Number && prEl.TryGetInt32(out var prv) ? prv : null;
                    string? sheet = Prop(locEl, "Sheet", "sheet", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
                    string? range = Prop(locEl, "Range", "range", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
                    string? part = Prop(locEl, "Part", "part", out var ptEl) && ptEl.ValueKind == JsonValueKind.String ? ptEl.GetString() : null;
                    unitHash = CompactVectorIndex.ComputeUnitHash($"{type}:{page}:{para}:{sheet}:{range}:{part}");
                }
            }
            else
            {
                unitHash = CompactVectorIndex.ComputeUnitHash("file");
            }
            map[segId] = (channel, unitHash);
        }
        return map;
    }

    private static void AppendCompactVectors(SqliteConnection db, SqliteTransaction tx, CompactVectorIndex index, CancellationToken ct, IReadOnlyCollection<string>? paths = null)
    {
        string? pathsJson = paths == null ? null : JsonSerializer.Serialize(paths);
        string sql = paths is null
            ? "SELECT id, file, kind, modality, loc, loc_end, vec FROM segments WHERE vec IS NOT NULL"
            : "SELECT s.id, s.file, s.kind, s.modality, s.loc, s.loc_end, s.vec FROM segments s JOIN files f ON f.id = s.file WHERE s.vec IS NOT NULL AND f.path IN (SELECT value FROM json_each($paths))";
        var segToGlobal = new Dictionary<long, int>();
        var vecFiles = new HashSet<long>();
        using (var cmd = Command(db, tx, sql, ("$paths", pathsJson)))
        using (var rows = cmd.ExecuteReader())
        {
            float[] scratch = new float[CompactVectorIndex.Dimension];
            sbyte[] quantized = new sbyte[CompactVectorIndex.Dimension];
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long segId = rows.GetInt64(0);
                long fileId = rows.GetInt64(1);
                string kind = rows.GetString(2);
                string modality = rows.GetString(3);
                double? loc = Number(rows, 4);
                double? locEnd = Number(rows, 5);
                byte[] blob = (byte[])rows.GetValue(6);
                CompactVectorIndex.QuantizeFromBlob(blob, scratch, quantized, out float scale);
                string fallbackChannel = modality == "image" ? "page-visual" : modality;
                ulong fallbackUnitHash = kind is "name" or "chunk"
                    ? FileUnitHash
                    : CompactVectorIndex.ComputeUnitHash($"{kind}:{loc}:{locEnd}");
                byte channelId = index.InternChannel(fallbackChannel);
                int globalIdx = index.Count;
                index.Add(segId, fileId, fallbackUnitHash, channelId, quantized, scale);
                segToGlobal[segId] = globalIdx;
                vecFiles.Add(fileId);
            }
        }
        if (segToGlobal.Count == 0) return;

        var handledFiles = new HashSet<long>();
        if (HasTable(db, tx, "file_anchors"))
        {
            string anchorSql = paths is null
                ? "SELECT fa.file_id, fa.anchors_json FROM file_anchors fa WHERE fa.file_id IN (SELECT DISTINCT file FROM segments WHERE vec IS NOT NULL)"
                : "SELECT fa.file_id, fa.anchors_json FROM file_anchors fa JOIN files f ON f.id = fa.file_id WHERE f.path IN (SELECT value FROM json_each($paths))";
            using var faCmd = Command(db, tx, anchorSql, ("$paths", pathsJson));
            using var faRows = faCmd.ExecuteReader();
            while (faRows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long fileId = faRows.GetInt64(0);
                if (!vecFiles.Contains(fileId)) continue;
                handledFiles.Add(fileId);
                string anchorsJson = Text(faRows, 1) ?? string.Empty;
                if (!TryApplyAnchorUnitsFast(anchorsJson, index, segToGlobal, wrappedInEnvelope: false))
                {
                    foreach (var kv in ReadAnchorUnitsOnly(anchorsJson, wrappedInEnvelope: false))
                    {
                        if (segToGlobal.TryGetValue(kv.Key, out int globalIdx))
                            index.UpdateAnchorMeta(globalIdx, kv.Value.UnitHash, index.InternChannel(kv.Value.Channel));
                    }
                }
            }
        }
        if (handledFiles.Count == vecFiles.Count) return;

        string infoSql = paths is null
            ? "SELECT id, info FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 AND id IN (SELECT DISTINCT file FROM segments WHERE vec IS NOT NULL)"
            : "SELECT id, info FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 AND path IN (SELECT value FROM json_each($paths))";
        using var infoCmd = Command(db, tx, infoSql, ("$paths", pathsJson));
        using var infoRows = infoCmd.ExecuteReader();
        while (infoRows.Read())
        {
            ct.ThrowIfCancellationRequested();
            long fileId = infoRows.GetInt64(0);
            if (!vecFiles.Contains(fileId) || handledFiles.Contains(fileId)) continue;
            string info = infoRows.GetString(1);
            if (!TryApplyAnchorUnitsFast(info, index, segToGlobal))
            {
                foreach (var kv in ReadAnchorUnitsOnly(info))
                {
                    if (segToGlobal.TryGetValue(kv.Key, out int globalIdx))
                        index.UpdateAnchorMeta(globalIdx, kv.Value.UnitHash, index.InternChannel(kv.Value.Channel));
                }
            }
        }
    }

    private static CompactVectorIndex? PatchCompactVectorIndex(SqliteConnection db, SqliteTransaction tx, CompactVectorIndex cached, IReadOnlyCollection<string> dirty, CancellationToken ct)
    {
        if (dirty.Count == 0) return cached;
        var working = cached.CloneForMutation();
        try
        {
            working.MarkFilesRemoved(dirty);
            var refreshedHeaders = ReadHeaders(db, tx, ct, includeInfo: false, paths: dirty);
            foreach (var h in refreshedHeaders) working.UpsertHeader(h);
            if (refreshedHeaders.Count > 0)
                AppendCompactVectors(db, tx, working, ct, dirty);
            if (working.NeedsFullRebuild)
            {
                working.ReleaseMmap();
                return null;
            }
            if (!working.NeedsCompaction) return working;
            var compacted = working.Compact();
            working.ReleaseMmap();
            return compacted;
        }
        catch
        {
            working.ReleaseMmap();
            throw;
        }
    }

    private bool IsVectorSeqUnchanged(long seqBefore)
    {
        lock (vectorCacheSync)
        {
            return inflightVectorWrites == 0 && vectorWriteSeq == seqBefore && vectorCache is not null;
        }
    }

    private bool IsHeaderSeqUnchanged(long headerSeqBefore)
    {
        lock (vectorCacheSync)
        {
            return inflightVectorWrites == 0 && headerWriteSeq == headerSeqBefore && headerCache is not null && dirtyHeaderPaths.Count == 0;
        }
    }

    private static (long ReadVersion, long ConnVersion, long LexicalSeq, string Query, string? Kind, string? Root, int WordLimit, bool NeedsSourceAnchors, Func<string, bool>? Authorize, IReadOnlyList<WordEvidence> Matches, string? FilterSignature) ToLegacyWordTuple(WordEvidenceCacheEntry entry) =>
        (entry.ReadVersion, entry.ConnVersion, entry.LexicalSeq, entry.Key.Query, entry.Key.Kind, entry.Key.Root, entry.Key.WordLimit, entry.Key.NeedsSourceAnchors, entry.Key.Authorize, entry.Matches, entry.Key.FilterSignature);

    internal void ClearPerQueryCachesForBenchmark()
    {
        lock (vectorCacheSync)
        {
            ClearWordEvidenceCacheLocked();
        }
    }

    internal Task<long> ExecuteScalarOnReaderForTestAsync(string sql, CancellationToken ct) =>
        RunReadAsync(() => ReadOnReader(ct, (db, tx) => Convert.ToInt64(Scalar(db, tx, sql) ?? 0L)), ct);

    private void ClearWordEvidenceCacheLocked()
    {
        wordEvidenceLru.Clear();
        wordEvidenceByKey.Clear();
        lastWordEvidence = null;
        hotCaches.ClearAll();
    }

    private WordEvidenceCacheEntry? TryGetWordEvidenceLocked(WordEvidenceCacheKey key)
    {
        if (!wordEvidenceByKey.TryGetValue(key, out var node))
            return null;
        if (!ReferenceEquals(node, wordEvidenceLru.First))
        {
            wordEvidenceLru.Remove(node);
            wordEvidenceLru.AddFirst(node);
        }
        lastWordEvidence = ToLegacyWordTuple(node.Value);
        return node.Value;
    }

    private void PutWordEvidenceLocked(WordEvidenceCacheEntry entry)
    {
        if (wordEvidenceByKey.TryGetValue(entry.Key, out var existing))
        {
            wordEvidenceLru.Remove(existing);
            wordEvidenceByKey.Remove(entry.Key);
        }
        else if (wordEvidenceLru.Count >= WordEvidenceLruCapacity && wordEvidenceLru.Last is { } tail)
        {
            wordEvidenceLru.RemoveLast();
            wordEvidenceByKey.Remove(tail.Value.Key);
        }
        var node = wordEvidenceLru.AddFirst(entry);
        wordEvidenceByKey[entry.Key] = node;
        lastWordEvidence = ToLegacyWordTuple(entry);
    }

    private bool IsLexicalSeqUnchanged(long lexSeqBefore)
    {
        lock (vectorCacheSync)
        {
            return lexicalWriteSeq == lexSeqBefore && wordEvidenceLru.Count > 0;
        }
    }

    private bool IsCacheVersionValid(long cachedReadVer, long cachedConnVer, long currentReadVer, long currentBeforeVer, long currentConnVer, bool seqUnchanged) =>
        readOnlyMode
            ? currentBeforeVer == currentReadVer && cachedReadVer == currentReadVer
            : currentConnVer >= 0 && cachedConnVer >= 0 && currentConnVer == cachedConnVer && seqUnchanged;

    private void SyncHydrationVersion(long readerDataVer, long connDataVer)
    {
        long key = readOnlyMode ? readerDataVer : connDataVer;
        if (key >= 0)
            hotCaches.EnsureHydrationVersion(key, Volatile.Read(ref externalHydrationGen), Volatile.Read(ref lexicalWriteSeq));
        else
            hotCaches.ClearHydration();
    }

    private long TryGetConnDataVersion()
    {
        if (readOnlyMode || Volatile.Read(ref connection) is null) return -1;
        if (!gate.Wait(0))
            return Volatile.Read(ref inLocalWriteTx) != 0 ? Volatile.Read(ref lastObservedConnDataVersion) : -2;
        try
        {
            var conn = Volatile.Read(ref connection);
            if (disposed || conn is null) return -1;
            long v = Convert.ToInt64(Scalar(conn, null, "PRAGMA data_version"));
            Volatile.Write(ref lastObservedConnDataVersion, v);
            return v;
        }
        catch { return -2; }
        finally { gate.Release(); }
    }

    internal bool HasWarmVectorsForProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        lock (vectorCacheSync)
        {
            return inflightVectorWrites == 0
                && vectorCache is { Index.Count: > 0 }
                && string.Equals(cachedVectorProfileId, profileId, StringComparison.Ordinal);
        }
    }

    internal bool CanStartEarlyEmbedForProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        lock (vectorCacheSync)
        {
            if (inflightVectorWrites != 0) return false;
            if (vectorCache is { Index.Count: > 0 }
                && string.Equals(cachedVectorProfileId, profileId, StringComparison.Ordinal))
                return true;
            return lastKnownHasVectors
                && string.Equals(lastKnownVectorProfileId, profileId, StringComparison.Ordinal);
        }
    }

    internal Task<bool> WarmSearchCachesIfReadyAsync(CancellationToken ct = default) => RunReadAsync(() => ReadOnReader(ct, (db, tx) =>
    {
        CompactVectorIndex? existingVec = null;
        bool hasWarmHeaders = false;
        long seqBefore;
        long headerSeqBefore;
        bool writeInFlightAtStart;
        lock (vectorCacheSync)
        {
            seqBefore = vectorWriteSeq;
            headerSeqBefore = headerWriteSeq;
            writeInFlightAtStart = inflightVectorWrites > 0;
            existingVec = vectorCache?.Index;
            hasWarmHeaders = headerCache is not null && dirtyHeaderPaths.Count == 0;
        }
        if (writeInFlightAtStart) return false;
        if (existingVec is not null)
        {
            _ = existingVec.GetLazyPathIndex().Value;
            if (lexBinCache is null) { using var _ = TryPinLexBin(out var _); }
            return existingVec.Files.Count > 0;
        }

        long connVersionBefore = TryGetConnDataVersion();
        long before = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
        var profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
        long version = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
        long connVersionAtPin = TryGetConnDataVersion();
        long pinnedConnVersion = connVersionBefore >= 0 && connVersionAtPin == connVersionBefore ? connVersionBefore : -1;
        SyncHydrationVersion(version, pinnedConnVersion);

        var schemaFlags = GetSchemaFlags(db, tx, version, pinnedConnVersion, seqBefore, seqBefore);
        string? pathBinPath = string.IsNullOrEmpty(DatabasePath) ? null : DatabasePath + ".pathbin";
        string? filesFp = pathBinPath is not null ? ReadFilesFingerprint(db, tx, schemaFlags.HasCoveringIndexes) : null;
        Dictionary<long, IndexedFile>? headerDict = null;
        PathSearchIndex? loadedPathIndex = null;
        if (pathBinPath is not null && filesFp is not null
            && PathSearchIndex.TryLoadPathBin(pathBinPath, filesFp, out var pbHeaders, out var pbIndex)
            && pbHeaders is not null && pbIndex is not null)
        {
            headerDict = pbHeaders;
            loadedPathIndex = pbIndex;
        }
        else
        {
            var headerList = ReadHeaders(db, tx, ct, includeInfo: false);
            if (headerList.Count == 0) return false;
            headerDict = new Dictionary<long, IndexedFile>(headerList.Count);
            foreach (var h in headerList) headerDict[h.Id] = h;
            loadedPathIndex = PathSearchIndex.Build(headerDict);
            if (writable && pathBinPath is not null && filesFp is not null)
                loadedPathIndex.TrySavePathBin(pathBinPath, filesFp);
        }
        if (headerDict.Count == 0) return false;
        var sharedLazyPath = new Lazy<PathSearchIndex>(() => loadedPathIndex, LazyThreadSafetyMode.ExecutionAndPublication);
        using (var warmupLexLease = TryPinLexBin(out _)) { }

        string? vecBinPath = string.IsNullOrEmpty(DatabasePath) ? null : DatabasePath + ".vecbin";
        if (!string.IsNullOrWhiteSpace(profile) && vecBinPath is not null && File.Exists(vecBinPath))
        {
            var fpParts = ReadVecFingerprintParts(db, tx, schemaFlags.HasSegmentsVecIndex);
            var vecFingerprint = FormatVecFingerprint(fpParts.Encoding, fpParts.Epoch, fpParts.Count, fpParts.MaxId, fpParts.SumId);
            if (fpParts.Count > 0
                && CompactVectorIndex.TryLoadVecBinWithDelta(vecBinPath, headerDict, vecFingerprint, profile, out var mmapped, out _)
                && mmapped is not null)
            {
                mmapped.SetSharedPathIndex(sharedLazyPath);
                _ = mmapped.GetLazyPathIndex().Value;
                mmapped.MmapStore?.GetOrBuildCalibrationSamples();
                bool published = false;
                CompactVectorIndex? replacedMmap = null;
                lock (vectorCacheSync)
                {
                    if (inflightVectorWrites == 0 && vectorWriteSeq == seqBefore)
                    {
                        if (vectorCache is { } prev && !ReferenceEquals(prev.Index, mmapped))
                            replacedMmap = prev.Index;
                        vectorCache = (version, pinnedConnVersion, mmapped);
                        if (headerCache is null && headerWriteSeq == headerSeqBefore)
                        {
                            headerCache = (version, pinnedConnVersion, headerSeqBefore, headerDict, sharedLazyPath);
                            dirtyHeaderPaths.Clear();
                        }
                        cachedVectorProfileId = profile;
                        lastKnownVectorProfileId = profile;
                        lastKnownHasVectors = mmapped.Count > 0;
                        vectorCacheSeq = seqBefore;
                        dirtyVectorPaths.Clear();
                        dirtyVectorSeqs.Clear();
                        published = true;
                    }
                }
                replacedMmap?.ReleaseMmap();
                if (!published) mmapped.ReleaseMmap();
                return published;
            }
        }

        if (!hasWarmHeaders && before == version)
        {
            lock (vectorCacheSync)
            {
                if (inflightVectorWrites == 0 && headerWriteSeq == headerSeqBefore && (headerCache is null || dirtyHeaderPaths.Count > 0))
                {
                    headerCache = (version, pinnedConnVersion, headerSeqBefore, headerDict, sharedLazyPath);
                    dirtyHeaderPaths.Clear();
                    return true;
                }
            }
        }
        return false;
    }), ct);

    internal (long LexicalSeq, IReadOnlyDictionary<long, IndexedFile>? Headers) PeekReadCacheTokens()
    {
        lock (vectorCacheSync)
            return (lexicalWriteSeq, headerCache?.Headers);
    }

    internal bool TryPeekWarmVectorSnapshot(
        out CompactVectorIndex? vectors,
        out IReadOnlyDictionary<long, IndexedFile>? headers,
        out string? profile,
        out Lazy<PathSearchIndex>? pathIndex,
        out CompactVectorIndex.MmapLease? lease)
    {
        vectors = null;
        headers = null;
        profile = null;
        pathIndex = null;
        lease = null;
        lock (vectorCacheSync)
        {
            if (inflightVectorWrites == 0
                && dirtyVectorPaths.Count == 0
                && dirtyHeaderPaths.Count == 0
                && vectorCache is { } vc
                && headerCache is { } hc
                && !string.IsNullOrWhiteSpace(cachedVectorProfileId)
                && vc.Index.TryPinMmap(out var pinned))
            {
                vectors = vc.Index;
                headers = hc.Headers;
                profile = cachedVectorProfileId;
                pathIndex = hc.PathIndex;
                lease = pinned;
                return true;
            }
        }
        return false;
    }

    internal Task<CompactSearchSnapshot> ReadCompactSearchSnapshotAsync(string query, string? kind, string? root, bool vectors, bool words, int limit, CancellationToken ct,
        Func<string, bool>? authorize = null, Func<string, string?, long, bool>? matchesSource = null,
        bool allHeaders = false, bool includeHeaderInfo = false, bool needsSourceAnchors = true, string? filterSignature = null,
        double minCoverage = 0.0) => RunReadAsync(() => ReadOnReader(ct, (db, tx) =>
    {
        // Capture cache & write-sequence state BEFORE opening the WAL read snapshot on the first SQL query,
        // guaranteeing the SQLite snapshot is at least as new as seqBefore.
        (long ReadVersion, long ConnVersion, CompactVectorIndex Index)? cachedSnapshot = null;
        CompactVectorIndex.MmapLease? cachedSnapshotLease = null;
        (long ReadVersion, long ConnVersion, long VectorSeq, IReadOnlyDictionary<long, IndexedFile> Headers, Lazy<PathSearchIndex> PathIndex)? cachedHeaders = null;
        WordEvidenceCacheEntry? cachedWord = null;
        int wordLimit = matchesSource is null && !needsSourceAnchors
            ? Math.Clamp(limit + Math.Min(limit / 2, 24), 80, 2000)
            : Math.Clamp(limit * 2, 80, 2000);
        int minCoverageBps = (int)Math.Round(Math.Clamp(minCoverage, 0.0, 1.0) * 10000.0);
        bool canCacheWords = matchesSource is null || filterSignature is not null;
        WordEvidenceCacheKey wordCacheKey = words && canCacheWords
            ? new WordEvidenceCacheKey(query, kind, root, wordLimit, needsSourceAnchors, authorize, filterSignature, minCoverageBps)
            : default;
        string[] dirtySnapshot = [];
        string[] dirtyHeaderSnapshot = [];
        long seqBefore = 0;
        long headerSeqBefore = 0;
        long lexSeqBefore = 0;
        int dirtyCountSnapshot = 0;
        bool writeInFlightAtStart;
        lock (vectorCacheSync)
        {
            if (inflightVectorWrites > 0)
            {
                long deadline = Environment.TickCount64 + 50;
                while (inflightVectorWrites > 0 && Environment.TickCount64 < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    Monitor.Wait(vectorCacheSync, 10);
                }
            }
            seqBefore = vectorWriteSeq;
            headerSeqBefore = headerWriteSeq;
            lexSeqBefore = lexicalWriteSeq;
            writeInFlightAtStart = inflightVectorWrites > 0;
            if (!writeInFlightAtStart)
            {
                if (vectorCache is { } snap && snap.Index.TryPinMmap(out var lease))
                {
                    cachedSnapshot = snap;
                    cachedSnapshotLease = lease;
                }
                cachedHeaders = headerCache;
                if (words && canCacheWords)
                    cachedWord = TryGetWordEvidenceLocked(wordCacheKey);
                dirtyCountSnapshot = dirtyVectorPaths.Count;
                if (dirtyHeaderPaths.Count > 0)
                    dirtyHeaderSnapshot = dirtyHeaderPaths.ToArray();
                if (vectors)
                {
                    dirtySnapshot = dirtyVectorPaths.ToArray();
                }
            }
        }

        CompactVectorIndex.MmapLease? snapshotLease = null;
        bool snapshotReturned = false;
        try
        {

        var trace = SearchDiagnosticsContext.Current;
        long connVersionBefore = TryGetConnDataVersion();
        long before = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
        var profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
        long version = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
        long connVersionAtPin = TryGetConnDataVersion();
        long pinnedConnVersion = connVersionBefore >= 0 && connVersionAtPin == connVersionBefore ? connVersionBefore : -1;
        SyncHydrationVersion(version, pinnedConnVersion);
        SchemaFlags? snapshotSchemaFlags = null;
        SchemaFlags GetSnapshotFlags() => snapshotSchemaFlags ??= GetSchemaFlags(db, tx, version, pinnedConnVersion, seqBefore, lexSeqBefore);

        IReadOnlyDictionary<long, IndexedFile>? warmHeaderDict = null;
        Lazy<PathSearchIndex>? warmPathIndex = null;
        if (allHeaders && !includeHeaderInfo && !(matchesSource != null && needsSourceAnchors))
        {
            if (dirtyCountSnapshot == 0 && cachedSnapshot is { } vPre && !writeInFlightAtStart
                && IsCacheVersionValid(vPre.ReadVersion, vPre.ConnVersion, version, before, pinnedConnVersion, IsVectorSeqUnchanged(seqBefore)))
            {
                warmHeaderDict = vPre.Index.Files;
                warmPathIndex = vPre.Index.GetLazyPathIndex();
                if (trace is not null) trace.HeaderSource = "vectorCache";
            }
            else if (cachedHeaders is { } hPre && dirtyHeaderSnapshot.Length == 0 && !writeInFlightAtStart
                && IsCacheVersionValid(hPre.ReadVersion, hPre.ConnVersion, version, before, pinnedConnVersion,
                    hPre.VectorSeq == headerSeqBefore && IsHeaderSeqUnchanged(headerSeqBefore)))
            {
                warmHeaderDict = hPre.Headers;
                warmPathIndex = hPre.PathIndex;
                if (trace is not null) trace.HeaderSource = "headerCache";
            }
            else if (cachedHeaders is { } hPatch
                && dirtyHeaderSnapshot.Length is > 0 and <= 256
                && !writeInFlightAtStart
                && hPatch.ConnVersion >= 0 && pinnedConnVersion >= 0 && pinnedConnVersion == hPatch.ConnVersion)
            {
                long tPatch = trace is not null ? Stopwatch.GetTimestamp() : 0;
                var patched = new Dictionary<long, IndexedFile>(hPatch.Headers);
                var dirtySet = new HashSet<string>(dirtyHeaderSnapshot, StringComparer.Ordinal);
                var removeIds = new List<long>();
                foreach (var kv in patched)
                {
                    if (dirtySet.Contains(kv.Value.Path))
                        removeIds.Add(kv.Key);
                }
                foreach (long rid in removeIds)
                    patched.Remove(rid);
                var refreshed = ReadHeaders(db, tx, ct, includeInfo: false, paths: dirtyHeaderSnapshot);
                foreach (var rf in refreshed)
                    patched[rf.Id] = rf;
                var patchedLazy = new Lazy<PathSearchIndex>(() => PathSearchIndex.Build(patched), LazyThreadSafetyMode.ExecutionAndPublication);
                warmHeaderDict = patched;
                warmPathIndex = patchedLazy;
                if (before == version && !writeInFlightAtStart)
                {
                    lock (vectorCacheSync)
                    {
                        if (inflightVectorWrites == 0 && headerWriteSeq == headerSeqBefore)
                        {
                            headerCache = (version, pinnedConnVersion, headerSeqBefore, patched, patchedLazy);
                            dirtyHeaderPaths.Clear();
                        }
                    }
                }
                if (trace is not null)
                {
                    trace.HeaderSource = "headerPatch";
                    trace.HeaderLoadMs += Stopwatch.GetElapsedTime(tPatch).TotalMilliseconds;
                }
            }
            else if (dirtyCountSnapshot == 0 && dirtyHeaderSnapshot.Length == 0 && !string.IsNullOrEmpty(DatabasePath))
            {
                string pathBinPath = DatabasePath + ".pathbin";
                if (File.Exists(pathBinPath))
                {
                    long tHdr = trace is not null ? Stopwatch.GetTimestamp() : 0;
                    string filesFp = ReadFilesFingerprint(db, tx, GetSnapshotFlags().HasCoveringIndexes);
                    if (PathSearchIndex.TryLoadPathBin(pathBinPath, filesFp, out var pbHeaders, out var pbIdx)
                        && pbHeaders is not null && pbIdx is not null)
                    {
                        warmHeaderDict = pbHeaders;
                        warmPathIndex = new Lazy<PathSearchIndex>(() => pbIdx, LazyThreadSafetyMode.ExecutionAndPublication);
                        if (trace is not null)
                        {
                            trace.HeaderSource = "pathbin";
                            trace.HeaderLoadMs += Stopwatch.GetElapsedTime(tHdr).TotalMilliseconds;
                        }
                        if (before == version && !writeInFlightAtStart)
                        {
                            lock (vectorCacheSync)
                            {
                                if (inflightVectorWrites == 0 && headerWriteSeq == headerSeqBefore && headerCache is null)
                                {
                                    headerCache = (version, pinnedConnVersion, headerSeqBefore, pbHeaders, warmPathIndex);
                                    dirtyHeaderPaths.Clear();
                                }
                            }
                        }
                    }
                }
            }
        }

        IReadOnlyList<WordEvidence> matches;
        if (!words)
        {
            matches = [];
        }
        else if (canCacheWords && cachedWord is { } w && !writeInFlightAtStart
            && IsCacheVersionValid(w.ReadVersion, w.ConnVersion, version, before, pinnedConnVersion,
                w.LexicalSeq == lexSeqBefore && IsLexicalSeqUnchanged(lexSeqBefore)))
        {
            matches = w.Matches;
            if (trace is not null) trace.WordCacheHit = true;
        }
        else
        {
            IReadOnlyDictionary<long, IndexedFile>? warmFilesForWords = null;
            if (!writeInFlightAtStart && warmHeaderDict is not null && matchesSource is null)
            {
                warmFilesForWords = warmHeaderDict;
            }
            var schemaFlags = GetSnapshotFlags();
            using var lexLease = TryPinLexBin(out var lexBin);
            matches = FindWords(db, tx, query, kind, root, wordLimit, ct, authorize, matchesSource, needsSourceAnchors: needsSourceAnchors, cachedFiles: warmFilesForWords, schemaFlags: schemaFlags, minCoverage: minCoverage, lexBin: lexBin, hotCaches: hotCaches, metaMmap: TryGetMetaMmap());
            if (canCacheWords && before == version && !writeInFlightAtStart)
            {
                lock (vectorCacheSync)
                {
                    if (inflightVectorWrites == 0 && lexicalWriteSeq == lexSeqBefore)
                    {
                        PutWordEvidenceLocked(new WordEvidenceCacheEntry(wordCacheKey, version, pinnedConnVersion, lexSeqBefore, matches));
                    }
                }
            }
        }
        CompactVectorIndex? compactIndex = null;
        IReadOnlyDictionary<long, IndexedFile>? headers = null;
        Lazy<PathSearchIndex>? pathIndex = null;
        if (vectors)
        {
            long tVec = trace is not null ? Stopwatch.GetTimestamp() : 0;
            long connVersion = pinnedConnVersion;
            if (cachedSnapshot is { } cached && dirtySnapshot.Length == 0
                && IsCacheVersionValid(cached.ReadVersion, cached.ConnVersion, version, before, pinnedConnVersion, IsVectorSeqUnchanged(seqBefore)))
            {
                compactIndex = cached.Index;
                if (connVersion < 0 && cached.ConnVersion >= 0)
                {
                    long probeConnVersion = connVersionAtPin == -2 ? TryGetConnDataVersion() : connVersionAtPin;
                    if (probeConnVersion == cached.ConnVersion
                        || (probeConnVersion == -2 && IsVectorSeqUnchanged(seqBefore)))
                        connVersion = cached.ConnVersion;
                }
            }
            else if (cachedSnapshot is { } cachedDirty && dirtySnapshot.Length != 0
                && cachedDirty.ConnVersion >= 0 && pinnedConnVersion >= 0 && pinnedConnVersion == cachedDirty.ConnVersion)
            {
                compactIndex = PatchCompactVectorIndex(db, tx, cachedDirty.Index, dirtySnapshot, ct);
            }
            else if (cachedSnapshot is { } cachedCheck && dirtySnapshot.Length == 0
                && cachedCheck.ConnVersion >= 0 && pinnedConnVersion >= 0 && pinnedConnVersion == cachedCheck.ConnVersion
                && IsVectorSeqUnchanged(seqBefore))
            {
                // Local VectorEffect.None writes (index_tasks / usn_checkpoints) bump readConnection's data_version
                // without changing connection's external data_version; skip full vector rebuild only when vectorWriteSeq did not advance.
                compactIndex = cachedCheck.Index;
            }
            if (compactIndex is null)
            {
                if (writable && cachedSnapshot is { } stale && stale.Index.HasMmapBacking)
                {
                    CompactVectorIndex? staleEvicted = null;
                    lock (vectorCacheSync)
                    {
                        if (vectorCache is { } cur && ReferenceEquals(cur.Index, stale.Index))
                        {
                            staleEvicted = cur.Index;
                            vectorCache = null;
                        }
                    }
                    cachedSnapshotLease?.Dispose();
                    cachedSnapshotLease = null;
                    staleEvicted?.ReleaseMmap();
                }
                string? vecBinPath = string.IsNullOrEmpty(DatabasePath) ? null : DatabasePath + ".vecbin";
                // Preserve WS-04: if an external writer mutated SQLite (connDataVersion changed), do not load a
                // potentially stale .vecbin. Only allow reload when cold (cachedSnapshot is null) or when connDataVersion
                // only became unavailable due to local lock contention (-2) without an observed external write.
                bool allowLoadVecBin = cachedSnapshot is null
                    || (cachedSnapshot.Value.ConnVersion >= 0
                        && !(connVersionBefore >= 0 && connVersionBefore != cachedSnapshot.Value.ConnVersion)
                        && !(connVersionAtPin >= 0 && connVersionAtPin != cachedSnapshot.Value.ConnVersion));
                compactIndex = BuildCompactVectorIndex(
                    db, tx, ct,
                    vecBinPath: vecBinPath,
                    profileId: profile,
                    writable: writable,
                    allowLoadVecBin: allowLoadVecBin,
                    preloadedHeaders: warmHeaderDict,
                    sharedPathIndex: warmPathIndex,
                    hasSegmentsVecIndex: GetSnapshotFlags().HasSegmentsVecIndex);
            }

            if (compactIndex is not null)
            {
                bool reusedCachedIndex = cachedSnapshot is { } cs && ReferenceEquals(compactIndex, cs.Index);
                if (reusedCachedIndex)
                {
                    snapshotLease = cachedSnapshotLease;
                    cachedSnapshotLease = null;
                }
                else
                {
                    snapshotLease = compactIndex.PinMmap();
                }

                if (!string.IsNullOrWhiteSpace(profile))
                {
                    lock (vectorCacheSync)
                    {
                        if (compactIndex.Count > 0)
                        {
                            lastKnownVectorProfileId = profile;
                            lastKnownHasVectors = true;
                        }
                        else
                        {
                            lastKnownVectorProfileId = profile;
                            lastKnownHasVectors = false;
                        }
                    }
                }

                bool publishedToCache = false;
                if (!writeInFlightAtStart)
                {
                    CompactVectorIndex? replacedMmap = null;
                    lock (vectorCacheSync)
                    {
                        if (inflightVectorWrites == 0 && vectorWriteSeq == seqBefore)
                        {
                            if (vectorCache is { } prev && !ReferenceEquals(prev.Index, compactIndex))
                                replacedMmap = prev.Index;
                            vectorCache = (version, connVersion, compactIndex);
                            cachedVectorProfileId = profile;
                            vectorCacheSeq = seqBefore;
                            dirtyVectorPaths.Clear();
                            dirtyVectorSeqs.Clear();
                            if (!includeHeaderInfo && headerCache is null && headerWriteSeq == headerSeqBefore)
                            {
                                headerCache = (version, connVersion, headerSeqBefore, compactIndex.Files, compactIndex.GetLazyPathIndex());
                                dirtyHeaderPaths.Clear();
                            }
                            publishedToCache = true;
                        }
                        else if (vectorCache is not null && seqBefore >= vectorCacheSeq)
                        {
                            foreach (var p in dirtySnapshot)
                            {
                                if (dirtyVectorSeqs.TryGetValue(p, out var pSeq) && pSeq <= seqBefore)
                                {
                                    dirtyVectorPaths.Remove(p);
                                    dirtyVectorSeqs.Remove(p);
                                }
                            }
                            if (!ReferenceEquals(vectorCache.Value.Index, compactIndex))
                                replacedMmap = vectorCache.Value.Index;
                            // Invalidate read-version pin while preserving snapshot-pinned connVersion so external writes stay visible.
                            vectorCache = (-1, connVersion, compactIndex);
                            cachedVectorProfileId = profile;
                            vectorCacheSeq = seqBefore;
                            publishedToCache = true;
                        }
                    }
                    replacedMmap?.ReleaseMmap();
                }
                if (!publishedToCache && !reusedCachedIndex)
                {
                    compactIndex.ReleaseMmap();
                }
                if (!includeHeaderInfo)
                {
                    headers = compactIndex.Files;
                    pathIndex = compactIndex.GetLazyPathIndex();
                }
                else
                {
                    var infoList = ReadHeadersWithRootInfo(db, tx, ct);
                    var infoDict = new Dictionary<long, IndexedFile>(infoList.Count);
                    foreach (var f in infoList) infoDict[f.Id] = f;
                    headers = infoDict;
                }
            }
            if (trace is not null)
                trace.VectorLoadMs += Stopwatch.GetElapsedTime(tVec).TotalMilliseconds;
        }
        if (headers is null)
        {
            if (allHeaders && !includeHeaderInfo && matchesSource == null && cachedSnapshot is { } vCached && dirtyCountSnapshot == 0 && !writeInFlightAtStart
                && IsCacheVersionValid(vCached.ReadVersion, vCached.ConnVersion, version, before, pinnedConnVersion, IsVectorSeqUnchanged(seqBefore)))
            {
                headers = vCached.Index.Files;
                pathIndex = vCached.Index.GetLazyPathIndex();
                if (trace is not null && trace.HeaderSource == "none") trace.HeaderSource = "vectorCache";
            }
            else if (allHeaders && !includeHeaderInfo && !(matchesSource != null && needsSourceAnchors) && warmHeaderDict is not null && warmPathIndex is not null)
            {
                headers = warmHeaderDict;
                pathIndex = warmPathIndex;
            }
            else
            {
                long tHdrSql = trace is not null ? Stopwatch.GetTimestamp() : 0;
                var list = includeHeaderInfo && !needsSourceAnchors
                    ? ReadHeadersWithRootInfo(db, tx, ct)
                    : ReadHeaders(db, tx, ct, ids: allHeaders ? null : matches.Select(w => w.FileId).ToArray(), includeInfo: includeHeaderInfo || (matchesSource != null && needsSourceAnchors));
                var dict = new Dictionary<long, IndexedFile>(list.Count);
                foreach (var f in list) dict[f.Id] = f;
                headers = dict;
                if (allHeaders && !includeHeaderInfo && !(matchesSource != null && needsSourceAnchors) && before == version && !writeInFlightAtStart)
                {
                    var lazyPath = new Lazy<PathSearchIndex>(() => PathSearchIndex.Build(dict), LazyThreadSafetyMode.ExecutionAndPublication);
                    pathIndex = lazyPath;
                    lock (vectorCacheSync)
                    {
                        if (inflightVectorWrites == 0 && headerWriteSeq == headerSeqBefore)
                        {
                            headerCache = (version, pinnedConnVersion, headerSeqBefore, dict, lazyPath);
                            dirtyHeaderPaths.Clear();
                        }
                    }
                }
                if (trace is not null)
                {
                    trace.HeaderSource = "sql";
                    trace.HeaderLoadMs += Stopwatch.GetElapsedTime(tHdrSql).TotalMilliseconds;
                }
            }
        }
        var snapshot = new CompactSearchSnapshot(headers, compactIndex, matches, profile, snapshotLease, pathIndex, lexSeqBefore);
        snapshotReturned = true;
        return snapshot;
        }
        finally
        {
            cachedSnapshotLease?.Dispose();
            if (!snapshotReturned)
                snapshotLease?.Dispose();
        }
    }), ct);

    internal Task<List<(IndexedFile File, IndexSegment Segment)>> ReadFieldAnchorCandidatesAsync(
        IReadOnlyDictionary<long, IndexedFile> scopedFiles,
        DocumentSearchQuery plan,
        int channelLimit,
        CancellationToken ct)
    {
        if (scopedFiles.Count == 0 || channelLimit <= 0)
            return Task.FromResult(new List<(IndexedFile, IndexSegment)>());
        return RunReadAsync(() => ReadOnReader(ct, (db, tx) =>
        {
            var filesWithAnchors = new HashSet<long>();
            var matchedAnchorsByFile = new Dictionary<long, List<SourceAnchor>>();
            if (HasTable(db, tx, "file_anchors"))
            {
                using var faCmd = Command(db, tx, "SELECT file_id, anchors_json FROM file_anchors ORDER BY file_id");
                using var faRows = faCmd.ExecuteReader();
                while (faRows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    long fileId = faRows.GetInt64(0);
                    if (!scopedFiles.TryGetValue(fileId, out var f)) continue;
                    var anchors = ReadAnchorsFromTable(Text(faRows, 1) ?? string.Empty);
                    if (anchors.Count == 0) continue;
                    filesWithAnchors.Add(fileId);
                    foreach (var source in anchors.Values)
                    {
                        if (!plan.Matches(f.Path, f.Info, source)) continue;
                        if (!matchedAnchorsByFile.TryGetValue(fileId, out var list))
                            matchedAnchorsByFile[fileId] = list = [];
                        list.Add(source);
                    }
                }
            }
            using (var legacyCmd = Command(db, tx, "SELECT id, info FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 ORDER BY id"))
            using (var legacyRows = legacyCmd.ExecuteReader())
            {
                while (legacyRows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    long fileId = legacyRows.GetInt64(0);
                    if (filesWithAnchors.Contains(fileId) || !scopedFiles.TryGetValue(fileId, out var f)) continue;
                    var anchors = ReadAnchors(legacyRows.GetString(1));
                    if (anchors.Count == 0) continue;
                    filesWithAnchors.Add(fileId);
                    foreach (var source in anchors.Values)
                    {
                        if (!plan.Matches(f.Path, f.Info, source)) continue;
                        if (!matchedAnchorsByFile.TryGetValue(fileId, out var list))
                            matchedAnchorsByFile[fileId] = list = [];
                        list.Add(source);
                    }
                }
            }

            var result = new List<(IndexedFile File, IndexSegment Segment)>(Math.Min(channelLimit, scopedFiles.Count));
            foreach (var file in scopedFiles.Values.OrderBy(f => f.Id))
            {
                if (result.Count >= channelLimit) break;
                ct.ThrowIfCancellationRequested();
                if (matchedAnchorsByFile.TryGetValue(file.Id, out var matchedSources))
                {
                    var seenUnits = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var source in matchedSources)
                    {
                        if (result.Count >= channelLimit) break;
                        var loc = source.Location;
                        string unit = loc.Type is "text" or "image"
                            ? "file"
                            : $"{loc.Type}:{loc.Page}:{loc.Paragraph}:{loc.Sheet}:{loc.Range}:{loc.Part}";
                        if (!seenUnits.Add(unit)) continue;
                        result.Add((file, new IndexSegment("chunk", "none", source.Location.Page ?? source.Location.Paragraph, null, null, Source: source)));
                    }
                }
                else if (!filesWithAnchors.Contains(file.Id) && plan.Matches(file.Path, file.Info, null))
                {
                    result.Add((file, new IndexSegment("name", "none", null, null, null)));
                }
            }
            return result;
        }), ct);
    }

    private (bool HasFileAnchors, bool HasLegacyInfoAnchors) GetAnchorFlags(SqliteConnection db, SqliteTransaction tx)
    {
        var flags = GetSchemaFlags(db, tx);
        return (flags.HasFileAnchorsRows, flags.HasLegacyInfoAnchors);
    }

    private SchemaFlags GetSchemaFlags(SqliteConnection db, SqliteTransaction tx)
    {
        _ = Scalar(db, tx, "SELECT 1 FROM meta LIMIT 1");
        long ver = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
        long connVer = TryGetConnDataVersion();
        long vSeq, lSeq;
        lock (vectorCacheSync)
        {
            vSeq = vectorWriteSeq;
            lSeq = lexicalWriteSeq;
        }
        return GetSchemaFlags(db, tx, ver, connVer, vSeq, lSeq);
    }

    private SchemaFlags GetSchemaFlags(
        SqliteConnection db,
        SqliteTransaction tx,
        long ver,
        long connVer,
        long vSeq,
        long lSeq)
    {
        lock (vectorCacheSync)
        {
            if (inflightVectorWrites == 0 && schemaFlagsCache is { } c
                && vSeq == c.VectorSeq && lSeq == c.LexicalSeq
                && IsCacheVersionValid(c.ReadVersion, c.ConnVersion, ver, ver, connVer, true))
            {
                return c.Flags;
            }
        }
        bool hasFileAnchorsTable = false;
        bool hasFtsSeg = false;
        int coveringCount = 0;
        bool hasSegmentsVecIndex = false;
        using (var masterCmd = Command(db, tx,
            "SELECT type, name FROM sqlite_master WHERE (type='table' AND name IN ('file_anchors','fts_seg')) OR (type='index' AND name IN ('ix_segments_meta','ix_files_meta','ix_segments_vec'))"))
        using (var rows = masterCmd.ExecuteReader())
        {
            while (rows.Read())
            {
                string type = rows.GetString(0);
                string name = rows.GetString(1);
                if (type == "table")
                {
                    if (name == "file_anchors") hasFileAnchorsTable = true;
                    else if (name == "fts_seg") hasFtsSeg = true;
                }
                else if (type == "index")
                {
                    if (name == "ix_segments_vec") hasSegmentsVecIndex = true;
                    else coveringCount++;
                }
            }
        }
        bool hasFaRows = hasFileAnchorsTable
            && Convert.ToInt64(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM file_anchors LIMIT 1)")) == 1;
        bool hasLegacy = Convert.ToInt64(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 LIMIT 1)")) == 1;
        var flags = new SchemaFlags(hasFileAnchorsTable, hasFaRows, hasLegacy, UnifiedFts: !hasFtsSeg, HasCoveringIndexes: coveringCount == 2, HasSegmentsVecIndex: hasSegmentsVecIndex);
        lock (vectorCacheSync)
        {
            if (inflightVectorWrites == 0 && vectorWriteSeq == vSeq && lexicalWriteSeq == lSeq)
                schemaFlagsCache = (ver, connVer, vSeq, lSeq, flags);
        }
        return flags;
    }

    private (long SegId, long FileId, string? Excerpt)[] GetEmptyExcerptVecSegments(SqliteConnection db, SqliteTransaction tx, CancellationToken ct)
    {
        _ = Scalar(db, tx, "SELECT 1 FROM meta LIMIT 1");
        long ver = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
        long connVer = TryGetConnDataVersion();
        long vSeq;
        lock (vectorCacheSync)
        {
            vSeq = vectorWriteSeq;
            if (inflightVectorWrites == 0 && emptyExcerptVecCache is { } c
                && vSeq == c.VectorSeq
                && IsCacheVersionValid(c.ReadVersion, c.ConnVersion, ver, ver, connVer, true))
            {
                return c.Rows;
            }
        }
        var emptyList = new List<(long SegId, long FileId, string? Excerpt)>();
        bool hasEmptyVecIdx = Convert.ToInt64(Scalar(db, tx,
            "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_vec_empty_excerpt'")) == 1;
        string emptyVecSql = hasEmptyVecIdx
            ? "SELECT id, file FROM segments INDEXED BY ix_segments_vec_empty_excerpt WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0)"
            : "SELECT id, file FROM segments WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0)";
        using (var neCmd = Command(db, tx, emptyVecSql))
        using (var neRows = neCmd.ExecuteReader())
        {
            while (neRows.Read())
            {
                ct.ThrowIfCancellationRequested();
                emptyList.Add((neRows.GetInt64(0), neRows.GetInt64(1), null));
            }
        }
        var result = emptyList.Count == 0 ? [] : emptyList.ToArray();
        lock (vectorCacheSync)
        {
            if (inflightVectorWrites == 0 && vectorWriteSeq == vSeq)
                emptyExcerptVecCache = (ver, connVer, vSeq, result);
        }
        return result;
    }

    internal Task<Dictionary<long, (IndexedFile File, IndexSegment Segment)>> HydrateSemanticHitsAsync(
        IReadOnlyList<long> segmentIds,
        CancellationToken ct,
        IReadOnlyDictionary<long, IndexedFile>? cachedHeaders = null)
    {
        if (segmentIds.Count == 0) return Task.FromResult(new Dictionary<long, (IndexedFile, IndexSegment)>());
        return RunReadAsync(() => ReadOnReader(ct, (db, tx) =>
        {
            var idsJson = JsonSerializer.Serialize(segmentIds);
            if (cachedHeaders is not null)
            {
                var (hasFa, hasLegacyAnchors) = GetAnchorFlags(db, tx);
                if (!hasFa && !hasLegacyAnchors)
                {
                    var fastResult = new Dictionary<long, (IndexedFile, IndexSegment)>(segmentIds.Count);
                    List<long>? missingFileIds = null;
                    var pendingMissing = new List<(long SegId, long FileId, IndexSegment Segment)>();
                    using (var segCmd = Command(db, tx,
                        "SELECT id, file, kind, modality, loc, loc_end, excerpt FROM segments WHERE id IN (SELECT value FROM json_each($ids))",
                        ("$ids", idsJson)))
                    using (var segRows = segCmd.ExecuteReader())
                    {
                        while (segRows.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            long segId = segRows.GetInt64(0);
                            long fileId = segRows.GetInt64(1);
                            var seg = new IndexSegment(segRows.GetString(2), segRows.GetString(3), Number(segRows, 4), Number(segRows, 5), Text(segRows, 6));
                            if (cachedHeaders.TryGetValue(fileId, out var header))
                            {
                                fastResult[segId] = (header, seg);
                            }
                            else
                            {
                                missingFileIds ??= [];
                                missingFileIds.Add(fileId);
                                pendingMissing.Add((segId, fileId, seg));
                            }
                        }
                    }
                    if (missingFileIds is { Count: > 0 })
                    {
                        var fallbackFiles = ReadHeaders(db, tx, ct, ids: missingFileIds, includeInfo: false).ToDictionary(f => f.Id);
                        foreach (var (segId, fileId, seg) in pendingMissing)
                        {
                            if (fallbackFiles.TryGetValue(fileId, out var f))
                                fastResult[segId] = (f, seg);
                        }
                    }
                    return fastResult;
                }

                if (hasFa)
                {
                    long hydDataVer = Convert.ToInt64(Scalar(db, tx, "PRAGMA data_version"));
                    SyncHydrationVersion(hydDataVer, TryGetConnDataVersion());
                    var segRowsData = ResolveSegmentRows(db, tx, segmentIds, hotCaches, ct);
                    if (segRowsData.Count == 0)
                        return new Dictionary<long, (IndexedFile, IndexSegment)>();

                    var faIdsByFile = new Dictionary<long, HashSet<long>>();
                    foreach (var (segId, fileId, _) in segRowsData)
                    {
                        if (!faIdsByFile.TryGetValue(fileId, out var set))
                            faIdsByFile[fileId] = set = [];
                        set.Add(segId);
                    }

                    var anchorsByFile = new Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>>(faIdsByFile.Count);
                    ResolveFileAnchorsFromTable(db, tx, faIdsByFile, anchorsByFile, hotCaches, ct);

                    List<long>? fallbackFileIds = null;
                    bool needInfoFallback = false;
                    foreach (var fid in faIdsByFile.Keys)
                    {
                        bool missingHeader = !cachedHeaders.ContainsKey(fid);
                        bool missingLegacyAnchor = hasLegacyAnchors && !anchorsByFile.ContainsKey(fid);
                        if (missingHeader || missingLegacyAnchor)
                        {
                            fallbackFileIds ??= [];
                            fallbackFileIds.Add(fid);
                            if (missingLegacyAnchor) needInfoFallback = true;
                        }
                    }

                    Dictionary<long, IndexedFile>? fallbackFiles = null;
                    if (fallbackFileIds is { Count: > 0 })
                    {
                        var list = ReadHeaders(db, tx, ct, ids: fallbackFileIds, includeInfo: needInfoFallback);
                        fallbackFiles = new Dictionary<long, IndexedFile>(list.Count);
                        foreach (var f in list)
                        {
                            fallbackFiles[f.Id] = f;
                            if (hasLegacyAnchors && !anchorsByFile.ContainsKey(f.Id) && !string.IsNullOrEmpty(f.Info) && faIdsByFile.TryGetValue(f.Id, out var neededSegs))
                                anchorsByFile[f.Id] = ReadAnchors(f.Info, neededSegs);
                        }
                    }

                    var twoStepResult = new Dictionary<long, (IndexedFile, IndexSegment)>(segRowsData.Count);
                    foreach (var (segId, fileId, baseSeg) in segRowsData)
                    {
                        IndexedFile? file = null;
                        if (!cachedHeaders.TryGetValue(fileId, out file) && fallbackFiles is not null)
                            fallbackFiles.TryGetValue(fileId, out file);
                        if (file is null) continue;
                        var anchor = anchorsByFile.TryGetValue(fileId, out var aMap) ? aMap.GetValueOrDefault(segId) : null;
                        twoStepResult[segId] = (file, anchor is null ? baseSeg : baseSeg with { Source = anchor });
                    }
                    return twoStepResult;
                }
            }

            bool hasFileAnchors = HasTable(db, tx, "file_anchors");
            var rowsData = new List<(long SegId, long FileId, string Kind, string Modality, double? Loc, double? LocEnd, string? Excerpt, string Path, string FKind, long Size, double MTime, string State, string? Detail, string? Info, string? AnchorsJson)>(segmentIds.Count);
            var idsByFile = new Dictionary<long, HashSet<long>>();
            string anchorCol = hasFileAnchors ? "fa.anchors_json" : "NULL";
            string anchorJoin = hasFileAnchors ? " LEFT JOIN file_anchors fa ON fa.file_id = f.id" : "";
            using var cmd = Command(db, tx,
                $"SELECT s.id, s.file, s.kind, s.modality, s.loc, s.loc_end, s.excerpt, f.path, f.kind, f.size, f.mtime, f.state, f.detail, f.info, {anchorCol} " +
                $"FROM segments s JOIN files f ON f.id = s.file{anchorJoin} WHERE s.id IN (SELECT value FROM json_each($ids))",
                ("$ids", idsJson));
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long segId = rows.GetInt64(0);
                long fileId = rows.GetInt64(1);
                rowsData.Add((segId, fileId, rows.GetString(2), rows.GetString(3), Number(rows, 4), Number(rows, 5), Text(rows, 6),
                    rows.GetString(7), rows.GetString(8), rows.GetInt64(9), rows.GetDouble(10), rows.GetString(11), Text(rows, 12), Text(rows, 13), Text(rows, 14)));
                if (!idsByFile.TryGetValue(fileId, out var set))
                    idsByFile[fileId] = set = [];
                set.Add(segId);
            }
            var result = new Dictionary<long, (IndexedFile, IndexSegment)>(rowsData.Count);
            var fileCache = new Dictionary<long, (IndexedFile File, IReadOnlyDictionary<long, SourceAnchor> Anchors)>(idsByFile.Count);
            foreach (var r in rowsData)
            {
                if (!fileCache.TryGetValue(r.FileId, out var fc))
                {
                    var f = new IndexedFile(r.FileId, r.Path, r.FKind, r.Size, r.MTime, r.State, r.Detail, r.Info, Array.Empty<IndexSegment>());
                    var anchorMap = !string.IsNullOrEmpty(r.AnchorsJson)
                        ? ReadAnchorsFromTable(r.AnchorsJson, idsByFile[r.FileId])
                        : ReadAnchors(r.Info, idsByFile[r.FileId]);
                    fc = (f, anchorMap);
                    fileCache[r.FileId] = fc;
                }
                var seg = new IndexSegment(r.Kind, r.Modality, r.Loc, r.LocEnd, r.Excerpt, Source: fc.Anchors.GetValueOrDefault(r.SegId));
                result[r.SegId] = (fc.File, seg);
            }
            return result;
        }), ct);
    }

    internal Task<(HashSet<long> AllowedSegmentIds, HashSet<long> AllowedFileIds)> FilterVectorSegmentsAsync(
        IReadOnlyDictionary<long, IndexedFile> scopedFiles,
        DocumentSearchQuery plan,
        CancellationToken ct)
    {
        if (scopedFiles.Count == 0)
            return Task.FromResult((new HashSet<long>(), new HashSet<long>()));
        return RunReadAsync(() => ReadOnReader(ct, (db, tx) =>
        {
            var allowed = new HashSet<long>();
            var allowedFiles = new HashSet<long>();
            bool hasNonPathFilter = plan.Filters.Any(f => f.Name is not ("name" or "folder" or "folder1" or "folder2" or "folder3"));
            Dictionary<long, IndexedFile> pathEligibleFiles;
            if (!hasNonPathFilter && plan.Filters.Count > 0)
            {
                pathEligibleFiles = new Dictionary<long, IndexedFile>(scopedFiles.Count);
                foreach (var kv in scopedFiles)
                    if (plan.Matches(kv.Value.Path, kv.Value.Info, null, checkLiterals: false))
                        pathEligibleFiles[kv.Key] = kv.Value;
                if (pathEligibleFiles.Count == 0) return (allowed, allowedFiles);
            }
            else
            {
                pathEligibleFiles = scopedFiles as Dictionary<long, IndexedFile> ?? new Dictionary<long, IndexedFile>(scopedFiles);
            }

            Dictionary<long, IndexedFile> remainingFiles = pathEligibleFiles;
            if (!hasNonPathFilter && plan.StrictLiterals.Length > 0)
            {
                long fullMask = plan.StrictLiterals.Length >= 64 ? -1L : (1L << plan.StrictLiterals.Length) - 1;
                var pathMatchedFids = new List<long>();
                remainingFiles = new Dictionary<long, IndexedFile>();
                bool anyPartialPathMatch = false;
                foreach (var kv in pathEligibleFiles)
                {
                    long pMask = DocumentSearchQuery.PathLiteralMask(kv.Value.Path, plan.StrictLiterals);
                    if (pMask == fullMask)
                        pathMatchedFids.Add(kv.Key);
                    else
                    {
                        if (pMask != 0) anyPartialPathMatch = true;
                        remainingFiles[kv.Key] = kv.Value;
                    }
                }
                if (pathMatchedFids.Count > 0)
                {
                    bool hasVecIdx = Convert.ToInt64(Scalar(db, tx, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_vec'")) == 1;
                    string vecHint = hasVecIdx ? " INDEXED BY ix_segments_vec" : "";
                    using var pmCmd = Command(db, tx,
                        $"SELECT s.id, s.file FROM segments s{vecHint} WHERE s.vec IS NOT NULL AND s.file IN (SELECT value FROM json_each($fids))",
                        ("$fids", JsonSerializer.Serialize(pathMatchedFids)));
                    using var pmRows = pmCmd.ExecuteReader();
                    while (pmRows.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        allowed.Add(pmRows.GetInt64(0));
                        allowedFiles.Add(pmRows.GetInt64(1));
                    }
                }
                if (remainingFiles.Count == 0) return (allowed, allowedFiles);

                var litSubTokens = SearchText.Words(string.Join(' ', plan.StrictLiterals));
                bool ftsCoversAll = litSubTokens.Length > 0 && NativeSegmenter.IsAvailable;
                if (litSubTokens.Length > 0)
                {
                    string litOp = anyPartialPathMatch && plan.StrictLiterals.Length > 1 ? " OR " : " ";
                    string litQuery = string.Join(litOp, litSubTokens.Select(SearchText.Quote));
                    using (var ftsLitCmd = Command(db, tx,
                        "SELECT s.id, s.file, s.excerpt FROM fts JOIN segments s ON s.id = fts.rowid WHERE fts MATCH $litQ AND s.vec IS NOT NULL",
                        ("$litQ", litQuery)))
                    {
                        using var ftsLitRows = ftsLitCmd.ExecuteReader();
                        while (ftsLitRows.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            long segId = ftsLitRows.GetInt64(0);
                            long fid = ftsLitRows.GetInt64(1);
                            if (!remainingFiles.TryGetValue(fid, out var file)) continue;
                            string? excerpt = Text(ftsLitRows, 2);
                            if (DocumentSearchQuery.LiteralMask(excerpt, file.Path, plan.StrictLiterals) == fullMask)
                            {
                                allowed.Add(segId);
                                allowedFiles.Add(fid);
                            }
                        }
                    }

                    if (NativeSegmenter.IsAvailable)
                    {
                        bool unifiedFts = !HasTable(db, tx, "fts_seg");
                        var segLitTokens = NativeSegmenter.SegmentQuery(string.Join(' ', plan.StrictLiterals))
                            .Where(t => !string.IsNullOrWhiteSpace(t) && t != "AND" && t != "OR" && t != "NOT")
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        if (segLitTokens.Length > 0)
                        {
                            string joinedTokens = string.Join(litOp, segLitTokens.Select(SearchText.Quote));
                            string segLitQuery = unifiedFts ? "seg : (" + joinedTokens + ")" : joinedTokens;
                            string segLitSql = unifiedFts
                                ? "SELECT s.id, s.file, s.excerpt FROM fts JOIN segments s ON s.id = fts.rowid WHERE fts MATCH $litQ AND s.vec IS NOT NULL"
                                : "SELECT s.id, s.file, s.excerpt FROM fts_seg JOIN segments s ON s.id = fts_seg.rowid WHERE fts_seg MATCH $litQ AND s.vec IS NOT NULL";
                            using var segLitCmd = Command(db, tx, segLitSql, ("$litQ", segLitQuery));
                            using var segLitRows = segLitCmd.ExecuteReader();
                            while (segLitRows.Read())
                            {
                                ct.ThrowIfCancellationRequested();
                                long segId = segLitRows.GetInt64(0);
                                if (allowed.Contains(segId)) continue;
                                long fid = segLitRows.GetInt64(1);
                                if (!remainingFiles.TryGetValue(fid, out var file)) continue;
                                string? excerpt = Text(segLitRows, 2);
                                if (DocumentSearchQuery.LiteralMask(excerpt, file.Path, plan.StrictLiterals) == fullMask)
                                {
                                    allowed.Add(segId);
                                    allowedFiles.Add(fid);
                                }
                            }
                        }
                        else
                        {
                            ftsCoversAll = false;
                        }
                    }
                }

                // Also evaluate vectorized segments lacking text excerpts (via per-snapshot cache)
                // and fall back to scanning remaining vectorized segments whenever FTS/segmenter cannot cover CJK-adjacent ASCII tokens.
                if (ftsCoversAll)
                {
                    var cachedEmpty = GetEmptyExcerptVecSegments(db, tx, ct);
                    if (cachedEmpty.Length > 0)
                    {
                        var emptySegs = new List<(long SegId, long FileId, string? Excerpt)>();
                        foreach (var row in cachedEmpty)
                        {
                            if (remainingFiles.ContainsKey(row.FileId))
                                emptySegs.Add(row);
                        }
                        if (emptySegs.Count > 0)
                        {
                            var noExcerptAnchors = new Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>>();
                            var emptyFids = emptySegs.Select(x => x.FileId).Distinct().ToArray();
                            var emptyFidsJson = JsonSerializer.Serialize(emptyFids);
                            if (HasTable(db, tx, "file_anchors"))
                            {
                                using var faCmd = Command(db, tx, "SELECT file_id, anchors_json FROM file_anchors WHERE file_id IN (SELECT value FROM json_each($fids))", ("$fids", emptyFidsJson));
                                using var faRows = faCmd.ExecuteReader();
                                while (faRows.Read())
                                    noExcerptAnchors[faRows.GetInt64(0)] = ReadAnchorsFromTable(Text(faRows, 1) ?? string.Empty);
                            }
                            var missingFids = emptyFids.Where(fid => !noExcerptAnchors.ContainsKey(fid)).ToArray();
                            if (missingFids.Length > 0)
                            {
                                using var infoCmd = Command(db, tx, "SELECT id, info FROM files WHERE id IN (SELECT value FROM json_each($fids)) AND info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0", ("$fids", JsonSerializer.Serialize(missingFids)));
                                using var infoRows = infoCmd.ExecuteReader();
                                while (infoRows.Read())
                                    noExcerptAnchors[infoRows.GetInt64(0)] = ReadAnchors(infoRows.GetString(1));
                            }
                            foreach (var (segId, fid, excerpt) in emptySegs)
                            {
                                var file = remainingFiles[fid];
                                var source = noExcerptAnchors.TryGetValue(fid, out var map) ? map.GetValueOrDefault(segId) : null;
                                if (plan.Matches(file.Path, file.Info, source, excerpt, strictLiteralsOnly: true))
                                {
                                    allowed.Add(segId);
                                    allowedFiles.Add(fid);
                                }
                            }
                        }
                    }
                    return (allowed, allowedFiles);
                }
            }

            var anchorsCache = new Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>>();
            bool needAnchorInfo = hasNonPathFilter || plan.StrictLiterals.Length > 0;
            bool useTargetedFileScope = remainingFiles.Count < scopedFiles.Count || remainingFiles.Count <= 2048;
            if (needAnchorInfo)
            {
                string? remainingFidsJson = useTargetedFileScope ? JsonSerializer.Serialize(remainingFiles.Keys) : null;
                if (HasTable(db, tx, "file_anchors"))
                {
                    using var faCmd = useTargetedFileScope
                        ? Command(db, tx, "SELECT file_id, anchors_json FROM file_anchors WHERE file_id IN (SELECT value FROM json_each($fids))", ("$fids", remainingFidsJson))
                        : Command(db, tx, "SELECT file_id, anchors_json FROM file_anchors WHERE file_id IN (SELECT DISTINCT file FROM segments WHERE vec IS NOT NULL)");
                    using var faRows = faCmd.ExecuteReader();
                    while (faRows.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        long fid = faRows.GetInt64(0);
                        if (!remainingFiles.ContainsKey(fid)) continue;
                        anchorsCache[fid] = ReadAnchorsFromTable(Text(faRows, 1) ?? string.Empty);
                    }
                }
                if (anchorsCache.Count < remainingFiles.Count)
                {
                    using var infoCmd = useTargetedFileScope
                        ? Command(db, tx,
                            "SELECT id, info FROM files WHERE id IN (SELECT value FROM json_each($fids)) AND info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0",
                            ("$fids", remainingFidsJson))
                        : Command(db, tx,
                            "SELECT id, info FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 AND id IN (SELECT DISTINCT file FROM segments WHERE vec IS NOT NULL)");
                    using var infoRows = infoCmd.ExecuteReader();
                    while (infoRows.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        long fid = infoRows.GetInt64(0);
                        if (!remainingFiles.ContainsKey(fid) || anchorsCache.ContainsKey(fid)) continue;
                        anchorsCache[fid] = ReadAnchors(infoRows.GetString(1));
                    }
                }
            }

            using var cmd = useTargetedFileScope
                ? Command(db, tx,
                    "SELECT id, file, excerpt FROM segments WHERE vec IS NOT NULL AND file IN (SELECT value FROM json_each($fids))",
                    ("$fids", JsonSerializer.Serialize(remainingFiles.Keys)))
                : Command(db, tx, "SELECT id, file, excerpt FROM segments WHERE vec IS NOT NULL");
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long segId = rows.GetInt64(0);
                long fid = rows.GetInt64(1);
                if (!remainingFiles.TryGetValue(fid, out var file)) continue;
                string? excerpt = Text(rows, 2);
                SourceAnchor? source = anchorsCache.TryGetValue(fid, out var map) ? map.GetValueOrDefault(segId) : null;
                if (plan.Matches(file.Path, file.Info, source, excerpt, strictLiteralsOnly: true))
                {
                    allowed.Add(segId);
                    allowedFiles.Add(fid);
                }
            }
            return (allowed, allowedFiles);
        }), ct);
    }

    internal Task<IReadOnlyList<IndexedFile>> ReadFilteredVectorFilesAsync(IReadOnlyList<long> fileIds, CancellationToken ct)
    {
        if (fileIds.Count == 0) return Task.FromResult<IReadOnlyList<IndexedFile>>([]);
        return RunReadAsync(() => ReadOnReader(ct, (db, tx) =>
        {
            var idsJson = JsonSerializer.Serialize(fileIds);
            var list = ReadHeaders(db, tx, ct, ids: fileIds, includeInfo: true);
            if (list.Count == 0) return (IReadOnlyList<IndexedFile>)list;
            var byId = list.ToDictionary(f => f.Id);
            var anchorsJsonByFile = new Dictionary<long, string>();
            if (HasTable(db, tx, "file_anchors"))
            {
                using var faCmd = Command(db, tx, "SELECT file_id, anchors_json FROM file_anchors WHERE file_id IN (SELECT value FROM json_each($ids))", ("$ids", idsJson));
                using var faRows = faCmd.ExecuteReader();
                while (faRows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    anchorsJsonByFile[faRows.GetInt64(0)] = Text(faRows, 1) ?? string.Empty;
                }
            }
            var anchors = new Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>>();
            using var cmd = Command(db, tx,
                "SELECT s.file, s.kind, s.modality, s.loc, s.loc_end, s.excerpt, s.vec, s.id " +
                "FROM segments s WHERE s.vec IS NOT NULL AND s.file IN (SELECT value FROM json_each($ids)) ORDER BY s.id",
                ("$ids", idsJson));
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long fileId = rows.GetInt64(0);
                if (!byId.TryGetValue(fileId, out var file)) continue;
                if (!anchors.TryGetValue(fileId, out var fileAnchors))
                    anchors[fileId] = fileAnchors = anchorsJsonByFile.TryGetValue(fileId, out var aj)
                        ? ReadAnchorsFromTable(aj)
                        : ReadAnchors(file.Info);
                ((List<IndexSegment>)file.Segments).Add(Segment(rows, 1, true) with { Source = fileAnchors.GetValueOrDefault(rows.GetInt64(7)) });
            }
            return (IReadOnlyList<IndexedFile>)list;
        }), ct);
    }

    private static bool PathMatchesRootNormalized(string path, string normalizedRoot)
    {
        if (path.Length < normalizedRoot.Length) return false;
        for (int i = 0; i < normalizedRoot.Length; i++)
        {
            char pc = path[i] == '\\' ? '/' : path[i];
            char rc = normalizedRoot[i];
            if (char.ToUpperInvariant(pc) != char.ToUpperInvariant(rc))
                return false;
        }
        if (path.Length == normalizedRoot.Length) return true;
        char sep = path[normalizedRoot.Length];
        return sep == '/' || sep == '\\';
    }

    private static List<(long SegId, long FileId, IndexSegment Segment)> ResolveSegmentRows(
        SqliteConnection db,
        SqliteTransaction tx,
        IReadOnlyList<long> segmentIds,
        LexHydrationCache? hotCaches,
        CancellationToken ct)
    {
        var result = new List<(long SegId, long FileId, IndexSegment Segment)>(segmentIds.Count);
        List<long>? missingIds = null;
        for (int i = 0; i < segmentIds.Count; i++)
        {
            long sid = segmentIds[i];
            if (hotCaches is not null && hotCaches.SegmentRows.TryGet(sid, out var cached))
            {
                result.Add((sid, cached.FileId, cached.Segment));
            }
            else
            {
                missingIds ??= new List<long>(segmentIds.Count - i);
                missingIds.Add(sid);
            }
        }
        if (missingIds is { Count: > 0 })
        {
            missingIds.Sort();
            var missingJson = JsonSerializer.Serialize(missingIds);
            using var segCmd = Command(db, tx,
                "SELECT id, file, kind, modality, loc, loc_end, excerpt FROM segments WHERE id IN (SELECT value FROM json_each($ids))",
                ("$ids", missingJson));
            using var segRows = segCmd.ExecuteReader();
            while (segRows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long segId = segRows.GetInt64(0);
                long fileId = segRows.GetInt64(1);
                var seg = new IndexSegment(segRows.GetString(2), segRows.GetString(3), Number(segRows, 4), Number(segRows, 5), Text(segRows, 6));
                result.Add((segId, fileId, seg));
                hotCaches?.SegmentRows.Put(segId, new LexHydrationCache.CachedSegmentRow(fileId, seg), LexHydrationCache.EstimateSegmentBytes(seg));
            }
        }
        return result;
    }

    private static readonly IReadOnlyDictionary<long, SourceAnchor> EmptyAnchorMap = new Dictionary<long, SourceAnchor>();

    private static string ResolveLexTerm(LexBinIndex? lex, byte colGroup, string rawTerm)
    {
        if (colGroup != LexBinIndex.ColGroupNameBody || rawTerm.Length < 3)
            return rawTerm;
        string stemmed = Fts5PorterStemmer.StemAscii(rawTerm);
        if (lex is not null && !lex.ContainsTerm(colGroup, stemmed)
            && !string.Equals(stemmed, rawTerm, StringComparison.Ordinal)
            && lex.ContainsTerm(colGroup, rawTerm))
            return rawTerm;
        return stemmed;
    }

    private static void ResolveFileAnchorsFromTable(
        SqliteConnection db,
        SqliteTransaction tx,
        Dictionary<long, HashSet<long>> idsByFile,
        Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>> dstAnchors,
        LexHydrationCache? hotCaches,
        CancellationToken ct)
    {
        List<long>? missingFileIds = null;
        Dictionary<long, (Dictionary<long, SourceAnchor>? Resolved, HashSet<long> Missing)>? missingByFile = null;

        foreach (var (fileId, neededSegs) in idsByFile)
        {
            Dictionary<long, SourceAnchor>? resolvedForFile = null;
            HashSet<long>? missingForFile = null;
            if (hotCaches is not null)
            {
                foreach (long segId in neededSegs)
                {
                    if (hotCaches.SegmentAnchors.TryGet((fileId, segId), out var cachedEntry))
                    {
                        if (cachedEntry.Anchor is not null)
                        {
                            resolvedForFile ??= new Dictionary<long, SourceAnchor>(neededSegs.Count);
                            resolvedForFile[segId] = cachedEntry.Anchor;
                        }
                    }
                    else
                    {
                        missingForFile ??= new HashSet<long>();
                        missingForFile.Add(segId);
                    }
                }

                if (missingForFile is null)
                {
                    dstAnchors[fileId] = resolvedForFile ?? EmptyAnchorMap;
                    continue;
                }

                if (hotCaches.RawAnchorJson.TryGet(fileId, out var rawJson))
                {
                    var parsed = ReadAnchorsFromTable(rawJson, missingForFile);
                    foreach (long segId in missingForFile)
                    {
                        var anchor = parsed.GetValueOrDefault(segId);
                        hotCaches.SegmentAnchors.Put((fileId, segId), new LexHydrationCache.SegmentAnchorEntry(anchor),
                            LexHydrationCache.EstimateSegmentAnchorBytes(anchor));
                        if (anchor is not null)
                        {
                            resolvedForFile ??= new Dictionary<long, SourceAnchor>(neededSegs.Count);
                            resolvedForFile[segId] = anchor;
                        }
                    }
                    dstAnchors[fileId] = resolvedForFile ?? EmptyAnchorMap;
                    continue;
                }
            }

            missingFileIds ??= [];
            missingFileIds.Add(fileId);
            missingByFile ??= new Dictionary<long, (Dictionary<long, SourceAnchor>?, HashSet<long>)>();
            missingByFile[fileId] = (resolvedForFile, missingForFile ?? neededSegs);
        }

        if (missingFileIds is { Count: > 0 } && missingByFile is not null)
        {
            missingFileIds.Sort();
            var fidsJson = JsonSerializer.Serialize(missingFileIds);
            using var faCmd = Command(db, tx,
                "SELECT file_id, anchors_json FROM file_anchors WHERE file_id IN (SELECT value FROM json_each($fids))",
                ("$fids", fidsJson));
            using var faRows = faCmd.ExecuteReader();
            while (faRows.Read())
            {
                ct.ThrowIfCancellationRequested();
                long fileId = faRows.GetInt64(0);
                string anchorsJson = Text(faRows, 1) ?? string.Empty;
                if (!missingByFile.TryGetValue(fileId, out var entry))
                    continue;
                var (resolvedForFile, missingSegs) = entry;
                var parsed = ReadAnchorsFromTable(anchorsJson, missingSegs);
                if (hotCaches is not null)
                {
                    if (anchorsJson.Length <= 64 * 1024)
                        hotCaches.RawAnchorJson.Put(fileId, anchorsJson, LexHydrationCache.EstimateRawJsonBytes(anchorsJson));
                    foreach (long segId in missingSegs)
                    {
                        var anchor = parsed.GetValueOrDefault(segId);
                        hotCaches.SegmentAnchors.Put((fileId, segId), new LexHydrationCache.SegmentAnchorEntry(anchor),
                            LexHydrationCache.EstimateSegmentAnchorBytes(anchor));
                        if (anchor is not null)
                        {
                            resolvedForFile ??= new Dictionary<long, SourceAnchor>(missingSegs.Count);
                            resolvedForFile[segId] = anchor;
                        }
                    }
                }
                else
                {
                    foreach (var kv in parsed)
                    {
                        resolvedForFile ??= new Dictionary<long, SourceAnchor>(parsed.Count);
                        resolvedForFile[kv.Key] = kv.Value;
                    }
                }
                dstAnchors[fileId] = resolvedForFile ?? EmptyAnchorMap;
            }
        }
    }

    private static IReadOnlyList<WordEvidence> FindWords(SqliteConnection db, SqliteTransaction tx, string query, string? kind, string? root, int limit, CancellationToken ct,
        Func<string, bool>? authorize = null, Func<string, string?, long, bool>? matchesSource = null, bool fileResults = false, bool needsSourceAnchors = true,
        IReadOnlyDictionary<long, IndexedFile>? cachedFiles = null,
        SchemaFlags? schemaFlags = null,
        double minCoverage = 0.0,
        LexBinIndex? lexBin = null,
        LexHydrationCache? hotCaches = null,
        SegmentMetaMmap? metaMmap = null)
    {
        var trace = SearchDiagnosticsContext.Current;
        if (trace is null)
            return FindWordsCore(db, tx, query, kind, root, limit, ct, authorize, matchesSource, fileResults, needsSourceAnchors, cachedFiles, schemaFlags, minCoverage, lexBin, hotCaches, null, metaMmap);

        trace.LexBinPresent = lexBin is not null;
        long tFw = Stopwatch.GetTimestamp();
        try
        {
            return FindWordsCore(db, tx, query, kind, root, limit, ct, authorize, matchesSource, fileResults, needsSourceAnchors, cachedFiles, schemaFlags, minCoverage, lexBin, hotCaches, trace, metaMmap);
        }
        finally
        {
            trace.FindWordsMs += Stopwatch.GetElapsedTime(tFw).TotalMilliseconds;
        }
    }

    private static IReadOnlyList<WordEvidence> FindWordsCore(SqliteConnection db, SqliteTransaction tx, string query, string? kind, string? root, int limit, CancellationToken ct,
        Func<string, bool>? authorize, Func<string, string?, long, bool>? matchesSource, bool fileResults, bool needsSourceAnchors,
        IReadOnlyDictionary<long, IndexedFile>? cachedFiles,
        SchemaFlags? schemaFlags,
        double minCoverage,
        LexBinIndex? lexBin,
        LexHydrationCache? hotCaches,
        SearchStageTrace? trace,
        SegmentMetaMmap? metaMmap = null)
    {
        bool code = query.StartsWith("code:", StringComparison.OrdinalIgnoreCase);
        if (code) query = query[5..].Trim();
        var identifier = code ? SearchText.Identifier(query) : null;
        // Latin terms use the literal (porter) index; CJK tokens come from the shared segmenter and use the segmented
        // index (the unified `seg` column in Schema 6+, or `fts_seg` in Schema 5). Both produce BM25 BEFORE truncation.
        (string[] Latin, string[] Cjk) lexical = identifier != null ? (Array.Empty<string>(), Array.Empty<string>()) : SearchText.LexicalTerms(query);
        var latinTerms = lexical.Latin;
        var literals = DocumentSearchQuery.LiteralTokens(query);
        var literalJson = JsonSerializer.Serialize(literals);
        long requiredMask = (1L << literals.Length) - 1;
        bool unifiedFts = schemaFlags?.UnifiedFts ?? !HasTable(db, tx, "fts_seg");
        var patterns = identifier != null ? new[] { SearchText.Quote(string.Join(' ', identifier)) } : latinTerms.Select(t => SearchText.Quote(t) + (SearchText.Inflects(t) ? "*" : "")).ToArray();
        var segPatterns = lexical.Cjk.Select(SearchText.Quote).ToArray();
        if (patterns.Length == 0 && segPatterns.Length == 0) return [];
        int termCount = patterns.Length + segPatterns.Length;
        if (trace is not null) trace.TermCount = termCount;
        string[] ftsPatterns = unifiedFts ? patterns.Select(p => "{name body} : " + p).ToArray() : patterns;
        string[] ftsSegPatterns = unifiedFts ? segPatterns.Select(p => "seg : " + p).ToArray() : segPatterns;
        Dictionary<int, LexHydrationCache.SubqueryPostings>? lowDfCache = null;
        bool probesApplied = false;
        void ApplyFuzzyProbes()
        {
            if (probesApplied) return;
            probesApplied = true;
            bool changed = false;
            IReadOnlyList<string>?[]? latinDictExpansions = null;
            for (int i = 0; literals.Length == 0 && identifier == null && i < latinTerms.Length; i++)
            {
                if (latinTerms[i].EnumerateRunes().Count() >= 3 && !patterns[i].EndsWith('*'))
                {
                    if (unifiedFts && lexBin is not null && !patterns[i].StartsWith('(')
                        && lexBin.ContainsTerm(LexBinIndex.ColGroupNameBody, ResolveLexTerm(lexBin, LexBinIndex.ColGroupNameBody, latinTerms[i])))
                        continue;
                    if (lowDfCache is not null && lowDfCache.TryGetValue(i, out var cachedLow) && cachedLow.SegIds.Length > 0)
                        continue;
                    string probeQ = unifiedFts ? "{name body} : " + patterns[i] : patterns[i];
                    if (Scalar(db, tx, "SELECT 1 FROM fts WHERE fts MATCH $q LIMIT 1", ("$q", probeQ)) == null)
                    {
                        IReadOnlyList<string>? dictExpansions = null;
                        if (unifiedFts && lexBin is not null)
                        {
                            dictExpansions = lexBin.ExpandPrefixTerms(LexBinIndex.ColGroupNameBody, latinTerms[i], 8);
                            if (dictExpansions.Count == 0)
                            {
                                string stemmedPrefix = Fts5PorterStemmer.StemAscii(latinTerms[i]);
                                if (!string.Equals(stemmedPrefix, latinTerms[i], StringComparison.Ordinal))
                                    dictExpansions = lexBin.ExpandPrefixTerms(LexBinIndex.ColGroupNameBody, stemmedPrefix, 8);
                            }
                        }
                        if (dictExpansions is { Count: > 0 })
                        {
                            patterns[i] = "(" + string.Join(" OR ", dictExpansions.Select(SearchText.Quote)) + ")";
                            latinDictExpansions ??= new IReadOnlyList<string>?[latinTerms.Length];
                            latinDictExpansions[i] = dictExpansions;
                        }
                        else
                        {
                            patterns[i] += "*";
                        }
                        changed = true;
                    }
                }
            }
            string segProbeTable = unifiedFts ? "fts" : "fts_seg";
            string[]?[]? segBigrams = null;
            for (int i = 0; identifier == null && i < lexical.Cjk.Length; i++)
            {
                if (lexical.Cjk[i].EnumerateRunes().Count() >= 3)
                {
                    if (unifiedFts && lexBin is not null && !segPatterns[i].StartsWith('(')
                        && lexBin.ContainsTerm(LexBinIndex.ColGroupSeg, lexical.Cjk[i]))
                        continue;
                    if (lowDfCache is not null && lowDfCache.TryGetValue(patterns.Length + i, out var cachedLowCjk) && cachedLowCjk.SegIds.Length > 0)
                        continue;
                    string segProbeQ = unifiedFts ? "seg : " + segPatterns[i] : segPatterns[i];
                    if (Scalar(db, tx, $"SELECT 1 FROM {segProbeTable} WHERE {segProbeTable} MATCH $q LIMIT 1", ("$q", segProbeQ)) == null)
                    {
                        var bigrams = SearchText.CjkBigrams(lexical.Cjk[i]);
                        if (bigrams.Length >= 2)
                        {
                            segPatterns[i] = "(" + string.Join(" ", bigrams.Select(SearchText.Quote)) + ")";
                            segBigrams ??= new string[]?[lexical.Cjk.Length];
                            segBigrams[i] = bigrams;
                            changed = true;
                        }
                    }
                }
            }
            if (changed)
            {
                if (unifiedFts)
                {
                    var updatedLat = new string[patterns.Length];
                    for (int i = 0; i < patterns.Length; i++)
                    {
                        updatedLat[i] = latinDictExpansions is not null && latinDictExpansions[i] is { Count: > 0 } exp
                            ? "(" + string.Join(" OR ", exp.Select(t => "{name body} : " + SearchText.Quote(t))) + ")"
                            : "{name body} : " + patterns[i];
                    }
                    ftsPatterns = updatedLat;
                }
                else
                {
                    ftsPatterns = patterns;
                }
                if (unifiedFts)
                {
                    var updatedSeg = new string[segPatterns.Length];
                    for (int i = 0; i < segPatterns.Length; i++)
                    {
                        updatedSeg[i] = segBigrams is not null && segBigrams[i] is { } bg
                            ? "(" + string.Join(" AND ", bg.Select(b => "seg : " + SearchText.Quote(b))) + ")"
                            : "seg : " + segPatterns[i];
                    }
                    ftsSegPatterns = updatedSeg;
                }
                else
                {
                    ftsSegPatterns = segPatterns;
                }
            }
        }
        bool deferProbes = unifiedFts && identifier == null && termCount > 1 && termCount <= 12;
        if (!deferProbes)
            ApplyFuzzyProbes();

        string scope = " AND ($kind IS NULL OR f.kind=$kind) AND ($root IS NULL OR replace(f.path,char(92),'/')=$root COLLATE WINSIGHT_PATH OR substr(replace(f.path,char(92),'/'),1,length($prefix))=$prefix COLLATE WINSIGHT_PATH)";
        string maskSql = "CASE WHEN $literals='[]' THEN 0 ELSE WINSIGHT_LITERAL_MASK(s.excerpt,f.path,$literals) END";
        string? normalizedRoot = root?.Replace('\\', '/').TrimEnd('/');
        var candidateIndexByKey = new Dictionary<(long File, string Unit), int>();
        var candidateList = new List<(long File, string Unit, long Segment, double Rank, long Mask, ulong TermMask, int BestSegMatches, int BestLitMatches)>();
        var segmentInfo = new Dictionary<long, (int CandIdx, double Rank, long Mask, byte Flags, ulong TermMask)>();
        var sources = new Dictionary<long, IReadOnlyDictionary<long, SourceAnchor>>();
        bool needInfo = matchesSource != null;
        bool needAnchors = needInfo && needsSourceAnchors;
        bool hasFileAnchorsTable = schemaFlags?.HasFileAnchorsTable ?? HasTable(db, tx, "file_anchors");
        bool hasLegacyAnchors = schemaFlags?.HasLegacyInfoAnchors ?? true;
        bool joinFileAnchors = needAnchors && hasFileAnchorsTable;

        string? scopedFidsJson = null;
        if (cachedFiles is not null && (kind is not null || normalizedRoot is not null) && !needInfo && literals.Length == 0)
        {
            var scopedIds = new List<long>(Math.Min(cachedFiles.Count, 512));
            foreach (var cf in cachedFiles.Values)
            {
                if (kind is not null && !string.Equals(cf.Kind, kind, StringComparison.Ordinal)) continue;
                if (normalizedRoot is not null && !PathMatchesRootNormalized(cf.Path, normalizedRoot)) continue;
                if (authorize is not null && !authorize(cf.Path)) continue;
                scopedIds.Add(cf.Id);
            }
            if (scopedIds.Count == 0) return [];
            if (scopedIds.Count <= 2000)
                scopedFidsJson = JsonSerializer.Serialize(scopedIds);
        }

        bool canUseCachedFiles = cachedFiles is not null && !needInfo && literals.Length == 0 && (scopedFidsJson is not null || (kind is null && normalizedRoot is null));
        bool needPathFromSql = (authorize != null && !canUseCachedFiles) || matchesSource != null || literals.Length != 0;
        bool needFileJoin = needPathFromSql || needInfo || ((kind != null || normalizedRoot != null) && scopedFidsJson is null);
        string infoCol = joinFileAnchors
            ? "CASE WHEN fa.anchors_json IS NOT NULL THEN json_set(coalesce(f.info,'{}'), '$._sourceAnchorsV1', json(WINSIGHT_DECODE_TEXT(fa.anchors_json))) ELSE f.info END"
            : needAnchors ? "f.info" : needInfo ? "json_extract(f.info,'$.indexRoot')" : "NULL";
        var rootJsonCache = needInfo && !needAnchors ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
        bool hasCovering = !needInfo && (schemaFlags?.HasCoveringIndexes ?? Convert.ToInt64(Scalar(db, tx, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('ix_segments_meta','ix_files_meta')")) == 2);
        string segJoinHint = hasCovering && literals.Length == 0 ? " INDEXED BY ix_segments_meta" : "";
        string fileJoinHint = hasCovering ? " INDEXED BY ix_files_meta" : "";
        string fileJoinClause = needFileJoin
            ? " JOIN files f" + fileJoinHint + " ON f.id=s.file" + (joinFileAnchors ? " LEFT JOIN file_anchors fa ON fa.file_id=f.id" : "")
            : "";
        string whereScope = needFileJoin ? scope : "";
        string pathCol = needPathFromSql ? "f.path" : "''";
        string ftsMaskSql = literals.Length == 0 ? "0" : maskSql;
        void CollectRow(long file, long segment, double rawRank, string path, string? rawInfo, string segKind, double? loc, double? locEnd, long mask, byte litFlag, ulong knownTermMask, bool useMinRankOnMerge)
        {
            // Log compression preserves strong separation between BM25 -10 (-2.40) and -30 (-3.43),
            // fixing the old x/(1+|x|) saturation that squashed them to -0.909 vs -0.968.
            double rowRank = rawRank < 0.0
                ? -Math.Log(1.0 - rawRank)
                : rawRank / (1.0 + rawRank);
            ref var existingSeg = ref CollectionsMarshal.GetValueRefOrAddDefault(segmentInfo, segment, out bool segExists);
            if (segExists)
            {
                bool sameOrSubsetTerms = knownTermMask != 0 && (existingSeg.TermMask & knownTermMask) == knownTermMask;
                existingSeg.Rank = (useMinRankOnMerge && sameOrSubsetTerms)
                    ? Math.Min(existingSeg.Rank, rowRank)
                    : (useMinRankOnMerge ? Math.Min(existingSeg.Rank, rowRank) + 0.35 * Math.Max(existingSeg.Rank, rowRank) : existingSeg.Rank + rowRank);
                existingSeg.Mask |= mask;
                existingSeg.Flags |= litFlag;
                existingSeg.TermMask |= knownTermMask;
                return;
            }
            if (!needPathFromSql && authorize != null && string.IsNullOrEmpty(path))
            {
                if (cachedFiles is not null && cachedFiles.TryGetValue(file, out var cachedFile))
                    path = cachedFile.Path;
                else
                    path = Scalar(db, tx, "SELECT path FROM files WHERE id=$id", ("$id", file)) as string ?? "";
            }
            string? rowInfo = rawInfo;
            if (rootJsonCache is not null && !string.IsNullOrEmpty(rawInfo))
            {
                if (!rootJsonCache.TryGetValue(rawInfo, out rowInfo))
                {
                    rowInfo = JsonSerializer.Serialize(new { indexRoot = rawInfo });
                    rootJsonCache[rawInfo] = rowInfo;
                }
            }
            if (authorize != null && !authorize(path) || matchesSource != null && !matchesSource(path, rowInfo, segment))
            {
                segmentInfo.Remove(segment);
                return;
            }
            SourceAnchor? source = null;
            if (needAnchors)
            {
                if (!sources.TryGetValue(file, out var anchors)) sources[file] = anchors = ReadAnchors(rawInfo);
                source = anchors.GetValueOrDefault(segment);
            }
            string unit;
            if (source is not null)
            {
                var locVal = source.Location;
                unit = locVal.Type is "text" or "image"
                    ? "file"
                    : $"{locVal.Type}:{locVal.Page}:{locVal.Paragraph}:{locVal.Sheet}:{locVal.Range}:{locVal.Part}";
            }
            else
            {
                unit = segKind is "name" or "chunk"
                    ? "file"
                    : $"{segKind}:{loc}:{locEnd}";
            }
            var key = (file, unit);
            ref int candIdx = ref CollectionsMarshal.GetValueRefOrAddDefault(candidateIndexByKey, key, out bool candExists);
            if (!candExists)
            {
                candIdx = candidateList.Count;
                candidateList.Add((file, unit, -1, 0, 0, 0UL, 0, 0));
            }
            // BM25 contributions are additive per term, so a query split across two indexes sums their scores.
            existingSeg = (candIdx, rowRank, mask, litFlag, knownTermMask);
        }
        void Collect(SqliteDataReader rows, byte litFlag, ulong knownTermMask, bool useMinRankOnMerge = false)
        {
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                CollectRow(
                    rows.GetInt64(0),
                    rows.GetInt64(1),
                    rows.GetDouble(2),
                    needPathFromSql ? rows.GetString(3) : "",
                    needInfo ? Text(rows, 4) : null,
                    rows.GetString(5),
                    Number(rows, 6),
                    Number(rows, 7),
                    literals.Length == 0 ? 0L : rows.GetInt64(8),
                    litFlag,
                    knownTermMask,
                    useMinRankOnMerge);
            }
        }
        int candCap = Math.Clamp(limit * 16, 1200, 4000);
        int andCap = (!needFileJoin && literals.Length == 0 && scopedFidsJson is null) ? Math.Clamp(limit * 6, 400, 2000) : candCap;
        int tierTarget = fileResults ? limit : Math.Min(limit, 48);
        bool usedAndFastPath = false;
        bool usedPairwiseFastPath = false;
        ulong fullTermMask = termCount >= 64 ? ulong.MaxValue : (1UL << termCount) - 1;
        int EligibleCandidateCount()
        {
            if (literals.Length == 0) return candidateList.Count;
            var eligibleCands = new HashSet<int>();
            foreach (var (_, info) in segmentInfo)
                if (info.Mask == requiredMask) eligibleCands.Add(info.CandIdx);
            return eligibleCands.Count;
        }
        void ResetCollected()
        {
            segmentInfo.Clear();
            candidateList.Clear();
            candidateIndexByKey.Clear();
            sources.Clear();
        }
        string coveringSegHint = hasCovering ? " INDEXED BY ix_segments_meta" : "";
        string BuildUnifiedFtsSql() => scopedFidsJson is not null
            ? "SELECT s.file,s.id,bm25(fts,3.0,1.0,1.0) AS r,'',NULL,s.kind,s.loc,s.loc_end,0 FROM fts " +
              "JOIN segments s" + coveringSegHint + " ON s.id=fts.rowid WHERE fts MATCH $q AND s.file IN (SELECT value FROM json_each($scopedFids)) ORDER BY r LIMIT $cap"
            : !needFileJoin
            ? "WITH top_fts AS (SELECT rowid AS seg_id, bm25(fts,3.0,1.0,1.0) AS r FROM fts WHERE fts MATCH $q ORDER BY r LIMIT $cap) " +
              "SELECT s.file,s.id,t.r,'',NULL,s.kind,s.loc,s.loc_end,0 FROM top_fts t JOIN segments s" + segJoinHint + " ON s.id=t.seg_id"
            : whereScope.Length == 0
            ? "WITH top_fts AS (SELECT rowid AS seg_id, bm25(fts,3.0,1.0,1.0) AS r FROM fts WHERE fts MATCH $q ORDER BY r LIMIT $cap) " +
              "SELECT s.file,s.id,t.r," + pathCol + "," + infoCol + ",s.kind,s.loc,s.loc_end," + ftsMaskSql + " FROM top_fts t JOIN segments s" + segJoinHint + " ON s.id=t.seg_id" + fileJoinClause
            : literals.Length > 0 && hasCovering
            ? "WITH scoped_top AS (SELECT s.id AS seg_id,s.file,bm25(fts,3.0,1.0,1.0) AS r,f.path,s.kind,s.loc,s.loc_end FROM fts " +
              "JOIN segments s INDEXED BY ix_segments_meta ON s.id=fts.rowid JOIN files f INDEXED BY ix_files_meta ON f.id=s.file " +
              "WHERE fts MATCH $q" + whereScope + " ORDER BY r LIMIT $cap) " +
              "SELECT t.file,t.seg_id,t.r,t.path,NULL,t.kind,t.loc,t.loc_end,WINSIGHT_LITERAL_MASK(s2.excerpt,t.path,$literals) FROM scoped_top t JOIN segments s2 ON s2.id=t.seg_id"
            : "SELECT s.file,s.id,bm25(fts,3.0,1.0,1.0) AS r," + pathCol + "," + infoCol + ",s.kind,s.loc,s.loc_end," + ftsMaskSql + " FROM fts " +
              "JOIN segments s" + segJoinHint + " ON s.id=fts.rowid" + fileJoinClause + " WHERE fts MATCH $q" + whereScope + " ORDER BY r LIMIT $cap";

        if (unifiedFts)
        {
            bool usedLexBinSingleFastPath = false;
            bool lexCompletedExactAnd = false;
            bool lexMetaLoaded = false;
            long cachedDbLexEpoch = 0;
            long cachedDbMaxSegId = 0;
            bool cachedLexFresh = false;
            bool EnsureLexFresh()
            {
                if (lexMetaLoaded)
                    return cachedLexFresh;
                lexMetaLoaded = true;
                if (lexBin is null)
                    return false;
                cachedDbLexEpoch = ReadLexEpoch(db, tx);
                cachedDbMaxSegId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments") ?? 0L);
                cachedLexFresh = cachedDbLexEpoch >= lexBin.LexEpoch
                    && cachedDbMaxSegId >= lexBin.MaxIndexedSegId
                    && (cachedDbMaxSegId - lexBin.MaxIndexedSegId) <= LexBinIndex.MaxDeltaSegSpan;
                return cachedLexFresh;
            }

            bool TryDescribeTerm(int ord, out byte colGroup, out string rawTerm, out string ftsExpr, out bool canPullExact)
            {
                if (ord < patterns.Length)
                {
                    colGroup = LexBinIndex.ColGroupNameBody;
                    string baseTerm = ord < latinTerms.Length ? latinTerms[ord] : string.Empty;
                    rawTerm = baseTerm.Length > 0 ? ResolveLexTerm(lexBin, LexBinIndex.ColGroupNameBody, baseTerm) : string.Empty;
                    ftsExpr = ftsPatterns[ord];
                    canPullExact = !patterns[ord].EndsWith('*') && !patterns[ord].StartsWith('(') && rawTerm.Length > 0;
                    return true;
                }
                int cjkIdx = ord - patterns.Length;
                colGroup = LexBinIndex.ColGroupSeg;
                rawTerm = cjkIdx < lexical.Cjk.Length ? lexical.Cjk[cjkIdx] : string.Empty;
                ftsExpr = ftsSegPatterns[cjkIdx];
                canPullExact = !segPatterns[cjkIdx].StartsWith('(') && rawTerm.Length > 0;
                return true;
            }

            LexHydrationCache.SubqueryPostings? PullLowDfTerm(int ord, string ftsExpr)
            {
                lowDfCache ??= new Dictionary<int, LexHydrationCache.SubqueryPostings>();
                if (lowDfCache.TryGetValue(ord, out var localHit))
                    return localHit;

                var cacheKey = new LexHydrationCache.SubqueryKey(cachedDbLexEpoch, cachedDbMaxSegId, 1, 0, ftsExpr);
                if (hotCaches is not null && hotCaches.Subqueries.TryGet(cacheKey, out var cached))
                {
                    lowDfCache[ord] = cached;
                    return cached;
                }

                int maxPull = (lexBin?.MinDf ?? LexBinIndex.DefaultMinDf) + 1024;
                var segList = new List<long>(256);
                var scList = new List<double>(256);
                long lastSid = long.MinValue;
                bool needSort = false;
                using (var pCmd = Command(db, tx, "SELECT rowid, -bm25(fts,3.0,1.0,1.0) FROM fts WHERE fts MATCH $q LIMIT $maxPull",
                    ("$q", ftsExpr), ("$maxPull", maxPull + 1)))
                using (var pr = pCmd.ExecuteReader())
                {
                    int fetchedRows = 0;
                    while (pr.Read())
                    {
                        if ((fetchedRows & 255) == 0)
                            ct.ThrowIfCancellationRequested();
                        if (++fetchedRows > maxPull)
                            return null;
                        long sid = pr.GetInt64(0);
                        double pos = pr.GetDouble(1);
                        if (sid <= 0 || !double.IsFinite(pos) || pos <= 0)
                            continue;
                        if (sid <= lastSid) needSort = true;
                        lastSid = sid;
                        segList.Add(sid);
                        scList.Add(pos);
                    }
                }
                var segArr = segList.ToArray();
                var scArr = scList.ToArray();
                if (needSort && segArr.Length > 1)
                    Array.Sort(segArr, scArr);
                var resultPostings = new LexHydrationCache.SubqueryPostings(segArr, scArr);
                lowDfCache[ord] = resultPostings;
                hotCaches?.TryPutSubquery(cacheKey, segArr, scArr);
                return resultPostings;
            }

            Dictionary<long, (long File, string Kind, double? Loc, double? LocEnd)>? segMetaCache = null;
            void HydrateLexHitsRange(List<(long SegId, double PositiveBm25)> hits, int start, int count, byte lexFlags, ulong termMask)
            {
                if (count <= 0) return;
                segMetaCache ??= new Dictionary<long, (long, string, double?, double?)>(Math.Max(256, count));
                List<long>? missingSegIds = null;
                for (int i = 0; i < count; i++)
                {
                    long sid = hits[start + i].SegId;
                    if (!segMetaCache.ContainsKey(sid))
                    {
                        if (hotCaches is not null && hotCaches.SegmentRows.TryGet(sid, out var cachedRow))
                        {
                            segMetaCache[sid] = (cachedRow.FileId, cachedRow.Segment.Kind, cachedRow.Segment.Location, cachedRow.Segment.LocationEnd);
                        }
                        else if (metaMmap is not null && metaMmap.TryLookup(sid, out long mf, out string mk, out double? mloc, out double? mlocEnd))
                        {
                            segMetaCache[sid] = (mf, mk, mloc, mlocEnd);
                        }
                        else
                        {
                            missingSegIds ??= new List<long>(count - i);
                            missingSegIds.Add(sid);
                        }
                    }
                }
                if (missingSegIds is { Count: > 0 })
                {
                    missingSegIds.Sort();
                    var segIdsJson = JsonSerializer.Serialize(missingSegIds);
                    using var hCmd = Command(db, tx,
                        "SELECT s.file,s.id,s.kind,s.loc,s.loc_end FROM segments s" + segJoinHint + " WHERE s.id IN (SELECT value FROM json_each($segIds))",
                        ("$segIds", segIdsJson));
                    using var hRows = hCmd.ExecuteReader();
                    while (hRows.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        segMetaCache[hRows.GetInt64(1)] = (hRows.GetInt64(0), hRows.GetString(2), Number(hRows, 3), Number(hRows, 4));
                    }
                }
                for (int i = 0; i < count; i++)
                {
                    var (sid, posScore) = hits[start + i];
                    if (!segMetaCache.TryGetValue(sid, out var meta))
                        continue;
                    CollectRow(meta.File, sid, -posScore, "", null, meta.Kind, meta.Loc, meta.LocEnd, 0L, lexFlags, termMask, useMinRankOnMerge: true);
                }
            }

            List<(long SegId, double PositiveBm25)>? RunHybridConjunction(
                ReadOnlySpan<int> ordinals,
                int cap,
                out bool anyZeroLowDfTerm,
                out bool usedLowDfPull)
            {
                anyZeroLowDfTerm = false;
                usedLowDfPull = false;
                if (lexBin is null || ordinals.Length == 0 || !EnsureLexFresh())
                    return null;

                bool allowLowDfPull = lexBin.Version >= LexBinIndex.CurrentVersion && lexBin.MinDf <= 10_000;
                var lexTermsList = new List<(byte ColGroup, string Term, string FtsExpr)>(ordinals.Length);
                var lowDfOrds = new List<(int Ord, string FtsExpr)>(ordinals.Length);
                for (int i = 0; i < ordinals.Length; i++)
                {
                    int ord = ordinals[i];
                    TryDescribeTerm(ord, out byte colGroup, out string rawTerm, out string ftsExpr, out bool canPullExact);
                    if (!canPullExact)
                        return null;
                    if (lexBin.ContainsTerm(colGroup, rawTerm))
                        lexTermsList.Add((colGroup, rawTerm, ftsExpr));
                    else if (allowLowDfPull)
                        lowDfOrds.Add((ord, ftsExpr));
                    else
                        return null;
                }

                usedLowDfPull = lowDfOrds.Count > 0;

                if (ordinals.Length == 1 && lowDfOrds.Count == 1)
                {
                    var p = PullLowDfTerm(lowDfOrds[0].Ord, lowDfOrds[0].FtsExpr);
                    if (p is null)
                        return null;
                    if (p.SegIds.Length == 0)
                    {
                        anyZeroLowDfTerm = true;
                        return [];
                    }
                    var singleList = new List<(long SegId, double PositiveBm25)>(p.SegIds.Length);
                    for (int i = 0; i < p.SegIds.Length; i++)
                        singleList.Add((p.SegIds[i], p.Scores[i]));
                    singleList.Sort(static (a, b) =>
                    {
                        int cmp = b.PositiveBm25.CompareTo(a.PositiveBm25);
                        return cmp != 0 ? cmp : a.SegId.CompareTo(b.SegId);
                    });
                    if (singleList.Count > cap)
                        singleList.RemoveRange(cap, singleList.Count - cap);
                    return singleList;
                }

                if (lowDfOrds.Count == 0)
                {
                    var lexArr = new (byte ColGroup, string Term)[lexTermsList.Count];
                    for (int i = 0; i < lexTermsList.Count; i++)
                        lexArr[i] = (lexTermsList[i].ColGroup, lexTermsList[i].Term);

                    List<(long SegId, double PositiveBm25)> mergedHits = lexArr.Length == 1
                        ? lexBin.QuerySingleTerm(lexArr[0].ColGroup, lexArr[0].Term, cap, ct)
                        : lexBin.QueryConjunctionBmwArray(lexArr, cap, ct);

                    if (cachedDbMaxSegId > lexBin.MaxIndexedSegId)
                    {
                        string deltaMatch = lexTermsList.Count == 1
                            ? lexTermsList[0].FtsExpr
                            : string.Join(" AND ", lexTermsList.Select(t => t.FtsExpr));
                        var deltaScoreMap = new Dictionary<long, double>(mergedHits.Count + 16);
                        foreach (var (sid, sc) in mergedHits)
                            deltaScoreMap[sid] = sc;

                        using var dCmd = Command(db, tx,
                            "SELECT rowid, -bm25(fts,3.0,1.0,1.0) FROM fts WHERE fts MATCH $q AND rowid > $maxLexId ORDER BY bm25(fts,3.0,1.0,1.0) LIMIT $cap",
                            ("$q", deltaMatch), ("$maxLexId", lexBin.MaxIndexedSegId), ("$cap", cap));
                        using var dr = dCmd.ExecuteReader();
                        while (dr.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            long rSid = dr.GetInt64(0);
                            double rPos = dr.GetDouble(1);
                            if (rSid > 0 && double.IsFinite(rPos) && rPos > 0)
                                deltaScoreMap[rSid] = rPos;
                        }
                        if (deltaScoreMap.Count != mergedHits.Count || deltaScoreMap.Count > 0)
                        {
                            mergedHits = new List<(long SegId, double PositiveBm25)>(deltaScoreMap.Count);
                            foreach (var kv in deltaScoreMap)
                                mergedHits.Add((kv.Key, kv.Value));
                            mergedHits.Sort(static (a, b) =>
                            {
                                int cmp = b.PositiveBm25.CompareTo(a.PositiveBm25);
                                return cmp != 0 ? cmp : a.SegId.CompareTo(b.SegId);
                            });
                            if (mergedHits.Count > cap)
                                mergedHits.RemoveRange(cap, mergedHits.Count - cap);
                        }
                    }
                    return mergedHits;
                }

                // Mixed low-DF (< MinDf) + high-DF (LexBin) conjunction: check subquery cache first.
                var canonParts = new string[ordinals.Length];
                for (int i = 0; i < ordinals.Length; i++)
                {
                    TryDescribeTerm(ordinals[i], out byte cg, out string rt, out _, out _);
                    canonParts[i] = $"{cg}:{rt}";
                }
                Array.Sort(canonParts, StringComparer.Ordinal);
                string conjKey = string.Join('\0', canonParts);
                var conjCacheKey = new LexHydrationCache.SubqueryKey(cachedDbLexEpoch, cachedDbMaxSegId, 2, cap, conjKey);
                if (hotCaches is not null && hotCaches.Subqueries.TryGet(conjCacheKey, out var cachedConj))
                {
                    var cachedRes = new List<(long SegId, double PositiveBm25)>(cachedConj.SegIds.Length);
                    for (int i = 0; i < cachedConj.SegIds.Length; i++)
                        cachedRes.Add((cachedConj.SegIds[i], cachedConj.Scores[i]));
                    return cachedRes;
                }

                var pulledLists = new List<LexHydrationCache.SubqueryPostings>(lowDfOrds.Count);
                foreach (var (ord, ftsExpr) in lowDfOrds)
                {
                    var p = PullLowDfTerm(ord, ftsExpr);
                    if (p is null)
                        return null;
                    if (p.SegIds.Length == 0)
                    {
                        anyZeroLowDfTerm = true;
                        return [];
                    }
                    pulledLists.Add(p);
                }
                pulledLists.Sort(static (a, b) => a.SegIds.Length.CompareTo(b.SegIds.Length));

                long[] curSids = pulledLists[0].SegIds;
                double[] curScores = pulledLists[0].Scores;
                int curLen = curSids.Length;
                for (int li = 1; li < pulledLists.Count && curLen > 0; li++)
                {
                    var next = pulledLists[li];
                    var nextSids = next.SegIds;
                    var nextScores = next.Scores;
                    var outSids = new long[Math.Min(curLen, nextSids.Length)];
                    var outScores = new double[outSids.Length];
                    int i0 = 0, i1 = 0, outIdx = 0;
                    while (i0 < curLen && i1 < nextSids.Length)
                    {
                        long s0 = curSids[i0], s1 = nextSids[i1];
                        if (s0 < s1) i0++;
                        else if (s1 < s0) i1++;
                        else
                        {
                            outSids[outIdx] = s0;
                            outScores[outIdx] = curScores[i0] + nextScores[i1];
                            outIdx++;
                            i0++;
                            i1++;
                        }
                    }
                    curSids = outSids;
                    curScores = outScores;
                    curLen = outIdx;
                }
                if (curLen == 0)
                    return [];

                List<(long SegId, double PositiveBm25)> combined;
                if (lexTermsList.Count == 0)
                {
                    combined = new List<(long SegId, double PositiveBm25)>(curLen);
                    for (int i = 0; i < curLen; i++)
                        combined.Add((curSids[i], curScores[i]));
                }
                else
                {
                    long maxLexSegId = lexBin.MaxIndexedSegId;
                    int splitIdx = curLen;
                    if (cachedDbMaxSegId > maxLexSegId)
                    {
                        splitIdx = Array.BinarySearch(curSids, 0, curLen, maxLexSegId);
                        splitIdx = splitIdx >= 0 ? splitIdx + 1 : ~splitIdx;
                    }
                    combined = new List<(long SegId, double PositiveBm25)>(Math.Min(curLen, cap));
                    if (splitIdx > 0)
                    {
                        var baseSids = curSids.AsSpan(0, splitIdx).ToArray();
                        var baseScores = curScores.AsSpan(0, splitIdx).ToArray();
                        int baseCount = baseSids.Length;
                        for (int ti = 0; ti < lexTermsList.Count && baseCount > 0; ti++)
                        {
                            var matched = lexBin.IntersectSegIdsWithScores(
                                lexTermsList[ti].ColGroup,
                                lexTermsList[ti].Term,
                                baseSids.AsSpan(0, baseCount),
                                baseScores.AsSpan(0, baseCount),
                                ct);
                            baseCount = matched.Count;
                            for (int mi = 0; mi < baseCount; mi++)
                            {
                                baseSids[mi] = matched[mi].SegId;
                                baseScores[mi] = matched[mi].Score;
                            }
                        }
                        for (int mi = 0; mi < baseCount; mi++)
                            combined.Add((baseSids[mi], baseScores[mi]));
                    }
                    if (splitIdx < curLen)
                    {
                        int deltaCount = curLen - splitIdx;
                        var deltaMap = new Dictionary<long, double>(deltaCount);
                        var deltaIds = new long[deltaCount];
                        for (int di = 0; di < deltaCount; di++)
                        {
                            long sid = curSids[splitIdx + di];
                            deltaIds[di] = sid;
                            deltaMap[sid] = curScores[splitIdx + di];
                        }
                        string deltaMatch = lexTermsList.Count == 1
                            ? lexTermsList[0].FtsExpr
                            : string.Join(" AND ", lexTermsList.Select(t => t.FtsExpr));
                        var deltaIdsJson = JsonSerializer.Serialize(deltaIds);
                        using var dc = Command(db, tx,
                            "SELECT rowid, -bm25(fts,3.0,1.0,1.0) FROM fts WHERE fts MATCH $q AND rowid IN (SELECT value FROM json_each($ids))",
                            ("$q", deltaMatch), ("$ids", deltaIdsJson));
                        using var dr = dc.ExecuteReader();
                        while (dr.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            long sid = dr.GetInt64(0);
                            double pos = dr.GetDouble(1);
                            if (deltaMap.TryGetValue(sid, out double baseSc) && double.IsFinite(pos) && pos > 0)
                                combined.Add((sid, baseSc + pos));
                        }
                    }
                }

                if (combined.Count == 0)
                    return combined;

                combined.Sort(static (a, b) =>
                {
                    int cmp = b.PositiveBm25.CompareTo(a.PositiveBm25);
                    return cmp != 0 ? cmp : a.SegId.CompareTo(b.SegId);
                });
                if (combined.Count > cap)
                    combined.RemoveRange(cap, combined.Count - cap);

                if (hotCaches is not null)
                {
                    var cacheSids = new long[combined.Count];
                    var cacheScores = new double[combined.Count];
                    for (int i = 0; i < combined.Count; i++)
                    {
                        cacheSids[i] = combined[i].SegId;
                        cacheScores[i] = combined[i].PositiveBm25;
                    }
                    hotCaches.TryPutSubquery(conjCacheKey, cacheSids, cacheScores);
                }
                return combined;
            }

            bool usedLexBinAndAny = false;
            if (lexBin is not null
                && literals.Length == 0
                && identifier is null
                && scopedFidsJson is null
                && !needFileJoin
                && matchesSource is null
                && termCount is >= 1 and <= 12)
            {
                bool singleTermInLex = termCount == 1
                    && TryDescribeTerm(0, out byte sCg, out string sRaw, out _, out bool sExact)
                    && sExact && lexBin.ContainsTerm(sCg, sRaw);
                int lexCap = termCount == 1
                    ? (singleTermInLex ? Math.Min(candCap, lexBin.TopKCount) : candCap)
                    : andCap;
                if (termCount == 1 && singleTermInLex && limit > lexBin.TopKCount)
                {
                    if (trace is not null) trace.LexBinSingleGateBlocked = true;
                }
                else
                {
                    Span<int> allOrds = termCount <= 12 ? stackalloc int[termCount] : new int[termCount];
                    for (int i = 0; i < termCount; i++) allOrds[i] = i;
                    var mergedHits = RunHybridConjunction(allOrds, lexCap, out _, out bool usedLowDfPull);
                    if (mergedHits is not null)
                    {
                        if (mergedHits.Count == 0)
                        {
                            if (termCount == 1)
                            {
                                if (singleTermInLex)
                                {
                                    usedLexBinSingleFastPath = true;
                                    if (trace is not null) trace.FindWordsBranch = "lexbin_single";
                                }
                            }
                            else
                            {
                                lexCompletedExactAnd = true;
                            }
                        }
                        else
                        {
                            byte lexFlags = (byte)((patterns.Length > 0 ? 1 : 0) | (segPatterns.Length > 0 ? 2 : 0));
                            int hydratedAttempted;
                            if (termCount == 1 && fileResults)
                            {
                                int initialBatch = Math.Min(mergedHits.Count, Math.Clamp(limit * 4, 240, lexCap));
                                while (initialBatch < mergedHits.Count && mergedHits[initialBatch].PositiveBm25 == mergedHits[initialBatch - 1].PositiveBm25)
                                    initialBatch++;
                                HydrateLexHitsRange(mergedHits, 0, initialBatch, lexFlags, fullTermMask);
                                hydratedAttempted = initialBatch;
                                if (initialBatch < mergedHits.Count && EligibleCandidateCount() < limit)
                                {
                                    HydrateLexHitsRange(mergedHits, initialBatch, mergedHits.Count - initialBatch, lexFlags, fullTermMask);
                                    hydratedAttempted = mergedHits.Count;
                                }
                            }
                            else
                            {
                                HydrateLexHitsRange(mergedHits, 0, mergedHits.Count, lexFlags, fullTermMask);
                                hydratedAttempted = mergedHits.Count;
                            }

                            int survived = segmentInfo.Count;
                            if (survived < (hydratedAttempted * 3) / 4 && EligibleCandidateCount() < tierTarget)
                            {
                                ResetCollected();
                            }
                            else if (termCount == 1)
                            {
                                usedLexBinSingleFastPath = true;
                                if (trace is not null) trace.FindWordsBranch = singleTermInLex ? "lexbin_single" : "lexbin_lowdf_single";
                            }
                            else if (EligibleCandidateCount() >= tierTarget)
                            {
                                usedAndFastPath = true;
                                usedLexBinAndAny = usedLowDfPull;
                                if (trace is not null) trace.FindWordsBranch = usedLexBinAndAny ? "lexbin_hybrid_and" : "lexbin_and";
                            }
                            else if (survived == hydratedAttempted)
                            {
                                lexCompletedExactAnd = true;
                            }
                        }
                    }
                }
            }

            if (!usedLexBinSingleFastPath && !usedAndFastPath && !lexCompletedExactAnd && termCount > 1 && termCount <= 12)
            {
                var allAndPatterns = new string[ftsPatterns.Length + ftsSegPatterns.Length];
                ftsPatterns.CopyTo(allAndPatterns, 0);
                ftsSegPatterns.CopyTo(allAndPatterns, ftsPatterns.Length);
                using var andCmd = Command(db, tx, BuildUnifiedFtsSql(),
                    ("$literals", literalJson), ("$q", string.Join(" AND ", allAndPatterns)), ("$kind", kind), ("$root", normalizedRoot), ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"), ("$scopedFids", (object?)scopedFidsJson ?? DBNull.Value), ("$cap", andCap));
                using var andRows = andCmd.ExecuteReader();
                byte andFlags = (byte)((patterns.Length > 0 ? 1 : 0) | (segPatterns.Length > 0 ? 2 : 0));
                Collect(andRows, andFlags, fullTermMask, useMinRankOnMerge: true);
                if (EligibleCandidateCount() >= tierTarget)
                {
                    usedAndFastPath = true;
                    if (trace is not null) trace.FindWordsBranch = "fts_and";
                }
            }
            if (!usedLexBinSingleFastPath && !usedAndFastPath)
            {
                if (deferProbes) ApplyFuzzyProbes();
                int minRequiredTerms = minCoverage > 0
                    ? Math.Max(1, (int)Math.Ceiling(Math.Min(termCount, 64) * minCoverage - 1e-9))
                    : 1;
                var allCombinedPatterns = new string[ftsPatterns.Length + ftsSegPatterns.Length];
                ftsPatterns.CopyTo(allCombinedPatterns, 0);
                ftsSegPatterns.CopyTo(allCombinedPatterns, ftsPatterns.Length);
                bool canRunInMemPairs = lexBin is not null
                    && literals.Length == 0 && identifier is null
                    && scopedFidsJson is null && !needFileJoin && matchesSource is null
                    && EnsureLexFresh();

                if (minRequiredTerms >= 2 && termCount is >= 3 and <= 5 && literals.Length == 0 && identifier == null)
                {
                    int subCap = Math.Clamp(limit * 3, 120, 600);
                    bool allPairsInMem = canRunInMemPairs;
                    Span<int> pairOrds = stackalloc int[2];
                    for (int i = 0; i < termCount - 1; i++)
                    {
                        for (int j = i + 1; j < termCount; j++)
                        {
                            ct.ThrowIfCancellationRequested();
                            ulong pairMask = (1UL << i) | (1UL << j);
                            byte pairFlags = (byte)((i < patterns.Length || j < patterns.Length ? 1 : 0)
                                | (i >= patterns.Length || j >= patterns.Length ? 2 : 0));
                            List<(long SegId, double PositiveBm25)>? memPairHits = null;
                            if (canRunInMemPairs)
                            {
                                pairOrds[0] = i; pairOrds[1] = j;
                                memPairHits = RunHybridConjunction(pairOrds, subCap, out _, out _);
                            }
                            if (memPairHits is not null)
                            {
                                HydrateLexHitsRange(memPairHits, 0, memPairHits.Count, pairFlags, pairMask);
                            }
                            else
                            {
                                allPairsInMem = false;
                                using var pairCmd = Command(db, tx, BuildUnifiedFtsSql(),
                                    ("$literals", literalJson),
                                    ("$q", allCombinedPatterns[i] + " AND " + allCombinedPatterns[j]),
                                    ("$kind", kind),
                                    ("$root", normalizedRoot),
                                    ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"),
                                    ("$scopedFids", (object?)scopedFidsJson ?? DBNull.Value),
                                    ("$cap", subCap));
                                using var pairRows = pairCmd.ExecuteReader();
                                Collect(pairRows, pairFlags, pairMask, useMinRankOnMerge: true);
                            }
                        }
                    }
                    if (EligibleCandidateCount() >= tierTarget)
                    {
                        usedPairwiseFastPath = true;
                        if (trace is not null) trace.FindWordsBranch = allPairsInMem ? "lexbin_pairwise" : "fts_pairwise";
                    }
                }

                if (!usedPairwiseFastPath)
                {
                    bool usedSelectiveOr = false;
                    if (termCount >= 6 && literals.Length == 0 && identifier == null)
                    {
                        bool fineGrainedLexBin = lexBin is not null && lexBin.MinDf <= 1_000;
                        var rankedTerms = new (int Ord, int SortBucket, int Df, int Len, string Pattern, byte Flag)[termCount];
                        for (int i = 0; i < patterns.Length; i++)
                        {
                            int rawDf = lexBin is not null && !patterns[i].EndsWith('*') && !patterns[i].StartsWith('(')
                                ? lexBin.GetTermDf(LexBinIndex.ColGroupNameBody, ResolveLexTerm(lexBin, LexBinIndex.ColGroupNameBody, latinTerms[i]))
                                : 0;
                            int bucket;
                            if (lexBin is null)
                                bucket = 1;
                            else if (fineGrainedLexBin)
                                bucket = rawDf == 0 ? 0 : 1;
                            else
                                bucket = rawDf is > 0 and < 30_000 ? 0 : rawDf == 0 ? 1 : 2;
                            rankedTerms[i] = (i, bucket, rawDf > 0 ? rawDf : int.MaxValue, latinTerms[i].Length, ftsPatterns[i], 1);
                        }
                        for (int i = 0; i < segPatterns.Length; i++)
                        {
                            int ord = patterns.Length + i;
                            string cjkRaw = lexical.Cjk[i];
                            int rawDf = lexBin is not null && !segPatterns[i].StartsWith('(')
                                ? lexBin.GetTermDf(LexBinIndex.ColGroupSeg, cjkRaw)
                                : 0;
                            int bucket;
                            if (lexBin is null)
                                bucket = 1;
                            else if (fineGrainedLexBin)
                                bucket = rawDf == 0 ? 0 : 1;
                            else
                                bucket = rawDf is > 0 and < 30_000 ? 0 : rawDf == 0 ? 1 : 2;
                            rankedTerms[ord] = (ord, bucket, rawDf > 0 ? rawDf : int.MaxValue, cjkRaw.Length, ftsSegPatterns[i], 2);
                        }
                        Array.Sort(rankedTerms, static (a, b) =>
                        {
                            int cmp = a.SortBucket.CompareTo(b.SortBucket);
                            if (cmp != 0) return cmp;
                            cmp = a.Df.CompareTo(b.Df);
                            if (cmp != 0) return cmp;
                            return b.Len.CompareTo(a.Len);
                        });
                        int selectiveGoal = Math.Min(tierTarget, Math.Max(limit, 24));
                        int topPairTerms = Math.Min(4, termCount);
                        int pairCap = Math.Clamp(limit * 3, 120, 400);
                        int pairsRun = 0;
                        bool pairDone = false;
                        bool allSelPairsInMem = canRunInMemPairs;
                        Span<int> selPairOrds = stackalloc int[2];
                        for (int i = 0; i < topPairTerms - 1 && !pairDone; i++)
                        {
                            for (int j = i + 1; j < topPairTerms; j++)
                            {
                                ct.ThrowIfCancellationRequested();
                                ulong pairMask = (rankedTerms[i].Ord < 64 ? 1UL << rankedTerms[i].Ord : 0UL)
                                    | (rankedTerms[j].Ord < 64 ? 1UL << rankedTerms[j].Ord : 0UL);
                                byte pairFlags = (byte)(rankedTerms[i].Flag | rankedTerms[j].Flag);
                                List<(long SegId, double PositiveBm25)>? memSelHits = null;
                                if (canRunInMemPairs)
                                {
                                    selPairOrds[0] = rankedTerms[i].Ord;
                                    selPairOrds[1] = rankedTerms[j].Ord;
                                    memSelHits = RunHybridConjunction(selPairOrds, pairCap, out _, out _);
                                }
                                if (memSelHits is not null)
                                {
                                    HydrateLexHitsRange(memSelHits, 0, memSelHits.Count, pairFlags == 3 ? (byte)0 : pairFlags, pairMask);
                                }
                                else
                                {
                                    allSelPairsInMem = false;
                                    using var pairCmd = Command(db, tx, BuildUnifiedFtsSql(),
                                        ("$literals", literalJson),
                                        ("$q", rankedTerms[i].Pattern + " AND " + rankedTerms[j].Pattern),
                                        ("$kind", kind),
                                        ("$root", normalizedRoot),
                                        ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"),
                                        ("$scopedFids", (object?)scopedFidsJson ?? DBNull.Value),
                                        ("$cap", pairCap));
                                    using var pairRows = pairCmd.ExecuteReader();
                                    Collect(pairRows, pairFlags == 3 ? (byte)0 : pairFlags, pairMask, useMinRankOnMerge: true);
                                }
                                pairsRun++;
                                if (pairsRun >= 3 && EligibleCandidateCount() >= selectiveGoal)
                                {
                                    usedSelectiveOr = true;
                                    if (trace is not null) trace.FindWordsBranch = allSelPairsInMem ? "lexbin_selective_pairs" : "fts_selective_pairs";
                                    pairDone = true;
                                    break;
                                }
                            }
                        }
                        if (!usedSelectiveOr && EligibleCandidateCount() >= selectiveGoal)
                        {
                            usedSelectiveOr = true;
                            if (trace is not null) trace.FindWordsBranch = allSelPairsInMem ? "lexbin_selective_pairs" : "fts_selective_pairs";
                        }
                        if (!usedSelectiveOr)
                        {
                            int subsetCount = Math.Min(4, termCount);
                            var subsetPatterns = new string[subsetCount];
                            byte subsetFlags = 0;
                            for (int i = 0; i < subsetCount; i++)
                            {
                                subsetPatterns[i] = rankedTerms[i].Pattern;
                                subsetFlags |= rankedTerms[i].Flag;
                            }
                            using var subCmd = Command(db, tx, BuildUnifiedFtsSql(),
                                ("$literals", literalJson),
                                ("$q", string.Join(" OR ", subsetPatterns)),
                                ("$kind", kind),
                                ("$root", normalizedRoot),
                                ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"),
                                ("$scopedFids", (object?)scopedFidsJson ?? DBNull.Value),
                                ("$cap", candCap));
                            using var subRows = subCmd.ExecuteReader();
                            Collect(subRows, subsetFlags == 3 ? (byte)0 : subsetFlags, 0UL, useMinRankOnMerge: true);
                            if (EligibleCandidateCount() >= selectiveGoal)
                            {
                                usedSelectiveOr = true;
                                if (trace is not null) trace.FindWordsBranch = "fts_selective_or";
                            }
                            else
                                ResetCollected();
                        }
                    }

                    if (!usedSelectiveOr)
                    {
                        if (trace is not null) trace.FindWordsBranch = "fts_or";
                        using var cmd = Command(db, tx, BuildUnifiedFtsSql(),
                            ("$literals", literalJson), ("$q", string.Join(" OR ", allCombinedPatterns)), ("$kind", kind), ("$root", normalizedRoot), ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"), ("$scopedFids", (object?)scopedFidsJson ?? DBNull.Value), ("$cap", candCap));
                        using var rows = cmd.ExecuteReader();
                        byte orFlags = (byte)(segPatterns.Length == 0 ? 1 : patterns.Length == 0 ? 2 : 0);
                        Collect(rows, orFlags, termCount == 1 ? 1UL : 0UL, useMinRankOnMerge: true);
                    }
                }
            }
        }
        else
        {
            if (trace is not null) trace.FindWordsBranch = "legacy_fts";
            if (patterns.Length > 1 && segPatterns.Length == 0 && patterns.Length <= 8)
            {
                using var andCmd = Command(db, tx, "SELECT s.file,s.id,bm25(fts,3.0,1.0)," + pathCol + "," + infoCol + ",s.kind,s.loc,s.loc_end," + ftsMaskSql + " FROM fts " +
                    "JOIN segments s" + segJoinHint + " ON s.id=fts.rowid" + fileJoinClause + " WHERE fts MATCH $q" + whereScope + " ORDER BY bm25(fts,3.0,1.0) LIMIT $cap",
                    ("$literals", literalJson), ("$q", string.Join(" ", patterns)), ("$kind", kind), ("$root", normalizedRoot), ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"), ("$cap", candCap));
                using var andRows = andCmd.ExecuteReader();
                ulong allMask = (1UL << patterns.Length) - 1;
                Collect(andRows, 1, allMask);
                if (EligibleCandidateCount() >= limit) usedAndFastPath = true;
                else ResetCollected();
            }
            else if (segPatterns.Length > 1 && patterns.Length == 0 && segPatterns.Length <= 8)
            {
                using var andCmd = Command(db, tx, "SELECT s.file,s.id,bm25(fts_seg)," + pathCol + "," + infoCol + ",s.kind,s.loc,s.loc_end," + ftsMaskSql + " FROM fts_seg " +
                    "JOIN segments s" + segJoinHint + " ON s.id=fts_seg.rowid" + fileJoinClause + " WHERE fts_seg MATCH $q" + whereScope + " ORDER BY bm25(fts_seg) LIMIT $cap",
                    ("$literals", literalJson), ("$q", string.Join(" ", segPatterns)), ("$kind", kind), ("$root", normalizedRoot), ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"), ("$cap", candCap));
                using var andRows = andCmd.ExecuteReader();
                ulong allMask = (1UL << segPatterns.Length) - 1;
                Collect(andRows, 2, allMask);
                if (EligibleCandidateCount() >= limit) usedAndFastPath = true;
                else ResetCollected();
            }
            if (!usedAndFastPath && patterns.Length > 0)
            {
                using var cmd = Command(db, tx, "SELECT s.file,s.id,bm25(fts,3.0,1.0)," + pathCol + "," + infoCol + ",s.kind,s.loc,s.loc_end," + ftsMaskSql + " FROM fts " +
                    "JOIN segments s" + segJoinHint + " ON s.id=fts.rowid" + fileJoinClause + " WHERE fts MATCH $q" + whereScope + " ORDER BY bm25(fts,3.0,1.0) LIMIT $cap",
                    ("$literals", literalJson), ("$q", string.Join(" OR ", patterns)), ("$kind", kind), ("$root", normalizedRoot), ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"), ("$cap", candCap));
                using var rows = cmd.ExecuteReader();
                Collect(rows, 1, patterns.Length == 1 ? 1UL : 0UL);
            }
            if (!usedAndFastPath && segPatterns.Length > 0)
            {
                // fts_seg holds jieba index-mode tokens with real term frequency; literal mask reads segments.excerpt directly.
                using var cmd = Command(db, tx, "SELECT s.file,s.id,bm25(fts_seg)," + pathCol + "," + infoCol + ",s.kind,s.loc,s.loc_end," + ftsMaskSql + " FROM fts_seg " +
                    "JOIN segments s" + segJoinHint + " ON s.id=fts_seg.rowid" + fileJoinClause + " WHERE fts_seg MATCH $q" + whereScope + " ORDER BY bm25(fts_seg) LIMIT $cap",
                    ("$literals", literalJson), ("$q", string.Join(" OR ", segPatterns)), ("$kind", kind), ("$root", normalizedRoot), ("$prefix", normalizedRoot == null ? null : normalizedRoot + "/"), ("$cap", candCap));
                using var rows = cmd.ExecuteReader();
                ulong segKnownMask = segPatterns.Length == 1 ? (patterns.Length < 64 ? 1UL << patterns.Length : 1UL << 63) : 0UL;
                Collect(rows, 2, segKnownMask);
            }
        }
        if (segmentInfo.Count == 0) return [];
        if (!usedAndFastPath && !usedPairwiseFastPath && (unifiedFts ? termCount > 1 : (patterns.Length > 1 || segPatterns.Length > 1)))
        {
            long tCov = trace is not null ? Stopwatch.GetTimestamp() : 0;
            var needCoverageIds = new List<long>(segmentInfo.Count);
            foreach (var kv in segmentInfo)
            {
                if ((kv.Value.TermMask & fullTermMask) != fullTermMask)
                    needCoverageIds.Add(kv.Key);
            }
            if (needCoverageIds.Count > 0)
            {
            bool lexFreshForCov = false;
            long[]? sortedLexCovIds = null;
            long[]? sortedAllCovIds = null;
            string? deltaCandIdsJson = null;
            if (unifiedFts && lexBin is not null)
            {
                long dbLexEpoch = ReadLexEpoch(db, tx);
                long dbMaxSegId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments") ?? 0L);
                lexFreshForCov = dbLexEpoch >= lexBin.LexEpoch
                    && dbMaxSegId >= lexBin.MaxIndexedSegId
                    && (dbMaxSegId - lexBin.MaxIndexedSegId) <= LexBinIndex.MaxDeltaSegSpan;
                if (lexFreshForCov)
                {
                    var lexIds = new List<long>(needCoverageIds.Count);
                    var deltaIds = new List<long>();
                    long maxLexSeg = lexBin.MaxIndexedSegId;
                    foreach (long id in needCoverageIds)
                    {
                        if (id <= maxLexSeg) lexIds.Add(id);
                        else deltaIds.Add(id);
                    }
                    sortedLexCovIds = lexIds.ToArray();
                    Array.Sort(sortedLexCovIds);
                    if (deltaIds.Count > 0)
                        deltaCandIdsJson = JsonSerializer.Serialize(deltaIds);
                    if (lexBin.Version >= LexBinIndex.CurrentVersion)
                    {
                        sortedAllCovIds = needCoverageIds.ToArray();
                        Array.Sort(sortedAllCovIds);
                    }
                }
            }
            var candIdsJson = JsonSerializer.Serialize(needCoverageIds);
            List<(long SegId, string NormText)>? candTextCache = null;
            List<(long SegId, string NormText)> EnsureCandidateTextCache()
            {
                if (candTextCache is not null) return candTextCache;
                candTextCache = new List<(long, string)>(needCoverageIds.Count);
                using var txtCmd = Command(db, tx,
                    "SELECT s.id, s.excerpt, f.path FROM segments s JOIN files f ON f.id = s.file WHERE s.id IN (SELECT value FROM json_each($candIds))",
                    ("$candIds", candIdsJson));
                using var txtRows = txtCmd.ExecuteReader();
                while (txtRows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    string excerpt = Text(txtRows, 1) ?? string.Empty;
                    string filePath = txtRows.IsDBNull(2) ? string.Empty : txtRows.GetString(2);
                    string normText = SearchText.Normalize(excerpt + " " + filePath);
                    candTextCache.Add((txtRows.GetInt64(0), normText));
                }
                return candTextCache;
            }
            void MarkCoverageHit(long segId, ulong termBit, byte flagBit)
            {
                ref var seg = ref CollectionsMarshal.GetValueRefOrNullRef(segmentInfo, segId);
                if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref seg))
                {
                    seg.TermMask |= termBit;
                    seg.Flags |= flagBit;
                }
            }
            void Coverage(string table, string pattern, ulong termBit, byte flagBit = 0, byte lexColGroup = 0, string? lexRawTerm = null, int termOrd = -1)
            {
                ct.ThrowIfCancellationRequested();
                string? covLexTerm = lexRawTerm is not null && lexColGroup != 0
                    ? ResolveLexTerm(lexBin, lexColGroup, lexRawTerm)
                    : lexRawTerm;
                if (lexFreshForCov && lexBin is not null && lexColGroup != 0 && covLexTerm is not null
                    && !pattern.EndsWith('*') && !pattern.StartsWith('(')
                    && lexBin.ContainsTerm(lexColGroup, covLexTerm))
                {
                    if (sortedLexCovIds is { Length: > 0 })
                    {
                        lexBin.IntersectSegIds(lexColGroup, covLexTerm, sortedLexCovIds,
                            sid => MarkCoverageHit(sid, termBit, flagBit), ct);
                    }
                    if (deltaCandIdsJson is null)
                        return;
                    using var deltaCmd = Command(db, tx, $"SELECT rowid FROM {table} WHERE {table} MATCH $q AND rowid IN (SELECT value FROM json_each($candIds))",
                        ("$q", pattern), ("$candIds", deltaCandIdsJson));
                    using var deltaRows = deltaCmd.ExecuteReader();
                    while (deltaRows.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        MarkCoverageHit(deltaRows.GetInt64(0), termBit, flagBit);
                    }
                    return;
                }
                if (unifiedFts && termOrd >= 0 && lexRawTerm is not null && !pattern.EndsWith('*') && !pattern.StartsWith('(')
                    && lowDfCache is not null && lowDfCache.TryGetValue(termOrd, out var lowPostings))
                {
                    sortedAllCovIds ??= [.. needCoverageIds.OrderBy(static x => x)];
                    long[] lowSegs = lowPostings.SegIds;
                    int i0 = 0, i1 = 0;
                    while (i0 < sortedAllCovIds.Length && i1 < lowSegs.Length)
                    {
                        long s0 = sortedAllCovIds[i0], s1 = lowSegs[i1];
                        if (s0 < s1) i0++;
                        else if (s1 < s0) i1++;
                        else { MarkCoverageHit(s0, termBit, flagBit); i0++; i1++; }
                    }
                    return;
                }
                if (unifiedFts && termCount >= 6 && literals.Length == 0 && needCoverageIds.Count <= 2000
                    && lexColGroup == LexBinIndex.ColGroupSeg && lexRawTerm is not null && !pattern.StartsWith('('))
                {
                    foreach (var (segId, normText) in EnsureCandidateTextCache())
                    {
                        if (normText.Contains(lexRawTerm, StringComparison.OrdinalIgnoreCase))
                            MarkCoverageHit(segId, termBit, flagBit);
                    }
                    return;
                }
                using var cmd = Command(db, tx, $"SELECT rowid FROM {table} WHERE {table} MATCH $q AND rowid IN (SELECT value FROM json_each($candIds))",
                    ("$q", pattern), ("$candIds", candIdsJson));
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    MarkCoverageHit(rows.GetInt64(0), termBit, flagBit);
                }
            }
            if (unifiedFts)
            {
                for (int i = 0; i < ftsPatterns.Length; i++)
                {
                    string? rawLat = i < latinTerms.Length && !patterns[i].EndsWith('*') && !patterns[i].StartsWith('(') ? latinTerms[i] : null;
                    Coverage("fts", ftsPatterns[i], i < 64 ? 1UL << i : 1UL << 63, 1, LexBinIndex.ColGroupNameBody, rawLat, i);
                }
                for (int i = 0; i < ftsSegPatterns.Length; i++)
                {
                    int bitIdx = patterns.Length + i;
                    string? rawCjk = i < lexical.Cjk.Length && !segPatterns[i].StartsWith('(') ? lexical.Cjk[i] : null;
                    Coverage("fts", ftsSegPatterns[i], bitIdx < 64 ? 1UL << bitIdx : 1UL << 63, 2, LexBinIndex.ColGroupSeg, rawCjk, bitIdx);
                }
            }
            else
            {
                if (patterns.Length > 1)
                    for (int i = 0; i < patterns.Length; i++)
                        Coverage("fts", patterns[i], i < 64 ? 1UL << i : 1UL << 63);
                if (segPatterns.Length > 1)
                    for (int i = 0; i < segPatterns.Length; i++)
                    {
                        int bitIdx = patterns.Length + i;
                        Coverage("fts_seg", segPatterns[i], bitIdx < 64 ? 1UL << bitIdx : 1UL << 63);
                    }
            }
            }
            if (trace is not null) trace.CoverageMs += Stopwatch.GetElapsedTime(tCov).TotalMilliseconds;
        }
        var candArray = candidateList.ToArray();
        foreach (var (segment, info) in segmentInfo)
        {
            ref var cand = ref candArray[info.CandIdx];
            cand.TermMask |= info.TermMask;
            int segMatches = System.Numerics.BitOperations.PopCount(info.TermMask);
            int litMatches = literals.Length == 0 ? 0 : System.Numerics.BitOperations.PopCount((uint)info.Mask);
            double boost = segMatches > 1 ? 1.0 + 0.25 * (segMatches - 1) : 1.0;
            double effectiveRank = segMatches > 1 ? (info.Rank < 0 ? info.Rank * boost : info.Rank / boost) : info.Rank;
            if (cand.Segment < 0)
            {
                cand.Segment = segment;
                cand.Rank = effectiveRank;
                cand.BestSegMatches = segMatches;
                cand.BestLitMatches = litMatches;
                cand.Mask = info.Mask;
            }
            else
            {
                bool better = litMatches > cand.BestLitMatches
                    || (litMatches == cand.BestLitMatches && (segMatches > cand.BestSegMatches
                        || (segMatches == cand.BestSegMatches && (effectiveRank < cand.Rank || (effectiveRank == cand.Rank && segment < cand.Segment)))));
                if (better)
                {
                    cand.Segment = segment;
                    cand.Rank = effectiveRank;
                    cand.BestSegMatches = segMatches;
                    cand.BestLitMatches = litMatches;
                }
                cand.Mask |= info.Mask;
            }
        }
        int effectiveTermCount = Math.Min(termCount, 64);
        int CompareCandIdx(int aIdx, int bIdx)
        {
            ref readonly var a = ref candArray[aIdx];
            ref readonly var b = ref candArray[bIdx];
            int aMatches = effectiveTermCount == 1 ? 1 : System.Numerics.BitOperations.PopCount(a.TermMask);
            int bMatches = effectiveTermCount == 1 ? 1 : System.Numerics.BitOperations.PopCount(b.TermMask);
            int cmp = bMatches.CompareTo(aMatches);
            if (cmp != 0) return cmp;
            cmp = a.Rank.CompareTo(b.Rank);
            if (cmp != 0) return cmp;
            cmp = a.File.CompareTo(b.File);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(a.Unit, b.Unit);
        }
        int[] selectedIndices;
        if (fileResults)
        {
            var bestByFile = new Dictionary<long, int>();
            for (int i = 0; i < candArray.Length; i++)
            {
                ref readonly var c = ref candArray[i];
                if (c.Segment < 0 || c.Mask != requiredMask) continue;
                if (!bestByFile.TryGetValue(c.File, out int prevIdx) || CompareCandIdx(i, prevIdx) < 0)
                    bestByFile[c.File] = i;
            }
            var fileSelected = new List<int>(bestByFile.Values);
            fileSelected.Sort(CompareCandIdx);
            if (fileSelected.Count > limit) fileSelected.RemoveRange(limit, fileSelected.Count - limit);
            selectedIndices = fileSelected.ToArray();
        }
        else
        {
            var eligible = new List<int>(candArray.Length);
            for (int i = 0; i < candArray.Length; i++)
            {
                ref readonly var c = ref candArray[i];
                if (c.Segment >= 0 && c.Mask == requiredMask) eligible.Add(i);
            }
            eligible.Sort(CompareCandIdx);
            if (eligible.Count > limit)
            {
                const int perFileSoftCap = 4;
                var primary = new List<int>(limit);
                var overflow = new List<int>();
                var fileCounts = new Dictionary<long, int>();
                foreach (int idx in eligible)
                {
                    long fileId = candArray[idx].File;
                    int count = fileCounts.GetValueOrDefault(fileId);
                    fileCounts[fileId] = count + 1;
                    if (count < perFileSoftCap)
                    {
                        primary.Add(idx);
                        if (primary.Count == limit) break;
                    }
                    else
                    {
                        overflow.Add(idx);
                    }
                }
                if (primary.Count < limit && overflow.Count > 0)
                {
                    int need = Math.Min(limit - primary.Count, overflow.Count);
                    for (int i = 0; i < need; i++) primary.Add(overflow[i]);
                }
                selectedIndices = primary.ToArray();
            }
            else
            {
                selectedIndices = eligible.ToArray();
            }
        }
        if (selectedIndices.Length == 0) return [];
        long tAnc = trace is not null ? Stopwatch.GetTimestamp() : 0;
        // Hydrate anchors only for the selected winning files and segments, rather than thousands of non-winning candidates.
        var selectedIdsByFile = new Dictionary<long, HashSet<long>>();
        var selectedBySegment = new Dictionary<long, int>(selectedIndices.Length);
        var selectedSegments = new long[selectedIndices.Length];
        for (int sIdx = 0; sIdx < selectedIndices.Length; sIdx++)
        {
            int candIdx = selectedIndices[sIdx];
            ref readonly var cand = ref candArray[candIdx];
            selectedSegments[sIdx] = cand.Segment;
            selectedBySegment[cand.Segment] = candIdx;
            if (sources.ContainsKey(cand.File)) continue;
            if (!selectedIdsByFile.TryGetValue(cand.File, out var set))
                selectedIdsByFile[cand.File] = set = [];
            set.Add(cand.Segment);
        }
        if (selectedIdsByFile.Count > 0)
        {
            if (hasFileAnchorsTable)
            {
                ResolveFileAnchorsFromTable(db, tx, selectedIdsByFile, sources, hotCaches, ct);
            }
            if (hasLegacyAnchors)
            {
                var unresolvedIds = selectedIdsByFile.Keys.Where(fid => !sources.ContainsKey(fid)).ToArray();
                if (unresolvedIds.Length > 0)
                {
                    var missingFileIdsJson = JsonSerializer.Serialize(unresolvedIds);
                    using var infoCmd = Command(db, tx, "SELECT id, info FROM files WHERE id IN (SELECT value FROM json_each($fids)) AND info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0", ("$fids", missingFileIdsJson));
                    using var infoRows = infoCmd.ExecuteReader();
                    while (infoRows.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        long fileId = infoRows.GetInt64(0);
                        string? infoText = Text(infoRows, 1);
                        sources[fileId] = ReadAnchors(infoText, selectedIdsByFile[fileId]);
                    }
                }
            }
            foreach (var fileId in selectedIdsByFile.Keys)
            {
                if (!sources.ContainsKey(fileId))
                    sources[fileId] = new Dictionary<long, SourceAnchor>();
            }
        }
        var evidence = new Dictionary<long, WordEvidence>(selectedIndices.Length);
        foreach (var (id, file, baseSegment) in ResolveSegmentRows(db, tx, selectedSegments, hotCaches, ct))
        {
            int candIdx = selectedBySegment[id];
            ref readonly var cand = ref candArray[candIdx];
            var segEntry = segmentInfo[id];
            var sourceAnchor = sources[file].GetValueOrDefault(id);
            var segment = baseSegment with { Source = sourceAnchor };
            bool splitUnitAfterHydration = !needAnchors && sourceAnchor is not null
                && sourceAnchor.Location.Type is not ("text" or "image")
                && (cand.TermMask != segEntry.TermMask || cand.Mask != segEntry.Mask);
            if (splitUnitAfterHydration && requiredMask != 0 && segEntry.Mask != requiredMask)
                continue;
            ulong effectiveTermMask = splitUnitAfterHydration ? segEntry.TermMask : cand.TermMask;
            int candMatches = effectiveTermCount == 1 ? 1 : System.Numerics.BitOperations.PopCount(effectiveTermMask);
            double coverage = Math.Min(1.0, (double)candMatches / effectiveTermCount);
            bool singleSegLiteralsOk = requiredMask == 0 || segEntry.Mask == requiredMask;
            evidence.Add(id, new(file, cand.Rank, coverage, segment, null,
                ExactLiteralsVerified: (segEntry.Flags & 1) != 0 && singleSegLiteralsOk, Segmented: (segEntry.Flags & 2) != 0));
        }
        var result = selectedSegments.Select(segId => evidence.TryGetValue(segId, out var word) ? word
            : throw new InvalidDataException("Selected keyword source disappeared from its SQLite snapshot.")).ToArray();
        if (trace is not null) trace.AnchorHydrateMs += Stopwatch.GetElapsedTime(tAnc).TotalMilliseconds;
        return result;
    }

    internal static void ValidateQuery(string query, int limit)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length > 4096 || query.Contains('\0')) throw new ArgumentException("Query must be at most 4096 characters and contain no NUL.", nameof(query));
        if (limit is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    private static void ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Contains('\0')) throw new ArgumentException("Path contains NUL.", nameof(path));
    }

    private static void ValidateFile(IndexedFile file)
    {
        ValidatePath(file.Path);
        if (file.Id < 0 || file.Size < 0 || !double.IsFinite(file.ModifiedTime)) throw new InvalidDataException("Invalid file metadata.");
        if (file.Kind is not ("doc" or "pdf" or "image" or "screenshot" or "video" or "audio" or "code")) throw new InvalidDataException("Unknown file kind.");
        if (file.State is not ("pending" or "done" or "partial" or "skipped" or "failed")) throw new InvalidDataException("Unknown file state.");
        if (file.Info != null) { using var info = JsonDocument.Parse(file.Info); if (info.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("File info must be a JSON object."); }
        ArgumentNullException.ThrowIfNull(file.Segments);
        if (file.Segments.Count > 5000) throw new InvalidDataException("File segment count exceeds the 5000 anchor limit.");
        foreach (var s in file.Segments)
        {
            if (s.Kind is not ("name" or "image" or "ocr" or "page" or "page_image" or "chunk" or "frame" or "audio" or "lines" or "cells")) throw new InvalidDataException("Unknown segment kind.");
            if (s.Kind == "name" && (s.Vector != null || s.Modality != "none")) throw new InvalidDataException("Name segments are keyword-only and repository-owned.");
            if (s.Modality is not ("none" or "text" or "image" or "audio")) throw new InvalidDataException("Unknown modality.");
            if (s.Location is { } loc && (!double.IsFinite(loc) || loc < 0) || s.LocationEnd is { } end && (!double.IsFinite(end) || end < 0 || end < s.Location)) throw new InvalidDataException("Invalid segment location.");
            if (s.Vector != null) { VectorContract.Validate(s.Vector); if (s.Modality == "none") throw new InvalidDataException("A vector must declare its modality."); }
            if (s.Source is { } source) ValidateAnchor(source);
        }
    }

    internal static IReadOnlyDictionary<long, SourceAnchor> ReadAnchorsFromTable(string? anchorsJson, IReadOnlySet<long>? onlyIds = null) =>
        ReadAnchors(anchorsJson, onlyIds, wrappedInEnvelope: false);

    internal static IReadOnlyDictionary<long, SourceAnchor> ReadAnchors(string? info, IReadOnlySet<long>? onlyIds = null, bool wrappedInEnvelope = true)
    {
        if (string.IsNullOrEmpty(info)) return new Dictionary<long, SourceAnchor>();
        if (onlyIds is { Count: > 0 } && info.Length > 2048 && TryParseTargetedAnchors(info, onlyIds, out var targeted, wrappedInEnvelope))
            return targeted;
        using var document = JsonDocument.Parse(info);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("File info must be an object.");
        JsonElement value;
        if (wrappedInEnvelope)
        {
            if (!document.RootElement.TryGetProperty("_sourceAnchorsV1", out value)) return new Dictionary<long, SourceAnchor>();
            if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Malformed source-anchor metadata.");
        }
        else
        {
            value = document.RootElement;
        }
        var result = new Dictionary<long, SourceAnchor>();
        var seenIds = onlyIds is null ? null : new HashSet<long>();
        int count = 0;
        foreach (var property in value.EnumerateObject())
        {
            if (++count > 5000 || !long.TryParse(property.Name, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0 || (seenIds is not null ? !seenIds.Add(id) : result.ContainsKey(id)))
                throw new InvalidDataException("Invalid source-anchor key/count.");
            if (onlyIds is not null && !onlyIds.Contains(id)) continue;
            var source = ParseAnchor(property.Value);
            ValidateAnchor(source);
            result.Add(id, source);
        }
        return result;
    }

    private static bool TryParseTargetedAnchors(string info, IReadOnlySet<long> onlyIds, out Dictionary<long, SourceAnchor> result, bool wrappedInEnvelope = true)
    {
        result = new Dictionary<long, SourceAnchor>(onlyIds.Count);
        int byteCount = info.Length <= 32768 ? Encoding.UTF8.GetMaxByteCount(info.Length) : Encoding.UTF8.GetByteCount(info);
        byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int written = Encoding.UTF8.GetBytes(info, rented);
            var reader = new Utf8JsonReader(rented.AsSpan(0, written));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            int count = 0;
            void ReadAnchorEntries(ref Utf8JsonReader r, Dictionary<long, SourceAnchor> dst)
            {
                var seenIds = new HashSet<long>();
                while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                {
                    if (r.TokenType != JsonTokenType.PropertyName || r.ValueIsEscaped)
                        throw new JsonException();
                    if (++count > 5000 || !TryParsePositiveInt64Utf8(r.ValueSpan, out long id) || !seenIds.Add(id))
                        throw new JsonException();
                    if (!r.Read() || r.TokenType != JsonTokenType.StartObject)
                        throw new JsonException();
                    if (onlyIds.Contains(id))
                    {
                        using var doc = JsonDocument.ParseValue(ref r);
                        var source = ParseAnchor(doc.RootElement);
                        ValidateAnchor(source);
                        dst.Add(id, source);
                    }
                    else
                    {
                        r.Skip();
                    }
                }
                if (r.TokenType != JsonTokenType.EndObject) throw new JsonException();
            }

            if (!wrappedInEnvelope)
            {
                ReadAnchorEntries(ref reader, result);
            }
            else
            {
                bool sawAnchors = false;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) return false;
                    if (reader.ValueTextEquals("_sourceAnchorsV1"u8))
                    {
                        if (sawAnchors) return false;
                        sawAnchors = true;
                        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
                        ReadAnchorEntries(ref reader, result);
                    }
                    else
                    {
                        if (!reader.Read()) return false;
                        reader.Skip();
                    }
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return false;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool Prop(JsonElement el, string pascal, string camel, out JsonElement val) =>
        el.TryGetProperty(pascal, out val) || el.TryGetProperty(camel, out val);

    private static SourceAnchor ParseAnchor(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Missing source anchor.");
        if (!Prop(el, "Location", "location", out var locEl) || locEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Missing source location.");
        var type = Prop(locEl, "Type", "type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString()! : "";
        int? page = Prop(locEl, "Page", "page", out var pEl) && pEl.ValueKind == JsonValueKind.Number && pEl.TryGetInt32(out var pv) ? pv : null;
        int? para = Prop(locEl, "Paragraph", "paragraph", out var prEl) && prEl.ValueKind == JsonValueKind.Number && prEl.TryGetInt32(out var prv) ? prv : null;
        string? sheet = Prop(locEl, "Sheet", "sheet", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
        string? range = Prop(locEl, "Range", "range", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
        string? part = Prop(locEl, "Part", "part", out var ptEl) && ptEl.ValueKind == JsonValueKind.String ? ptEl.GetString() : null;
        var location = new SourceLocation(type, page, para, sheet, range, part);
        var channel = Prop(el, "Channel", "channel", out var chEl) && chEl.ValueKind == JsonValueKind.String ? chEl.GetString()! : "body";
        IReadOnlyList<SearchField>? fields = Array.Empty<SearchField>();
        if (Prop(el, "Fields", "fields", out var fEl) && fEl.ValueKind == JsonValueKind.Array)
        {
            var len = fEl.GetArrayLength();
            if (len > 0)
            {
                var arr = new SearchField[len];
                int idx = 0;
                foreach (var item in fEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid structured source fields.");
                    var fn = Prop(item, "Name", "name", out var fnEl) && fnEl.ValueKind == JsonValueKind.String ? fnEl.GetString()! : "";
                    var fv = Prop(item, "Value", "value", out var fvEl) && fvEl.ValueKind == JsonValueKind.String ? fvEl.GetString()! : null!;
                    arr[idx++] = new SearchField(fn, fv);
                }
                fields = arr;
            }
            else fields = Array.Empty<SearchField>();
        }
        IReadOnlyList<OcrTextRegion>? regions = null;
        if (Prop(el, "Regions", "regions", out var regEl) && regEl.ValueKind == JsonValueKind.Array)
        {
            var len = regEl.GetArrayLength();
            if (len > 0)
            {
                var arr = new OcrTextRegion[len];
                int idx = 0;
                foreach (var item in regEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid OCR source region.");
                    int line = Prop(item, "Line", "line", out var lEl) && lEl.ValueKind == JsonValueKind.Number && lEl.TryGetInt32(out var lv) ? lv : -1;
                    double left = Prop(item, "Left", "left", out var lfEl) && lfEl.ValueKind == JsonValueKind.Number && lfEl.TryGetDouble(out var lfv) ? lfv : double.NaN;
                    double top = Prop(item, "Top", "top", out var tpEl) && tpEl.ValueKind == JsonValueKind.Number && tpEl.TryGetDouble(out var tpv) ? tpv : double.NaN;
                    double width = Prop(item, "Width", "width", out var wEl) && wEl.ValueKind == JsonValueKind.Number && wEl.TryGetDouble(out var wv) ? wv : double.NaN;
                    double height = Prop(item, "Height", "height", out var hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.TryGetDouble(out var hv) ? hv : double.NaN;
                    string? text = Prop(item, "Text", "text", out var txEl) && txEl.ValueKind == JsonValueKind.String ? txEl.GetString() : null;
                    arr[idx++] = new OcrTextRegion(line, left, top, width, height, text);
                }
                regions = arr;
            }
            else regions = Array.Empty<OcrTextRegion>();
        }
        return new SourceAnchor(location, channel, fields, regions);
    }

    private static void ValidateAnchor(SourceAnchor source)
    {
        var location = source.Location ?? throw new InvalidDataException("Missing source location.");
        if (source.Channel is not ("body" or "notes" or "table" or "ocr" or "page-visual" or "metadata"))
            throw new InvalidDataException("Unknown source channel.");
        if (location.Type is not ("paragraph" or "slide" or "sheet" or "pdf-page" or "image" or "text")
            || location.Page is < 1 or > 5000 || location.Paragraph is < 1
            || location.Sheet?.Length > 31 || location.Range?.Length > 32 || location.Part?.Length > 512
            || location.Type is "slide" or "pdf-page" && location.Page is null
            || location.Type == "paragraph" && location.Paragraph is null
            || location.Type == "sheet" && (string.IsNullOrWhiteSpace(location.Sheet) || string.IsNullOrWhiteSpace(location.Range)))
            throw new InvalidDataException("Invalid source locator.");
        if (source.Fields?.Count > 64 || source.Fields?.Any(f => f is null || string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 64 || f.Value is null || f.Value.Length > 256 || f.Value.Contains('\0')) == true)
            throw new InvalidDataException("Invalid structured source fields.");
        int lastRegion = -1;
        if (source.Regions?.Count > 96 || source.Regions?.Sum(r => r?.Text?.Length ?? 0) > 8000) throw new InvalidDataException("OCR region count/text exceeds its bound.");
        foreach (var region in source.Regions ?? [])
        {
            if (region is null || region.Line <= lastRegion || region.Line > 5000 || !double.IsFinite(region.Left) || !double.IsFinite(region.Top)
                || !double.IsFinite(region.Width) || !double.IsFinite(region.Height) || region.Left < 0 || region.Top < 0
                || region.Text?.Contains('\0') == true || region.Width <= 0 || region.Height <= 0 || region.Left + region.Width > 1 + 1e-9 || region.Top + region.Height > 1 + 1e-9)
                throw new InvalidDataException("Invalid OCR source region.");
            lastRegion = region.Line;
        }
    }

    private static byte[] Encode(float[] vector, bool int8Quantized = false)
    {
        if (int8Quantized) return VectorContract.QuantizeInt8(vector);
        VectorContract.Validate(vector);
        var bytes = new byte[VectorContract.Dimension * 2];
        if (BitConverter.IsLittleEndian)
        {
            var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
            for (int i = 0; i < vector.Length; i++) dst[i] = (Half)vector[i];
        }
        else
        {
            for (int i = 0; i < vector.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), BitConverter.HalfToUInt16Bits((Half)vector[i]));
        }
        return bytes;
    }

    private static float[] Decode(byte[] bytes)
    {
        if (bytes.Length == VectorContract.Int8ByteCount)
        {
            return VectorContract.DequantizeInt8(bytes);
        }
        if (bytes.Length == VectorContract.Dimension)
        {
            // Fixed-scale 1/127f scalar fallback
            var raw = new float[VectorContract.Dimension];
            double normSq = 0;
            const float inv127 = 1.0f / 127.0f;
            for (int i = 0; i < VectorContract.Dimension; i++)
            {
                sbyte q = (sbyte)bytes[i];
                float val = q * inv127;
                raw[i] = val;
                normSq += (double)val * val;
            }
            if (normSq > 1e-12)
            {
                float invNorm = (float)(1.0 / Math.Sqrt(normSq));
                for (int i = 0; i < VectorContract.Dimension; i++) raw[i] *= invNorm;
            }
            VectorContract.Validate(raw);
            return raw;
        }
        if (bytes.Length == VectorContract.Dimension * 2)
        {
            var vector = new float[VectorContract.Dimension];
            if (BitConverter.IsLittleEndian)
            {
                var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
                for (int i = 0; i < vector.Length; i++) vector[i] = (float)src[i];
            }
            else
            {
                for (int i = 0; i < vector.Length; i++) vector[i] = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2)));
            }
            VectorContract.Validate(vector);
            return vector;
        }
        throw new InvalidDataException($"Vector blob must contain 768 float16 values ({VectorContract.Dimension * 2} bytes) or int8 quantized values ({VectorContract.Int8ByteCount} bytes).");
    }

    private const long FullVacuumMaxDbBytes = 256L * 1024 * 1024;
    private const long FullFtsOptimizeMaxDbBytes = 32L * 1024 * 1024;
    private const int FtsIncrementalMergePages = 200;
    private const int IncrementalVacuumChunkPages = 2000;

    /// <summary>Converts FP16 vectors to Int8, migrates legacy contentful fts_seg to contentless, prunes redundant FTS/anchor payloads, optimizes/merges FTS, and vacuums freed/fragmented pages.</summary>
    public Task<int> CompactStorageAsync(int maxPages = 50000, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            if (!writable || connection == null) return 0;

            long pagesBefore = Convert.ToInt64(Scalar(connection, null, "PRAGMA page_count"));
            long pageSize = Math.Max(4096L, Convert.ToInt64(Scalar(connection, null, "PRAGMA page_size")));
            long freelistBefore = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
            long autoVacuum = Convert.ToInt64(Scalar(connection, null, "PRAGMA auto_vacuum"));
            long dbBytesBefore = pagesBefore * pageSize;
            bool isSmallDb = dbBytesBefore <= FullFtsOptimizeMaxDbBytes;

            bool legacyCompactDone = string.Equals(
                Scalar(connection, null, "SELECT value FROM meta WHERE key='legacy_compact_v1'") as string,
                "1", StringComparison.Ordinal);
            bool brotliCompactDone = string.Equals(
                Scalar(connection, null, "SELECT value FROM meta WHERE key='brotli_compact_v1'") as string,
                "1", StringComparison.Ordinal);
            string prevVecEnc = Scalar(connection, null, "SELECT value FROM meta WHERE key='vector_encoding'") as string ?? string.Empty;
            bool encodingNeedsUpdate = !string.Equals(prevVecEnc, "int8", StringComparison.OrdinalIgnoreCase);

            bool needsFtsMigrate = Scalar(connection, null, "SELECT sql FROM sqlite_master WHERE type='table' AND name='fts'") is string ftsSqlPre
                && !ftsSqlPre.Contains("content=''", StringComparison.OrdinalIgnoreCase)
                && Convert.ToInt64(Scalar(connection, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='fts_content'")) == 1;
            bool needsFtsC2Null = !needsFtsMigrate && schemaVersion < 6
                && Convert.ToInt64(Scalar(connection, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='fts_content'")) == 1;
            bool needsFtsSegMigrate = Scalar(connection, null, "SELECT sql FROM sqlite_master WHERE type='table' AND name='fts_seg'") is string ftsSegSqlPre
                && !ftsSegSqlPre.Contains("content=''", StringComparison.OrdinalIgnoreCase)
                && Convert.ToInt64(Scalar(connection, null, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='fts_seg_content'")) == 1;

            bool hasLegacyFp16 = !legacyCompactDone
                && Scalar(connection, null, "SELECT 1 FROM segments WHERE vec IS NOT NULL AND length(vec) = 1536 LIMIT 1") is not null;
            bool vectorsMutated = hasLegacyFp16 || encodingNeedsUpdate;

            bool migratedFts = false;
            bool migratedFtsSeg = false;
            int convertedFp16Vectors = 0;
            int migratedAnchorFiles = 0;
            int compactedAnchorFiles = 0;
            int brotliCompressedRows = 0;

            try
            {
                try { Execute(connection, null, "PRAGMA temp_store=FILE;"); } catch (SqliteException) { }

                VectorEffect step1Effect = vectorsMutated
                    ? VectorEffect.All
                    : (needsFtsMigrate || needsFtsSegMigrate) ? VectorEffect.MetadataOnly : VectorEffect.None;

                Write(cancellationToken, (db, tx) =>
                {
                    if (!legacyCompactDone)
                    {
                        if (encodingNeedsUpdate)
                            Execute(db, tx, "INSERT INTO meta(key,value) VALUES('vector_encoding','int8') ON CONFLICT(key) DO UPDATE SET value='int8'");

                        if (hasLegacyFp16)
                        {
                            var vecBatch = new List<(long Id, byte[] Int8)>(1000);
                            long lastSegId = 0;
                            using var vecSelectCmd = Command(db, tx, "SELECT id, vec FROM segments WHERE id > $lastId AND vec IS NOT NULL AND length(vec) = 1536 ORDER BY id LIMIT 1000", ("$lastId", 0L));
                            var pLastSegId = vecSelectCmd.Parameters["$lastId"];
                            using var vecUpdateCmd = Command(db, tx, "UPDATE segments SET vec = $vec WHERE id = $id", ("$vec", Array.Empty<byte>()), ("$id", 0L));
                            var pUpdVec = vecUpdateCmd.Parameters["$vec"];
                            var pUpdSegId = vecUpdateCmd.Parameters["$id"];
                            vecUpdateCmd.Prepare();
                            while (true)
                            {
                                vecBatch.Clear();
                                pLastSegId.Value = lastSegId;
                                using (var r = vecSelectCmd.ExecuteReader())
                                {
                                    while (r.Read())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        long segId = r.GetInt64(0);
                                        byte[] blob = (byte[])r.GetValue(1);
                                        vecBatch.Add((segId, VectorContract.QuantizeInt8(Decode(blob))));
                                        lastSegId = segId;
                                    }
                                }
                                if (vecBatch.Count == 0) break;
                                foreach (var (segId, qBlob) in vecBatch)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    pUpdVec.Value = qBlob;
                                    pUpdSegId.Value = segId;
                                    vecUpdateCmd.ExecuteNonQuery();
                                    convertedFp16Vectors++;
                                }
                            }
                        }

                        Execute(db, tx, "CREATE TABLE IF NOT EXISTS file_anchors(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, anchors_json TEXT NOT NULL)");

                        var migrateBatch = new List<(long Id, string? CleanInfo, string AnchorsJson)>(500);
                        long lastMigFileId = 0;
                        using var migSelectCmd = Command(db, tx,
                            "SELECT id, info FROM files WHERE id > $lastId AND info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 ORDER BY id LIMIT 500",
                            ("$lastId", 0L));
                        var pMigLastId = migSelectCmd.Parameters["$lastId"];
                        using var migUpdateFileCmd = Command(db, tx, "UPDATE files SET info = $info WHERE id = $id", ("$info", DBNull.Value), ("$id", 0L));
                        var pMigInfo = migUpdateFileCmd.Parameters["$info"];
                        var pMigId = migUpdateFileCmd.Parameters["$id"];
                        migUpdateFileCmd.Prepare();
                        using var migUpsertAnchorCmd = Command(db, tx,
                            "INSERT INTO file_anchors(file_id, anchors_json) VALUES($id, $json) ON CONFLICT(file_id) DO UPDATE SET anchors_json=excluded.anchors_json",
                            ("$id", 0L), ("$json", ""));
                        var pMigAnchorId = migUpsertAnchorCmd.Parameters["$id"];
                        var pMigAnchorJson = migUpsertAnchorCmd.Parameters["$json"];
                        migUpsertAnchorCmd.Prepare();
                        while (true)
                        {
                            migrateBatch.Clear();
                            pMigLastId.Value = lastMigFileId;
                            using (var r = migSelectCmd.ExecuteReader())
                            {
                                while (r.Read())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    long fileId = r.GetInt64(0);
                                    string infoText = r.GetString(1);
                                    lastMigFileId = fileId;
                                    var parsedAnchors = ReadAnchors(infoText);
                                    var compactedAnchors = new Dictionary<long, SourceAnchor>(parsedAnchors.Count);
                                    foreach (var kv in parsedAnchors)
                                        compactedAnchors[kv.Key] = NormalizeAnchorForStorage(kv.Value);
                                    var metadata = JsonNode.Parse(infoText)!.AsObject();
                                    metadata.Remove("_sourceAnchorsV1");
                                    string? cleanInfo = metadata.Count == 0 ? null : metadata.ToJsonString();
                                    string anchorsJson = compactedAnchors.Count == 0 ? "" : JsonSerializer.Serialize(compactedAnchors, CompactAnchorJson);
                                    migrateBatch.Add((fileId, cleanInfo, anchorsJson));
                                }
                            }
                            if (migrateBatch.Count == 0) break;
                            foreach (var (fileId, cleanInfo, anchorsJson) in migrateBatch)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                pMigInfo.Value = (object?)cleanInfo ?? DBNull.Value;
                                pMigId.Value = fileId;
                                migUpdateFileCmd.ExecuteNonQuery();
                                if (anchorsJson.Length > 0)
                                {
                                    pMigAnchorId.Value = fileId;
                                    StorageTextCodec.BindParameter(pMigAnchorJson, anchorsJson);
                                    migUpsertAnchorCmd.ExecuteNonQuery();
                                }
                                migratedAnchorFiles++;
                            }
                        }

                        var anchorBatch = new List<(long Id, string AnchorsJson)>(500);
                        long lastAnchorFileId = 0;
                        using var anchorSelectCmd = Command(db, tx,
                            "SELECT file_id, anchors_json FROM file_anchors WHERE file_id > $lastId AND typeof(anchors_json) = 'text' AND (instr(anchors_json, '\"Page\":null') > 0 OR instr(anchors_json, '\"Paragraph\":null') > 0 OR instr(anchors_json, '\"Fields\":[]') > 0) ORDER BY file_id LIMIT 500",
                            ("$lastId", 0L));
                        var pAnchorLastId = anchorSelectCmd.Parameters["$lastId"];
                        using var anchorUpdateCmd = Command(db, tx, "UPDATE file_anchors SET anchors_json = $json WHERE file_id = $id", ("$json", ""), ("$id", 0L));
                        var pAnchorUpdJson = anchorUpdateCmd.Parameters["$json"];
                        var pAnchorUpdId = anchorUpdateCmd.Parameters["$id"];
                        anchorUpdateCmd.Prepare();
                        while (true)
                        {
                            anchorBatch.Clear();
                            pAnchorLastId.Value = lastAnchorFileId;
                            using (var r = anchorSelectCmd.ExecuteReader())
                            {
                                while (r.Read())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    long fileId = r.GetInt64(0);
                                    string aj = Text(r, 1) ?? string.Empty;
                                    lastAnchorFileId = fileId;
                                    var parsedAnchors = ReadAnchorsFromTable(aj);
                                    var compactedAnchors = new Dictionary<long, SourceAnchor>(parsedAnchors.Count);
                                    foreach (var kv in parsedAnchors)
                                        compactedAnchors[kv.Key] = NormalizeAnchorForStorage(kv.Value);
                                    anchorBatch.Add((fileId, JsonSerializer.Serialize(compactedAnchors, CompactAnchorJson)));
                                }
                            }
                            if (anchorBatch.Count == 0) break;
                            foreach (var (fileId, aj) in anchorBatch)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                StorageTextCodec.BindParameter(pAnchorUpdJson, aj);
                                pAnchorUpdId.Value = fileId;
                                anchorUpdateCmd.ExecuteNonQuery();
                                compactedAnchorFiles++;
                            }
                        }

                        Execute(db, tx, "INSERT INTO meta(key,value) VALUES('legacy_compact_v1','1') ON CONFLICT(key) DO UPDATE SET value='1'");
                    }

                    if (!brotliCompactDone)
                    {
                        const int maxBrotliRowsPerCall = 100_000;
                        bool exhaustedSegments = true;
                        bool exhaustedAnchors = true;
                        int scannedBrotli = 0;

                        long lastSegId = 0;
                        var segBrotliBatch = new List<(long Id, byte[] Blob)>(1000);
                        using (var segSel = Command(db, tx,
                            "SELECT id, excerpt FROM segments WHERE id > $lastId AND typeof(excerpt) = 'text' AND length(excerpt) >= 192 ORDER BY id LIMIT 1000",
                            ("$lastId", 0L)))
                        using (var segUpd = Command(db, tx, "UPDATE segments SET excerpt = $ex WHERE id = $id", ("$ex", Array.Empty<byte>()), ("$id", 0L)))
                        {
                            var pLast = segSel.Parameters["$lastId"];
                            var pUpdEx = segUpd.Parameters["$ex"];
                            var pUpdId = segUpd.Parameters["$id"];
                            segUpd.Prepare();
                            while (true)
                            {
                                if (scannedBrotli >= maxBrotliRowsPerCall) { exhaustedSegments = false; break; }
                                segBrotliBatch.Clear();
                                pLast.Value = lastSegId;
                                int rowsRead = 0;
                                using (var r = segSel.ExecuteReader())
                                {
                                    while (r.Read())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        long sid = r.GetInt64(0);
                                        lastSegId = sid;
                                        rowsRead++;
                                        scannedBrotli++;
                                        string txt = r.GetString(1);
                                        if (StorageTextCodec.EncodeForSqlite(txt) is byte[] blob)
                                            segBrotliBatch.Add((sid, blob));
                                    }
                                }
                                if (rowsRead == 0) break;
                                foreach (var (sid, blob) in segBrotliBatch)
                                {
                                    pUpdEx.SqliteType = SqliteType.Blob;
                                    pUpdEx.Value = blob;
                                    pUpdId.Value = sid;
                                    segUpd.ExecuteNonQuery();
                                    brotliCompressedRows++;
                                }
                            }
                        }

                        if (HasTable(db, tx, "file_anchors"))
                        {
                            long lastFaId = 0;
                            var faBrotliBatch = new List<(long Id, byte[] Blob)>(500);
                            using var faSel = Command(db, tx,
                                "SELECT file_id, anchors_json FROM file_anchors WHERE file_id > $lastId AND typeof(anchors_json) = 'text' AND length(anchors_json) >= 192 ORDER BY file_id LIMIT 500",
                                ("$lastId", 0L));
                            using var faUpd = Command(db, tx, "UPDATE file_anchors SET anchors_json = $aj WHERE file_id = $id", ("$aj", Array.Empty<byte>()), ("$id", 0L));
                            var pLast = faSel.Parameters["$lastId"];
                            var pUpdAj = faUpd.Parameters["$aj"];
                            var pUpdId = faUpd.Parameters["$id"];
                            faUpd.Prepare();
                            while (true)
                            {
                                if (scannedBrotli >= maxBrotliRowsPerCall) { exhaustedAnchors = false; break; }
                                faBrotliBatch.Clear();
                                pLast.Value = lastFaId;
                                int rowsRead = 0;
                                using (var r = faSel.ExecuteReader())
                                {
                                    while (r.Read())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        long fid = r.GetInt64(0);
                                        lastFaId = fid;
                                        rowsRead++;
                                        scannedBrotli++;
                                        string aj = r.GetString(1);
                                        if (StorageTextCodec.EncodeForSqlite(aj) is byte[] blob)
                                            faBrotliBatch.Add((fid, blob));
                                    }
                                }
                                if (rowsRead == 0) break;
                                foreach (var (fid, blob) in faBrotliBatch)
                                {
                                    pUpdAj.SqliteType = SqliteType.Blob;
                                    pUpdAj.Value = blob;
                                    pUpdId.Value = fid;
                                    faUpd.ExecuteNonQuery();
                                    brotliCompressedRows++;
                                }
                            }
                        }

                        if (exhaustedSegments && exhaustedAnchors)
                            Execute(db, tx, "INSERT INTO meta(key,value) VALUES('brotli_compact_v1','1') ON CONFLICT(key) DO UPDATE SET value='1'");
                    }

                    if (needsFtsMigrate)
                    {
                        if (schemaVersion >= 6)
                        {
                            Execute(db, tx, $"CREATE VIRTUAL TABLE fts_new USING fts5(name,body,seg,content='',contentless_delete=1,tokenize=\"{Tokenizer}\")");
                            Execute(db, tx, "INSERT INTO fts_new(rowid, name, body, seg) SELECT id, c0, c1, c2 FROM fts_content WHERE c0 IS NOT NULL OR c1 IS NOT NULL OR c2 IS NOT NULL");
                        }
                        else
                        {
                            Execute(db, tx, $"CREATE VIRTUAL TABLE fts_new USING fts5(name,body,original UNINDEXED,content='',contentless_delete=1,tokenize=\"{Tokenizer}\")");
                            Execute(db, tx, "INSERT INTO fts_new(rowid, name, body, original) SELECT id, c0, c1, NULL FROM fts_content WHERE c0 IS NOT NULL OR c1 IS NOT NULL");
                        }
                        Execute(db, tx, "DROP TABLE fts");
                        Execute(db, tx, "ALTER TABLE fts_new RENAME TO fts");
                        cachedUpsertStmts?.Dispose();
                        cachedUpsertStmts = null;
                        migratedFts = true;
                    }
                    else if (needsFtsC2Null)
                    {
                        Execute(db, tx, "UPDATE fts_content SET c2 = NULL WHERE c2 IS NOT NULL");
                    }

                    if (needsFtsSegMigrate)
                    {
                        Execute(db, tx, "CREATE VIRTUAL TABLE fts_seg_new USING fts5(tokens,content='',contentless_delete=1,tokenize=\"unicode61 remove_diacritics 2\")");
                        Execute(db, tx, "INSERT INTO fts_seg_new(rowid, tokens) SELECT id, c0 FROM fts_seg_content WHERE c0 IS NOT NULL");
                        Execute(db, tx, "DROP TABLE fts_seg");
                        Execute(db, tx, "ALTER TABLE fts_seg_new RENAME TO fts_seg");
                        migratedFtsSeg = true;
                    }

                    if (isSmallDb || migratedFts)
                        Execute(db, tx, "INSERT INTO fts(fts) VALUES('optimize')");
                    else
                        Execute(db, tx, $"INSERT INTO fts(fts, rank) VALUES('merge', -{FtsIncrementalMergePages})");

                    if (HasTable(db, tx, "fts_seg"))
                    {
                        if (isSmallDb || migratedFtsSeg)
                            Execute(db, tx, "INSERT INTO fts_seg(fts_seg) VALUES('optimize')");
                        else
                            Execute(db, tx, $"INSERT INTO fts_seg(fts_seg, rank) VALUES('merge', -{FtsIncrementalMergePages})");
                    }

                    return [];
                }, step1Effect, invalidatesLexical: needsFtsMigrate || needsFtsSegMigrate);

                // Acquire reader gates in canonical lock order (gate -> readGate -> auxReadGate)
                // so read/aux connections cannot contend on schema/file locks during reclamation.
                bool readAcquired = false;
                bool auxAcquired = false;
                try
                {
                    AcquireAllReadSlots(cancellationToken);
                    readAcquired = true;
                    auxReadGate.Wait(cancellationToken);
                    auxAcquired = true;

                    long pagesMid = Convert.ToInt64(Scalar(connection, null, "PRAGMA page_count"));
                    long freelistMid = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                    long dbBytesMid = pagesMid * pageSize;

                    if (vectorsMutated && !string.IsNullOrEmpty(DatabasePath))
                    {
                        Volatile.Write(ref cachedWriterVecFp, null);
                        Volatile.Write(ref cachedDeltaChainTail, null);
                        try { if (File.Exists(DatabasePath + ".vecbin")) File.Delete(DatabasePath + ".vecbin"); } catch { }
                        try { if (File.Exists(DatabasePath + ".vecbin.delta")) File.Delete(DatabasePath + ".vecbin.delta"); } catch { }
                    }
                    if (migratedFts && !string.IsNullOrEmpty(DatabasePath))
                    {
                        LexBinIndex? evictedLex = null;
                        lock (vectorCacheSync)
                        {
                            evictedLex = lexBinCache?.Index;
                            lexBinCache = null;
                        }
                        evictedLex?.ReleaseMmap();
                        try { if (File.Exists(DatabasePath + ".lexbin")) File.Delete(DatabasePath + ".lexbin"); } catch { }
                    }

                    bool needsFullVacuum = dbBytesMid <= FullVacuumMaxDbBytes
                        && (autoVacuum != 2
                            || convertedFp16Vectors > 0
                            || migratedFts
                            || migratedFtsSeg
                            || migratedAnchorFiles > 0
                            || compactedAnchorFiles > 0
                            || brotliCompressedRows > 0);

                    ShrinkAllReadConnections();

                    if (needsFullVacuum)
                    {
                        // Release writer & reader CreateFileMapping views before VACUUM so Windows NTFS allows SetEndOfFile truncation.
                        SetAllReadConnectionsMmap(0);
                        try { Execute(connection, null, "PRAGMA mmap_size=0;"); } catch (SqliteException) { }
                        Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                        Execute(connection, null, "VACUUM;");
                        Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                    }
                    else if (autoVacuum == 2 && freelistMid > 0)
                    {
                        int remainingBudget = Math.Clamp(maxPages, 1, 50_000);
                        // Release writer & reader CreateFileMapping views before incremental_vacuum so Windows NTFS allows SetEndOfFile truncation.
                        SetAllReadConnectionsMmap(0);
                        try { Execute(connection, null, "PRAGMA mmap_size=0;"); } catch (SqliteException) { }
                        if (Volatile.Read(ref lastObservedConnDataVersion) < 0)
                            Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version")));
                        Volatile.Write(ref inLocalWriteTx, 1);
                        try
                        {
                            long freelistCur = freelistMid;
                            while (remainingBudget > 0 && freelistCur > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int step = (int)Math.Min(Math.Min(remainingBudget, IncrementalVacuumChunkPages), freelistCur);
                                Execute(connection, null, $"PRAGMA incremental_vacuum({step});");
                                Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                                long freelistNext = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                                long reclaimedStep = freelistCur - freelistNext;
                                if (reclaimedStep <= 0) break;
                                remainingBudget -= (int)Math.Min(remainingBudget, reclaimedStep);
                                freelistCur = freelistNext;
                            }
                            Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version")));
                        }
                        finally
                        {
                            Volatile.Write(ref inLocalWriteTx, 0);
                        }
                    }
                    else
                    {
                        Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                        if (!needsFullVacuum && autoVacuum != 2 && freelistMid > 0)
                            OnWarning?.Invoke($"Skipped full VACUUM on large non-incremental database ({dbBytesMid / (1024 * 1024)} MB).", null);
                    }

                    try { Execute(connection, null, "PRAGMA shrink_memory;"); } catch (SqliteException) { }
                }
                finally
                {
                    if (!disposed && connection != null)
                    {
                        try { Execute(connection, null, $"PRAGMA mmap_size={ComputeWriterMmapBytes(DatabasePath)};"); } catch (SqliteException) { }
                        SetAllReadConnectionsMmap(ComputeCurrentReaderMmapBytes());
                    }
                    if (auxAcquired) auxReadGate.Release();
                    if (readAcquired) ReleaseAllReadSlots();
                }

                long pagesAfter = Convert.ToInt64(Scalar(connection, null, "PRAGMA page_count"));
                long freelistAfter = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                long reclaimedPages = Math.Max(0, pagesBefore - pagesAfter);
                if (reclaimedPages == 0 && freelistBefore > freelistAfter)
                    reclaimedPages = freelistBefore - freelistAfter;
                return (int)Math.Min(int.MaxValue, reclaimedPages);
            }
            finally
            {
                if (!disposed && connection != null)
                {
                    try { Execute(connection, null, "PRAGMA temp_store=MEMORY; PRAGMA shrink_memory;"); } catch (SqliteException) { }
                }
            }
        }, cancellationToken);

    /// <summary>
    /// Performs full one-pass storage maintenance and upgrade: compacts legacy anchor nulls, parallel-compresses
    /// eligible segments and file_anchors with Brotli, optimizes FTS5, reclaims freed NTFS pages (VACUUM with
    /// incremental_vacuum fallback on concurrent readers), optionally rebuilds .vecbin to v5 SQ4, and runs quick_check.
    /// </summary>
    public async Task<DatabaseMaintenanceReport> MaintainAndUpgradeStorageAsync(
        bool upgradeVecBinSq4 = true,
        bool fullVacuum = true,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var sqlPhase = await RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            if (!writable || connection == null)
                throw new InvalidOperationException("Database must be writable for maintenance.");

            long dbBytesBefore = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0L;
            long pagesBefore = Convert.ToInt64(Scalar(connection, null, "PRAGMA page_count"));
            long pageSize = Math.Max(4096L, Convert.ToInt64(Scalar(connection, null, "PRAGMA page_size")));
            long freelistBefore = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
            long autoVacuum = Convert.ToInt64(Scalar(connection, null, "PRAGMA auto_vacuum"));
            if (dbBytesBefore == 0) dbBytesBefore = pagesBefore * pageSize;

            string vecBinPath = DatabasePath + ".vecbin";
            long vecBytesBefore = File.Exists(vecBinPath) ? new FileInfo(vecBinPath).Length : 0L;
            int vecVersionBefore = CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out var preHdr) ? preHdr.Version : 0;

            int compactedAnchorFiles = 0;
            long brotliSegments = 0;
            long brotliAnchors = 0;
            bool ftsOptimized = false;
            bool fullVacuumApplied = false;

            try
            {
                try { Execute(connection, null, "PRAGMA temp_store=FILE;"); } catch (SqliteException) { }

                // 1. Clean legacy anchor nulls if not yet flagged
                bool legacyDone = string.Equals(Scalar(connection, null, "SELECT value FROM meta WHERE key='legacy_compact_v1'") as string, "1", StringComparison.Ordinal);
                if (!legacyDone)
                {
                    onProgress?.Invoke("[1/5] Cleaning legacy file_anchors null fields...");
                    Write(cancellationToken, (db, tx) =>
                    {
                        Execute(db, tx, "CREATE TABLE IF NOT EXISTS file_anchors(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, anchors_json TEXT NOT NULL)");
                        var anchorBatch = new List<(long Id, string AnchorsJson)>(500);
                        long lastAnchorId = 0;
                        using var sel = Command(db, tx,
                            "SELECT file_id, anchors_json FROM file_anchors WHERE file_id > $lastId AND typeof(anchors_json) = 'text' AND (instr(anchors_json, '\"Page\":null') > 0 OR instr(anchors_json, '\"Paragraph\":null') > 0 OR instr(anchors_json, '\"Fields\":[]') > 0) ORDER BY file_id LIMIT 500",
                            ("$lastId", 0L));
                        using var upd = Command(db, tx, "UPDATE file_anchors SET anchors_json = $json WHERE file_id = $id", ("$json", ""), ("$id", 0L));
                        var pLast = sel.Parameters["$lastId"];
                        var pJson = upd.Parameters["$json"];
                        var pId = upd.Parameters["$id"];
                        upd.Prepare();
                        while (true)
                        {
                            anchorBatch.Clear();
                            pLast.Value = lastAnchorId;
                            using (var r = sel.ExecuteReader())
                            {
                                while (r.Read())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    long fid = r.GetInt64(0);
                                    string aj = Text(r, 1) ?? string.Empty;
                                    lastAnchorId = fid;
                                    var parsed = ReadAnchorsFromTable(aj);
                                    var compacted = new Dictionary<long, SourceAnchor>(parsed.Count);
                                    foreach (var kv in parsed) compacted[kv.Key] = NormalizeAnchorForStorage(kv.Value);
                                    anchorBatch.Add((fid, JsonSerializer.Serialize(compacted, CompactAnchorJson)));
                                }
                            }
                            if (anchorBatch.Count == 0) break;
                            foreach (var (fid, aj) in anchorBatch)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                StorageTextCodec.BindParameter(pJson, aj);
                                pId.Value = fid;
                                upd.ExecuteNonQuery();
                                compactedAnchorFiles++;
                            }
                        }
                        Execute(db, tx, "INSERT INTO meta(key,value) VALUES('legacy_compact_v1','1') ON CONFLICT(key) DO UPDATE SET value='1'");
                        return Array.Empty<string?>();
                    }, VectorEffect.None, invalidatesLexical: false);
                }

                // 2. Single-pass parallel Brotli compression across all remaining plain TEXT excerpts & anchors
                bool brotliDone = string.Equals(Scalar(connection, null, "SELECT value FROM meta WHERE key='brotli_compact_v1'") as string, "1", StringComparison.Ordinal);
                if (!brotliDone)
                {
                    int dop = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
                    var parallelOpts = new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = cancellationToken };

                    const int segBatchSize = 5000;
                    long lastSegId = 0;
                    long segBatches = 0;
                    long segScanned = 0;
                    var rawSegRows = new List<(long Id, string Text)>(segBatchSize);

                    onProgress?.Invoke($"[2/5] Brotli-compressing segments.excerpt (parallel dop={dop})...");
                    while (true)
                    {
                        rawSegRows.Clear();
                        using (var sel = Command(connection, null,
                            "SELECT id, excerpt FROM segments WHERE id > $lastId AND typeof(excerpt) = 'text' AND length(excerpt) >= 192 ORDER BY id LIMIT $lim",
                            ("$lastId", lastSegId), ("$lim", segBatchSize)))
                        using (var r = sel.ExecuteReader())
                        {
                            while (r.Read())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                long sid = r.GetInt64(0);
                                lastSegId = sid;
                                rawSegRows.Add((sid, r.GetString(1)));
                            }
                        }
                        if (rawSegRows.Count == 0) break;
                        segScanned += rawSegRows.Count;

                        var encoded = new byte[]?[rawSegRows.Count];
                        Parallel.For(0, rawSegRows.Count, parallelOpts, idx =>
                        {
                            if (StorageTextCodec.EncodeForSqlite(rawSegRows[idx].Text) is byte[] blob)
                                encoded[idx] = blob;
                        });

                        int writtenInBatch = 0;
                        Write(cancellationToken, (db, tx) =>
                        {
                            using var upd = Command(db, tx, "UPDATE segments SET excerpt = $ex WHERE id = $id", ("$ex", Array.Empty<byte>()), ("$id", 0L));
                            var pEx = upd.Parameters["$ex"];
                            var pId = upd.Parameters["$id"];
                            pEx.SqliteType = SqliteType.Blob;
                            upd.Prepare();
                            for (int i = 0; i < rawSegRows.Count; i++)
                            {
                                if (encoded[i] is byte[] blob)
                                {
                                    pEx.Value = blob;
                                    pId.Value = rawSegRows[i].Id;
                                    upd.ExecuteNonQuery();
                                    writtenInBatch++;
                                }
                            }
                            return Array.Empty<string?>();
                        }, VectorEffect.None, invalidatesLexical: false);

                        brotliSegments += writtenInBatch;
                        segBatches++;
                        if (segBatches % 20 == 0)
                        {
                            try { Execute(connection, null, "PRAGMA wal_checkpoint(PASSIVE);"); } catch (SqliteException) { }
                            onProgress?.Invoke($"      segments scanned={segScanned:N0}, compressed={brotliSegments:N0} (lastId={lastSegId})");
                        }
                    }

                    if (HasTable(connection, null, "file_anchors"))
                    {
                        const int faBatchSize = 1000;
                        long lastFaId = 0;
                        long faBatches = 0;
                        long faScanned = 0;
                        var rawFaRows = new List<(long Id, string Json)>(faBatchSize);

                        onProgress?.Invoke($"[2/5] Brotli-compressing file_anchors.anchors_json (parallel dop={dop})...");
                        while (true)
                        {
                            rawFaRows.Clear();
                            using (var sel = Command(connection, null,
                                "SELECT file_id, anchors_json FROM file_anchors WHERE file_id > $lastId AND typeof(anchors_json) = 'text' AND length(anchors_json) >= 192 ORDER BY file_id LIMIT $lim",
                                ("$lastId", lastFaId), ("$lim", faBatchSize)))
                            using (var r = sel.ExecuteReader())
                            {
                                while (r.Read())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    long fid = r.GetInt64(0);
                                    lastFaId = fid;
                                    rawFaRows.Add((fid, r.GetString(1)));
                                }
                            }
                            if (rawFaRows.Count == 0) break;
                            faScanned += rawFaRows.Count;

                            var encoded = new byte[]?[rawFaRows.Count];
                            Parallel.For(0, rawFaRows.Count, parallelOpts, idx =>
                            {
                                if (StorageTextCodec.EncodeForSqlite(rawFaRows[idx].Json) is byte[] blob)
                                    encoded[idx] = blob;
                            });

                            int writtenInBatch = 0;
                            Write(cancellationToken, (db, tx) =>
                            {
                                using var upd = Command(db, tx, "UPDATE file_anchors SET anchors_json = $aj WHERE file_id = $id", ("$aj", Array.Empty<byte>()), ("$id", 0L));
                                var pAj = upd.Parameters["$aj"];
                                var pId = upd.Parameters["$id"];
                                pAj.SqliteType = SqliteType.Blob;
                                upd.Prepare();
                                for (int i = 0; i < rawFaRows.Count; i++)
                                {
                                    if (encoded[i] is byte[] blob)
                                    {
                                        pAj.Value = blob;
                                        pId.Value = rawFaRows[i].Id;
                                        upd.ExecuteNonQuery();
                                        writtenInBatch++;
                                    }
                                }
                                return Array.Empty<string?>();
                            }, VectorEffect.None, invalidatesLexical: false);

                            brotliAnchors += writtenInBatch;
                            faBatches++;
                            if (faBatches % 20 == 0)
                            {
                                try { Execute(connection, null, "PRAGMA wal_checkpoint(PASSIVE);"); } catch (SqliteException) { }
                                onProgress?.Invoke($"      anchors scanned={faScanned:N0}, compressed={brotliAnchors:N0}");
                            }
                        }
                    }

                    Write(cancellationToken, (db, tx) =>
                    {
                        Execute(db, tx, "INSERT INTO meta(key,value) VALUES('brotli_compact_v1','1') ON CONFLICT(key) DO UPDATE SET value='1'");
                        return Array.Empty<string?>();
                    }, VectorEffect.None, invalidatesLexical: false);
                }

                // 3. Optimize FTS5 b-trees
                onProgress?.Invoke("[3/5] Optimizing FTS5 indexes...");
                Write(cancellationToken, (db, tx) =>
                {
                    Execute(db, tx, "INSERT INTO fts(fts) VALUES('optimize')");
                    if (HasTable(db, tx, "fts_seg"))
                        Execute(db, tx, "INSERT INTO fts_seg(fts_seg) VALUES('optimize')");
                    return Array.Empty<string?>();
                }, VectorEffect.MetadataOnly, invalidatesLexical: false);
                ftsOptimized = true;

                // 4. Reclaim freed pages & truncate NTFS database file
                bool readAcquired = false;
                bool auxAcquired = false;
                try
                {
                    AcquireAllReadSlots(cancellationToken);
                    readAcquired = true;
                    auxReadGate.Wait(cancellationToken);
                    auxAcquired = true;

                    ShrinkAllReadConnections();
                    SetAllReadConnectionsMmap(0);
                    try { Execute(connection, null, "PRAGMA mmap_size=0;"); } catch (SqliteException) { }
                    Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");

                    if (fullVacuum)
                    {
                        onProgress?.Invoke("[4/5] Running full VACUUM (falls back to incremental_vacuum if locked by concurrent reader)...");
                        try
                        {
                            Execute(connection, null, "VACUUM;");
                            Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                            fullVacuumApplied = true;
                        }
                        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
                        {
                            onProgress?.Invoke($"      VACUUM deferred ({ex.Message}); draining freelist via incremental_vacuum...");
                        }
                    }

                    if (!fullVacuumApplied && autoVacuum == 2)
                    {
                        if (Volatile.Read(ref lastObservedConnDataVersion) < 0)
                            Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version")));
                        Volatile.Write(ref inLocalWriteTx, 1);
                        try
                        {
                            long freelistCur = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                            while (freelistCur > 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                int step = (int)Math.Min(50_000L, freelistCur);
                                Execute(connection, null, $"PRAGMA incremental_vacuum({step});");
                                Execute(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                                long freelistNext = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                                if (freelistNext >= freelistCur) break;
                                freelistCur = freelistNext;
                            }
                            Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version")));
                        }
                        finally
                        {
                            Volatile.Write(ref inLocalWriteTx, 0);
                        }
                    }

                    try { Execute(connection, null, "PRAGMA optimize;"); } catch (SqliteException) { }
                    try { Execute(connection, null, "PRAGMA shrink_memory;"); } catch (SqliteException) { }
                }
                finally
                {
                    if (!disposed && connection != null)
                    {
                        try { Execute(connection, null, $"PRAGMA mmap_size={ComputeWriterMmapBytes(DatabasePath)};"); } catch (SqliteException) { }
                        SetAllReadConnectionsMmap(ComputeCurrentReaderMmapBytes());
                    }
                    if (auxAcquired) auxReadGate.Release();
                    if (readAcquired) ReleaseAllReadSlots();
                }

                long pagesAfter = Convert.ToInt64(Scalar(connection, null, "PRAGMA page_count"));
                long freelistAfter = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                long reclaimedPages = Math.Max(0L, pagesBefore - pagesAfter);
                if (reclaimedPages == 0 && freelistBefore > freelistAfter)
                    reclaimedPages = freelistBefore - freelistAfter;

                return (
                    DbBytesBefore: dbBytesBefore,
                    VecBytesBefore: vecBytesBefore,
                    VecVersionBefore: vecVersionBefore,
                    CompactedAnchorFiles: compactedAnchorFiles,
                    BrotliSegments: brotliSegments,
                    BrotliAnchors: brotliAnchors,
                    FtsOptimized: ftsOptimized,
                    FullVacuumApplied: fullVacuumApplied,
                    ReclaimedPages: reclaimedPages);
            }
            finally
            {
                if (!disposed && connection != null)
                {
                    try { Execute(connection, null, "PRAGMA temp_store=MEMORY; PRAGMA shrink_memory;"); } catch (SqliteException) { }
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        if (upgradeVecBinSq4)
        {
            onProgress?.Invoke("[5/6] Rebuilding .vecbin to v6 Group-32 SQ4 (streaming)...");
            _ = await RefreshVecBinAsync(forceStreaming: true, forceV4: false, useSq4: true, useSq4Group32: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        onProgress?.Invoke($"[6/6] Rebuilding .lexbin (MinDf={LexBinIndex.DefaultMinDf}) + .metabin sidecar...");
        _ = await RefreshLexBinAsync(minDf: LexBinIndex.DefaultMinDf, cancellationToken: cancellationToken).ConfigureAwait(false);

        return await RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            string qc = Scalar(connection!, null, "PRAGMA quick_check;") as string ?? string.Empty;
            bool quickCheckOk = string.Equals(qc, "ok", StringComparison.OrdinalIgnoreCase);
            long dbBytesAfter = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0L;
            string vecBinPath = DatabasePath + ".vecbin";
            long vecBytesAfter = File.Exists(vecBinPath) ? new FileInfo(vecBinPath).Length : 0L;
            int vecVersionAfter = CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out var postHdr) ? postHdr.Version : 0;

            return new DatabaseMaintenanceReport(
                sqlPhase.DbBytesBefore,
                dbBytesAfter,
                sqlPhase.VecBytesBefore,
                vecBytesAfter,
                sqlPhase.VecVersionBefore,
                vecVersionAfter,
                sqlPhase.CompactedAnchorFiles,
                sqlPhase.BrotliSegments,
                sqlPhase.BrotliAnchors,
                sqlPhase.FtsOptimized,
                sqlPhase.FullVacuumApplied,
                sqlPhase.ReclaimedPages,
                quickCheckOk);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reclaims unused database pages created by deleted segments or files during idle periods.</summary>
    public Task<int> IncrementalVacuumAsync(int maxPages = 500, CancellationToken cancellationToken = default) =>
        IncrementalVacuumAsync(maxPages, minFreelistPages: 1, cancellationToken);

    internal Task<int> IncrementalVacuumAsync(int maxPages, int minFreelistPages, CancellationToken cancellationToken = default) =>
        RunAsync(() =>
        {
            if (!writable || connection == null) return 0;
            var autoVacuum = Convert.ToInt64(Scalar(connection, null, "PRAGMA auto_vacuum"));
            if (autoVacuum != 2) return 0; // 2 = INCREMENTAL
            var freelistCount = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
            if (freelistCount <= 0 || freelistCount < minFreelistPages) return 0;
            if (Volatile.Read(ref lastObservedConnDataVersion) < 0)
                Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version")));
            Volatile.Write(ref inLocalWriteTx, 1);
            try
            {
                Execute(connection, null, $"PRAGMA incremental_vacuum({Math.Clamp(maxPages, 1, 5000)});");
                Volatile.Write(ref lastObservedConnDataVersion, Convert.ToInt64(Scalar(connection, null, "PRAGMA data_version")));
                var after = Convert.ToInt64(Scalar(connection, null, "PRAGMA freelist_count"));
                return (int)(freelistCount - after);
            }
            finally
            {
                Volatile.Write(ref inLocalWriteTx, 0);
            }
        }, cancellationToken);

    private static IndexSegment Segment(SqliteDataReader row, int start, bool vector) => new(row.GetString(start), row.GetString(start + 1),
        Number(row, start + 2), Number(row, start + 3), Text(row, start + 4), vector && !row.IsDBNull(start + 5) ? Decode((byte[])row.GetValue(start + 5)) : null);
    private static string? Text(SqliteDataReader row, int n) => StorageTextCodec.ReadString(row, n);
    private static double? Number(SqliteDataReader row, int n) => row.IsDBNull(n) ? null : row.GetDouble(n);
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object? Value)[] args)
    {
        var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg.Key, arg.Value ?? DBNull.Value);
        return cmd;
    }
    private static int Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object? Value)[] args)
    { using var cmd = Command(db, tx, sql, args); return cmd.ExecuteNonQuery(); }
    private static object? Scalar(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object? Value)[] args)
    { using var cmd = Command(db, tx, sql, args); var value = cmd.ExecuteScalar(); return value is DBNull ? null : value; }

    public Task<IReadOnlyList<PendingEmbeddingSegment>> ReadPendingEmbeddingSegmentsAsync(int limit, CancellationToken cancellationToken = default) =>
        ReadPendingEmbeddingSegmentsAsync(limit, 0L, cancellationToken);

    private static readonly Regex TrailingEmbeddingErrorPattern =
        new(@"(?:^|\s+)\d+\s+embedding errors:\s.*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    internal static bool TryResolveVectorOnlyPartial(string? detail, bool allSegmentsEmbedded, out string? updatedDetail, out bool promoteToDone)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            updatedDetail = null;
            promoteToDone = true;
            return true;
        }
        string cleaned = detail
            .Replace(FilePolicy.SampledInlineBackfillDetail, "", StringComparison.Ordinal)
            .Replace(FilePolicy.Legacy16SampledInlineBackfillDetail, "", StringComparison.Ordinal)
            .Replace(FilePolicy.LegacySampledInlineBackfillDetail, "", StringComparison.Ordinal)
            .Replace(FilePolicy.DeferredBackfillOnlyDetail, "", StringComparison.Ordinal)
            .Replace(FilePolicy.SemanticUnavailableDetail, "", StringComparison.Ordinal);
        if (allSegmentsEmbedded)
        {
            cleaned = TrailingEmbeddingErrorPattern.Replace(cleaned, "");
        }
        cleaned = cleaned.Trim();
        if (cleaned.Length == 0)
        {
            updatedDetail = null;
            promoteToDone = true;
            return true;
        }
        promoteToDone = false;
        updatedDetail = cleaned;
        return !string.Equals(cleaned, detail, StringComparison.Ordinal);
    }

    public Task<IReadOnlyList<PendingEmbeddingSegment>> ReadPendingEmbeddingSegmentsAsync(int limit, long afterId, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return Task.FromResult<IReadOnlyList<PendingEmbeddingSegment>>([]);
        return RunAuxReadAsync((db, tx) =>
        {
            bool hasPendingIndex = Convert.ToInt64(Scalar(db, tx,
                "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_pending_vec'")) == 1;
            string segHint = hasPendingIndex ? " INDEXED BY ix_segments_pending_vec" : "";
            using var cmd = Command(db, tx, $"""
                SELECT s.id, s.file, f.path, s.excerpt, s.kind, f.kind, f.info
                FROM segments s{segHint}
                JOIN files f ON s.file = f.id
                WHERE s.id > $afterId
                  AND s.vec IS NULL
                  AND {EmbeddableSegmentPredicate.Replace("kind", "s.kind", StringComparison.Ordinal).Replace("excerpt", "s.excerpt", StringComparison.Ordinal)}
                ORDER BY s.id
                LIMIT $limit
                """, ("$afterId", afterId), ("$limit", limit));
            using var r = cmd.ExecuteReader();
            var list = new List<PendingEmbeddingSegment>();
            while (r.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                long id = r.GetInt64(0);
                long fileId = r.GetInt64(1);
                string path = r.GetString(2);
                string excerpt = Text(r, 3) ?? string.Empty;
                string kind = r.GetString(4);
                string fileKind = r.GetString(5);
                string? info = r.IsDBNull(6) ? null : r.GetString(6);
                string title = FilePolicy.ResolveEmbeddingTitle(path, fileKind == "code", info);
                list.Add(new PendingEmbeddingSegment(id, fileId, path, title, excerpt, kind));
            }
            return (IReadOnlyList<PendingEmbeddingSegment>)list;
        }, cancellationToken);
    }

    public Task<int> SaveBackfilledVectorsAsync(IReadOnlyList<SegmentVectorUpdate> updates, CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0) return Task.FromResult(0);
        return RunAsync(() =>
        {
            int actualUpdated = 0;
            string? profileId = null;
            string? resolvedEncoding = null;
            string? prevFingerprint = null;
            string? newFingerprint = null;
            long currentEpoch = 0;
            long prevCount = 0;
            long prevMaxId = 0;
            long prevSumId = 0;
            long batchMaxSegId = 0;
            long batchSumSegId = 0;
            List<(long SegId, long FileId, sbyte[] Quantized, float Scale)>? deltaVecs = null;
            Dictionary<long, (ulong UnitHash, string Channel)>? segAnchors = null;
            string? vecBinPath = string.IsNullOrEmpty(DatabasePath) ? null : DatabasePath + ".vecbin";
            CompactVectorIndex.VecBinHeaderInfo baseHdr = default;
            string? expectedChainFp = null;
            string expectedChainEnc = string.Empty;
            long expectedChainEpoch = 0;
            if (vecBinPath is not null)
                _ = TryResolveDeltaChainTail(vecBinPath, out baseHdr, out expectedChainFp);
            bool canAppendDelta = expectedChainFp is not null && TryParseVecFingerprintPrefix(expectedChainFp, out expectedChainEnc, out expectedChainEpoch);

            WriteWithMutationFlag(cancellationToken, (db, tx) =>
            {
                profileId = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
                if (string.IsNullOrWhiteSpace(profileId))
                    throw new InvalidDataException("Set profile_id before storing any vectors.");

                var encBefore = Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string;
                string prevEnc = encBefore ?? string.Empty;
                var enc = encBefore ?? "int8";
                resolvedEncoding = enc;
                bool int8 = string.Equals(enc, "int8", StringComparison.OrdinalIgnoreCase);

                if (canAppendDelta)
                {
                    if (!string.Equals(baseHdr.ProfileId, profileId, StringComparison.Ordinal)
                        || !string.Equals(prevEnc, expectedChainEnc, StringComparison.Ordinal))
                    {
                        canAppendDelta = false;
                    }
                    else
                    {
                        currentEpoch = ReadVecEpoch(db, tx);
                        if (currentEpoch != expectedChainEpoch)
                        {
                            canAppendDelta = false;
                        }
                        else
                        {
                            var fpCache = Volatile.Read(ref cachedWriterVecFp);
                            if (fpCache is not null
                                && fpCache.DataVersion == lastWriteTxConnDataVersion
                                && string.Equals(fpCache.Encoding, prevEnc, StringComparison.Ordinal)
                                && fpCache.Epoch == currentEpoch)
                            {
                                prevCount = fpCache.Count;
                                prevMaxId = fpCache.MaxId;
                                prevSumId = fpCache.SumId;
                            }
                            else
                            {
                                var parts = ReadVecFingerprintParts(db, tx);
                                prevCount = parts.Count;
                                prevMaxId = parts.MaxId;
                                prevSumId = parts.SumId;
                            }
                            prevFingerprint = FormatVecFingerprint(prevEnc, currentEpoch, prevCount, prevMaxId, prevSumId);
                            if (!string.Equals(prevFingerprint, expectedChainFp, StringComparison.Ordinal))
                                canAppendDelta = false;
                        }
                    }
                }

                using var cmd = Command(db, tx,
                    $"UPDATE segments SET vec=$vec, modality='text' WHERE id=$id AND file=$file AND vec IS NULL AND {EmbeddableSegmentPredicate}",
                    ("$vec", (object)DBNull.Value), ("$id", 0L), ("$file", 0L));
                var vecParam = cmd.Parameters["$vec"];
                var idParam = cmd.Parameters["$id"];
                var fileParam = cmd.Parameters["$file"];
                cmd.Prepare();

                var affectedFiles = new HashSet<long>();
                float[]? scratch = canAppendDelta ? new float[CompactVectorIndex.Dimension] : null;
                batchMaxSegId = prevMaxId;
                foreach (var u in updates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    VectorContract.Validate(u.Vector);
                    byte[] encoded = Encode(u.Vector, int8);
                    vecParam.Value = encoded;
                    idParam.Value = u.Id;
                    fileParam.Value = u.FileId;
                    if (cmd.ExecuteNonQuery() > 0)
                    {
                        actualUpdated++;
                        affectedFiles.Add(u.FileId);
                        if (canAppendDelta)
                        {
                            if (u.Id > batchMaxSegId) batchMaxSegId = u.Id;
                            batchSumSegId += u.Id;
                            deltaVecs ??= new List<(long, long, sbyte[], float)>(updates.Count);
                            var q = new sbyte[CompactVectorIndex.Dimension];
                            CompactVectorIndex.QuantizeFromBlob(encoded, scratch!, q, out float scale);
                            deltaVecs.Add((u.Id, u.FileId, q, scale));
                        }
                    }
                }

                if (actualUpdated > 0 && encBefore is null)
                {
                    Execute(db, tx, "INSERT OR IGNORE INTO meta(key,value) VALUES('vector_encoding','int8')");
                }

                // Promote only files whose 'partial' status was caused solely by deferred/missing text embeddings.
                if (affectedFiles.Count > 0)
                {
                    var fidsJson = JsonSerializer.Serialize(affectedFiles);
                    var stillPendingFiles = new HashSet<long>();
                    using (var pendingCmd = Command(db, tx,
                        $"SELECT DISTINCT file FROM segments WHERE file IN (SELECT value FROM json_each($fids)) AND vec IS NULL AND {EmbeddableSegmentPredicate}",
                        ("$fids", fidsJson)))
                    using (var pendingRows = pendingCmd.ExecuteReader())
                    {
                        while (pendingRows.Read())
                            stillPendingFiles.Add(pendingRows.GetInt64(0));
                    }

                    var completedFiles = new List<long>();
                    foreach (var fileId in affectedFiles)
                    {
                        if (!stillPendingFiles.Contains(fileId))
                            completedFiles.Add(fileId);
                    }

                    if (completedFiles.Count > 0)
                    {
                        string completedJson = JsonSerializer.Serialize(completedFiles);
                        using var fileCmd = Command(db, tx,
                            "SELECT id, detail FROM files WHERE id IN (SELECT value FROM json_each($fids)) AND state='partial'",
                            ("$fids", completedJson));
                        var partialCandidates = new List<(long FileId, string? Detail)>();
                        using (var fileRows = fileCmd.ExecuteReader())
                        {
                            while (fileRows.Read())
                                partialCandidates.Add((fileRows.GetInt64(0), fileRows.IsDBNull(1) ? null : fileRows.GetString(1)));
                        }

                        if (partialCandidates.Count > 0)
                        {
                            var filesWithMissingNonName = new HashSet<long>();
                            using (var missingNonNameCmd = Command(db, tx,
                                "SELECT DISTINCT file FROM segments WHERE file IN (SELECT value FROM json_each($pFids)) AND vec IS NULL AND kind <> 'name'",
                                ("$pFids", JsonSerializer.Serialize(partialCandidates.Select(p => p.FileId)))))
                            using (var mRows = missingNonNameCmd.ExecuteReader())
                            {
                                while (mRows.Read())
                                    filesWithMissingNonName.Add(mRows.GetInt64(0));
                            }

                            using var doneCmd = Command(db, tx,
                                "UPDATE files SET state='done', detail=NULL WHERE id=$file AND state='partial'",
                                ("$file", 0L));
                            var pDoneFile = doneCmd.Parameters["$file"];
                            doneCmd.Prepare();

                            using var detailCmd = Command(db, tx,
                                "UPDATE files SET detail=$detail WHERE id=$file AND state='partial'",
                                ("$file", 0L), ("$detail", (object)DBNull.Value));
                            var pDetailFile = detailCmd.Parameters["$file"];
                            var pDetailVal = detailCmd.Parameters["$detail"];
                            detailCmd.Prepare();

                            foreach (var (fileId, detail) in partialCandidates)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                bool allSegmentsEmbedded = !filesWithMissingNonName.Contains(fileId);
                                if (TryResolveVectorOnlyPartial(detail, allSegmentsEmbedded, out var updatedDetail, out var promoteToDone))
                                {
                                    if (promoteToDone)
                                    {
                                        pDoneFile.Value = fileId;
                                        doneCmd.ExecuteNonQuery();
                                    }
                                    else
                                    {
                                        pDetailFile.Value = fileId;
                                        pDetailVal.Value = (object?)updatedDetail ?? DBNull.Value;
                                        detailCmd.ExecuteNonQuery();
                                    }
                                }
                            }
                        }
                    }

                    if (deltaVecs is { Count: > 0 })
                    {
                        segAnchors = new Dictionary<long, (ulong UnitHash, string Channel)>(deltaVecs.Count);
                        if (HasTable(db, tx, "file_anchors"))
                        {
                            using var faCmd = Command(db, tx,
                                "SELECT anchors_json FROM file_anchors WHERE file_id IN (SELECT value FROM json_each($fids))",
                                ("$fids", fidsJson));
                            using var faRows = faCmd.ExecuteReader();
                            while (faRows.Read())
                            {
                                foreach (var kv in ReadAnchorUnitsOnly(Text(faRows, 0) ?? string.Empty, wrappedInEnvelope: false))
                                    segAnchors[kv.Key] = (kv.Value.UnitHash, kv.Value.Channel);
                            }
                        }
                        if (segAnchors.Count < deltaVecs.Count)
                        {
                            var missingIds = new List<long>(deltaVecs.Count - segAnchors.Count);
                            foreach (var dv in deltaVecs)
                                if (!segAnchors.ContainsKey(dv.SegId)) missingIds.Add(dv.SegId);
                            if (missingIds.Count > 0)
                            {
                                using var segMetaCmd = Command(db, tx,
                                    "SELECT id, kind, modality, loc, loc_end FROM segments WHERE id IN (SELECT value FROM json_each($sids))",
                                    ("$sids", JsonSerializer.Serialize(missingIds)));
                                using var segMetaRows = segMetaCmd.ExecuteReader();
                                while (segMetaRows.Read())
                                {
                                    long sid = segMetaRows.GetInt64(0);
                                    string sKind = segMetaRows.GetString(1);
                                    string modality = segMetaRows.GetString(2);
                                    double? loc = Number(segMetaRows, 3);
                                    double? locEnd = Number(segMetaRows, 4);
                                    string ch = modality == "image" ? "page-visual" : modality;
                                    ulong uh = sKind is "name" or "chunk"
                                        ? FileUnitHash
                                        : CompactVectorIndex.ComputeUnitHash($"{sKind}:{loc}:{locEnd}");
                                    segAnchors[sid] = (uh, ch);
                                }
                            }
                        }
                        newFingerprint = FormatVecFingerprint(resolvedEncoding!, currentEpoch + 1, prevCount + deltaVecs.Count, batchMaxSegId, prevSumId + batchSumSegId);
                    }
                }

                var affectedPaths = new List<string?>(affectedFiles.Count);
                if (affectedFiles.Count > 0)
                {
                    using var pathCmd = Command(db, tx, "SELECT path FROM files WHERE id IN (SELECT value FROM json_each($ids))",
                        ("$ids", JsonSerializer.Serialize(affectedFiles)));
                    using var pathRows = pathCmd.ExecuteReader();
                    while (pathRows.Read())
                        affectedPaths.Add(pathRows.GetString(0));
                }
                return (affectedPaths, actualUpdated > 0);
            }, VectorEffect.Files, invalidatesLexical: false, autoAppendDelta: false);

            if (canAppendDelta && deltaVecs is { Count: > 0 } && vecBinPath is not null && !string.IsNullOrEmpty(prevFingerprint) && !string.IsNullOrEmpty(newFingerprint))
            {
                long newEpoch = currentEpoch + 1;
                long newCount = prevCount + deltaVecs.Count;
                Volatile.Write(ref cachedWriterVecFp, new WriterVecFpCache(
                    Volatile.Read(ref lastObservedConnDataVersion),
                    resolvedEncoding!,
                    newEpoch,
                    newCount,
                    batchMaxSegId,
                    prevSumId + batchSumSegId));

                var records = new CompactVectorIndex.DeltaVectorRecord[deltaVecs.Count];
                for (int i = 0; i < deltaVecs.Count; i++)
                {
                    var (segId, fileId, q, scale) = deltaVecs[i];
                    var (unitHash, channel) = segAnchors != null && segAnchors.TryGetValue(segId, out var meta)
                        ? meta
                        : (FileUnitHash, "text");
                    records[i] = new CompactVectorIndex.DeltaVectorRecord(segId, fileId, unitHash, scale, channel, q);
                }
                if (CompactVectorIndex.TryAppendVecBinDelta(vecBinPath, profileId!, prevFingerprint!, newFingerprint!, Array.Empty<long>(), records))
                {
                    try
                    {
                        var updatedDeltaInfo = new FileInfo(vecBinPath + ".delta");
                        Volatile.Write(ref cachedDeltaChainTail, updatedDeltaInfo.Exists
                            ? new DeltaChainTailCache(baseHdr.Fingerprint, updatedDeltaInfo.Length, newFingerprint!)
                            : null);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Volatile.Write(ref cachedDeltaChainTail, null);
                    }
                }
                else
                {
                    Volatile.Write(ref cachedDeltaChainTail, null);
                }
            }
            return actualUpdated;
        }, cancellationToken);
    }

    internal Task CheckpointWalAsync(bool truncate = false, CancellationToken cancellationToken = default)
    {
        if (readOnlyMode) return Task.CompletedTask;
        return RunAsync(() =>
        {
            if (!writable || connection is null) return 0;
            try
            {
                Execute(connection, null, truncate ? "PRAGMA wal_checkpoint(TRUNCATE);" : "PRAGMA wal_checkpoint(PASSIVE);");
            }
            catch (SqliteException) { }
            return 0;
        }, cancellationToken);
    }

    internal bool NeedsVecBinDeltaCompaction(long maxDeltaBytes = 24L * 1024 * 1024, int maxDeltaOps = 32_768)
    {
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath)) return false;
        string vecBinPath = DatabasePath + ".vecbin";
        string deltaPath = vecBinPath + ".delta";
        try
        {
            var fi = new FileInfo(deltaPath);
            if (!fi.Exists || fi.Length == 0) return false;
            if (fi.Length >= maxDeltaBytes) return true;
            if (fi.Length < 4L * 1024 * 1024) return false;
            if (CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out var hdr)
                && !string.IsNullOrEmpty(hdr.ProfileId)
                && CompactVectorIndex.TryInspectVecBinChain(vecBinPath, hdr.ProfileId, out _, out _, out int ops))
            {
                return ops >= maxDeltaOps;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    internal Task<VecBinIdleMaintenanceReason> InspectVecBinIdleMaintenanceAsync(long maxDeltaBytes = 24L * 1024 * 1024, int maxDeltaOps = 32_768, CancellationToken cancellationToken = default)
    {
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return Task.FromResult(VecBinIdleMaintenanceReason.None);
        if (NeedsVecBinDeltaCompaction(maxDeltaBytes, maxDeltaOps))
            return Task.FromResult(VecBinIdleMaintenanceReason.DeltaCompaction);

        string vecBinPath = DatabasePath + ".vecbin";
        return RunAuxReadAsync((db, tx) =>
        {
            if (!writable || string.IsNullOrEmpty(DatabasePath))
                return VecBinIdleMaintenanceReason.None;
            string? profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
            if (string.IsNullOrWhiteSpace(profile))
                return VecBinIdleMaintenanceReason.None;

            bool hasAnyVec = Scalar(db, tx, "SELECT 1 FROM segments WHERE vec IS NOT NULL LIMIT 1") is not null;
            if (!hasAnyVec)
                return VecBinIdleMaintenanceReason.None;

            if (!CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out var hdr)
                || !string.Equals(hdr.ProfileId, profile, StringComparison.Ordinal)
                || hdr.StoredDimension != ResolveVecBinStoredDimension(db, tx))
            {
                return VecBinIdleMaintenanceReason.StaleOrMissing;
            }

            if (hdr.Version < CompactVectorIndex.VecBinVersionV4 && hdr.Count >= CompactVectorIndex.IvfVectorThreshold)
                return VecBinIdleMaintenanceReason.UpgradeToV4;

            string dbEnc = Scalar(db, tx, "SELECT value FROM meta WHERE key='vector_encoding'") as string ?? string.Empty;
            long dbEpoch = ReadVecEpoch(db, tx);
            if (!TryResolveDeltaChainTail(vecBinPath, out _, out var tailFp)
                || tailFp is null
                || !TryParseVecFingerprint(tailFp, out var chainEnc, out long chainEpoch, out _, out _, out _)
                || !string.Equals(chainEnc, dbEnc, StringComparison.Ordinal)
                || chainEpoch != dbEpoch)
            {
                return VecBinIdleMaintenanceReason.StaleOrMissing;
            }

            return VecBinIdleMaintenanceReason.None;
        }, cancellationToken);
    }

    internal static int SweepOrphanVecBinScratchFiles(string? indexDirectory, TimeSpan? minAge = null)
    {
        if (string.IsNullOrWhiteSpace(indexDirectory) || !Directory.Exists(indexDirectory))
            return 0;
        DateTime cutoffUtc = DateTime.UtcNow - (minAge ?? TimeSpan.FromHours(1));
        int deleted = 0;
        try
        {
            foreach (var pattern in new[] { "*.vecbin.tmp.*", "*.pathbin.*.tmp", "*.lexbin.*.tmp" })
            {
                foreach (var file in Directory.EnumerateFiles(indexDirectory, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.Exists && fi.LastWriteTimeUtc <= cutoffUtc)
                        {
                            fi.Delete();
                            deleted++;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return deleted;
    }

    public Task<bool> RefreshVecBinAsync(CancellationToken cancellationToken = default)
        => RefreshVecBinAsync(forceStreaming: false, forceV4: false, cancellationToken);

    internal Task<bool> RefreshVecBinAsync(bool forceStreaming, CancellationToken cancellationToken = default)
        => RefreshVecBinAsync(forceStreaming, forceV4: false, cancellationToken);

    internal Task<bool> RefreshVecBinAsync(bool forceStreaming, bool forceV4, CancellationToken cancellationToken = default)
        => RefreshVecBinAsync(forceStreaming, forceV4, useSq4: false, cancellationToken);

    internal Task<bool> RefreshVecBinAsync(bool forceStreaming, bool forceV4, bool useSq4, CancellationToken cancellationToken = default)
        => RefreshVecBinAsync(forceStreaming, forceV4, useSq4, useSq4Group32: false, cancellationToken);

    internal async Task<bool> RefreshVecBinAsync(bool forceStreaming, bool forceV4, bool useSq4, bool useSq4Group32, CancellationToken cancellationToken = default)
    {
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return false;

        string vecBinPath = DatabasePath + ".vecbin";
        // Phase 1: stage to a temporary file under auxReadGate without blocking search or eviction prematurely.
        var stage = await RunAuxReadAsync<(bool AlreadyCurrent, bool Ready, string? StagedPath, string? ProfileId, string? VecFingerprint, int StoredDim)>((db, tx) =>
        {
            if (!writable || string.IsNullOrEmpty(DatabasePath))
                return default;
            string? profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
            if (string.IsNullOrWhiteSpace(profile))
                return default;

            var fpParts = ReadVecFingerprintParts(db, tx);
            if (fpParts.Count <= 0 || fpParts.Count > int.MaxValue)
                return default;

            string vecFingerprint = FormatVecFingerprint(fpParts.Encoding, fpParts.Epoch, fpParts.Count, fpParts.MaxId, fpParts.SumId);
            int storedDim = ResolveVecBinStoredDimension(db, tx);

            if (!forceStreaming
                && !forceV4
                && !useSq4
                && !useSq4Group32
                && CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out var existingHdr)
                && existingHdr.StoredDimension == storedDim
                && string.Equals(existingHdr.ProfileId, profile, StringComparison.Ordinal)
                && string.Equals(existingHdr.Fingerprint, vecFingerprint, StringComparison.Ordinal)
                && (fpParts.Count < CompactVectorIndex.IvfVectorThreshold || existingHdr.Version >= CompactVectorIndex.VecBinVersionV4)
                && !File.Exists(vecBinPath + ".delta"))
            {
                return (true, false, null, profile, vecFingerprint, storedDim);
            }

            if (forceStreaming || fpParts.Count >= StreamingVecBinThreshold)
            {
                if (!TryStreamStageVecBin(db, tx, cancellationToken, vecBinPath, vecFingerprint, profile, storedDim, (int)fpParts.Count, out var stagedPath, forceV4, useSq4, useSq4Group32)
                    || stagedPath is null)
                {
                    OnWarning?.Invoke($"Streaming .vecbin staging failed (vectors={fpParts.Count}).", null);
                    return default;
                }
                return (false, true, stagedPath, profile, vecFingerprint, storedDim);
            }

            var headerList = ReadHeaders(db, tx, cancellationToken, includeInfo: false);
            var headerDict = new Dictionary<long, IndexedFile>(headerList.Count);
            foreach (var h in headerList) headerDict[h.Id] = h;
            var index = new CompactVectorIndex(headerDict);
            AppendCompactVectors(db, tx, index, cancellationToken);
            if (index.Count <= 0)
                return default;

            if (!CompactVectorIndex.TryStageVecBin(vecBinPath, index, vecFingerprint, profile, out var smallStagedPath, storedDim, forceV4, useSq4: useSq4, useSq4Group32: useSq4Group32)
                || smallStagedPath is null)
            {
                OnWarning?.Invoke($"In-memory .vecbin staging failed (vectors={index.Count}, dim={storedDim}).", null);
                return default;
            }
            return (false, true, smallStagedPath, profile, vecFingerprint, storedDim);
        }, cancellationToken).ConfigureAwait(false);

        if (stage.AlreadyCurrent)
            return true;
        if (!stage.Ready || string.IsNullOrEmpty(stage.StagedPath))
            return false;

        string? tmpPath = stage.StagedPath;
        bool swapped = false;
        try
        {
            // Phase 2: acquire gates in canonical lock order (gate -> readGate -> auxReadGate),
            // verify fingerprint currency, evict active mmap handles, and atomically replace .vecbin.
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool readAcquired = false;
                bool auxAcquired = false;
                try
                {
                    await AcquireAllReadSlotsAsync(cancellationToken).ConfigureAwait(false);
                    readAcquired = true;
                    await auxReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    auxAcquired = true;

                    if (disposed || !writable || connection is null)
                    {
                        OnWarning?.Invoke("Staged .vecbin swap skipped because repository is closed or read-only.", null);
                        return false;
                    }

                    bool stillValid;
                    using (var tx = connection.BeginTransaction(deferred: true))
                    {
                        stillValid = string.Equals(Scalar(connection, tx, "SELECT value FROM meta WHERE key='profile_id'") as string, stage.ProfileId, StringComparison.Ordinal)
                            && string.Equals(ReadVecFingerprint(connection, tx), stage.VecFingerprint, StringComparison.Ordinal)
                            && ResolveVecBinStoredDimension(connection, tx) == stage.StoredDim;
                        tx.Commit();
                    }
                    if (!stillValid)
                    {
                        OnWarning?.Invoke("Staged .vecbin swap skipped due to concurrent vector fingerprint change.", null);
                        return false;
                    }

                    Volatile.Write(ref cachedWriterVecFp, null);
                    Volatile.Write(ref cachedDeltaChainTail, null);
                    try { if (auxReadConnection != null) Execute(auxReadConnection, null, "PRAGMA shrink_memory;"); } catch (SqliteException) { }

                    CompactVectorIndex? evicted = null;
                    lock (vectorCacheSync)
                    {
                        if (inflightVectorWrites != 0)
                        {
                            OnWarning?.Invoke("Staged .vecbin swap skipped due to inflight vector writes.", null);
                            return false;
                        }
                        if (vectorCache is { } cur)
                        {
                            evicted = cur.Index;
                            vectorCache = null;
                        }
                    }
                    evicted?.ReleaseMmap();

                    int[] retryDelaysMs = [50, 100, 200, 500];
                    for (int attempt = 0; ; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            File.Move(stage.StagedPath!, vecBinPath, overwrite: true);
                            tmpPath = null;
                            swapped = true;
                            try { if (File.Exists(vecBinPath + ".delta")) File.Delete(vecBinPath + ".delta"); } catch { }
                            break;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            if (attempt >= retryDelaysMs.Length)
                            {
                                OnWarning?.Invoke("Failed to swap staged .vecbin snapshot (file locked); old snapshot retained.", ex);
                                break;
                            }
                        }
                        await Task.Delay(retryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (auxAcquired) auxReadGate.Release();
                    if (readAcquired) ReleaseAllReadSlots();
                }
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpPath) && File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        if (!swapped)
            return false;

        await CheckpointWalAsync(truncate: false, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal bool TryInspectVecBin(out CompactVectorIndex.VecBinHeaderInfo info)
    {
        info = default;
        if (string.IsNullOrEmpty(DatabasePath)) return false;
        return CompactVectorIndex.TryInspectVecBinHeader(DatabasePath + ".vecbin", out info);
    }

    private long embeddingCacheWriteSeq;
    private long ocrCacheWriteSeq;

    public Task<IReadOnlyDictionary<int, CachedOcrPage>> ReadOcrCacheAsync(
        byte[] fileSha256, string modelProfile, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default)
    {
        if (fileSha256 is not { Length: 32 } || string.IsNullOrWhiteSpace(modelProfile)
            || pageIndices is null || pageIndices.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<int, CachedOcrPage>>(new Dictionary<int, CachedOcrPage>());

        var uniquePages = pageIndices.Where(p => p >= 0).Distinct().ToArray();
        if (uniquePages.Length == 0)
            return Task.FromResult<IReadOnlyDictionary<int, CachedOcrPage>>(new Dictionary<int, CachedOcrPage>());

        return RunReadAsync(() => ReadOnReader<IReadOnlyDictionary<int, CachedOcrPage>>(cancellationToken, (db, tx) =>
        {
            var map = new Dictionary<int, CachedOcrPage>(uniquePages.Length);
            if (!HasTable(db, tx, "ocr_cache")) return map;

            foreach (var chunk in uniquePages.Chunk(256))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                var inList = new System.Text.StringBuilder(chunk.Length * 5);
                cmd.Parameters.AddWithValue("$s", fileSha256);
                cmd.Parameters.AddWithValue("$m", modelProfile);
                for (int i = 0; i < chunk.Length; i++)
                {
                    if (i > 0) inList.Append(',');
                    string name = "$p" + i;
                    inList.Append(name);
                    cmd.Parameters.AddWithValue(name, chunk[i]);
                }
                cmd.CommandText = $"SELECT page_index, text, regions_json, truncated FROM ocr_cache WHERE sha256=$s AND model_profile=$m AND page_index IN ({inList})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    int pageIdx = reader.GetInt32(0);
                    string text = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    string regionsJson = reader.IsDBNull(2) ? "[]" : reader.GetString(2);
                    bool truncated = !reader.IsDBNull(3) && reader.GetInt64(3) != 0;
                    IReadOnlyList<OcrTextRegion> regions;
                    try
                    {
                        regions = JsonSerializer.Deserialize<OcrTextRegion[]>(regionsJson, MetadataJson) ?? [];
                    }
                    catch (JsonException)
                    {
                        regions = [];
                    }
                    map[pageIdx] = new CachedOcrPage(pageIdx, text, regions, truncated);
                }
            }
            return map;
        }), cancellationToken);
    }

    public Task UpsertOcrCacheAsync(
        byte[] fileSha256, string modelProfile, IReadOnlyList<CachedOcrPage> entries, CancellationToken cancellationToken = default)
    {
        if (fileSha256 is not { Length: 32 } || string.IsNullOrWhiteSpace(modelProfile)
            || entries is null || entries.Count == 0 || readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return Task.CompletedTask;

        var dedup = new Dictionary<int, CachedOcrPage>(entries.Count);
        foreach (var e in entries)
        {
            if (e is not null && e.PageIndex >= 0)
                dedup[e.PageIndex] = e;
        }
        if (dedup.Count == 0) return Task.CompletedTask;

        var uniqueEntries = dedup.Values.ToArray();
        return RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            if (!writable || connection is null) return false;
            string nowUtc = DateTimeOffset.UtcNow.ToString("O");
            Write(cancellationToken, (db, tx) =>
            {
                if (!HasTable(db, tx, "ocr_cache")) return Array.Empty<string?>();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO ocr_cache(sha256, page_index, model_profile, text, regions_json, truncated, updated_utc)
                    VALUES($s, $p, $m, $t, $r, $tr, $u)
                    ON CONFLICT(sha256, page_index, model_profile) DO UPDATE SET
                        text=excluded.text, regions_json=excluded.regions_json, truncated=excluded.truncated, updated_utc=excluded.updated_utc
                    """;
                var pSha = cmd.Parameters.Add("$s", SqliteType.Blob);
                var pPage = cmd.Parameters.Add("$p", SqliteType.Integer);
                var pProf = cmd.Parameters.Add("$m", SqliteType.Text);
                var pText = cmd.Parameters.Add("$t", SqliteType.Text);
                var pReg = cmd.Parameters.Add("$r", SqliteType.Text);
                var pTr = cmd.Parameters.Add("$tr", SqliteType.Integer);
                var pUtc = cmd.Parameters.Add("$u", SqliteType.Text);
                cmd.Prepare();
                pSha.Value = fileSha256;
                pProf.Value = modelProfile;
                pUtc.Value = nowUtc;
                foreach (var entry in uniqueEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pPage.Value = entry.PageIndex;
                    pText.Value = entry.Text ?? string.Empty;
                    pReg.Value = JsonSerializer.Serialize(entry.Regions ?? [], MetadataJson);
                    pTr.Value = entry.Truncated ? 1 : 0;
                    cmd.ExecuteNonQuery();
                }

                if (Interlocked.Increment(ref ocrCacheWriteSeq) % 64 == 1)
                {
                    Execute(db, tx, """
                        DELETE FROM ocr_cache
                        WHERE (sha256, page_index, model_profile) IN (
                            SELECT sha256, page_index, model_profile FROM ocr_cache
                            ORDER BY updated_utc DESC LIMIT -1 OFFSET 200000
                        )
                        """);
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return true;
        }, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, byte[]>> ReadEmbeddingCacheAsync(
        string profileId, IReadOnlyList<byte[]> promptHashes, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profileId) || promptHashes is null || promptHashes.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(new Dictionary<string, byte[]>(StringComparer.Ordinal));

        var unique = new Dictionary<string, byte[]>(promptHashes.Count, StringComparer.Ordinal);
        foreach (var h in promptHashes)
        {
            if (h is { Length: 32 })
                unique.TryAdd(Convert.ToHexString(h), h);
        }
        if (unique.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(new Dictionary<string, byte[]>(StringComparer.Ordinal));

        var ordered = unique.Values.ToArray();
        return RunReadAsync(() => ReadOnReader<IReadOnlyDictionary<string, byte[]>>(cancellationToken, (db, tx) =>
        {
            var map = new Dictionary<string, byte[]>(ordered.Length, StringComparer.Ordinal);
            if (!HasTable(db, tx, "embedding_cache")) return map;

            foreach (var chunk in ordered.Chunk(256))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                var inList = new System.Text.StringBuilder(chunk.Length * 5);
                cmd.Parameters.AddWithValue("$p", profileId);
                for (int i = 0; i < chunk.Length; i++)
                {
                    if (i > 0) inList.Append(',');
                    string name = "$h" + i;
                    inList.Append(name);
                    cmd.Parameters.AddWithValue(name, chunk[i]);
                }
                cmd.CommandText = $"SELECT prompt_hash, vec FROM embedding_cache WHERE profile_id=$p AND prompt_hash IN ({inList})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                    var hashBytes = (byte[])reader.GetValue(0);
                    var vecBytes = (byte[])reader.GetValue(1);
                    if (hashBytes.Length == 32 && vecBytes.Length == VectorContract.Int8ByteCount)
                        map[Convert.ToHexString(hashBytes)] = vecBytes;
                }
            }
            return map;
        }), cancellationToken);
    }

    public Task UpsertEmbeddingCacheAsync(
        string profileId, IReadOnlyList<(byte[] PromptHash, byte[] VecBlob)> entries, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profileId) || entries is null || entries.Count == 0
            || readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return Task.CompletedTask;

        var dedup = new Dictionary<string, (byte[] PromptHash, byte[] VecBlob)>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.PromptHash is { Length: 32 } && entry.VecBlob is { Length: VectorContract.Int8ByteCount })
                dedup[Convert.ToHexString(entry.PromptHash)] = entry;
        }
        if (dedup.Count == 0) return Task.CompletedTask;

        var uniqueEntries = dedup.Values.ToArray();
        return RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            if (!writable || connection is null) return false;
            string nowUtc = DateTimeOffset.UtcNow.ToString("O");
            Write(cancellationToken, (db, tx) =>
            {
                if (!HasTable(db, tx, "embedding_cache")) return Array.Empty<string?>();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO embedding_cache(profile_id, prompt_hash, vec, updated_utc)
                    VALUES($p, $h, $v, $u)
                    ON CONFLICT(profile_id, prompt_hash) DO UPDATE SET vec=excluded.vec, updated_utc=excluded.updated_utc
                    """;
                var pProf = cmd.Parameters.Add("$p", SqliteType.Text);
                var pHash = cmd.Parameters.Add("$h", SqliteType.Blob);
                var pVec = cmd.Parameters.Add("$v", SqliteType.Blob);
                var pUtc = cmd.Parameters.Add("$u", SqliteType.Text);
                cmd.Prepare();
                pProf.Value = profileId;
                pUtc.Value = nowUtc;
                foreach (var (h, v) in uniqueEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pHash.Value = h;
                    pVec.Value = v;
                    cmd.ExecuteNonQuery();
                }

                if (Interlocked.Increment(ref embeddingCacheWriteSeq) % 64 == 1)
                {
                    Execute(db, tx, """
                        DELETE FROM embedding_cache
                        WHERE (profile_id, prompt_hash) IN (
                            SELECT profile_id, prompt_hash FROM embedding_cache
                            ORDER BY updated_utc DESC LIMIT -1 OFFSET 500000
                        )
                        """);
                }
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return true;
        }, cancellationToken);
    }

    internal Task<bool> BackfillEmbeddingInfoIfMissingAsync(EmbeddingInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Dimension != VectorContract.Dimension || string.IsNullOrWhiteSpace(info.ProfileId))
            throw new InvalidDataException("Invalid embedding info.");
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return Task.FromResult(false);

        return RunAsync(() =>
        {
            InitializeCore(cancellationToken);
            if (!writable || connection is null) return false;
            bool backfilled = false;
            Write(cancellationToken, (db, tx) =>
            {
                string? existingInfo = Scalar(db, tx, "SELECT value FROM meta WHERE key='embedding_info'") as string;
                if (!string.IsNullOrWhiteSpace(existingInfo)) return Array.Empty<string?>();
                string? profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
                if (string.IsNullOrWhiteSpace(profile)) return Array.Empty<string?>();
                if (!string.Equals(profile, info.ProfileId, StringComparison.Ordinal)
                    && !FilePolicy.IsCompatibleProfile(info.ProfileId, profile))
                {
                    return Array.Empty<string?>();
                }
                string serialized = JsonSerializer.Serialize(info, MetadataJson);
                Execute(db, tx, "INSERT INTO meta(key,value) VALUES('embedding_info',$value) ON CONFLICT(key) DO NOTHING", ("$value", serialized));
                backfilled = true;
                // Keep VectorEffect.None so vec_epoch and existing .vecbin fingerprints remain valid until swapped.
                return Array.Empty<string?>();
            }, VectorEffect.None, invalidatesLexical: false);
            return backfilled;
        }, cancellationToken);
    }

    public async Task<bool> TryUpgradeVecBinToV3Async(CancellationToken cancellationToken = default)
    {
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return false;

        string vecBinPath = DatabasePath + ".vecbin";
        string? profile = null;
        string? vecFingerprint = null;
        int storedDim = 0;
        long seqAtStart = 0;

        bool eligible = await RunReadAsync(() =>
        {
            if (!writable || connection is null) return false;
            return ReadOnReader(cancellationToken, (db, tx) =>
            {
                profile = Scalar(db, tx, "SELECT value FROM meta WHERE key='profile_id'") as string;
                if (string.IsNullOrWhiteSpace(profile)) return false;
                storedDim = ResolveVecBinStoredDimension(db, tx);
                if (storedDim != CompactVectorIndex.MrlDimension) return false;
                vecFingerprint = ReadVecFingerprint(db, tx);
                lock (vectorCacheSync)
                {
                    if (inflightVectorWrites != 0) return false;
                    seqAtStart = vectorWriteSeq;
                }
                return true;
            });
        }, cancellationToken).ConfigureAwait(false);

        if (!eligible || string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(vecFingerprint))
            return false;
        if (!CompactVectorIndex.TryInspectVecBinHeader(vecBinPath, out var header) || header.Version >= 3)
            return false;
        if (!string.Equals(header.ProfileId, profile, StringComparison.Ordinal)
            || !string.Equals(header.Fingerprint, vecFingerprint, StringComparison.Ordinal))
            return false;

        if (header.Count >= CompactVectorIndex.IvfVectorThreshold)
            return await RefreshVecBinAsync(cancellationToken).ConfigureAwait(false);

        string? tmpPath = null;
        try
        {
            bool staged = await Task.Run(
                () => CompactVectorIndex.TryStageVecBinUpgradeToV3(vecBinPath, vecFingerprint, profile, out tmpPath, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (!staged || tmpPath is not { Length: > 0 } stagedPath)
                return false;

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool readAcquired = false;
                bool auxAcquired = false;
                try
                {
                    await AcquireAllReadSlotsAsync(cancellationToken).ConfigureAwait(false);
                    readAcquired = true;
                    await auxReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    auxAcquired = true;

                    if (disposed || !writable || connection is null) return false;
                    bool stillValid;
                    using (var tx = connection.BeginTransaction(deferred: true))
                    {
                        stillValid = ReadVecFingerprint(connection, tx) == vecFingerprint
                            && ResolveVecBinStoredDimension(connection, tx) == CompactVectorIndex.MrlDimension;
                        tx.Commit();
                    }
                    if (!stillValid) return false;

                    CompactVectorIndex? evicted = null;
                    lock (vectorCacheSync)
                    {
                        if (inflightVectorWrites != 0 || vectorWriteSeq != seqAtStart)
                            return false;
                        if (vectorCache is { } cur)
                        {
                            evicted = cur.Index;
                            vectorCache = null;
                        }
                    }
                    evicted?.ReleaseMmap();

                    int[] retryDelaysMs = [50, 100, 200];
                    for (int attempt = 0; ; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            File.Move(stagedPath, vecBinPath, overwrite: true);
                            tmpPath = null;
                            return true;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            if (attempt >= retryDelaysMs.Length)
                                return false;
                        }
                        await Task.Delay(retryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (auxAcquired) auxReadGate.Release();
                    if (readAcquired) ReleaseAllReadSlots();
                }
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpPath) && File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    internal bool HasWarmLexBin()
    {
        lock (vectorCacheSync)
            return lexBinCache is not null;
    }

    private string ResolveLexBinPath()
    {
        if (readOnlyMode
            && !string.Equals(Path.GetFileName(DatabasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase)
            && Environment.GetEnvironmentVariable("WINSIGHT_LEXBIN_PATH") is { Length: > 0 } overridePath
            && File.Exists(overridePath))
            return overridePath;
        return DatabasePath + ".lexbin";
    }

    internal SegmentMetaMmap? TryGetMetaMmap()
    {
        if (string.IsNullOrEmpty(DatabasePath)) return null;
        lock (vectorCacheSync)
        {
            if (metaMmapCache is not null) return metaMmapCache;
            if (metaMmapChecked) return null;
            metaMmapChecked = true;
            if (SegmentMetaMmap.TryOpen(DatabasePath + ".metabin", out var idx) && idx is not null)
            {
                metaMmapCache = idx;
                return idx;
            }
            return null;
        }
    }

    internal Dictionary<string, int> EstimateTermDocumentFrequencies(IReadOnlyList<string> terms, int dfCap = 301)
    {
        var result = new Dictionary<string, int>(terms.Count, StringComparer.OrdinalIgnoreCase);
        if (disposed || terms.Count == 0 || dfCap <= 0 || string.IsNullOrEmpty(DatabasePath) || !File.Exists(DatabasePath))
            return result;

        var pending = new List<string>(terms.Count);
        using (var lexLease = TryPinLexBin(out var lex))
        {
            foreach (var raw in terms)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string term = raw.Trim();
                if (result.ContainsKey(term)) continue;
                if (lex is not null)
                {
                    string norm = SearchText.NormalizeLowerFast(term);
                    int lexDf = Math.Max(
                        lex.GetTermDf(LexBinIndex.ColGroupNameBody, norm),
                        lex.GetTermDf(LexBinIndex.ColGroupSeg, norm));
                    if (lexDf >= LexBinIndex.DefaultMinDf)
                    {
                        result[term] = Math.Max(lexDf, dfCap);
                        continue;
                    }
                }
                pending.Add(term);
            }
        }

        if (pending.Count == 0)
            return result;

        try
        {
            using var db = Open(DatabasePath, SqliteOpenMode.ReadOnly, isAuxRead: true);
            bool hasFtsSeg = HasTable(db, null, "fts_seg");
            var sw = Stopwatch.StartNew();

            using var ftsCmd = db.CreateCommand();
            ftsCmd.CommandText = "SELECT COUNT(*) FROM (SELECT rowid FROM fts WHERE fts MATCH $tok LIMIT $cap)";
            var tokParam = ftsCmd.CreateParameter();
            tokParam.ParameterName = "$tok";
            ftsCmd.Parameters.Add(tokParam);
            ftsCmd.Parameters.AddWithValue("$cap", dfCap);

            SqliteCommand? segCmd = null;
            SqliteParameter? segTokParam = null;
            if (hasFtsSeg)
            {
                segCmd = db.CreateCommand();
                segCmd.CommandText = "SELECT COUNT(*) FROM (SELECT rowid FROM fts_seg WHERE fts_seg MATCH $tok LIMIT $cap)";
                segTokParam = segCmd.CreateParameter();
                segTokParam.ParameterName = "$tok";
                segCmd.Parameters.Add(segTokParam);
                segCmd.Parameters.AddWithValue("$cap", dfCap);
            }

            try
            {
                foreach (var term in pending)
                {
                    if (sw.ElapsedMilliseconds >= 15) break;
                    string escaped = "\"" + term.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
                    int count = 0;
                    try
                    {
                        tokParam.Value = escaped;
                        count = Convert.ToInt32(ftsCmd.ExecuteScalar() ?? 0);
                    }
                    catch (SqliteException)
                    {
                        count = 0;
                    }
                    if (segCmd is not null && segTokParam is not null && count < dfCap && SearchText.ContainsCjk(term))
                    {
                        try
                        {
                            segTokParam.Value = escaped;
                            int segCount = Convert.ToInt32(segCmd.ExecuteScalar() ?? 0);
                            if (segCount > count) count = segCount;
                        }
                        catch (SqliteException) { }
                    }
                    result[term] = count;
                }
            }
            finally
            {
                segCmd?.Dispose();
            }
        }
        catch (SqliteException) { }
        catch (IOException) { }

        return result;
    }

    internal LexBinIndex.MmapLease? TryPinLexBin(out LexBinIndex? index)
    {
        index = null;
        if (disposed || string.IsNullOrEmpty(DatabasePath))
            return null;
        string lexBinPath = ResolveLexBinPath();
        lock (vectorCacheSync)
        {
            if (disposed) return null;
            if (lexBinCache is { } cur
                && string.Equals(cur.Path, lexBinPath, StringComparison.OrdinalIgnoreCase)
                && cur.Index.TryPinMmap(out var existingLease))
            {
                index = cur.Index;
                return existingLease;
            }
            if (lexBinCache is { } stale && !string.Equals(stale.Path, lexBinPath, StringComparison.OrdinalIgnoreCase))
            {
                lexBinCache = null;
                stale.Index.ReleaseMmap();
            }
            else
            {
                lexBinCache = null;
            }
        }

        if (!File.Exists(lexBinPath) || !LexBinIndex.TryOpen(lexBinPath, out var opened) || opened is null)
            return null;

        LexBinIndex? duplicateToRelease = null;
        LexBinIndex.MmapLease? lease = null;
        lock (vectorCacheSync)
        {
            if (!disposed)
            {
                if (lexBinCache is { } raced
                    && string.Equals(raced.Path, lexBinPath, StringComparison.OrdinalIgnoreCase)
                    && raced.Index.TryPinMmap(out lease))
                {
                    duplicateToRelease = opened;
                    index = raced.Index;
                    opened = null;
                }
                else if (opened.TryPinMmap(out lease))
                {
                    lexBinCache = (lexBinPath, opened);
                    index = opened;
                    opened = null;
                }
            }
        }
        duplicateToRelease?.ReleaseMmap();
        opened?.ReleaseMmap();
        return lease;
    }

    internal async Task<bool> InspectLexBinIdleMaintenanceNeededAsync(CancellationToken cancellationToken = default)
    {
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return false;

        string lexBinPath = DatabasePath + ".lexbin";
        return await RunAuxReadAsync(bool (db, tx) =>
        {
            if (!writable) return false;
            if (HasTable(db, tx, "fts_seg")) return false;
            long totalSegs = Convert.ToInt64(Scalar(db, tx, "SELECT COUNT(*) FROM fts_docsize") ?? 0L);
            if (totalSegs < LexBinIndex.DefaultMinDf)
                return false;

            if (!File.Exists(lexBinPath))
                return true;

            using var lease = TryPinLexBin(out var lex);
            if (lex is null)
                return true;

            long dbLexEpoch = ReadLexEpoch(db, tx);
            long dbMaxSegId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments") ?? 0L);
            return lex.Version != LexBinIndex.CurrentVersion
                || lex.MinDf != LexBinIndex.DefaultMinDf
                || dbLexEpoch < lex.LexEpoch
                || (dbLexEpoch > lex.LexEpoch && dbMaxSegId == lex.MaxIndexedSegId)
                || totalSegs < lex.TotalSegmentsAtBuild
                || dbMaxSegId < lex.MaxIndexedSegId
                || (dbMaxSegId - lex.MaxIndexedSegId) > LexBinIndex.MaxDeltaSegSpan;
        }, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<(bool Built, int TermCount, long FileBytes, double ElapsedMs)> ExportLexBinAsync(
        string targetPath,
        int minDf = LexBinIndex.DefaultMinDf,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrEmpty(DatabasePath))
            return (false, 0, 0, 0);

        return await RunAuxReadAsync((db, tx) =>
        {
            long sw0 = Stopwatch.GetTimestamp();
            long dbLexEpoch = ReadLexEpoch(db, tx);
            bool built = LexBinIndex.BuildFromSqlite(db, tx, targetPath, minDf, dbLexEpoch, cancellationToken);
            double elapsedMs = Stopwatch.GetElapsedTime(sw0).TotalMilliseconds;
            if (!built || !File.Exists(targetPath))
                return (false, 0, 0L, elapsedMs);
            long bytes = new FileInfo(targetPath).Length;
            int termCount = LexBinIndex.TryOpen(targetPath, out var opened) && opened is not null ? opened.TermCount : 0;
            opened?.ReleaseMmap();
            return (true, termCount, bytes, elapsedMs);
        }, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> RefreshLexBinAsync(int minDf = LexBinIndex.DefaultMinDf, CancellationToken cancellationToken = default)
    {
        if (readOnlyMode || string.IsNullOrEmpty(DatabasePath))
            return false;

        string lexBinPath = DatabasePath + ".lexbin";
        string stageTarget = lexBinPath + $".stage.{Guid.NewGuid():N}";
        string? stagedPath = null;
        try
        {
            var stage = await RunAuxReadAsync<(bool Built, long LexEpoch, long MaxSegId)>((db, tx) =>
            {
                if (!writable) return default;
                long dbLexEpoch = ReadLexEpoch(db, tx);
                long dbMaxSegId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments") ?? 0L);
                bool ok = LexBinIndex.BuildFromSqlite(db, tx, stageTarget, minDf, dbLexEpoch, cancellationToken);
                if (!ok) return default;
                SegmentMetaMmap.BuildFromDatabase(db, tx, DatabasePath + ".metabin", cancellationToken);
                stagedPath = stageTarget;
                return (true, dbLexEpoch, dbMaxSegId);
            }, cancellationToken).ConfigureAwait(false);

            if (!stage.Built || stagedPath is null || !File.Exists(stagedPath))
                return false;

            string moveSource = stagedPath;

            bool swapped = false;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool readAcquired = false;
                bool auxAcquired = false;
                try
                {
                    await AcquireAllReadSlotsAsync(cancellationToken).ConfigureAwait(false);
                    readAcquired = true;
                    await auxReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    auxAcquired = true;

                    if (disposed || !writable || connection is null)
                        return false;

                    LexBinIndex? evictedLex = null;
                    SegmentMetaMmap? evictedMeta = null;
                    lock (vectorCacheSync)
                    {
                        evictedLex = lexBinCache?.Index;
                        lexBinCache = null;
                        evictedMeta = metaMmapCache;
                        metaMmapCache = null;
                        metaMmapChecked = false;
                    }
                    evictedLex?.ReleaseMmap();
                    evictedMeta?.Dispose();

                    int[] retryDelaysMs = [50, 100, 200, 500];
                    for (int attempt = 0; ; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            File.Move(moveSource, lexBinPath, overwrite: true);
                            stagedPath = null;
                            swapped = true;
                            break;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            if (attempt >= retryDelaysMs.Length)
                                break;
                        }
                        await Task.Delay(retryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (auxAcquired) auxReadGate.Release();
                    if (readAcquired) ReleaseAllReadSlots();
                }
            }
            finally
            {
                gate.Release();
            }

            if (swapped)
            {
                using var pinLexLease = TryPinLexBin(out _);
            }
            return swapped;
        }
        finally
        {
            if (!string.IsNullOrEmpty(stagedPath) && File.Exists(stagedPath))
            {
                try { File.Delete(stagedPath); } catch { }
            }
            if (File.Exists(stageTarget))
            {
                try { File.Delete(stageTarget); } catch { }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        await AcquireAllReadSlotsAsync(CancellationToken.None).ConfigureAwait(false);
        await auxReadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            CompactVectorIndex? evicted;
            LexBinIndex? evictedLex;
            SegmentMetaMmap? evictedMeta;
            lock (vectorCacheSync)
            {
                evicted = vectorCache?.Index;
                vectorCache = null;
                headerCache = null;
                evictedLex = lexBinCache?.Index;
                lexBinCache = null;
                evictedMeta = metaMmapCache;
                metaMmapCache = null;
                metaMmapChecked = false;
                ClearWordEvidenceCacheLocked();
                Interlocked.Increment(ref externalHydrationGen);
                hotCaches.ClearHydration();
                emptyExcerptVecCache = null;
                schemaFlagsCache = null;
                dirtyVectorPaths.Clear();
                dirtyVectorSeqs.Clear();
                dirtyHeaderPaths.Clear();
            }
            evicted?.ReleaseMmap();
            evictedLex?.ReleaseMmap();
            evictedMeta?.Dispose();
            cachedUpsertStmts?.Dispose();
            cachedUpsertStmts = null;
            Volatile.Write(ref cachedWriterVecFp, null);
            Volatile.Write(ref cachedDeltaChainTail, null);
            Volatile.Write(ref cachedSegmentVectorCounts, null);
            auxReadConnection?.Dispose();
            auxReadConnection = null;
            lock (readPoolSync)
            {
                foreach (var r in allReadConnections)
                {
                    if (!ReferenceEquals(r, connection))
                    {
                        try { r.Dispose(); } catch { }
                    }
                }
                allReadConnections.Clear();
                while (readPool.TryDequeue(out _)) { }
            }
            readConnection = null;
            connection?.Dispose();
            Volatile.Write(ref connection, null);
        }
        finally
        {
            auxReadGate.Release();
            ReleaseAllReadSlots();
            gate.Release();
        }
    }


    public static async Task<Schema6MigrationResult> MigrateSchema5ToSchema6Async(
        string sourceDbPath,
        string targetDbPath,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePath(sourceDbPath);
        ValidatePath(targetDbPath);
        string sourceFull = Path.GetFullPath(sourceDbPath);
        string targetFull = Path.GetFullPath(targetDbPath);
        if (string.Equals(sourceFull, targetFull, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Source and target database paths must differ.", nameof(targetDbPath));
        if (!File.Exists(sourceFull))
            throw new FileNotFoundException("Source Schema 5 database does not exist.", sourceFull);
        if (File.Exists(targetFull))
            throw new IOException($"Target database already exists: {targetFull}");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (var ro = Open(sourceFull, SqliteOpenMode.ReadOnly))
        {
            int srcVer = ValidateSchema(ro);
            if (srcVer != 5)
                throw new InvalidDataException($"Expected Schema 5 source database, got user_version={srcVer}.");
            string? marker = Scalar(ro, null, "SELECT value FROM meta WHERE key=$key", ("$key", MarkerKey)) as string;
            if (marker != null && marker != LegacySchema5Format)
                throw new InvalidDataException($"Unsupported Schema 5 format marker '{marker}'.");
        }

        if (Path.GetDirectoryName(targetFull) is { Length: > 0 } targetDir)
            Directory.CreateDirectory(targetDir);
        string tempTarget = targetFull + ".migrating." + Guid.NewGuid().ToString("N");

        static void CleanupTemp(string dbFile)
        {
            foreach (var p in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }

        try
        {
            progress?.Invoke($"Copying source database '{Path.GetFileName(sourceFull)}' to scratch target...");
            string walPath = sourceFull + "-wal";
            if (File.Exists(walPath) && new FileInfo(walPath).Length > 0)
            {
                using var srcConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourceFull, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 60 }.ToString());
                using var dstConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tempTarget, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 60 }.ToString());
                srcConn.Open();
                dstConn.Open();
                srcConn.BackupDatabase(dstConn);
            }
            else
            {
                File.Copy(sourceFull, tempTarget, overwrite: false);
            }
            cancellationToken.ThrowIfCancellationRequested();

            long filesCount, segmentsCount, segmentsWithVecCount, vecByteLengthSum, fileAnchorsCount, indexTasksCount, usnCheckpointsCount;
            string vecFingerprint;
            long expectedFtsRows = 0;
            string dictFp;

            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tempTarget, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 60 }.ToString()))
            {
                db.Open();
                using (var preTx = db.BeginTransaction())
                {
                    filesCount = Convert.ToInt64(Scalar(db, preTx, "SELECT COUNT(*) FROM files"));
                    segmentsCount = Convert.ToInt64(Scalar(db, preTx, "SELECT COUNT(*) FROM segments"));
                    segmentsWithVecCount = Convert.ToInt64(Scalar(db, preTx, "SELECT COUNT(*) FROM segments WHERE vec IS NOT NULL"));
                    vecByteLengthSum = Convert.ToInt64(Scalar(db, preTx, "SELECT COALESCE(SUM(length(vec)), 0) FROM segments WHERE vec IS NOT NULL"));
                    vecFingerprint = ReadVecFingerprint(db, preTx);
                    fileAnchorsCount = HasTable(db, preTx, "file_anchors") ? Convert.ToInt64(Scalar(db, preTx, "SELECT COUNT(*) FROM file_anchors")) : 0L;
                    indexTasksCount = HasTable(db, preTx, "index_tasks") ? Convert.ToInt64(Scalar(db, preTx, "SELECT COUNT(*) FROM index_tasks")) : 0L;
                    usnCheckpointsCount = HasTable(db, preTx, "usn_checkpoints") ? Convert.ToInt64(Scalar(db, preTx, "SELECT COUNT(*) FROM usn_checkpoints")) : 0L;
                    preTx.Commit();
                }

                progress?.Invoke($"Source verified (files={filesCount:N0}, segments={segmentsCount:N0}, vecs={segmentsWithVecCount:N0}); rebuilding unified FTS6...");
                Execute(db, null, "PRAGMA foreign_keys=OFF; PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-524288; PRAGMA mmap_size=0;");

                Execute(db, null, "DROP TABLE IF EXISTS fts_seg;");
                Execute(db, null, "DROP TABLE IF EXISTS fts;");
                Execute(db, null, $"CREATE VIRTUAL TABLE fts USING fts5(name,body,seg,content='',contentless_delete=1,tokenize=\"{Tokenizer}\");");
                Execute(db, null, "INSERT INTO fts(fts, rank) VALUES('automerge', 0);");

                Execute(db, null, "CREATE TABLE IF NOT EXISTS file_anchors(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, anchors_json TEXT NOT NULL);");
                Execute(db, null, "CREATE TABLE IF NOT EXISTS index_tasks (path TEXT PRIMARY KEY,root TEXT NOT NULL,code INTEGER NOT NULL,kind TEXT NOT NULL,tombstone TEXT,state TEXT NOT NULL,attempts INTEGER NOT NULL DEFAULT 0,due_utc TEXT NOT NULL,seen_utc TEXT NOT NULL,reason TEXT);");
                Execute(db, null, "CREATE TABLE IF NOT EXISTS usn_checkpoints (volume_serial TEXT PRIMARY KEY, journal_id TEXT, next_usn TEXT, reconcile_utc TEXT);");
                Execute(db, null, "CREATE TABLE IF NOT EXISTS embedding_cache (profile_id TEXT NOT NULL, prompt_hash BLOB NOT NULL, vec BLOB NOT NULL, updated_utc TEXT NOT NULL, PRIMARY KEY (profile_id, prompt_hash)) WITHOUT ROWID;");
                Execute(db, null, "CREATE TABLE IF NOT EXISTS ocr_cache (sha256 BLOB NOT NULL, page_index INTEGER NOT NULL, model_profile TEXT NOT NULL, text TEXT NOT NULL, regions_json TEXT NOT NULL, truncated INTEGER NOT NULL, updated_utc TEXT NOT NULL, PRIMARY KEY (sha256, page_index, model_profile)) WITHOUT ROWID;");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS files_state ON files(state,kind);");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_files_path_nocase ON files(path COLLATE NOCASE);");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS segments_file ON segments(file);");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_segments_vec ON segments(file, id, kind, modality, loc, loc_end) WHERE vec IS NOT NULL;");
                Execute(db, null, $"CREATE INDEX IF NOT EXISTS ix_segments_pending_vec ON segments(id, file, kind) WHERE vec IS NULL AND {EmbeddableSegmentPredicate};");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_segments_vec_empty_excerpt ON segments(id, file) WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0);");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_index_tasks_due ON index_tasks(state, due_utc);");
                Execute(db, null, "CREATE INDEX IF NOT EXISTS ix_index_tasks_seen ON index_tasks(seen_utc);");

                const int BatchSize = 16384;
                const int BatchesPerCommit = 16;
                using var selectCmd = db.CreateCommand();
                selectCmd.CommandText = "SELECT s.id, s.kind, s.excerpt, f.path FROM segments s JOIN files f ON f.id = s.file WHERE s.id > $lastId ORDER BY s.id LIMIT " + BatchSize;
                var pLastId = selectCmd.Parameters.Add("$lastId", SqliteType.Integer);
                selectCmd.Prepare();

                using var ftsCmd = db.CreateCommand();
                ftsCmd.CommandText = "INSERT INTO fts(rowid,name,body,seg) VALUES($id,$name,$body,$seg)";
                var pFtsId = ftsCmd.Parameters.Add("$id", SqliteType.Integer);
                var pFtsName = ftsCmd.Parameters.Add("$name", SqliteType.Text);
                var pFtsBody = ftsCmd.Parameters.Add("$body", SqliteType.Text);
                var pFtsSeg = ftsCmd.Parameters.Add("$seg", SqliteType.Text);
                ftsCmd.Prepare();

                long lastSegId = 0;
                long processedSegs = 0;
                int batchIndex = 0;
                var firstRaw = FetchMigrationRawBatch(selectCmd, pLastId, ref lastSegId, BatchSize, cancellationToken);
                processedSegs += firstRaw.Count;
                var curTokenized = firstRaw.Count > 0 ? TokenizeMigrationBatch(firstRaw, cancellationToken) : null;

                SqliteTransaction? tx = null;
                int batchesInTx = 0;
                try
                {
                    if (curTokenized is not null)
                    {
                        tx = db.BeginTransaction();
                        selectCmd.Transaction = tx;
                        ftsCmd.Transaction = tx;
                    }
                    while (curTokenized is not null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var nextRaw = FetchMigrationRawBatch(selectCmd, pLastId, ref lastSegId, BatchSize, cancellationToken);
                        processedSegs += nextRaw.Count;
                        var nextTask = nextRaw.Count > 0
                            ? Task.Run(() => TokenizeMigrationBatch(nextRaw, cancellationToken), cancellationToken)
                            : null;

                        for (int i = 0; i < curTokenized.Length; i++)
                        {
                            ref readonly var row = ref curTokenized[i];
                            pFtsId.Value = row.SegId;
                            pFtsName.Value = row.NormName;
                            pFtsBody.Value = row.NormBody;
                            pFtsSeg.Value = row.SegTokens;
                            ftsCmd.ExecuteNonQuery();
                            expectedFtsRows++;
                        }
                        batchesInTx++;
                        batchIndex++;

                        curTokenized = nextTask is not null ? await nextTask.ConfigureAwait(false) : null;
                        if (batchesInTx >= BatchesPerCommit || curTokenized is null)
                        {
                            tx?.Commit();
                            tx?.Dispose();
                            tx = null;
                            batchesInTx = 0;
                            progress?.Invoke($"Rebuilt unified FTS6: {processedSegs:N0}/{segmentsCount:N0} segments ({expectedFtsRows:N0} FTS rows, {clock.Elapsed.TotalSeconds:F1}s)");
                            if (curTokenized is not null)
                            {
                                tx = db.BeginTransaction();
                                selectCmd.Transaction = tx;
                                ftsCmd.Transaction = tx;
                            }
                        }
                    }
                }
                finally
                {
                    if (tx is not null)
                    {
                        try { tx.Dispose(); } catch { }
                    }
                }

                dictFp = NativeSegmenter.Fingerprint(Array.Empty<string>());
                progress?.Invoke($"Optimizing unified FTS5 b-tree ({expectedFtsRows:N0} rows)...");
                using (var finTx = db.BeginTransaction())
                {
                    Execute(db, finTx, "INSERT INTO fts(fts) VALUES('optimize');");
                    Execute(db, finTx, "INSERT INTO fts(fts, rank) VALUES('automerge', 4);");
                    Execute(db, finTx, "INSERT OR REPLACE INTO meta(key, value) VALUES('native_format', $fmt);", ("$fmt", NativeFormat));
                    Execute(db, finTx, "INSERT OR REPLACE INTO meta(key, value) VALUES('lexicon_schema', $ls);", ("$ls", IndexRebuildCoordinator.LexiconSchema));
                    if (!string.IsNullOrEmpty(dictFp))
                        Execute(db, finTx, "INSERT OR REPLACE INTO meta(key, value) VALUES('dictionary_fingerprint', $fp);", ("$fp", dictFp));
                    finTx.Commit();
                }

                Execute(db, null, "PRAGMA user_version = 6;");
                Execute(db, null, "PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA wal_checkpoint(TRUNCATE);");
            }

            progress?.Invoke("Running post-migration Schema 6 & C-DATA-01 reconciliation gate...");
            await using (var verifyRepo = new SqliteIndexRepository(tempTarget, readOnly: false))
            {
                await verifyRepo.InitializeAsync(cancellationToken).ConfigureAwait(false);
                if (verifyRepo.schemaVersion != 6 || !verifyRepo.writable)
                    throw new InvalidDataException($"Post-migration repository did not open writable in Schema 6 (schema={verifyRepo.schemaVersion}, writable={verifyRepo.writable}).");
            }

            string quickCheck;
            long afterFtsDocs;
            using (var ro = Open(tempTarget, SqliteOpenMode.ReadOnly))
            {
                if (ValidateSchema(ro) != 6)
                    throw new InvalidDataException("Post-migration ValidateSchema check did not return 6.");
                using var tx = ro.BeginTransaction();
                long afterFiles = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM files"));
                long afterSegs = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM segments"));
                long afterVecs = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM segments WHERE vec IS NOT NULL"));
                long afterVecBytes = Convert.ToInt64(Scalar(ro, tx, "SELECT COALESCE(SUM(length(vec)), 0) FROM segments WHERE vec IS NOT NULL"));
                string afterVecFp = ReadVecFingerprint(ro, tx);
                long afterAnchors = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM file_anchors"));
                long afterTasks = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM index_tasks"));
                long afterUsn = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM usn_checkpoints"));
                afterFtsDocs = Convert.ToInt64(Scalar(ro, tx, "SELECT COUNT(*) FROM fts_docsize"));
                quickCheck = Scalar(ro, tx, "PRAGMA quick_check") as string ?? "";

                if (afterFiles != filesCount || afterSegs != segmentsCount || afterVecs != segmentsWithVecCount
                    || afterVecBytes != vecByteLengthSum || !string.Equals(afterVecFp, vecFingerprint, StringComparison.Ordinal)
                    || afterAnchors != fileAnchorsCount || afterTasks != indexTasksCount || afterUsn != usnCheckpointsCount
                    || afterFtsDocs != expectedFtsRows || !string.Equals(quickCheck, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Migration reconciliation failed: files {afterFiles}/{filesCount}, segs {afterSegs}/{segmentsCount}, " +
                        $"vecs {afterVecs}/{segmentsWithVecCount}, vecBytes {afterVecBytes}/{vecByteLengthSum}, " +
                        $"vecFp {afterVecFp}/{vecFingerprint}, anchors {afterAnchors}/{fileAnchorsCount}, " +
                        $"tasks {afterTasks}/{indexTasksCount}, usn {afterUsn}/{usnCheckpointsCount}, " +
                        $"fts {afterFtsDocs}/{expectedFtsRows}, quick_check={quickCheck}.");
                }
            }

            foreach (var sidecar in new[] { tempTarget + "-wal", tempTarget + "-shm" })
            {
                if (File.Exists(sidecar))
                {
                    if (new FileInfo(sidecar).Length > 0 && sidecar.EndsWith("-wal", StringComparison.Ordinal))
                    {
                        using var ckConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tempTarget, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
                        ckConn.Open();
                        Execute(ckConn, null, "PRAGMA wal_checkpoint(TRUNCATE);");
                    }
                    try { File.Delete(sidecar); } catch { }
                }
            }

            File.Move(tempTarget, targetFull);
            clock.Stop();
            progress?.Invoke($"Migration complete in {clock.Elapsed.TotalSeconds:F2}s.");
            return new Schema6MigrationResult(
                sourceFull,
                targetFull,
                filesCount,
                segmentsCount,
                segmentsWithVecCount,
                vecByteLengthSum,
                vecFingerprint,
                fileAnchorsCount,
                indexTasksCount,
                usnCheckpointsCount,
                afterFtsDocs,
                dictFp,
                quickCheck,
                Math.Round(clock.Elapsed.TotalSeconds, 3));
        }
        catch
        {
            CleanupTemp(tempTarget);
            throw;
        }
    }

    private readonly record struct MigrationFtsRow(long SegId, string NormName, string NormBody, string SegTokens);

    private static List<(long SegId, string Kind, string? Excerpt, string Path)> FetchMigrationRawBatch(
        SqliteCommand selectCmd,
        SqliteParameter pLastId,
        ref long lastSegId,
        int batchSize,
        CancellationToken ct)
    {
        pLastId.Value = lastSegId;
        var rows = new List<(long SegId, string Kind, string? Excerpt, string Path)>(batchSize);
        using var r = selectCmd.ExecuteReader();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            long segId = r.GetInt64(0);
            lastSegId = segId;
            rows.Add((segId, r.GetString(1), Text(r, 2), r.GetString(3)));
        }
        return rows;
    }

    private static MigrationFtsRow[] TokenizeMigrationBatch(
        List<(long SegId, string Kind, string? Excerpt, string Path)> raw,
        CancellationToken ct)
    {
        int n = raw.Count;
        var normNames = new string[n];
        var normBodies = new string[n];
        var segInputs = new string[n];
        var includeFlags = new bool[n];

        if (n >= 64)
        {
            Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16), CancellationToken = ct }, i =>
            {
                PrepareRawMigrationRow(raw[i], out normNames[i], out normBodies[i], out segInputs[i], out includeFlags[i]);
            });
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                PrepareRawMigrationRow(raw[i], out normNames[i], out normBodies[i], out segInputs[i], out includeFlags[i]);
            }
        }

        var nonEmptyInputs = new List<string>(n);
        var nonEmptyIndices = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            if (includeFlags[i] && segInputs[i].Length > 0)
            {
                nonEmptyInputs.Add(segInputs[i]);
                nonEmptyIndices.Add(i);
            }
        }

        var segTokens = new string[n];
        Array.Fill(segTokens, "");
        if (nonEmptyInputs.Count > 0)
        {
            var outputs = SearchText.SegmentedTokensBatchFromNormalized(nonEmptyInputs);
            for (int k = 0; k < nonEmptyIndices.Count; k++)
                segTokens[nonEmptyIndices[k]] = outputs[k];
        }

        int outCount = 0;
        for (int i = 0; i < n; i++)
            if (includeFlags[i]) outCount++;
        var result = new MigrationFtsRow[outCount];
        int pos = 0;
        for (int i = 0; i < n; i++)
        {
            if (includeFlags[i])
                result[pos++] = new MigrationFtsRow(raw[i].SegId, normNames[i], normBodies[i], segTokens[i]);
        }
        return result;
    }

    private static void PrepareRawMigrationRow(
        in (long SegId, string Kind, string? Excerpt, string Path) row,
        out string normName,
        out string normBody,
        out string segInput,
        out bool include)
    {
        if (string.Equals(row.Kind, "name", StringComparison.Ordinal))
        {
            string slash = row.Path.Replace('\\', '/');
            int last = slash.LastIndexOf('/');
            string rawName = last < 0 ? slash : slash[(last + 1)..];
            string rawDir = last < 0 ? "" : slash[..last].Replace('/', ' ');
            normName = rawName.Length == 0 ? "" : SearchText.Normalize(rawName);
            normBody = rawDir.Length == 0 ? "" : SearchText.Normalize(rawDir);
            segInput = normName.Length == 0 ? normBody : normBody.Length == 0 ? normName : normName + " " + normBody;
        }
        else
        {
            normName = "";
            normBody = string.IsNullOrEmpty(row.Excerpt) ? "" : SearchText.Normalize(row.Excerpt);
            segInput = normBody;
        }
        include = normName.Length > 0 || normBody.Length > 0;
    }

    /// <summary>Query-side tokens for the segmented FTS channel; empty when the segmenter is unusable.</summary>

    private static readonly string Schema = $$"""
        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
        CREATE TABLE files(id INTEGER PRIMARY KEY,path TEXT NOT NULL UNIQUE,kind TEXT NOT NULL,size INTEGER NOT NULL,mtime REAL NOT NULL,
            inode INTEGER NOT NULL,device INTEGER NOT NULL,state TEXT NOT NULL DEFAULT 'pending',detail TEXT,info TEXT,indexed_at REAL);
        CREATE INDEX files_state ON files(state,kind);
        CREATE INDEX ix_files_path_nocase ON files(path COLLATE NOCASE);
        CREATE TABLE segments(id INTEGER PRIMARY KEY,file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,kind TEXT NOT NULL,
            modality TEXT NOT NULL,loc REAL,loc_end REAL,excerpt TEXT,vec BLOB);
        CREATE INDEX segments_file ON segments(file);
        CREATE INDEX ix_segments_vec ON segments(file, id, kind, modality, loc, loc_end) WHERE vec IS NOT NULL;
        CREATE INDEX ix_segments_pending_vec ON segments(id, file, kind) WHERE vec IS NULL AND {{EmbeddableSegmentPredicate}};
        CREATE INDEX ix_segments_vec_empty_excerpt ON segments(id, file) WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0);
        CREATE TABLE file_anchors(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, anchors_json TEXT NOT NULL);
        CREATE VIRTUAL TABLE fts USING fts5(name,body,seg,content='',contentless_delete=1,tokenize="{{Tokenizer}}");
        CREATE TABLE IF NOT EXISTS index_tasks (path TEXT PRIMARY KEY,root TEXT NOT NULL,code INTEGER NOT NULL,kind TEXT NOT NULL,tombstone TEXT,state TEXT NOT NULL,attempts INTEGER NOT NULL DEFAULT 0,due_utc TEXT NOT NULL,seen_utc TEXT NOT NULL,reason TEXT);
        CREATE INDEX IF NOT EXISTS ix_index_tasks_due ON index_tasks(state, due_utc);
        CREATE INDEX IF NOT EXISTS ix_index_tasks_seen ON index_tasks(seen_utc);
        CREATE TABLE IF NOT EXISTS usn_checkpoints (volume_serial TEXT PRIMARY KEY, journal_id TEXT, next_usn TEXT, reconcile_utc TEXT);
        CREATE TABLE IF NOT EXISTS embedding_cache (profile_id TEXT NOT NULL, prompt_hash BLOB NOT NULL, vec BLOB NOT NULL, updated_utc TEXT NOT NULL, PRIMARY KEY (profile_id, prompt_hash)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS ocr_cache (sha256 BLOB NOT NULL, page_index INTEGER NOT NULL, model_profile TEXT NOT NULL, text TEXT NOT NULL, regions_json TEXT NOT NULL, truncated INTEGER NOT NULL, updated_utc TEXT NOT NULL, PRIMARY KEY (sha256, page_index, model_profile)) WITHOUT ROWID;
        INSERT OR IGNORE INTO meta(key,value) VALUES('lexicon_schema','3');
        INSERT OR IGNORE INTO meta(key,value) VALUES('dictionary_fingerprint','');
        PRAGMA user_version=6;
        """;
}

public sealed record DatabaseMaintenanceReport(
    long DbBytesBefore,
    long DbBytesAfter,
    long VecBinBytesBefore,
    long VecBinBytesAfter,
    int VecBinVersionBefore,
    int VecBinVersionAfter,
    int CompactedAnchorFiles,
    long BrotliSegments,
    long BrotliAnchors,
    bool FtsOptimized,
    bool FullVacuumApplied,
    long ReclaimedPages,
    bool QuickCheckOk);

public sealed record Schema6MigrationResult(
    string SourcePath,
    string TargetPath,
    long FilesCount,
    long SegmentsCount,
    long SegmentsWithVecCount,
    long VecByteLengthSum,
    string VecFingerprint,
    long FileAnchorsCount,
    long IndexTasksCount,
    long UsnCheckpointsCount,
    long FtsDocCount,
    string DictionaryFingerprint,
    string IntegrityCheck,
    double ElapsedSeconds);

internal enum IndexInitializationStage { SchemaCreated, BeforePublish }
internal sealed record WordEvidence(long FileId, double Rank, double Coverage, IndexSegment Segment, string? Snippet, bool ExactLiteralsVerified = false, bool Segmented = false);
internal sealed record SearchSnapshot(IReadOnlyList<IndexedFile> Files, IReadOnlyList<WordEvidence> Words, string? Profile);
internal sealed record CompactSearchSnapshot(
    IReadOnlyDictionary<long, IndexedFile> Headers,
    CompactVectorIndex? Vectors,
    IReadOnlyList<WordEvidence> Words,
    string? Profile,
    CompactVectorIndex.MmapLease? MmapLease = null,
    Lazy<PathSearchIndex>? PathIndex = null,
    long LexicalSeq = 0) : IDisposable
{
    public void Dispose() => MmapLease?.Dispose();
}

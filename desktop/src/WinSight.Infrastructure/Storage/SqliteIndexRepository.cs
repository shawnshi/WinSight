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
public sealed partial class SqliteIndexRepository : IIndexRepository, IUsnCheckpointRepository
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
    private const int MaxDeletedSegIds = 65_536;
    private readonly HashSet<long> deletedSegIds = new();
    private bool deletedSegIdsOverflowed;
    private ulong cachedDbGenerationHash;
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
                var genId = Scalar(db, null, "SELECT value FROM meta WHERE key='db_generation_id'") as string;
                if (string.IsNullOrWhiteSpace(genId))
                {
                    genId = Guid.NewGuid().ToString("N");
                    Execute(db, null, "INSERT INTO meta(key,value) VALUES('db_generation_id',$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$v", genId));
                }
                cachedDbGenerationHash = SegmentMetaMmap.HashGenerationId(genId);
            }
            else
            {
                var roGenId = Scalar(db, null, "SELECT value FROM meta WHERE key='db_generation_id'") as string;
                cachedDbGenerationHash = SegmentMetaMmap.HashGenerationId(roGenId);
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
                    Execute(db, null, "PRAGMA busy_timeout=5000;");
                    Execute(db, null, $"PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-65536; PRAGMA mmap_size={mmapBytes}; PRAGMA journal_size_limit=67108864;");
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
                    Execute(db, null, "PRAGMA busy_timeout=5000;");
                    Execute(db, null, $"PRAGMA temp_store=MEMORY; PRAGMA cache_size={readCacheKb};");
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
            catch (SqliteException ex)
            {
                OnWarning?.Invoke($"SQLite PRAGMA initialization warning on '{Path.GetFileName(path)}'.", ex);
            }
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
                using var interruptReg = ct.CanBeCanceled && db.Handle is { IsInvalid: false }
                    ? ct.Register(static state =>
                    {
                        var conn = (SqliteConnection)state!;
                        try
                        {
                            if (conn.State == System.Data.ConnectionState.Open && conn.Handle is { IsInvalid: false } handle)
                                SQLitePCL.raw.sqlite3_interrupt(handle);
                        }
                        catch { }
                    }, db)
                    : default;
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

    private (List<string> DeletedDuplicates, bool VectorsMutated) UpsertFileInternal(SqliteConnection db, SqliteTransaction tx, IndexedFile file, CancellationToken ct,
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
            {
                RecordDeletedFileSegments(db, tx, id);
                stmts.DeleteOldSegments(id);
            }
        }
        else
        {
            id = Convert.ToInt64(Scalar(db, tx,
                "INSERT INTO files(path,kind,size,mtime,inode,device,state,detail,info,indexed_at) VALUES($path,$kind,$size,$mtime,0,0,$state,$detail,$info,$now) " +
                "ON CONFLICT(path) DO UPDATE SET kind=excluded.kind,size=excluded.size,mtime=excluded.mtime,state=excluded.state,detail=excluded.detail,info=excluded.info,indexed_at=excluded.indexed_at RETURNING id",
                ("$path", file.Path), ("$kind", file.Kind), ("$size", file.Size), ("$mtime", file.ModifiedTime), ("$state", file.State), ("$detail", file.Detail), ("$info", cleanInfo), ("$now", nowSec)));
            if (existing is not null)
            {
                RecordDeletedFileSegments(db, tx, id);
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

    private void RecordDeletedFileSegments(SqliteConnection db, SqliteTransaction tx, long fileId)
    {
        lock (vectorCacheSync)
        {
            if (deletedSegIdsOverflowed) return;
        }
        using var cmd = Command(db, tx, "SELECT id FROM segments WHERE file=$id", ("$id", fileId));
        using var r = cmd.ExecuteReader();
        List<long>? ids = null;
        while (r.Read())
        {
            ids ??= new List<long>(8);
            ids.Add(r.GetInt64(0));
        }
        if (ids is not { Count: > 0 }) return;
        lock (vectorCacheSync)
        {
            if (deletedSegIdsOverflowed) return;
            foreach (var sid in ids)
            {
                if (deletedSegIds.Count >= MaxDeletedSegIds)
                {
                    deletedSegIds.Clear();
                    deletedSegIdsOverflowed = true;
                    break;
                }
                deletedSegIds.Add(sid);
            }
        }
    }

    private (HashSet<long>? DeletedSegs, bool Overflowed, ulong GenHash) SnapshotLexGuard()
    {
        lock (vectorCacheSync)
        {
            if (deletedSegIdsOverflowed)
                return (null, true, cachedDbGenerationHash);
            return (deletedSegIds.Count > 0 ? new HashSet<long>(deletedSegIds) : null, false, cachedDbGenerationHash);
        }
    }

    private bool DeleteFileInternal(SqliteConnection db, SqliteTransaction tx, string path, VecBinDeltaCollector? deltaCollector = null)
    {
        var delIdObj = Scalar(db, tx, "SELECT id FROM files WHERE path=$path", ("$path", path));
        long delId = delIdObj is null ? 0L : Convert.ToInt64(delIdObj);
        bool hadVectors;
        if (deltaCollector is not null)
        {
            hadVectors = delId > 0 && deltaCollector.RecordRemovedFileVectors(db, tx, delId);
        }
        else
        {
            hadVectors = delId > 0 && Scalar(db, tx, "SELECT 1 FROM segments WHERE file=$id AND vec IS NOT NULL LIMIT 1", ("$id", delId)) is not null;
        }
        if (delId > 0)
            RecordDeletedFileSegments(db, tx, delId);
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

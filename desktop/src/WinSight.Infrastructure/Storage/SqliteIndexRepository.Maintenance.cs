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

public sealed partial class SqliteIndexRepository
{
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
                        state=CASE WHEN index_tasks.state='Failed' AND index_tasks.attempts>=8 THEN 'Failed' ELSE excluded.state END,
                        attempts=CASE WHEN index_tasks.state='Failed' AND index_tasks.attempts>=8 THEN index_tasks.attempts ELSE max(index_tasks.attempts, excluded.attempts) END,
                        due_utc=CASE WHEN index_tasks.state='Failed' AND index_tasks.attempts>=8 THEN index_tasks.due_utc ELSE excluded.due_utc END,
                        seen_utc=index_tasks.seen_utc,
                        reason=CASE WHEN index_tasks.state='Failed' AND index_tasks.attempts>=8 THEN index_tasks.reason ELSE excluded.reason END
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
        SegmentMetaMmap? evictedMeta = null;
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
                evictedMeta = metaMmapCache;
                metaMmapCache = null;
                metaMmapChecked = false;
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
        evictedMeta?.Release();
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

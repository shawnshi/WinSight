using Microsoft.Data.Sqlite;
using WinSight.Infrastructure.Extraction;

namespace WinSight.Infrastructure.Storage;

/// <summary>Outcome of one rebuild window. Both databases are reported so the caller can keep the old one as a
/// restore point instead of assuming the switch happened.</summary>
public sealed record RebuildOutcome(bool Switched, string? Generation, string? PreviousDirectory, string? Detail);

/// <summary>
/// One window that produces a new index generation for both a lexicon change and a model change, then switches
/// atomically. The live database keeps serving reads while staging is built; a failed validation restores it.
/// </summary>
public static class IndexRebuildCoordinator
{
    public const string GenerationKey = "generation_id";
    public const string LexiconSchemaKey = "lexicon_schema";
    /// <summary>3 = jieba search-mode index tokens with term frequency, shared normalization, token-aware chunking.</summary>
    public const string LexiconSchema = "3";
    public const string DictionaryKey = "dictionary_fingerprint";

    /// <summary>True when the live database was built with a different lexicon or model identity.</summary>
    public static bool NeedsRebuild(string indexDirectory, string expectedProfile, string expectedDictionary)
    {
        if (DatabaseNeedsRebuild(Path.Combine(indexDirectory, "index.sqlite"), expectedProfile, expectedDictionary))
            return true;
        var codeDb = Path.Combine(indexDirectory, "code.sqlite");
        return File.Exists(codeDb) && DatabaseNeedsRebuild(codeDb, expectedProfile, expectedDictionary);
    }

    private static bool DatabaseNeedsRebuild(string database, string expectedProfile, string expectedDictionary)
    {
        if (!File.Exists(database)) return false;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT key,value FROM meta WHERE key IN ('profile_id','lexicon_schema','dictionary_fingerprint')";
            using var rows = command.ExecuteReader();
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            while (rows.Read()) meta[rows.GetString(0)] = rows.GetString(1);
            if (meta.Count == 0) return false;                       // empty or legacy database: initialise in place
            // The schema writes default lexicon rows, so a brand-new index is never "empty" here. An index that never stored a
            // profile has no vectors to invalidate (fresh, or keyword-only content) and must not be rebuilt just for existing:
            // the rebuild would replace it with an empty staging copy and discard rows a cancelled first run had queued.
            var storedProfile = meta.GetValueOrDefault("profile_id");
            if (!string.IsNullOrEmpty(storedProfile) && !FilePolicy.IsCompatibleProfile(expectedProfile, storedProfile)) return true;
            if (meta.GetValueOrDefault("lexicon_schema") != LexiconSchema) return true;
            var stored = meta.GetValueOrDefault("dictionary_fingerprint");
            if (string.IsNullOrEmpty(stored))
            {
                using var hasContent = connection.CreateCommand();
                hasContent.CommandText = "SELECT EXISTS(SELECT 1 FROM segments LIMIT 1)";
                return Convert.ToInt64(hasContent.ExecuteScalar() ?? 0L) != 0L;
            }
            return !string.Equals(stored, expectedDictionary, StringComparison.Ordinal);
        }
        catch (SqliteException)
        {
            // A database we cannot read is not a licence to overwrite it; the caller reports the fault.
            return false;
        }
    }

    private static void CheckpointTruncateIfPresent(string databasePath)
    {
        if (!File.Exists(databasePath)) return;
        if (!File.Exists(databasePath + "-wal") && !File.Exists(databasePath + "-shm")) return;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Builds a staging database through <paramref name="build"/>, validates it, then swaps it in. The live
    /// database is renamed aside (never deleted) and restored if validation or the swap fails.
    /// </summary>
    public static async Task<RebuildOutcome> RebuildAsync(string indexDirectory, string generation, Func<string, Task> build,
        Func<string, Task<IReadOnlyList<string>>> fixedQueryProbe, CancellationToken cancellationToken = default,
        Func<Func<Task<RebuildOutcome>>, Task<RebuildOutcome>>? swapGuard = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generation);
        var stagingRoot = Path.Combine(indexDirectory, "rebuild", generation);
        var stagingDatabase = Path.Combine(stagingRoot, "index.sqlite");
        var stagingCodeDatabase = Path.Combine(stagingRoot, "code.sqlite");
        try
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true);
            Directory.CreateDirectory(stagingRoot);
            await build(stagingRoot).ConfigureAwait(false);
            if (!File.Exists(stagingDatabase)) return new RebuildOutcome(false, null, null, "staging database was not produced");
            bool hasCodeDb = File.Exists(stagingCodeDatabase);
            var (docProblem, docSegments) = await ValidateAsync(stagingDatabase, fixedQueryProbe, cancellationToken, requireNonEmpty: !hasCodeDb).ConfigureAwait(false);
            string? problem = docProblem;
            long totalSegments = docSegments;
            if (problem is null && hasCodeDb)
            {
                var (codeProblem, codeSegments) = await ValidateAsync(stagingCodeDatabase, fixedQueryProbe, cancellationToken, requireNonEmpty: false).ConfigureAwait(false);
                problem = codeProblem;
                totalSegments += codeSegments;
            }
            if (problem is null && totalSegments == 0)
            {
                problem = "staging database has no segments";
            }
            // Pooled connections keep the staging file open; release them before any move.
            SqliteConnection.ClearAllPools();
            if (problem is not null) return new RebuildOutcome(false, generation, null, problem);

            Task<RebuildOutcome> PerformSwitchAsync()
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dbNames = new List<string> { "index.sqlite" };
                if (File.Exists(stagingCodeDatabase)) dbNames.Add("code.sqlite");

                foreach (var dbName in dbNames)
                {
                    CheckpointTruncateIfPresent(Path.Combine(stagingRoot, dbName));
                    CheckpointTruncateIfPresent(Path.Combine(indexDirectory, dbName));
                }
                SqliteConnection.ClearAllPools();

                var previous = Path.Combine(indexDirectory, "pre-" + generation);
                if (Directory.Exists(previous)) Directory.Delete(previous, true);
                var movedToPrevious = new List<(string DbName, string Suffix)>();
                var movedToLive = new List<(string DbName, string Suffix)>();
                bool switched = false;
                try
                {
                    foreach (var dbName in dbNames)
                    {
                        var liveBase = Path.Combine(indexDirectory, dbName);
                        foreach (var suffix in new[] { "", "-wal", "-shm" })
                        {
                            var source = liveBase + suffix;
                            if (!File.Exists(source)) continue;
                            Directory.CreateDirectory(previous);
                            File.Move(source, Path.Combine(previous, dbName + suffix));
                            movedToPrevious.Add((dbName, suffix));
                        }
                    }

                    foreach (var dbName in dbNames)
                    {
                        var stageBase = Path.Combine(stagingRoot, dbName);
                        var liveBase = Path.Combine(indexDirectory, dbName);
                        foreach (var suffix in new[] { "", "-wal", "-shm" })
                        {
                            var source = stageBase + suffix;
                            if (!File.Exists(source)) continue;
                            File.Move(source, liveBase + suffix);
                            movedToLive.Add((dbName, suffix));
                        }
                    }

                    switched = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    foreach (var (dbName, suffix) in movedToLive)
                    {
                        var liveFile = Path.Combine(indexDirectory, dbName + suffix);
                        try { if (File.Exists(liveFile)) File.Delete(liveFile); } catch { }
                    }
                    foreach (var dbName in dbNames)
                    {
                        foreach (var suffix in new[] { "-wal", "-shm" })
                        {
                            var leftover = Path.Combine(indexDirectory, dbName + suffix);
                            try { if (File.Exists(leftover)) File.Delete(leftover); } catch { }
                        }
                    }
                    foreach (var (dbName, suffix) in movedToPrevious)
                    {
                        var prevFile = Path.Combine(previous, dbName + suffix);
                        var liveFile = Path.Combine(indexDirectory, dbName + suffix);
                        if (File.Exists(prevFile))
                            File.Move(prevFile, liveFile, overwrite: true);
                    }
                    return Task.FromResult(new RebuildOutcome(false, generation, null, "switch failed: " + error.Message));
                }
                if (switched)
                {
                    try { Directory.Delete(stagingRoot, true); } catch { }
                    return Task.FromResult(new RebuildOutcome(true, generation, movedToPrevious.Count == 0 ? null : previous, "switched"));
                }
                return Task.FromResult(new RebuildOutcome(false, generation, null, "switch did not complete"));
            }

            return swapGuard is not null
                ? await swapGuard(PerformSwitchAsync).ConfigureAwait(false)
                : await PerformSwitchAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or SqliteException)
        {
            return new RebuildOutcome(false, generation, null, error.GetType().Name + ": " + error.Message);
        }
    }

    private static async Task<(string? Problem, long Segments)> ValidateAsync(string database, Func<string, Task<IReadOnlyList<string>>> probe, CancellationToken cancellationToken, bool requireNonEmpty = true)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (Scalar(connection, "PRAGMA integrity_check") != "ok") return ("integrity_check failed", 0);
        if (Scalar(connection, "SELECT COUNT(*) FROM pragma_foreign_key_check") != "0") return ("foreign_key_check failed", 0);
        var files = long.Parse(Scalar(connection, "SELECT COUNT(*) FROM files")!);
        var segments = long.Parse(Scalar(connection, "SELECT COUNT(*) FROM segments")!);
        if (segments == 0)
        {
            return (requireNonEmpty ? "staging database has no segments" : null, 0);
        }
        var orphans = long.Parse(Scalar(connection, "SELECT COUNT(*) FROM segments s LEFT JOIN files f ON f.id=s.file WHERE f.id IS NULL")!);
        if (orphans != 0) return ("orphan segments: " + orphans, segments);
        var unindexed = long.Parse(Scalar(connection, "SELECT COUNT(*) FROM segments s LEFT JOIN fts ON fts.rowid=s.id WHERE fts.rowid IS NULL")!);
        if (unindexed != 0) return ("segments missing from the original FTS: " + unindexed, segments);
        var unsegmented = long.Parse(Scalar(connection, "SELECT COUNT(*) FROM segments s JOIN fts ON fts.rowid=s.id LEFT JOIN fts_seg ON fts_seg.rowid=s.id WHERE fts_seg.rowid IS NULL")!);
        if (unsegmented != 0) return ("segments missing from the segmented FTS: " + unsegmented, segments);
        // A fixed probe set must return at least one hit; the caller supplies queries that are known to match.
        var hits = await probe(database).ConfigureAwait(false);
        if (hits.Count == 0) return ("fixed query set returned no hits (files=" + files + ", segments=" + segments + ")", segments);
        return (null, segments);
    }

    private static string? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }
}

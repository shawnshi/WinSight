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
            "SELECT type, name FROM sqlite_master WHERE (type='table' AND name IN ('file_anchors','fts_seg')) OR (type='index' AND name IN ('ix_segments_meta','ix_files_meta','ix_files_header','ix_segments_vec'))"))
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
                    else if (name is "ix_segments_meta" or "ix_files_meta" or "ix_files_header") coveringCount++;
                }
            }
        }
        bool hasFaRows = hasFileAnchorsTable
            && Convert.ToInt64(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM file_anchors LIMIT 1)")) == 1;
        bool hasLegacy = Convert.ToInt64(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM files WHERE info IS NOT NULL AND instr(info, '_sourceAnchorsV1') > 0 LIMIT 1)")) == 1;
        var flags = new SchemaFlags(hasFileAnchorsTable, hasFaRows, hasLegacy, UnifiedFts: !hasFtsSeg, HasCoveringIndexes: coveringCount == 3, HasSegmentsVecIndex: hasSegmentsVecIndex);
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
        SegmentMetaMmap? metaMmap = null,
        IReadOnlySet<long>? deletedSegIds = null,
        bool deletedSegIdsOverflowed = false,
        ulong dbGenerationHash = 0)
    {
        var trace = SearchDiagnosticsContext.Current;
        if (trace is null)
            return FindWordsCore(db, tx, query, kind, root, limit, ct, authorize, matchesSource, fileResults, needsSourceAnchors, cachedFiles, schemaFlags, minCoverage, lexBin, hotCaches, null, metaMmap, deletedSegIds, deletedSegIdsOverflowed, dbGenerationHash);

        trace.LexBinPresent = lexBin is not null;
        long tFw = Stopwatch.GetTimestamp();
        try
        {
            return FindWordsCore(db, tx, query, kind, root, limit, ct, authorize, matchesSource, fileResults, needsSourceAnchors, cachedFiles, schemaFlags, minCoverage, lexBin, hotCaches, trace, metaMmap, deletedSegIds, deletedSegIdsOverflowed, dbGenerationHash);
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
        SegmentMetaMmap? metaMmap = null,
        IReadOnlySet<long>? deletedSegIds = null,
        bool deletedSegIdsOverflowed = false,
        ulong dbGenerationHash = 0)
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
                if (lexBin is null || deletedSegIdsOverflowed)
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
                bool canTrustMetaMmap = metaMmap is not null
                    && lexBin is not null
                    && cachedLexFresh
                    && (metaMmap.FormatVersion >= SegmentMetaMmap.CurrentVersion
                        ? (metaMmap.LexEpoch == lexBin.LexEpoch && (dbGenerationHash == 0 || metaMmap.GenerationHash == dbGenerationHash))
                        : (metaMmap.MaxSegId == lexBin.MaxIndexedSegId && metaMmap.MaxSegId > 0));
                List<long>? missingSegIds = null;
                for (int i = 0; i < count; i++)
                {
                    long sid = hits[start + i].SegId;
                    if (deletedSegIds is not null && deletedSegIds.Contains(sid))
                        continue;
                    if (!segMetaCache.ContainsKey(sid))
                    {
                        if (canTrustMetaMmap && hotCaches is not null && hotCaches.SegmentRows.TryGet(sid, out var cachedRow))
                        {
                            segMetaCache[sid] = (cachedRow.FileId, cachedRow.Segment.Kind, cachedRow.Segment.Location, cachedRow.Segment.LocationEnd);
                        }
                        else if (canTrustMetaMmap && metaMmap is not null && metaMmap.TryLookup(sid, out long mf, out string mk, out double? mloc, out double? mlocEnd))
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
                            "SELECT rowid, -bm25(fts,3.0,1.0,1.0) FROM fts WHERE fts MATCH $q AND rowid BETWEEN $minDeltaId AND $maxDeltaId",
                            ("$q", deltaMatch), ("$minDeltaId", lexBin.MaxIndexedSegId + 1), ("$maxDeltaId", cachedDbMaxSegId));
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
        var resultList = new List<WordEvidence>(selectedSegments.Length);
        for (int i = 0; i < selectedSegments.Length; i++)
        {
            long segId = selectedSegments[i];
            if (evidence.TryGetValue(segId, out var word))
                resultList.Add(word);
            else
                OnWarning?.Invoke($"Selected keyword source segId={segId} disappeared from its SQLite snapshot; skipping stale hit.", null);
        }
        var result = resultList.ToArray();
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

    internal SegmentMetaMmap.MmapLease TryPinMetaMmap(out SegmentMetaMmap? metaMmap)
    {
        metaMmap = null;
        if (string.IsNullOrEmpty(DatabasePath)) return default;
        lock (vectorCacheSync)
        {
            if (metaMmapCache is not null)
            {
                if (metaMmapCache.TryAddRef())
                {
                    metaMmap = metaMmapCache;
                    return new SegmentMetaMmap.MmapLease(metaMmap);
                }
                metaMmapCache = null;
                metaMmapChecked = false;
            }
            if (metaMmapChecked) return default;
            metaMmapChecked = true;
            if (SegmentMetaMmap.TryOpen(DatabasePath + ".metabin", out var idx) && idx is not null)
            {
                metaMmapCache = idx;
                if (idx.TryAddRef())
                {
                    metaMmap = idx;
                    return new SegmentMetaMmap.MmapLease(idx);
                }
            }
            return default;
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
                    string stemmed = Fts5PorterStemmer.StemAscii(norm);
                    int lexDf = Math.Max(
                        lex.GetTermDf(LexBinIndex.ColGroupNameBody, norm),
                        lex.GetTermDf(LexBinIndex.ColGroupSeg, norm));
                    if (!string.Equals(stemmed, norm, StringComparison.Ordinal))
                    {
                        lexDf = Math.Max(lexDf, Math.Max(
                            lex.GetTermDf(LexBinIndex.ColGroupNameBody, stemmed),
                            lex.GetTermDf(LexBinIndex.ColGroupSeg, stemmed)));
                    }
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
            SqliteConnection? db = null;
            bool ownsDb = false;
            bool holdsAuxGate = false;
            try
            {
                if (auxReadConnection is not null && auxReadGate.Wait(200))
                {
                    holdsAuxGate = true;
                    db = auxReadConnection;
                }
                else
                {
                    db = Open(DatabasePath, SqliteOpenMode.ReadOnly, isAuxRead: true);
                    ownsDb = true;
                }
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
            finally
            {
                if (ownsDb) db?.Dispose();
                if (holdsAuxGate) auxReadGate.Release();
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

            using var metaLease = TryPinMetaMmap(out var meta);
            var dbGenId = Scalar(db, tx, "SELECT value FROM meta WHERE key='db_generation_id'") as string;
            ulong dbGenHash = SegmentMetaMmap.HashGenerationId(dbGenId);
            long dbLexEpoch = ReadLexEpoch(db, tx);
            long dbMaxSegId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments") ?? 0L);
            return lex.Version != LexBinIndex.CurrentVersion
                || lex.MinDf != LexBinIndex.DefaultMinDf
                || dbLexEpoch < lex.LexEpoch
                || (dbLexEpoch > lex.LexEpoch && dbMaxSegId == lex.MaxIndexedSegId)
                || totalSegs < lex.TotalSegmentsAtBuild
                || dbMaxSegId < lex.MaxIndexedSegId
                || (dbMaxSegId - lex.MaxIndexedSegId) > LexBinIndex.MaxDeltaSegSpan
                || meta is null
                || meta.FormatVersion < SegmentMetaMmap.CurrentVersion
                || meta.LexEpoch != lex.LexEpoch
                || (dbGenHash != 0 && meta.GenerationHash != dbGenHash);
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
        string metaBinPath = DatabasePath + ".metabin";
        string stageTarget = lexBinPath + $".stage.{Guid.NewGuid():N}";
        string metaStageTarget = metaBinPath + $".stage.{Guid.NewGuid():N}";
        string? stagedPath = null;
        string? metaStagedPath = null;
        try
        {
            var stage = await RunAuxReadAsync<(bool Built, bool MetaBuilt, long LexEpoch, long MaxSegId)>((db, tx) =>
            {
                if (!writable) return default;
                long dbLexEpoch = ReadLexEpoch(db, tx);
                long dbMaxSegId = Convert.ToInt64(Scalar(db, tx, "SELECT COALESCE(MAX(id),0) FROM segments") ?? 0L);
                var dbGenId = Scalar(db, tx, "SELECT value FROM meta WHERE key='db_generation_id'") as string;
                ulong genHash = SegmentMetaMmap.HashGenerationId(dbGenId);
                bool ok = LexBinIndex.BuildFromSqlite(db, tx, stageTarget, minDf, dbLexEpoch, cancellationToken);
                if (!ok) return default;
                bool metaOk = SegmentMetaMmap.BuildFromDatabase(db, tx, metaStageTarget, dbLexEpoch, genHash, cancellationToken, OnWarning);
                stagedPath = stageTarget;
                if (metaOk) metaStagedPath = metaStageTarget;
                return (true, metaOk, dbLexEpoch, dbMaxSegId);
            }, cancellationToken).ConfigureAwait(false);

            if (!stage.Built || stagedPath is null || !File.Exists(stagedPath))
                return false;

            string moveSource = stagedPath;
            string? metaMoveSource = stage.MetaBuilt && metaStagedPath is not null && File.Exists(metaStagedPath) ? metaStagedPath : null;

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
                    evictedMeta?.Release();

                    int[] retryDelaysMs = [50, 100, 200, 500];
                    for (int attempt = 0; ; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            File.Move(moveSource, lexBinPath, overwrite: true);
                            stagedPath = null;
                            if (metaMoveSource is not null)
                            {
                                File.Move(metaMoveSource, metaBinPath, overwrite: true);
                                metaStagedPath = null;
                            }
                            lock (vectorCacheSync)
                            {
                                deletedSegIds.Clear();
                                deletedSegIdsOverflowed = false;
                            }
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
                using var pinMetaLease = TryPinMetaMmap(out _);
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
            if (!string.IsNullOrEmpty(metaStagedPath) && File.Exists(metaStagedPath))
            {
                try { File.Delete(metaStagedPath); } catch { }
            }
            if (File.Exists(metaStageTarget))
            {
                try { File.Delete(metaStageTarget); } catch { }
            }
        }
    }

}

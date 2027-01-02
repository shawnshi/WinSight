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
        // Keep hotCaches intact on transient local write-lock contention (-2); only clear on true unknown/error (-1).
        if (!readOnlyMode && connDataVer == -2)
            return;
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
            using var metaLease = TryPinMetaMmap(out var metaMmap);
            var (deletedSegs, deletedOverflowed, genHash) = SnapshotLexGuard();
            matches = FindWords(db, tx, query, kind, root, wordLimit, ct, authorize, matchesSource, needsSourceAnchors: needsSourceAnchors, cachedFiles: warmFilesForWords, schemaFlags: schemaFlags, minCoverage: minCoverage, lexBin: lexBin, hotCaches: hotCaches, metaMmap: metaMmap, deletedSegIds: deletedSegs, deletedSegIdsOverflowed: deletedOverflowed, dbGenerationHash: genHash);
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

}

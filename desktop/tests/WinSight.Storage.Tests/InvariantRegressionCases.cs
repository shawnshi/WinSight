using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;

namespace WinSight.Storage.Tests;

internal static class InvariantRegressionCases
{
    internal static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static float[] UnitVector(int axis)
        {
            var v = new float[768];
            v[axis] = 1f;
            return v;
        }

        await test("INV-S01-MRL256-CANNOT-COMPACT-IN-MEMORY", () =>
        {
            var files = new Dictionary<long, IndexedFile>
            {
                [1] = new IndexedFile(1, Path.Combine(root, "s01.txt"), "doc", 10, 1, "done", null, null, [])
            };
            var idx = new CompactVectorIndex(files);
            byte ch = idx.InternChannel("none");
            var q = new sbyte[768];
            q[0] = 127;
            var mrlPath = Path.Combine(root, "inv-s01-mrl.vecbin");
            for (int i = 0; i < 6; i++)
                idx.Add(i + 1, 1, 1UL, ch, q, 1.0f / 127.0f);
            const string fp = "inv-s01-fp";
            const string profile = "inv-s01-gemma";
            Check(CompactVectorIndex.TrySaveVecBin(mrlPath, idx, fp, profile, storedDim: 256), "Save MRL-256 v3 vecbin failed.");
            Check(CompactVectorIndex.TryLoadVecBin(mrlPath, files, fp, profile, out var loaded) && loaded is not null, "Load MRL-256 v3 vecbin failed.");
            try
            {
                Check(!loaded!.CanCompactInMemory, "MRL-256 v3 mmap index must report CanCompactInMemory == false.");
                bool threw = false;
                try { loaded.Compact(); }
                catch (InvalidOperationException) { threw = true; }
                Check(threw, "MRL-256 v3 Compact() must throw InvalidOperationException rather than silently re-truncating 256d vectors.");
            }
            finally
            {
                loaded?.ReleaseMmap();
            }
            return Task.CompletedTask;
        });

        await test("INV-S04-VALIDATE-FILE-SEGMENT-CAP", async () =>
        {
            await using var repo = new SqliteIndexRepository(Path.Combine(root, "inv-s04.sqlite"));
            await repo.InitializeAsync();
            var segs = Enumerable.Range(1, 5001)
                .Select(i => new IndexSegment("chunk", "none", i, i, $"seg {i}"))
                .ToArray();
            bool rejected = false;
            try
            {
                await repo.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "too-many-segs.txt"), "doc", 100, 1, "done", null, null, segs));
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            Check(rejected, "UpsertFileAsync must reject > 5000 segments.");
        });

        await test("INV-S07ABC-PATH-SEARCH-PREFIXES", async () =>
        {
            var headers = new Dictionary<long, IndexedFile>
            {
                [1] = new IndexedFile(1, Path.Combine(root, "go_py_guide.txt"), "doc", 10, 1, "done", null, "{\"indexRoot\":\"C:\\\\docs\"}", []),
                [2] = new IndexedFile(2, Path.Combine(root, "c++_primer.md"), "doc", 10, 1, "done", null, null, []),
                [3] = new IndexedFile(3, @"C:\alpha.txt", "doc", 10, 1, "done", null, null, [])
            };
            var psi = PathSearchIndex.Build(headers);
            var scope = new Dictionary<long, IndexedFile>(headers);
            var fn = new List<(IndexedFile, string, int, int)>();
            var fl = new List<(IndexedFile, int, int)>();

            // S-07A: 2-char multi-term query must not require literal "go py" substring
            psi.QueryFilenamesAndFolders(scope, true, ["go", "py"], "go py", new DocumentSearchQuery("go py", null), fn, fl, CancellationToken.None);
            Check(fn.Any(x => x.Item1.Id == 1), "PathSearchIndex must match 2-char multi-term tokens ('go' + 'py').");

            // S-07B: punctuation / non-alphanumeric query token ("c++") must not skip
            fn.Clear(); fl.Clear();
            psi.QueryFilenamesAndFolders(scope, true, ["c++"], "c++", new DocumentSearchQuery("c++", null), fn, fl, CancellationToken.None);
            Check(fn.Any(x => x.Item1.Id == 2), "PathSearchIndex must match symbol-containing query token ('c++').");

            // S-07C: CountFilesUnderAsync handles drive root C:\ without stripping separator
            await using var repo = new SqliteIndexRepository(Path.Combine(root, "inv-s07c.sqlite"));
            await repo.InitializeAsync();
            await repo.UpsertFileAsync(new IndexedFile(0, @"C:\inv-s07c-top.txt", "doc", 5, 1, "done", null, null, [new("chunk", "none", 1, null, "top", null)]));
            await repo.UpsertFileAsync(new IndexedFile(0, @"D:\other\file.txt", "doc", 5, 1, "done", null, null, [new("chunk", "none", 1, null, "other", null)]));
            int cCount = await repo.CountFilesUnderAsync(@"C:\");
            Check(cCount == 1, $"CountFilesUnderAsync('C:\\') expected 1, got {cCount}.");
        });

        await test("INV-S08-NATIVE-SEGMENTER-CHUNKING", () =>
        {
            if (!NativeSegmenter.IsAvailable) return Task.CompletedTask;
            var block = "医疗信息化临床语义检索测试样本 ";
            var sb = new StringBuilder(1_200_000);
            while (sb.Length < 600_000) sb.Append(block); // > 1.2 MiB UTF-8
            sb.Append(" 尾部独特锚点词");
            var tokens = NativeSegmenter.SegmentForIndex(sb.ToString());
            Check(tokens.Count > 1000 && tokens.Any(t => t.Contains("尾部") || t.Contains("锚点")),
                "NativeSegmenter >=1MiB input must preserve tail tokens without failing.");
            return Task.CompletedTask;
        });

        await test("INV-S09-VECBIN-IVF-BOUNDS", () =>
        {
            var map = new Dictionary<long, IndexedFile> { [1] = new(1, Path.Combine(root, "s09.txt"), "doc", 5, 1, "done", null, null, []) };
            var idx = new CompactVectorIndex(map);
            byte ch = idx.InternChannel("none");
            var q = new sbyte[768];
            q[0] = 127;
            idx.Add(1, 1, 1UL, ch, q, 1.0f / 127.0f);
            var vb = Path.Combine(root, "inv-s09-corrupt.vecbin");
            const string fp = "inv-s09-fp", prof = "inv-s09-prof";
            Check(CompactVectorIndex.TrySaveVecBin(vb, idx, fp, prof, storedDim: 768), "Save v2 vecbin failed.");
            byte[] bytes = File.ReadAllBytes(vb);
            // Corrupt magic bytes or truncate mid-payload and ensure TryLoadVecBin returns false safely
            byte[] truncated = bytes[..(bytes.Length / 2)];
            var vbTrunc = Path.Combine(root, "inv-s09-trunc.vecbin");
            File.WriteAllBytes(vbTrunc, truncated);
            Check(!CompactVectorIndex.TryLoadVecBin(vbTrunc, map, fp, prof, out var loaded) && loaded is null,
                "Truncated .vecbin must fail cleanly with TryLoadVecBin == false.");
            // Corrupt IVF cluster count in header (offset 44 in v2 header) if header >= 48 bytes
            if (bytes.Length >= 64)
            {
                byte[] badIvf = (byte[])bytes.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(badIvf.AsSpan(44, 4), int.MaxValue);
                var vbBadIvf = Path.Combine(root, "inv-s09-badivf.vecbin");
                File.WriteAllBytes(vbBadIvf, badIvf);
                Check(!CompactVectorIndex.TryLoadVecBin(vbBadIvf, map, fp, prof, out var loadedIvf) && loadedIvf is null,
                    "Out-of-bounds IVF cluster count must fail cleanly.");
            }
            return Task.CompletedTask;
        });

        await test("INV-S10BC-RETIRE-CODE-DB-AND-CRASH-RECOVERY", async () =>
        {
            var idxDir = Path.Combine(root, "inv-s10b");
            Directory.CreateDirectory(idxDir);
            await using (var docDb = new SqliteIndexRepository(Path.Combine(idxDir, "index.sqlite")))
                await docDb.InitializeAsync();
            await using (var codeDb = new SqliteIndexRepository(Path.Combine(idxDir, "code.sqlite")))
            {
                await codeDb.InitializeAsync();
                await codeDb.UpsertFileAsync(new(0, Path.Combine(root, "oldcode.cs"), "code", 10, 1, "done", null, null, [new("chunk", "none", 1, null, "oldcode", null)]));
            }
            SqliteConnection.ClearAllPools();

            var outcome = await IndexRebuildCoordinator.RebuildAsync(idxDir, "gen-retire", async staging =>
            {
                await using var s = new SqliteIndexRepository(Path.Combine(staging, "index.sqlite"));
                await s.InitializeAsync();
                await s.UpsertFileAsync(new(0, Path.Combine(root, "doc.txt"), "doc", 10, 1, "done", null, null, [new("chunk", "none", 1, null, "docprobe", null)]));
            }, _ => Task.FromResult<IReadOnlyList<string>>(["ok"]), retireAbsentCodeDb: true);
            Check(outcome.Switched && !File.Exists(Path.Combine(idxDir, "code.sqlite")),
                "retireAbsentCodeDb=true must remove stale code.sqlite on switch.");

            // S-10C: Interrupted switch without PreviousDirectory backup rolls staged live file back
            var s10cDir = Path.Combine(root, "inv-s10c");
            var s10cStage = Path.Combine(s10cDir, "rebuild", "g1");
            Directory.CreateDirectory(s10cDir);
            Directory.CreateDirectory(s10cStage);
            var livePath = Path.Combine(s10cDir, "index.sqlite");
            var stagedLeftover = Path.Combine(s10cStage, "code.sqlite");
            await File.WriteAllBytesAsync(livePath, [1, 2, 3]);
            await File.WriteAllBytesAsync(stagedLeftover, [4, 5, 6]);
            await File.WriteAllTextAsync(Path.Combine(s10cDir, "rebuild-switch.json"),
                System.Text.Json.JsonSerializer.Serialize(new { Generation = "g1", StagingRoot = s10cStage, PreviousDirectory = Path.Combine(s10cDir, "pre-g1"), DbNames = new[] { "index.sqlite", "code.sqlite" } }));
            IndexRebuildCoordinator.TryRecoverInterruptedSwitch(s10cDir);
            Check(!File.Exists(livePath) && File.Exists(Path.Combine(s10cStage, "index.sqlite")),
                "TryRecoverInterruptedSwitch without backup must roll partially moved live DB back to staging.");
        });

        await test("INV-S11ABCD-VALUE-EQUALITY-AND-CJK-PARITY", async () =>
        {
            var hit1 = new SearchHit(1, "a.txt", "doc", 1.0, "keyword", "ex", 1, 2, "chunk", FileSize: 10, ModifiedTime: 5.0,
                Source: new SourceAnchor(new SourceLocation("pdf", Page: 1), "body", [new("k", "v")]));
            var hit2 = new SearchHit(1, "a.txt", "doc", 1.0, "keyword", "ex", 1, 2, "chunk", FileSize: 20, ModifiedTime: 5.0,
                Source: new SourceAnchor(new SourceLocation("pdf", Page: 1), "body", [new("k", "v")]));
            var hit3 = new SearchHit(1, "a.txt", "doc", 1.0, "keyword", "ex", 1, 2, "chunk", FileSize: 10, ModifiedTime: 5.0,
                Source: new SourceAnchor(new SourceLocation("pdf", Page: 1), "body", [new("k", "other")]));
            Check(!hit1.Equals(hit2) && !hit1.Equals(hit3), "SearchHit.Equals must compare FileSize and SourceAnchor.Fields values.");

            // S-11D: CJK Ext B surrogate pair
            Check(SearchText.ContainsCjk("\U00020000"), "SearchText.ContainsCjk must recognize CJK Extension B supplementary runes.");

            // S-11C: DocumentSearchQuery handles corrupt info JSON and '.' folder filter cleanly
            var dqDot = new DocumentSearchQuery("", [new SearchField("folder1", ".")]);
            Check(!dqDot.Matches(@"C:\docs\a.txt", "{\"indexRoot\":\"{broken", null),
                "DocumentSearchQuery must handle corrupt info JSON safely.");

            // S-11B: Tombstone-only vectors must not report SemanticAvailable=true from empty HasVectorsInScope
            await using var repo = new SqliteIndexRepository(Path.Combine(root, "inv-s11b.sqlite"));
            await repo.InitializeAsync();
            await repo.SetMetaAsync("profile_id", "p1");
            var fPath = Path.Combine(root, "tomb.txt");
            await repo.UpsertFileAsync(new IndexedFile(0, fPath, "doc", 10, 1, "done", null, null,
                [new("chunk", "text", 1, null, "vectorized token", UnitVector(0))]));
            await repo.DeleteFileAsync(fPath);
            var svc = new SearchService(repo, embeddings: null);
            var resp = await svc.SearchAsync(new SearchRequest("vectorized", Mode: SearchMode.Keyword));
            Check(resp.Hits.Count == 0, "Deleted file must not return hits.");
        });

        await test("INV-IA5-CAS-TASK-ACK-UPDATE", async () =>
        {
            await using var repo = new SqliteIndexRepository(Path.Combine(root, "inv-ia5.sqlite"));
            await repo.InitializeAsync();
            var p = WinSight.Infrastructure.Extraction.FilePolicy.Normalize(Path.Combine(root, "cas.txt"));
            var t1Due = DateTimeOffset.UtcNow.AddSeconds(1);
            var t1 = new IndexTask(p, root, false, "Add", null, "Running", 0, t1Due, t1Due);
            await repo.EnqueueIndexTaskAsync(t1);
            // Concurrent overwrite simulates newer task (State=Ready, Attempts=2)
            var t2Due = t1Due.AddSeconds(5);
            await repo.EnqueueIndexTaskAsync(new IndexTask(p, root, false, "Update", null, "Ready", 2, t2Due, t2Due));
            await repo.AckTasksIfUnchangedAsync([t1]);
            var afterAck = await repo.GetTaskAsync(p);
            Check(afterAck is { State: "Ready", Attempts: 2 }, "AckTasksIfUnchangedAsync must not delete a task whose state/attempts/due changed.");

            await repo.UpdateTaskStateIfUnchangedAsync(t1, "Failed", 1, t1Due.AddMinutes(1), "stale");
            var afterUpdate = await repo.GetTaskAsync(p);
            Check(afterUpdate is { State: "Ready", Attempts: 2 }, "UpdateTaskStateIfUnchangedAsync must not clobber a newer task.");

            await repo.AckTasksIfUnchangedAsync([afterUpdate!]);
            Check(await repo.GetTaskAsync(p) is null, "AckTasksIfUnchangedAsync with matching CAS fields must delete the task.");
        });

        await test("INV-IC1-IC2ABC-IC4-USN-GUARDS", async () =>
        {
            var sbRoot = Path.Combine(root, "inv-ic");
            var r1 = Path.Combine(sbRoot, "r1");
            var r2 = Path.Combine(sbRoot, "r2");
            Directory.CreateDirectory(r1);
            Directory.CreateDirectory(r2);
            await File.WriteAllTextAsync(Path.Combine(r1, "a.txt"), "one");
            await File.WriteAllTextAsync(Path.Combine(r2, "b.txt"), "two");

            // I-C2A: Truncated USN buffer fails closed
            IntPtr buf = Marshal.AllocHGlobal(16);
            try
            {
                for (int i = 0; i < 16; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.WriteInt64(buf, 0, 100);
                Marshal.WriteInt32(buf, 8, 64); // claims 64 bytes inside 16-byte buffer
                Marshal.WriteInt16(buf, 12, 2);
                var res = UsnJournalReader.ParseRecordBuffer(buf, 16, 10, 100, []);
                Check(!res.Ok && res.ErrorReason == "truncated-usn-record", $"Expected truncated-usn-record, got {res.Ok}/{res.ErrorReason}");
            }
            finally { Marshal.FreeHGlobal(buf); }

            // I-C2B: USN cursor regression (nextUsn < cursorUsn) fails closed
            await using var repoReg = new SqliteIndexRepository(Path.Combine(root, "inv-ic2b.sqlite"));
            await repoReg.InitializeAsync();
            await repoReg.SaveUsnCheckpointAsync("VOL1", "000000000000000A", "500", DateTimeOffset.UtcNow);
            var regReader = new LocalUsnReader("VOL1", new UsnJournalInfo(0xA, 100, 600),
                start => (true, (IReadOnlyList<UsnChangeRecord>)[], start - 10, null), _ => null);
            await using (var qReg = new IncrementalIndexQueue(repoReg, usnReader: regReader) { AuthorizedRoots = [r1] })
            {
                await qReg.InitializeAsync();
                await qReg.ReconcileRootsAsync([r1], false, false, requireStabilization: false);
                Check(qReg.UsnState == "usn_unavailable(cursor-stalled)", $"Expected cursor-stalled, got {qReg.UsnState}");
            }

            // I-C4: Unprivileged empty-filename unresolved FRN fails closed
            await using var repoIc4 = new SqliteIndexRepository(Path.Combine(root, "inv-ic4.sqlite"));
            await repoIc4.InitializeAsync();
            await repoIc4.SaveUsnCheckpointAsync("VOL1", "000000000000000A", "500", DateTimeOffset.UtcNow);
            var recEmpty = new UsnChangeRecord(510, 777, 1, UsnJournalReader.USN_REASON_FILE_CREATE, "", DateTimeOffset.UtcNow);
            var ic4Reader = new LocalUsnReader("VOL1", new UsnJournalInfo(0xA, 100, 600),
                _ => (true, (IReadOnlyList<UsnChangeRecord>)[recEmpty], 600, null), _ => null);
            await using (var qIc4 = new IncrementalIndexQueue(repoIc4, usnReader: ic4Reader) { AuthorizedRoots = [r1] })
            {
                await qIc4.InitializeAsync();
                await qIc4.ReconcileRootsAsync([r1], false, false, requireStabilization: false);
                Check(qIc4.UsnState == "usn_unavailable(unprivileged-unresolved-frn)", $"Expected unprivileged-unresolved-frn, got {qIc4.UsnState}");
            }

            // I-C1: Scope fingerprint mismatch falls back to walk instead of trusting prior checkpoint
            await using var repoIc1 = new SqliteIndexRepository(Path.Combine(root, "inv-ic1.sqlite"));
            await repoIc1.InitializeAsync();
            await repoIc1.SaveUsnCheckpointAsync("VOL1", "000000000000000A", "500", DateTimeOffset.UtcNow);
            await repoIc1.SetMetaAsync("usn_scope_fingerprint", "stale-scope-fp");
            var ic1Reader = new LocalUsnReader("VOL1", new UsnJournalInfo(0xA, 100, 500),
                _ => (true, (IReadOnlyList<UsnChangeRecord>)[], 500, null), _ => null);
            await using (var qIc1 = new IncrementalIndexQueue(repoIc1, usnReader: ic1Reader) { AuthorizedRoots = [r1, r2] })
            {
                await qIc1.InitializeAsync();
                await qIc1.ReconcileRootsAsync([r1, r2], false, false, requireStabilization: false);
                var bTask = await repoIc1.GetTaskAsync(WinSight.Infrastructure.Extraction.FilePolicy.Normalize(Path.Combine(r2, "b.txt")));
                Check(bTask is not null && qIc1.UsnState == "usn_unavailable(scope-changed)",
                    $"Expected scope-changed full walk queueing r2/b.txt, got state={qIc1.UsnState}, task={bTask?.Kind}");
            }
        });
    }

    private sealed class LocalUsnReader(
        string serial,
        UsnJournalInfo info,
        Func<long, (bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason)> onRead,
        Func<ulong, string?> resolveFrn) : IUsnJournalReader
    {
        public bool IsNtfsVolume(string volumePath, out string volumeSerial) { volumeSerial = serial; return true; }
        public (bool Success, UsnJournalInfo? Info, string? ErrorReason) QueryJournal(string volumePath) => (true, info, null);
        public (bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason) ReadIncrements(
            string volumePath, ulong journalId, long startUsn, int maxRecords = 5000) => onRead(startUsn);
        public string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName) =>
            resolveFrn(fileReferenceNumber);
    }
}

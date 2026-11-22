using System.IO;
using Microsoft.Win32.SafeHandles;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Storage;

namespace WinSight.Storage.Tests;

internal static class IncrementalQueueUsnTests
{
    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        string Db(string name) => Path.Combine(root, name + ".sqlite");

        await test("S3-USN-01: usn_checkpoints table persists and reloads across repo reopen", async () =>
        {
            string dbPath = Db("s3-chk-persist");
            var recTime = DateTimeOffset.UtcNow;
            await using (var repo = new SqliteIndexRepository(dbPath))
            {
                await repo.InitializeAsync();
                await repo.SaveUsnCheckpointAsync("VOL_C", "01DC6998695D898F", "184525807968", recTime);

                var chk = await repo.GetUsnCheckpointAsync("VOL_C");
                if (chk == null) throw new Exception("Checkpoint not found after save");
                if (chk.Value.JournalId != "01DC6998695D898F") throw new Exception($"Mismatched journalId: {chk.Value.JournalId}");
                if (chk.Value.NextUsn != "184525807968") throw new Exception($"Mismatched nextUsn: {chk.Value.NextUsn}");

                // Update checkpoint
                await repo.SaveUsnCheckpointAsync("VOL_C", "01DC6998695D898F", "184530000000", recTime.AddMinutes(5));
                var updated = await repo.GetUsnCheckpointAsync("VOL_C");
                if (updated?.NextUsn != "184530000000") throw new Exception("Checkpoint update did not take effect");
            }

            // Reopen repo and check persistence
            await using (var repo2 = new SqliteIndexRepository(dbPath))
            {
                await repo2.InitializeAsync();
                var chk = await repo2.GetUsnCheckpointAsync("VOL_C");
                if (chk == null) throw new Exception("Checkpoint lost after repo reopen");
                if (chk.Value.NextUsn != "184530000000") throw new Exception("NextUsn wrong after reopen");
            }
        });

        await test("S3-USN-02: Real C: volume read-only USN query and increment reading", async () =>
        {
            var reader = new UsnJournalReader();
            if (!OperatingSystem.IsWindows())
            {
                Console.WriteLine("Skipping C: volume test on non-Windows");
                return;
            }

            bool isNtfs = reader.IsNtfsVolume("C:\\", out var serial);
            if (!isNtfs)
            {
                Console.WriteLine("C: is not NTFS or inaccessible");
                return;
            }

            var (qOk, qInfo, qErr) = reader.QueryJournal("C:");
            if (!qOk || qInfo == null)
            {
                Console.WriteLine($"Real C: query returned {qErr}; verifying graceful degradation reporting");
                if (string.IsNullOrEmpty(qErr)) throw new Exception("QueryJournal failed without an error reason");
                return;
            }

            if (qInfo.JournalId == 0) throw new Exception("JournalId cannot be zero on active journal");
            if (qInfo.NextUsn <= 0) throw new Exception("NextUsn should be positive");

            // Read increments from lowest valid USN (bounded batch of up to 10 records)
            var (rOk, records, nextUsn, rErr) = reader.ReadIncrements("C:", qInfo.JournalId, qInfo.LowestValidUsn, maxRecords: 10);
            if (!rOk)
            {
                Console.WriteLine($"Real C: ReadIncrements returned error {rErr}");
            }
            else
            {
                if (records.Count > 10) throw new Exception($"Expected <= 10 records, got {records.Count}");
                if (nextUsn < qInfo.LowestValidUsn) throw new Exception("Returned nextUsn cannot regress behind start");
            }
        });

        await test("S3-USN-03: journalId mismatch degrades to directory reconcile with usn_unavailable", async () =>
        {
            string dbPath = Db("s3-jid-mismatch");
            string testDir = Path.Combine(root, "jid-mismatch-fixture");
            Directory.CreateDirectory(testDir);
            string file1 = Path.Combine(testDir, "alpha.txt");
            await File.WriteAllTextAsync(file1, "content-alpha");

            await using var repo = new SqliteIndexRepository(dbPath);
            await repo.InitializeAsync();

            // Set checkpoint with journalId AAAA
            await repo.SaveUsnCheckpointAsync("VOL_TEST", "AAAA111122223333", "1000", DateTimeOffset.UtcNow);

            // Mock reader returning journalId BBBB
            var mockReader = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_TEST",
                queryResult: (true, new UsnJournalInfo(0xBBBB111122223333UL, 100, 2000), null),
                readResult: (true, Array.Empty<UsnChangeRecord>(), 2000, null)
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockReader);
            await queue.InitializeAsync();

            bool reconciled = await queue.ReconcileRootAsync(testDir, code: false, force: true);
            if (!reconciled) throw new Exception("ReconcileRootAsync should have succeeded via directory fallback");

            if (queue.UsnState != "usn_unavailable(journal-id-mismatch)")
            {
                throw new Exception($"Expected usn_unavailable(journal-id-mismatch), got: {queue.UsnState}");
            }

            // Verify alpha.txt was enqueued as an Add task by directory reconcile fallback
            var task = await repo.GetTaskAsync(file1);
            if (task == null || task.Kind != "Add")
            {
                throw new Exception($"Fallback reconcile did not enqueue Add task for alpha.txt (task={task?.Kind})");
            }
        });

        await test("S3-USN-04: Access denied or handle failure degrades to directory reconcile without exception", async () =>
        {
            string dbPath = Db("s3-access-denied");
            string testDir = Path.Combine(root, "access-denied-fixture");
            Directory.CreateDirectory(testDir);
            string file2 = Path.Combine(testDir, "beta.txt");
            await File.WriteAllTextAsync(file2, "content-beta");

            await using var repo = new SqliteIndexRepository(dbPath);
            await repo.InitializeAsync();
            await repo.SaveUsnCheckpointAsync("VOL_TEST2", "1111222233334444", "1000", DateTimeOffset.UtcNow);

            var mockReader = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_TEST2",
                queryResult: (false, null, "access-denied"),
                readResult: (false, Array.Empty<UsnChangeRecord>(), 1000, "access-denied")
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockReader);
            await queue.InitializeAsync();

            bool reconciled = await queue.ReconcileRootAsync(testDir, code: false, force: true);
            if (!reconciled) throw new Exception("Reconcile should have completed via directory fallback");

            if (queue.UsnState != "usn_unavailable(access-denied)")
            {
                throw new Exception($"Expected usn_unavailable(access-denied), got: {queue.UsnState}");
            }

            var task = await repo.GetTaskAsync(file2);
            if (task == null) throw new Exception("Fallback reconcile did not discover beta.txt");
        });

        await test("S3-USN-05: USN increment records correctly mapped to Add, Update, and Delete tasks", async () =>
        {
            string dbPath = Db("s3-task-mapping");
            string testDir = Path.Combine(root, "task-mapping-fixture");
            Directory.CreateDirectory(testDir);

            string fileAdd = Path.Combine(testDir, "added.txt");
            string fileUpdate = Path.Combine(testDir, "updated.txt");
            string fileDelete = Path.Combine(testDir, "deleted.txt");

            await using var repo = new SqliteIndexRepository(dbPath);
            await repo.InitializeAsync();
            await repo.SaveUsnCheckpointAsync("VOL_TEST3", "01DC000000000001", "1000", DateTimeOffset.UtcNow);

            var records = new List<UsnChangeRecord>
            {
                new(1010, 101, 10, UsnJournalReader.USN_REASON_RENAME_NEW_NAME, "added.txt", DateTimeOffset.UtcNow),
                new(1020, 102, 10, UsnJournalReader.USN_REASON_DATA_OVERWRITE | UsnJournalReader.USN_REASON_CLOSE, "updated.txt", DateTimeOffset.UtcNow),
                new(1030, 103, 10, UsnJournalReader.USN_REASON_FILE_DELETE | UsnJournalReader.USN_REASON_CLOSE, "deleted.txt", DateTimeOffset.UtcNow)
            };

            var pathsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["added.txt"] = fileAdd,
                ["updated.txt"] = fileUpdate,
                ["deleted.txt"] = fileDelete
            };

            var mockReader = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_TEST3",
                queryResult: (true, new UsnJournalInfo(0x01DC000000000001UL, 500, 2000), null),
                readResult: (true, records, 1040, null),
                pathResolver: (vol, frn, pfrn, fn) => pathsMap.GetValueOrDefault(fn)
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockReader);
            await queue.InitializeAsync();

            bool caughtUp = await queue.ReconcileRootAsync(testDir, code: false, force: true);
            if (!caughtUp) throw new Exception("USN catch up should have succeeded");

            if (queue.UsnState != "usn_caught_up(3 records)")
            {
                throw new Exception($"Expected usn_caught_up(3 records), got {queue.UsnState}");
            }

            var taskAdd = await repo.GetTaskAsync(fileAdd);
            if (taskAdd == null || taskAdd.Kind != "Add")
            {
                throw new Exception($"Expected Add task for added.txt, got {taskAdd?.Kind}");
            }

            var taskUpdate = await repo.GetTaskAsync(fileUpdate);
            if (taskUpdate == null || taskUpdate.Kind != "Update")
            {
                throw new Exception($"Expected Update task for updated.txt, got {taskUpdate?.Kind}");
            }

            var taskDelete = await repo.GetTaskAsync(fileDelete);
            if (taskDelete == null || taskDelete.Kind != "Delete")
            {
                throw new Exception($"Expected Delete task for deleted.txt, got {taskDelete?.Kind}");
            }

            // Verify checkpoint was advanced to 1040
            var chk = await repo.GetUsnCheckpointAsync("VOL_TEST3");
            if (chk?.NextUsn != "1040")
            {
                throw new Exception($"Expected checkpoint advanced to 1040, got {chk?.NextUsn}");
            }
        });

        await test("S3-USN-06: Non-NTFS volume degrades to usn_unavailable(not-ntfs) and runs directory reconcile", async () =>
        {
            string dbPath = Db("s3-not-ntfs");
            string testDir = Path.Combine(root, "not-ntfs-fixture");
            Directory.CreateDirectory(testDir);
            string file = Path.Combine(testDir, "gamma.txt");
            await File.WriteAllTextAsync(file, "gamma-data");

            await using var repo = new SqliteIndexRepository(dbPath);
            await repo.InitializeAsync();

            var mockReader = new MockUsnReader(
                isNtfs: false,
                volumeSerial: "FAT32_VOL",
                queryResult: (false, null, "not-supported"),
                readResult: (false, Array.Empty<UsnChangeRecord>(), 0, "not-supported")
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockReader);
            await queue.InitializeAsync();

            bool reconciled = await queue.ReconcileRootAsync(testDir, code: false, force: true);
            if (!reconciled) throw new Exception("Reconcile should have completed via directory fallback");

            if (queue.UsnState != "usn_unavailable(not-ntfs)")
            {
                throw new Exception($"Expected usn_unavailable(not-ntfs), got: {queue.UsnState}");
            }

            var task = await repo.GetTaskAsync(file);
            if (task == null) throw new Exception("Fallback directory reconcile missed gamma.txt");
        });

        await test("S3-USN-07: Journal delete in progress degrades to usn_unavailable(journal-delete-in-progress)", async () =>
        {
            string dbPath = Db("s3-del-prog");
            string testDir = Path.Combine(root, "del-prog-fixture");
            Directory.CreateDirectory(testDir);

            await using var repo = new SqliteIndexRepository(dbPath);
            await repo.InitializeAsync();
            await repo.SaveUsnCheckpointAsync("VOL_DEL", "1234", "1000", DateTimeOffset.UtcNow);

            var mockReader = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_DEL",
                queryResult: (false, null, "journal-delete-in-progress"),
                readResult: (false, Array.Empty<UsnChangeRecord>(), 1000, "journal-delete-in-progress")
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockReader);
            await queue.InitializeAsync();

            await queue.ReconcileRootAsync(testDir, code: false, force: true);
            if (queue.UsnState != "usn_unavailable(journal-delete-in-progress)")
            {
                throw new Exception($"Expected usn_unavailable(journal-delete-in-progress), got {queue.UsnState}");
            }
        });

        await test("S3-USN-08: Multi-root same-volume catch-up saves checkpoint once and directory rename falls back to walk", async () =>
        {
            string dbPath = Db("s3-multi-root");
            string rootA = Path.Combine(root, "multi-a");
            string rootB = Path.Combine(root, "multi-b");
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            string fileA = Path.Combine(rootA, "a.txt");
            string fileB = Path.Combine(rootB, "b.txt");
            await File.WriteAllTextAsync(fileA, "alpha");
            await File.WriteAllTextAsync(fileB, "beta");

            await using var repo = new SqliteIndexRepository(dbPath);
            await repo.InitializeAsync();
            await repo.SaveUsnCheckpointAsync("VOL_MULTI", "1122334455667788", "1000", DateTimeOffset.UtcNow.AddMinutes(-5));

            var now = DateTimeOffset.UtcNow;
            var mockReader = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_MULTI",
                queryResult: (true, new UsnJournalInfo(0x1122334455667788UL, 100, 3000), null),
                readResult: (true, [
                    new UsnChangeRecord(1500, 101, 10, UsnJournalReader.USN_REASON_FILE_CREATE, "a.txt", now),
                    new UsnChangeRecord(1501, 102, 11, UsnJournalReader.USN_REASON_FILE_CREATE, "b.txt", now)
                ], 2000, null),
                pathResolver: (_, frn, _, name) => frn == 101 ? Path.Combine(rootA, name) : Path.Combine(rootB, name)
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockReader);
            await queue.InitializeAsync();

            bool ok = await queue.ReconcileRootsAsync([rootA, rootB], code: false, force: true);
            if (!ok) throw new Exception("Multi-root ReconcileRootsAsync failed.");
            var taskA = await repo.GetTaskAsync(FilePolicy.Normalize(fileA));
            var taskB = await repo.GetTaskAsync(FilePolicy.Normalize(fileB));
            if (taskA is null || taskA.Reason != "usn_catch_up" || taskB is null || taskB.Reason != "usn_catch_up")
                throw new Exception("Both same-volume roots must receive their USN catch-up tasks.");
            var chk = await repo.GetUsnCheckpointAsync("VOL_MULTI");
            if (chk?.NextUsn != "2000")
                throw new Exception($"Expected single volume checkpoint NextUsn=2000, got {chk?.NextUsn ?? "<null>"}.");

            // Directory rename/delete in USN must fall back to directory walk so child files are never missed.
            string dirInside = Path.Combine(rootA, "renamed-folder");
            Directory.CreateDirectory(dirInside);
            string nestedFile = Path.Combine(dirInside, "inside.txt");
            await File.WriteAllTextAsync(nestedFile, "inside renamed directory");

            await using var repo2 = new SqliteIndexRepository(Db("s3-dir-fallback"));
            await repo2.InitializeAsync();
            await repo2.SaveUsnCheckpointAsync("VOL_MULTI", "1122334455667788", "2000", DateTimeOffset.UtcNow.AddMinutes(-5));

            var mockDirRename = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_MULTI",
                queryResult: (true, new UsnJournalInfo(0x1122334455667788UL, 100, 4000), null),
                readResult: (true, [
                    new UsnChangeRecord(2500, 200, 10, UsnJournalReader.USN_REASON_RENAME_NEW_NAME, "renamed-folder", now, 0x10 /* FILE_ATTRIBUTE_DIRECTORY */)
                ], 3000, null),
                pathResolver: (_, _, _, name) => Path.Combine(rootA, name)
            );
            await using var queue2 = new IncrementalIndexQueue(repo2, usnReader: mockDirRename);
            await queue2.InitializeAsync();
            await queue2.ReconcileRootsAsync([rootA, rootB], code: false, force: true);
            var nestedTask = await repo2.GetTaskAsync(FilePolicy.Normalize(nestedFile));
            if (nestedTask is null || nestedTask.Reason != "reconcile_backfill")
                throw new Exception("Directory rename in USN must fall back to directory walk and backfill child files.");
        });

        await test("SEC-P0-01 / IDX-P1-02 empty-filename USN delete degrades to walk and blocks partial checkpoint advance", async () =>
        {
            var rootA = FilePolicy.Normalize(Path.Combine(root, "usn-unpriv-a"));
            var rootB = FilePolicy.Normalize(Path.Combine(root, "usn-unpriv-b"));
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            var existingOnDisk = Path.Combine(rootA, "keep.txt");
            await File.WriteAllTextAsync(existingOnDisk, "keep");
            var deletedOnDisk = FilePolicy.Normalize(Path.Combine(rootA, "deleted-without-name.txt"));
            var now = DateTimeOffset.UtcNow;

            await using var repo = new SqliteIndexRepository(Path.Combine(root, "s3-unpriv.sqlite"));
            await repo.InitializeAsync();
            await repo.SaveUsnCheckpointAsync("VOL_UNPRIV", "AABB001122334455", "1000", now.AddMinutes(-5));
            await repo.UpsertFileAsync(new IndexedFile(0, FilePolicy.Normalize(existingOnDisk), "doc", 4, 1, "done", null, null, []));
            await repo.UpsertFileAsync(new IndexedFile(0, deletedOnDisk, "doc", 10, 1, "done", null, null, []));

            // Empty FileName delete record whose FRN cannot be resolved by unprivileged OpenFileById
            var mockEmptyDelete = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_UNPRIV",
                queryResult: (true, new UsnJournalInfo(0xAABB001122334455UL, 100, 2500), null),
                readResult: (true, [
                    new UsnChangeRecord(1500, 999999UL, 10, UsnJournalReader.USN_REASON_FILE_DELETE | UsnJournalReader.USN_REASON_CLOSE, "", now)
                ], 2000, null),
                pathResolver: (_, _, _, _) => null
            );

            // Sub-test 1: Reconcile only [rootA] when AuthorizedRoots = [rootA, rootB] -> NOT coverAll -> checkpoint stays at 1000
            await using var queuePartial = new IncrementalIndexQueue(repo, usnReader: mockEmptyDelete)
            {
                AuthorizedRoots = [rootA, rootB]
            };
            await queuePartial.InitializeAsync();
            await queuePartial.ReconcileRootsAsync([rootA], code: false, force: false);
            var delTask = await repo.GetTaskAsync(deletedOnDisk);
            if (delTask is null || delTask.Kind != "Delete")
                throw new Exception("Unprivileged empty-filename USN delete must degrade to walk and enqueue Delete task.");
            var chkPartial = await repo.GetUsnCheckpointAsync("VOL_UNPRIV");
            if (chkPartial?.NextUsn != "1000")
                throw new Exception($"Partial-root fallback walk must NOT advance volume checkpoint (got {chkPartial?.NextUsn}).");

            // Sub-test 2: Reconcile all AuthorizedRoots [rootA, rootB] cleanly -> checkpoint advances to pre-walk QueryJournal nextUsn (2500)
            await queuePartial.ReconcileRootsAsync([rootA, rootB], code: false, force: true);
            var chkFull = await repo.GetUsnCheckpointAsync("VOL_UNPRIV");
            if (chkFull?.NextUsn != "2500")
                throw new Exception($"Full-coverage fallback walk should save pre-walk NextUsn=2500 (got {chkFull?.NextUsn}).");
        });

        await test("P1-3 dirty single root on multi-root volume preserves sibling root USN events", async () =>
        {
            var rootA = FilePolicy.Normalize(Path.Combine(root, "usn-multi-a"));
            var rootB = FilePolicy.Normalize(Path.Combine(root, "usn-multi-b"));
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            var fileA = Path.Combine(rootA, "a.txt");
            var fileB = Path.Combine(rootB, "b.txt");
            await File.WriteAllTextAsync(fileA, "alpha");
            await File.WriteAllTextAsync(fileB, "beta");
            var now = DateTimeOffset.UtcNow;

            await using var repo = new SqliteIndexRepository(Path.Combine(root, "s4-multi-dirty.sqlite"));
            await repo.InitializeAsync();
            await repo.SaveUsnCheckpointAsync("VOL_MULTI", "1122334455667788", "1000", now.AddMinutes(-2));

            long headUsn = 1000;
            UsnChangeRecord[] pendingRecords = [];
            var mockMulti = new MockUsnReader(
                isNtfs: true,
                volumeSerial: "VOL_MULTI",
                queryFunc: () => (true, new UsnJournalInfo(0x1122334455667788UL, 100, headUsn), null),
                readFunc: () => (true, pendingRecords, headUsn, null),
                pathResolver: (_, frn, _, name) => frn == 101 ? fileA : frn == 102 ? fileB : null
            );

            await using var queue = new IncrementalIndexQueue(repo, usnReader: mockMulti, reconcileInterval: TimeSpan.FromHours(1))
            {
                AuthorizedRoots = [rootA, rootB]
            };
            await queue.InitializeAsync();
            // Pass 1: clean initial USN catch-up (LastReconcileUtc is now fresh, checkpoint NextUsn=1000)
            await queue.ReconcileRootsAsync([rootA, rootB], code: false, force: true);

            // Now mark ONLY rootA dirty (directory delete marks dirtyRoots[rootA]) and advance journal with sibling rootB update
            await queue.EnqueueEventAsync(Path.Combine(rootA, "deleted-subdir"), rootA, code: false, WatcherChangeTypes.Deleted);
            headUsn = 2000;
            pendingRecords = [
                new UsnChangeRecord(1500, 101, 10, UsnJournalReader.USN_REASON_DATA_EXTEND | UsnJournalReader.USN_REASON_CLOSE, "a.txt", now),
                new UsnChangeRecord(1600, 102, 20, UsnJournalReader.USN_REASON_DATA_EXTEND | UsnJournalReader.USN_REASON_CLOSE, "b.txt", now)
            ];
            await queue.ReconcileRootsAsync([rootA, rootB], code: false, force: false);
            var taskA = await repo.GetTaskAsync(FilePolicy.Normalize(fileA));
            var taskB = await repo.GetTaskAsync(FilePolicy.Normalize(fileB));
            if (taskA is null || taskB is null)
                throw new Exception($"Dirty single root on same volume dropped sibling rootB task (taskA={taskA != null}, taskB={taskB != null}).");
            if (!queue.LastReconcileComplete)
                throw new Exception("LastReconcileComplete should be true after complete volume USN catchup.");
            var chkMulti = await repo.GetUsnCheckpointAsync("VOL_MULTI");
            if (chkMulti?.NextUsn != "2000")
                throw new Exception($"Multi-root volume catch-up should advance checkpoint to 2000 (got {chkMulti?.NextUsn}).");
        });
    }

    private sealed class MockUsnReader : IUsnJournalReader
    {
        private readonly bool isNtfs;
        private readonly string volumeSerial;
        private readonly Func<(bool Success, UsnJournalInfo? Info, string? ErrorReason)> queryFunc;
        private readonly Func<(bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason)> readFunc;
        private readonly Func<string, ulong, ulong, string, string?>? pathResolver;

        public MockUsnReader(
            bool isNtfs,
            string volumeSerial,
            (bool Success, UsnJournalInfo? Info, string? ErrorReason) queryResult,
            (bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason) readResult,
            Func<string, ulong, ulong, string, string?>? pathResolver = null)
            : this(isNtfs, volumeSerial, () => queryResult, () => readResult, pathResolver)
        {
        }

        public MockUsnReader(
            bool isNtfs,
            string volumeSerial,
            Func<(bool Success, UsnJournalInfo? Info, string? ErrorReason)> queryFunc,
            Func<(bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason)> readFunc,
            Func<string, ulong, ulong, string, string?>? pathResolver = null)
        {
            this.isNtfs = isNtfs;
            this.volumeSerial = volumeSerial;
            this.queryFunc = queryFunc;
            this.readFunc = readFunc;
            this.pathResolver = pathResolver;
        }

        public bool IsNtfsVolume(string volumePath, out string serial)
        {
            serial = volumeSerial;
            return isNtfs;
        }

        public (bool Success, UsnJournalInfo? Info, string? ErrorReason) QueryJournal(string volumePath) => queryFunc();

        public (bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason) ReadIncrements(
            string volumePath, ulong journalId, long startUsn, int maxRecords = 5000) => readFunc();

        public string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName)
        {
            if (pathResolver != null) return pathResolver(volumePath, fileReferenceNumber, parentFileReferenceNumber, fileName);
            return Path.Combine(volumePath, fileName);
        }
    }
}

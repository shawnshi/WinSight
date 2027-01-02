using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;
using WinSight.Storage.Tests;

var root = Path.Combine(AppContext.BaseDirectory, "synthetic", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0, failed = 0;
async Task Test(string name, Func<Task> test)
{
    try { await test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error); }
}
string Db(string name) => Path.Combine(root, name + ".sqlite");

await Test("migration exports, validates and keeps the source", async () =>
{
    var source = Path.Combine(root, "migration-source");
    Directory.CreateDirectory(source);
    var repository = new SqliteIndexRepository(Path.Combine(source, "index.sqlite"));
    await repository.InitializeAsync();
    await repository.SetMetaAsync("profile_id", "migration-profile");
    await repository.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "migrated.txt"), "doc", 3, 0, "done", null, null,
        [new IndexSegment("chunk", "none", 1, null, "migration content")]));
    await repository.DisposeAsync();
    SqliteConnection.ClearAllPools();

    var target = Path.Combine(root, "migration-target");
    var service = new IndexMigrationService();
    var outcome = await service.MigrateAsync(source, target);
    Check(outcome.Phase == MigrationPhase.Switched, "A clean migration must switch: " + outcome.Detail);
    Check(File.Exists(Path.Combine(source, "index.sqlite")), "The source must be kept as the recovery point.");
    var copied = new SqliteIndexRepository(Path.Combine(target, "index.sqlite"));
    await copied.InitializeAsync();
    Check((await copied.ReadFilesAsync()).Count == 1, "The export must carry the rows.");
    Check(await copied.GetMetaAsync("profile_id") == "migration-profile", "The export must carry the metadata.");
    await copied.DisposeAsync();
    SqliteConnection.ClearAllPools();

    var busy = Path.Combine(root, "migration-busy");
    Directory.CreateDirectory(busy);
    await File.WriteAllTextAsync(Path.Combine(busy, "keep.txt"), "occupied");
    var refusedBusy = await service.MigrateAsync(source, busy);
    Check(refusedBusy.Phase == MigrationPhase.Refused, "A non-empty target must be refused, not overwritten.");
    Check(File.Exists(Path.Combine(busy, "keep.txt")), "The existing target content must survive.");
    var refusedInside = await service.MigrateAsync(source, Path.Combine(source, "nested"));
    Check(refusedInside.Phase == MigrationPhase.Refused, "A nested target must be refused.");
});

await Test("NeedsRebuild reports a stale generation and stays quiet when it matches", async () =>
{
    var directory = Path.Combine(root, "needs-rebuild");
    Directory.CreateDirectory(directory);
    var repository = new SqliteIndexRepository(Path.Combine(directory, "index.sqlite"));
    await repository.InitializeAsync();
    await repository.SetMetaAsync("profile_id", "profile-a");
    await repository.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
    await repository.SetMetaAsync(IndexRebuildCoordinator.DictionaryKey, "dict-a");
    await repository.DisposeAsync();
    SqliteConnection.ClearAllPools();

    Check(!IndexRebuildCoordinator.NeedsRebuild(directory, "profile-a", "dict-a"), "A matching generation must not ask for a rebuild.");
    Check(IndexRebuildCoordinator.NeedsRebuild(directory, "profile-b", "dict-a"), "A changed profile must ask for a rebuild.");
    Check(IndexRebuildCoordinator.NeedsRebuild(directory, "profile-a", "dict-b"), "A changed dictionary must ask for a rebuild.");

    var legacy = Path.Combine(root, "needs-rebuild-legacy");
    Directory.CreateDirectory(legacy);
    var old = new SqliteIndexRepository(Path.Combine(legacy, "index.sqlite"));
    await old.InitializeAsync();
    await old.SetMetaAsync("profile_id", "profile-a");
    await old.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, "1");
    await old.DisposeAsync();
    SqliteConnection.ClearAllPools();
    Check(IndexRebuildCoordinator.NeedsRebuild(legacy, "profile-a", "dict-a"), "A pre-lexicon generation must ask for a rebuild.");
});

await Test("generation rebuild switches only when the data-derived probe succeeds", async () =>
{
    var indexDirectory = Path.Combine(root, "rebuild-window");
    Directory.CreateDirectory(indexDirectory);
    var live = new SqliteIndexRepository(Path.Combine(indexDirectory, "index.sqlite"));
    await live.InitializeAsync();
    await live.SetMetaAsync("profile_id", "old-profile");
    await live.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "old.txt"), "doc", 3, 0, "done", null, null, [new IndexSegment("chunk", "none", 1, null, "old content")]));
    await live.DisposeAsync();

    var generation = "gen-test-1";
    var failed = await IndexRebuildCoordinator.RebuildAsync(indexDirectory, generation, async stagingRoot =>
    {
        var staging = new SqliteIndexRepository(Path.Combine(stagingRoot, "index.sqlite"));
        await staging.InitializeAsync();
        await staging.SetMetaAsync("profile_id", "new-profile");
        await staging.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "new.txt"), "doc", 3, 0, "done", null, null, [new IndexSegment("chunk", "none", 1, null, "brand new words here")]));
        await staging.DisposeAsync();
    }, _ => Task.FromResult<IReadOnlyList<string>>([]));
    Check(!failed.Switched && failed.Detail is not null && failed.Detail.Contains("no hits"), "An empty probe should refuse the switch.");
    Check(File.Exists(Path.Combine(indexDirectory, "index.sqlite")), "The live database must survive a refused rebuild.");

    var switched = await IndexRebuildCoordinator.RebuildAsync(indexDirectory, generation + "-b", async stagingRoot =>
    {
        var staging = new SqliteIndexRepository(Path.Combine(stagingRoot, "index.sqlite"));
        await staging.InitializeAsync();
        await staging.SetMetaAsync("profile_id", "new-profile");
        await staging.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "new.txt"), "doc", 3, 0, "done", null, null, [new IndexSegment("chunk", "none", 1, null, "brand new words here")]));
        await staging.DisposeAsync();
    }, async database =>
    {
        var probe = new SqliteIndexRepository(database);
        await probe.InitializeAsync();
        var hits = await probe.KeywordSearchAsync("new", 3);
        await probe.DisposeAsync();
        return hits.Count == 0 ? Array.Empty<string>() : new[] { "keyword:" + hits.Count };
    });
    Check(switched.Switched, "A satisfied probe should switch: " + switched.Detail);
    Check(switched.PreviousDirectory is not null && Directory.Exists(switched.PreviousDirectory), "The previous generation must be kept.");
    var reopened = new SqliteIndexRepository(Path.Combine(indexDirectory, "index.sqlite"));
    await reopened.InitializeAsync();
    Check(await reopened.GetMetaAsync("profile_id") == "new-profile", "The switched database must carry the new profile.");
    await reopened.DisposeAsync();
});

await Test("SEC-P0-03 / IDX-P0-03 rebuild & migration handle code.sqlite atomically with WAL cleanup", async () =>
{
    var dir = Path.Combine(root, "rebuild-code-wal");
    Directory.CreateDirectory(dir);

    var liveDoc = new SqliteIndexRepository(Path.Combine(dir, "index.sqlite"));
    await liveDoc.InitializeAsync();
    await liveDoc.SetMetaAsync("profile_id", "old-doc");
    await liveDoc.UpsertFileAsync(SampleFile(Path.Combine(root, "doc-v1.txt"), "old doc needle"));
    await liveDoc.DisposeAsync();

    var liveCode = new SqliteIndexRepository(Path.Combine(dir, "code.sqlite"));
    await liveCode.InitializeAsync();
    await liveCode.SetMetaAsync("profile_id", "old-code");
    await liveCode.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "code-v1.cs"), "code", 10, 0, "done", null, null,
        [new IndexSegment("lines", "none", 1, 1, "old code needle")]));
    await liveCode.DisposeAsync();
    SqliteConnection.ClearAllPools();

    // Leave realistic WAL sidecar files before switch and verify rollback if probe rejects
    await File.WriteAllBytesAsync(Path.Combine(dir, "code.sqlite-wal"), [1, 2, 3, 4]);
    var refused = await IndexRebuildCoordinator.RebuildAsync(dir, "code-gen-fail", async staging =>
    {
        var sDoc = new SqliteIndexRepository(Path.Combine(staging, "index.sqlite"));
        await sDoc.InitializeAsync();
        await sDoc.SetMetaAsync("profile_id", "bad-doc");
        await sDoc.DisposeAsync();
        var sCode = new SqliteIndexRepository(Path.Combine(staging, "code.sqlite"));
        await sCode.InitializeAsync();
        await sCode.SetMetaAsync("profile_id", "bad-code");
        await sCode.DisposeAsync();
    }, _ => Task.FromResult<IReadOnlyList<string>>([]));
    Check(!refused.Switched, "Refused probe must not switch.");
    var liveCodeAfterFail = new SqliteIndexRepository(Path.Combine(dir, "code.sqlite"));
    await liveCodeAfterFail.InitializeAsync();
    Check(await liveCodeAfterFail.GetMetaAsync("profile_id") == "old-code", "Live code.sqlite must survive failed rebuild.");
    await liveCodeAfterFail.DisposeAsync();
    SqliteConnection.ClearAllPools();

    var switched = await IndexRebuildCoordinator.RebuildAsync(dir, "code-gen-ok", async staging =>
    {
        var sDoc = new SqliteIndexRepository(Path.Combine(staging, "index.sqlite"));
        await sDoc.InitializeAsync();
        await sDoc.SetMetaAsync("profile_id", "new-doc");
        await sDoc.UpsertFileAsync(SampleFile(Path.Combine(root, "doc-v2.txt"), "new doc needle"));
        await sDoc.DisposeAsync();
        var sCode = new SqliteIndexRepository(Path.Combine(staging, "code.sqlite"));
        await sCode.InitializeAsync();
        await sCode.SetMetaAsync("profile_id", "new-code");
        await sCode.UpsertFileAsync(new IndexedFile(0, Path.Combine(root, "code-v2.cs"), "code", 10, 0, "done", null, null,
            [new IndexSegment("lines", "none", 1, 1, "new code needle")]));
        await sCode.DisposeAsync();
    }, async db =>
    {
        var probe = new SqliteIndexRepository(db);
        await probe.InitializeAsync();
        var hits = await probe.KeywordSearchAsync("new", 3);
        await probe.DisposeAsync();
        return hits.Count == 0 ? [] : ["keyword:" + hits.Count];
    });
    Check(switched.Switched, "Valid rebuild with code.sqlite must switch: " + switched.Detail);
    SqliteConnection.ClearAllPools();

    var reopenedDoc = new SqliteIndexRepository(Path.Combine(dir, "index.sqlite"));
    await reopenedDoc.InitializeAsync();
    Check(await reopenedDoc.GetMetaAsync("profile_id") == "new-doc", "New index.sqlite must carry new-doc.");
    await reopenedDoc.DisposeAsync();

    var reopenedCode = new SqliteIndexRepository(Path.Combine(dir, "code.sqlite"));
    await reopenedCode.InitializeAsync();
    Check(await reopenedCode.GetMetaAsync("profile_id") == "new-code", "New code.sqlite must switch atomically alongside index.sqlite.");
    await reopenedCode.DisposeAsync();
    SqliteConnection.ClearAllPools();

    // Migration carries code.sqlite alongside index.sqlite
    var migratedDir = Path.Combine(root, "rebuild-code-migrated");
    var migResult = await new IndexMigrationService().MigrateAsync(dir, migratedDir);
    Check(migResult.Phase == MigrationPhase.Switched, "Migration with code.sqlite must switch: " + migResult.Detail);
    Check(File.Exists(Path.Combine(migratedDir, "code.sqlite")), "Migrated target must include code.sqlite.");
    var migCode = new SqliteIndexRepository(Path.Combine(migratedDir, "code.sqlite"));
    await migCode.InitializeAsync();
    Check(await migCode.GetMetaAsync("profile_id") == "new-code", "Migrated code.sqlite must preserve data/profile.");
    await migCode.DisposeAsync();
});

await Test("maintenance requests round-trip through the bridge store", async () =>
{
    var data = Path.Combine(root, "maintenance-store");
    var store = new MaintenanceJobStore(data);
    var job = await store.SubmitAsync(Path.Combine(root, "docs"), "local");
    Check(File.Exists(Path.Combine(store.Inbox, job.Id + ".json")), "The request must land in the inbox.");
    var claimed = store.ClaimNext();
    Check(claimed is not null && claimed.Id == job.Id, "The request must be claimable exactly once.");
    Check(store.ClaimNext() is null, "A claimed request must not be handed out twice.");
    await store.CompleteAsync(claimed!, true, "accepted: 2 file(s) indexed under the request, 2 new");
    var result = Path.Combine(store.Completed, job.Id + ".result.json");
    Check(File.Exists(result) && (await File.ReadAllTextAsync(result)).Contains("2 new", StringComparison.Ordinal), "The outcome must record the real count.");
});

await Test("NM-BR-09 first schema cancellation leaves target absent and same instance can recover", async () =>
{
    string path = Db("first-cancel");
    using var cancellation = new CancellationTokenSource();
    bool first = true;
    await using var repo = new SqliteIndexRepository(path, stage =>
    {
        if (stage == IndexInitializationStage.SchemaCreated && first) { first = false; cancellation.Cancel(); }
    });
    await Throws<OperationCanceledException>(() => repo.InitializeAsync(cancellation.Token));
    Check(!System.IO.File.Exists(path), "Canceled first initialization stranded the target database.");
    CheckNoStaging(path);
    await repo.InitializeAsync();
    await repo.UpsertFileAsync(SampleFile("C:/recovered/one.txt", "recoveredneedle"));
    Check((await repo.KeywordSearchAsync("recoveredneedle", 10)).Count == 1);
});

await Test("NM-BR-09 schema failure rolls back private database and retry publishes a usable index", async () =>
{
    string path = Db("first-failure");
    bool first = true;
    await using var repo = new SqliteIndexRepository(path, stage =>
    {
        if (stage == IndexInitializationStage.SchemaCreated && first) { first = false; throw new IOException("synthetic schema creation failure"); }
    });
    await Throws<IOException>(() => repo.InitializeAsync());
    Check(!System.IO.File.Exists(path));
    CheckNoStaging(path);
    await repo.InitializeAsync();
    Check(await repo.GetMetaAsync("native_format") == SqliteIndexRepository.NativeFormat);
    await repo.UpsertFileAsync(SampleFile("C:/failure-recovery/one.txt", "recoveredfailure"));
    Check((await repo.GetStatusAsync()).Done == 1);
});

await Test("NM-BR-09 cancellation before publication has a closed checkpointed private DB, not a target", async () =>
{
    string path = Db("publish-cancel");
    using var cancellation = new CancellationTokenSource();
    bool first = true;
    await using var repo = new SqliteIndexRepository(path, stage =>
    {
        if (stage != IndexInitializationStage.BeforePublish || !first) return;
        first = false;
        Check(!System.IO.File.Exists(path));
        string staged = Directory.GetFiles(root, "." + Path.GetFileName(path) + ".*.initializing").Single();
        Check(!System.IO.File.Exists(staged + "-wal") && !System.IO.File.Exists(staged + "-shm"));
        using (var closedProof = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.None)) Check(closedProof.Length > 0);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staged, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            db.Open();
            Check(Convert.ToInt64(Scalar(db, "PRAGMA user_version")) == 6);
            Check((string?)Scalar(db, "SELECT value FROM meta WHERE key='native_format'") == SqliteIndexRepository.NativeFormat);
        }
        cancellation.Cancel();
    });
    await Throws<OperationCanceledException>(() => repo.InitializeAsync(cancellation.Token));
    Check(!System.IO.File.Exists(path));
    CheckNoStaging(path);
    await repo.InitializeAsync();
    Check((await repo.GetStatusAsync()).Files == 0);
});

await Test("NM-BR-09 concurrent initializers race no-overwrite publication and both use the winner", async () =>
{
    string path = Db("publish-race");
    using var ready = new Barrier(2);
    int publishers = 0;
    void BeforePublish(IndexInitializationStage stage)
    {
        if (stage != IndexInitializationStage.BeforePublish) return;
        Interlocked.Increment(ref publishers);
        Check(!System.IO.File.Exists(path), "Another initializer exposed the target before both private DBs were ready.");
        Check(ready.SignalAndWait(TimeSpan.FromSeconds(10)), "Concurrent initializer did not reach publication.");
    }
    await using var first = new SqliteIndexRepository(path, BeforePublish);
    await using var second = new SqliteIndexRepository(path, BeforePublish);
    await Task.WhenAll(first.InitializeAsync(), second.InitializeAsync());
    Check(publishers == 2 && await first.GetMetaAsync("native_format") == SqliteIndexRepository.NativeFormat);
    CheckNoStaging(path);
    await Task.WhenAll(first.UpsertFileAsync(SampleFile("C:/race/one.txt", "raceneedle")), second.UpsertFileAsync(SampleFile("C:/race/two.txt", "raceneedle")));
    Check((await first.GetStatusAsync()).Done == 2 && (await second.KeywordSearchAsync("raceneedle", 10)).Count == 2);
    CheckNoStaging(path);
});

await Test("NM-BR-09 preexisting or publication-raced empty/unknown targets stay byte-identical", async () =>
{
    foreach (string kind in new[] { "preexisting-empty", "raced-empty", "raced-unknown" })
    {
        string path = Db(kind);
        byte[]? before = null;
        void CreateTarget()
        {
            if (kind == "raced-unknown") { using var db = Open(path); Sql(db, "CREATE TABLE unrelated(value TEXT); INSERT INTO unrelated VALUES('preserved')"); }
            else System.IO.File.WriteAllBytes(path, []);
            before = SHA256.HashData(System.IO.File.ReadAllBytes(path));
        }
        if (kind == "preexisting-empty") CreateTarget();
        await using var repo = new SqliteIndexRepository(path, stage => { if (stage == IndexInitializationStage.BeforePublish) CreateTarget(); });
        await Throws<InvalidDataException>(() => repo.InitializeAsync());
        Check(before != null && before.SequenceEqual(SHA256.HashData(System.IO.File.ReadAllBytes(path))), "Initializer replaced or altered an unknown target.");
        CheckNoStaging(path);
        await using var retry = new SqliteIndexRepository(path);
        await Throws<InvalidDataException>(() => retry.InitializeAsync());
        Check(before!.SequenceEqual(SHA256.HashData(System.IO.File.ReadAllBytes(path))));
    }
});

await Test("NM-BR-10 keyword and hybrid requests above 100 retain requested scoped candidates", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("candidate-limit"));
    for (int i = 0; i < 220; i++) await repo.UpsertFileAsync(SampleFile($"C:/batch/{i:D3}.txt", "batchneedle"));
    await repo.UpsertFileAsync(SampleFile("C:/batch-sibling/else.txt", "batchneedle"));
    var model = new FakeEmbedding { ThrowIfCalled = true };
    var service = new SearchService(repo, model);
    var request = new SearchRequest("batchneedle", 200, SearchMode.Keyword, Root: "C:/batch");
    var result = await service.SearchAsync(request);
    Check(result.Hits.Count == 200, $"Requested 200 real matches but received {result.Hits.Count}.");
    Check(result.Hits.Select(h => h.FileId).Distinct().Count() == 200 && result.Hits.All(h => h.Path.StartsWith("C:/batch/", StringComparison.Ordinal)));
    Check((await service.SearchAsync(request with { Limit = 220 })).Hits.Count == 220);
    Check((await service.SearchAsync(request with { Limit = 50 })).Hits.Count == 50);
    Check(model.Calls == 0);
    var hybrid = await new SearchService(repo).SearchAsync(request with { Mode = SearchMode.Hybrid });
    Check(hybrid.Hits.Count == 200 && hybrid.Notice != null && !hybrid.SemanticAvailable);
});

await Test("new scratch schema5, real FTS tokenizer, Half bytes and immutable profile", async () =>
{
    string path = Db("new");
    await using var repo = new SqliteIndexRepository(path);
    await repo.InitializeAsync();
    Check(await repo.GetMetaAsync("native_format") == SqliteIndexRepository.NativeFormat);
    await Throws<InvalidDataException>(() => repo.UpsertFileAsync(SampleFile("C:/docs/early.txt", "early", Unit(0))));
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(FakeEmbedding.Info("synthetic-profile-v1")));
    await repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(FakeEmbedding.Info("synthetic-profile-v1"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    await repo.UpsertFileAsync(SampleFile("C:/docs/one.txt", "retrieval running বাংলাদেশ", Unit(0)));
    var file = (await repo.ReadFilesAsync()).Single();
    Check(file.Segments.Count == 2 && file.Segments[0].Kind == "name");
    Check(file.Segments[1].Vector!.Length == 768 && file.Segments[1].Vector![0] == 1);
    await repo.UpsertFileAsync(file);
    var roundtrip = (await repo.GetFileAsync(file.Path))!;
    Check(roundtrip.Id == file.Id && roundtrip.Segments.Count == 2);
    using var db = Open(path);
    Check(Convert.ToInt64(Scalar(db, "PRAGMA user_version")) == 6);
    var bytes = (byte[])Scalar(db, "SELECT vec FROM segments WHERE vec IS NOT NULL")!;
    Check(bytes.Length == 1536 && BinaryPrimitives.ReadUInt16LittleEndian(bytes) == 0x3C00);
    Check(Convert.ToInt64(Scalar(db, "SELECT count(*) FROM fts WHERE fts MATCH 'run'")) == 1);
    Check((await repo.KeywordSearchAsync("বাংলাদেশ", 10)).Count == 1);
    await Throws<InvalidOperationException>(() => repo.SetMetaAsync("profile_id", "other"));
    await Throws<InvalidDataException>(() => repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(FakeEmbedding.Info("other"))));
    await Throws<InvalidOperationException>(() => repo.SetMetaAsync("native_format", SqliteIndexRepository.NativeFormat));
});

await Test("strict vector dimensions, NaN, infinity, zero, norm; no partial writes", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("vectors"));
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    var nan = Unit(0); nan[2] = float.NaN;
    var infinity = Unit(0); infinity[2] = float.PositiveInfinity;
    var badNorm = Unit(0); badNorm[0] = 2;
    foreach (var vector in new[] { new float[767], new float[768], nan, infinity, badNorm })
        await Throws<InvalidDataException>(() => repo.UpsertFileAsync(SampleFile("C:/invalid.txt", "not committed", vector)));
    Check((await repo.GetStatusAsync()).Files == 0);
});

await Test("independent Swift schema5 fixture reads and refuses all legacy writes", async () =>
{
    string path = Db("legacy");
    CreateLegacy(path);
    var before = SHA256.HashData(System.IO.File.ReadAllBytes(path));
    await using (var repo = new SqliteIndexRepository(path))
    {
        Check((await repo.ReadFilesAsync()).Single().Path == "/legacy/alpha.txt");
        Check((await repo.KeywordSearchAsync("alpha", 10)).Single().FileId == 41);
        await Throws<InvalidOperationException>(() => repo.UpsertFileAsync(SampleFile("/legacy/beta.txt", "beta")));
        await Throws<InvalidOperationException>(() => repo.DeleteFileAsync("/legacy/alpha.txt"));
        await Throws<InvalidOperationException>(() => repo.SetMetaAsync("profile_id", "synthetic-profile-v1"));
        Check((await repo.GetStatusAsync()).Detail!.Contains("read-only", StringComparison.Ordinal));
        var hybrid = await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("alpha"));
        Check(!hybrid.SemanticAvailable && hybrid.Notice!.Contains("profile_id", StringComparison.Ordinal) && hybrid.Hits.Count == 1);
    }
    Check(before.SequenceEqual(SHA256.HashData(System.IO.File.ReadAllBytes(path))));
});

await Test("unknown, empty, older/newer, altered FTS, unknown objects never cleared or marked", async () =>
{
    foreach (string type in new[] { "empty", "unknown", "older", "newer", "tokenizer", "extra", "marker", "foreignkey", "unique", "type" })
    {
        string path = Db(type);
        if (type == "empty") System.IO.File.WriteAllBytes(path, []);
        else if (type == "unknown") { using var db = Open(path); Sql(db, "CREATE TABLE personal(value TEXT); INSERT INTO personal VALUES('untouched')"); }
        else
        {
            CreateLegacy(path);
            using var db = Open(path);
            Sql(db, type switch
            {
                "older" => "PRAGMA user_version=4", "newer" => "PRAGMA user_version=7",
                "tokenizer" => "DROP TABLE fts; CREATE VIRTUAL TABLE fts USING fts5(name,body,original UNINDEXED)",
                "marker" => "INSERT INTO meta VALUES('native_format','unknown-format')",
                "foreignkey" => "DROP TABLE segments; CREATE TABLE segments(id INTEGER PRIMARY KEY,file INTEGER NOT NULL,kind TEXT NOT NULL,modality TEXT NOT NULL,loc REAL,loc_end REAL,excerpt TEXT,vec BLOB)",
                "unique" => "DROP TABLE files; CREATE TABLE files(id INTEGER PRIMARY KEY,path TEXT NOT NULL,kind TEXT NOT NULL,size INTEGER NOT NULL,mtime REAL NOT NULL,inode INTEGER NOT NULL,device INTEGER NOT NULL,state TEXT NOT NULL DEFAULT 'pending',detail TEXT,info TEXT,indexed_at REAL)",
                "type" => "DROP TABLE segments; CREATE TABLE segments(id INTEGER PRIMARY KEY,file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,kind TEXT NOT NULL,modality TEXT NOT NULL,loc REAL,loc_end REAL,excerpt TEXT,vec TEXT)",
                _ => "CREATE TABLE extra(value TEXT)"
            });
        }
        var before = SHA256.HashData(System.IO.File.ReadAllBytes(path));
        await using (var repo = new SqliteIndexRepository(path)) await Throws<InvalidDataException>(() => repo.InitializeAsync());
        Check(before.SequenceEqual(SHA256.HashData(System.IO.File.ReadAllBytes(path))), "Rejected database changed: " + type);
    }
});

await Test("late FTS/segment SQL failure rolls back file metadata, segments and FTS together", async () =>
{
    string path = Db("rollback");
    await using var repo = new SqliteIndexRepository(path);
    await repo.UpsertFileAsync(SampleFile("C:/docs/old.txt", "originalneedle"));
    long id = (await repo.GetFileAsync("C:/docs/old.txt"))!.Id;
    using var db = Open(path);
    Sql(db, "CREATE TRIGGER fail_page BEFORE INSERT ON segments WHEN NEW.kind='page' BEGIN SELECT RAISE(ABORT,'synthetic late failure'); END;");
    var replacement = SampleFile("C:/docs/old.txt", "replacementneedle") with { Size = 999, Segments = [new("chunk", "none", 1, null, "replacementneedle"), new("page", "none", 2, null, "failure")] };
    await Throws<SqliteException>(() => repo.UpsertFileAsync(replacement));
    var old = (await repo.GetFileAsync("C:/docs/old.txt"))!;
    Check(old.Id == id && old.Size == 10 && old.Segments.Count == 2 && old.Segments[1].Excerpt == "originalneedle");
    Check((await repo.KeywordSearchAsync("originalneedle", 10)).Count == 1);
    Check((await repo.KeywordSearchAsync("replacementneedle", 10)).Count == 0);
    Sql(db, "DROP TRIGGER fail_page");
    await repo.UpsertFileAsync(SampleFile("C:/docs/old.txt", "newneedle"));
    Check((await repo.GetFileAsync("C:/docs/old.txt"))!.Id == id);
    Check((await repo.KeywordSearchAsync("originalneedle", 10)).Count == 0);
    await repo.DeleteFileAsync("C:/docs/old.txt");
    Check((await repo.ReadFilesAsync()).Count == 0 && Convert.ToInt64(Scalar(db, "SELECT count(*) FROM fts")) == 0 && Convert.ToInt64(Scalar(db, "SELECT count(*) FROM segments")) == 0);
});

await Test("parameterized path/kind/query, exact sibling-root boundary, literal wildcard roots", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("scope"));
    foreach (string path in new[] { "C:/scope%_'/inside.txt", "C:/scope%_'sibling/outside.txt", "C:/elsewhere/outside.txt" })
        await repo.UpsertFileAsync(SampleFile(path, "commonneedle"));
    var model = new FakeEmbedding { ThrowIfCalled = true };
    var service = new SearchService(repo, model);
    var found = await service.SearchAsync(new SearchRequest("commonneedle", 10, SearchMode.Keyword, Root: "c:\\scope%_'\\"));
    Check(found.Hits.Count == 1 && found.Hits[0].Path.EndsWith("inside.txt", StringComparison.Ordinal));
    Check((await service.SearchAsync(new SearchRequest("commonneedle", 10, SearchMode.Keyword, Root: "C:/scope' OR 1=1--"))).Hits.Count == 0);
    Check((await repo.GetFileAsync("' OR 1=1--")) == null);
    await repo.DeleteFileAsync("' OR 1=1--");
    Check((await repo.GetStatusAsync()).Files == 3);
    await repo.UpsertFileAsync(SampleFile("C:/Äccent/inside.txt", "unicodeneedle"));
    Check((await service.SearchAsync(new SearchRequest("unicodeneedle", Mode: SearchMode.Keyword, Root: "c:/äccent"))).Hits.Count == 1);
    await Throws<ArgumentException>(() => service.SearchAsync(new SearchRequest("commonneedle", Mode: SearchMode.Keyword, Kind: "doc' OR 1=1--")));
    await service.SearchAsync(new SearchRequest("\" ) OR * : - ( commonneedle", Mode: SearchMode.Keyword));
    Check(model.Calls == 0);
});

await Test("normalization, Porter stemming, prefix rescue, coverage gate and lookup weighting", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("ranking"));
    await repo.UpsertFileAsync(SampleFile("C:/rank/full.txt", "invoice ZX99123 running Grok4 أَلْفَا ＡＢＣ"));
    await repo.UpsertFileAsync(SampleFile("C:/rank/part.txt", "invoice"));
    var service = new SearchService(repo, new FakeEmbedding { ThrowIfCalled = true });
    var lookup = (await service.SearchAsync(new SearchRequest("ZX99123", Mode: SearchMode.Keyword))).Hits.Single();
    Check(lookup.Score == 1 && lookup.Channels!.SequenceEqual(["keyword"]) && lookup.Excerpt!.Contains("ZX99123", StringComparison.Ordinal));
    Check((await service.SearchAsync(new SearchRequest("run", Mode: SearchMode.Keyword))).Hits.Single().Path.EndsWith("full.txt", StringComparison.Ordinal));
    Check((await service.SearchAsync(new SearchRequest("grok", Mode: SearchMode.Keyword))).Hits.Count == 1);
    Check((await service.SearchAsync(new SearchRequest("الفا", Mode: SearchMode.Keyword))).Hits.Count == 1);
    Check((await service.SearchAsync(new SearchRequest("abc", Mode: SearchMode.Keyword))).Hits.Count == 1);
    var coverage = await service.SearchAsync(new SearchRequest("invoice ZX99123 missingword", Mode: SearchMode.Keyword));
    Check(coverage.Hits.Count == 1 && coverage.Hits[0].Path.EndsWith("full.txt", StringComparison.Ordinal));
});

await Test("semantic ranking uses global z gate, document prompts, text operation, and strict profiles", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("semantic"));
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    for (int i = 0; i < 30; i++) await repo.UpsertFileAsync(SampleFile($"C:/semantic/{i}.txt", "unrelated", Unit(i == 0 ? 0 : 1)));
    var model = new FakeEmbedding();
    var service = new SearchService(repo, model);
    var result = await service.SearchAsync(new SearchRequest("desired meaning", Mode: SearchMode.Semantic));
    Check(result.SemanticAvailable && result.Hits.Count == 1 && result.Hits[0].Path.EndsWith("/0.txt", StringComparison.Ordinal) && result.Hits[0].MatchType == "semantic");
    Check(model.LastInput == new EmbeddingInput("text", "task: search result | query: desired meaning"));
    var target = (await repo.GetFileAsync("C:/semantic/0.txt"))!;
    await repo.UpsertFileAsync(target with { Segments = target.Segments.Concat(Enumerable.Range(41, 60).Select(i => new IndexSegment("chunk", "text", i, null, "later pages excluded from scale", Unit(1)))).ToArray() });
    var afterLater = await service.SearchAsync(new SearchRequest("desired meaning", Mode: SearchMode.Semantic));
    Check(Math.Abs(afterLater.Hits.Single().Score - result.Hits[0].Score) < 1e-10);
    model.Profile = "wrong-profile";
    await Throws<InvalidDataException>(() => service.SearchAsync(new SearchRequest("unrelated", Mode: SearchMode.Semantic)));
    var hybrid = await service.SearchAsync(new SearchRequest("unrelated"));
    Check(!hybrid.SemanticAvailable && hybrid.Notice!.Contains("profile", StringComparison.Ordinal) && hybrid.Hits.Count == 30);
});

await Test("modality means calibrate image/text distributions instead of ranking raw cosine", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("modalities"));
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    foreach (var modality in new[] { "text", "image" })
    for (int i = 0; i < 20; i++)
    {
        float cosine = modality == "text" ? i == 0 ? 0.5f : 0.1f : i == 0 ? 0.95f : 0.7f;
        var vector = new float[768]; vector[0] = cosine; vector[1] = MathF.Sqrt(1 - cosine * cosine);
        await repo.UpsertFileAsync(SampleFile($"C:/modalities/{modality}-{i}.txt", "background") with
        { Segments = [new("chunk", modality, 1, null, "background", vector)] });
    }
    var result = await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("desired meaning", Mode: SearchMode.Semantic));
    Check(result.Hits.Count == 2 && result.Hits[0].Path.EndsWith("text-0.txt", StringComparison.Ordinal) && result.Hits[1].Path.EndsWith("image-0.txt", StringComparison.Ordinal));
});

await Test("semantic faults visible, hybrid degradation explicit, keyword never invokes model", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("faults"));
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(SampleFile("C:/fault/alpha.txt", "alpha", Unit(0)));
    var model = new FakeEmbedding { Error = "synthetic dependency failure" };
    var service = new SearchService(repo, model);
    await Throws<InvalidDataException>(() => service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic)));
    var hybrid = await service.SearchAsync(new SearchRequest("alpha"));
    Check(hybrid.Hits.Count == 1 && !hybrid.SemanticAvailable && hybrid.Notice!.Contains("synthetic dependency failure", StringComparison.Ordinal));
    model.ThrowIfCalled = true; int calls = model.Calls;
    Check((await service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Keyword))).Hits.Count == 1 && model.Calls == calls);
    await Throws<InvalidOperationException>(() => new SearchService(repo).SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic)));
    model.ThrowIfCalled = false; model.Error = null; model.Vector = new float[767];
    await Throws<InvalidDataException>(() => service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic)));
    model.Vector = Unit(0); model.ChangeProfileAfterEmbedding = true;
    await Throws<InvalidDataException>(() => service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic)));
});

await Test("cancellation before write/query and during embedding does not become empty success", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("cancel"));
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(SampleFile("C:/cancel/alpha.txt", "alpha", Unit(0)));
    using var canceled = new CancellationTokenSource(); canceled.Cancel();
    await Throws<OperationCanceledException>(() => repo.UpsertFileAsync(SampleFile("C:/cancel/beta.txt", "beta"), canceled.Token));
    await Throws<OperationCanceledException>(() => repo.DeleteFileAsync("C:/cancel/alpha.txt", canceled.Token));
    await Throws<OperationCanceledException>(() => repo.KeywordSearchAsync("alpha", 10, canceled.Token));
    await Throws<OperationCanceledException>(() => new SearchService(repo).SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Keyword), canceled.Token));
    Check((await repo.GetStatusAsync()).Files == 1);
    using var during = new CancellationTokenSource();
    var model = new FakeEmbedding { OnEmbed = () => during.Cancel() };
    await Throws<OperationCanceledException>(() => new SearchService(repo, model).SearchAsync(new SearchRequest("alpha"), during.Token));
});

await Test("canceled queued writer rolls back, parallel instances serialize complete transactions", async () =>
{
    string path = Db("parallel");
    await using var one = new SqliteIndexRepository(path);
    await one.InitializeAsync();
    await using var two = new SqliteIndexRepository(path);
    await two.InitializeAsync();
    using (var blocker = Open(path))
    using (var lockTx = blocker.BeginTransaction(deferred: false))
    {
        using var canceled = new CancellationTokenSource();
        var pending = one.UpsertFileAsync(SampleFile("C:/parallel/canceled.txt", "nevercommit"), canceled.Token);
        await Task.Delay(100); canceled.Cancel(); lockTx.Rollback();
        await Throws<OperationCanceledException>(() => pending);
    }
    Check((await one.GetStatusAsync()).Files == 0);
    await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? one : two).UpsertFileAsync(SampleFile($"C:/parallel/{i}.txt", "serializedneedle"))));
    Check((await one.GetStatusAsync()).Done == 20 && (await two.KeywordSearchAsync("serializedneedle", 100)).Count == 20);
});

await Test("corrupt vector blobs fail visibly; keyword-only remains independent of vectors", async () =>
{
    string path = Db("corrupt");
    await using var repo = new SqliteIndexRepository(path);
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(SampleFile("C:/corrupt/alpha.txt", "alpha", Unit(0)));
    using var db = Open(path);
    Sql(db, "UPDATE segments SET vec=X'0000' WHERE vec IS NOT NULL");
    await Throws<InvalidDataException>(() => repo.ReadFilesAsync());
    await Throws<InvalidDataException>(() => new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic)));
    Check((await new SearchService(repo, new FakeEmbedding { ThrowIfCalled = true }).SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Keyword))).Hits.Count == 1);
});

await Test("query validation, no keyword error swallowing, dispose ownership, code.sqlite isolation", async () =>
{
    var repo = new SqliteIndexRepository(Db("query"));
    await repo.UpsertFileAsync(SampleFile("C:/query/alpha.txt", "alpha"));
    var service = new SearchService(repo);
    Check((await service.SearchAsync(new SearchRequest("   ", Mode: SearchMode.Keyword))).Hits.Count == 0);
    await Throws<ArgumentException>(() => service.SearchAsync(new SearchRequest("bad\0query")));
    await Throws<ArgumentException>(() => service.SearchAsync(new SearchRequest(new string('x', 4097))));
    await Throws<ArgumentOutOfRangeException>(() => service.SearchAsync(new SearchRequest("alpha", 0)));
    await Throws<InvalidOperationException>(() => service.SearchAsync(new SearchRequest("code: alpha", Mode: SearchMode.Keyword)));
    using (var db = Open(repo.DatabasePath)) Sql(db, "DROP TABLE fts");
    await Throws<SqliteException>(() => service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Keyword)));
    await repo.DisposeAsync(); await repo.DisposeAsync();
    await Throws<ObjectDisposedException>(() => repo.GetStatusAsync());
    await using var code = new SqliteIndexRepository(Path.Combine(root, "code.sqlite"));
    await code.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await code.UpsertFileAsync(SampleFile("C:/code/one.cs", "quantize_row_q8_0_ref", Unit(0)) with { Kind = "code", Segments = [new("lines", "text", 21, 40, "quantize_row_q8_0_ref", Unit(0))] });
    var model = new FakeEmbedding();
    var hit = (await new SearchService(code, model).SearchAsync(new SearchRequest("code: quantize_row_q8_0_ref", Mode: SearchMode.Keyword))).Hits.Single();
    Check(hit.Location == 21 && hit.SegmentKind == "lines" && model.Calls == 0);
    await new SearchService(code, model).SearchAsync(new SearchRequest("code: retry", Mode: SearchMode.Semantic));
    Check(model.LastInput!.Value == "task: code retrieval | query: retry");
});

await Test("schema5 page_size 8192, auto_vacuum incremental, int8 scalar quantization and vacuum reclaim", async () =>
{
    string path = Db("opt_page_vac");
    await using var repo = new SqliteIndexRepository(path);
    await repo.InitializeAsync();
    using (var db = Open(path))
    {
        Check(Convert.ToInt64(Scalar(db, "PRAGMA page_size")) == 8192, "Page size must be 8192");
        Check(Convert.ToInt64(Scalar(db, "PRAGMA auto_vacuum")) == 2, "Auto-vacuum must be INCREMENTAL (2)");
    }

    var rnd = new Random(42);
    var vec = new float[768];
    double norm = 0;
    for (int i = 0; i < 768; i++) { vec[i] = (float)(rnd.NextDouble() * 2 - 1); norm += (double)vec[i] * vec[i]; }
    norm = Math.Sqrt(norm);
    for (int i = 0; i < 768; i++) vec[i] = (float)(vec[i] / norm);

    var qBytes = VectorContract.QuantizeInt8(vec);
    Check(qBytes.Length == 772, "Int8 quantized bytes length must be 772");
    var deq = VectorContract.DequantizeInt8(qBytes);
    Check(deq.Length == 768, "Dequantized vector length must be 768");
    double cos = VectorMath.Dot(vec, deq);
    Check(cos > 0.9999, $"Cosine fidelity {cos} must be > 0.9999");
    double directDot = VectorMath.DotInt8(vec, qBytes);
    Check(Math.Abs(cos - directDot) < 1e-4, $"DotInt8 {directDot} must match Dot {cos}");

    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");
    await repo.UpsertFileAsync(SampleFile("C:/int8/doc.txt", "int8 quantized text", vec));
    using (var db = Open(path))
    {
        var writtenBlob = (byte[])Scalar(db, "SELECT vec FROM segments WHERE file=(SELECT id FROM files WHERE path='C:/int8/doc.txt') AND vec IS NOT NULL")!;
        Check(writtenBlob.Length == 772, $"On-disk vector blob must be 772 bytes, got {writtenBlob.Length}");
    }
    var readBack = (await repo.ReadFilesAsync()).First(f => f.Path == "C:/int8/doc.txt");
    var readVec = readBack.Segments.First(s => s.Vector != null).Vector!;
    Check(VectorMath.Dot(vec, readVec) > 0.9999, "Read back vector must preserve > 0.9999 similarity");

    var reclaimed = await repo.IncrementalVacuumAsync(500);
    Check(reclaimed >= 0, "Incremental vacuum must return non-negative reclaimed pages");
});

await WsRegressions.RunAsync(root, Test);
await IncrementalQueueStorageTests.RunAsync(root, Test);
await IncrementalQueueBehaviourTests.RunAsync(root, Test);
await LargeDirectoryScaleTests.RunAsync(root, Test);
await IncrementalQueueUsnTests.RunAsync(root, Test);
await RetrievalCases.RunAsync(root, Test);

await Test("P0-P2 BLK-01 external write + local VectorEffect.Files does not mask external vector changes", async () =>
{
    var path = Path.Combine(root, "blk01-dirty-external.sqlite");
    await using var repo = new SqliteIndexRepository(path);
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(SampleFile("C:/blk01/ext.txt", "ext alpha", Unit(1)));
    await repo.UpsertFileAsync(SampleFile("C:/blk01/loc.txt", "loc beta", Unit(1)));
    var search = new SearchService(repo, new FakeEmbedding());
    // Warm vectorCache with Unit(0) query: initially neither file hits strongly.
    var initial = await search.SearchAsync(new("query", Mode: SearchMode.Semantic));
    // External writer switches ext.txt vector to Unit(0) without repo knowing.
    await using (var ext = new SqliteIndexRepository(path))
        await ext.UpsertFileAsync(SampleFile("C:/blk01/ext.txt", "ext alpha", Unit(0)));
    // Local VectorEffect.Files write on loc.txt puts loc.txt in dirtyVectorPaths.
    await repo.UpsertFileAsync(SampleFile("C:/blk01/loc.txt", "loc beta updated", Unit(1)));
    // Next semantic search must detect connVersion drift, rebuild rather than PatchCompactVectorIndex, and retrieve ext.txt!
    var after = await search.SearchAsync(new("query", Mode: SearchMode.Semantic));
    Check(after.Hits.Any(h => h.Path == "C:/blk01/ext.txt"), "External write masked by PatchCompactVectorIndex after local VectorEffect.Files write.");
    Check(initial.Hits.All(h => h.Path != "C:/blk01/ext.txt"), "Fixture initial vector unexpectedly matched.");
});

await Test("P0-P2 MED-01 MED-02 ReadAnchors targeted parser handles escaped root key and rejects duplicate keys", () =>
{
    string pad = new string('x', 2200);
    string escapedJson = "{\"indexRoot\":\"" + pad + "\",\"\\u005fsourceAnchorsV1\":{\"1\":{\"Location\":{\"Type\":\"slide\",\"Page\":2},\"Channel\":\"body\"}}}";
    var escapedAnchors = SqliteIndexRepository.ReadAnchors(escapedJson, new HashSet<long> { 1 });
    Check(escapedAnchors.TryGetValue(1, out var slideAnchor) && slideAnchor.Location.Page == 2,
        "Escaped _sourceAnchorsV1 top-level key lost anchors.");

    string dupJson = "{\"indexRoot\":\"" + pad + "\",\"_sourceAnchorsV1\":{\"1\":{\"Location\":{\"Type\":\"paragraph\",\"Paragraph\":1},\"Channel\":\"body\"},\"2\":{\"Location\":{\"Type\":\"paragraph\",\"Paragraph\":2},\"Channel\":\"body\"},\"2\":{\"Location\":{\"Type\":\"paragraph\",\"Paragraph\":3},\"Channel\":\"body\"}}}";
    bool threwDuplicate = false;
    try { SqliteIndexRepository.ReadAnchors(dupJson, new HashSet<long> { 1 }); }
    catch (InvalidDataException) { threwDuplicate = true; }
    Check(threwDuplicate, "Duplicate key after matched target in ReadAnchors did not throw InvalidDataException.");

    // M-02: duplicate top-level _sourceAnchorsV1 uses last occurrence (JsonDocument parity)
    string dupTopJson = "{\"indexRoot\":\"" + pad + "\",\"_sourceAnchorsV1\":{\"1\":{\"Location\":{\"Type\":\"slide\",\"Page\":1},\"Channel\":\"body\"}},\"_sourceAnchorsV1\":{\"1\":{\"Location\":{\"Type\":\"slide\",\"Page\":9},\"Channel\":\"body\"}}}";
    var dupTopAnchors = SqliteIndexRepository.ReadAnchors(dupTopJson, new HashSet<long> { 1 });
    Check(dupTopAnchors.TryGetValue(1, out var lastWinAnchor) && lastWinAnchor.Location.Page == 9,
        "Duplicate top-level _sourceAnchorsV1 did not match last-wins JsonDocument parity.");

    // M-02: malformed JSON inside skipped anchor throws JsonException instead of silently succeeding
    string badSkippedJson = "{\"indexRoot\":\"" + pad + "\",\"_sourceAnchorsV1\":{\"1\":{\"Location\":{\"Type\":\"paragraph\",\"Paragraph\":1},\"Channel\":\"body\"},\"2\":{\"a\":[1}}}";
    bool threwBadSkipped = false;
    try { SqliteIndexRepository.ReadAnchors(badSkippedJson, new HashSet<long> { 1 }); }
    catch (JsonException) { threwBadSkipped = true; }
    Check(threwBadSkipped, "Malformed skipped anchor object did not throw JsonException.");
    return Task.CompletedTask;
});

await Test("P0-P2 M-01 CompactVectorIndex path lookup matches SQLite Ordinal case sensitivity", async () =>
{
    var path = Path.Combine(root, "m01-ordinal-path.sqlite");
    await using var repo = new SqliteIndexRepository(path);
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(SampleFile("C:/M01/ExactCase.txt", "exact content", Unit(0)));
    var search = new SearchService(repo, new FakeEmbedding());
    Check((await search.SearchAsync(new("query", Mode: SearchMode.Semantic))).Hits.Any(h => h.Path == "C:/M01/ExactCase.txt"),
        "Initial M-01 vector hit missing.");
    // Deleting with different casing deletes 0 rows in SQLite (BINARY/Ordinal) and must not evict ExactCase.txt from CompactVectorIndex.
    await repo.DeleteFileAsync("c:/m01/exactcase.txt");
    Check((await search.SearchAsync(new("query", Mode: SearchMode.Semantic))).Hits.Any(h => h.Path == "C:/M01/ExactCase.txt"),
        "Mismatched-case delete evicted live SQLite file from CompactVectorIndex.");
});

await Test("BACKFILL ix_segments_pending_vec partial covering index and ReadOnly legacy fallback", async () =>
{
    var path = Path.Combine(root, "backfill-pending-index.sqlite");
    await using (var repo = new SqliteIndexRepository(path))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
        await repo.UpsertFileAsync(SampleFile("C:/backfill/hasvec.txt", "embedded content", Unit(0)));
        await repo.UpsertFileAsync(new IndexedFile(0, "C:/backfill/pending.txt", "doc", 20, 1, "partial", null, null,
            [new("chunk", "none", 1, null, "pending segment text"), new("ocr", "none", 2, null, "ignored kind")]));
    }
    using (var db = Open(path))
    {
        Check(Convert.ToInt64(Scalar(db, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_pending_vec'")) == 1,
            "ix_segments_pending_vec was not created.");
        using var planCmd = db.CreateCommand();
        planCmd.CommandText = """
            EXPLAIN QUERY PLAN
            SELECT s.id, s.file, f.path, s.excerpt, s.kind
            FROM segments s INDEXED BY ix_segments_pending_vec
            JOIN files f ON s.file = f.id
            WHERE s.id > 0
              AND s.vec IS NULL
              AND length(trim(coalesce(s.excerpt,''))) > 0
              AND s.kind IN ('chunk', 'page', 'cells', 'lines')
            ORDER BY s.id
            LIMIT 64
            """;
        var planLines = new List<string>();
        using (var reader = planCmd.ExecuteReader())
            while (reader.Read()) planLines.Add(reader.GetString(3));
        Check(planLines.Any(line => line.Contains("ix_segments_pending_vec", StringComparison.Ordinal)),
            "Query planner did not use ix_segments_pending_vec: " + string.Join(" | ", planLines));
    }

    await using (var repo = new SqliteIndexRepository(path))
    {
        await repo.InitializeAsync();
        Check((await repo.ReadPendingEmbeddingSegmentsAsync(0, 0)).Count == 0, "limit=0 must return empty list.");
        Check((await repo.ReadPendingEmbeddingSegmentsAsync(-5, 0)).Count == 0, "negative limit must return empty list.");
        var pending = await repo.ReadPendingEmbeddingSegmentsAsync(64, 0);
        Check(pending.Count == 1 && pending[0].Path == "C:/backfill/pending.txt",
            "ReadPendingEmbeddingSegmentsAsync returned unexpected count: " + pending.Count);
        // Mismatched FileId (simulating rowid reuse after concurrent delete/upsert) must not update or count.
        int mismatchedSaved = await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending[0].Id, pending[0].FileId + 999, Unit(1))]);
        Check(mismatchedSaved == 0, "SaveBackfilledVectorsAsync modified row with mismatched FileId.");
        Check((await repo.ReadPendingEmbeddingSegmentsAsync(64, 0)).Count == 1, "Mismatched FileId mutated pending row.");

        int saved = await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending[0].Id, pending[0].FileId, Unit(1))]);
        Check(saved == 1, $"Expected saved=1, got {saved}.");
        // Duplicate/already-embedded update must return 0.
        Check(await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending[0].Id, pending[0].FileId, Unit(1))]) == 0,
            "Re-saving already embedded segment should return 0.");
        Check((await repo.ReadPendingEmbeddingSegmentsAsync(64, 0)).Count == 0, "Saved pending segment stayed pending.");
        var updatedFile = await repo.GetFileAsync("C:/backfill/pending.txt");
        Check(updatedFile is not null && updatedFile.State == "done", "File was not promoted to done after backfill.");

        // BLK-03: Partial PDF/truncated/compound diagnostics must be preserved while vector-only partial files promote to done.
        await repo.UpsertFileAsync(new IndexedFile(0, "C:/backfill/scan.pdf", "pdf", 100, 1, "partial",
            "Text-only PDF: 2 short/scan pages need rendering/OCR;", null,
            [new("page", "none", 1, null, "scan page text")]));
        await repo.UpsertFileAsync(new IndexedFile(0, "C:/backfill/compound.pdf", "pdf", 100, 1, "partial",
            "Text-only PDF: 2 short/scan pages need rendering/OCR; Semantic extraction unavailable: no embedding service or required modality capability; keyword content retained.", null,
            [new("page", "none", 1, null, "compound page text")]));
        await repo.UpsertFileAsync(new IndexedFile(0, "C:/backfill/sampled.docx", "doc", 100, 1, "partial",
            "Semantic vectors sampled inline (64 chunks); remaining chunks queued for background vector backfill.", null,
            [new("chunk", "none", 1, null, "sampled doc chunk")]));
        await repo.UpsertFileAsync(new IndexedFile(0, "C:/backfill/sampled16.docx", "doc", 100, 1, "partial",
            "Semantic vectors sampled inline (16 chunks); remaining chunks queued for background vector backfill.", null,
            [new("chunk", "none", 1, null, "sampled 16 doc chunk")]));
        await repo.UpsertFileAsync(new IndexedFile(0, "C:/backfill/sampled8.docx", "doc", 100, 1, "partial",
            "Semantic vectors sampled inline (8 chunks); remaining chunks queued for background vector backfill.", null,
            [new("chunk", "none", 1, null, "sampled 8 doc chunk")]));

        var pdfPending = await repo.ReadPendingEmbeddingSegmentsAsync(64, 0);
        Check(pdfPending.Count == 5, $"Expected 5 partial pending segments, got {pdfPending.Count}.");
        int batchSaved = await repo.SaveBackfilledVectorsAsync(pdfPending.Select(s => new SegmentVectorUpdate(s.Id, s.FileId, Unit(1))).ToArray());
        Check(batchSaved == 5, $"Expected 5 saved updates, got {batchSaved}.");

        var scanFile = await repo.GetFileAsync("C:/backfill/scan.pdf");
        Check(scanFile is { State: "partial" } && scanFile.Detail!.Contains("Text-only PDF:", StringComparison.Ordinal),
            "Text-only PDF was falsely promoted to done.");
        var compoundFile = await repo.GetFileAsync("C:/backfill/compound.pdf");
        Check(compoundFile is { State: "partial", Detail: "Text-only PDF: 2 short/scan pages need rendering/OCR;" },
            "Compound PDF partial detail mismatch: " + compoundFile?.Detail);
        var sampledFile = await repo.GetFileAsync("C:/backfill/sampled.docx");
        Check(sampledFile is { State: "done", Detail: null },
            "Vector-sampled 64-chunk partial file did not promote to done cleanly.");
        var sampled16File = await repo.GetFileAsync("C:/backfill/sampled16.docx");
        Check(sampled16File is { State: "done", Detail: null },
            "Vector-sampled 16-chunk partial file did not promote to done cleanly.");
        var sampled8File = await repo.GetFileAsync("C:/backfill/sampled8.docx");
        Check(sampled8File is { State: "done", Detail: null },
            "Vector-sampled 8-chunk partial file did not promote to done cleanly.");
    }

    // Legacy read-only fixture without native_format or ix_segments_pending_vec must also open and read cleanly.
    var legacyRo = Path.Combine(root, "backfill-legacy-ro.sqlite");
    CreateLegacy(legacyRo);
    await using (var roRepo = new SqliteIndexRepository(legacyRo))
    {
        await roRepo.InitializeAsync();
        var pendingLegacy = await roRepo.ReadPendingEmbeddingSegmentsAsync(64, 0);
        Check(pendingLegacy.Count == 1 && pendingLegacy[0].Path == "/legacy/alpha.txt",
            "Read-only legacy pending query failed.");
    }
});

await Test("PHASE2-READ-FILE-HEADERS-STRIPS-ANCHORS-KEEPS-INFO", async () =>
{
    var dbPath = Db("phase2-headers");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var info = JsonSerializer.Serialize(new { indexRoot = "C:/docs", contentHash = "abc123", sourceRevision = "rev1" });
    var anchor = new SourceAnchor(new SourceLocation("pdf-page", Page: 2), "ocr", [new SearchField("project", "PRJ-1")]);
    var filePath = "C:/docs/sample.pdf";
    await repo.UpsertFileAsync(new IndexedFile(0, filePath, "pdf", 123, 1, "done", null, info,
        [new IndexSegment("page", "none", 2, 2, "Sample text", Source: anchor)]));

    var allHeaders = await repo.ReadFileHeadersAsync();
    Check(allHeaders.Count == 1 && allHeaders[0].Info is not null, "Header Info should not be null.");
    Check(!allHeaders[0].Info!.Contains("_sourceAnchorsV1", StringComparison.Ordinal), "ReadFileHeadersAsync must strip _sourceAnchorsV1.");
    Check(allHeaders[0].Info!.Contains("abc123", StringComparison.Ordinal) && allHeaders[0].Info!.Contains("rev1", StringComparison.Ordinal),
        "ReadFileHeadersAsync must keep lightweight metadata.");

    var byPaths = await repo.ReadFileHeadersByPathsAsync([filePath]);
    Check(byPaths.Count == 1 && byPaths[0].Info is not null && !byPaths[0].Info!.Contains("_sourceAnchorsV1", StringComparison.Ordinal),
        "ReadFileHeadersByPathsAsync must strip _sourceAnchorsV1.");
    Check(byPaths[0].Info!.Contains("abc123", StringComparison.Ordinal), "ReadFileHeadersByPathsAsync must keep lightweight metadata.");

    var full = await repo.GetFileAsync(filePath);
    Check(full is not null && full.Segments.Any(s => s.Source?.Location.Page == 2 && s.Source.Fields?.Any(f => f.Value == "PRJ-1") == true),
        "GetFileAsync must preserve full SourceAnchor.");
});

await Test("PHASE2-SEMANTIC-NATURAL-VS-STRICT-LITERALS-AND-CJK-CAP", async () =>
{
    Check(!DocumentSearchQuery.IsStrictIdentifierLiteral("5"), "'5' should be natural numeric.");
    Check(!DocumentSearchQuery.IsStrictIdentifierLiteral("30"), "'30' should be natural numeric.");
    Check(!DocumentSearchQuery.IsStrictIdentifierLiteral("2025"), "'2025' should be natural numeric.");
    Check(DocumentSearchQuery.IsStrictIdentifierLiteral("PRJ-2026-001"), "'PRJ-2026-001' must be strict.");
    Check(DocumentSearchQuery.IsStrictIdentifierLiteral("HT2026"), "'HT2026' must be strict.");
    Check(DocumentSearchQuery.IsStrictIdentifierLiteral("v2.1"), "'v2.1' must be strict.");
    Check(DocumentSearchQuery.IsStrictIdentifierLiteral("20260401"), "'20260401' must be strict.");

    var manyCjk = string.Join("，", Enumerable.Range(1, 110).Select(i => $"词条{(char)('甲' + (i % 10))}{(char)('子' + (i / 10))}"));
    var (_, cjkTerms) = SearchText.LexicalTerms(manyCjk);
    Check(cjkTerms.Length > 0 && cjkTerms.Length <= 64, $"Expected 1..64 CJK query terms, got {cjkTerms.Length}.");
    var mixedTerms = SearchText.LexicalTerms("alpha beta gamma " + manyCjk);
    Check(mixedTerms.Latin.Length > 0 && mixedTerms.Latin.Length + mixedTerms.Cjk.Length <= 64,
        $"Expected mixed Latin+CJK query terms <= 64, got {mixedTerms.Latin.Length + mixedTerms.Cjk.Length}.");

    var dbPath = Db("phase2-semantic-literals");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(new IndexedFile(0, "C:/docs/slide1.png", "image", 50, 1, "done", null, null,
        [new IndexSegment("page", "image", 1, null, null, Unit(0))]));
    for (int i = 0; i < 6; i++)
    {
        await repo.UpsertFileAsync(new IndexedFile(0, $"C:/docs/noise{i}.txt", "doc", 50, 1, "done", null, null,
            [new IndexSegment("chunk", "text", 1, null, $"unrelated note {i}", Unit(1))]));
    }
    var search = new SearchService(repo, new FakeEmbedding());
    var naturalRes = await search.SearchAsync(new SearchRequest("2025年人工智能计划", Mode: SearchMode.Semantic));
    Check(naturalRes.Hits.Any(h => h.Path == "C:/docs/slide1.png"), "Natural numeric semantic query must not drop visual image vectors.");
    var strictRes = await search.SearchAsync(new SearchRequest("PRJ-2026-001", Mode: SearchMode.Semantic));
    Check(strictRes.Hits.Count == 0, "Strict identifier literal in semantic query must filter out non-matching segments.");
});

await Test("PHASE2-CASE-ONLY-RENAME-NO-DUPLICATE", async () =>
{
    var dbPath = Db("phase2-case-rename");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

    var old1 = "C:/rename/Report.txt";
    var new1 = "C:/rename/report.txt";
    await repo.EnqueueIndexTaskAsync(new IndexTask(old1, "C:/rename", false, "doc", null, "Pending", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    await repo.UpsertFileAsync(new IndexedFile(0, old1, "doc", 10, 1, "done", null, null,
        [new IndexSegment("chunk", "text", 1, null, "case rename one", Unit(0))]));
    await repo.AckTaskWithUpsertAsync(
        new IndexedFile(0, new1, "doc", 12, 2, "done", null, null, [new IndexSegment("chunk", "text", 1, null, "case rename one updated", Unit(0))]),
        old1, tombstone: old1);

    var old2 = "C:/rename/Second.txt";
    var new2 = "C:/rename/second.txt";
    await repo.UpsertFileAsync(new IndexedFile(0, old2, "doc", 10, 1, "done", null, null,
        [new IndexSegment("chunk", "text", 1, null, "case rename two", Unit(0))]));
    await repo.UpsertFileAsync(new IndexedFile(0, new2, "doc", 14, 2, "done", null, null,
        [new IndexSegment("chunk", "text", 1, null, "case rename two updated", Unit(0))]));

    var headers = await repo.ReadFileHeadersAsync();
    Check(headers.Count == 2, $"Expected 2 rows after two case-only renames, got {headers.Count}.");
    Check(headers.Any(h => string.Equals(h.Path, new1, StringComparison.Ordinal)), "Updated casing missing for report.txt.");
    Check(headers.Any(h => string.Equals(h.Path, new2, StringComparison.Ordinal)), "Updated casing missing for second.txt.");
    Check(!headers.Any(h => string.Equals(h.Path, old1, StringComparison.Ordinal) || string.Equals(h.Path, old2, StringComparison.Ordinal)),
        "Old casing rows remained behind.");

    // Warm search and confirm semantic search sees updated paths cleanly
    var hits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("updated", Mode: SearchMode.Semantic))).Hits;
    Check(hits.All(h => string.Equals(h.Path, new1, StringComparison.Ordinal) || string.Equals(h.Path, new2, StringComparison.Ordinal)),
        "Stale casing leaked into semantic hits.");
});

await Test("PHASE3-NEEDS-REBUILD-EMPTY-FINGERPRINT-WITH-CONTENT", async () =>
{
    var dir = Path.Combine(root, "rebuild-empty-fp");
    Directory.CreateDirectory(dir);
    var dbPath = Path.Combine(dir, "index.sqlite");
    await using (var repo = new SqliteIndexRepository(dbPath))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "profile-a");
        await repo.UpsertFileAsync(SampleFile("C:/fp/doc.txt", "clinical text content", Unit(0)));
        Check(await repo.GetMetaAsync(IndexRebuildCoordinator.DictionaryKey) == "", "Expected initial empty dictionary fingerprint.");
    }
    SqliteConnection.ClearAllPools();
    Check(IndexRebuildCoordinator.NeedsRebuild(dir, "profile-a", "dict-expected"),
        "Populated index with empty dictionary_fingerprint must require rebuild.");

    await using (var repo = new SqliteIndexRepository(dbPath))
    {
        await repo.SetMetaAsync(IndexRebuildCoordinator.DictionaryKey, "dict-expected");
    }
    SqliteConnection.ClearAllPools();
    Check(!IndexRebuildCoordinator.NeedsRebuild(dir, "profile-a", "dict-expected"),
        "Index with matching dictionary_fingerprint must not require rebuild.");
});

await Test("PHASE3-NEXT-RETRYABLE-DUE-UTC", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("next-due"));
    await repo.InitializeAsync();
    Check(await repo.GetNextRetryableDueUtcAsync() is null, "Expected null due_utc on empty queue.");

    var now = DateTimeOffset.UtcNow;
    var sooner = now.AddSeconds(45);
    await repo.EnqueueIndexTaskAsync(new IndexTask("C:/due/later.txt", "C:/due", false, "Update", null, "Deferred", 2, now.AddSeconds(180), now, "later"));
    await repo.EnqueueIndexTaskAsync(new IndexTask("C:/due/sooner.txt", "C:/due", false, "Update", null, "Failed", 3, sooner, now, "sooner"));
    await repo.EnqueueIndexTaskAsync(new IndexTask("C:/due/exhausted.txt", "C:/due", false, "Update", null, "Failed", 8, now.AddSeconds(5), now, "exhausted"));

    var nextDue = await repo.GetNextRetryableDueUtcAsync();
    Check(nextDue.HasValue && Math.Abs((nextDue.Value - sooner).TotalSeconds) < 1.0,
        $"Expected nextDue near {sooner:o}, got {nextDue?.ToString("o") ?? "null"}.");
});

await Test("PHASE3-COMPACT-VACUUM-WITH-CONCURRENT-READERS", async () =>
{
    await using var repo = new SqliteIndexRepository(Db("compact-concurrent"));
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    for (int i = 0; i < 20; i++)
    {
        await repo.UpsertFileAsync(SampleFile($"C:/vac/f{i}.txt", $"clinical document {i} vacuum concurrency needle", Unit(i % 16)));
    }
    for (int i = 0; i < 10; i++)
    {
        await repo.DeleteFileAsync($"C:/vac/f{i}.txt");
    }

    using var cts = new CancellationTokenSource();
    var readerLoop = Task.Run(async () =>
    {
        for (int i = 0; i < 15 && !cts.IsCancellationRequested; i++)
        {
            _ = await repo.GetStatusAsync(cts.Token);
            _ = await repo.KeywordSearchAsync("vacuum", 5, cts.Token);
            await Task.Delay(5, cts.Token);
        }
    }, cts.Token);

    _ = await repo.CompactStorageAsync(cancellationToken: cts.Token);
    await readerLoop;
    var status = await repo.GetStatusAsync();
    Check(status.Done == 10, $"Expected 10 remaining done files after compaction, got {status.Done}.");
});

await Test("SLICE3-REBUILD-CRASH-JOURNAL-RECOVERY", async () =>
{
    var dir = Path.Combine(root, "rebuild-crash-recover");
    Directory.CreateDirectory(dir);
    var gen = "gen-crash-1";
    var liveDb = Path.Combine(dir, "index.sqlite");
    var prevDir = Path.Combine(dir, "pre-" + gen);
    var stageDir = Path.Combine(dir, "rebuild", gen);
    Directory.CreateDirectory(prevDir);
    Directory.CreateDirectory(stageDir);

    await using (var prevRepo = new SqliteIndexRepository(Path.Combine(prevDir, "index.sqlite")))
    {
        await prevRepo.InitializeAsync();
        await prevRepo.UpsertFileAsync(SampleFile("C:/recover/keep.txt", "restored needle from previous index"));
    }
    SqliteConnection.ClearAllPools();

    // Simulate interrupted swap: previous backup exists, staged file still present, live index missing.
    await File.WriteAllTextAsync(Path.Combine(stageDir, "index.sqlite"), "partial");
    await File.WriteAllTextAsync(Path.Combine(dir, "rebuild-switch.json"),
        System.Text.Json.JsonSerializer.Serialize(new
        {
            Generation = gen,
            StagingRoot = stageDir,
            PreviousDirectory = prevDir,
            DbNames = new[] { "index.sqlite" }
        }));

    await using var recoveredRepo = new SqliteIndexRepository(liveDb);
    await recoveredRepo.InitializeAsync();
    Check(!File.Exists(Path.Combine(dir, "rebuild-switch.json")), "Switch journal must be cleared after crash recovery.");
    var hits = await recoveredRepo.KeywordSearchAsync("restored", 5);
    Check(hits.Count == 1, $"Expected restored index to serve pre-switch file, hits={hits.Count}.");
});

await Test("S1 readOnly mode skips task mutation and GetSegmentVectorCountsAsync matches exact parity", async () =>
{
    var dbPath = Db("s1-readonly-counts");
    await using (var rw = new SqliteIndexRepository(dbPath))
    {
        await rw.InitializeAsync();
        await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
        await rw.UpsertFileAsync(new(0, "C:/s1/mixed.txt", "doc", 10, 1, "done", null, null,
        [
            new("chunk", "text", 1, null, "embedded-chunk", Unit(0)),
            new("chunk", "none", 2, null, "pending-chunk", null),
            new("page", "none", 3, null, "", null) // whitespace-only excerpt is non-embeddable
        ]));
        var now = DateTimeOffset.UtcNow;
        await rw.EnqueueIndexTaskAsync(new("C:/s1/running.txt", "C:/s1", false, "Add", null, "Running", 1, now, now, "test"));
    }

    await using var ro = new SqliteIndexRepository(dbPath, readOnly: true);
    await ro.InitializeAsync();
    var counts = await ro.GetSegmentVectorCountsAsync();
    Check(counts.EmbeddedSegments == 1 && counts.TotalSegments == 2,
        $"Expected EmbeddedSegments=1 TotalSegments=2, got Embedded={counts.EmbeddedSegments} Total={counts.TotalSegments}.");

    using var raw = Open(dbPath);
    Check(Convert.ToString(Scalar(raw, "SELECT state FROM index_tasks WHERE path='C:/s1/running.txt'")) == "Running",
        "ReadOnly initialization must not mutate Running index_tasks rows.");
});

await Test("S2 ReadFileReconcileHeadersAsync and batched SaveBackfilledVectorsAsync", async () =>
{
    var dbPath = Db("s2-reconcile-batch");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(new(0, "C:/s2/has-both.pdf", "pdf", 100, 10, "partial", "1 embedding errors: timeout",
        "{\"sourceSha256V1\":\"abc\",\"sourceRevision\":\"office-source-units-v1\",\"indexRoot\":\"C:/s2\"}",
        [new("page", "none", 1, null, "page one text", null)]));
    await repo.UpsertFileAsync(new(0, "C:/s2/no-rev.txt", "doc", 50, 20, "partial", "1 embedding errors: timeout",
        "{\"indexRoot\":\"C:/s2\"}",
        [new("chunk", "none", 1, null, "body text", null)]));

    var reconcile = (await repo.ReadFileReconcileHeadersAsync()).ToDictionary(h => h.Path);
    Check(reconcile["C:/s2/has-both.pdf"].HasSourceSha256 && reconcile["C:/s2/has-both.pdf"].HasLegacyOfficeRev,
        "Reconcile header missing HasSourceSha256/HasLegacyOfficeRev flags.");
    Check(!reconcile["C:/s2/no-rev.txt"].HasSourceSha256 && !reconcile["C:/s2/no-rev.txt"].HasLegacyOfficeRev,
        "Reconcile header false positive on plain indexRoot info.");

    var pending = await repo.ReadPendingEmbeddingSegmentsAsync(16, 0);
    Check(pending.Count == 2, $"Expected 2 pending segments, got {pending.Count}.");
    await repo.SaveBackfilledVectorsAsync(pending.Select(p => new SegmentVectorUpdate(p.Id, p.FileId, Unit(0))).ToArray());

    var f1 = await repo.GetFileAsync("C:/s2/has-both.pdf");
    var f2 = await repo.GetFileAsync("C:/s2/no-rev.txt");
    Check(f1?.State == "done" && f2?.State == "done", "Batched SaveBackfilledVectorsAsync did not promote both partial files to done.");
});

await Test("S5.1 file_anchors migration from legacy _sourceAnchorsV1", async () =>
{
    var dbPath = Db("s5-anchors-migration");
    await using (var rw = new SqliteIndexRepository(dbPath))
    {
        await rw.InitializeAsync();
        await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
        await rw.UpsertFileAsync(new(0, "C:/s5/legacy.docx", "doc", 10, 1, "done", null, "{\"indexRoot\":\"C:/s5\"}", []));
    }

    using (var sql = Open(dbPath))
    {
        long fid = Convert.ToInt64(Scalar(sql, "SELECT id FROM files WHERE path='C:/s5/legacy.docx'"));
        Sql(sql, $"INSERT INTO segments(id,file,kind,modality,loc,loc_end,excerpt,vec) VALUES(5001,{fid},'chunk','text',1,1,'legacy body',NULL);");
        var legacyInfo = "{\"indexRoot\":\"C:/s5\",\"_sourceAnchorsV1\":{\"5001\":{\"Location\":{\"Type\":\"paragraph\",\"Page\":null,\"Paragraph\":7,\"Fields\":[]},\"Channel\":\"body\",\"Fields\":[]}}}";
        using var cmd = sql.CreateCommand();
        cmd.CommandText = "UPDATE files SET info=$info WHERE id=$id";
        cmd.Parameters.AddWithValue("$info", legacyInfo);
        cmd.Parameters.AddWithValue("$id", fid);
        cmd.ExecuteNonQuery();
    }

    await using (var rw2 = new SqliteIndexRepository(dbPath))
    {
        await rw2.InitializeAsync();
        var beforeMigrate = await rw2.GetFileAsync("C:/s5/legacy.docx");
        Check(beforeMigrate?.Segments.Any(s => s.Source?.Location.Paragraph == 7) == true,
            "Dual-read failed for legacy _sourceAnchorsV1 in files.info.");
        await rw2.CompactStorageAsync();
    }

    using (var sql = Open(dbPath))
    {
        var infoAfter = Scalar(sql, "SELECT info FROM files WHERE path='C:/s5/legacy.docx'") as string;
        var faAfter = Scalar(sql, "SELECT anchors_json FROM file_anchors WHERE file_id=(SELECT id FROM files WHERE path='C:/s5/legacy.docx')") as string;
        Check(infoAfter is not null && !infoAfter.Contains("_sourceAnchorsV1", StringComparison.Ordinal),
            "CompactStorageAsync did not strip _sourceAnchorsV1 from files.info.");
        Check(faAfter is not null && faAfter.Contains("\"Paragraph\":7", StringComparison.Ordinal) && !faAfter.Contains("\"Page\":null", StringComparison.Ordinal),
            "CompactStorageAsync did not migrate normalized anchor into file_anchors.");
    }

    await using var ro = new SqliteIndexRepository(dbPath, readOnly: true);
    await ro.InitializeAsync();
    var afterMigrate = await ro.GetFileAsync("C:/s5/legacy.docx");
    Check(afterMigrate?.Segments.Any(s => s.Source?.Location.Paragraph == 7) == true,
        "Post-migration read from file_anchors failed.");
});

await Test("S5.2 .vecbin mmap persistence, CoW patching, search parity, and deterministic cleanup", async () =>
{
    var dbPath = Db("s5-vecbin-mmap");
    var vecBinPath = dbPath + ".vecbin";
    var files = new[]
    {
        ("C:/vec/alpha.txt", "alpha topic", Unit(0)),
        ("C:/vec/beta.txt", "beta topic", Unit(1)),
        ("C:/vec/gamma.txt", "gamma topic", Unit(2))
    };

    await using (var rw = new SqliteIndexRepository(dbPath))
    {
        await rw.InitializeAsync();
        await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
        foreach (var (p, txt, vec) in files)
            await rw.UpsertFileAsync(SampleFile(p, txt, vec));

        using var buildSnap = await rw.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 10, CancellationToken.None);
        Check(buildSnap.Vectors is not null && buildSnap.Vectors.HasMmapBacking, "Expected .vecbin save + mmap reload on initial build.");
        Check(File.Exists(vecBinPath), "Expected .vecbin sidecar file on disk.");
    }

    // Reopen fresh writable repo: must mmap directly from .vecbin, survive CoW removal & update, and release handles on DisposeAsync.
    await using (var rw2 = new SqliteIndexRepository(dbPath))
    {
        await rw2.InitializeAsync();
        using var coldMmapSnap = await rw2.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 10, CancellationToken.None);
        Check(coldMmapSnap.Vectors is not null && coldMmapSnap.Vectors.HasMmapBacking && coldMmapSnap.Vectors.Count == 3,
            "Fresh repository did not reuse .vecbin mmap.");

        var searchSvc = new SearchService(rw2, new FakeEmbedding());
        var resBefore = await searchSvc.SearchAsync(new("query", Limit: 5, Mode: SearchMode.Semantic));
        Check(resBefore.Hits.Count > 0 && resBefore.Hits[0].Path == "C:/vec/alpha.txt", "Unexpected semantic top hit before CoW patch.");

        await rw2.DeleteFileAsync("C:/vec/alpha.txt");
        var resAfter = await searchSvc.SearchAsync(new("query", Limit: 5, Mode: SearchMode.Semantic));
        Check(!resAfter.Hits.Any(h => h.Path == "C:/vec/alpha.txt"), "Deleted path still surfaced from mmap vector index.");
    }

    // ReadOnly repo detects vec_epoch mismatch against stale .vecbin and falls back cleanly without failing search.
    await using (var ro = new SqliteIndexRepository(dbPath, readOnly: true))
    {
        await ro.InitializeAsync();
        var roSearch = new SearchService(ro, new FakeEmbedding());
        var roRes = await roSearch.SearchAsync(new("query", Limit: 5, Mode: SearchMode.Semantic));
        Check(!roRes.Hits.Any(h => h.Path == "C:/vec/alpha.txt"), "ReadOnly repo served stale .vecbin after vec_epoch advance.");
    }

    SqliteConnection.ClearAllPools();
    File.Delete(vecBinPath);
    Check(!File.Exists(vecBinPath), ".vecbin could not be deleted after repository disposal (mmap handle leak).");
});

await Test("P1-1 contentless fts omits fts_content on new DB and CompactStorageAsync migrates legacy content fts", async () =>
{
    var freshDb = Db("p1-fts-fresh");
    await using (var rw = new SqliteIndexRepository(freshDb))
    {
        await rw.InitializeAsync();
        await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
        await rw.UpsertFileAsync(SampleFile("C:/p1/doc1.txt", "hospital digital transformation ZX99123 retrieval", Unit(0)));
        await rw.UpsertFileAsync(SampleFile("C:/p1/doc2.txt", "radiology imaging archival pipeline", Unit(1)));

        var hits = await rw.KeywordSearchAsync("transformation", 10, CancellationToken.None);
        Check(hits.Count == 1, "Contentless fts keyword search failed.");
        var litHits = await rw.KeywordSearchAsync("ZX99123", 10, CancellationToken.None);
        Check(litHits.Count == 1, "Contentless fts literal-token search failed.");

        await rw.DeleteFileAsync("C:/p1/doc1.txt");
        var afterDel = await rw.KeywordSearchAsync("transformation", 10, CancellationToken.None);
        Check(afterDel.Count == 0, "Contentless fts DELETE FROM fts failed.");
    }
    using (var sql = Open(freshDb))
    {
        Check(Convert.ToInt64(Scalar(sql, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='fts_content'")) == 0,
            "Fresh DB must use content='' fts without fts_content.");
    }

    var legacyDb = Db("p1-fts-legacy-mig");
    await using (var rw = new SqliteIndexRepository(legacyDb))
    {
        await rw.InitializeAsync();
        await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
    }
    using (var sql = Open(legacyDb))
    {
        Sql(sql, "DROP TABLE fts;");
        Sql(sql, "CREATE VIRTUAL TABLE fts USING fts5(name,body,seg,tokenize=\"porter unicode61 remove_diacritics 2 categories 'L* N* Co M*'\");");
        Check(Convert.ToInt64(Scalar(sql, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='fts_content'")) == 1,
            "Legacy fixture missing fts_content.");
    }
    await using (var rw2 = new SqliteIndexRepository(legacyDb))
    {
        await rw2.InitializeAsync();
        await rw2.UpsertFileAsync(SampleFile("C:/p1/legacy.txt", "xdna heterogeneous quantize_row_q8_0_ref verification", Unit(0)));
        var preCompact = await rw2.KeywordSearchAsync("heterogeneous", 10, CancellationToken.None);
        Check(preCompact.Count == 1, "Legacy fts pre-compact match failed.");
        await rw2.CompactStorageAsync();
        var postCompact = await rw2.KeywordSearchAsync("heterogeneous", 10, CancellationToken.None);
        Check(postCompact.Count == 1, "Migrated contentless fts post-compact match failed.");
        var postLit = await rw2.KeywordSearchAsync("quantize_row_q8_0_ref", 10, CancellationToken.None);
        Check(postLit.Count == 1, "Migrated contentless fts literal-token match failed.");
        await rw2.DeleteFileAsync("C:/p1/legacy.txt");
        var postDel = await rw2.KeywordSearchAsync("heterogeneous", 10, CancellationToken.None);
        Check(postDel.Count == 0, "Migrated contentless fts delete failed.");
    }
    using (var sql = Open(legacyDb))
    {
        Check(Convert.ToInt64(Scalar(sql, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='fts_content'")) == 0,
            "CompactStorageAsync did not migrate legacy fts to content=''.");
    }
});

await Test("P1-2 & P0-2 RefreshVecBinAsync updates .vecbin after backfill and promotes DeferredBackfillOnlyDetail", async () =>
{
    var dbPath = Db("p1-refresh-vecbin");
    await using var rw = new SqliteIndexRepository(dbPath);
    await rw.InitializeAsync();
    await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await rw.UpsertFileAsync(new(0, "C:/p1/backfill.txt", "doc", 10, 1, "partial", WinSight.Infrastructure.Extraction.FilePolicy.DeferredBackfillOnlyDetail, null,
        [new("chunk", "none", 1, null, "deferred chunk content", null)]));

    var pending = await rw.ReadPendingEmbeddingSegmentsAsync(10, 0, CancellationToken.None);
    Check(pending.Count == 1, "Expected 1 pending segment.");
    int saved = await rw.SaveBackfilledVectorsAsync([new(pending[0].Id, pending[0].FileId, Unit(3))], CancellationToken.None);
    Check(saved == 1, "Expected 1 backfilled vector saved.");

    var promoted = await rw.GetFileAsync("C:/p1/backfill.txt");
    Check(promoted is { State: "done", Detail: null },
        $"Expected promotion to done/null after DeferredBackfillOnlyDetail backfill, got {promoted?.State}/{promoted?.Detail}.");

    bool refreshed = await rw.RefreshVecBinAsync(CancellationToken.None);
    Check(refreshed && File.Exists(dbPath + ".vecbin"), "RefreshVecBinAsync did not generate .vecbin.");

    using var snap = await rw.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 5, CancellationToken.None);
    Check(snap.Vectors is not null && snap.Vectors.HasMmapBacking && snap.Vectors.Count == 1,
        "Expected mmap-backed .vecbin with 1 backfilled vector.");
});

await Test("CompactStorageAsync physically truncates NTFS SQLite file even with concurrent readOnly repository open", async () =>
{
    var dbPath = Db("vacuum-ntfs-truncate");
    await using var rw = new SqliteIndexRepository(dbPath);
    await rw.InitializeAsync();
    await rw.SetMetaAsync("profile_id", "synthetic-profile-v1");
    string bigText = string.Concat(Enumerable.Repeat("clinical semantic evidence mesh indexing segment payload ", 600));
    for (int i = 0; i < 60; i++)
    {
        await rw.UpsertFileAsync(SampleFile($"C:/vac/doc_{i}.txt", bigText, Unit(i % 8)));
    }
    _ = await rw.KeywordSearchAsync("clinical", 5, CancellationToken.None);
    _ = await rw.GetStatusAsync(CancellationToken.None);

    await using var mcpReadOnly = new SqliteIndexRepository(dbPath, readOnly: true);
    await mcpReadOnly.InitializeAsync();
    _ = await mcpReadOnly.KeywordSearchAsync("semantic", 5, CancellationToken.None);

    long sizePeak = new FileInfo(dbPath).Length + (File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0);
    Check(sizePeak > 1_500_000, $"Expected >1.5MB peak footprint before delete+compact, got {sizePeak}.");

    for (int i = 1; i < 60; i++)
    {
        await rw.DeleteFileAsync($"C:/vac/doc_{i}.txt");
    }

    int reclaimed = await rw.CompactStorageAsync();
    long sizeAfter = new FileInfo(dbPath).Length;
    Check(reclaimed > 0 && sizeAfter < sizePeak / 2,
        $"Expected physical DB file to truncate below 50% of peak ({sizePeak} B) while readOnly repo is open, got {sizeAfter} B (reclaimed={reclaimed} pages).");
    Check((await mcpReadOnly.KeywordSearchAsync("clinical", 5, CancellationToken.None)).Count == 1,
        "Concurrent readOnly repository must still read remaining file after VACUUM.");
});

await Test("PERF-01 PathSearchIndex exact parity across folder, CJK, multi-term, root, and authorize", async () =>
{
    var dbPath = Db("perf01_path_index");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var docs = new (string Path, string Kind, double Mtime)[]
    {
        (@"C:\Corp\Finance\2025\Q4_Budget_Summary.xlsx", "doc", 100.0),
        (@"C:\Corp\Finance\2025\财务月报_2025_11.pdf", "pdf", 200.0),
        (@"C:\Corp\Engineering\Runtime\BudgetScheduler.cs", "code", 300.0),
        (@"C:\Corp\Restricted\SecretBudget\TopSecret_Budget.txt", "doc", 400.0),
        (@"D:\Archive\财务总账\Annual_Summary.docx", "doc", 500.0),
    };
    foreach (var (path, kind, mtime) in docs)
    {
        await repo.UpsertFileAsync(new IndexedFile(0, path, kind, 128, mtime, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "placeholder text without target filename words")]));
    }
    var search = new SearchService(repo);
    var scopedSearch = new SearchService(repo, null, p => !p.Contains("Restricted", StringComparison.OrdinalIgnoreCase));

    // Filename multi-term English & CJK & root scoping
    var enHits = (await search.SearchAsync(new("Budget Summary", 20, SearchMode.Keyword))).Hits;
    Check(enHits.Any(h => h.Path.EndsWith("Q4_Budget_Summary.xlsx", StringComparison.Ordinal)),
        "Multi-term filename hit missing.");
    var zhHits = (await search.SearchAsync(new("财务月报", 20, SearchMode.Keyword))).Hits;
    Check(zhHits.Select(h => h.Path).SequenceEqual([@"C:\Corp\Finance\2025\财务月报_2025_11.pdf"]),
        "CJK filename search parity mismatch.");
    var rootHits = (await search.SearchAsync(new("Summary", 20, SearchMode.Keyword, Root: @"D:\Archive"))).Hits;
    Check(rootHits.Select(h => h.Path).SequenceEqual([@"D:\Archive\财务总账\Annual_Summary.docx"]),
        "Root filter parity mismatch on PathSearchIndex.");
    var authHits = (await scopedSearch.SearchAsync(new("Budget", 20, SearchMode.Keyword))).Hits;
    Check(!authHits.Any(h => h.Path.Contains("Restricted", StringComparison.Ordinal)),
        "Authorize callback failed to filter PathSearchIndex filename hits.");

    // Folder mode exact parity
    var folderAll = (await search.SearchAsync(new("Finance", 20, SearchMode.Keyword, Kind: "folder"))).Hits;
    Check(folderAll.Select(h => h.Path).SequenceEqual([@"C:\Corp\Finance", @"C:\Corp\Finance\2025"]),
        "Folder query parity mismatch.");
    var folderZh = (await search.SearchAsync(new("财务总账", 20, SearchMode.Keyword, Kind: "folder"))).Hits;
    Check(folderZh.Select(h => h.Path).SequenceEqual([@"D:\Archive\财务总账"]),
        "CJK folder query parity mismatch.");
    var folderAuth = (await scopedSearch.SearchAsync(new("SecretBudget", 20, SearchMode.Keyword, Kind: "folder"))).Hits;
    Check(folderAuth.Count == 0, "Authorize callback leaked restricted folder.");
});

await Test("PERF-02 CompactVectorIndex O(k) MarkFileRemoved / MarkFilesRemoved and CoW isolation", () =>
{
    static (sbyte[] Q, float Scale) Quant(float[] src)
    {
        float maxAbs = src.Max(x => MathF.Abs(x));
        float scale = maxAbs == 0f ? 0f : maxAbs / 127f;
        var q = new sbyte[CompactVectorIndex.Dimension];
        if (scale > 0f)
            for (int i = 0; i < q.Length; i++) q[i] = (sbyte)Math.Clamp((int)MathF.Round(src[i] / scale), -127, 127);
        return (q, scale);
    }
    var files = new Dictionary<long, IndexedFile>();
    for (long id = 1; id <= 4; id++)
        files[id] = new IndexedFile(id, $@"C:\Cow\file_{id}.txt", "doc", 64, id, "done", null, null, []);
    var original = new CompactVectorIndex(files);
    byte ch = original.InternChannel("text");
    var baseVec = new float[CompactVectorIndex.Dimension];
    baseVec[0] = 1f;
    var (qb, qs) = Quant(baseVec);
    for (long fid = 1; fid <= 4; fid++)
        for (int s = 0; s < 5; s++)
            original.Add(fid * 100 + s, fid, (ulong)(fid * 10 + s), ch, qb, qs);

    Check(original.Count == 20 && original.Tombstones == 0, "Initial vector count unexpected.");
    var clone = original.CloneForMutation();
    clone.MarkFileRemoved(@"C:\Cow\file_2.txt");
    clone.MarkFilesRemoved([@"C:\Cow\file_3.txt", @"C:\Cow\file_4.txt"]);
    Check(original.Tombstones == 0 && original.Files.Count == 4, "Clone mutation leaked to original CoW snapshot.");
    Check(clone.Tombstones == 15 && clone.Files.Count == 1 && clone.Files.ContainsKey(1),
        $"Expected 15 tombstones and 1 remaining file, got tombstones={clone.Tombstones}, files={clone.Files.Count}.");
    return Task.CompletedTask;
});

await Test("PERF-03 SIMD DotInt8PreQuantized & DotInt8PreQuantized4x match scalar reference", () =>
{
    var rng = new Random(20261204);
    float[] UnitVec()
    {
        var v = new float[CompactVectorIndex.Dimension];
        double sq = 0;
        for (int i = 0; i < v.Length; i++) { float x = (float)(rng.NextDouble() * 2 - 1); v[i] = x; sq += x * x; }
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }
    (sbyte[] Q, float Scale) Quant(float[] src)
    {
        float maxAbs = src.Max(x => MathF.Abs(x));
        float scale = maxAbs / 127f;
        var q = new sbyte[CompactVectorIndex.Dimension];
        for (int i = 0; i < q.Length; i++) q[i] = (sbyte)Math.Clamp((int)MathF.Round(src[i] / scale), -127, 127);
        return (q, scale);
    }
    double ScalarDot(sbyte[] v, float vs, short[] q, float qs)
    {
        long acc = 0;
        for (int i = 0; i < CompactVectorIndex.Dimension; i++) acc += (long)v[i] * q[i];
        return acc * ((double)vs * qs);
    }
    var query = UnitVec();
    var qInt16 = new short[CompactVectorIndex.Dimension];
    CompactVectorIndex.QuantizeQuery(query, qInt16, out float qScale);
    var (v0, s0) = Quant(UnitVec());
    var (v1, s1) = Quant(UnitVec());
    var (v2, s2) = Quant(UnitVec());
    var (v3, s3) = Quant(UnitVec());
    double dSingle = CompactVectorIndex.DotInt8PreQuantized(v0, s0, qInt16, qScale);
    Check(Math.Abs(dSingle - ScalarDot(v0, s0, qInt16, qScale)) < 1e-6, "DotInt8PreQuantized mismatch vs scalar.");
    CompactVectorIndex.DotInt8PreQuantized4x(v0, s0, v1, s1, v2, s2, v3, s3, qInt16, qScale, out var d0, out var d1, out var d2, out var d3);
    Check(Math.Abs(d0 - ScalarDot(v0, s0, qInt16, qScale)) < 1e-6 &&
          Math.Abs(d1 - ScalarDot(v1, s1, qInt16, qScale)) < 1e-6 &&
          Math.Abs(d2 - ScalarDot(v2, s2, qInt16, qScale)) < 1e-6 &&
          Math.Abs(d3 - ScalarDot(v3, s3, qInt16, qScale)) < 1e-6, "DotInt8PreQuantized4x mismatch vs scalar.");
    return Task.CompletedTask;
});

await Test("PERF-18 AvxVnni SIMD kernels match scalar reference across 768d, 256d, and extreme saturation bounds", () =>
{
    Check(!string.IsNullOrWhiteSpace(CompactVectorIndex.ActiveDotKernelName), "ActiveDotKernelName must not be empty.");
    if (!(AvxVnni.IsSupported && Vector256.IsHardwareAccelerated))
        return Task.CompletedTask;

    double ScalarDotN(sbyte[] v, float vs, short[] q, float qs, int dim)
    {
        long acc = 0;
        for (int i = 0; i < dim; i++) acc += (long)v[i] * q[i];
        return acc * ((double)vs * qs);
    }

    var rng = new Random(20261209);
    foreach (int dim in new[] { CompactVectorIndex.Dimension, CompactVectorIndex.MrlDimension })
    {
        var q = new short[dim];
        var vecs = new sbyte[4][];
        var scales = new float[4];
        for (int i = 0; i < dim; i++)
            q[i] = i < 16 ? (short)(i % 2 == 0 ? 16384 : -16384) : (short)rng.Next(-16384, 16385);
        for (int k = 0; k < 4; k++)
        {
            vecs[k] = new sbyte[dim];
            for (int i = 0; i < dim; i++)
                vecs[k][i] = i < 16 ? (sbyte)(k % 2 == 0 ? 127 : -128) : (sbyte)rng.Next(-128, 128);
            scales[k] = 0.01f * (k + 1);
        }
        float qScale = 0.005f;

        double single = CompactVectorIndex.DotInt8PreQuantizedAvxVnni(vecs[0], scales[0], q, qScale, (nuint)dim);
        double expected0 = ScalarDotN(vecs[0], scales[0], q, qScale, dim);
        Check(Math.Abs(single - expected0) < 1e-6, $"AvxVnni 1x dim={dim} mismatch: got={single}, exp={expected0}");

        CompactVectorIndex.DotInt8PreQuantized4xAvxVnni(
            vecs[0], scales[0], vecs[1], scales[1], vecs[2], scales[2], vecs[3], scales[3],
            q, qScale, (nuint)dim, out var d0, out var d1, out var d2, out var d3);
        Check(Math.Abs(d0 - expected0) < 1e-6 &&
              Math.Abs(d1 - ScalarDotN(vecs[1], scales[1], q, qScale, dim)) < 1e-6 &&
              Math.Abs(d2 - ScalarDotN(vecs[2], scales[2], q, qScale, dim)) < 1e-6 &&
              Math.Abs(d3 - ScalarDotN(vecs[3], scales[3], q, qScale, dim)) < 1e-6,
            $"AvxVnni 4x dim={dim} mismatch vs scalar.");
    }
    return Task.CompletedTask;
});

await Test("PERF-04 Quickselect MedianInPlace matches sorted median on odd/even/duplicate inputs", () =>
{
    var rng = new Random(99);
    foreach (int n in new[] { 1, 2, 5, 6, 17, 100, 101 })
    {
        var raw = Enumerable.Range(0, n).Select(_ => Math.Round(rng.NextDouble() * 50 - 25, 3)).ToArray();
        var sorted = (double[])raw.Clone();
        Array.Sort(sorted);
        double expected = (n & 1) == 1 ? sorted[n >> 1] : 0.5 * (sorted[(n >> 1) - 1] + sorted[n >> 1]);
        double actual = SearchService.MedianInPlace((double[])raw.Clone());
        Check(Math.Abs(actual - expected) < 1e-12, $"MedianInPlace mismatch for n={n}: expected={expected}, got={actual}.");
    }
    var dups = Enumerable.Repeat(0.42, 32).ToArray();
    Check(Math.Abs(SearchService.MedianInPlace(dups) - 0.42) < 1e-12, "MedianInPlace failed on all-equal array.");
    return Task.CompletedTask;
});

await Test("PERF-05 .vecbin v2 round-trip, v1 backward compat, and SemanticCompactAnn >= 98% recall@10", () =>
{
    const int Total = 36_000;
    const int Clusters = 128;
    var rng = new Random(20261204);
    float[] Unit(float[] raw)
    {
        double sq = 0;
        for (int i = 0; i < raw.Length; i++) sq += (double)raw[i] * raw[i];
        float inv = (float)(1.0 / Math.Sqrt(sq));
        var res = new float[raw.Length];
        for (int i = 0; i < raw.Length; i++) res[i] = raw[i] * inv;
        return res;
    }
    var centers = new float[Clusters][];
    for (int c = 0; c < Clusters; c++)
    {
        var r = new float[CompactVectorIndex.Dimension];
        for (int d = 0; d < r.Length; d++) r[d] = (float)(rng.NextDouble() * 2 - 1);
        centers[c] = Unit(r);
    }
    var files = new Dictionary<long, IndexedFile>(Total);
    var memIdx = new CompactVectorIndex(files);
    byte ch = memIdx.InternChannel("text");
    var qTmp = new sbyte[CompactVectorIndex.Dimension];
    for (int i = 1; i <= Total; i++)
    {
        files[i] = new IndexedFile(i, $@"C:\Ann\doc_{i:D5}.txt", "doc", 100, i, "done", null, null, []);
        var cVec = centers[(i - 1) % Clusters];
        float noise = ((i - 1) / Clusters) < 12 ? 0.08f : 0.45f;
        var noisy = new float[CompactVectorIndex.Dimension];
        for (int d = 0; d < noisy.Length; d++) noisy[d] = cVec[d] + (float)((rng.NextDouble() * 2 - 1) * noise);
        var u = Unit(noisy);
        float maxAbs = u.Max(MathF.Abs);
        float scale = maxAbs / 127f;
        for (int d = 0; d < qTmp.Length; d++) qTmp[d] = (sbyte)Math.Clamp((int)MathF.Round(u[d] / scale), -127, 127);
        memIdx.Add(i, i, (ulong)i, ch, qTmp, scale);
    }
    var v2Path = Path.Combine(root, "ann_v2.vecbin");
    Check(CompactVectorIndex.TrySaveVecBin(v2Path, memIdx, "fp-v2", "prof-v2"), "TrySaveVecBin v2 failed.");
    Check(CompactVectorIndex.TryLoadVecBin(v2Path, files, "fp-v2", "prof-v2", out var loadedV2) && loadedV2 is not null && loadedV2.HasBinaryBacking,
        "TryLoadVecBin v2 must expose binary backing.");
    double recallSum = 0;
    for (int q = 0; q < 10; q++)
    {
        var qVec = new float[CompactVectorIndex.Dimension];
        for (int d = 0; d < qVec.Length; d++) qVec[d] = centers[q][d] + (float)((rng.NextDouble() * 2 - 1) * 0.05);
        qVec = Unit(qVec);
        var exactTop10 = SearchService.SemanticCompact(loadedV2!, files, qVec, 100, CancellationToken.None, allowAnn: false)[0].Winners.Take(10).Select(w => w.FileId).ToHashSet();
        var annTop10 = SearchService.SemanticCompact(loadedV2!, files, qVec, 100, CancellationToken.None, allowAnn: true)[0].Winners.Take(10).Select(w => w.FileId).ToArray();
        recallSum += annTop10.Count(exactTop10.Contains) / 10.0;
    }
    loadedV2!.ReleaseMmap();
    Check(recallSum / 10.0 >= 0.98, $"Expected SemanticCompactAnn Top-10 recall >= 0.98, got {recallSum / 10.0:F4}.");

    // Verify v1 backward-compatible load without binary section
    var v1Path = Path.Combine(root, "ann_v1.vecbin");
    File.Copy(v2Path, v1Path, overwrite: true);
    using (var fs = new FileStream(v1Path, FileMode.Open, FileAccess.ReadWrite))
    {
        fs.Position = 4;
        fs.Write(BitConverter.GetBytes(1), 0, 4); // patch header version from 2 -> 1
    }
    Check(CompactVectorIndex.TryLoadVecBin(v1Path, files, "fp-v2", "prof-v2", out var loadedV1) && loadedV1 is not null && !loadedV1.HasBinaryBacking,
        "TryLoadVecBin must maintain v1 backward compatibility with HasBinaryBacking=false.");
    var v1Res = SearchService.SemanticCompact(loadedV1!, files, centers[0], 20, CancellationToken.None, allowAnn: true);
    loadedV1!.ReleaseMmap();
    Check(v1Res.Count == 1 && v1Res[0].Winners.Count > 0, "v1 fallback search returned no results.");
    return Task.CompletedTask;
});

await Test("PERF-06 UpsertFilesBatchAsync atomicity and RETURNING id parity", async () =>
{
    var dbPath = Db("perf06_batch_upsert");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = Enumerable.Range(0, 25).Select(i =>
        new IndexedFile(0, $@"C:\Batch\item_{i:D2}.txt", "doc", 64 + i, 1000 + i, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, $"unique_token_batch_{i} shared_batch_word")])).ToArray();
    await repo.UpsertFilesBatchAsync(batch);
    var all = await repo.ReadFilesAsync();
    Check(all.Count == 25 && all.Select(f => f.Id).Distinct().Count() == 25 && all.All(f => f.Id > 0),
        "UpsertFilesBatchAsync must insert all 25 rows with distinct positive RETURNING ids.");
    Check((await repo.KeywordSearchAsync("unique_token_batch_17", 10)).Count == 1,
        "UpsertFilesBatchAsync must commit FTS rows atomically.");

    // Force genuine mid-transaction SQLite failure on the 2nd item via a BEFORE INSERT trigger and verify full rollback
    using (var rawDb = Open(dbPath))
    {
        Sql(rawDb, "CREATE TRIGGER abort_rollback_row BEFORE INSERT ON files WHEN NEW.path LIKE '%rollback_trigger%' BEGIN SELECT RAISE(ABORT, 'synthetic mid-tx abort'); END;");
    }
    var failingBatch = new[]
    {
        new IndexedFile(0, @"C:\Batch\new_uncommitted.txt", "doc", 10, 2000, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "zxqrollbackmarker")]),
        new IndexedFile(0, @"C:\Batch\rollback_trigger.txt", "doc", 10, 2000, "done", null, null,
            [new IndexSegment("chunk", "none", 1, null, "brokenrowmarker")])
    };
    bool threw = false;
    try { await repo.UpsertFilesBatchAsync(failingBatch); }
    catch (SqliteException) { threw = true; }
    using (var rawDb = Open(dbPath))
    {
        Sql(rawDb, "DROP TRIGGER IF EXISTS abort_rollback_row;");
    }
    Check(threw, "Mid-transaction aborted batch must throw SqliteException.");
    Check((await repo.ReadFilesAsync()).Count == 25 && (await repo.KeywordSearchAsync("zxqrollbackmarker", 10)).Count == 0,
        "Failed UpsertFilesBatchAsync left partial files/FTS rows behind.");
});

await Test("PERF-08 MRL-256 .vecbin v3 compression, 256d SIMD parity, live-delta mix, and model auto-selection", async () =>
{
    var rng = new Random(20261205);
    float[] MakeUnit()
    {
        var v = new float[CompactVectorIndex.Dimension];
        double sq = 0;
        for (int i = 0; i < v.Length; i++) { float x = (float)(rng.NextDouble() * 2 - 1); v[i] = x; sq += x * x; }
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }
    (sbyte[] Q, float Scale) Quant768(float[] src)
    {
        float maxAbs = src.Max(MathF.Abs);
        float scale = maxAbs / 127f;
        var q = new sbyte[CompactVectorIndex.Dimension];
        for (int i = 0; i < q.Length; i++) q[i] = (sbyte)Math.Clamp((int)MathF.Round(src[i] / scale), -127, 127);
        return (q, scale);
    }

    // 1. Verify DotInt8PreQuantized256 & DotInt8PreQuantized256_4x scalar parity
    var query = MakeUnit();
    var qMrl = new short[CompactVectorIndex.MrlDimension];
    CompactVectorIndex.QuantizeQueryPrefix(query, CompactVectorIndex.MrlDimension, qMrl, out float qMrlScale);
    var v256 = new sbyte[4][];
    var s256 = new float[4];
    for (int k = 0; k < 4; k++)
    {
        v256[k] = new sbyte[CompactVectorIndex.MrlDimension];
        for (int d = 0; d < CompactVectorIndex.MrlDimension; d++) v256[k][d] = (sbyte)rng.Next(-127, 128);
        s256[k] = 0.01f * (k + 1);
    }
    double Ref256(sbyte[] v, float vs)
    {
        long acc = 0;
        for (int d = 0; d < CompactVectorIndex.MrlDimension; d++) acc += (long)v[d] * qMrl[d];
        return acc * ((double)vs * qMrlScale);
    }
    Check(Math.Abs(CompactVectorIndex.DotInt8PreQuantized256(v256[0], s256[0], qMrl, qMrlScale) - Ref256(v256[0], s256[0])) < 1e-6,
        "DotInt8PreQuantized256 scalar mismatch.");
    CompactVectorIndex.DotInt8PreQuantized256_4x(v256[0], s256[0], v256[1], s256[1], v256[2], s256[2], v256[3], s256[3],
        qMrl, qMrlScale, out var d0, out var d1, out var d2, out var d3);
    Check(Math.Abs(d0 - Ref256(v256[0], s256[0])) < 1e-6 && Math.Abs(d1 - Ref256(v256[1], s256[1])) < 1e-6 &&
          Math.Abs(d2 - Ref256(v256[2], s256[2])) < 1e-6 && Math.Abs(d3 - Ref256(v256[3], s256[3])) < 1e-6,
        "DotInt8PreQuantized256_4x scalar mismatch.");

    // 2. Compare .vecbin v2 (768d) vs v3 (256d MRL + 768b binary) sizes & verify mixed delta chunk search
    const int Count = 256;
    var files = new Dictionary<long, IndexedFile>(Count);
    var idx = new CompactVectorIndex(files);
    byte ch = idx.InternChannel("body");
    for (int i = 1; i <= Count; i++)
    {
        files[i] = new IndexedFile(i, $@"C:\Mrl\doc_{i:D3}.txt", "doc", 64, i, "done", null, null, []);
        var raw = MakeUnit();
        if (i == 10) Array.Copy(query, raw, raw.Length); // exact planted hit in mmap
        var (qb, qs) = Quant768(raw);
        idx.Add(i, i, (ulong)i, ch, qb, qs);
    }
    var pV2 = Path.Combine(root, "mrl_cmp_v2.vecbin");
    var pV3 = Path.Combine(root, "mrl_cmp_v3.vecbin");
    Check(CompactVectorIndex.TrySaveVecBin(pV2, idx, "fp-mrl", "prof-mrl", CompactVectorIndex.Dimension), "Save v2 failed.");
    Check(CompactVectorIndex.TrySaveVecBin(pV3, idx, "fp-mrl", "prof-mrl", CompactVectorIndex.MrlDimension), "Save v3 failed.");
    long lenV2 = new FileInfo(pV2).Length;
    long lenV3 = new FileInfo(pV3).Length;
    Check(lenV3 < lenV2 * 0.5, $"Expected v3 MRL-256 to be <50% size of v2, got v3={lenV3} vs v2={lenV2}.");
    Check(CompactVectorIndex.TryLoadVecBin(pV3, files, "fp-mrl", "prof-mrl", out var loadedV3) && loadedV3 is not null
        && loadedV3.MmapVectorDimension == CompactVectorIndex.MrlDimension && loadedV3.HasBinaryBacking,
        "TryLoadVecBin v3 did not expose StoredDimension=256 and BinaryBacking.");

    // Mutate CoW clone with a live 768d delta entry alongside v3 mmap 256d vectors
    var clone = loadedV3!.CloneForMutation();
    long liveId = 999;
    var liveFiles = new Dictionary<long, IndexedFile>(files) { [liveId] = new IndexedFile(liveId, @"C:\Mrl\live_delta.txt", "doc", 64, 999, "done", null, null, []) };
    var (lqb, lqs) = Quant768(query);
    clone.Add(999, liveId, 999, ch, lqb, lqs);
    var hits = SearchService.SemanticCompact(clone, liveFiles, query, 20, CancellationToken.None, allowAnn: false);
    clone.ReleaseMmap();
    loadedV3.ReleaseMmap();
    Check(hits.Count == 1 && hits[0].Winners.Any(w => w.FileId == 10) && hits[0].Winners.Any(w => w.FileId == liveId),
        "SemanticCompact over v3 mmap + live 768d delta missed expected matches.");

    // 3. Verify SqliteIndexRepository auto-selects v3 (256d) ONLY when embedding_info declares EmbeddingGemma-2
    var dbAuto = Db("perf08_mrl_auto");
    await using (var repo = new SqliteIndexRepository(dbAuto))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "gemma-mrl-prof");
        await repo.SetMetaAsync("vector_encoding", "int8");
        var embInfo = new EmbeddingInfo(
            "gemma-mrl-prof",
            768,
            "windows-ml-ort-1.27.1",
            "onnx-community/embeddinggemma-2-ONNX",
            "daa72c51243991dfcaf9f9137d2c573d8f7790c0",
            "device-auto-with-real-model-gates",
            "unverified-source-integration",
            ["text"]);
        await repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(embInfo, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var fvec = MakeUnit();
        for (int i = 0; i < 6; i++)
        {
            var v = (i == 0 ? fvec : MakeUnit());
            await repo.UpsertFileAsync(new IndexedFile(0, $@"C:\AutoMrl\f_{i}.txt", "doc", 32, 100 + i, "done", null, null,
                [new IndexSegment("chunk", "text", 1, null, $"mrl auto selection doc {i}", v)]));
        }
        await repo.RefreshVecBinAsync();
        var vbPath = dbAuto + ".vecbin";
        Check(File.Exists(vbPath), "RefreshVecBinAsync did not create .vecbin.");
        using var fs = File.OpenRead(vbPath);
        using var br = new BinaryReader(fs);
        _ = br.ReadUInt32(); // magic
        int ver = br.ReadInt32();
        int dim = br.ReadInt32();
        Check(ver == 3 && dim == 256, $"Expected auto MRL-256 v3 for EmbeddingGemma-2, got ver={ver}, dim={dim}.");
    }
});

await Test("PERF-10 .vecbin v1/v2 streaming upgrade to v3 byte parity, missing embedding_info backfill, and external lock resilience", async () =>
{
    var rng = new Random(20261206);
    float[] MakeVec(int seedBias = -1)
    {
        var v = new float[CompactVectorIndex.Dimension];
        double sq = 0;
        for (int i = 0; i < v.Length; i++)
        {
            float x = seedBias >= 0 ? MathF.Sin((seedBias + 1) * (i + 1) * 0.017f) : (float)(rng.NextDouble() * 2 - 1);
            v[i] = x;
            sq += (double)x * x;
        }
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }

    var dbPath = Db("perf10_vecbin_upgrade");
    var vbPath = dbPath + ".vecbin";
    var gemmaInfo = new EmbeddingInfo(
        "perf10-gemma-prof",
        768,
        "windows-ml-ort-1.27.1",
        "onnx-community/embeddinggemma-2-ONNX",
        "daa72c51243991dfcaf9f9137d2c573d8f7790c0",
        "device-auto-with-real-model-gates",
        "unverified-source-integration",
        ["text"]);

    byte[] v2Backup;
    await using (var repo = new SqliteIndexRepository(dbPath))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", gemmaInfo.ProfileId);
        await repo.SetMetaAsync("vector_encoding", "int8");
        await repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(gemmaInfo, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var batch = Enumerable.Range(0, 40).Select(i =>
            new IndexedFile(0, $@"C:\Upgrade\doc_{i:D3}.txt", "doc", 64, 500 + i, "done", null, null,
                [
                    new IndexSegment("chunk", "text", 1, null, $"upgrade unit A {i}", MakeVec(i * 2)),
                    new IndexSegment("cells", "text", 2, null, $"upgrade unit B {i}", MakeVec(i * 2 + 1))
                ])).ToArray();
        await repo.UpsertFilesBatchAsync(batch);

        // 1. Canonical v3 reference rebuilt directly from SQLite
        Check(await repo.RefreshVecBinAsync(), "Failed to build canonical v3 reference.");
        byte[] refV3Bytes = await File.ReadAllBytesAsync(vbPath);
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var refHdr) && refHdr.Version == 3 && refHdr.StoredDimension == 256,
            "Reference .vecbin is not v3 256d.");

        // 2. Build v2 (768d) via WINSIGHT_VECBIN_MRL=768 override, verify v2 -> v3 byte-for-byte parity
        Environment.SetEnvironmentVariable("WINSIGHT_VECBIN_MRL", "768");
        try
        {
            Check(await repo.RefreshVecBinAsync(), "Failed to build v2 768d baseline.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINSIGHT_VECBIN_MRL", null);
        }
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var v2Hdr) && v2Hdr.Version == 2 && v2Hdr.StoredDimension == 768,
            "Expected v2 768d header before upgrade.");
        v2Backup = await File.ReadAllBytesAsync(vbPath);

        Check(await repo.TryUpgradeVecBinToV3Async(), "v2 -> v3 upgrade returned false.");
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var upgV2Hdr) && upgV2Hdr.Version == 3 && upgV2Hdr.StoredDimension == 256,
            "Upgraded v2 file does not carry v3 256d header.");
        byte[] upgV2Bytes = await File.ReadAllBytesAsync(vbPath);
        Check(upgV2Bytes.Length < v2Backup.Length * 0.5 && upgV2Bytes.AsSpan().SequenceEqual(refV3Bytes),
            "v2 -> v3 transcoded bytes did not match canonical SQLite-rebuilt v3 byte-for-byte.");

        // 3. Construct true historical v1 (without 20-byte v2/v3 header extension or binary section) and verify v1 -> v3 byte parity
        static void WriteHistoricalV1FromV2(byte[] v2Bytes, string outV1Path)
        {
            using var ms = new MemoryStream(v2Bytes, writable: false);
            using var br = new BinaryReader(ms, System.Text.Encoding.UTF8, leaveOpen: true);
            uint magic = br.ReadUInt32();
            _ = br.ReadInt32(); // v2
            int dim = br.ReadInt32(); // 768
            int count = br.ReadInt32();
            int chCount = br.ReadInt32();
            long metaOff = br.ReadInt64();
            long vecOff = br.ReadInt64();
            int profLen = br.ReadInt32();
            byte[] profBytes = br.ReadBytes(profLen);
            int fpLen = br.ReadInt32();
            byte[] fpBytes = br.ReadBytes(fpLen);
            var chs = new List<byte[]>(chCount);
            for (int c = 0; c < chCount; c++)
            {
                int cl = br.ReadInt32();
                chs.Add(br.ReadBytes(cl));
            }
            long v1HdrEnd = 4 + 4 + 4 + 4 + 4 + 8 + 8 + 4 + profLen + 4 + fpLen + chs.Sum(b => 4L + b.Length);
            long v1MetaOff = (v1HdrEnd + 63L) & ~63L;
            long v1VecOff = (v1MetaOff + (long)count * 32 + 63L) & ~63L;
            long v1Total = v1VecOff + (long)count * dim;
            using var outFs = new FileStream(outV1Path, FileMode.Create, FileAccess.Write, FileShare.None);
            outFs.SetLength(v1Total);
            using var bw = new BinaryWriter(outFs, System.Text.Encoding.UTF8, leaveOpen: true);
            bw.Write(magic);
            bw.Write(1);
            bw.Write(dim);
            bw.Write(count);
            bw.Write(chCount);
            bw.Write(v1MetaOff);
            bw.Write(v1VecOff);
            bw.Write(profLen);
            bw.Write(profBytes);
            bw.Write(fpLen);
            bw.Write(fpBytes);
            foreach (var cb in chs) { bw.Write(cb.Length); bw.Write(cb); }
            outFs.Position = v1MetaOff;
            outFs.Write(v2Bytes, (int)metaOff, count * 32);
            outFs.Position = v1VecOff;
            outFs.Write(v2Bytes, (int)vecOff, count * dim);
            outFs.Flush();
        }
        WriteHistoricalV1FromV2(v2Backup, vbPath);
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var v1Hdr) && v1Hdr.Version == 1 && v1Hdr.StoredDimension == 768,
            "Failed to stage historical v1 .vecbin.");
        Check(await repo.TryUpgradeVecBinToV3Async(), "v1 -> v3 upgrade returned false.");
        byte[] upgV1Bytes = await File.ReadAllBytesAsync(vbPath);
        Check(upgV1Bytes.AsSpan().SequenceEqual(refV3Bytes),
            "v1 -> v3 transcoded bytes did not match canonical SQLite-rebuilt v3 byte-for-byte.");

        // 4. Verify external read/mmap lock fails gracefully without losing v2 or leaking .tmp files, and recovers after unlock
        await File.WriteAllBytesAsync(vbPath, v2Backup);
        var headerList = await repo.ReadFileHeadersAsync();
        var headerDict = headerList.ToDictionary(h => h.Id);
        Check(CompactVectorIndex.TryLoadVecBin(vbPath, headerDict, v2Hdr.Fingerprint, v2Hdr.ProfileId, out var externalLockIdx) && externalLockIdx is not null,
            "Failed to open external mmap hold on v2.");
        try
        {
            Check(!await repo.TryUpgradeVecBinToV3Async(), "Upgrade must return false gracefully when an external mmap handle holds the file.");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(vbPath)!, Path.GetFileName(vbPath) + ".tmp.*").Any(),
                "Failed upgrade leaked temporary .tmp file.");
            Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var stillV2) && stillV2.Version == 2,
                "External lock failure corrupted existing v2 .vecbin.");
        }
        finally
        {
            externalLockIdx!.ReleaseMmap();
        }
        Check(await repo.TryUpgradeVecBinToV3Async(), "Upgrade did not succeed after external mmap handle was released.");
        Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var afterUnlockHdr) && afterUnlockHdr.Version == 3,
            "Header did not transition to v3 after unlock.");

        // Verify semantic search still retrieves the planted vector after v3 upgrade
        var searchResult = await new SearchService(repo, new FakeEmbedding { Profile = gemmaInfo.ProfileId, Vector = MakeVec(10) })
            .SearchAsync(new SearchRequest("upgrade unit query", Mode: SearchMode.Semantic, Limit: 5));
        Check(searchResult.Hits.Any(h => h.Path.EndsWith("doc_005.txt", StringComparison.Ordinal)),
            "SearchService semantic search failed on upgraded v3 .vecbin.");
    }

    // Reopen repository cleanly so SearchService's cached v3 mmap handle is released before raw file restore
    await using (var repo2 = new SqliteIndexRepository(dbPath))
    {
        await repo2.InitializeAsync();
        // 5. Missing embedding_info guard + BackfillEmbeddingInfoIfMissingAsync preserving vec_epoch
        await File.WriteAllBytesAsync(vbPath, v2Backup);
        string epochBeforeBackfill;
        using (var rawDb = Open(dbPath))
        {
            Sql(rawDb, "DELETE FROM meta WHERE key='embedding_info';");
            epochBeforeBackfill = (Scalar(rawDb, "SELECT value FROM meta WHERE key='vec_epoch'") as string) ?? "0";
        }
        Check(!await repo2.TryUpgradeVecBinToV3Async(), "Upgrade must not run when embedding_info is absent.");
        Check(await repo2.BackfillEmbeddingInfoIfMissingAsync(gemmaInfo), "BackfillEmbeddingInfoIfMissingAsync should populate missing metadata.");
        string epochAfterBackfill;
        using (var rawDb = Open(dbPath))
        {
            epochAfterBackfill = (Scalar(rawDb, "SELECT value FROM meta WHERE key='vec_epoch'") as string) ?? "0";
        }
        Check(epochAfterBackfill == epochBeforeBackfill, "BackfillEmbeddingInfoIfMissingAsync must preserve vec_epoch via VectorEffect.None.");
        Check(await repo2.TryUpgradeVecBinToV3Async(), "Upgrade did not run after embedding_info backfill.");

        // 6. Non-MRL model guard: never transcode non-EmbeddingGemma-2 index
        await File.WriteAllBytesAsync(vbPath, v2Backup);
        var otherInfo = gemmaInfo with { Model = "custom/non-mrl-model" };
        await repo2.SetMetaAsync("embedding_info", JsonSerializer.Serialize(otherInfo, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using (var rawDb = Open(dbPath))
        {
            // Keep vec_epoch aligned with v2Backup after SetMetaAsync bumped vec_epoch
            Sql(rawDb, $"INSERT OR REPLACE INTO meta(key,value) VALUES('vec_epoch','{epochBeforeBackfill}');");
        }
        Check(!await repo2.TryUpgradeVecBinToV3Async(), "Non-MRL model must stay 768d v2.");
    }
});

await Test("P0-VACUUM-VECBIN-AND-EARLY-EMBED vacuum keeps warm cache and TrimMemory preserves early-embed readiness", async () =>
{
    var dbPath = Db("p0_vac_early");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    const string prof = "synthetic-profile-v1";
    await repo.SetMetaAsync("profile_id", prof);

    var keep1 = Path.Combine(root, "p0-keep1.txt");
    var keep2 = Path.Combine(root, "p0-keep2.txt");
    var doomed = Path.Combine(root, "p0-doomed.txt");
    await repo.UpsertFileAsync(SampleFile(keep1, "semantic laboratory keep", Unit(0)));
    await repo.UpsertFileAsync(SampleFile(keep2, "unrelated axis", Unit(1)));

    // Add a multi-segment payload and delete it so PRAGMA freelist_count > 0 for IncrementalVacuumAsync
    var doomedSegs = Enumerable.Range(1, 20)
        .Select(i => new IndexSegment("chunk", "text", i, null, new string('x', 400) + " doomed " + i, Unit(2)))
        .ToArray();
    await repo.UpsertFileAsync(new IndexedFile(0, doomed, "doc", 8000, 1, "done", null, null, doomedSegs));
    await repo.DeleteFileAsync(doomed);

    var fake = new FakeEmbedding { Profile = prof, Vector = Unit(0) };
    var service = new SearchService(repo, fake);
    var first = await service.SearchAsync(new SearchRequest("laboratory vacuum", Mode: SearchMode.Semantic, Limit: 5));
    Check(first.Hits.Any(h => h.Path == keep1), "Initial semantic search did not return planted hit.");
    Check(repo.HasWarmVectorsForProfile(prof), "Expected warm vectors after initial search.");
    Check(repo.CanStartEarlyEmbedForProfile(prof), "Expected early-embed readiness after initial search.");

    int reclaimed = await repo.IncrementalVacuumAsync(500);
    Check(reclaimed > 0, $"Expected IncrementalVacuumAsync to reclaim freelist pages, got {reclaimed}.");

    using (var snapAfterVacuum = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, 10, CancellationToken.None))
    {
        Check(snapAfterVacuum.Vectors is { Count: 2 }, "Vector snapshot after incremental_vacuum must retain active vectors.");
    }
    Check(repo.HasWarmVectorsForProfile(prof), "Expected warm vectors to survive IncrementalVacuumAsync.");
    Check(repo.CanStartEarlyEmbedForProfile(prof), "Expected early-embed readiness after IncrementalVacuumAsync.");

    repo.TrimMemory();
    Check(!repo.HasWarmVectorsForProfile(prof), "TrimMemory must release cached vector index.");
    Check(repo.CanStartEarlyEmbedForProfile(prof), "TrimMemory must preserve lastKnown profile so early-embed overlaps .vecbin reload.");

    var second = await service.SearchAsync(new SearchRequest("laboratory vacuum after trim", Mode: SearchMode.Semantic, Limit: 5));
    Check(second.Hits.Any(h => h.Path == keep1), "Semantic search after TrimMemory failed to reload .vecbin.");
});

await Test("P1-HYDRATE-TWO-STEP-FILE-ANCHORS hydrates file_anchors multi-segment hits and legacy _sourceAnchorsV1 fallback", async () =>
{
    var dbPath = Db("p1_hydrate_two_step");
    var f1Path = Path.Combine(root, "hydrate-fa.pdf");
    var f2Path = Path.Combine(root, "hydrate-legacy.docx");
    var a1 = new SourceAnchor(new SourceLocation("pdf-page", Page: 3), "body");
    var a2 = new SourceAnchor(new SourceLocation("pdf-page", Page: 7), "table");
    var a3 = new SourceAnchor(new SourceLocation("paragraph", Paragraph: 12), "body");

    await using (var setup = new SqliteIndexRepository(dbPath))
    {
        await setup.InitializeAsync();
        await setup.SetMetaAsync("profile_id", "synthetic-profile-v1");
        await setup.UpsertFileAsync(new IndexedFile(0, f1Path, "pdf", 100, 1, "done", null, null,
        [
            new IndexSegment("chunk", "text", 3, null, "multi segment one", Unit(0), a1),
            new IndexSegment("chunk", "text", 7, null, "multi segment two", Unit(1), a2)
        ]));
        await setup.UpsertFileAsync(new IndexedFile(0, f2Path, "doc", 200, 2, "done", null, null,
        [
            new IndexSegment("chunk", "text", 12, null, "legacy info anchor", Unit(2), a3)
        ]));
    }
    SqliteConnection.ClearAllPools();

    var segIds = new List<long>();
    using (var rawDb = Open(dbPath))
    {
        using (var cmd = rawDb.CreateCommand())
        {
            cmd.CommandText = "SELECT s.id, f.id, fa.anchors_json FROM segments s JOIN files f ON f.id = s.file LEFT JOIN file_anchors fa ON fa.file_id = f.id WHERE s.vec IS NOT NULL ORDER BY s.id";
            using var r = cmd.ExecuteReader();
            long legacyFid = -1;
            string? legacyAnchorsJson = null;
            while (r.Read())
            {
                segIds.Add(r.GetInt64(0));
                long fid = r.GetInt64(1);
                if (segIds.Count == 3)
                {
                    legacyFid = fid;
                    legacyAnchorsJson = r.IsDBNull(2) ? null : r.GetString(2);
                }
            }
            r.Close();
            Check(segIds.Count == 3 && legacyFid > 0 && !string.IsNullOrEmpty(legacyAnchorsJson), "Failed to stage mixed anchor test rows.");
            using var upd = rawDb.CreateCommand();
            upd.CommandText = "UPDATE files SET info = $info WHERE id = $fid; DELETE FROM file_anchors WHERE file_id = $fid;";
            upd.Parameters.AddWithValue("$info", $"{{\"_sourceAnchorsV1\":{legacyAnchorsJson}}}");
            upd.Parameters.AddWithValue("$fid", legacyFid);
            upd.ExecuteNonQuery();
        }
    }

    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var headers = (await repo.ReadFileHeadersAsync()).ToDictionary(h => h.Id);
    var hydrated = await repo.HydrateSemanticHitsAsync(segIds, CancellationToken.None, headers);
    Check(hydrated.Count == 3, $"Expected 3 hydrated segments, got {hydrated.Count}.");
    Check(hydrated[segIds[0]].Segment.Source?.Location.Page == 3 && hydrated[segIds[0]].Segment.Source?.Channel == "body", "Missing anchor 1 from file_anchors.");
    Check(hydrated[segIds[1]].Segment.Source?.Location.Page == 7 && hydrated[segIds[1]].Segment.Source?.Channel == "table", "Missing anchor 2 from same file in file_anchors.");
    Check(hydrated[segIds[2]].Segment.Source?.Location.Paragraph == 12 && hydrated[segIds[2]].File.Path == f2Path, "Missing legacy _sourceAnchorsV1 fallback anchor.");
});

await Test("P0-SETMETA-PRESERVES-VEC-EPOCH non-vector metadata and idempotent writes never invalidate vecbin", async () =>
{
    var dbPath = Db("p0_setmeta_vecepoch");
    var vecBinPath = dbPath + ".vecbin";
    const string prof = "synthetic-profile-v1";
    await using (var repo = new SqliteIndexRepository(dbPath))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", prof);
        await repo.SetMetaAsync("vector_encoding", "int8");
        await repo.UpsertFileAsync(SampleFile(Path.Combine(root, "meta-vec-1.txt"), "key laboratory vector", Unit(0)));
        await repo.UpsertFileAsync(SampleFile(Path.Combine(root, "meta-vec-2.txt"), "other topic vector", Unit(1)));

        var service = new SearchService(repo, new FakeEmbedding { Profile = prof, Vector = Unit(0) });
        var initial = await service.SearchAsync(new SearchRequest("laboratory", Mode: SearchMode.Semantic, Limit: 5));
        Check(initial.Hits.Count >= 1 && File.Exists(vecBinPath), "Initial semantic search must materialize .vecbin.");
        Check(repo.HasWarmVectorsForProfile(prof), "Expected warm vectors after initial search.");

        string? epochBefore;
        using (var raw = Open(dbPath))
            epochBefore = Scalar(raw, "SELECT value FROM meta WHERE key='vec_epoch'") as string;

        await repo.SetMetaAsync("usn_scope_fingerprint", "fp-1");
        await repo.SetMetaAsync("usn_scope_fingerprint", "fp-2");
        await repo.SetMetaAsync("indexing_fingerprint", "idx-v2");
        await repo.SetMetaAsync("dictionary_fingerprint", "dict-v2");
        await repo.SetMetaAsync("lexicon_schema", "3");
        await repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(FakeEmbedding.Info(prof)));
        await repo.SetMetaAsync("profile_id", prof);
        await repo.SetMetaAsync("vector_encoding", "int8");

        string? epochAfter;
        using (var raw = Open(dbPath))
            epochAfter = Scalar(raw, "SELECT value FROM meta WHERE key='vec_epoch'") as string;

        Check(epochBefore == epochAfter, $"Non-vector/idempotent SetMetaAsync bumped vec_epoch from {epochBefore} to {epochAfter}.");
        Check(repo.HasWarmVectorsForProfile(prof), "Non-vector/idempotent SetMetaAsync evicted warm vector cache.");

        await Throws<InvalidOperationException>(() => repo.SetMetaAsync("profile_id", "incompatible-profile-other"));
        await Throws<InvalidDataException>(() => repo.SetMetaAsync("embedding_info", JsonSerializer.Serialize(FakeEmbedding.Info("incompatible-profile-other"))));
    }

    var mtimeBefore = File.GetLastWriteTimeUtc(vecBinPath);
    await Task.Delay(50);
    await using var reopened = new SqliteIndexRepository(dbPath);
    await reopened.InitializeAsync();
    Check(await reopened.WarmSearchCachesIfReadyAsync(), "WarmSearchCachesIfReadyAsync should warm existing .vecbin on reopen.");
    Check(reopened.HasWarmVectorsForProfile(prof), "Expected warm vectors immediately after WarmSearchCachesIfReadyAsync.");
    Check(File.GetLastWriteTimeUtc(vecBinPath) == mtimeBefore, "WarmSearchCachesIfReadyAsync unexpectedly rewrote existing .vecbin.");
});

await Test("P1-PATH-SEARCH-INDEX-PARALLEL-PARITY-AND-WARMUP builds deterministically >2048 files and warms without rewriting vecbin", async () =>
{
    var headers = new Dictionary<long, IndexedFile>(3000);
    for (int i = 0; i < 3000; i++)
    {
        long id = i + 1;
        string p = (i % 3) switch
        {
            0 => $@"D:\Corpus\重点实验室\年度评估_{i:D4}\重点实验室方案_{i}.docx",
            1 => $@"D:\Corpus\临床研究\Project_{i % 25}\AlphaReport_{i}.pdf",
            _ => $@"D:\Corpus\通用资料\Archive_{i % 40}\notes_{i}.txt"
        };
        headers[id] = new IndexedFile(id, p, i % 3 == 1 ? "pdf" : "doc", 1024 + i, 1700000000.0 + i, "done", null, null, []);
    }

    var psi = PathSearchIndex.Build(headers);
    Check(psi.FileCount == 3000, $"Expected 3000 indexed files, got {psi.FileCount}.");

    var docQueryPlan = new DocumentSearchQuery("重点实验室", null);
    var terms = SearchText.Terms(docQueryPlan.Text);
    var fnMatches = new List<(IndexedFile File, string Name, int Tier, int Length)>();
    var folderMatches = new List<(IndexedFile File, int Tier, int DirLength)>();
    psi.QueryFilenamesAndFolders(headers, isFullScope: true, terms, SearchText.Normalize(docQueryPlan.Text), docQueryPlan, fnMatches, folderMatches, CancellationToken.None);
    var indexedDirs = psi.QueryFolders(headers, isFullScope: true, terms, SearchText.Normalize(docQueryPlan.Text), docQueryPlan, null, null, CancellationToken.None);

    Check(fnMatches.Count == 1000 && fnMatches.All(m => m.File.Path.Contains("重点实验室方案", StringComparison.Ordinal)),
        $"Unexpected filename match count {fnMatches.Count} across parallel partitions.");
    Check(folderMatches.Count == 1000, $"Expected 1000 CJK folder file matches, got {folderMatches.Count}.");
    Check(indexedDirs.Any(d => d.Dir.EndsWith("重点实验室", StringComparison.Ordinal)) && indexedDirs.Count >= 1001,
        $"Expected parent and 1000 nested matching dirs, got {indexedDirs.Count}.");

    var scopedPdf = psi.FilterScope(headers, allAuthorized: true, "pdf", @"D:\Corpus\临床研究");
    Check(scopedPdf.Count == 1000 && scopedPdf.Values.All(f => f.Kind == "pdf"),
        $"FilterScope parity failed: count={scopedPdf.Count}.");

    // Verify WarmSearchCachesIfReadyAsync populates headerCache without creating .vecbin when absent
    var warmDb = Db("p1_warmup_headers_only");
    await using var warmRepo = new SqliteIndexRepository(warmDb);
    await warmRepo.InitializeAsync();
    await warmRepo.UpsertFileAsync(SampleFile(Path.Combine(root, "重点实验室_warmup.txt"), "plain keyword content without vector"));
    Check(await warmRepo.WarmSearchCachesIfReadyAsync(), "WarmSearchCachesIfReadyAsync should succeed for keyword-only corpus.");
    Check(!File.Exists(warmDb + ".vecbin"), "WarmSearchCachesIfReadyAsync must never synthesize a new .vecbin.");
});

await Test("P0-REFRESH-VECBIN-EVICTS-ACTIVE-MMAP-AND-NEVER-LIES", async () =>
{
    var dbPath = Db("p0_refresh_vecbin_evicts_mmap");
    var vbPath = dbPath + ".vecbin";
    var deltaPath = vbPath + ".delta";
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(SampleFile("C:/p0vec/doc_0.txt", "alpha base document", Unit(0)));
    await repo.UpsertFileAsync(SampleFile("C:/p0vec/doc_1.txt", "beta base document", Unit(1)));

    Check(await repo.RefreshVecBinAsync(forceStreaming: false), "Initial RefreshVecBinAsync must succeed.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var hdr1) && hdr1.Count == 2,
        $"Expected initial .vecbin Count=2, got {hdr1.Count}.");

    // Append a backfilled vector via .vecbin.delta so WarmSearchCachesIfReadyAsync pins an active mmap handle on .vecbin.
    await repo.UpsertFileAsync(new(0, "C:/p0vec/doc_2.txt", "doc", 10, 1, "partial",
        WinSight.Infrastructure.Extraction.FilePolicy.DeferredBackfillOnlyDetail, null,
        [new("chunk", "none", 1, null, "gamma backfilled document", null)]));
    var pending = await repo.ReadPendingEmbeddingSegmentsAsync(10, 0, CancellationToken.None);
    Check(pending.Count == 1, "Expected 1 pending segment for delta append.");
    Check(await repo.SaveBackfilledVectorsAsync([new(pending[0].Id, pending[0].FileId, Unit(2))], CancellationToken.None) == 1,
        "Expected SaveBackfilledVectorsAsync to append 1 vector.");
    Check(File.Exists(deltaPath), "Expected .vecbin.delta to exist before warmup.");

    Check(await repo.WarmSearchCachesIfReadyAsync(), "WarmSearchCachesIfReadyAsync must pin active mmap handle in vectorCache.");

    // P0-1: RefreshVecBinAsync(forceStreaming: true) must evict the in-process active mmap handle,
    // swap .vecbin cleanly, clear .vecbin.delta, and return true with updated header count.
    Check(await repo.RefreshVecBinAsync(forceStreaming: true),
        "RefreshVecBinAsync(forceStreaming: true) must evict active in-process mmap handle and succeed.");
    Check(!File.Exists(deltaPath), "RefreshVecBinAsync must remove stale .vecbin.delta after swapping.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var hdr2) && hdr2.Count == 3 && hdr2.Fingerprint != hdr1.Fingerprint,
        $"Expected refreshed .vecbin Count=3 and updated fingerprint, got Count={hdr2.Count}.");

    using (var snap = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 5, CancellationToken.None))
    {
        Check(snap.Vectors is not null && snap.Vectors.HasMmapBacking && snap.Vectors.Count == 3,
            $"Expected post-refresh snapshot with HasMmapBacking=true and Count=3, got Count={snap.Vectors?.Count}.");
    }

    // Add one more vector so vec_epoch advances and .vecbin becomes stale; keep vectorCache warm again,
    // then hold an external OS mmap lock on .vecbin to verify failure returns false cleanly with zero temp residue.
    await repo.UpsertFileAsync(SampleFile("C:/p0vec/doc_3.txt", "delta locked document", Unit(3)));
    var dir = Path.GetDirectoryName(vbPath)!;
    using (var extFs = new FileStream(vbPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
    using (var extMmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
        extFs, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
    using (var extView = extMmf.CreateViewAccessor(0, 64, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read))
    {
        _ = extView.ReadByte(0);
        bool lockedResult = await repo.RefreshVecBinAsync(forceStreaming: true);
        Check(!lockedResult, "RefreshVecBinAsync must return false (never lie true) when an external mmap handle locks .vecbin.");
    }

    Check(!Directory.EnumerateFiles(dir, "*.tmp.*").Any(),
        "Failed RefreshVecBinAsync must clean up all .tmp.* staging files.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var hdrLocked) && hdrLocked.Count == 3,
        "External lock failure must preserve intact prior .vecbin.");

    // Once external lock is released, RefreshVecBinAsync succeeds and advances Count to 4.
    Check(await repo.RefreshVecBinAsync(forceStreaming: true),
        "RefreshVecBinAsync must recover and swap once external mmap lock is released.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var hdr3) && hdr3.Count == 4,
        $"Expected Count=4 after lock release, got Count={hdr3.Count}.");
});

await Test("P1A-FILE-UPSERT-DELETE-APPENDS-VECBIN-DELTA", async () =>
{
    var dbPath = Db("p1a_auto_delta");
    var vbPath = dbPath + ".vecbin";
    var deltaPath = vbPath + ".delta";
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");

    await repo.UpsertFileAsync(SampleFile("C:/p1a/doc_keep.txt", "keep document", Unit(0)));
    await repo.UpsertFileAsync(SampleFile("C:/p1a/doc_replace.txt", "old replace document", Unit(1)));
    await repo.UpsertFileAsync(SampleFile("C:/p1a/doc_delete.txt", "delete document", Unit(2)));
    await repo.UpsertFileAsync(SampleFile("C:/p1a/doc_dup.txt", "ack delete document", Unit(3)));

    Check(await repo.RefreshVecBinAsync(), "Initial RefreshVecBinAsync failed.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var baseHdr) && baseHdr.Count == 4,
        $"Expected base .vecbin Count=4, got {baseHdr.Count}.");
    Check(!File.Exists(deltaPath), ".vecbin.delta should not exist right after RefreshVecBinAsync.");

    // 1. New file upsert appends to .vecbin.delta without rewriting base .vecbin.
    await repo.UpsertFileAsync(SampleFile("C:/p1a/doc_new.txt", "brand new document", Unit(4)));
    Check(File.Exists(deltaPath), "UpsertFileAsync must auto-append .vecbin.delta.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var hdrStill4) && hdrStill4.Count == 4,
        "UpsertFileAsync must preserve base .vecbin instead of rewriting it.");
    Check(CompactVectorIndex.TryInspectVecBinChain(vbPath, "synthetic-profile-v1", out _, out var fp1, out int ops1)
        && fp1.Contains(":5:", StringComparison.Ordinal) && ops1 == 1,
        $"Expected delta chain count=5, ops=1, got fp={fp1}, ops={ops1}.");

    // 2. Overwriting existing file replaces old vector via deletedFileIds + upsert in .vecbin.delta.
    await repo.UpsertFileAsync(SampleFile("C:/p1a/doc_replace.txt", "updated replacement content", Unit(5)));
    Check(CompactVectorIndex.TryInspectVecBinChain(vbPath, "synthetic-profile-v1", out _, out var fp2, out int ops2)
        && fp2.Contains(":5:", StringComparison.Ordinal) && ops2 == 3,
        $"Replacing file must keep net count=5 and ops=3 (1 delete + 1 upsert on top of initial 1), got fp={fp2}, ops={ops2}.");

    // 3. DeleteFileAsync removes old file's vectors from delta chain.
    await repo.DeleteFileAsync("C:/p1a/doc_delete.txt");
    Check(CompactVectorIndex.TryInspectVecBinChain(vbPath, "synthetic-profile-v1", out _, out var fp3, out _)
        && fp3.Contains(":4:", StringComparison.Ordinal),
        $"Deleting file must drop net count to 4, got fp={fp3}.");

    // 4. AckTaskWithUpsertAsync & AckTaskWithDeleteAsync keep .vecbin.delta synchronized.
    await repo.EnqueueIndexTaskAsync(new IndexTask("C:/p1a/doc_ack.txt", "C:/p1a", false, "doc", null, "Pending", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
    await repo.EnqueueIndexTaskAsync(new IndexTask("C:/p1a/doc_dup.txt", "C:/p1a", false, "doc", null, "Pending", 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
    await repo.AckTaskWithUpsertAsync(SampleFile("C:/p1a/doc_ack.txt", "ack upserted doc", Unit(6)), "C:/p1a/doc_ack.txt");
    await repo.AckTaskWithDeleteAsync("C:/p1a/doc_dup.txt", "C:/p1a/doc_dup.txt");
    Check(!repo.NeedsVecBinDeltaCompaction(), "Tiny delta must not trigger default 24 MiB / 32k ops compaction.");
    Check(repo.NeedsVecBinDeltaCompaction(maxDeltaBytes: 1L, maxDeltaOps: 1), "Small threshold override must report NeedsVecBinDeltaCompaction=true.");

    // Cold ReadOnly repository must mmap base .vecbin + replay .vecbin.delta accurately with zero SQLite rebuild!
    await using (var ro = new SqliteIndexRepository(dbPath, readOnly: true))
    {
        await ro.InitializeAsync();
        using var snap = await ro.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 10, CancellationToken.None);
        Check(snap.Vectors is not null && snap.Vectors.HasMmapBacking, "Cold ReadOnly repo must mmap base .vecbin + .vecbin.delta.");

        var svc = new SearchService(ro, new FakeEmbedding { Vector = Unit(5) });
        var repHits = await svc.SearchAsync(new SearchRequest("replacement", Mode: SearchMode.Semantic, Limit: 5));
        Check(repHits.Hits.Count >= 1 && repHits.Hits[0].Path == "C:/p1a/doc_replace.txt",
            $"Expected doc_replace.txt ranked #1 for Unit(5), got {(repHits.Hits.Count > 0 ? repHits.Hits[0].Path : "none")}.");

        var delSvc = new SearchService(ro, new FakeEmbedding { Vector = Unit(2) });
        var delHits = await delSvc.SearchAsync(new SearchRequest("deleted", Mode: SearchMode.Semantic, Limit: 5));
        Check(!delHits.Hits.Any(h => h.Path == "C:/p1a/doc_delete.txt" || h.Path == "C:/p1a/doc_dup.txt"),
            "Deleted files must not appear in semantic hits loaded from .vecbin + .vecbin.delta.");

        var ackSvc = new SearchService(ro, new FakeEmbedding { Vector = Unit(6) });
        var ackHits = await ackSvc.SearchAsync(new SearchRequest("ack", Mode: SearchMode.Semantic, Limit: 5));
        Check(ackHits.Hits.Count >= 1 && ackHits.Hits[0].Path == "C:/p1a/doc_ack.txt",
            $"Expected doc_ack.txt ranked #1 for Unit(6), got {(ackHits.Hits.Count > 0 ? ackHits.Hits[0].Path : "none")}.");
    }
});

await Test("P1B-VECBIN-V4-COMPACT-IVF-AND-CSR-FILE-INDEX", async () =>
{
    var dbPath = Db("p1b_vecbin_v4");
    var vbPath = dbPath + ".vecbin";
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");

    await repo.UpsertFileAsync(new(0, "C:/p1b/scopeA/f1.txt", "doc", 10, 1, "done", null, null,
        [new("chunk", "text", 1, 1, "scopeA first seg", Unit(0)), new("chunk", "text", 2, 2, "scopeA second seg", Unit(1))]));
    await repo.UpsertFileAsync(new(0, "C:/p1b/scopeA/f2.txt", "doc", 10, 2, "done", null, null,
        [new("chunk", "text", 1, 1, "scopeA second doc", Unit(2))]));
    await repo.UpsertFileAsync(new(0, "C:/p1b/scopeB/f3.txt", "doc", 10, 3, "done", null, null,
        [new("chunk", "text", 1, 1, "scopeB outside scope", Unit(0))]));

    // 1. Streaming writer v4 + cold CSR file index verification
    Check(await repo.RefreshVecBinAsync(forceStreaming: true, forceV4: true), "Streaming RefreshVecBinAsync(forceV4: true) must succeed.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var v4StreamHdr)
        && v4StreamHdr.Version == CompactVectorIndex.VecBinVersionV4 && v4StreamHdr.Count == 4,
        $"Expected v4 header with Count=4, got ver={v4StreamHdr.Version}, count={v4StreamHdr.Count}.");

    await using (var ro = new SqliteIndexRepository(dbPath, readOnly: true))
    {
        await ro.InitializeAsync();
        using var snap = await ro.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 10, CancellationToken.None);
        Check(snap.Vectors is not null && snap.Vectors.HasMmapBacking && snap.Vectors.HasMmapFileIndex,
            "v4 .vecbin must load with HasMmapBacking=true and HasMmapFileIndex=true.");
        var f1 = await ro.GetFileAsync("C:/p1b/scopeA/f1.txt");
        Check(f1 is not null && snap.Vectors!.GetMmapFileSlots(f1.Id).Length == 2,
            $"Expected 2 CSR slots for f1.txt, got {snap.Vectors?.GetMmapFileSlots(f1?.Id ?? -1).Length}.");
        Check(snap.Vectors!.GetMmapFileSlots(999999999L).Length == 0, "Unknown fileId must return empty CSR span.");

        var svc = new SearchService(ro, new FakeEmbedding { Vector = Unit(0) });
        var scoped = await svc.SearchAsync(new SearchRequest("topic", Root: "C:/p1b/scopeA", Mode: SearchMode.Semantic, Limit: 5));
        Check(scoped.Hits.Count >= 1 && scoped.Hits[0].Path == "C:/p1b/scopeA/f1.txt" && scoped.Hits.All(h => h.Path.StartsWith("C:/p1b/scopeA", StringComparison.OrdinalIgnoreCase)),
            $"CSR-backed filtered scan must return scopeA hits only and rank f1.txt #1, got {(scoped.Hits.Count > 0 ? scoped.Hits[0].Path : "none")}.");
    }

    // 2. Non-streaming (TryStageVecBin) v4 path + compact IVF omission of redundant binaryOffset + zero scratch leak
    var ivfPath = Path.Combine(Path.GetDirectoryName(vbPath)!, "p1b_compact_ivf.vecbin");
    var fMap = new Dictionary<long, IndexedFile>();
    var compactIdx = new CompactVectorIndex(fMap);
    byte ch = compactIdx.InternChannel("text");
    for (int i = 0; i < 256; i++)
    {
        long fid = 1000L + (i / 2);
        if (!fMap.ContainsKey(fid))
        {
            var header = new IndexedFile(fid, $"C:/p1b_ivf/doc_{fid}.txt", "doc", 10, 1, "done", null, null, []);
            fMap[fid] = header;
            compactIdx.UpsertHeader(header);
        }
        var q = new sbyte[CompactVectorIndex.Dimension];
        q[i % 16] = 127;
        compactIdx.Add(2000L + i, fid, (ulong)i, ch, q, 1f / 127f);
    }
    Check(CompactVectorIndex.TrySaveVecBin(ivfPath, compactIdx, "int8:1:256:2255:543872", "synthetic-profile-v1", storedDim: CompactVectorIndex.MrlDimension, forceV4: true, ivfThreshold: 128),
        "v4 compact IVF TrySaveVecBin must succeed.");
    using (var fs = new FileStream(ivfPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    using (var br = new BinaryReader(fs))
    {
        _ = br.ReadUInt32();
        int ver = br.ReadInt32();
        int dim = br.ReadInt32();
        int cnt = br.ReadInt32();
        int chCnt = br.ReadInt32();
        _ = br.ReadInt64(); // metaOffset
        _ = br.ReadInt64(); // vectorsOffset
        int plen = br.ReadInt32(); _ = br.ReadBytes(plen);
        int flen = br.ReadInt32(); _ = br.ReadBytes(flen);
        for (int c = 0; c < chCnt; c++) { int cl = br.ReadInt32(); _ = br.ReadBytes(cl); }
        long binOff = br.ReadInt64();
        long ivfOff = br.ReadInt64();
        int ivfClusters = br.ReadInt32();
        long fiOff = br.ReadInt64();
        int fiCnt = br.ReadInt32();
        Check(ver == CompactVectorIndex.VecBinVersionV4 && dim == CompactVectorIndex.MrlDimension && cnt == 256
            && binOff == 0 && ivfOff > 0 && ivfClusters >= 8 && fiOff > ivfOff && fiCnt == 128,
            $"v4 compact IVF header invariant failed: ver={ver}, dim={dim}, cnt={cnt}, binOff={binOff}, ivfClusters={ivfClusters}, fiCnt={fiCnt}.");
    }
    Check(CompactVectorIndex.TryLoadVecBin(ivfPath, fMap, "int8:1:256:2255:543872", "synthetic-profile-v1", out var loadedIvf)
        && loadedIvf is not null && loadedIvf.HasIvf && loadedIvf.HasBinaryBacking && loadedIvf.HasMmapFileIndex,
        "v4 compact IVF file must load with HasIvf=true, HasBinaryBacking=true, and HasMmapFileIndex=true.");
    var ivfHits = SearchService.SemanticCompact(loadedIvf!, fMap, Unit(0), 5, CancellationToken.None);
    Check(ivfHits.Count > 0 && ivfHits[0].Winners.Count > 0 && loadedIvf!.GetMmapFileSlots(ivfHits[0].Winners[0].FileId).Length == 2,
        "v4 compact IVF SemanticCompact must recall hits using ivfClusterBinOffset without binaryOffset.");
    loadedIvf?.ReleaseMmap();

    // Streaming writer compact IVF path + binscratch cleanup check
    var streamIvfPath = Path.Combine(Path.GetDirectoryName(vbPath)!, "p1b_stream_ivf.vecbin");
    Check(CompactVectorIndex.StreamingVecBinWriter.TryCreate(streamIvfPath, 256, CompactVectorIndex.Dimension, "int8:1:256:2255:543872", "synthetic-profile-v1", out var sw, forceV4: true, ivfThreshold: 128) && sw is not null,
        "StreamingVecBinWriter.TryCreate(v4+IVF) failed.");
    using (sw!)
    {
        var writer = sw!;
        byte sCh = writer.InternChannel("text");
        var q = new sbyte[CompactVectorIndex.Dimension];
        for (int i = 0; i < 256; i++)
        {
            Array.Clear(q);
            q[i % 16] = 127;
            writer.Add(2000L + i, 1000L + (i / 2), (ulong)i, sCh, q, 1f / 127f);
        }
        Check(writer.TryFinalizeAndCommit(CancellationToken.None), "StreamingVecBinWriter v4+IVF commit failed.");
    }
    Check(!Directory.EnumerateFiles(Path.GetDirectoryName(streamIvfPath)!, "*.binscratch").Any(),
        "StreamingVecBinWriter must delete temporary .binscratch files after commit.");
    Check(CompactVectorIndex.TryLoadVecBin(streamIvfPath, fMap, "int8:1:256:2255:543872", "synthetic-profile-v1", out var loadedStreamIvf)
        && loadedStreamIvf is not null && loadedStreamIvf.HasIvf && loadedStreamIvf.HasBinaryBacking && loadedStreamIvf.HasMmapFileIndex,
        "Streaming v4 compact IVF file must load cleanly.");
    var streamIvfHits = SearchService.SemanticCompact(loadedStreamIvf!, fMap, Unit(0), 5, CancellationToken.None);
    Check(streamIvfHits.Count > 0 && streamIvfHits[0].Winners.Count > 0 && loadedStreamIvf!.GetMmapFileSlots(streamIvfHits[0].Winners[0].FileId).Length == 2,
        "Streaming v4 compact IVF SemanticCompact must recall hits accurately.");
    loadedStreamIvf?.ReleaseMmap();

    // 3. Delta overlay (CSR tombstone + new file) on top of v4 base .vecbin
    await repo.DeleteFileAsync("C:/p1b/scopeA/f2.txt");
    await repo.UpsertFileAsync(SampleFile("C:/p1b/scopeA/f4.txt", "scopeA added after v4", Unit(7)));
    await using (var roDelta = new SqliteIndexRepository(dbPath, readOnly: true))
    {
        await roDelta.InitializeAsync();
        var svc7 = new SearchService(roDelta, new FakeEmbedding { Vector = Unit(7) });
        var hits = await svc7.SearchAsync(new SearchRequest("added", Root: "C:/p1b/scopeA", Mode: SearchMode.Semantic, Limit: 5));
        Check(hits.Hits.Count >= 1 && hits.Hits[0].Path == "C:/p1b/scopeA/f4.txt" && !hits.Hits.Any(h => h.Path == "C:/p1b/scopeA/f2.txt"),
            $"v4+delta scoped search must rank f4.txt #1 and exclude deleted f2.txt, got {(hits.Hits.Count > 0 ? hits.Hits[0].Path : "none")}.");
    }
});

await Test("P1-VECBIN-IDLE-MAINTENANCE-AND-ORPHAN-SWEEP", async () =>
{
    var dbPath = Db("p1_idle_maint_sweep");
    var vbPath = dbPath + ".vecbin";
    var dir = Path.GetDirectoryName(dbPath)!;

    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");

    Check(await repo.InspectVecBinIdleMaintenanceAsync() == VecBinIdleMaintenanceReason.None,
        "Empty DB must return VecBinIdleMaintenanceReason.None.");

    await repo.UpsertFileAsync(SampleFile("C:/p1m/a.txt", "first idle maint doc", Unit(0)));
    await repo.UpsertFileAsync(SampleFile("C:/p1m/b.txt", "second idle maint doc", Unit(1)));
    Check(await repo.InspectVecBinIdleMaintenanceAsync() == VecBinIdleMaintenanceReason.StaleOrMissing,
        "DB with vectors and missing .vecbin must return StaleOrMissing.");

    Check(await repo.RefreshVecBinAsync(), "Initial RefreshVecBinAsync failed.");
    Check(await repo.InspectVecBinIdleMaintenanceAsync() == VecBinIdleMaintenanceReason.None,
        "Synced DB + .vecbin must return None.");

    // Epoch bump + deleting .delta triggers StaleOrMissing.
    await repo.UpsertFileAsync(SampleFile("C:/p1m/b.txt", "updated second idle maint doc", Unit(2)));
    Check(await repo.InspectVecBinIdleMaintenanceAsync(maxDeltaBytes: 1L, maxDeltaOps: 1) == VecBinIdleMaintenanceReason.DeltaCompaction,
        "Small threshold override with live delta must return DeltaCompaction.");
    if (File.Exists(vbPath + ".delta")) File.Delete(vbPath + ".delta");
    Check(await repo.InspectVecBinIdleMaintenanceAsync() == VecBinIdleMaintenanceReason.StaleOrMissing,
        "Stale .vecbin without delta must return StaleOrMissing.");

    Check(await repo.RefreshVecBinAsync(), "Recovery RefreshVecBinAsync failed.");
    Check(await repo.InspectVecBinIdleMaintenanceAsync() == VecBinIdleMaintenanceReason.None,
        "Recovered DB + .vecbin must return None.");

    File.Delete(vbPath);
    Check(await repo.InspectVecBinIdleMaintenanceAsync() == VecBinIdleMaintenanceReason.StaleOrMissing,
        "Deleted .vecbin with DB vectors must return StaleOrMissing.");
    Check(await repo.RefreshVecBinAsync(), "Rebuild RefreshVecBinAsync failed.");

    // SweepOrphanVecBinScratchFiles removes only stale (>minAge) *.vecbin.tmp.* files.
    string staleTmp = vbPath + ".tmp.old1";
    string staleScratch = staleTmp + ".binscratch";
    string freshTmp = vbPath + ".tmp.fresh1";
    await File.WriteAllTextAsync(staleTmp, "stale");
    await File.WriteAllTextAsync(staleScratch, "stale scratch");
    await File.WriteAllTextAsync(freshTmp, "fresh");
    DateTime staleUtc = DateTime.UtcNow.AddHours(-2);
    File.SetLastWriteTimeUtc(staleTmp, staleUtc);
    File.SetLastWriteTimeUtc(staleScratch, staleUtc);

    int swept = SqliteIndexRepository.SweepOrphanVecBinScratchFiles(dir, TimeSpan.FromHours(1));
    Check(swept == 2, $"Expected 2 stale scratch files deleted, got {swept}.");
    Check(!File.Exists(staleTmp) && !File.Exists(staleScratch), "Stale .vecbin.tmp.* files must be deleted.");
    Check(File.Exists(freshTmp) && File.Exists(vbPath), "Fresh staging file and active .vecbin must remain intact.");
});

await Test("CompactStorageAsync preserves .vecbin/vec_epoch on clean Int8 DB, restores temp_store, and reclaims via incremental_vacuum", async () =>
{
    var dbPath = Db("compact-incremental-preserve-vecbin");
    var vecBinPath = dbPath + ".vecbin";
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");
    var sbText = new System.Text.StringBuilder(36_000);
    var rng = new Random(20261216);
    const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    for (int t = 0; t < 3600; t++)
    {
        for (int c = 0; c < 9; c++) sbText.Append(alphabet[rng.Next(alphabet.Length)]);
        sbText.Append(' ');
    }
    string bigText = sbText.ToString();
    for (int i = 0; i < 40; i++)
        await repo.UpsertFileAsync(SampleFile($"C:/inc/doc_{i}.txt", $"doc{i} " + bigText, Unit(i % 8)));

    // First compact completes one-time legacy_compact_v1 pass.
    _ = await repo.CompactStorageAsync();

    using (var buildSnap = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 5, CancellationToken.None))
        Check(buildSnap.Vectors is { HasMmapBacking: true, Count: 40 }, "Expected warm .vecbin mmap with 40 vectors before clean compact.");

    var vecInfoBefore = new FileInfo(vecBinPath);
    DateTime vecMtimeBefore = vecInfoBefore.LastWriteTimeUtc;
    long vecLenBefore = vecInfoBefore.Length;
    string? epochBefore;
    string? legacyDone;
    using (var raw = Open(dbPath))
    {
        epochBefore = Scalar(raw, "SELECT value FROM meta WHERE key='vec_epoch'") as string;
        legacyDone = Scalar(raw, "SELECT value FROM meta WHERE key='legacy_compact_v1'") as string;
    }
    Check(legacyDone == "1", $"Expected legacy_compact_v1='1' after first compact, got '{legacyDone}'.");

    // Clean compact must preserve .vecbin, vec_epoch, warm mmap, and restore PRAGMA temp_store=MEMORY (2).
    _ = await repo.CompactStorageAsync();
    var vecInfoAfter = new FileInfo(vecBinPath);
    Check(vecInfoAfter.Exists && vecInfoAfter.LastWriteTimeUtc == vecMtimeBefore && vecInfoAfter.Length == vecLenBefore,
        "Clean CompactStorageAsync must not delete or rewrite .vecbin.");
    using (var raw = Open(dbPath))
    {
        string? epochAfter = Scalar(raw, "SELECT value FROM meta WHERE key='vec_epoch'") as string;
        Check(epochAfter == epochBefore, $"Clean CompactStorageAsync must not bump vec_epoch ({epochBefore} -> {epochAfter}).");
    }
    var writerConnField = typeof(SqliteIndexRepository).GetField("connection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    if (writerConnField?.GetValue(repo) is SqliteConnection writerConn)
    {
        long tempStore = Convert.ToInt64(Scalar(writerConn, "PRAGMA temp_store"));
        Check(tempStore == 2, $"Expected writer PRAGMA temp_store restored to MEMORY (2), got {tempStore}.");
    }
    using (var snapAfterClean = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 5, CancellationToken.None))
        Check(snapAfterClean.Vectors is { HasMmapBacking: true, Count: 40 }, "Clean compact must keep warm .vecbin mmap usable.");

    // Delete 35 of 40 large files, then run CompactStorageAsync again (uses chunked incremental_vacuum, keeping .vecbin + .delta).
    long peakSize = new FileInfo(dbPath).Length;
    Check(peakSize > 1_000_000, $"Expected >1MB peak DB before delete, got {peakSize}.");
    for (int i = 0; i < 35; i++)
        await repo.DeleteFileAsync($"C:/inc/doc_{i}.txt");

    int reclaimed = await repo.CompactStorageAsync();
    long sizeAfter = new FileInfo(dbPath).Length;
    Check(reclaimed > 0 && sizeAfter < peakSize / 2,
        $"Expected incremental_vacuum inside CompactStorageAsync to shrink DB below 50% of {peakSize} B, got {sizeAfter} B (reclaimed={reclaimed}).");
    Check(File.Exists(vecBinPath) && File.Exists(vecBinPath + ".delta"),
        "Incremental compact after deletes must preserve .vecbin + .vecbin.delta chain.");
    using (var snapAfterDelete = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 5, CancellationToken.None))
        Check(snapAfterDelete.Headers.Count == 5
              && snapAfterDelete.Vectors is { HasMmapBacking: true }
              && snapAfterDelete.Vectors.Count - snapAfterDelete.Vectors.Tombstones == 5,
            $"Expected 5 live headers and 5 active mmap vectors after incremental compact, got headers={snapAfterDelete.Headers.Count}, active={(snapAfterDelete.Vectors is { } v ? v.Count - v.Tombstones : -1)}.");
});

await Test("GetSegmentVectorCountsAsync covering-index fastpath & data_version cache exact parity", async () =>
{
    var dbPath = Db("segment-vector-counts-parity");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.UpsertFileAsync(new(0, "C:/cnt/doc1.txt", "doc", 100, 1, "done", null, null,
    [
        new("chunk", "text", 1, null, "embedded chunk", Unit(0)),
        new("chunk", "none", 2, null, "pending chunk", null),
        new("page", "image", 3, null, "", Unit(1)),
        new("page", "image", 4, null, "   ", Unit(2)),
        new("page", "image", 5, null, null, Unit(3))
    ]));

    var c1 = await repo.GetSegmentVectorCountsAsync();
    Check(c1.TotalSegments == 2 && c1.EmbeddedSegments == 1,
        $"Expected TotalSegments=2 EmbeddedSegments=1, got Total={c1.TotalSegments} Embedded={c1.EmbeddedSegments}.");
    var c2 = await repo.GetSegmentVectorCountsAsync();
    Check(c2 == c1, $"Expected cached GetSegmentVectorCountsAsync parity ({c1}), got {c2}.");

    await repo.UpsertFileAsync(new(0, "C:/cnt/doc2.txt", "doc", 100, 2, "done", null, null,
    [
        new("chunk", "text", 1, null, "second embedded chunk", Unit(4))
    ]));
    var c3 = await repo.GetSegmentVectorCountsAsync();
    Check(c3.TotalSegments == 3 && c3.EmbeddedSegments == 2,
        $"Expected TotalSegments=3 EmbeddedSegments=2 after upsert, got Total={c3.TotalSegments} Embedded={c3.EmbeddedSegments}.");
});

await Test("STAGEA-IVF-MRL-CALIBRATION-AND-LEXICAL-REUSE verifies MRL IVF, calibration cache, and lexical cache invalidation", async () =>
{
    var dbPath = Db("stagea_lexical_reuse");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");

    await repo.UpsertFileAsync(new(0, "C:/stagea/alpha_budget.txt", "doc", 100, 1, "done", null, null,
        [new("chunk", "text", 1, null, "hospital budget allocation report 2026", Unit(0))]));
    for (int i = 1; i <= 12; i++)
    {
        await repo.UpsertFileAsync(new(0, $"C:/stagea/filler_{i}.txt", "doc", 100, 1 + i, "done", null, null,
            [new("chunk", "text", 1, null, $"unrelated background document {i}", Unit((i % 20) + 1))]));
    }
    Check(await repo.RefreshVecBinAsync(forceStreaming: false, forceV4: true), "StageA RefreshVecBinAsync must succeed.");

    var svc = new SearchService(repo, new FakeEmbedding { Vector = Unit(0) });
    var p1 = await svc.SearchAsync(new SearchRequest("budget allocation", Limit: 10, Mode: SearchMode.Keyword));
    Check(p1.Hits.Count >= 1 && p1.Hits[0].Path == "C:/stagea/alpha_budget.txt", "Phase 1 keyword hit missing.");

    var p2 = await svc.SearchAsync(new SearchRequest("budget allocation", Limit: 10, Mode: SearchMode.Hybrid));
    Check(p2.Hits.Count >= 1 && p2.Hits[0].Path == "C:/stagea/alpha_budget.txt" && p2.SemanticAvailable, "Phase 2 hybrid reuse hit missing.");

    // Verify LexicalChannelCache invalidates immediately on subsequent index upsert.
    await repo.UpsertFileAsync(new(0, "C:/stagea/beta_budget.txt", "doc", 100, 99, "done", null, null,
        [new("chunk", "text", 1, null, "hospital budget allocation addendum", Unit(2))]));
    var p3 = await svc.SearchAsync(new SearchRequest("budget allocation", Limit: 10, Mode: SearchMode.Hybrid));
    Check(p3.Hits.Any(h => h.Path == "C:/stagea/beta_budget.txt"), "LexicalChannelCache failed to invalidate after upsert.");

    // Verify CalibrationSampleCache on mmap store.
    using (var snap = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 10, CancellationToken.None))
    {
        var cal1 = snap.Vectors?.MmapStore?.GetOrBuildCalibrationSamples();
        var cal2 = snap.Vectors?.MmapStore?.GetOrBuildCalibrationSamples();
        Check(cal1 is not null && cal1.Count > 0 && ReferenceEquals(cal1, cal2), "CalibrationSampleCache should build once and return cached instance.");
    }
    SearchText.ClearCaches();
});

await Test("STAGEB-BROTLI-CODEC-COMPACT-AND-CSR-PATHINDEX compresses text/anchors losslessly and exercises CSR PathSearchIndex", async () =>
{
    // 1. StorageTextCodec round-trip & threshold behavior
    var shortTxt = "短文本不需要压缩";
    Check(StorageTextCodec.EncodeForSqlite(shortTxt) is string s && s == shortTxt, "Short text should stay uncompressed string.");

    var longCjk = string.Concat(Enumerable.Repeat("北京市医疗数字化转型与集成平台建设招标采购文件第12条，预算金额128.50万元。", 12));
    var encCjk = StorageTextCodec.EncodeForSqlite(longCjk);
    Check(encCjk is byte[] cjkBlob && cjkBlob.Length < System.Text.Encoding.UTF8.GetByteCount(longCjk) * 0.6,
        $"Expected long CJK prose to compress cleanly (<60%), got {encCjk.GetType().Name}.");
    Check(StorageTextCodec.Decode(encCjk) == longCjk, "Decoded CJK prose mismatch.");

    // 2. End-to-end SQLite write/read/UDF/hydration + CompactStorageAsync retroactive compression
    var dbPath = Db("stageb_brotli");
    await using (var repo = new SqliteIndexRepository(dbPath))
    {
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
        await repo.SetMetaAsync("vector_encoding", "int8");

        var anchor = new SourceAnchor(new SourceLocation("sheet", null, null, "预算汇总", "B2:D18", null), "body",
            [new SearchField("project", "PRJ-2026-999"), new SearchField("amount", "1285000")]);
        var segs = new List<IndexSegment>();
        for (int idx = 0; idx < 6; idx++)
            segs.Add(new IndexSegment("chunk", "text", idx + 1, idx + 1, longCjk + $" 分段{idx} PRJ-2026-999", idx == 0 ? Unit(0) : null, Source: anchor with { Location = new SourceLocation("sheet", null, null, $"Sheet{idx}", $"A1:E{10 + idx}", null) }));

        await repo.UpsertFileAsync(new(0, "C:/stageb/2026/招标预算方案.xlsx", "doc", 4096, 100, "done", null, null, segs));
        Check(await repo.RefreshVecBinAsync(forceStreaming: false, forceV4: true), "StageB vecbin build failed.");
    }

    using (var rawDb = Open(dbPath))
    {
        var exType = Scalar(rawDb, "SELECT typeof(excerpt) FROM segments WHERE kind='chunk' LIMIT 1") as string;
        var faType = Scalar(rawDb, "SELECT typeof(anchors_json) FROM file_anchors LIMIT 1") as string;
        Check(exType == "blob" && faType == "blob", $"Expected Brotli BLOB storage for excerpt & anchors_json, got excerpt={exType}, anchors={faType}.");

        // Inject a legacy plain-text row and verify CompactStorageAsync compresses it without touching vec_epoch.
        var expectedPlain = longCjk + " 分段0 PRJ-2026-999";
        Sql(rawDb, $"UPDATE segments SET excerpt = '{expectedPlain.Replace("'", "''")}' WHERE kind='chunk'");
        Sql(rawDb, "DELETE FROM meta WHERE key='brotli_compact_v1'");
    }

    string? epochBefore;
    await using (var repo = new SqliteIndexRepository(dbPath))
    {
        await repo.InitializeAsync();
        epochBefore = await repo.GetMetaAsync("vec_epoch");
        await repo.CompactStorageAsync();
        var epochAfter = await repo.GetMetaAsync("vec_epoch");
        Check(epochAfter == epochBefore, $"Brotli compaction must preserve vec_epoch (before={epochBefore}, after={epochAfter}).");

        var loaded = await repo.GetFileAsync("C:/stageb/2026/招标预算方案.xlsx");
        var expectedSeg0 = longCjk + " 分段0 PRJ-2026-999";
        var chunkSeg = loaded?.Segments.FirstOrDefault(s => s.Kind == "chunk");
        Check(chunkSeg is not null && chunkSeg.Excerpt == expectedSeg0, $"GetFileAsync decoded excerpt mismatch (got len={chunkSeg?.Excerpt?.Length ?? -1}).");

        var svc = new SearchService(repo, new FakeEmbedding { Vector = Unit(0) });
        var hitRes = await svc.SearchAsync(new SearchRequest("PRJ-2026-999 sheet:Sheet0 数字化转型", Limit: 5, Mode: SearchMode.Hybrid));
        Check(hitRes.Hits.Count >= 1 && hitRes.Hits[0].Excerpt == expectedSeg0, "Hybrid search with sheet filter & literal mask over Brotli BLOB failed.");
    }

    using (var rawDb = Open(dbPath))
    {
        var exTypeAfter = Scalar(rawDb, "SELECT typeof(excerpt) FROM segments WHERE kind='chunk' LIMIT 1") as string;
        Check(exTypeAfter == "blob", $"Expected CompactStorageAsync to compress legacy plain-text excerpt to blob, got {exTypeAfter}.");
    }

    // 3. Parallel CSR PathSearchIndex (>2048 files) lookup & stem tier parity
    var largeHeaders = new Dictionary<long, IndexedFile>(2200);
    for (int i = 1; i <= 2200; i++)
    {
        string p = i == 777
            ? @"D:\临床信息科\2026招标\budget.xlsx"
            : i == 778
                ? @"D:\临床信息科\2026招标\budget_draft_long.xlsx"
                : $@"D:\归档\目录{i % 20}\文件_{i}.docx";
        largeHeaders[i] = new IndexedFile(i, p, "doc", 100, i, "done", null, null, []);
    }
    var csrPathIdx = PathSearchIndex.Build(largeHeaders);
    var fnMatches = new List<(IndexedFile File, string Name, int Tier, int Length)>();
    var dirMatches = new List<(IndexedFile File, int Tier, int DirLength)>();
    var plan = new DocumentSearchQuery("budget", null);
    csrPathIdx.QueryFilenamesAndFolders(largeHeaders, isFullScope: true, ["budget"], "budget", plan, fnMatches, dirMatches, CancellationToken.None);
    Check(fnMatches.Count == 2 && fnMatches[0].File.Id == 777 && fnMatches[0].Tier == 0,
        $"Expected CSR PathSearchIndex exact stem tier=0 for budget.xlsx (#777), got count={fnMatches.Count}, first={(fnMatches.Count > 0 ? fnMatches[0].File.Id : -1)}.");
});

await Test("STAGEC-INTENT-VERSION-FRECENCY-AND-RESCORER", async () =>
{
    // 1. QueryIntentClassifier (all 5 intents + weight ordering)
    var idProfile = QueryIntentClassifier.Classify("HIS-2026-041", null, SearchText.LexicalTerms("HIS-2026-041").Latin);
    Check(idProfile.Intent == QueryIntentKind.IdentifierCode && idProfile.KeywordWeight > idProfile.SemanticWeight,
        $"Expected IdentifierCode with KeywordWeight > SemanticWeight, got {idProfile.Intent}.");

    var pathProfile = QueryIntentClassifier.Classify("budget.xlsx", null, SearchText.LexicalTerms("budget.xlsx").Latin);
    Check(pathProfile.Intent == QueryIntentKind.PathOrFilename && pathProfile.FilenameWeight > pathProfile.SemanticWeight,
        $"Expected PathOrFilename for budget.xlsx, got {pathProfile.Intent}.");

    var folderFilterProfile = QueryIntentClassifier.Classify("财务", [new("folder", "2026")], ["财务"]);
    Check(folderFilterProfile.Intent == QueryIntentKind.PathOrFilename,
        $"Expected PathOrFilename for folder filter, got {folderFilterProfile.Intent}.");

    var nlQuery = "如何设计公立医院数据中台架构？";
    var nlLex = SearchText.LexicalTerms(nlQuery);
    var nlProfile = QueryIntentClassifier.Classify(nlQuery, null, nlLex.Latin.Concat(nlLex.Cjk).ToArray());
    Check(nlProfile.Intent == QueryIntentKind.NaturalLanguageQuestion && nlProfile.SemanticWeight > nlProfile.KeywordWeight,
        $"Expected NaturalLanguageQuestion with SemanticWeight > KeywordWeight, got {nlProfile.Intent}.");

    var shortLex = SearchText.LexicalTerms("医保");
    var shortProfile = QueryIntentClassifier.Classify("医保", null, shortLex.Latin.Concat(shortLex.Cjk).ToArray());
    Check(shortProfile.Intent == QueryIntentKind.ShortKeyword,
        $"Expected ShortKeyword for single token, got {shortProfile.Intent}.");

    var multiQuery = "卫宁 电子病历 招标";
    var multiLex = SearchText.LexicalTerms(multiQuery);
    var multiProfile = QueryIntentClassifier.Classify(multiQuery, null, multiLex.Latin.Concat(multiLex.Cjk).ToArray());
    Check(multiProfile.Intent == QueryIntentKind.MultiTermEntity,
        $"Expected MultiTermEntity for 3 entities, got {multiProfile.Intent}.");

    // 2. DocumentVersionGrouper (collapse drafts/copies, keep final #1, cross-dir & cross-ext distinct, explicit query guard, pure-date safety)
    var pureDateFam = DocumentVersionGrouper.ExtractFamily(@"D:\notes\2026-04-01.md");
    Check(pureDateFam.CanonicalStem == "2026-04-01" && !pureDateFam.HasVersionOrCopySuffix,
        $"Pure date stem should not be stripped away: {pureDateFam.CanonicalStem}");

    var famDir = @"D:\docs\project";
    var versionCandidates = new[]
    {
        (Id: 1L, Path: Path.Combine(famDir, "医院规划方案_v1.docx"), Score: 0.91, Mtime: 100.0),
        (Id: 2L, Path: Path.Combine(famDir, "医院规划方案_v2.docx"), Score: 0.90, Mtime: 200.0),
        (Id: 3L, Path: Path.Combine(famDir, "医院规划方案_终稿.docx"), Score: 0.895, Mtime: 300.0),
        (Id: 4L, Path: Path.Combine(famDir, "医院规划方案 - 副本.docx"), Score: 0.88, Mtime: 250.0),
        (Id: 5L, Path: Path.Combine(famDir, "医院规划方案_终稿.pdf"), Score: 0.85, Mtime: 300.0),
        (Id: 6L, Path: Path.Combine(@"D:\docs\archive", "医院规划方案_v1.docx"), Score: 0.84, Mtime: 100.0),
        (Id: 7L, Path: Path.Combine(famDir, "其他重要规范.docx"), Score: 0.83, Mtime: 150.0)
    };
    var folded = DocumentVersionGrouper.ApplyVersionFolding(
        versionCandidates, x => x.Id, x => x.Path, x => x.Score, x => x.Mtime, disableFolding: false);
    Check(folded.Count == versionCandidates.Length
        && folded[0].Id == 3L
        && folded[1].Id == 5L
        && folded[2].Id == 6L
        && folded[3].Id == 7L,
        $"Expected Final (#3) first followed by cross-ext (#5), cross-dir (#6), unrelated (#7), then drafts; got ids=[{string.Join(',', folded.Select(x => x.Id))}].");

    Check(DocumentVersionGrouper.ShouldDisableFolding("医院规划方案 v1", null),
        "Explicit version token in query should disable folding.");
    Check(DocumentVersionGrouper.ShouldDisableFolding("医院规划方案", [new("version", "2.0")]),
        "Explicit version filter should disable folding.");

    // 3. SearchFrecencyStore persistence, 14-day half-life decay, query hint affinity, bounded < 1.0
    var frecencyPath = Path.Combine(root, "frecency-test.json");
    var t0 = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    var frecency = new SearchFrecencyStore(frecencyPath);
    var favPath = Path.Combine(root, "docs", "年度预算终稿.docx");
    frecency.RecordInteractionAt(favPath, "预算审批", 1.5, t0);
    frecency.RecordInteractionAt(favPath, "预算审批", 1.5, t0);
    var frecencyReloaded = new SearchFrecencyStore(frecencyPath);
    double boostNow = frecencyReloaded.GetBoost(favPath, "预算审批", t0);
    double boostUnrelated = frecencyReloaded.GetBoost(favPath, "无关查询", t0);
    double boostAfter14Days = frecencyReloaded.GetBoost(favPath, "预算审批", t0.AddDays(14));
    Check(boostNow > 0 && boostNow < 1.0, $"Expected bounded frecency boost in (0, 1), got {boostNow}.");
    Check(boostNow > boostUnrelated, $"Query hint should raise boost ({boostNow} vs {boostUnrelated}).");
    Check(boostAfter14Days > 0 && boostAfter14Days < boostNow, $"Expected 14-day half-life decay ({boostAfter14Days} < {boostNow}).");

    // 4. End-to-end SearchService: Frecency tie-breaker + Mock/Throwing Reranker + Cross-instance LexicalChannelCaches
    await using var cRepo = new SqliteIndexRepository(Db("stagec"));
    await cRepo.InitializeAsync();
    var cDir = Path.Combine(root, "stagec-files");
    Directory.CreateDirectory(cDir);
    var pathA = Path.Combine(cDir, "医保接口规范A.txt");
    var pathB = Path.Combine(cDir, "医保接口规范B.txt");
    var pathBlocked = Path.Combine(root, "secret-other", "医保接口规范C.txt");
    await cRepo.UpsertFileAsync(new(0, pathA, "doc", 120, 1000, "done", null, null, [new("chunk", "text", null, null, "门诊医保结算接口规范说明")]));
    await cRepo.UpsertFileAsync(new(0, pathB, "doc", 120, 1000, "done", null, null, [new("chunk", "text", null, null, "门诊医保结算接口规范说明")]));
    await cRepo.UpsertFileAsync(new(0, pathBlocked, "doc", 120, 1000, "done", null, null, [new("chunk", "text", null, null, "门诊医保结算接口规范说明")]));

    var liveFrecency = new SearchFrecencyStore();
    liveFrecency.RecordInteraction(pathB, "医保结算", 2.0);
    liveFrecency.RecordInteraction(pathB, "医保结算", 2.0);
    Func<string, bool> allowMain = p => p.StartsWith(cDir, StringComparison.OrdinalIgnoreCase);
    Func<string, bool> allowAll = _ => true;

    var svc1 = new SearchService(cRepo, null, allowMain, liveFrecency);
    var resFrecency = await svc1.SearchAsync(new("医保结算", Limit: 10, Mode: SearchMode.Keyword));
    Check(resFrecency.Hits.Count == 2 && string.Equals(resFrecency.Hits[0].Path, pathB, StringComparison.OrdinalIgnoreCase),
        $"Expected frecency-boosted {pathB} to rank #1 on tie, got {resFrecency.Hits.FirstOrDefault()?.Path}.");

    // Cross-instance lexical channel reuse & separate authorizer isolation
    var svc2 = new SearchService(cRepo, null, allowMain, liveFrecency);
    var resReuse = await svc2.SearchAsync(new("医保结算", Limit: 10, Mode: SearchMode.Hybrid));
    Check(resReuse.Hits.Count == 2 && resReuse.Hits.All(h => allowMain(h.Path)),
        "Cross-instance LexicalChannelCaches must keep authorizer isolation intact.");

    var svcAll = new SearchService(cRepo, null, allowAll, liveFrecency);
    var resAll = await svcAll.SearchAsync(new("医保结算", Limit: 10, Mode: SearchMode.Hybrid));
    Check(resAll.Hits.Count == 3 && resAll.Hits.Any(h => string.Equals(h.Path, pathBlocked, StringComparison.OrdinalIgnoreCase)),
        $"Distinct authorizer must NOT reuse filtered lexical cache; expected 3 hits, got {resAll.Hits.Count}.");

    // Stage2Rescorer phrase & proximity check + custom/throwing reranker
    var tiedInputs = new[]
    {
        new Stage2Rescorer.RescoreInput(10L, Path.Combine(cDir, "doc1.txt"), "doc", "这里讨论医保以及很多不相关的财务与行政流程后最后才提到结算规则", "chunk", 100, 0.5, false, true),
        new Stage2Rescorer.RescoreInput(11L, Path.Combine(cDir, "doc2.txt"), "doc", "本节详细定义医保结算的实时对账标准", "chunk", 100, 0.5, false, true)
    };
    var rescoredHeuristic = await Stage2Rescorer.RescoreAsync(tiedInputs, "医保结算", ["医保", "结算"], multiProfile);
    Check(rescoredHeuristic[1] > rescoredHeuristic[0],
        $"Exact phrase/tight proximity should outscore distant tokens ({rescoredHeuristic[1]} vs {rescoredHeuristic[0]}).");

    var svcMockRerank = new SearchService(cRepo, null, allowMain, null, new PreferFileReranker(pathA));
    var rerankRes = await svcMockRerank.SearchAsync(new("医保结算", Limit: 10, Mode: SearchMode.Keyword));
    Check(rerankRes.Hits.Count == 2 && string.Equals(rerankRes.Hits[0].Path, pathA, StringComparison.OrdinalIgnoreCase),
        $"Expected custom ISearchReranker to promote {pathA}, got {rerankRes.Hits.FirstOrDefault()?.Path}.");

    var svcThrowingRerank = new SearchService(cRepo, null, allowMain, liveFrecency, new ThrowingReranker());
    var fallbackRes = await svcThrowingRerank.SearchAsync(new("医保结算", Limit: 10, Mode: SearchMode.Keyword));
    Check(fallbackRes.Hits.Count == 2 && string.Equals(fallbackRes.Hits[0].Path, pathB, StringComparison.OrdinalIgnoreCase),
        "Throwing ISearchReranker must fall back gracefully to Stage-2 heuristic ranking.");

    // P2-1: Stage2Rescorer skips cross-encoder reranker on PathOrFilename / IdentifierCode intents and applies it on NaturalLanguageQuestion
    var preferFirstReranker = new PreferFileReranker(Path.Combine(cDir, "doc1.txt"));
    var skippedPathScores = await Stage2Rescorer.RescoreAsync(tiedInputs, "doc2.txt", ["doc2"], pathProfile, null, preferFirstReranker);
    Check(skippedPathScores[1] >= skippedPathScores[0], "PathOrFilename intent must skip cross-encoder reranker.");
    var skippedIdScores = await Stage2Rescorer.RescoreAsync(tiedInputs, "HIS-2026-041", ["HIS-2026-041"], idProfile, null, preferFirstReranker);
    Check(skippedIdScores[0] <= skippedIdScores[1], "IdentifierCode intent must skip cross-encoder reranker.");
    var nlRerankedScores = await Stage2Rescorer.RescoreAsync(tiedInputs, "如何规范医保实时对账接口？", ["医保", "对账"], nlProfile, null, preferFirstReranker);
    Check(nlRerankedScores[0] > nlRerankedScores[1], "NaturalLanguageQuestion intent must invoke ISearchReranker.");
});

await Test("STAGED-VECBIN-V5-SQ4-SIMD-AND-ANN-RECALL", async () =>
{
    var rng = new Random(20261216);
    float[] MakeUnit()
    {
        var v = new float[CompactVectorIndex.Dimension];
        double sq = 0;
        for (int i = 0; i < v.Length; i++) { float x = (float)(rng.NextDouble() * 2 - 1); v[i] = x; sq += x * x; }
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }
    (sbyte[] Q, float Scale) Quant768(float[] src)
    {
        float maxAbs = src.Max(MathF.Abs);
        float scale = maxAbs / 127f;
        var q = new sbyte[CompactVectorIndex.Dimension];
        for (int d = 0; d < q.Length; d++) q[d] = (sbyte)Math.Clamp((int)MathF.Round(src[d] / scale), -127, 127);
        return (q, scale);
    }

    // 1. SIMD vs Scalar parity for 768d & 256d SQ4 dot products + cosine fidelity
    var query = MakeUnit();
    var q768 = new short[CompactVectorIndex.Dimension];
    CompactVectorIndex.QuantizeQuery(query, q768, out float q768Scale);
    var q256 = new short[CompactVectorIndex.MrlDimension];
    CompactVectorIndex.QuantizeQueryPrefix(query, CompactVectorIndex.MrlDimension, q256, out float q256Scale);

    double ScalarSq4(ReadOnlySpan<byte> packed, float vScale, ReadOnlySpan<short> qInt16, float qScale, int dim)
    {
        long acc = 0;
        for (int b = 0; b < dim; b += 32)
        {
            int pBase = b >> 1;
            for (int j = 0; j < 16; j++)
            {
                byte p = packed[pBase + j];
                acc += (long)((p & 0x0F) - 8) * qInt16[b + j];
                acc += (long)((p >> 4) - 8) * qInt16[b + 16 + j];
            }
        }
        return acc * ((double)vScale * qScale);
    }

    var sq4Samples = new byte[256][];
    var sq4Scales = new float[256];
    var exactDots = new double[256];
    var sq4Dots = new double[256];
    for (int i = 0; i < 256; i++)
    {
        var vec = i == 0 ? query : MakeUnit();
        var (iq, isc) = Quant768(vec);
        sq4Samples[i] = new byte[CompactVectorIndex.Dimension >> 1];
        CompactVectorIndex.QuantizeSq4(iq, isc, CompactVectorIndex.Dimension, sq4Samples[i], out sq4Scales[i]);
        double simdDot = CompactVectorIndex.DotSq4PreQuantized(sq4Samples[i], sq4Scales[i], q768, q768Scale);
        double refDot = ScalarSq4(sq4Samples[i], sq4Scales[i], q768, q768Scale, CompactVectorIndex.Dimension);
        Check(Math.Abs(simdDot - refDot) < 1e-6, $"SQ4 768d SIMD/scalar mismatch at i={i}: {simdDot} vs {refDot}");

        var sq256 = new byte[CompactVectorIndex.MrlDimension >> 1];
        CompactVectorIndex.QuantizeSq4(iq, isc, CompactVectorIndex.MrlDimension, sq256, out float sc256);
        double simd256 = CompactVectorIndex.DotSq4PreQuantized256(sq256, sc256, q256, q256Scale);
        double ref256 = ScalarSq4(sq256, sc256, q256, q256Scale, CompactVectorIndex.MrlDimension);
        Check(Math.Abs(simd256 - ref256) < 1e-6, $"SQ4 256d SIMD/scalar mismatch at i={i}: {simd256} vs {ref256}");

        double exact = 0;
        for (int d = 0; d < CompactVectorIndex.Dimension; d++) exact += (double)vec[d] * query[d];
        exactDots[i] = exact;
        sq4Dots[i] = simdDot;
    }

    // Pearson correlation between exact float32 dot products and Clipped-RMS SQ4 dot products across 256 vectors
    double meanX = exactDots.Average(), meanY = sq4Dots.Average();
    double cov = 0, varX = 0, varY = 0;
    for (int i = 0; i < 256; i++)
    {
        double dx = exactDots[i] - meanX, dy = sq4Dots[i] - meanY;
        cov += dx * dy; varX += dx * dx; varY += dy * dy;
    }
    double corr = cov / Math.Sqrt(varX * varY);
    Check(corr >= 0.985, $"Expected Clipped-RMS SQ4 Pearson correlation >= 0.985, got {corr:F5}.");

    // 2. .vecbin v5 SQ4 (768d + MRL-256d) file savings, header check, mixed delta search, and streaming writer
    var dbPath = Db("staged_sq4_stream");
    var vbPath = dbPath + ".vecbin";
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");
    await repo.UpsertFileAsync(new(0, "C:/sq4/a.txt", "doc", 10, 1, "done", null, null,
        [new("chunk", "text", 1, 1, "first sq4 doc", Unit(0)), new("chunk", "text", 2, 2, "second seg", Unit(1))]));
    await repo.UpsertFileAsync(new(0, "C:/sq4/b.txt", "doc", 10, 2, "done", null, null,
        [new("chunk", "text", 1, 1, "third seg", Unit(2))]));

    Check(await repo.RefreshVecBinAsync(forceStreaming: true, forceV4: false, useSq4: true),
        "Streaming RefreshVecBinAsync(useSq4: true) must succeed.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var v5Hdr)
        && v5Hdr.Version == CompactVectorIndex.VecBinVersionV5 && v5Hdr.Count == 3,
        $"Expected v5 header Count=3, got ver={v5Hdr.Version}, count={v5Hdr.Count}.");

    await using (var ro = new SqliteIndexRepository(dbPath, readOnly: true))
    {
        await ro.InitializeAsync();
        using var snap = await ro.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 10, CancellationToken.None);
        Check(snap.Vectors is not null && snap.Vectors.IsMmapSq4 && snap.Vectors.HasMmapFileIndex,
            "v5 .vecbin must expose IsMmapSq4=true and HasMmapFileIndex=true.");

        // CoW clone + live 768d Int8 delta mix
        var clone = snap.Vectors!.CloneForMutation();
        var liveFiles = new Dictionary<long, IndexedFile>(snap.Headers);
        long deltaFid = 999L;
        var deltaFile = new IndexedFile(deltaFid, "C:/sq4/delta.txt", "doc", 10, 3, "done", null, null, []);
        liveFiles[deltaFid] = deltaFile;
        clone.UpsertHeader(deltaFile);
        var (dqb, dqs) = Quant768(Unit(0));
        clone.Add(999L, deltaFid, 999UL, clone.InternChannel("text"), dqb, dqs);
        var mixedHits = SearchService.SemanticCompact(clone, liveFiles, Unit(0), 10, CancellationToken.None, allowAnn: false);
        clone.ReleaseMmap();
        Check(mixedHits.Any(g => g.Winners.Any(w => w.FileId == deltaFid)) && mixedHits.Any(g => g.Winners.Any(w => w.FileId != deltaFid)),
            "Mixed v5 SQ4 mmap + 768d Int8 delta search must return both mmap and delta winners.");
    }

    // 3. v5 SQ4 + IVF ANN >= 98% recall@10 and ~50% vector payload size reduction vs v4 Int8
    const int Total = 36_000;
    const int Clusters = 128;
    var centers = new float[Clusters][];
    for (int c = 0; c < Clusters; c++) centers[c] = MakeUnit();
    var annFiles = new Dictionary<long, IndexedFile>(Total);
    var annIdx = new CompactVectorIndex(annFiles);
    byte ch = annIdx.InternChannel("text");
    for (int i = 1; i <= Total; i++)
    {
        annFiles[i] = new IndexedFile(i, $@"C:\Sq4Ann\doc_{i:D5}.txt", "doc", 64, i, "done", null, null, []);
        var cVec = centers[(i - 1) % Clusters];
        float noise = ((i - 1) / Clusters) < 12 ? 0.08f : 0.45f;
        var noisy = new float[CompactVectorIndex.Dimension];
        double sq = 0;
        for (int d = 0; d < noisy.Length; d++)
        {
            float v = cVec[d] + (float)((rng.NextDouble() * 2 - 1) * noise);
            noisy[d] = v;
            sq += (double)v * v;
        }
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int d = 0; d < noisy.Length; d++) noisy[d] *= inv;
        var (qb, qs) = Quant768(noisy);
        annIdx.Add(i, i, (ulong)i, ch, qb, qs);
    }

    var v4Path = Path.Combine(root, "cmp_v4_256.vecbin");
    var v5MrlPath = Path.Combine(root, "cmp_v5_sq4_256.vecbin");
    var v5FullPath = Path.Combine(root, "cmp_v5_sq4_768.vecbin");
    Check(CompactVectorIndex.TrySaveVecBin(v4Path, annIdx, "fp-ann", "prof-ann", storedDim: CompactVectorIndex.MrlDimension, forceV4: true, ivfThreshold: 10000, useSq4: false),
        "TrySaveVecBin v4 failed.");
    Check(CompactVectorIndex.TrySaveVecBin(v5MrlPath, annIdx, "fp-ann", "prof-ann", storedDim: CompactVectorIndex.MrlDimension, forceV4: true, ivfThreshold: 10000, useSq4: true),
        "TrySaveVecBin v5 MRL SQ4 failed.");
    Check(CompactVectorIndex.TrySaveVecBin(v5FullPath, annIdx, "fp-ann", "prof-ann", storedDim: CompactVectorIndex.Dimension, forceV4: true, ivfThreshold: 10000, useSq4: true),
        "TrySaveVecBin v5 768d SQ4 failed.");
    long bytesSaved = new FileInfo(v4Path).Length - new FileInfo(v5MrlPath).Length;
    long expectedSaved = (long)Total * (CompactVectorIndex.MrlDimension / 2);
    Check(Math.Abs(bytesSaved - expectedSaved) <= 4096,
        $"Expected v5 MRL SQ4 to save ~{expectedSaved} bytes vs v4, saved {bytesSaved}.");

    Check(CompactVectorIndex.TryLoadVecBin(v5MrlPath, annFiles, "fp-ann", "prof-ann", out var loadedV5Mrl)
        && loadedV5Mrl is not null && loadedV5Mrl.IsMmapSq4 && loadedV5Mrl.HasIvf && loadedV5Mrl.HasMmapFileIndex,
        "TryLoadVecBin v5 MRL SQ4 must expose IsMmapSq4, HasIvf, and HasMmapFileIndex.");
    loadedV5Mrl!.ReleaseMmap();

    Check(CompactVectorIndex.TryLoadVecBin(v5FullPath, annFiles, "fp-ann", "prof-ann", out var loadedV5)
        && loadedV5 is not null && loadedV5.IsMmapSq4 && loadedV5.HasIvf && loadedV5.HasMmapFileIndex,
        "TryLoadVecBin v5 768d SQ4 must expose IsMmapSq4, HasIvf, and HasMmapFileIndex.");
    double recallSum = 0;
    for (int q = 0; q < 10; q++)
    {
        var qVec = new float[CompactVectorIndex.Dimension];
        double sq = 0;
        for (int d = 0; d < qVec.Length; d++)
        {
            float v = centers[q][d] + (float)((rng.NextDouble() * 2 - 1) * 0.05);
            qVec[d] = v;
            sq += (double)v * v;
        }
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int d = 0; d < qVec.Length; d++) qVec[d] *= inv;
        var exactTop10 = SearchService.SemanticCompact(loadedV5!, annFiles, qVec, 100, CancellationToken.None, allowAnn: false)[0].Winners.Take(10).Select(w => w.FileId).ToHashSet();
        var annTop10 = SearchService.SemanticCompact(loadedV5!, annFiles, qVec, 100, CancellationToken.None, allowAnn: true)[0].Winners.Take(10).Select(w => w.FileId).ToArray();
        recallSum += annTop10.Count(exactTop10.Contains) / 10.0;
    }
    loadedV5!.ReleaseMmap();
    Check(recallSum / 10.0 >= 0.98, $"Expected v5 SQ4 SemanticCompactAnn Top-10 recall >= 0.98, got {recallSum / 10.0:F4}.");
});

await Test("PERF-19-NORMALIZE-BMP-LUT-PARITY", async () =>
{
    string[] samples =
    [
        "",
        "plain ascii 123",
        "Hospital Information System",
        "Ｈｏｓｐｉｔａｌ　ＡＢＣ１２３",
        "電子病歷六級評審標準",
        "电子病历六级评审标准",
        "Café Résumé naïve",
        "   tab\tnewline\n  spaces  ",
        "🏥 医疗 AI 𠀀",
        "DRG/DIP 醫保支付改革_2026.PDF"
    ];
    foreach (string s in samples)
    {
        string expectedLower = SearchText.Normalize(s).ToLowerInvariant();
        string actualLower = SearchText.NormalizeLowerFast(s);
        Check(string.Equals(actualLower, expectedLower, StringComparison.Ordinal),
            $"NormalizeLowerFast parity mismatch for '{s}': expected '{expectedLower}', got '{actualLower}'.");
    }
    string caseNorm = SearchText.Normalize("Ｈｏｓｐｉｔａｌ電子");
    Check(string.Equals(caseNorm, "Hospital电子", StringComparison.Ordinal),
        $"Normalize must preserve casing while folding width/Trad->Simp: got '{caseNorm}'.");
    await Task.CompletedTask;
});

await Test("PERF-20-PATHBIN-ROUNDTRIP-AND-STALE-FALLBACK", async () =>
{
    var dbPath = Db("perf20_pathbin");
    var pathBinPath = dbPath + ".pathbin";
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.UpsertFileAsync(SampleFile("C:/perf20/sub1/电子病历_v2.pdf", "electronic medical record level 6"));
    await repo.UpsertFileAsync(SampleFile("C:/perf20/sub2/EMR_Architecture.docx", "hospital architecture notes"));
    await repo.UpsertFileAsync(SampleFile("C:/perf20/sub2/his_spec.md", "his technical specification"));
    await repo.UpsertFileAsync(SampleFile("C:/perf20/readme.txt", "general readme"));

    bool warmed = await repo.WarmSearchCachesIfReadyAsync();
    Check(warmed, "WarmSearchCachesIfReadyAsync should succeed on populated repository.");
    Check(File.Exists(pathBinPath), "WarmSearchCachesIfReadyAsync should persist .pathbin sidecar.");

    using (var snap = await repo.ReadCompactSearchSnapshotAsync("", null, null, vectors: false, words: false, limit: 10, CancellationToken.None, allHeaders: true))
    {
        var built = PathSearchIndex.Build(snap.Headers);
        string fp = "synthetic-fp-v1";
        string tmpBin = dbPath + ".roundtrip.pathbin";
        Check(built.TrySavePathBin(tmpBin, fp), "TrySavePathBin must succeed.");
        Check(PathSearchIndex.TryLoadPathBin(tmpBin, fp, out var loadedHeaders, out var loadedIdx)
              && loadedHeaders is { Count: 4 } && loadedIdx is not null,
            "TryLoadPathBin must load round-tripped headers and index.");

        var plan = new DocumentSearchQuery("电子病历", null);
        var fn1 = new List<(IndexedFile File, string Name, int Tier, int Length)>();
        var dir1 = new List<(IndexedFile File, int Tier, int DirLength)>();
        built.QueryFilenamesAndFolders(snap.Headers, true, ["电子病历"], "电子病历", plan, fn1, dir1, CancellationToken.None);

        var fn2 = new List<(IndexedFile File, string Name, int Tier, int Length)>();
        var dir2 = new List<(IndexedFile File, int Tier, int DirLength)>();
        loadedIdx!.QueryFilenamesAndFolders(loadedHeaders!, true, ["电子病历"], "电子病历", plan, fn2, dir2, CancellationToken.None);

        Check(fn1.Count == 1 && fn2.Count == 1 && fn1[0].File.Id == fn2[0].File.Id,
            $"PathBin query parity mismatch: built={fn1.Count}, loaded={fn2.Count}.");

        // Wrong fingerprint must cleanly reject stale .pathbin
        Check(!PathSearchIndex.TryLoadPathBin(tmpBin, "wrong-fp", out _, out _),
            "Stale fingerprint must reject .pathbin.");

        // Corrupt binary file must gracefully reject without throwing
        byte[] bytes = File.ReadAllBytes(tmpBin);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(tmpBin, bytes);
        Check(!PathSearchIndex.TryLoadPathBin(tmpBin, fp, out _, out _),
            "Corrupt .pathbin header must reject cleanly.");
    }

    // Corrupt live .pathbin + add new file, then verify ReadOnly search falls back and finds the 5th file
    File.WriteAllBytes(pathBinPath, [0x01, 0x02, 0x03, 0x04]);
    await repo.UpsertFileAsync(SampleFile("C:/perf20/sub3/新增加评审文件.docx", "newly added review doc"));
    await using var ro = new SqliteIndexRepository(dbPath, readOnly: true);
    await ro.InitializeAsync();
    var svc = new SearchService(ro, null, _ => true);
    var res = await svc.SearchAsync(new("新增加评审", Limit: 10, Mode: SearchMode.Keyword));
    Check(res.Hits.Any(h => h.Path.EndsWith("新增加评审文件.docx", StringComparison.OrdinalIgnoreCase)),
        "ReadOnly SearchService must recover from corrupt/stale .pathbin and find updated files.");
});

await Test("PERF-21-FINDWORDS-TIERED-COVERAGE-PARITY", async () =>
{
    var dbPath = Db("perf21_findwords");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.UpsertFileAsync(SampleFile("C:/perf21/all4.txt", "电子病历 六级 评审 标准 全院临床数据中心规范"));
    await repo.UpsertFileAsync(SampleFile("C:/perf21/three4.txt", "电子病历 六级 评审 核心制度与追踪方法"));
    await repo.UpsertFileAsync(SampleFile("C:/perf21/two4.txt", "电子病历 六级 建设规划草案"));
    await repo.UpsertFileAsync(SampleFile("C:/perf21/one4.txt", "电子病历 基础模板说明"));
    await repo.UpsertFileAsync(SampleFile("C:/perf21/noise.txt", "电子病历 病历 病历 医院 医院 系统"));

    var svc = new SearchService(repo, null, _ => true);
    var res = await svc.SearchAsync(new("电子病历 六级 评审 标准", Limit: 10, Mode: SearchMode.Keyword));
    Check(res.Hits.Count >= 3, $"Expected >= 3 keyword hits, got {res.Hits.Count}.");
    Check(res.Hits[0].Path.EndsWith("all4.txt", StringComparison.OrdinalIgnoreCase),
        $"Expected all4.txt ranked #1, got {res.Hits[0].Path}.");
    int threeIdx = res.Hits.ToList().FindIndex(h => h.Path.EndsWith("three4.txt", StringComparison.OrdinalIgnoreCase));
    int oneIdx = res.Hits.ToList().FindIndex(h => h.Path.EndsWith("one4.txt", StringComparison.OrdinalIgnoreCase));
    Check(threeIdx > 0 && threeIdx <= 2, $"Expected three4.txt in top 3 (idx={threeIdx}).");
    Check(oneIdx == -1 || threeIdx < oneIdx, "Higher term coverage doc must outrank 1-term doc.");
});

await Test("PERF-22-POST-FUSION-HYDRATION-PARITY", async () =>
{
    var dbPath = Db("perf22_hydration");
    var rng = new Random(20261217);
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repo.SetMetaAsync("vector_encoding", "int8");

    float[] Perturbed(int axis, double noiseScale)
    {
        var v = new float[CompactVectorIndex.Dimension];
        v[axis] = 1f;
        for (int i = 0; i < 64; i++) v[i] += (float)((rng.NextDouble() * 2 - 1) * noiseScale);
        double sq = 0;
        for (int i = 0; i < v.Length; i++) sq += (double)v[i] * v[i];
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }

    for (int i = 0; i < 120; i++)
    {
        var vec = i < 30 ? Perturbed(0, 0.02) : Perturbed((i % 10) + 1, 0.2);
        await repo.UpsertFileAsync(new(0, $"C:/perf22/doc_{i:D3}.txt", "doc", 100, i + 1, "done", null, null,
            [new("chunk", "text", 1, 2, $"Unique hydrated excerpt for document {i:D3}", vec)]));
    }
    Check(await repo.RefreshVecBinAsync(forceStreaming: true, forceV4: false, useSq4: true),
        "RefreshVecBinAsync must succeed for PERF-22.");

    await using var ro = new SqliteIndexRepository(dbPath, readOnly: true);
    await ro.InitializeAsync();
    var emb = new FakeEmbedding { Vector = Unit(0) };

    var svcNoRerank = new SearchService(ro, emb, _ => true);
    var resFast = await svcNoRerank.SearchAsync(new("document", Limit: 5, Mode: SearchMode.Hybrid, SkipReranker: true));
    Check(resFast.Hits.Count == 5, $"Expected 5 fast hybrid hits, got {resFast.Hits.Count}.");
    foreach (var h in resFast.Hits)
    {
        Check(!string.IsNullOrWhiteSpace(h.Excerpt) && h.Excerpt.Contains("Unique hydrated excerpt", StringComparison.Ordinal),
            $"Hit {h.Path} was not properly hydrated: '{h.Excerpt}'.");
        Check(string.Equals(h.SegmentKind, "chunk", StringComparison.Ordinal),
            $"Hit {h.Path} kept placeholder SegmentKind='{h.SegmentKind}'.");
    }

    string nlTarget = (await svcNoRerank.SearchAsync(new("如何评估文档相关性？", Limit: 25, Mode: SearchMode.Hybrid, SkipReranker: true))).Hits[4].Path;
    var svcRerank = new SearchService(ro, emb, _ => true, null, new PreferFileReranker(nlTarget));
    var resFull = await svcRerank.SearchAsync(new("如何评估文档相关性？", Limit: 25, Mode: SearchMode.Hybrid, SkipReranker: false));
    Check(resFull.Hits.Count == 25, $"Expected 25 reranked hybrid hits, got {resFull.Hits.Count}.");
    Check(string.Equals(resFull.Hits[0].Path, nlTarget, StringComparison.OrdinalIgnoreCase),
        $"SkipReranker=false must allow reranker promotion to #1 ({nlTarget}); got {resFull.Hits[0].Path}.");
    foreach (var h in resFull.Hits)
    {
        Check(!string.IsNullOrWhiteSpace(h.Excerpt) && h.Excerpt.Contains("Unique hydrated excerpt", StringComparison.Ordinal),
            $"Limit=25 hit {h.Path} missing hydrated excerpt.");
    }
});

await Test("PERF-24-LEXBIN-SINGLE-AND-BMW-CONJUNCTION-PARITY", async () =>
{
    var dbPath = Db("perf24_lexbin");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();

    var batch = new List<IndexedFile>(160);
    for (int i = 0; i < 160; i++)
    {
        string body = (i % 5) switch
        {
            0 => $"医院 信息 系统 医院 医院 核心架构 第{i}章 emr api",
            1 => $"医院 管理 规范 与 门诊 排班 模板 第{i}节 emr",
            2 => $"信息 平台 接口 医院 系统 标准 文档 第{i}页 api",
            3 => $"医院 信息 系统 质控闭环 专项 评估 第{i}条 emr api",
            _ => $"财务 审计 与 后勤 物资 报表 第{i}份"
        };
        batch.Add(SampleFile($"C:/perf24/doc_{i:D3}.txt", body));
    }
    await repo.UpsertFilesBatchAsync(batch);

    var baselineSvc = new SearchService(repo, null, _ => true);
    string[] queries = ["医院", "emr", "医院 信息 系统", "emr api", "医院 质控闭环"];
    var expectedTop10 = new Dictionary<string, string[]>(StringComparer.Ordinal);
    foreach (string q in queries)
    {
        var r = await baselineSvc.SearchAsync(new(q, Limit: 10, Mode: SearchMode.Keyword));
        expectedTop10[q] = r.Hits.Select(h => h.Path).ToArray();
        Check(expectedTop10[q].Length > 0, $"Baseline query '{q}' unexpectedly empty.");
    }

    Check(await repo.RefreshLexBinAsync(minDf: 25), "RefreshLexBinAsync(minDf: 25) must build .lexbin.");
    Check(File.Exists(dbPath + ".lexbin"), ".lexbin file must exist after RefreshLexBinAsync.");
    Check(repo.HasWarmLexBin(), "Repository must warm-pin .lexbin after RefreshLexBinAsync.");

    await using var ro = new SqliteIndexRepository(dbPath, readOnly: true);
    await ro.InitializeAsync();
    using (var lease = ro.TryPinLexBin(out var lex))
    {
        Check(lease is not null && lex is not null, "ReadOnly repository must open .lexbin.");
        Check(lex!.ContainsTerm(LexBinIndex.ColGroupSeg, "医院"), ".lexbin must index high-DF CJK seg term '医院'.");
        Check(lex.ContainsTerm(LexBinIndex.ColGroupNameBody, "emr"), ".lexbin must index high-DF ASCII term 'emr'.");

        var singleHits = lex.QuerySingleTerm(LexBinIndex.ColGroupSeg, "医院", 20);
        Check(singleHits.Count == 20, $"Expected 20 single-term hits, got {singleHits.Count}.");
        for (int i = 1; i < singleHits.Count; i++)
            Check(singleHits[i - 1].PositiveBm25 >= singleHits[i].PositiveBm25, "Single-term Top-K must be sorted descending.");

        var bmwHits = lex.QueryConjunctionBmw(
            [(LexBinIndex.ColGroupSeg, "医院"), (LexBinIndex.ColGroupSeg, "信息"), (LexBinIndex.ColGroupSeg, "系统")], 50);
        Check(bmwHits.Count >= 32, $"Expected >= 32 BMW conjunction hits, got {bmwHits.Count}.");
    }

    var roSvc = new SearchService(ro, null, _ => true);
    foreach (string q in queries)
    {
        var actual = await roSvc.SearchAsync(new(q, Limit: 10, Mode: SearchMode.Keyword));
        var actualPaths = actual.Hits.Select(h => h.Path).ToArray();
        var expSet = expectedTop10[q].ToHashSet(StringComparer.OrdinalIgnoreCase);
        int overlap = actualPaths.Count(expSet.Contains);
        Check(actualPaths.Length == expectedTop10[q].Length && overlap == expSet.Count,
            $".lexbin Top-10 parity mismatch for '{q}': overlap={overlap}/{expSet.Count}.");
    }
});

await Test("PERF-25-LEXBIN-DELTA-TOMBSTONE-AND-STALE-RECOVERY", async () =>
{
    var dbPath = Db("perf25_delta");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();

    var initFiles = new List<IndexedFile>(60);
    for (int i = 0; i < 60; i++)
        initFiles.Add(SampleFile($"C:/perf25/base_{i:D2}.txt", "医院 信息 系统 基础 建设 档案"));
    await repo.UpsertFilesBatchAsync(initFiles);
    Check(await repo.RefreshLexBinAsync(minDf: 15), "Initial .lexbin build must succeed.");

    // Delete two base files and add two new files with much stronger TF on 医院/信息/系统
    await repo.DeleteFileAsync("C:/perf25/base_00.txt");
    await repo.DeleteFileAsync("C:/perf25/base_01.txt");
    await repo.UpsertFilesBatchAsync(
    [
        SampleFile("C:/perf25/new_boost_1.txt", "医院 信息 系统 医院 信息 系统 核心 规范"),
        SampleFile("C:/perf25/new_boost_2.txt", "医院 信息 系统 医院 信息 系统")
    ]);

    var svc = new SearchService(repo, null, _ => true);
    var kwDirect = await repo.KeywordSearchAsync("医院 信息 系统", 10);
    Check(kwDirect.Take(2).All(k => k.FileId > 60),
        $"Delta keyword hits must rank newly inserted rows top-2, got [{string.Join(",", kwDirect.Take(3).Select(k => $"{k.FileId}:{k.Rank:G4}"))}].");
    var deltaRes = await svc.SearchAsync(new("医院 信息 系统", Limit: 10, Mode: SearchMode.Keyword));
    Check(deltaRes.Hits.Any(h => h.Path.EndsWith("new_boost_1.txt", StringComparison.OrdinalIgnoreCase)),
        $"Delta merge must surface newly added high-scoring file, got [{string.Join(", ", deltaRes.Hits.Select(h => Path.GetFileName(h.Path) + "=" + h.Score.ToString("F4")))}].");
    Check(!deltaRes.Hits.Any(h => h.Path.EndsWith("base_00.txt", StringComparison.OrdinalIgnoreCase)
                               || h.Path.EndsWith("base_01.txt", StringComparison.OrdinalIgnoreCase)),
        "Tombstone filter must exclude deleted files present in base .lexbin.");

    // Corrupt .lexbin after evicting cache and confirm silent fallback to native FTS5
    repo.TrimMemory();
    File.WriteAllBytes(dbPath + ".lexbin", [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02]);
    Check(!LexBinIndex.TryOpen(dbPath + ".lexbin", out _), "Corrupt .lexbin must fail TryOpen cleanly.");
    var fallbackRes = await svc.SearchAsync(new("医院 信息 系统", Limit: 10, Mode: SearchMode.Keyword));
    Check(fallbackRes.Hits.Any(h => h.Path.EndsWith("new_boost_1.txt", StringComparison.OrdinalIgnoreCase)),
        "Corrupt .lexbin must gracefully fall back to native FTS5.");
});

await Test("PERF-26-LEXBIN-MMAP-LIFECYCLE-AND-ORPHAN-SWEEP", async () =>
{
    var dbPath = Db("perf26_lifecycle");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var files = Enumerable.Range(0, 40)
        .Select(i => SampleFile($"C:/perf26/f_{i:D2}.txt", "医院 信息 系统 规范"))
        .ToArray();
    await repo.UpsertFilesBatchAsync(files);
    Check(await repo.RefreshLexBinAsync(minDf: 10), "RefreshLexBinAsync must succeed.");
    Check(repo.HasWarmLexBin(), "Expected warm .lexbin after refresh.");

    repo.TrimMemory(keepMmapVectorCache: true);
    Check(repo.HasWarmLexBin(), "TrimMemory(keepMmapVectorCache: true) must preserve .lexbin cache.");

    repo.TrimMemory();
    Check(!repo.HasWarmLexBin(), "TrimMemory() must release .lexbin cache.");
    File.Delete(dbPath + ".lexbin");
    Check(!File.Exists(dbPath + ".lexbin"), "Releasing .lexbin via TrimMemory() must close OS mmap handles cleanly.");

    string orphanTmp = dbPath + ".lexbin.deadbeef.tmp";
    File.WriteAllBytes(orphanTmp, [1, 2, 3]);
    File.SetLastWriteTimeUtc(orphanTmp, DateTime.UtcNow.AddHours(-2));
    int swept = SqliteIndexRepository.SweepOrphanVecBinScratchFiles(root);
    Check(swept >= 1 && !File.Exists(orphanTmp), $"SweepOrphanVecBinScratchFiles must clean orphan .lexbin.*.tmp (swept={swept}).");
});

await Test("BESTMATCH-01-STAGE2-SORT-BEFORE-RERANK-AND-UNIQUE-FILES", async () =>
{
    var candidates = new List<Stage2Rescorer.RescoreInput>();
    for (int i = 0; i < 5; i++)
        candidates.Add(new Stage2Rescorer.RescoreInput(100L, $"C:/notes/generic_dup.txt", "doc", $"generic note chunk {i}", "chunk", 100, 0.62, false, true));
    for (int i = 0; i < 6; i++)
        candidates.Add(new Stage2Rescorer.RescoreInput(101L + i, $"C:/notes/other_{i}.txt", "doc", $"background topic {i}", "chunk", 100, 0.61, false, true));
    candidates.Add(new Stage2Rescorer.RescoreInput(200L, "C:/docs/医院信息系统概论.docx", "doc", "医院信息系统概论核心章节与总体框架", "chunk", 200, 0.54, true, true));

    long[]? capturedIds = null;
    var captureReranker = new CapturePreferReranker(200L, ids => capturedIds = ids);
    var lexTokens = new[] { "医院", "信息", "系统", "概论" };
    var intent = QueryIntentClassifier.Classify("如何设计医院信息系统概论框架？", null, lexTokens);

    var rescored = await Stage2Rescorer.RescoreAsync(
        candidates, "如何设计医院信息系统概论框架？", lexTokens, intent, null, captureReranker);

    Check(capturedIds is not null && capturedIds.Length <= Stage2Rescorer.RerankerTopK,
        $"Expected <= {Stage2Rescorer.RerankerTopK} reranked inputs, got {capturedIds?.Length}.");
    Check(capturedIds!.Distinct().Count() == capturedIds!.Length,
        $"Reranker inputs must have unique FileIds, got [{string.Join(",", capturedIds)}].");
    Check(capturedIds.Contains(200L),
        $"Stage-2 sort-first must promote matching doc (200) into Reranker window from index 11, got [{string.Join(",", capturedIds)}].");
    Check(rescored[11] > rescored[0],
        $"Expected reranked exact-title doc (200) to outscore generic doc (100): {rescored[11]:F4} vs {rescored[0]:F4}.");
});

await Test("BESTMATCH-02-RERANKER-CALIBRATION-AND-SNIPPET", async () =>
{
    var lowSpread = Stage2Rescorer.ComputeCalibratedRerankFactors([0.01, 0.02, 0.03, 0.05]);
    Check(lowSpread.All(f => f >= 0.92 && f <= 1.08),
        $"Low-spread unit scores must be damped within [0.92,1.08], got [{string.Join(",", lowSpread.Select(x => x.ToString("F3")))}].");

    var clearWinner = Stage2Rescorer.ComputeCalibratedRerankFactors([0.58, 0.04, 0.02]);
    Check(clearWinner[0] > clearWinner[1] * 1.8,
        $"Clear reranker winner must dominate decoy, got [{string.Join(",", clearWinner.Select(x => x.ToString("F3")))}].");

    var rawMock = Stage2Rescorer.ComputeCalibratedRerankFactors([10.0, 0.1]);
    Check(rawMock[0] > rawMock[1] * 2.0, "Unbounded reranker mock scores must retain discrimination.");

    var formatted = InferenceHostReranker.FormatCandidateText(
        "DRG 支付改革",
        new RerankCandidate(1L, @"D:\docs\policy\医保分析.pdf", "doc",
            new string('A', 220) + "DRG 支付改革对医院绩效的核心影响" + new string('B', 120), "chunk", 1.0));
    Check(formatted.Contains("policy/医保分析.pdf", StringComparison.Ordinal)
          && formatted.Contains("DRG 支付改革对医院绩效的核心影响", StringComparison.Ordinal),
        $"Expected dir/file prefix and query-centered snippet, got: {formatted}");
});

await Test("BESTMATCH-03-SCORE-PRESERVING-AND-CROSS-MODAL-PRIOR", async () =>
{
    var dbPath = Db("bestmatch03");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

    var vecMatch = new float[768];
    vecMatch[0] = 0.85f; vecMatch[1] = MathF.Sqrt(1f - 0.85f * 0.85f);
    var batch = new List<IndexedFile>();
    for (int i = 0; i < 20; i++)
    {
        float c = i == 0 ? 0.85f : 0.25f;
        var v = new float[768]; v[0] = c; v[1] = MathF.Sqrt(1f - c * c);
        batch.Add(SampleFile($"C:/bm03/text_{i:D2}.docx", i == 0 ? "医院信息系统架构设计说明书" : $"普通文本背景 {i}") with
        {
            Segments = [new("chunk", "text", i + 1, null, i == 0 ? "医院信息系统架构设计说明书" : $"普通文本背景 {i}", v)]
        });
        batch.Add(SampleFile($"C:/bm03/img_{i:D2}.png", i == 0 ? "医院信息系统架构图" : $"随机图片 {i}") with
        {
            Kind = "image",
            Segments = [new("chunk", "image", 1, null, i == 0 ? "医院信息系统架构图" : $"随机图片 {i}", v, new(new("image", 1), "page-visual"))]
        });
    }
    await repo.UpsertFilesBatchAsync(batch);

    var emb = new FakeEmbedding { Vector = Unit(0) };
    var svc = new SearchService(repo, emb);
    var textRes = await svc.SearchAsync(new SearchRequest("医院信息系统架构", Limit: 10, Mode: SearchMode.Hybrid));
    Check(textRes.Hits.Count >= 2 && textRes.Hits[0].Path.EndsWith("text_00.docx", StringComparison.OrdinalIgnoreCase),
        $"Non-media query should prefer matching document over image: got {textRes.Hits.FirstOrDefault()?.Path}");
});

await Test("BESTMATCH-04-VERSION-AND-CROSS-DIR-DEDUP", () =>
{
    var spaceVer = DocumentVersionGrouper.ExtractFamily(@"D:\docs\医院建设方案 V3 0.docx");
    Check(spaceVer.CanonicalStem == "医院建设方案" && spaceVer.HasVersionOrCopySuffix,
        $"Expected space-separated version normalized to 医院建设方案, got '{spaceVer.CanonicalStem}' ({spaceVer.HasVersionOrCopySuffix}).");

    var prefRevA = DocumentVersionGrouper.ExtractFamily(@"D:\docs\【第四次】【含项目折扣变化分析】核心系统规划清单_20250117.xlsx");
    var prefRevB = DocumentVersionGrouper.ExtractFamily(@"D:\docs\核心系统规划清单.xlsx");
    Check(prefRevA.CanonicalStem == prefRevB.CanonicalStem && prefRevA.VersionRank > prefRevB.VersionRank,
        $"Expected prefix revision folding match: A='{prefRevA.CanonicalStem}'({prefRevA.VersionRank}) vs B='{prefRevB.CanonicalStem}'({prefRevB.VersionRank}).");

    var dupInput = new[]
    {
        (Id: 1L, Path: @"D:\OneDrive\90-99 归档\报告.pdf", Size: 204800L, Score: 0.94, Mtime: 100.0),
        (Id: 2L, Path: @"D:\OneDrive\11. 活跃交付\报告.pdf", Size: 204800L, Score: 0.91, Mtime: 200.0),
        (Id: 3L, Path: @"D:\OneDrive\11. 活跃交付\独立文件.pdf", Size: 102400L, Score: 0.88, Mtime: 150.0)
    };
    var folded = DocumentVersionGrouper.ApplyCrossDirectoryDuplicateFolding(
        dupInput, x => x.Id, x => x.Path, x => x.Size, x => x.Score, x => x.Mtime, disableFolding: false);
    Check(folded.Count == 3 && folded[0].Id == 2L && folded[1].Id == 3L && folded[2].Id == 1L,
        $"Expected active duplicate (#2) to replace archived copy (#1) and demote #1 to tail, got [{string.Join(",", folded.Select(x => x.Id))}].");
    return Task.CompletedTask;
});

await Test("BESTMATCH-05-EVALUATOR-CONFIDENCE-GATES", () =>
{
    var exactHits = new[]
    {
        new SearchHit(1L, @"D:\docs\医院信息系统概论.pptx", "doc", 0.78, "hybrid"),
        new SearchHit(2L, @"D:\docs\其他文档.pptx", "doc", 0.74, "hybrid")
    };
    Check(BestMatchEvaluator.ShouldPromoteBestMatch(exactHits, "医院信息系统概论"),
        "Exact title match must promote BestMatch.");

    var tieHits = new[]
    {
        new SearchHit(1L, @"D:\docs\背景资料A.pptx", "doc", 0.60, "keyword"),
        new SearchHit(2L, @"D:\docs\背景资料B.pptx", "doc", 0.59, "keyword")
    };
    Check(!BestMatchEvaluator.ShouldPromoteBestMatch(tieHits, "医院 信息"),
        "Ambiguous low-margin keyword tie must NOT promote BestMatch.");

    Check(BestMatchEvaluator.ShouldPromoteSynthesizedFolder(@"D:\OneDrive\电子病历六级", exactHits[0], "电子病历六级"),
        "Exact folder leaf match should promote when top file stem differs.");
    Check(!BestMatchEvaluator.ShouldPromoteSynthesizedFolder(@"D:\OneDrive\医学信息", exactHits[0], "医院 信息 系统"),
        "Partial multi-term folder must NOT hijack top document.");
    Check(SearchText.CollapseCjkSpaces("医院 信息 系统") == "医院信息系统"
          && SearchText.CollapseCjkSpaces("DRG 医保 支付") == "DRG医保支付"
          && SearchText.CollapseCjkSpaces("hospital information") == "hospital information",
        "CollapseCjkSpaces must collapse CJK-adjacent spaces while preserving Latin spacing.");
    return Task.CompletedTask;
});

await Test("BESTMATCH-06-PHASE3-ZERO-IO-REFINEMENT", async () =>
{
    int calls = 0;
    var trackingReranker = new CapturePreferReranker(2L, _ => calls++);
    var sampleHits = new[]
    {
        new SearchHit(1L, @"D:\docs\doc1.docx", "doc", 0.82, "hybrid", "医院信息管理一般描述", FileSize: 1000, ModifiedTime: 100),
        new SearchHit(2L, @"D:\docs\doc2.docx", "doc", 0.79, "hybrid", "医院信息系统架构分层设计", FileSize: 2000, ModifiedTime: 200)
    };

    var skipped = await SearchService.RefineHitsWithRerankerAsync("doc1.docx", sampleHits, trackingReranker);
    Check(skipped is null && calls == 0, $"Exact filename query must skip direct refinement in zero calls (calls={calls}).");

    var refined = await SearchService.RefineHitsWithRerankerAsync("如何设计医院信息系统架构？", sampleHits, trackingReranker);
    Check(refined is not null && calls == 1 && refined.Hits[0].FileId == 2L,
        $"Expected zero-I/O direct refinement to promote FileId=2 via reranker, got top={refined?.Hits.FirstOrDefault()?.FileId}, calls={calls}.");
});

await Test("PERF-27-LEXBIN-INTERSECT-AND-LONG-SENTENCE-SELECTIVE-OR", async () =>
{
    var dbPath = Db("perf27_lexbin_intersect");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();

    var batch = new List<IndexedFile>(160);
    for (int i = 0; i < 160; i++)
    {
        string body = i switch
        {
            // Target doc containing rare terms ("量子诊断", "智控引擎") plus common terms
            42 => "医院 信息 系统 方案 管理 量子诊断 智控引擎 实施 指南",
            // Partial overlap doc with rare term ("量子诊断")
            77 => "医院 方案 量子诊断 标准 规范",
            // High-DF noise documents
            _ when i % 2 == 0 => $"医院 信息 系统 方案 管理 建设 标准 规范 第{i}章",
            _ => $"医院 质量 管理 方案 评估 第{i}节"
        };
        batch.Add(SampleFile($"C:/perf27/doc_{i:D3}.txt", body));
    }
    await repo.UpsertFilesBatchAsync(batch);
    Check(await repo.RefreshLexBinAsync(minDf: 25), "RefreshLexBinAsync must build .lexbin.");

    await using var ro = new SqliteIndexRepository(dbPath, readOnly: true);
    await ro.InitializeAsync();
    using (var lease = ro.TryPinLexBin(out var lex))
    {
        Check(lease is not null && lex is not null, "ReadOnly repository must open .lexbin.");
        Check(lex!.GetTermDf(LexBinIndex.ColGroupSeg, "医院") >= 100, "High-DF term DF must be reported.");
        Check(lex.GetTermDf(LexBinIndex.ColGroupSeg, "量子诊断") == 0, "Rare term DF must be 0.");

        var topHospital = lex.QuerySingleTerm(LexBinIndex.ColGroupSeg, "医院", 20).Select(x => x.SegId).ToArray();
        var probeIds = topHospital.Concat([10_000_000L]).Distinct().Order().ToArray();
        var intersected = new List<long>();
        lex.IntersectSegIds(LexBinIndex.ColGroupSeg, "医院", probeIds, sid => intersected.Add(sid));
        Check(intersected.Count == topHospital.Length,
            $"IntersectSegIds expected {topHospital.Length} matches, got {intersected.Count}.");
    }

    var svc = new SearchService(ro, null, _ => true);
    var res = await svc.SearchAsync(new("医院 信息 系统 方案 管理 量子诊断 智控引擎", Limit: 10, Mode: SearchMode.Keyword));
    Check(res.Hits.Count >= 1 && res.Hits[0].Path.EndsWith("doc_042.txt", StringComparison.OrdinalIgnoreCase),
        $"Selective-OR + LexBin Coverage must rank doc_042.txt first, got: {res.Hits.FirstOrDefault()?.Path}");
});

await InvariantRegressionCases.RunAsync(root, Test);

await Test("S1-SQLITE-INTERRUPT-CANCELS-INFLIGHT-READ", async () =>
{
    var dbPath = Path.Combine(root, "s1_interrupt.sqlite");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.UpsertFileAsync(SampleFile("C:/docs/alpha.txt", "医疗信息化架构实施方案 alpha_token"));

    using var cts = new CancellationTokenSource(40);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    bool canceled = false;
    try
    {
        _ = await repo.ExecuteScalarOnReaderForTestAsync(
            "WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM cnt WHERE x < 50000000) SELECT SUM(x) FROM cnt",
            cts.Token);
    }
    catch (OperationCanceledException)
    {
        canceled = true;
    }
    sw.Stop();
    Check(canceled, "Slow SQLite read must be interrupted with OperationCanceledException.");
    Check(sw.ElapsedMilliseconds < 1500, $"Interrupted read took too long to unwind: {sw.ElapsedMilliseconds}ms");

    var svc = new SearchService(repo, null, _ => true);
    var followUp = await svc.SearchAsync(new("alpha_token", Limit: 5, Mode: SearchMode.Keyword));
    Check(followUp.Hits.Count == 1 && followUp.Hits[0].Path == "C:/docs/alpha.txt",
        "Next query after sqlite3_interrupt must succeed without leaked interrupt.");
});

await Test("S2-SOFT-IDLE-TRIM-PRESERVES-HEADER-AND-LEXBIN", async () =>
{
    var dbPath = Path.Combine(root, "s2_softtrim.sqlite");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = Enumerable.Range(1, 30)
        .Select(i => SampleFile($"C:/docs/doc_{i:D2}.txt", $"临床路径方案 第{i}版 医院管理"))
        .ToList();
    await repo.UpsertFilesBatchAsync(batch);
    await repo.RefreshLexBinAsync(minDf: 10);

    var svc = new SearchService(repo, null, _ => true);
    _ = await svc.SearchAsync(new("临床路径方案", Limit: 10, Mode: SearchMode.Keyword));
    repo.TrimMemory(keepMmapVectorCache: true);

    SearchStageTrace trace;
    using (SearchDiagnosticsContext.BeginScope(out trace))
    {
        var resp = await svc.SearchAsync(new("医院管理", Limit: 10, Mode: SearchMode.Keyword));
        Check(resp.Hits.Count > 0, "Expected keyword hits after soft idle trim.");
    }
    Check(trace.HeaderSource == "headerCache", $"Expected HeaderSource=headerCache after soft idle trim, got {trace.HeaderSource}");
    Check(trace.LexBinPresent, "Expected .lexbin to stay pinned across soft idle trim.");
});

await Test("S2-INCREMENTAL-HEADER-PATCH-ON-UPSERT-AND-DELETE", async () =>
{
    var dbPath = Path.Combine(root, "s2_headerpatch.sqlite");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.UpsertFilesBatchAsync([
        SampleFile("C:/docs/keep.txt", "保留文档 电子病历六级"),
        SampleFile("C:/docs/remove_me.txt", "即将删除 电子病历六级")
    ]);

    var svc = new SearchService(repo, null, _ => true);
    var warm = await svc.SearchAsync(new("电子病历六级", Limit: 10, Mode: SearchMode.Keyword));
    Check(warm.Hits.Count == 2, $"Expected 2 initial hits, got {warm.Hits.Count}");

    await repo.UpsertFileAsync(SampleFile("C:/docs/added.txt", "新增文档 电子病历六级"));
    await repo.DeleteFileAsync("C:/docs/remove_me.txt");

    SearchStageTrace trace;
    SearchResponse after;
    using (SearchDiagnosticsContext.BeginScope(out trace))
    {
        after = await svc.SearchAsync(new("电子病历六级", Limit: 10, Mode: SearchMode.Keyword));
    }
    Check(trace.HeaderSource == "headerPatch", $"Expected HeaderSource=headerPatch, got {trace.HeaderSource}");
    var paths = after.Hits.Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Check(paths.Contains("C:/docs/keep.txt") && paths.Contains("C:/docs/added.txt") && !paths.Contains("C:/docs/remove_me.txt"),
        $"Incremental patch produced unexpected paths: {string.Join(", ", paths)}");
});

await Test("S5-LEXBIN-SINGLE-GATE-UNBLOCKED", async () =>
{
    var dbPath = Db("s5_lexbin_gate");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = Enumerable.Range(0, 40)
        .Select(i => SampleFile($"C:/s5/doc_{i:D2}.txt", $"emr interoperability standard alpha doc_{i}"))
        .ToList();
    await repo.UpsertFilesBatchAsync(batch);
    Check(await repo.RefreshLexBinAsync(minDf: 10), "RefreshLexBinAsync(minDf: 10) must succeed.");

    var svc = new SearchService(repo, null, _ => true);
    // Warm headerCache so authorize uses warm headers (needFileJoin == false), then run single-term query.
    _ = await svc.SearchAsync(new("alpha", Limit: 5, Mode: SearchMode.Keyword));
    // limit=150 produces candCap=2400 > DefaultTopKCount(2000), which previously blocked single-term lexbin.
    SearchStageTrace trace;
    SearchResponse res;
    using (SearchDiagnosticsContext.BeginScope(out trace))
    {
        res = await svc.SearchAsync(new("emr", Limit: 150, Mode: SearchMode.Keyword));
    }
    Check(res.Hits.Count == 40, $"Expected 40 hits, got {res.Hits.Count}.");
    Check(!trace.LexBinSingleGateBlocked, "Single-term query with limit <= TopKCount must not be blocked.");
    Check(trace.FindWordsBranch == "lexbin_single", $"Expected lexbin_single, got {trace.FindWordsBranch}.");
});

await Test("S5-LEXBIN-PREFIX-EXPANSION", async () =>
{
    var dbPath = Db("s5_lexbin_prefix");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = new List<IndexedFile>();
    for (int i = 0; i < 30; i++)
        batch.Add(SampleFile($"C:/s5p/a_{i:D2}.txt", "clinic records system"));
    for (int i = 0; i < 15; i++)
        batch.Add(SampleFile($"C:/s5p/b_{i:D2}.txt", "clinician safety protocol"));
    await repo.UpsertFilesBatchAsync(batch);
    Check(await repo.RefreshLexBinAsync(minDf: 10), "RefreshLexBinAsync(minDf: 10) must build prefix dictionary.");

    using var lease = repo.TryPinLexBin(out var lex);
    Check(lease is not null && lex is not null, "Must pin warm .lexbin.");
    var expanded = lex!.ExpandPrefixTerms(LexBinIndex.ColGroupNameBody, "clin", 8);
    Check(expanded.Count >= 2 && expanded[0] == "clinic" && expanded[1] == "clinician",
        $"Expected ['clinic', 'clinician', ...] sorted by DF desc, got [{string.Join(", ", expanded)}].");
});

await Test("S5-LATIN-LONG-SENTENCE-COVERAGE-PARITY", async () =>
{
    var dbPath = Db("s5_long_latin");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = new List<IndexedFile>
    {
        SampleFile("C:/s5l/target.txt", "hospital electronic medical record interoperability standard evaluation implementation guide architecture"),
        SampleFile("C:/s5l/partial.txt", "hospital electronic workflow summary"),
        SampleFile("C:/s5l/noise.txt", "unrelated quarterly budget spreadsheet")
    };
    await repo.UpsertFilesBatchAsync(batch);

    var svc = new SearchService(repo, null, _ => true);
    var res = await svc.SearchAsync(new("hospital electronic medical record interoperability standard evaluation implementation guide", Limit: 10, Mode: SearchMode.Keyword));
    Check(res.Hits.Count >= 1 && res.Hits[0].Path == "C:/s5l/target.txt",
        $"Expected target doc first under 6+ Latin term coverage parity, got {res.Hits.FirstOrDefault()?.Path}");
});

await Test("S5-PARALLEL-P2-ANN-REUSE", async () =>
{
    var dbPath = Db("s5_par_p2");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
    var batch = Enumerable.Range(0, 12)
        .Select(i => SampleFile($"C:/s5ann/doc_{i:D2}.txt",
            i == 3 ? "hospital architecture evaluation target" : $"background clinical summary {i}",
            Unit(i == 3 ? 0 : 1)))
        .ToList();
    await repo.UpsertFilesBatchAsync(batch);

    var emb = new FakeEmbedding { Vector = Unit(0) };
    var svc = new SearchService(repo, emb, _ => true);
    // First search populates headerCache + vectorCache cleanly.
    var warmup = await svc.SearchAsync(new("clinical summary", Limit: 5, Mode: SearchMode.Hybrid));
    bool canPeek = repo.TryPeekWarmVectorSnapshot(out _, out _, out _, out _, out var checkLease);
    checkLease?.Dispose();
    Check(warmup.SemanticAvailable && canPeek,
        "Warm snapshot should be peekable after first hybrid query.");

    // Uncached query triggers earlyEmbed + TryPeekWarmVectorSnapshot parallel ANN overlap.
    var parallel = await svc.SearchAsync(new("hospital evaluation target", Limit: 5, Mode: SearchMode.Hybrid));
    Check(parallel.SemanticAvailable && parallel.Hits.Count > 0 && parallel.Hits[0].Path == "C:/s5ann/doc_03.txt",
        $"Expected doc_03.txt ranked first via parallel P2 ANN, got {parallel.Hits.FirstOrDefault()?.Path}");
});

await Test("X1-LEXBIN-V2-UINT16-AND-CJK-ONLY", async () =>
{
    var dbPath = Db("x1_v2_uint16");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = new List<IndexedFile>(460);
    for (int i = 0; i < 450; i++)
    {
        string extra = i < 20 ? " 医院 方案" : "";
        string repeated = i % 5 == 0 ? "clinic clinic architecture" : "clinic";
        batch.Add(SampleFile($"C:/x1/doc_{i:D3}.txt", $"{repeated} protocol {i}{extra}"));
    }
    await repo.UpsertFilesBatchAsync(batch);
    Check(await repo.RefreshLexBinAsync(minDf: 5), "RefreshLexBinAsync(minDf: 5) must build v2 .lexbin.");

    using (var lease = repo.TryPinLexBin(out var lex))
    {
        Check(lease is not null && lex is not null, "Must open v2 .lexbin.");
        Check(lex!.Version == LexBinIndex.CurrentVersion, $"Expected v2, got {lex.Version}.");
        Check(lex.ContainsTerm(LexBinIndex.ColGroupNameBody, "clinic"), "Body must contain 'clinic'.");
        Check(!lex.ContainsTerm(LexBinIndex.ColGroupSeg, "clinic"), "v2 ColGroupSeg must skip non-CJK 'clinic'.");
        Check(lex.ContainsTerm(LexBinIndex.ColGroupSeg, "医院"), "v2 ColGroupSeg must include CJK '医院'.");
        Check(lex.TryGetTerm(LexBinIndex.ColGroupNameBody, "clinic", out var entry) && entry.TopKLen == Math.Min(entry.Df, LexBinIndex.MidDfTopKCount),
            $"Expected mid-df TopK={Math.Min(entry?.Df ?? 0, LexBinIndex.MidDfTopKCount)}, got {entry?.TopKLen}.");

        // cap=430 > MidDfTopKCount(400) exercises block-max scan fallback seamlessly.
        var all430 = lex.QuerySingleTerm(LexBinIndex.ColGroupNameBody, "clinic", 430);
        Check(all430.Count == 430, $"Expected 430 hits via block-max scan fallback, got {all430.Count}.");

        // Check uint16 quantization precision vs unquantized TopK score.
        var top50 = lex.QuerySingleTerm(LexBinIndex.ColGroupNameBody, "clinic", 50);
        Check(top50.Count == 50, "Expected 50 TopK hits.");
        var segs = new long[] { top50[0].SegId };
        var zeroes = new double[] { 0.0 };
        var decoded = lex.IntersectSegIdsWithScores(LexBinIndex.ColGroupNameBody, "clinic", segs, zeroes);
        Check(decoded.Count == 1, "IntersectSegIdsWithScores must hit top segment.");
        double relErr = Math.Abs(decoded[0].Score - top50[0].PositiveBm25) / Math.Max(1e-9, top50[0].PositiveBm25);
        Check(relErr <= 1e-4, $"Expected uint16 relative error <= 1e-4, got {relErr}.");
    }

    // Corrupt truncated .lexbin must fail TryOpen cleanly and search falls back to FTS5.
    var corruptPath = dbPath + ".corrupt.lexbin";
    File.WriteAllBytes(corruptPath, new byte[] { 0x57, 0x53, 0x4C, 0x58, 2, 0, 0, 0, 1 });
    Check(!LexBinIndex.TryOpen(corruptPath, out var badLex) && badLex is null, "Truncated v2 .lexbin must fail TryOpen.");
});

await Test("X2-HYBRID-INMEM-CONJUNCTION-AND-LONGSENTENCE-PARITY", async () =>
{
    var dbLex = Db("x2_hybrid_lex");
    var dbFts = Db("x2_hybrid_fts");
    await using var repoLex = new SqliteIndexRepository(dbLex);
    await using var repoFts = new SqliteIndexRepository(dbFts);
    await repoLex.InitializeAsync();
    await repoFts.InitializeAsync();

    // High-DF terms (>=60): 医院, 方案, 架构, clinical, governance
    // Low-DF terms (<60): 大模型 (52), 五乙 (52), interoperability (52), review (12)
    var baseBatch = new List<IndexedFile>(140);
    for (int i = 0; i < 140; i++)
    {
        string text = i switch
        {
            < 12 => $"医院 方案 架构 大模型 五乙 clinical interoperability review governance target_{i:D3}",
            < 52 => $"医院 方案 架构 大模型 五乙 clinical interoperability governance mid_{i:D3}",
            < 60 => $"医院 方案 架构 clinical governance sub_{i:D3}",
            _ => $"医院 方案 架构 clinical governance background_{i:D3}"
        };
        baseBatch.Add(SampleFile($"C:/x2/doc_{i:D3}.txt", text));
    }
    await repoLex.UpsertFilesBatchAsync(baseBatch);
    await repoFts.UpsertFilesBatchAsync(baseBatch);
    Check(await repoLex.RefreshLexBinAsync(minDf: 60), "RefreshLexBinAsync(minDf: 60) must succeed.");

    // Add delta segment (rowid > MaxIndexedSegId) matching all terms with high term frequency.
    var deltaDoc = SampleFile("C:/x2/doc_delta.txt",
        "医院 医院 五乙 五乙 五乙 clinical clinical interoperability interoperability review delta_marker");
    await repoLex.UpsertFilesBatchAsync([deltaDoc]);
    await repoFts.UpsertFilesBatchAsync([deltaDoc]);

    var svcLex = new SearchService(repoLex, null, _ => true);
    var svcFts = new SearchService(repoFts, null, _ => true);

    // Warm headerCache on both repos.
    _ = await svcLex.SearchAsync(new("background", Limit: 5, Mode: SearchMode.Keyword));
    _ = await svcFts.SearchAsync(new("background", Limit: 5, Mode: SearchMode.Keyword));

    // 1) Mixed high-DF ('医院', 'clinical') + low-DF ('五乙', 'interoperability') AND (53 >= tierTarget=48) + delta inclusion.
    SearchStageTrace tAnd;
    SearchResponse rLexAnd;
    using (SearchDiagnosticsContext.BeginScope(out tAnd))
    {
        rLexAnd = await svcLex.SearchAsync(new("医院 五乙 clinical interoperability", Limit: 60, Mode: SearchMode.Keyword));
    }
    var rFtsAnd = await svcFts.SearchAsync(new("医院 五乙 clinical interoperability", Limit: 60, Mode: SearchMode.Keyword));
    Check(tAnd.FindWordsBranch == "lexbin_hybrid_and", $"Expected lexbin_hybrid_and, got {tAnd.FindWordsBranch}.");
    Check(rLexAnd.Hits.Count == rFtsAnd.Hits.Count && rLexAnd.Hits.Any(h => h.Path == "C:/x2/doc_delta.txt"),
        $"Mixed AND + delta parity mismatch: lex={rLexAnd.Hits.Count}, fts={rFtsAnd.Hits.Count}.");
    for (int i = 0; i < Math.Min(20, rLexAnd.Hits.Count); i++)
        Check(rLexAnd.Hits[i].Path == rFtsAnd.Hits[i].Path, $"Mixed AND rank {i}: lex={rLexAnd.Hits[i].Path} vs fts={rFtsAnd.Hits[i].Path}");

    // 2) 6+ term long-sentence: only 13 docs match all 8 terms (< tierTarget 48), >= 53 match selective pairs.
    SearchStageTrace tLong;
    SearchResponse rLexLong;
    using (SearchDiagnosticsContext.BeginScope(out tLong))
    {
        rLexLong = await svcLex.SearchAsync(new("医院 方案 架构 大模型 五乙 clinical interoperability review", Limit: 20, Mode: SearchMode.Keyword));
    }
    var rFtsLong = await svcFts.SearchAsync(new("医院 方案 架构 大模型 五乙 clinical interoperability review", Limit: 20, Mode: SearchMode.Keyword));
    Check(tLong.FindWordsBranch == "lexbin_selective_pairs", $"Expected lexbin_selective_pairs, got {tLong.FindWordsBranch}.");
    Check(rLexLong.Hits.Count == rFtsLong.Hits.Count && rLexLong.Hits.Count >= 12,
        $"LongSentence parity count mismatch: lex={rLexLong.Hits.Count}, fts={rFtsLong.Hits.Count}.");
    for (int i = 0; i < Math.Min(10, rLexLong.Hits.Count); i++)
        Check(rLexLong.Hits[i].Path == rFtsLong.Hits[i].Path, $"LongSentence top-{i} mismatch: lex={rLexLong.Hits[i].Path} vs fts={rFtsLong.Hits[i].Path}");
});

await Test("X3-SUBQUERY-ANCHOR-EXCERPT-CACHE-INVALIDATION", async () =>
{
    var dbPath = Db("x3_caches");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();

    var a1 = new SourceAnchor(new SourceLocation("pdf-page", Page: 3), "body");
    var a2 = new SourceAnchor(new SourceLocation("pdf-page", Page: 9), "body");
    var batch = new List<IndexedFile>();
    for (int i = 0; i < 12; i++)
    {
        string text = i == 0 ? "医院 架构 五乙 v1excerpt" : $"医院 架构 background {i}";
        batch.Add(new IndexedFile(0, $"C:/x3/doc_{i:D2}.pdf", "pdf", 100, 1, "done", null, null,
            [new IndexSegment("chunk", "text", i == 0 ? 3 : 1, null, text, Source: i == 0 ? a1 : null)]));
    }
    await repo.UpsertFilesBatchAsync(batch);
    Check(await repo.RefreshLexBinAsync(minDf: 6), "RefreshLexBinAsync(minDf: 6) must succeed.");

    var svc = new SearchService(repo, null, _ => true);
    _ = await svc.SearchAsync(new("background", Limit: 5, Mode: SearchMode.Keyword));

    var r1 = await svc.SearchAsync(new("医院 五乙", Limit: 5, Mode: SearchMode.Keyword));
    Check(r1.Hits.Count >= 1 && r1.Hits[0].Path == "C:/x3/doc_00.pdf"
        && r1.Hits[0].Source?.Location.Page == 3
        && (r1.Hits[0].Excerpt?.Contains("v1excerpt") ?? false),
        $"Expected doc_00 page=3 with v1excerpt, got count={r1.Hits.Count}, path={r1.Hits.FirstOrDefault()?.Path}, page={r1.Hits.FirstOrDefault()?.Source?.Location.Page}, excerpt={r1.Hits.FirstOrDefault()?.Excerpt}");

    // Repeat query hits subquery + anchor + segment row caches cleanly.
    var r2 = await svc.SearchAsync(new("医院 五乙", Limit: 5, Mode: SearchMode.Keyword));
    Check(r2.Hits.Count >= 1 && r2.Hits[0].Path == "C:/x3/doc_00.pdf" && r2.Hits[0].Source?.Location.Page == 3,
        "Repeated cached query must return identical anchor.");

    // Mutate file 0 -> must invalidate subquery, anchor, and segment row caches immediately.
    await repo.UpsertFilesBatchAsync([
        new IndexedFile(0, "C:/x3/doc_00.pdf", "pdf", 100, 2, "done", null, null,
            [new IndexSegment("chunk", "text", 9, null, "医院 架构 五乙 v2updated", Source: a2)])
    ]);
    var r3 = await svc.SearchAsync(new("医院 五乙", Limit: 5, Mode: SearchMode.Keyword));
    Check(r3.Hits.Count >= 1 && r3.Hits[0].Path == "C:/x3/doc_00.pdf"
        && r3.Hits[0].Source?.Location.Page == 9
        && (r3.Hits[0].Excerpt?.Contains("v2updated") ?? false),
        $"Expected invalidated updated page=9 with v2updated, got page={r3.Hits.FirstOrDefault()?.Source?.Location.Page}, excerpt={r3.Hits.FirstOrDefault()?.Excerpt}");

    await repo.DeleteFileAsync("C:/x3/doc_00.pdf");
    var r4 = await svc.SearchAsync(new("医院 五乙", Limit: 5, Mode: SearchMode.Keyword));
    Check(!r4.Hits.Any(h => h.Path == "C:/x3/doc_00.pdf"),
        $"Expected doc_00.pdf absent after delete, got {r4.Hits.FirstOrDefault(h => h.Path == "C:/x3/doc_00.pdf")?.Path}");
});

await Test("X1B-PORTER-STEMMER-AND-BOUNDED-LOWDF-PULL", async () =>
{
    // 1. Live SQLite FTS5 Porter parity check across 110+ words
    string[] words = [
        "clinical", "hospital", "architecture", "decision", "governance", "evaluation", "implementation",
        "interoperability", "transformation", "artificial", "intelligence", "enterprise", "management",
        "systems", "supporting", "running", "studies", "babies", "ponies", "ties", "caresses", "cats",
        "agreed", "plastered", "bled", "motoring", "conflated", "troubled", "sized", "hopping", "tanned",
        "falling", "hissing", "fizzed", "failing", "filing", "happy", "sky", "relational", "conditional",
        "rational", "valenci", "hesitanci", "digitizer", "conformabli", "radicalli", "differentli",
        "vileli", "analogousli", "vietnamization", "predication", "operator", "feudalism", "decisiveness",
        "hopefulness", "callousness", "formaliti", "sensitiviti", "sensibiliti", "triplicate", "formative",
        "formalize", "electriciti", "electrical", "hopeful", "goodness", "revival", "allowance", "inference",
        "airliner", "gyroscopic", "adjustable", "defensible", "irritant", "replacement", "adjustment",
        "dependent", "adoption", "homologou", "communism", "activate", "angulariti", "homologous", "effective",
        "bowdlerize", "probate", "rate", "cease", "controll", "roll", "generated", "generation", "medical",
        "healthcare", "digital", "strategy", "strategic", "strategies", "analytics", "analysis", "diagnoses",
        "diagnosis", "diagnostic", "electronic", "quality", "security", "privacy", "compliance", "semantic",
        "embedding", "language", "workflow", "benchmark", "platforms", "integration", "patients"
    ];
    using (var ftsDb = Open(":memory:"))
    {
        Sql(ftsDb, "CREATE VIRTUAL TABLE t USING fts5(x, tokenize='porter unicode61')");
        Sql(ftsDb, "CREATE VIRTUAL TABLE v USING fts5vocab(t, row)");
        foreach (string w in words)
        {
            Sql(ftsDb, "DELETE FROM t");
            using var ins = ftsDb.CreateCommand();
            ins.CommandText = "INSERT INTO t VALUES ($w)";
            ins.Parameters.AddWithValue("$w", w);
            ins.ExecuteNonQuery();
            string sqlStem = (Scalar(ftsDb, "SELECT term FROM v LIMIT 1") as string) ?? "";
            string csStem = Fts5PorterStemmer.StemAscii(w);
            Check(csStem == sqlStem, $"Porter stem mismatch for '{w}': Fts5PorterStemmer='{csStem}' vs SQLite='{sqlStem}'.");
        }
    }

    // 2. English stemmed LexBin fast path ('clinical hospital' hits stemmed 'clinic' + 'hospit' in .lexbin)
    var dbPath = Db("x1b_porter_and_cap");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var baseBatch = Enumerable.Range(0, 65).Select(i =>
        new IndexedFile(0, $"C:/x1b/eng_{i:D3}.txt", "doc", 64, 1, "done", null, null,
            [new IndexSegment("chunk", "text", 1, null, $"clinical hospital architecture interoperability item {i}")])).ToArray();
    await repo.UpsertFilesBatchAsync(baseBatch);
    Check(await repo.RefreshLexBinAsync(minDf: 50), "RefreshLexBinAsync(minDf: 50) must succeed.");
    await repo.WarmSearchCachesIfReadyAsync();

    var svc = new SearchService(repo, null, _ => true);
    SearchStageTrace tSingle;
    using (SearchDiagnosticsContext.BeginScope(out tSingle))
    {
        var rs = await svc.SearchAsync(new("clinical", Limit: 10, Mode: SearchMode.Keyword));
        Check(rs.Hits.Count == 10, $"Expected 10 clinical hits, got {rs.Hits.Count}.");
    }
    Check(tSingle.FindWordsBranch == "lexbin_single", $"Expected lexbin_single for 'clinical', got {tSingle.FindWordsBranch}.");

    SearchStageTrace tAnd;
    using (SearchDiagnosticsContext.BeginScope(out tAnd))
    {
        var ra = await svc.SearchAsync(new("clinical hospital", Limit: 10, Mode: SearchMode.Keyword));
        Check(ra.Hits.Count == 10, $"Expected 10 'clinical hospital' hits, got {ra.Hits.Count}.");
    }
    Check(tAnd.FindWordsBranch == "lexbin_and", $"Expected lexbin_and for 'clinical hospital', got {tAnd.FindWordsBranch}.");

    // 3. Bounded PullLowDfTerm safety cap: delta term exceeding MinDf + 1024 cleanly falls back to FTS5 without failing
    var deltaBatch = Enumerable.Range(0, 1150).Select(i =>
        new IndexedFile(0, $"C:/x1b/delta_{i:D4}.txt", "doc", 64, 2, "done", null, null,
            [new IndexSegment("chunk", "text", 1, null, i == 0 ? "clinical overspilltoken overspilltoken overspilltoken" : $"clinical overspilltoken row {i}")])).ToArray();
    await repo.UpsertFilesBatchAsync(deltaBatch);
    await repo.WarmSearchCachesIfReadyAsync();
    SearchStageTrace tCap;
    using (SearchDiagnosticsContext.BeginScope(out tCap))
    {
        var rc = await svc.SearchAsync(new("clinical overspilltoken", Limit: 10, Mode: SearchMode.Keyword));
        Check(rc.Hits.Count == 10 && rc.Hits[0].Path == "C:/x1b/delta_0000.txt",
            $"Expected full FTS5 fallback with delta_0000 first, got count={rc.Hits.Count}, top={rc.Hits.FirstOrDefault()?.Path}");
    }
    Check(tCap.FindWordsBranch == "fts_and", $"Expected bounded PullLowDfTerm fallback to fts_and, got {tCap.FindWordsBranch}.");
});

await Test("X1C-LEXBIN-NON-IDEMPOTENT-PORTER-PREIMAGE", async () =>
{
    string[] nonIdempStems = [
        "decis", "interoper", "enterpris", "respons", "databas", "diseas", "increas",
        "becaus", "purpos", "signific", "financi", "profession", "overal", "consider"
    ];
    using (var ftsDb = Open(":memory:"))
    {
        Sql(ftsDb, "CREATE VIRTUAL TABLE t USING fts5(x, tokenize='porter unicode61')");
        Sql(ftsDb, "CREATE VIRTUAL TABLE v USING fts5vocab(t, row)");
        foreach (string stem in nonIdempStems)
        {
            string? preimage = Fts5PorterStemmer.FindFtsQueryPreimage(stem);
            Check(!string.IsNullOrEmpty(preimage), $"Missing preimage for stem '{stem}'.");
            Sql(ftsDb, "DELETE FROM t");
            using var ins = ftsDb.CreateCommand();
            ins.CommandText = "INSERT INTO t VALUES ($w)";
            ins.Parameters.AddWithValue("$w", preimage!);
            ins.ExecuteNonQuery();
            string sqlStem = (Scalar(ftsDb, "SELECT term FROM v LIMIT 1") as string) ?? "";
            Check(sqlStem == stem, $"Preimage '{preimage}' did not stem back to '{stem}' under SQLite FTS5 (got '{sqlStem}').");
        }
    }

    var dbLex = Db("x1c_preimage_lex");
    var dbFts = Db("x1c_preimage_fts");
    await using var repoLex = new SqliteIndexRepository(dbLex);
    await using var repoFts = new SqliteIndexRepository(dbFts);
    await repoLex.InitializeAsync();
    await repoFts.InitializeAsync();

    var docs = Enumerable.Range(0, 65).Select(i =>
    {
        int repeats = (i % 7) + 1;
        string extra = string.Join(' ', Enumerable.Repeat("decision interoperability enterprise", repeats));
        return SampleFile($"C:/x1c/doc_{i:D3}.txt",
            $"clinical decision support interoperability enterprise response database {extra} item_{i}");
    }).ToArray();
    await repoLex.UpsertFilesBatchAsync(docs);
    await repoFts.UpsertFilesBatchAsync(docs);
    Check(await repoLex.RefreshLexBinAsync(minDf: 50), "RefreshLexBinAsync(minDf: 50) must succeed.");
    await repoLex.WarmSearchCachesIfReadyAsync();
    await repoFts.WarmSearchCachesIfReadyAsync();

    var svcLex = new SearchService(repoLex, null, _ => true);
    var svcFts = new SearchService(repoFts, null, _ => true);

    foreach (string q in new[] { "clinical decision support", "interoperability enterprise" })
    {
        SearchStageTrace tr;
        SearchResponse rl;
        using (SearchDiagnosticsContext.BeginScope(out tr))
        {
            rl = await svcLex.SearchAsync(new(q, Limit: 20, Mode: SearchMode.Keyword));
        }
        var rf = await svcFts.SearchAsync(new(q, Limit: 20, Mode: SearchMode.Keyword));
        Check(tr.FindWordsBranch == "lexbin_and", $"Expected lexbin_and for '{q}', got {tr.FindWordsBranch}.");
        Check(rl.Hits.Count >= 10 && rl.Hits.Count == rf.Hits.Count,
            $"Parity count mismatch for '{q}': lex={rl.Hits.Count} vs fts={rf.Hits.Count}.");
        for (int i = 0; i < 10; i++)
            Check(rl.Hits[i].Path == rf.Hits[i].Path, $"Top-{i} mismatch for '{q}': lex={rl.Hits[i].Path} vs fts={rf.Hits[i].Path}.");
    }
});

await Test("X5-ADAPTIVE-ANN-AND-HYDRATION-ORDER", async () =>
{
    var dbPath = Db("x5_hydration_order");
    await using var repo = new SqliteIndexRepository(dbPath);
    await repo.InitializeAsync();
    var batch = Enumerable.Range(0, 95).Select(i =>
    {
        var anchor = new SourceAnchor(new SourceLocation("pdf-page", Page: (i % 15) + 1), "body");
        return new IndexedFile(0, $"C:/x5/file_{i:D3}.pdf", "pdf", 128, 100 + i, "done", null, null,
            [new IndexSegment("page", "text", (i % 15) + 1, null, $"医院 临床 决策 支持 评分 rank_{(95 - i):D2}", Source: anchor)]);
    }).ToArray();
    await repo.UpsertFilesBatchAsync(batch);
    Check(await repo.RefreshLexBinAsync(minDf: 50), "RefreshLexBinAsync(minDf: 50) must succeed.");
    await repo.WarmSearchCachesIfReadyAsync();

    var svc = new SearchService(repo, null, _ => true);
    var res60 = await svc.SearchAsync(new("医院 临床 决策", Limit: 60, Mode: SearchMode.Keyword));
    Check(res60.Hits.Count == 60, $"Expected 60 hits with tightened wordLimit headroom, got {res60.Hits.Count}.");
    Check(res60.Hits.All(h => h.Source is not null && h.Source.Location.Page is >= 1 and <= 15),
        "Every Limit=60 hit must carry its sorted file_anchors page location.");
});

await Test("X6-REDTEAM-SECURITY-AND-COHERENCE", async () =>
{
    // 1. Crafted overflow & out-of-bounds .lexbin headers / blocks must never throw or AV
    var overflowPath = Path.Combine(root, "x6_overflow.lexbin");
    var validDb = Db("x6_valid_base");
    await using (var baseRepo = new SqliteIndexRepository(validDb))
    {
        await baseRepo.InitializeAsync();
        await baseRepo.UpsertFilesBatchAsync(Enumerable.Range(0, 12).Select(i =>
            SampleFile($"C:/x6v/d_{i:D2}.txt", "alpha beta gamma hospital")).ToArray());
        Check(await baseRepo.RefreshLexBinAsync(minDf: 4), "Base RefreshLexBinAsync must succeed.");
    }
    byte[] goodBytes = File.ReadAllBytes(validDb + ".lexbin");

    // 1a. footerOffset integer overflow (long.MaxValue - 4)
    byte[] ovFooter = (byte[])goodBytes.Clone();
    BitConverter.GetBytes(long.MaxValue - 4L).CopyTo(ovFooter, 64);
    File.WriteAllBytes(overflowPath, ovFooter);
    Check(!LexBinIndex.TryOpen(overflowPath, out _), "Overflow footerOffset must fail TryOpen.");

    // 1b. Huge termCount DoS OOM guard
    byte[] ovTerms = (byte[])goodBytes.Clone();
    BitConverter.GetBytes(int.MaxValue).CopyTo(ovTerms, 40);
    File.WriteAllBytes(overflowPath, ovTerms);
    Check(!LexBinIndex.TryOpen(overflowPath, out _), "Excessive termCount must fail TryOpen before dict alloc.");

    // 1c. Overflowing postingsByteLen in directory entry
    long dirOff = BitConverter.ToInt64(goodBytes, 48);
    byte[] ovPost = (byte[])goodBytes.Clone();
    ushort firstTermLen = BitConverter.ToUInt16(ovPost, (int)dirOff + 1);
    int firstEntryMeta = (int)dirOff + 3 + firstTermLen;
    BitConverter.GetBytes(long.MaxValue).CopyTo(ovPost, firstEntryMeta + 52);
    File.WriteAllBytes(overflowPath, ovPost);
    Check(!LexBinIndex.TryOpen(overflowPath, out _), "Overflow postingsByteLen must fail TryOpen.");

    // 1d. Mutated BlockHeader (Count > BlockSize and runaway LEB128) must be safely rejected without AV
    long firstBlocksOff = BitConverter.ToInt64(goodBytes, firstEntryMeta + 36);
    long firstPostOff = BitConverter.ToInt64(goodBytes, firstEntryMeta + 44);
    byte[] badBlk = (byte[])goodBytes.Clone();
    BitConverter.GetBytes((ushort)255).CopyTo(badBlk, (int)firstBlocksOff + 12); // Count = 255 > 128
    badBlk[firstPostOff] = 0x80; // unterminated varint if ever reached
    var badBlkPath = Path.Combine(root, "x6_bad_blk.lexbin");
    File.WriteAllBytes(badBlkPath, badBlk);
    if (LexBinIndex.TryOpen(badBlkPath, out var badLex) && badLex is not null)
    {
        using (badLex)
        {
            _ = badLex.QuerySingleTerm(LexBinIndex.ColGroupNameBody, "alpha", 5000);
            _ = badLex.QueryConjunctionBmwArray([(LexBinIndex.ColGroupNameBody, "alpha"), (LexBinIndex.ColGroupNameBody, "beta")], 50);
            badLex.IntersectSegIds(LexBinIndex.ColGroupNameBody, "alpha", [1L, 2L, 3L], _ => { });
            _ = badLex.IntersectSegIdsWithScores(LexBinIndex.ColGroupNameBody, "alpha", [1L, 2L], [1.0, 1.0]);
        }
    }

    // 2. External writer mutation invalidates readOnly LexHydrationCache via PRAGMA data_version
    var extDb = Db("x6_external_coherence");
    var extA1 = new SourceAnchor(new SourceLocation("pdf-page", Page: 4), "body");
    var extA2 = new SourceAnchor(new SourceLocation("pdf-page", Page: 12), "body");
    await using var writerRepo = new SqliteIndexRepository(extDb);
    await writerRepo.InitializeAsync();
    await writerRepo.UpsertFilesBatchAsync([
        new IndexedFile(0, "C:/x6e/ext.pdf", "pdf", 128, 1, "done", null, null,
            [new IndexSegment("chunk", "text", 4, null, "x6exttoken v1_external", Source: extA1)])
    ]);

    await using var roRepo = new SqliteIndexRepository(extDb, readOnly: true);
    await roRepo.InitializeAsync();
    await roRepo.WarmSearchCachesIfReadyAsync();
    var roSvc = new SearchService(roRepo, null, _ => true);
    var rExt1 = await roSvc.SearchAsync(new("x6exttoken", Limit: 5, Mode: SearchMode.Keyword));
    Check(rExt1.Hits.Count == 1 && rExt1.Hits[0].Source?.Location.Page == 4
        && (rExt1.Hits[0].Excerpt?.Contains("v1_external") ?? false),
        "readOnly initial hit mismatch.");

    await writerRepo.UpsertFilesBatchAsync([
        new IndexedFile(0, "C:/x6e/ext.pdf", "pdf", 128, 2, "done", null, null,
            [new IndexSegment("chunk", "text", 12, null, "x6exttoken v2_external", Source: extA2)])
    ]);
    var rExt2 = await roSvc.SearchAsync(new("x6exttoken", Limit: 5, Mode: SearchMode.Keyword));
    Check(rExt2.Hits.Count == 1 && rExt2.Hits[0].Source?.Location.Page == 12
        && (rExt2.Hits[0].Excerpt?.Contains("v2_external") ?? false),
        $"readOnly cache failed to invalidate after external write: page={rExt2.Hits.FirstOrDefault()?.Source?.Location.Page}, ex={rExt2.Hits.FirstOrDefault()?.Excerpt}");

    // 3. InspectLexBinIdleMaintenanceNeededAsync detects deletions (< MaxDeltaSegSpan)
    var delDb = Db("x6_delete_detect");
    await using var delRepo = new SqliteIndexRepository(delDb);
    await delRepo.InitializeAsync();
    await delRepo.UpsertFilesBatchAsync(Enumerable.Range(0, 3005).Select(i =>
        SampleFile($"C:/x6d/f_{i:D4}.txt", "commonword token")).ToArray());
    Check(await delRepo.RefreshLexBinAsync(), "RefreshLexBinAsync on 3005 segs must succeed.");
    Check(!await delRepo.InspectLexBinIdleMaintenanceNeededAsync(), "Clean .lexbin must report maintenance not needed.");
    await delRepo.DeleteFileAsync("C:/x6d/f_0000.txt");
    Check(await delRepo.InspectLexBinIdleMaintenanceNeededAsync(), "Deleting a file must mark .lexbin idle rebuild needed.");
});

await Test("M3-EMBEDDING-CACHE-SCHEMA-AND-ROUNDTRIP preserves schema validation, profile isolation, and read-only safety", async () =>
{
    var cacheDb = Db("m3_embedding_cache");
    var hashA = SHA256.HashData("prompt-alpha"u8);
    var hashB = SHA256.HashData("prompt-beta"u8);
    var vecA = Enumerable.Range(0, 768).Select(i => i == 0 ? 1.0f : 0.0f).ToArray();
    var blobA = VectorContract.QuantizeInt8(vecA);

    await using (var rwRepo = new SqliteIndexRepository(cacheDb))
    {
        await rwRepo.InitializeAsync();
        await rwRepo.UpsertEmbeddingCacheAsync("profile-1", [(hashA, blobA)]);

        var hit1 = await rwRepo.ReadEmbeddingCacheAsync("profile-1", [hashA, hashB]);
        Check(hit1.Count == 1 && hit1.ContainsKey(Convert.ToHexString(hashA)),
            $"Expected 1 cache hit for profile-1 hashA, got count={hit1.Count}.");
        var decoded = VectorContract.DequantizeInt8(hit1[Convert.ToHexString(hashA)]);
        Check(Math.Abs(decoded[0] - 1.0f) < 1e-4f, "Cached quantized vector failed round-trip parity.");

        var isoMiss = await rwRepo.ReadEmbeddingCacheAsync("profile-2", [hashA]);
        Check(isoMiss.Count == 0, "Embedding cache must be strictly scoped by profile_id.");
    }

    // Reopen ValidateSchema with embedding_cache populated & verify read-only ignores writes cleanly
    await using (var roRepo = new SqliteIndexRepository(cacheDb, readOnly: true))
    {
        await roRepo.InitializeAsync();
        var hitRo = await roRepo.ReadEmbeddingCacheAsync("profile-1", [hashA]);
        Check(hitRo.Count == 1, "ReadOnly repo must read existing embedding_cache.");
        await roRepo.UpsertEmbeddingCacheAsync("profile-1", [(hashB, blobA)]);
        Check((await roRepo.ReadEmbeddingCacheAsync("profile-1", [hashB])).Count == 0,
            "ReadOnly repo must never mutate embedding_cache.");
    }

    // Legacy Schema5 DB without embedding_cache table returns empty cleanly on readOnly
    string legacyPath = Db("m3_legacy_no_cache");
    CreateLegacy(legacyPath);
    await using (var legacyRo = new SqliteIndexRepository(legacyPath, readOnly: true))
    {
        await legacyRo.InitializeAsync();
        var legacyRead = await legacyRo.ReadEmbeddingCacheAsync("profile-1", [hashA]);
        Check(legacyRead.Count == 0, "Legacy DB lacking embedding_cache table must return empty gracefully.");
    }
});

await Test("M4-OCR-CACHE-SCHEMA-AND-ROUNDTRIP preserves schema validation, profile isolation, and read-only safety", async () =>
{
    var ocrDb = Db("m4_ocr_cache");
    var fileSha = SHA256.HashData("pdf-or-image-bytes"u8);
    var region = new OcrTextRegion(0, 0.1, 0.2, 0.5, 0.05, "临床决策支持系统");

    await using (var rwRepo = new SqliteIndexRepository(ocrDb))
    {
        await rwRepo.InitializeAsync();
        await rwRepo.UpsertOcrCacheAsync(fileSha, "ocr-prof-v1", [
            new CachedOcrPage(1, "临床决策支持系统", [region], false),
            new CachedOcrPage(2, "", [], false)
        ]);

        var hits = await rwRepo.ReadOcrCacheAsync(fileSha, "ocr-prof-v1", [1, 2, 3]);
        Check(hits.Count == 2 && hits[1].Text == "临床决策支持系统" && hits[1].Regions.Count == 1
            && hits[2].Text == "" && !hits.ContainsKey(3),
            "Expected exact page-scoped ocr_cache round-trip.");

        var profMiss = await rwRepo.ReadOcrCacheAsync(fileSha, "ocr-prof-v2", [1]);
        Check(profMiss.Count == 0, "ocr_cache must be strictly isolated by model_profile.");
    }

    await using (var roRepo = new SqliteIndexRepository(ocrDb, readOnly: true))
    {
        await roRepo.InitializeAsync();
        var roHits = await roRepo.ReadOcrCacheAsync(fileSha, "ocr-prof-v1", [1]);
        Check(roHits.Count == 1, "ReadOnly repo must read existing ocr_cache.");
        await roRepo.UpsertOcrCacheAsync(fileSha, "ocr-prof-v1", [new CachedOcrPage(3, "ignored", [], false)]);
        Check((await roRepo.ReadOcrCacheAsync(fileSha, "ocr-prof-v1", [3])).Count == 0,
            "ReadOnly repo must never mutate ocr_cache.");
    }
});

Console.WriteLine($"RESULT passed={passed} failed={failed} synthetic={root}");
if (failed == 0 && Environment.GetEnvironmentVariable("WINSIGHT_KEEP_TEST_ARTIFACTS") != "1")
{
    SqliteConnection.ClearAllPools();
    CleanupSyntheticRoot(root);
await Test("WAVE2-RETRIEVAL-INTELLIGENCE-REGRESSIONS", async () =>
{
    // 1. QueryIntentClassifier: domain slash pairs and calendar years must NOT disable reranking
    var drgIntent = QueryIntentClassifier.Classify("DRG/DIP 支付改革", null, ["drg", "dip", "支付", "改革"]);
    Check(drgIntent.Intent != QueryIntentKind.PathOrFilename, $"DRG/DIP misclassified as {drgIntent.Intent}");
    var yearIntent = QueryIntentClassifier.Classify("2026 预算", null, ["2026", "预算"]);
    Check(yearIntent.Intent != QueryIntentKind.IdentifierCode, $"2026 预算 misclassified as {yearIntent.Intent}");
    var pathIntent = QueryIntentClassifier.Classify(@"C:\docs\report.pdf", null, ["report"]);
    Check(pathIntent.Intent == QueryIntentKind.PathOrFilename, $"Explicit path misclassified as {pathIntent.Intent}");

    // 2. SearchText: CamelCase identifier splitting and preserved symbol tokens
    var idToks = SearchText.SplitIdentifierSubwords("getUserName");
    Check(idToks.Contains("get") && idToks.Contains("user") && idToks.Contains("name"),
        $"Expected CamelCase subwords for getUserName, got [{string.Join(",", idToks)}]");
    var exactId = SearchText.Identifier("quantize_row_q8_0_ref");
    Check(exactId is not null && exactId.SequenceEqual(["quantize", "row", "q8", "0", "ref"]),
        $"Expected exact FTS5 phrase tokens for quantize_row_q8_0_ref, got [{string.Join(",", exactId ?? [])}]");
    var syms = SearchText.ExtractPreservedSymbols("C++ v1.5.17 GB/T 39725 DRG/DIP");
    Check(syms.Contains("C++") && syms.Contains("v1.5.17") && syms.Contains("GB/T 39725") && syms.Contains("DRG/DIP"),
        $"Expected preserved symbols, got [{string.Join(",", syms)}]");

    // 3. DocumentVersionGrouper: exempt code files, periodic date reports, and heterogeneous same-name files across dirs
    var date1 = DocumentVersionGrouper.ExtractFamily(@"C:\r\门诊运营日报_20260101.xlsx");
    var date2 = DocumentVersionGrouper.ExtractFamily(@"C:\r\门诊运营日报_20260102.xlsx");
    Check(date1.CanonicalStem != date2.CanonicalStem && !date1.HasVersionOrCopySuffix,
        "Pure periodic date series must NOT fold together.");

    var code1 = DocumentVersionGrouper.ExtractFamily(@"C:\src\handler_v1.cs");
    var code2 = DocumentVersionGrouper.ExtractFamily(@"C:\src\handler_v2.cs");
    Check(code1.CanonicalStem != code2.CanonicalStem && !code1.HasVersionOrCopySuffix,
        "Code files must NOT fold together.");

    var att1 = DocumentVersionGrouper.ExtractFamily(@"C:\r\附件(1).pdf");
    var att2 = DocumentVersionGrouper.ExtractFamily(@"C:\r\附件(2).pdf");
    Check(att1.CanonicalStem != att2.CanonicalStem, "Numbered attachments must NOT fold together.");

    var dirA = Path.Combine(root, "w2-dedup-a");
    var dirB = Path.Combine(root, "w2-dedup-b");
    Directory.CreateDirectory(dirA);
    Directory.CreateDirectory(dirB);
    string readmeA = Path.Combine(dirA, "README.md");
    string readmeB = Path.Combine(dirB, "README.md");
    await File.WriteAllTextAsync(readmeA, "# Alpha Service Documentation\nUnique content for Alpha repository.");
    await File.WriteAllTextAsync(readmeB, "# Beta Pipeline Architecture!\nCompletely different Beta content..");
    var dedupIn = new[]
    {
        (Id: 1L, Path: readmeA, Size: new FileInfo(readmeA).Length, Score: 1.0, Mtime: 10.0),
        (Id: 2L, Path: readmeB, Size: new FileInfo(readmeB).Length, Score: 0.99, Mtime: 9.0)
    };
    var dedupOut = DocumentVersionGrouper.ApplyCrossDirectoryDuplicateFolding(
        dedupIn, x => x.Id, x => x.Path, x => x.Size, x => x.Score, x => x.Mtime, false);
    Check(dedupOut[0].Id == 1L && dedupOut[1].Id == 2L, "Cross-dir dedup must preserve distinct files with same name.");

    // 4. InferenceHostReranker: continuous Chinese query locates matching snippet well past offset 0
    string longDoc = new string('封', 500) + "这里是关于电子病历六级评审的关键核心内容段落" + new string('尾', 300);
    var cand = new RerankCandidate(1L, @"C:\docs\plan.pdf", "doc", longDoc, "page", 0.85,
        new SourceAnchor(new SourceLocation("pdf_page", Page: 7)));
    string formatted = InferenceHostReranker.FormatCandidateText("电子病历六级评审方案", cand);
    Check(formatted.Contains("[p.7]", StringComparison.Ordinal), $"Expected [p.7] anchor prefix in '{formatted[..Math.Min(80, formatted.Length)]}'");
    Check(formatted.Contains("关键核心内容", StringComparison.Ordinal), "Expected Chinese match window beyond offset 0 in formatted rerank snippet.");

    await Task.CompletedTask;
});

await Test("WAVE3-SIMD-SQ4-GROUP32-LEXBIN-METABIN", async () =>
{
    // 1. True 4-way register-reusing SQ4 dot product matches scalar reference (< 1e-5)
    var rng = new Random(42);
    var v = new byte[4][];
    var s = new float[4];
    for (int k = 0; k < 4; k++)
    {
        v[k] = new byte[CompactVectorIndex.MrlDimension / 2];
        rng.NextBytes(v[k]);
        s[k] = 0.01f * (k + 1);
    }
    var qFloat = new float[CompactVectorIndex.MrlDimension];
    for (int i = 0; i < qFloat.Length; i++) qFloat[i] = (float)(rng.NextDouble() * 2 - 1);
    var qInt16 = new short[CompactVectorIndex.MrlDimension];
    CompactVectorIndex.QuantizeQueryPrefix(qFloat, CompactVectorIndex.MrlDimension, qInt16, out float qScale);
    CompactVectorIndex.DotSq4PreQuantized256_4x(
        v[0], s[0], v[1], s[1], v[2], s[2], v[3], s[3],
        qInt16, qScale, out double d0, out double d1, out double d2, out double d3);
    double[] batch = [d0, d1, d2, d3];
    for (int k = 0; k < 4; k++)
    {
        double single = CompactVectorIndex.DotSq4PreQuantized256(v[k], s[k], qInt16, qScale);
        Check(Math.Abs(batch[k] - single) < 1e-5, $"SQ4 4x mismatch at {k}: batch={batch[k]} single={single}");
    }

    // 2. Group-32 per-block SQ4 preserves high cosine accuracy even with outlier spikes
    var docVec = new float[CompactVectorIndex.MrlDimension];
    for (int i = 0; i < docVec.Length; i++) docVec[i] = (float)(rng.NextDouble() * 0.2 - 0.1);
    docVec[5] = 4.0f; // strong outlier in group 0 only
    var g32 = new byte[CompactVectorIndex.Sq4Block256TotalBytes];
    CompactVectorIndex.QuantizeSq4Group32(docVec, g32);
    double exactDot = 0;
    for (int i = 0; i < docVec.Length; i++) exactDot += docVec[i] * qFloat[i];
    double g32Dot = CompactVectorIndex.DotSq4Group32(g32, qFloat);
    Check(Math.Abs(exactDot - g32Dot) < 0.35, $"Group-32 SQ4 error too large: exact={exactDot:F4}, g32={g32Dot:F4}");

    // 3. SegmentMetaMmap builds atomically and resolves exact segment metadata in O(log N)
    string metaDbPath = Path.Combine(root, "w3-meta.sqlite");
    string metaBinPath = metaDbPath + ".metabin";
    await using (var repo = new SqliteIndexRepository(metaDbPath))
    {
        await repo.InitializeAsync();
        await repo.UpsertFileAsync(new IndexedFile(0, @"C:\w3\a.pdf", "doc", 100, 10, "done", null, null,
            [new IndexSegment("page", "none", 3, 4, "hello world page 3", null)]));
    }
    using (var db = Open(metaDbPath))
    {
        Check(SegmentMetaMmap.BuildFromDatabase(db, null, metaBinPath, 0L, 0UL, CancellationToken.None), "SegmentMetaMmap build failed.");
        long segId = Convert.ToInt64(Scalar(db, "SELECT id FROM segments WHERE kind='page' LIMIT 1"));
        Check(SegmentMetaMmap.TryOpen(metaBinPath, out var metaIdx) && metaIdx is not null, "SegmentMetaMmap open failed.");
        using (var openMeta = metaIdx!)
        {
            Check(openMeta.TryLookup(segId, out long fid, out string kind, out double? loc, out double? locEnd)
                && fid > 0 && kind == "page" && loc == 3.0 && locEnd == 4.0,
                $"SegmentMetaMmap lookup mismatch: fid={fid}, kind={kind}, loc={loc}, locEnd={locEnd}");
            Check(!openMeta.TryLookup(99999999, out _, out _, out _, out _), "Missing segId must return false.");
        }
    }
});

await Test("VECBIN-V6-GROUP32-SIMD-4X-AND-IVF-ROUNDTRIP", async () =>
{
    var rng = new Random(20261226);
    float[] MakeUnit(int dim = CompactVectorIndex.Dimension, bool withOutlier = false)
    {
        var v = new float[dim];
        double sq = 0;
        for (int i = 0; i < v.Length; i++) { float x = (float)(rng.NextDouble() * 2 - 1); v[i] = x; sq += x * x; }
        if (withOutlier) v[0] = (float)(Math.Sqrt(sq) * 3.5);
        sq = 0;
        for (int i = 0; i < v.Length; i++) sq += (double)v[i] * v[i];
        float inv = (float)(1.0 / Math.Sqrt(sq));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }
    (sbyte[] Q, float Scale) Quant(float[] src)
    {
        float maxAbs = src.Max(MathF.Abs);
        float scale = maxAbs / 127f;
        var q = new sbyte[src.Length];
        for (int d = 0; d < q.Length; d++) q[d] = (sbyte)Math.Clamp((int)MathF.Round(src[d] / scale), -127, 127);
        return (q, scale);
    }
    double ScalarGroup32(ReadOnlySpan<byte> block, ReadOnlySpan<short> qInt16, float qScale, int dim)
    {
        int groups = dim / CompactVectorIndex.Sq4GroupSize;
        int scalesBytes = groups * 2;
        double total = 0;
        for (int g = 0; g < groups; g++)
        {
            float sc = (float)System.Buffers.Binary.BinaryPrimitives.ReadHalfLittleEndian(block.Slice(g * 2, 2));
            if (sc == 0f) continue;
            int gDot = 0;
            int bOff = g * 32;
            int pOff = scalesBytes + g * 16;
            for (int j = 0; j < 16; j++)
            {
                byte p = block[pOff + j];
                gDot += ((p & 0x0F) - 8) * qInt16[bOff + j];
                gDot += ((p >> 4) - 8) * qInt16[bOff + 16 + j];
            }
            total += gDot * (double)sc;
        }
        return total * qScale;
    }

    // 1. 256d & 768d Group-32 1x and 4x AVX2 SIMD parity against scalar reference
    var q768F = MakeUnit(768);
    var q768 = new short[768];
    CompactVectorIndex.QuantizeQuery(q768F, q768, out float q768Scale);
    var q256 = new short[256];
    CompactVectorIndex.QuantizeQueryPrefix(q768F, 256, q256, out float q256Scale);

    var blk768 = new byte[4][];
    var blk256 = new byte[4][];
    for (int k = 0; k < 4; k++)
    {
        var vf = MakeUnit(768, withOutlier: k % 2 == 0);
        var (iq, isc) = Quant(vf);
        blk768[k] = new byte[CompactVectorIndex.Sq4Group32ByteStride(768)];
        blk256[k] = new byte[CompactVectorIndex.Sq4Group32ByteStride(256)];
        CompactVectorIndex.QuantizeSq4Group32(iq, isc, 768, blk768[k]);
        CompactVectorIndex.QuantizeSq4Group32(iq, isc, 256, blk256[k]);
        double s768 = CompactVectorIndex.DotSq4Group32PreQuantized768(blk768[k], q768, q768Scale);
        double r768 = ScalarGroup32(blk768[k], q768, q768Scale, 768);
        Check(Math.Abs(s768 - r768) < 1e-5, $"Group32 768d 1x SIMD/scalar mismatch: {s768} vs {r768}");
        double s256 = CompactVectorIndex.DotSq4Group32PreQuantized256(blk256[k], q256, q256Scale);
        double r256 = ScalarGroup32(blk256[k], q256, q256Scale, 256);
        Check(Math.Abs(s256 - r256) < 1e-5, $"Group32 256d 1x SIMD/scalar mismatch: {s256} vs {r256}");
    }
    CompactVectorIndex.DotSq4Group32PreQuantized4x(blk768[0], blk768[1], blk768[2], blk768[3], q768, q768Scale, out var d0, out var d1, out var d2, out var d3);
    double[] got768 = [d0, d1, d2, d3];
    for (int k = 0; k < 4; k++)
    {
        double r = ScalarGroup32(blk768[k], q768, q768Scale, 768);
        Check(Math.Abs(got768[k] - r) < 1e-5, $"Group32 768d 4x SIMD/scalar mismatch k={k}: {got768[k]} vs {r}");
    }
    CompactVectorIndex.DotSq4Group32PreQuantized256_4x(blk256[0], blk256[1], blk256[2], blk256[3], q256, q256Scale, out d0, out d1, out d2, out d3);
    double[] got256 = [d0, d1, d2, d3];
    for (int k = 0; k < 4; k++)
    {
        double r = ScalarGroup32(blk256[k], q256, q256Scale, 256);
        Check(Math.Abs(got256[k] - r) < 1e-5, $"Group32 256d 4x SIMD/scalar mismatch k={k}: {got256[k]} vs {r}");
    }

    // 2. Outlier-heavy fidelity: v6 Group-32 MAE must strictly beat v5 global SQ4 (> 2x better)
    double maeV5 = 0, maeV6 = 0;
    const int nOut = 64;
    for (int i = 0; i < nOut; i++)
    {
        var vf = MakeUnit(768, withOutlier: true);
        var (iq, isc) = Quant(vf);
        double exact = 0;
        for (int d = 0; d < 768; d++) exact += (double)vf[d] * q768F[d];
        var v5Buf = new byte[768 >> 1];
        CompactVectorIndex.QuantizeSq4(iq, isc, 768, v5Buf, out float v5Scale);
        var v6Buf = new byte[CompactVectorIndex.Sq4Group32ByteStride(768)];
        CompactVectorIndex.QuantizeSq4Group32(iq, isc, 768, v6Buf);
        maeV5 += Math.Abs(exact - CompactVectorIndex.DotSq4PreQuantized(v5Buf, v5Scale, q768, q768Scale));
        maeV6 += Math.Abs(exact - CompactVectorIndex.DotSq4Group32PreQuantized768(v6Buf, q768, q768Scale));
    }
    maeV5 /= nOut;
    maeV6 /= nOut;
    Check(maeV6 * 2.0 < maeV5, $"Expected v6 Group-32 outlier MAE ({maeV6:F6}) < 0.5 * v5 MAE ({maeV5:F6}).");

    // 3. Streaming .vecbin v6 build (256d MRL + IVF), mmap reload, calibration cache, ANN recall & Int8 delta mix
    var v6Db = Db("staged_sq4_v6");
    var v6Path = v6Db + ".vecbin";
    await using var repoV6 = new SqliteIndexRepository(v6Db);
    await repoV6.InitializeAsync();
    await repoV6.SetMetaAsync("profile_id", "synthetic-profile-v1");
    await repoV6.SetMetaAsync("vector_encoding", "int8");
    const int docCount = 128;
    var docVecs = new float[docCount][];
    for (int i = 0; i < docCount; i++)
    {
        docVecs[i] = MakeUnit(768, withOutlier: i % 8 == 0);
        await repoV6.UpsertFileAsync(new(0, $"C:/v6/doc_{i}.txt", "doc", 10, i + 1, "done", null, null,
            [new("chunk", "text", 1, 1, $"v6 doc {i}", docVecs[i])]));
    }
    Check(await repoV6.RefreshVecBinAsync(forceStreaming: true, forceV4: false, useSq4: true, useSq4Group32: true),
        "Streaming RefreshVecBinAsync(useSq4Group32: true) must succeed.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(v6Path, out var v6Hdr)
        && v6Hdr.Version == CompactVectorIndex.VecBinVersionV6 && v6Hdr.Count == docCount,
        $"Expected v6 header Count={docCount}, got ver={v6Hdr.Version}, count={v6Hdr.Count}.");

    await using (var roV6 = new SqliteIndexRepository(v6Db, readOnly: true))
    {
        await roV6.InitializeAsync();
        using var snapV6 = await roV6.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, limit: 20, CancellationToken.None);
        Check(snapV6.Vectors is not null && snapV6.Vectors.IsMmapSq4Group32 && !snapV6.Vectors.IsMmapSq4 && snapV6.Vectors.HasMmapFileIndex,
            "v6 .vecbin must expose IsMmapSq4Group32=true, IsMmapSq4=false, HasMmapFileIndex=true.");

        var topHits = SearchService.SemanticCompact(snapV6.Vectors!, snapV6.Headers, docVecs[0], 10, CancellationToken.None, allowAnn: false);
        Check(topHits.Count > 0 && topHits[0].Winners.Any(w => snapV6.Headers.TryGetValue(w.FileId, out var f) && f.Path.EndsWith("doc_0.txt", StringComparison.OrdinalIgnoreCase)),
            "v6 linear mmap search must rank doc_0.txt #1 for its own vector.");

        // CoW clone + live 768d Int8 delta mix
        var clone = snapV6.Vectors!.CloneForMutation();
        var liveFiles = new Dictionary<long, IndexedFile>(snapV6.Headers);
        var deltaFile = new IndexedFile(9001L, "C:/v6/delta.txt", "doc", 10, 999, "done", null, null, []);
        liveFiles[9001L] = deltaFile;
        clone.UpsertHeader(deltaFile);
        var (dq, dsc) = Quant(docVecs[1]);
        clone.Add(9001L, 9001L, 9001UL, clone.InternChannel("text"), dq, dsc);
        var mixed = SearchService.SemanticCompact(clone, liveFiles, docVecs[1], 10, CancellationToken.None, allowAnn: false);
        Check(mixed.Any(g => g.Winners.Any(w => liveFiles.TryGetValue(w.FileId, out var f) && f.Path.EndsWith("delta.txt", StringComparison.OrdinalIgnoreCase))),
            "v6 mixed mmap + Int8 delta search must surface delta.txt.");
    }

    // 4. In-memory TrySaveVecBin v6 with forced IVF threshold
    var memFiles = new Dictionary<long, IndexedFile>();
    var memIdx = new CompactVectorIndex(memFiles);
    byte chId = memIdx.InternChannel("text");
    for (int i = 0; i < 64; i++)
    {
        var f = new IndexedFile(i + 1, $"C:/v6mem/f_{i}.txt", "doc", 10, i + 1, "done", null, null, []);
        memFiles[f.Id] = f;
        memIdx.UpsertHeader(f);
        var (q, sc) = Quant(docVecs[i]);
        memIdx.Add(i + 1, f.Id, (ulong)(i + 1), chId, q, sc);
    }
    var memV6Path = Path.Combine(Path.GetDirectoryName(v6Path)!, "mem_v6.vecbin");
    Check(CompactVectorIndex.TrySaveVecBin(memV6Path, memIdx, "fp-v6-mem", "prof-v6-mem", storedDim: CompactVectorIndex.MrlDimension, forceV4: true, ivfThreshold: 32, useSq4: true, useSq4Group32: true),
        "In-memory TrySaveVecBin v6 with IVF failed.");
    Check(CompactVectorIndex.TryInspectVecBinHeader(memV6Path, out var mv6) && mv6.Version == CompactVectorIndex.VecBinVersionV6,
        $"Expected mem v6 header Version=6, got {mv6.Version}.");
    Check(CompactVectorIndex.TryLoadVecBin(memV6Path, memFiles, "fp-v6-mem", "prof-v6-mem", out var loadedMemV6) && loadedMemV6 is not null && loadedMemV6.IsMmapSq4Group32 && loadedMemV6.HasIvf,
        "In-memory v6 mmap load with IVF failed.");
    try
    {
        var ivfHits = SearchService.SemanticCompact(loadedMemV6!, memFiles, docVecs[5], 10, CancellationToken.None, allowAnn: true);
        Check(ivfHits.Count > 0 && ivfHits.SelectMany(g => g.Winners).Any(w => memFiles.TryGetValue(w.FileId, out var f) && f.Path.EndsWith("f_5.txt", StringComparison.OrdinalIgnoreCase)),
            "v6 IVF ANN search must recall exact vector f_5.txt.");
    }
    finally
    {
        loadedMemV6!.ReleaseMmap();
    }
});

await Test("RETRIEVAL-CONTRACT-V161-FIXES", () =>
{
    // 1. Alpha+digit compound subword preservation
    var stageSubs = SearchText.SplitIdentifierSubwords("Stage2Rescorer");
    Check(stageSubs.Contains("stage2rescorer") && stageSubs.Contains("stage") && stageSubs.Contains("stage2") && stageSubs.Contains("rescorer"),
        $"Expected Stage2Rescorer subwords to include stage2, got [{string.Join(",", stageSubs)}].");
    var shaSubs = SearchText.SplitIdentifierSubwords("Sha256Hash");
    Check(shaSubs.Contains("sha256") && shaSubs.Contains("hash"),
        $"Expected Sha256Hash subwords to include sha256, got [{string.Join(",", shaSubs)}].");
    var camelSubs = SearchText.SplitIdentifierSubwords("getUserName");
    Check(camelSubs.Contains("get") && camelSubs.Contains("user") && camelSubs.Contains("name"),
        $"Expected getUserName unchanged subwords, got [{string.Join(",", camelSubs)}].");

    // 2. Preserved medical/engineering standards & symbols
    var syms = SearchText.ExtractPreservedSymbols("对比 GB/T 39725 与 WS/T 445、YY/T 0664、ICD-10、ICD-11、ISO/IEC 27001 及 C++20 和 C#");
    foreach (var expected in new[] { "GB/T 39725", "WS/T 445", "YY/T 0664", "ICD-10", "ICD-11", "ISO/IEC 27001", "C++20", "C#" })
        Check(syms.Contains(expected, StringComparer.OrdinalIgnoreCase),
            $"Missing preserved symbol '{expected}' in [{string.Join(", ", syms)}].");

    // 3. Explicit version-folding disable cues
    foreach (var q in new[] { "历史版本 医院预算表", "所有版本 招标文件", "查看旧版 门诊流程", "查看全部版本 临床路径", "历次修订 质量手册", "前后版本 对比分析", "revision history architecture doc", "all versions project plan", "old version interface spec" })
        Check(DocumentVersionGrouper.ShouldDisableFolding(q, null),
            $"Expected ShouldDisableFolding=true for '{q}'.");

    // 4. QueryIntentClassifier extensions, identifiers, camelCase & CJK multi-term entity guards
    QueryIntentKind Classify(string q)
    {
        var (lat, cjk) = SearchText.LexicalTerms(q);
        return QueryIntentClassifier.Classify(q, null, lat.Concat(cjk).ToArray()).Intent;
    }

    Check(Classify("qrels-v2.jsonl") == QueryIntentKind.PathOrFilename, $"Expected PathOrFilename for qrels-v2.jsonl, got {Classify("qrels-v2.jsonl")}.");
    Check(Classify("WS445-2014") == QueryIntentKind.IdentifierCode, $"Expected IdentifierCode for WS445-2014, got {Classify("WS445-2014")}.");
    Check(Classify("ICD10-I10") == QueryIntentKind.IdentifierCode, $"Expected IdentifierCode for ICD10-I10, got {Classify("ICD10-I10")}.");
    Check(Classify("Zero-Copy mmap benchmark") != QueryIntentKind.IdentifierCode, "Zero-Copy compound must not classify as IdentifierCode.");
    Check(Classify("PostgreSQL 临床数据仓库 partitioning") is not (QueryIntentKind.PathOrFilename or QueryIntentKind.IdentifierCode),
        "Bilingual PostgreSQL query must remain rerank-eligible.");
    Check(Classify("GraphQL 门急诊统一查询 gateway") is not (QueryIntentKind.PathOrFilename or QueryIntentKind.IdentifierCode),
        "Bilingual GraphQL query must remain rerank-eligible.");
    Check(Classify("OAuth 2.0 医疗单点登录 SSO 集成") is not (QueryIntentKind.PathOrFilename or QueryIntentKind.IdentifierCode),
        "Bilingual OAuth 2.0 query must remain rerank-eligible.");
    Check(Classify("DRG/DIP 支付改革 运营成本") == QueryIntentKind.MultiTermEntity,
        $"Expected MultiTermEntity for 'DRG/DIP 支付改革 运营成本', got {Classify("DRG/DIP 支付改革 运营成本")}.");
    Check(Classify("2025 医院信创替代路线图") == QueryIntentKind.MultiTermEntity,
        $"Expected MultiTermEntity for '2025 医院信创替代路线图', got {Classify("2025 医院信创替代路线图")}.");
    Check(Classify("SQL/NoSQL 病历存储 选型对比") == QueryIntentKind.NaturalLanguageQuestion,
        $"Expected NaturalLanguageQuestion for 'SQL/NoSQL 病历存储 选型对比', got {Classify("SQL/NoSQL 病历存储 选型对比")}.");

    return Task.CompletedTask;
});

await Test("MULTIHOP-BRIDGE-EXTRACTOR-AND-COORDINATOR", async () =>
{
    // 1. Deterministic extraction covers identifiers, citations, filenames, code symbols, and clauses, while excluding query terms & years.
    var det = WinSight.Infrastructure.Search.MultiHop.BridgeSignalExtractor.ExtractDeterministicSignals(
        "上周压测延期 2026",
        [("D:\\docs\\meeting.md", "p.2", "详见 BUG-2026-8841、HT-2025-0892、WS/T 445-2014、《存储扩容评估v4》、dr_metrics_2026.csv、Stage2BlendHelper、第14条 及 2026 年计划")],
        maxSignals: 10);
    var detTerms = det.Select(s => s.Term).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Check(detTerms.Contains("BUG-2026-8841"), "Expected BUG-2026-8841");
    Check(detTerms.Contains("HT-2025-0892"), "Expected HT-2025-0892");
    Check(detTerms.Contains("存储扩容评估v4"), "Expected book-title citation");
    Check(detTerms.Contains("dr_metrics_2026.csv"), "Expected filename ref");
    Check(detTerms.Contains("Stage2BlendHelper"), "Expected CamelCase code symbol");
    Check(detTerms.Contains("第14条"), "Expected clause ref");
    Check(!detTerms.Contains("2026"), "Calendar year must be excluded");

    // 2. Rare-entity extraction keeps 2 <= df <= 300 and drops df == 1 or df >= 500.
    var entities = WinSight.Infrastructure.Search.MultiHop.BridgeSignalExtractor.ExtractSalientEntitySignals(
        "三季度试点预算",
        [("D:\\docs\\a.md", "p.1", "瑞金北院 瑞金北院 孤立词 泛化词")],
        terms =>
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in terms)
            {
                if (t.Contains("瑞金", StringComparison.Ordinal) || t.Contains("北院", StringComparison.Ordinal))
                    map[t] = 2;
                else if (t.Contains("孤立", StringComparison.Ordinal))
                    map[t] = 1;
                else if (t.Contains("泛化", StringComparison.Ordinal))
                    map[t] = 600;
            }
            return map;
        },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        maxSignals: 4);
    Check(entities.Any(e => e.Term.Contains("瑞金", StringComparison.Ordinal) || e.Term.Contains("北院", StringComparison.Ordinal)),
        "Expected rare entity token with df=2, got: " + string.Join(",", entities.Select(e => e.Term)));
    Check(!entities.Any(e => e.Term.Contains("孤立", StringComparison.Ordinal)), "df=1 must be filtered out");
    Check(!entities.Any(e => e.Term.Contains("泛化", StringComparison.Ordinal)), "df>=500 must be filtered out");

    // 2b. Policy boilerplate stopwords & edition-duplicate citations are filtered/deduplicated.
    var policyEntities = WinSight.Infrastructure.Search.MultiHop.BridgeSignalExtractor.ExtractSalientEntitySignals(
        "电子病历评审",
        [("D:\\docs\\policy.md", "p.1", "不予考虑 功能扩充 原则上 进一步 瑞金北院")],
        terms => terms.ToDictionary(t => t, _ => 10, StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        maxSignals: 4);
    Check(!policyEntities.Any(e => e.Term is "不予考虑" or "功能扩充" or "原则上" or "进一步" or "功能" or "扩充" or "考虑"),
        "Policy boilerplate stopwords must be filtered out, got: " + string.Join(",", policyEntities.Select(e => e.Term)));

    var dupCites = WinSight.Infrastructure.Search.MultiHop.BridgeSignalExtractor.ExtractDeterministicSignals(
        "互联互通评审",
        [("D:\\docs\\cites.md", "p.1", "参考《医院信息互联互通测评方案（2017年版）》与《医院信息互联互通测评方案（2020年版）》执行")],
        maxSignals: 4);
    Check(dupCites.Count(c => c.Kind == "citation") == 1,
        $"Edition-duplicate citations must deduplicate to 1, got {dupCites.Count}: {string.Join(",", dupCites.Select(c => c.Term))}");

    // 3. HopSufficiencyGate early-stops on path/filename and direct identifier hits, opens Hop-2 on multi-hop cues or ambiguous NL queries.
    var pathIntent = QueryIntentClassifier.Classify("C:\\docs\\report.pdf", null, ["report", "pdf"]);
    Check(WinSight.Infrastructure.Search.MultiHop.HopSufficiencyGate.Evaluate(
        "C:\\docs\\report.pdf",
        [new SearchHit(1, "C:\\docs\\report.pdf", "pdf", 1.0, "keyword", "report")],
        pathIntent).ShouldEarlyStop, "Path query must early-stop");

    var idIntent = QueryIntentClassifier.Classify("ERR-9001", null, ["err", "9001"]);
    Check(WinSight.Infrastructure.Search.MultiHop.HopSufficiencyGate.Evaluate(
        "ERR-9001",
        [new SearchHit(1, "D:\\docs\\errors.md", "doc", 0.95, "keyword", "ERR-9001 maintenance")],
        idIntent).ShouldEarlyStop, "Direct identifier hit must early-stop");

    var mhIntent = QueryIntentClassifier.Classify("上周压测延期原因", null, ["上周", "压测", "延期", "原因"]);
    Check(!WinSight.Infrastructure.Search.MultiHop.HopSufficiencyGate.Evaluate(
        "上周压测延期原因",
        [new SearchHit(1, "D:\\docs\\meeting.md", "doc", 1.0, "keyword", "上周压测延期 BUG-2026-8841")],
        mhIntent).ShouldEarlyStop, "Multi-hop cue query must open Hop-2");

    // 4. End-to-end MultiHopSearchCoordinator: doc -> doc (Type-1 + Type-2) and doc -> code federation.
    var mhDir = Path.Combine(root, "multihop-coord");
    Directory.CreateDirectory(mhDir);
    var docDb = Path.Combine(mhDir, "index.sqlite");
    var codeDb = Path.Combine(mhDir, "code.sqlite");
    var aPath = Path.Combine(mhDir, "docs", "meeting.md");
    var bPath = Path.Combine(mhDir, "docs", "stress.md");
    var cPath = Path.Combine(mhDir, "docs", "pilot.md");
    var dPath = Path.Combine(mhDir, "docs", "budget.md");
    var archPath = Path.Combine(mhDir, "docs", "arch.md");
    var codePath = Path.Combine(mhDir, "code", "Stage2BlendHelper.cs");

    await using var docRepo = new SqliteIndexRepository(docDb);
    await docRepo.InitializeAsync();
    await docRepo.SetMetaAsync("profile_id", "mh-test");
    await docRepo.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
    await docRepo.UpsertFileAsync(SampleFile(aPath, "上周压测延期，详见故障单 BUG-2026-8841"));
    await docRepo.UpsertFileAsync(SampleFile(bPath, "BUG-2026-8841 连接池死锁引发耗时飙升"));
    await docRepo.UpsertFileAsync(SampleFile(cPath, "三季度华东试点选定 瑞金北院 开展联调"));
    await docRepo.UpsertFileAsync(SampleFile(dPath, "瑞金北院 本年度投入总额 420 万元"));
    await docRepo.UpsertFileAsync(SampleFile(archPath, "重排打分器实现逻辑位于 Stage2BlendHelper"));

    await using var codeRepo = new SqliteIndexRepository(codeDb);
    await codeRepo.InitializeAsync();
    await codeRepo.SetMetaAsync("profile_id", "mh-test");
    await codeRepo.SetMetaAsync(IndexRebuildCoordinator.LexiconSchemaKey, IndexRebuildCoordinator.LexiconSchema);
    await codeRepo.UpsertFileAsync(new IndexedFile(0, codePath, "code", 100, 1, "done", null, null,
        [new IndexSegment("lines", "none", 1, 5, "public class Stage2BlendHelper { public double Blend(double a, double b) => a * b; }")]));

    var docSvc = new SearchService(docRepo, embeddings: null);
    var codeSvc = new SearchService(codeRepo, embeddings: null);
    var coordinator = new WinSight.Infrastructure.Search.MultiHop.MultiHopSearchCoordinator(docSvc, docRepo, codeSvc, codeRepo, reranker: null);

    var symResp = await coordinator.SearchAsync(new MultiHopSearchRequest("上周压测延期", Limit: 10, Mode: SearchMode.Keyword));
    Check(symResp.Hop2Triggered, "Type-1 query should trigger Hop-2");
    Check(symResp.Timings is { Hop1Ms: >= 0, BridgeExtractMs: >= 0, Hop2Ms: >= 0, RerankMs: >= 0 }, "Stage timings must be populated");
    var symHop2 = symResp.Hits.FirstOrDefault(h => h.Path == bPath);
    Check(symHop2 is not null && symHop2.Provenance is { Hop: 2, BridgeTerm: "BUG-2026-8841" }, "Type-1 Hop-2 doc must be recalled with provenance");

    var entResp = await coordinator.SearchAsync(new MultiHopSearchRequest("三季度华东试点预算", Limit: 10, Mode: SearchMode.Keyword));
    Check(entResp.Hop2Triggered, "Type-2 rare-entity query should trigger Hop-2");
    Check(entResp.Hits.Any(h => h.Path == dPath), $"Type-2 Hop-2 doc must be recalled (bridges={string.Join(",", entResp.BridgeQueries)})");

    var codeResp = await coordinator.SearchAsync(new MultiHopSearchRequest("重排打分器实现逻辑", Limit: 10, Mode: SearchMode.Keyword, IncludeCodeFederation: true));
    Check(codeResp.Hop2Triggered && codeResp.Hits.Any(h => h.Path == codePath), "Cross-index doc -> code Hop-2 must recall code file");
});

await Test("AUDIT-REGRESSIONS-STORAGE-CODEC-METAMMAP-AND-GROUPER", async () =>
{
    // 1. StorageTextCodec: corrupt WSBR magic throws InvalidDataException (no silent UTF-8 fallback) + bomb ratio guard.
    var corrupt = new byte[] { 0x57, 0x53, 0x42, 0x52, 0x20, 0x00, 0x00, 0x00, 0xFF, 0xFE, 0xFD };
    bool threwCorrupt = false;
    try { _ = StorageTextCodec.Decode(corrupt); } catch (InvalidDataException) { threwCorrupt = true; }
    Check(threwCorrupt, "Corrupt WSBR payload must throw InvalidDataException instead of returning raw bytes.");

    var bomb = new byte[12];
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bomb.AsSpan(0, 4), 0x52425357u);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bomb.AsSpan(4, 4), 10 * 1024 * 1024);
    bool threwBomb = false;
    try { _ = StorageTextCodec.Decode(bomb); } catch (InvalidDataException) { threwBomb = true; }
    Check(threwBomb, "WSBR bomb ratio header must throw InvalidDataException.");

    // 2. SegmentMetaMmap v2: generation hash + epoch stored and TryAddRef/Release safe disposal.
    string mmDb = Path.Combine(root, "audit-meta-v2.sqlite");
    string mmBin = mmDb + ".metabin";
    await using (var r = new SqliteIndexRepository(mmDb))
    {
        await r.InitializeAsync();
        await r.UpsertFileAsync(new IndexedFile(0, @"C:\audit\m.pdf", "doc", 10, 1, "done", null, null,
            [new IndexSegment("page", "none", 1, 2, "meta v2 test", null)]));
    }
    using (var db = Open(mmDb))
    {
        Check(SegmentMetaMmap.BuildFromDatabase(db, null, mmBin, 7L, 0x123456789ABCDEF0UL, CancellationToken.None), "SegmentMetaMmap v2 build failed.");
    }
    Check(SegmentMetaMmap.TryOpen(mmBin, out var mm) && mm is not null, "SegmentMetaMmap v2 open failed.");
    Check(mm!.LexEpoch == 7L && mm.GenerationHash == 0x123456789ABCDEF0UL, $"SegmentMetaMmap v2 header mismatch: epoch={mm.LexEpoch}, gen={mm.GenerationHash:X}");
    Check(mm.TryAddRef(), "TryAddRef must succeed on live mmap.");
    mm.Dispose();
    mm.Release();

    // 3. DocumentVersionGrouper: 5% different sizes must NOT fold; exact same size non-code cloud copies DO fold.
    var diffSize = new[]
    {
        (Id: 10L, Path: @"D:\OneDrive\90-99 归档\方案.pdf", Size: 200_000L, Score: 0.92, Mtime: 100.0),
        (Id: 11L, Path: @"D:\OneDrive\11. 活跃交付\方案.pdf", Size: 208_000L, Score: 0.90, Mtime: 200.0)
    };
    var diffFolded = DocumentVersionGrouper.ApplyCrossDirectoryDuplicateFolding(
        diffSize, x => x.Id, x => x.Path, x => x.Size, x => x.Score, x => x.Mtime, disableFolding: false);
    Check(diffFolded.Count == 2 && diffFolded[0].Id == 10L && diffFolded[1].Id == 11L,
        $"Expected distinct-size unhashed PDFs NOT to fold, got [{string.Join(",", diffFolded.Select(x => x.Id))}].");

    var sameSize = new[]
    {
        (Id: 20L, Path: @"D:\OneDrive\90-99 归档\方案.pdf", Size: 200_000L, Score: 0.92, Mtime: 100.0),
        (Id: 21L, Path: @"D:\OneDrive\11. 活跃交付\方案.pdf", Size: 200_000L, Score: 0.90, Mtime: 200.0)
    };
    var sameFolded = DocumentVersionGrouper.ApplyCrossDirectoryDuplicateFolding(
        sameSize, x => x.Id, x => x.Path, x => x.Size, x => x.Score, x => x.Mtime, disableFolding: false);
    Check(sameFolded.Count == 2 && sameFolded[0].Id == 21L && sameFolded[1].Id == 20L,
        $"Expected exact-size unhashed PDFs to fold active copy first, got [{string.Join(",", sameFolded.Select(x => x.Id))}].");

    // 4. PathSearchIndex.QueryFolders: scoped max-mtime matches only scoped files.
    var fA = new IndexedFile(101, @"D:\scope\projA\doc1.txt", "doc", 10, 50.0, "done", null, null, [new("chunk", "none", null, null, "a")]);
    var fB = new IndexedFile(102, @"D:\scope\projA\doc2.txt", "doc", 10, 999.0, "done", null, null, [new("chunk", "none", null, null, "b")]);
    var psi = PathSearchIndex.Build(new Dictionary<long, IndexedFile> { [101] = fA, [102] = fB });
    var scopedOnlyA = new Dictionary<long, IndexedFile> { [101] = fA };
    var qPlan = new DocumentSearchQuery("projA", null);
    var qDirs = psi.QueryFolders(scopedOnlyA, isFullScope: false, ["projA"], "proja", qPlan, null, null, CancellationToken.None);
    Check(qDirs.Count >= 1 && Math.Abs(qDirs[0].Mtime - 50.0) < 0.001,
        $"QueryFolders scoped mtime must match only scoped file (50.0), got {(qDirs.Count > 0 ? qDirs[0].Mtime.ToString() : "none")}.");
});

}
return failed == 0 ? 0 : 1;

static void CleanupSyntheticRoot(string path)
{
    if (!Directory.Exists(path)) return;
    var full = Path.GetFullPath(path);
    var lp = OperatingSystem.IsWindows() && !full.StartsWith(@"\\?\", StringComparison.Ordinal)
        ? (full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full)
        : full;
    for (var attempt = 0; attempt < 3; attempt++)
    {
        try
        {
            Directory.Delete(lp, recursive: true);
            break;
        }
        catch (IOException) when (attempt < 2)
        {
            SqliteConnection.ClearAllPools();
            Thread.Sleep(50);
        }
        catch (UnauthorizedAccessException) when (attempt < 2)
        {
            SqliteConnection.ClearAllPools();
            Thread.Sleep(50);
        }
    }
    var parent = Path.GetDirectoryName(full);
    if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
        Directory.Delete(parent);
}

static void Check(bool condition, string message = "Assertion failed") { if (!condition) throw new Exception(message); }
static void CheckNoStaging(string path) => Check(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".*.initializing*").Any(), "Initializer left private staging files behind.");
static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
static float[] Unit(int axis) { var vector = new float[768]; vector[axis] = 1; return vector; }
static IndexedFile SampleFile(string path, string text, float[]? vector = null) => new(0, path, "doc", 10, 1, "done", null, null,
    [new("chunk", vector == null ? "none" : "text", 1, null, text, vector)]);
static SqliteConnection Open(string path)
{
    var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString());
    db.Open(); return db;
}
static void Sql(SqliteConnection db, string sql) { using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
static object? Scalar(SqliteConnection db, string sql) { using var cmd = db.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar(); }
static void CreateLegacy(string path)
{
    using var db = Open(path);
    // Independent fixture transcribed from the current Swift schema5 create() contract, not the C# schema string.
    Sql(db, """
        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
        CREATE TABLE files(id INTEGER PRIMARY KEY,path TEXT NOT NULL UNIQUE,kind TEXT NOT NULL,size INTEGER NOT NULL,mtime REAL NOT NULL,
          inode INTEGER NOT NULL,device INTEGER NOT NULL,state TEXT NOT NULL DEFAULT 'pending',detail TEXT,info TEXT,indexed_at REAL);
        CREATE INDEX files_inode ON files(device,inode);
        CREATE INDEX files_state ON files(state,kind);
        CREATE TABLE segments(id INTEGER PRIMARY KEY,file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
          kind TEXT NOT NULL,modality TEXT NOT NULL,loc REAL,loc_end REAL,excerpt TEXT,vec BLOB);
        CREATE INDEX segments_file ON segments(file);
        CREATE VIRTUAL TABLE fts USING fts5(name,body,original UNINDEXED,tokenize="porter unicode61 remove_diacritics 2 categories 'L* N* Co M*'");
        PRAGMA user_version=5;
        INSERT INTO files(id,path,kind,size,mtime,inode,device,state) VALUES(41,'/legacy/alpha.txt','doc',20,1,44,55,'done');
        INSERT INTO segments(id,file,kind,modality,excerpt) VALUES(51,41,'chunk','none','alpha legacy');
        INSERT INTO fts(rowid,name,body) VALUES(51,'','alpha legacy');
        INSERT INTO meta VALUES('vector_source','swift-legacy-source');
        """);
}

sealed class FakeEmbedding : IEmbeddingService
{
    public string Profile { get; set; } = "synthetic-profile-v1";
    public string? Error { get; set; }
    public bool ThrowIfCalled { get; set; }
    public bool ChangeProfileAfterEmbedding { get; set; }
    public float[] Vector { get; set; } = Enumerable.Range(0, 768).Select(i => i == 0 ? 1f : 0f).ToArray();
    public int Calls { get; private set; }
    public EmbeddingInput? LastInput { get; private set; }
    public Action? OnEmbed { get; set; }
    public static EmbeddingInfo Info(string profile) => new(profile, 768, "fake", "synthetic-no-download", "test", "cpu", "validated", ["text"]);
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        Calls++; if (ThrowIfCalled) throw new Exception("Keyword mode started the model");
        cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(Info(Profile));
    }
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
    {
        Calls++; if (ThrowIfCalled) throw new Exception("Keyword mode started the model");
        cancellationToken.ThrowIfCancellationRequested(); LastInput = inputs.Single(); OnEmbed?.Invoke();
        if (ChangeProfileAfterEmbedding) Profile = "changed-in-flight";
        return Task.FromResult<IReadOnlyList<EmbeddingResult>>([new(Vector, Error)]);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class PreferFileReranker(string preferredPath) : ISearchReranker
{
    public bool IsAvailable => true;
    public Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default)
        => Task.FromResult<double[]?>(candidates.Select(c =>
            string.Equals(c.Path, preferredPath, StringComparison.OrdinalIgnoreCase) ? 10.0 : 0.1).ToArray());
}

sealed class CapturePreferReranker(long preferredFileId, Action<long[]> onScore) : ISearchReranker
{
    public bool IsAvailable => true;
    public Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default)
    {
        onScore(candidates.Select(c => c.FileId).ToArray());
        return Task.FromResult<double[]?>(candidates.Select(c =>
            c.FileId == preferredFileId ? 0.92 : 0.12).ToArray());
    }
}

sealed class ThrowingReranker : ISearchReranker
{
    public bool IsAvailable => true;
    public Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default)
        => Task.FromException<double[]?>(new InvalidOperationException("Simulated reranker failure"));
}

using System.Reflection;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;

/// <summary>Retrieval-quality regressions: semantic acceptance gate, CJK lexical path, term frequency and the vector cache.</summary>
internal static class RetrievalCases
{
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static float[] Cosine(double cosine)
    {
        var vector = new float[768];
        vector[0] = (float)cosine;
        vector[1] = (float)Math.Sqrt(1 - cosine * cosine);
        return vector;
    }

    private static IndexedFile File(string path, string text, float[]? vector = null) =>
        new(0, path, "doc", 10, 1, "done", null, null, [new("chunk", vector == null ? "none" : "text", 1, null, text, vector)]);

    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> Test)
    {
        string Db(string name) => Path.Combine(root, "retrieval-" + name + ".sqlite");

        await Test("RET-H3 significance threshold follows corpus size and stays reachable", () =>
        {
            Require(double.IsPositiveInfinity(SearchService.SignificanceThreshold(SearchService.MinCalibratedUnits - 1)), "below the minimum the statistic is undefined");
            Require(Math.Abs(SearchService.NormalQuantile(0.975) - 1.959964) < 1e-5, "quantile 0.975");
            Require(Math.Abs(SearchService.NormalQuantile(0.999) - 3.090232) < 1e-5, "quantile 0.999");
            Require(Math.Abs(SearchService.NormalQuantile(0.001) + 3.090232) < 1e-5, "quantile symmetry");
            double previous = 0;
            foreach (var n in new[] { 5, 6, 8, 10, 30, 100, 1000, 100000 })
            {
                double z = SearchService.SignificanceThreshold(n);
                Require(z >= previous, $"threshold must not shrink with corpus size (n={n})");
                // A population z-score can never exceed sqrt(n-1); the old fixed z>=2 was unreachable for n=5 outside a degenerate sample.
                Require(z <= Math.Sqrt(n - 1) + 1e-9, $"threshold must stay reachable (n={n}, z={z})");
                previous = z;
            }
            return Task.CompletedTask;
        });

        await Test("RET-H3 small channels no longer hit the z>=2 dead zone", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("dead-zone"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            double[] cosines = [0.5, 0.45, 0.1, 0.12, 0.08, 0.11];
            double mean = cosines.Average(), sd = Math.Sqrt(cosines.Average(c => (c - mean) * (c - mean)));
            Require(cosines.Take(2).All(c => (c - mean) / sd < 2), "fixture must sit in the old dead zone");
            for (int i = 0; i < cosines.Length; i++) await repo.UpsertFileAsync(File($"C:/dead/{i}.txt", "text", Cosine(cosines[i])));
            var hits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Mode: SearchMode.Semantic))).Hits;
            Require(hits.Count == 2 && hits.All(h => h.Path.EndsWith("/0.txt", StringComparison.Ordinal) || h.Path.EndsWith("/1.txt", StringComparison.Ordinal)), "both relevant units must pass, noise must not: " + hits.Count);
        });

        await Test("RET-H3 pure noise is not flooded with a fixed percentile of the corpus", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("noise"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            var random = new Random(20261028);
            var cosines = new double[400];
            for (int i = 0; i < cosines.Length; i++)
            {
                double u1 = 1 - random.NextDouble(), u2 = random.NextDouble();
                cosines[i] = Math.Clamp(0.3 + 0.05 * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2), 0.01, 0.99);
                await repo.UpsertFileAsync(File($"C:/noise/{i}.txt", "text", Cosine(cosines[i])));
            }
            double mean = cosines.Average(), sd = Math.Sqrt(cosines.Average(c => (c - mean) * (c - mean)));
            int oldGate = cosines.Count(c => (c - mean) / sd >= 2);
            var hits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("nothing relevant", Limit: 400, Mode: SearchMode.Semantic))).Hits;
            Require(oldGate >= 8, "fixture should show the old gate flooding (" + oldGate + ")");
            Require(hits.Count <= 5 && hits.Count < oldGate, $"noise hits {hits.Count} vs old gate {oldGate}");
        });

        await Test("RET-P0-ZERO-VARIANCE homogeneous scores honor high-confidence floor and reject uniform noise", async () =>
        {
            await using var highRepo = new SqliteIndexRepository(Db("zero-var-high"));
            await highRepo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            for (int i = 0; i < 10; i++)
                await highRepo.UpsertFileAsync(File($"C:/zvh/{i}.txt", "text", Cosine(0.85)));
            var highHits = (await new SearchService(highRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 20, Mode: SearchMode.Semantic))).Hits;
            Require(highHits.Count == 10, $"Uniform 0.85 >= HighConfidenceCosineFloor must preserve all 10 hits, got {highHits.Count}");

            await using var lowRepo = new SqliteIndexRepository(Db("zero-var-low"));
            await lowRepo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            for (int i = 0; i < 10; i++)
                await lowRepo.UpsertFileAsync(File($"C:/zvl/{i}.txt", "text", Cosine(0.10)));
            var lowHits = (await new SearchService(lowRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 20, Mode: SearchMode.Semantic))).Hits;
            Require(lowHits.Count == 0, $"Uniform 0.10 must return 0 hits, got {lowHits.Count}");
        });

        await Test("RET-P0-MAJORITY-RELEVANT >=40% relevant subset is preserved without statistical washout", async () =>
        {
            await using var repo40 = new SqliteIndexRepository(Db("pct40"));
            await repo40.SetMetaAsync("profile_id", "synthetic-profile-v1");
            double[] s40 = [0.60, 0.60, 0.60, 0.60, 0.10, 0.11, 0.12, 0.13, 0.14, 0.15];
            for (int i = 0; i < s40.Length; i++)
                await repo40.UpsertFileAsync(File($"C:/p40/{i}.txt", "text", Cosine(s40[i])));
            var hits40 = (await new SearchService(repo40, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 20, Mode: SearchMode.Semantic))).Hits;
            Require(hits40.Count == 4 && hits40.All(h => Path.GetFileName(h.Path) is "0.txt" or "1.txt" or "2.txt" or "3.txt"),
                $"Expected exact 4 relevant hits under 40% relevance, got {hits40.Count}");

            await using var repo60 = new SqliteIndexRepository(Db("pct60"));
            await repo60.SetMetaAsync("profile_id", "synthetic-profile-v1");
            double[] s60 = [0.82, 0.82, 0.82, 0.82, 0.82, 0.82, 0.10, 0.10, 0.10, 0.10];
            for (int i = 0; i < s60.Length; i++)
                await repo60.UpsertFileAsync(File($"C:/p60/{i}.txt", "text", Cosine(s60[i])));
            var hits60 = (await new SearchService(repo60, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 20, Mode: SearchMode.Semantic))).Hits;
            Require(hits60.Count == 6 && hits60.All(h => int.Parse(Path.GetFileNameWithoutExtension(h.Path)) < 6),
                $"Expected exact 6 high-confidence hits under 60% relevance, got {hits60.Count}");
        });

        await Test("RET-P0-MICRO-VARIANCE-FLOOR sub-floor micro-variance noise rejects all hits", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("micro-var"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            for (int i = 0; i < 9; i++)
                await repo.UpsertFileAsync(File($"C:/mv/{i}.txt", "text", Cosine(0.05)));
            await repo.UpsertFileAsync(File("C:/mv/9.txt", "text", Cosine(0.06)));
            var hits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 20, Mode: SearchMode.Semantic))).Hits;
            Require(hits.Count == 0, $"Micro-variance sub-floor (0.05..0.06) must reject all hits, got {hits.Count}");
        });

        await Test("RET-H1/H2 Chinese keyword candidates are scored before truncation and keep term frequency", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("cjk-rank"));
            // Equal coverage for every document: the old path ordered the 100-candidate cut by file id, so the
            // best-scoring document (inserted last) never reached BM25.
            for (int i = 0; i < 150; i++)
                await repo.UpsertFileAsync(File($"C:/cjk/filler-{i:000}.txt", $"合同条款说明第{i}号附件及相关补充材料清单文本内容较长用于拉低文档频率"));
            await repo.UpsertFileAsync(File("C:/cjk/relevant.txt", "合同 合同 合同 评审"));
            var service = new SearchService(repo, new FakeEmbedding { ThrowIfCalled = true });
            var hits = (await service.SearchAsync(new SearchRequest("合同", Limit: 10, Mode: SearchMode.Keyword))).Hits;
            Require(hits.Count == 10, "hit count " + hits.Count);
            Require(hits[0].Path.EndsWith("relevant.txt", StringComparison.Ordinal), "highest term-frequency document must rank first, got " + hits[0].Path);
        });

        await Test("RET-H1 Chinese lexical recall: sub-words, normalization, misses, mixed scripts", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("cjk-recall"));
            await repo.UpsertFileAsync(File("C:/cjk2/a.txt", "医保结算报销比例调整通知"));
            await repo.UpsertFileAsync(File("C:/cjk2/b.txt", "contract 医保 appendix"));
            await repo.UpsertFileAsync(File("C:/cjk2/c.txt", "完全无关的另一份材料"));
            var service = new SearchService(repo, new FakeEmbedding { ThrowIfCalled = true });
            async Task<string[]> Find(string query) => (await service.SearchAsync(new SearchRequest(query, Mode: SearchMode.Keyword))).Hits
                .Select(h => Path.GetFileName(h.Path)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Require((await Find("报销")).SequenceEqual(["a.txt"]), "word inside a sentence must be found");
            Require((await Find("结算报销")).Contains("a.txt"), "multi-word query");
            Require((await Find("醫保結算")).Contains("a.txt"), "traditional query must reach simplified text through shared normalization");
            Require((await Find("医保")).SequenceEqual(["a.txt", "b.txt"]), "same word across Chinese and mixed-script text");
            var mixed = (await service.SearchAsync(new SearchRequest("医保 contract", Mode: SearchMode.Keyword))).Hits;
            Require(mixed.Count == 2 && mixed[0].Path.EndsWith("b.txt", StringComparison.Ordinal), "full coverage across both scripts must outrank half coverage: " + string.Join(",", mixed.Select(h => Path.GetFileName(h.Path))));
            Require((await Find("不存在的词汇")).Length == 0, "unrelated query must return nothing");
            Require((await Find("我的")).Length <= 3, "function words alone must not crash");
        });

        await Test("RET-M5 segmented index keeps duplicates and uses shared normalization", () =>
        {
            var tokens = SearchText.SegmentedTokens("医保 医保 合同").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Require(tokens.Count(t => t == "医保") == 2, "term frequency must survive: " + string.Join("|", tokens));
            Require(SearchText.SegmentedTokens("醫保結算").Contains("医保", StringComparison.Ordinal), "traditional text is simplified before segmentation");
            Require(NativeSegmenter.SegmentQuery("醫保").Contains("医保"), "query normalization matches the index");
            var lexical = SearchText.LexicalTerms("我的合同 contract");
            Require(lexical.Latin.SequenceEqual(["contract"]) && lexical.Cjk.Contains("合同") && !lexical.Cjk.Contains("的"), "function words are dropped from CJK terms");
            return Task.CompletedTask;
        });

        await Test("OPS-REBUILD-FRESH-INDEX-NOT-STALE-AND-NO-HANDLE-LEAK", async () =>
        {
            var directory = Path.Combine(root, "retrieval-fresh-index");
            Directory.CreateDirectory(directory);
            var database = Path.Combine(directory, "index.sqlite");
            await using (var repository = new SqliteIndexRepository(database)) await repository.InitializeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            // A brand-new index never stored a profile: there is nothing to invalidate, so no replacement generation is needed.
            Require(!IndexRebuildCoordinator.NeedsRebuild(directory, "any-profile", "any-dictionary"), "A fresh index must not ask for a rebuild.");
            // The check must not leave a pooled read connection holding the database file.
            using (new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            await using (var repository = new SqliteIndexRepository(database)) await repository.SetMetaAsync("profile_id", "profile-a");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Require(IndexRebuildCoordinator.NeedsRebuild(directory, "profile-b", "any-dictionary"), "A stored profile that differs must still ask for a rebuild.");
            using (new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        });

        await Test("OPS-SEARCH-HITS-COMPARE-BY-VALUE", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("hit-equality"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.UpsertFileAsync(File("C:/equal/a.txt", "alpha", Cosine(0.9)));
            var service = new SearchService(repo, new FakeEmbedding());
            var first = (await service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic))).Hits;
            var second = (await service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic))).Hits;
            Require(first.Count == 1 && first.SequenceEqual(second), "Identical searches over unchanged data must return equal hits.");
            Require(first[0].GetHashCode() == second[0].GetHashCode(), "Equal hits must hash alike.");
            Require(!first[0].Equals(first[0] with { Channels = ["other"] }), "A different channel list is a different hit.");
        });

        await Test("RET-M7 vector cache survives queue writes and patches only touched files", async () =>
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var cacheField = typeof(SqliteIndexRepository).GetField("vectorCache", flags)!;
            var dirtyField = typeof(SqliteIndexRepository).GetField("dirtyVectorPaths", flags)!;
            await using var repo = new SqliteIndexRepository(Db("cache-patch"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            for (int i = 0; i < 20; i++) await repo.UpsertFileAsync(File($"C:/cache/{i}.txt", "alpha", Cosine(i == 0 ? 0.9 : 0.1)));
            var service = new SearchService(repo, new FakeEmbedding());
            var request = new SearchRequest("alpha", Mode: SearchMode.Semantic);
            string[] Names(IReadOnlyList<SearchHit> hits) => hits.Select(h => Path.GetFileName(h.Path)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Require(Names((await service.SearchAsync(request)).Hits).SequenceEqual(["0.txt"]), "baseline hit");
            Require(cacheField.GetValue(repo) is not null, "cache built by the first search");

            var now = DateTimeOffset.UtcNow;
            await repo.EnqueueIndexTaskAsync(new IndexTask("C:/cache/queued.txt", "C:/cache", false, "Add", null, "Pending", 0, now, now));
            Require(cacheField.GetValue(repo) is not null, "queue bookkeeping must not drop the decoded vectors");

            await repo.UpsertFileAsync(File("C:/cache/5.txt", "alpha", Cosine(0.95)));
            Require(cacheField.GetValue(repo) is not null && ((HashSet<string>)dirtyField.GetValue(repo)!).Contains("C:/cache/5.txt"), "a file write dirties only that file");
            Require(Names((await service.SearchAsync(request)).Hits).SequenceEqual(["0.txt", "5.txt"]), "patched cache must see the new vector");
            Require(((HashSet<string>)dirtyField.GetValue(repo)!).Count == 0 && cacheField.GetValue(repo) is not null, "dirty set is consumed and the cache stays valid");

            await repo.DeleteFileAsync("C:/cache/0.txt");
            Require(Names((await service.SearchAsync(request)).Hits).SequenceEqual(["5.txt"]), "deleted file must leave the semantic channel");

        });

        await Test("RET-P1-COW-CONCURRENT concurrent search, upsert, and TrimMemory stay consistent", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("cow-concurrent"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            for (int i = 0; i < 20; i++)
                await repo.UpsertFileAsync(File($"C:/cow/{i}.txt", "alpha", Cosine(0.1)));

            var service = new SearchService(repo, new FakeEmbedding());
            var writer = Task.Run(async () =>
            {
                for (int iter = 0; iter < 12; iter++)
                {
                    await repo.UpsertFileAsync(File("C:/cow/target.txt", "alpha", Cosine(0.95)));
                    await repo.UpsertFileAsync(File("C:/cow/1.txt", "alpha", Cosine(iter % 2 == 0 ? 0.2 : 0.15)));
                    await repo.DeleteFileAsync("C:/cow/2.txt");
                    await repo.UpsertFileAsync(File("C:/cow/2.txt", "alpha", Cosine(0.1)));
                }
            });
            var reader = Task.Run(async () =>
            {
                var req = new SearchRequest("alpha", Mode: SearchMode.Semantic);
                for (int iter = 0; iter < 12; iter++)
                {
                    var response = await service.SearchAsync(req);
                    Require(response.Hits.Count >= 0, "search returned negative hit count");
                    if (iter % 3 == 0) repo.TrimMemory();
                }
            });

            await Task.WhenAll(writer, reader);

            var converged = (await service.SearchAsync(new SearchRequest("alpha", Mode: SearchMode.Semantic))).Hits;
            Require(converged.Any(h => h.Path == "C:/cow/target.txt"), "converged cache must include final upserted hit");
        });

        await Test("RET-CJK-MULTIWORD-RECALL multi-term Chinese query matches across separated clauses", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("cjk-multiword"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.UpsertFileAsync(File("C:/cjk/arch.txt", "系统采用分布式架构，并通过租约机制保障缓存层的一致性。"));
            var service = new SearchService(repo, new FakeEmbedding());
            var hits = (await service.SearchAsync(new SearchRequest("分布式缓存一致性", Mode: SearchMode.Keyword))).Hits;
            Require(hits.Count == 1 && hits[0].Path == "C:/cjk/arch.txt", $"expected CJK multi-word recall, got {hits.Count} hits");
        });

        await Test("RET-INT8-AVX2-EQUIVALENCE pre-quantized DotInt8 matches float DotInt8 across multi-chunk index", () =>
        {
            var files = new Dictionary<long, IndexedFile>();
            for (long id = 1; id <= 150; id++)
                files[id] = new(id, $"C:/simd/{id}.txt", "doc", 10, 1, "done", null, null, []);
            var index = new CompactVectorIndex(files);
            var rng = new Random(20261116);
            Span<float> scratch = stackalloc float[CompactVectorIndex.Dimension];
            Span<sbyte> quantized = stackalloc sbyte[CompactVectorIndex.Dimension];
            byte chId = index.InternChannel("body");

            for (int row = 0; row < 150; row++)
            {
                double normSq = 0;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++)
                {
                    float val = (float)(rng.NextDouble() * 2.0 - 1.0);
                    scratch[d] = val;
                    normSq += (double)val * val;
                }
                float invNorm = (float)(1.0 / Math.Sqrt(normSq));
                float maxAbs = 0f;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++)
                {
                    scratch[d] *= invNorm;
                    float a = MathF.Abs(scratch[d]);
                    if (a > maxAbs) maxAbs = a;
                }
                float scale = maxAbs / 127.0f;
                float invScale = 127.0f / maxAbs;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++)
                    quantized[d] = (sbyte)Math.Clamp((int)MathF.Round(scratch[d] * invScale), -127, 127);
                index.Add(row + 1, (row % 150) + 1, (ulong)(row + 1), chId, quantized, scale);
            }

            Require(index.ChunkCount == 3, $"expected 3 chunks at ChunkCapacity=64 for 150 vectors, got {index.ChunkCount}");
            var query = new float[CompactVectorIndex.Dimension];
            double qNormSq = 0;
            for (int d = 0; d < CompactVectorIndex.Dimension; d++)
            {
                query[d] = (float)(rng.NextDouble() * 2.0 - 1.0);
                qNormSq += (double)query[d] * query[d];
            }
            float qInvNorm = (float)(1.0 / Math.Sqrt(qNormSq));
            for (int d = 0; d < CompactVectorIndex.Dimension; d++) query[d] *= qInvNorm;

            Span<short> qInt16 = stackalloc short[CompactVectorIndex.Dimension];
            CompactVectorIndex.QuantizeQuery(query, qInt16, out float queryScale);
            for (int i = 0; i < 150; i++)
            {
                var span = index.GetVectorSpan(i);
                var meta = index.GetMeta(i);
                double expected = CompactVectorIndex.DotInt8(span, meta.Scale, query);
                double actual = CompactVectorIndex.DotInt8PreQuantized(span, meta.Scale, qInt16, queryScale);
                Require(Math.Abs(expected - actual) < 1e-4, $"AVX2 pre-quantized mismatch at {i}: expected={expected:F6}, actual={actual:F6}");
            }
            return Task.CompletedTask;
        });

        await Test("RET-R2-BLK01-NO-STALE-PROMOTION concurrent readers during warm-cache File writes never promote stale snapshot", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("r2-blk01"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            for (int i = 0; i < 30; i++)
                await repo.UpsertFileAsync(File($"C:/blk01/noise-{i}.txt", "noise", Cosine(0.05 + (i % 5) * 0.01)));

            var service = new SearchService(repo, new FakeEmbedding());
            var req = new SearchRequest("target", Mode: SearchMode.Semantic);
            var warm = await service.SearchAsync(req);
            Require(warm.Hits.Count == 0, "baseline noise corpus should yield 0 semantic hits");

            using var readerStop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                while (!readerStop.IsCancellationRequested)
                {
                    try { await service.SearchAsync(req, readerStop.Token); }
                    catch (OperationCanceledException) when (readerStop.IsCancellationRequested) { break; }
                }
            })).ToArray();

            try
            {
                for (int round = 0; round < 40; round++)
                {
                    if (round > 0)
                        await repo.DeleteFileAsync($"C:/blk01/target-{round - 1}.txt");
                    string targetPath = $"C:/blk01/target-{round}.txt";
                    await repo.UpsertFileAsync(File(targetPath, "target", Cosine(0.95)));
                    var hits = (await service.SearchAsync(req)).Hits;
                    Require(hits.Any(h => h.Path == targetPath),
                        $"round {round}: post-upsert search missed {targetPath} (stale vectorCache promotion?); got=[{string.Join(",", hits.Select(h => Path.GetFileName(h.Path)))}]");
                }
            }
            finally
            {
                await readerStop.CancelAsync();
                await Task.WhenAll(readers);
            }

            var finalHits = (await service.SearchAsync(req)).Hits;
            Require(finalHits.Any(h => h.Path == "C:/blk01/target-39.txt"), "final search must include target-39.txt");
            Require(!finalHits.Any(h => h.Path == "C:/blk01/target-38.txt"), "final search must exclude deleted target-38.txt");
        });

        await Test("IR-P0-MINSCORE-HYBRID-SEMANTIC-AND-FILENAME-FUSION", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("ir-p0-hybrid"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.UpsertFileAsync(new(0, "C:/hybrid/target.docx", "doc", 100, 1, "done", null, null,
                [new("chunk", "text", 1, null, "target needle", Cosine(0.95), new(new("paragraph", Paragraph: 1, Part: "body"), "body"))]));
            await repo.UpsertFileAsync(File("C:/hybrid/concept.txt", "unrelated wording without query term", Cosine(0.92)));
            for (int i = 0; i < 10; i++)
                await repo.UpsertFileAsync(File($"C:/hybrid/bg-{i}.txt", "unrelated wording", Cosine(0.05)));

            // Multi-channel leader (keyword + filename + semantic) must not cause MinScore=0.25 to suppress semantic-only concept.txt,
            // and filename channel must merge into leader's paragraph unit rather than emitting a duplicate 'name' row.
            var service = new SearchService(repo, new FakeEmbedding());
            var hits = (await service.SearchAsync(new SearchRequest("target", Limit: 10, Mode: SearchMode.Hybrid, MinScore: 0.25))).Hits;
            var docxHits = hits.Where(h => h.Path == "C:/hybrid/target.docx").ToArray();
            Require(docxHits.Length == 1, $"expected fused single hit for target.docx, got {docxHits.Length}");
            var channels = docxHits[0].Channels ?? [];
            Require(docxHits[0].Source?.Location.Paragraph == 1 && channels.Contains("filename") && channels.Contains("keyword") && channels.Contains("semantic:body"),
                $"expected filename+keyword+semantic fusion on paragraph 1, got [{string.Join(",", channels)}]");
            Require(hits.Any(h => h.Path == "C:/hybrid/concept.txt" && h.MatchType == "semantic"),
                "MinScore=0.25 incorrectly dropped high-significance pure semantic hit");

            // Filename ranking prioritizes exact match > prefix > substring.
            await repo.UpsertFileAsync(File("C:/hybrid/long-prefix-alpha-tail.txt", "body"));
            await repo.UpsertFileAsync(File("C:/hybrid/alpha-note.txt", "body"));
            await repo.UpsertFileAsync(File("C:/hybrid/alpha.txt", "body"));
            var nameHits = (await new SearchService(repo, new FakeEmbedding { ThrowIfCalled = true })
                .SearchAsync(new SearchRequest("alpha", Limit: 5, Mode: SearchMode.Keyword))).Hits;
            Require(nameHits[0].Path == "C:/hybrid/alpha.txt" && nameHits[1].Path == "C:/hybrid/alpha-note.txt",
                $"expected exact>prefix filename rank order, got [{string.Join(",", nameHits.Select(h => Path.GetFileName(h.Path)))}]");
        });

        await Test("IR-P0-MULTIWORD-COOCCURRENCE-AND-DIVERSITY", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("ir-p0-diversity"));
            await repo.UpsertFileAsync(File("C:/div/coloc.txt", "alpha bravo"));
            await repo.UpsertFileAsync(new(0, "C:/div/split.txt", "doc", 10, 1, "done", null, null,
                [new("chunk", "none", 1, null, "alpha alpha alpha alpha"), new("chunk", "none", 2, null, "bravo")]));
            await repo.UpsertFileAsync(new(0, "C:/div/mixed.txt", "doc", 10, 1, "done", null, null,
                [new("chunk", "none", 1, null, "alpha alpha alpha alpha alpha"), new("chunk", "none", 2, null, "alpha bravo")]));
            await repo.UpsertFileAsync(new(0, "C:/div/huge.docx", "doc", 1000, 1, "done", null, null,
                Enumerable.Range(1, 60).Select(p => new IndexSegment("chunk", "none", p, null, "alpha bravo paragraph content",
                    Source: new(new("paragraph", Paragraph: p, Part: "body"), "body"))).ToArray()));
            for (int i = 0; i < 5; i++)
                await repo.UpsertFileAsync(File($"C:/div/extra-{i}.txt", "alpha bravo"));

            var service = new SearchService(repo, new FakeEmbedding { ThrowIfCalled = true });
            var limited = (await service.SearchAsync(new SearchRequest("alpha bravo", Limit: 10, Mode: SearchMode.Keyword))).Hits;
            int hugeCount = limited.Count(h => h.Path == "C:/div/huge.docx");
            int distinctFiles = limited.Select(h => h.Path).Distinct(StringComparer.Ordinal).Count();
            Require(hugeCount <= 4 && distinctFiles >= 6, $"per-file diversity failed: hugeCount={hugeCount}, distinctFiles={distinctFiles}");

            var all = (await service.SearchAsync(new SearchRequest("alpha bravo", Limit: 40, Mode: SearchMode.Keyword))).Hits;
            int colocIdx = Array.FindIndex(all.ToArray(), h => h.Path == "C:/div/coloc.txt");
            int splitIdx = Array.FindIndex(all.ToArray(), h => h.Path == "C:/div/split.txt");
            Require(colocIdx >= 0 && splitIdx > colocIdx, $"co-occurrence segment must outrank split chunks (coloc={colocIdx}, split={splitIdx})");
            var mixedHit = all.Single(h => h.Path == "C:/div/mixed.txt");
            Require(mixedHit.Excerpt == "alpha bravo", $"representative segment should pick full co-occurrence chunk, got '{mixedHit.Excerpt}'");
        });

        await Test("IR-P1-PARALLEL-VECTOR-SCAN-AND-WORD-CACHE", async () =>
        {
            const int totalVecs = 16384; // 256 chunks >= 256 parallel threshold
            const int fileCount = 200;
            var files = new Dictionary<long, IndexedFile>(fileCount);
            for (long fid = 1; fid <= fileCount; fid++)
                files[fid] = new(fid, $"C:/par/{fid}.txt", "doc", 10, 1, "done", null, null, []);
            var index = new CompactVectorIndex(files);
            var rng = new Random(20261117);
            Span<float> scratch = stackalloc float[CompactVectorIndex.Dimension];
            Span<sbyte> quantized = stackalloc sbyte[CompactVectorIndex.Dimension];
            byte bodyCh = index.InternChannel("body");
            byte imgCh = index.InternChannel("page-visual");

            for (int row = 0; row < totalVecs; row++)
            {
                double normSq = 0;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++)
                {
                    float v = (float)(rng.NextDouble() * 2.0 - 1.0);
                    scratch[d] = v;
                    normSq += (double)v * v;
                }
                if (row < 10) scratch[0] += 3.0f;
                normSq = 0;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++) normSq += (double)scratch[d] * scratch[d];
                float invNorm = (float)(1.0 / Math.Sqrt(normSq));
                float maxAbs = 0f;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++)
                {
                    scratch[d] *= invNorm;
                    float a = MathF.Abs(scratch[d]);
                    if (a > maxAbs) maxAbs = a;
                }
                float scale = maxAbs / 127.0f;
                float invScale = 127.0f / maxAbs;
                for (int d = 0; d < CompactVectorIndex.Dimension; d++)
                    quantized[d] = (sbyte)Math.Clamp((int)MathF.Round(scratch[d] * invScale), -127, 127);
                long fid = (row % fileCount) + 1;
                ulong unitHash = (ulong)(row / 16 + 1);
                byte ch = (row & 1) == 0 ? bodyCh : imgCh;
                index.Add(row + 1, fid, unitHash, ch, quantized, scale);
            }
            index.MarkFileRemoved(10);
            index.MarkFileRemoved(20);
            Require(index.ChunkCount == 256, $"expected 256 chunks, got {index.ChunkCount}");

            var query = new float[CompactVectorIndex.Dimension];
            query[0] = 1.0f;
            _ = SearchService.SemanticCompact(index, files, query, 50, CancellationToken.None, allowParallel: false);
            _ = SearchService.SemanticCompact(index, files, query, 50, CancellationToken.None, allowParallel: true);

            var swSeq = System.Diagnostics.Stopwatch.StartNew();
            var seqGroups = SearchService.SemanticCompact(index, files, query, 50, CancellationToken.None, allowParallel: false);
            swSeq.Stop();
            var swPar = System.Diagnostics.Stopwatch.StartNew();
            var parGroups = SearchService.SemanticCompact(index, files, query, 50, CancellationToken.None, allowParallel: true);
            swPar.Stop();
            Console.WriteLine($"IR-VEC-SCAN-PERF vectors={totalVecs} chunks={index.ChunkCount} seqMs={swSeq.Elapsed.TotalMilliseconds:F3} parMs={swPar.Elapsed.TotalMilliseconds:F3}");

            Require(seqGroups.Count == parGroups.Count && seqGroups.Count > 0, "parallel/sequential channel counts differ");
            for (int g = 0; g < seqGroups.Count; g++)
            {
                Require(seqGroups[g].Channel == parGroups[g].Channel && seqGroups[g].Winners.Count == parGroups[g].Winners.Count,
                    $"group mismatch at {g}");
                for (int w = 0; w < seqGroups[g].Winners.Count; w++)
                {
                    var a = seqGroups[g].Winners[w];
                    var b = parGroups[g].Winners[w];
                    Require(a.SegmentId == b.SegmentId && a.FileId == b.FileId && Math.Abs(a.Rank - b.Rank) < 1e-12,
                        $"winner mismatch at {g}:{w}");
                }
            }

            string wordCacheDb = Db("ir-word-cache");
            await using var repo = new SqliteIndexRepository(wordCacheDb);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.UpsertFileAsync(new(0, "C:/wcache/a.txt", "doc", 10, 1, "partial", "Semantic vectors pending", null,
                [new("chunk", "none", 1, null, "alpha needle", null)]));
            await repo.UpsertFileAsync(File("C:/wcache/b.txt", "unrelated", Cosine(0.1)));

            var searchSvc = new SearchService(repo, new FakeEmbedding());
            var kw = await searchSvc.SearchAsync(new SearchRequest("alpha", Limit: 10, Mode: SearchMode.Keyword));
            Require(kw.Hits.Count == 1, "baseline keyword hit");

            var wordField = typeof(SqliteIndexRepository).GetField("lastWordEvidence", BindingFlags.NonPublic | BindingFlags.Instance)!;
            static object? ExtractMatches(object? boxedTuple)
            {
                if (boxedTuple is null) return null;
                var rest = boxedTuple.GetType().GetField("Rest")?.GetValue(boxedTuple);
                return rest?.GetType().GetField("Item3")?.GetValue(rest);
            }
            var cachedBefore = wordField.GetValue(repo);
            Require(cachedBefore is not null, "lastWordEvidence must be populated after keyword search");
            var matchesBefore = ExtractMatches(cachedBefore);
            Require(matchesBefore is not null, "Matches tuple slot must be non-null");

            var now = DateTimeOffset.UtcNow;
            await repo.EnqueueIndexTaskAsync(new IndexTask("C:/wcache/q.txt", "C:/wcache", false, "Add", null, "Pending", 0, now, now));
            var pending = await repo.ReadPendingEmbeddingSegmentsAsync(10);
            Require(pending.Count == 1, "expected 1 pending embedding segment");
            int updated = await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending[0].Id, pending[0].FileId, Cosine(0.95))]);
            Require(updated == 1, "expected 1 backfilled segment");

            var cachedAfterBackfill = wordField.GetValue(repo);
            Require(cachedAfterBackfill is not null, "SaveBackfilledVectorsAsync must not invalidate lastWordEvidence");
            var matchesAfterBackfill = ExtractMatches(cachedAfterBackfill);
            Require(ReferenceEquals(matchesBefore, matchesAfterBackfill), "Matches cache instance must remain intact across backfill");

            var hyb = await searchSvc.SearchAsync(new SearchRequest("alpha", Limit: 10, Mode: SearchMode.Hybrid));
            Require(hyb.Hits.Count == 1 && hyb.SemanticAvailable, "hybrid search after backfill");
            var cachedAfterHybrid = wordField.GetValue(repo);
            var matchesAfterHybrid = ExtractMatches(cachedAfterHybrid);
            Require(ReferenceEquals(matchesBefore, matchesAfterHybrid), "Phase 2 hybrid search must reuse lastWordEvidence across vector backfill");

            await using (var external = new SqliteIndexRepository(wordCacheDb))
                await external.UpsertFileAsync(File("C:/wcache/c.txt", "alpha external", Cosine(0.8)));
            var afterExternal = await searchSvc.SearchAsync(new SearchRequest("alpha", Limit: 10, Mode: SearchMode.Keyword));
            Require(afterExternal.Hits.Count == 2, "external lexical write must invalidate lastWordEvidence cache");

            await using (var rawSql = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={wordCacheDb};Pooling=false"))
            {
                await rawSql.OpenAsync();
                static object? SqlScalar(Microsoft.Data.Sqlite.SqliteConnection db, string sql)
                {
                    using var c = db.CreateCommand();
                    c.CommandText = sql;
                    var v = c.ExecuteScalar();
                    return v is DBNull ? null : v;
                }
                Require(Convert.ToInt64(SqlScalar(rawSql, "SELECT count(*) FROM sqlite_master WHERE name IN ('fts_seg','fts_seg_content','fts_content')")) == 0,
                    "Schema6 unified fts must be contentless and omit legacy fts_seg/fts_content/fts_seg_content tables");
                var infoJson = SqlScalar(rawSql, "SELECT info FROM files WHERE path='C:/wcache/a.txt'") as string;
                Require(infoJson is null || !infoJson.Contains("\"_sourceAnchorsV1\"", StringComparison.Ordinal),
                    "Out-of-line anchors must not bloat files.info with _sourceAnchorsV1");
                var anchorsJson = SqlScalar(rawSql, "SELECT anchors_json FROM file_anchors WHERE file_id=(SELECT id FROM files WHERE path='C:/wcache/a.txt')") as string;
                Require(anchorsJson is not null
                    && !anchorsJson.Contains("\"Page\":null", StringComparison.Ordinal)
                    && !anchorsJson.Contains("\"Fields\":[]", StringComparison.Ordinal),
                    "Compact anchor JSON in file_anchors must omit null Page and empty Fields");
                Require(Convert.ToInt64(SqlScalar(rawSql, "SELECT length(vec) FROM segments WHERE file=(SELECT id FROM files WHERE path='C:/wcache/b.txt') AND vec IS NOT NULL")) == 1536,
                    "Pre-backfill vector should initially be FP16 (1536 bytes)");
                Require(Convert.ToInt64(SqlScalar(rawSql, "SELECT length(vec) FROM segments WHERE file=(SELECT id FROM files WHERE path='C:/wcache/a.txt') AND vec IS NOT NULL")) == 772,
                    "SaveBackfilledVectorsAsync must default vector_encoding to int8 (772 bytes)");
            }

            var aRoundtrip = await repo.GetFileAsync("C:/wcache/a.txt");
            Require(aRoundtrip?.Segments.Single(s => s.Kind != "name").Source?.Fields is not null,
                "ReadAnchors must round-trip omitted Fields as non-null empty array");

            await repo.CompactStorageAsync();
            await using (var rawSql = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={wordCacheDb};Pooling=false"))
            {
                await rawSql.OpenAsync();
                using var fp16Cmd = rawSql.CreateCommand();
                fp16Cmd.CommandText = "SELECT count(*) FROM segments WHERE vec IS NOT NULL AND length(vec) = 1536";
                Require(Convert.ToInt64(fp16Cmd.ExecuteScalar()) == 0, "CompactStorageAsync must convert all 1536-byte FP16 vectors to Int8");
                using var bLenCmd = rawSql.CreateCommand();
                bLenCmd.CommandText = "SELECT length(vec) FROM segments WHERE file=(SELECT id FROM files WHERE path='C:/wcache/b.txt') AND vec IS NOT NULL";
                Require(Convert.ToInt64(bLenCmd.ExecuteScalar()) == 772, "b.txt vector must be compacted to 772 bytes");
            }
            var bRoundtrip = await repo.GetFileAsync("C:/wcache/b.txt");
            Require(VectorMath.Dot(Cosine(0.1), bRoundtrip!.Segments.Single(s => s.Kind != "name").Vector!) > 0.9999,
                "Compacted Int8 vector must preserve >0.9999 similarity");

            await using var resetRepo = new SqliteIndexRepository(Db("ir-p2-compact-reset"));
            await resetRepo.UpsertFileAsync(new(0, "C:/reset/f1.jpg", "image", 10, 1, "partial",
                "1 embedding errors: InvalidDataException: Vision feature count differs from valid, unpadded patch count", "{\"indexRoot\":\"C:/reset\"}", []));
            await resetRepo.UpsertFileAsync(new(0, "C:/reset/f2.doc", "doc", 10, 1, "skipped",
                "Legacy binary Office format .doc is not extracted because the isolated reader host is unavailable; save it as .docx", "{\"indexRoot\":\"C:/reset\"}", []));
            await resetRepo.UpsertFileAsync(new(0, "C:/reset/f3.txt", "doc", 10, 1, "done",
                null, "{\"indexRoot\":\"C:/reset\"}", []));
            await resetRepo.EnqueueIndexTaskAsync(new IndexTask("C:/reset/standalone.pdf", "C:/reset", false, "Add", null, "Deferred", 3, now.AddMinutes(10), now, "synthetic-defer"));

            int resetCount = await resetRepo.ResetFailedFilesAsync();
            Require(resetCount == 3, $"Expected 3 reset items (f1 partial + f2 skipped + standalone task), got {resetCount}");
            Require((await resetRepo.GetFileAsync("C:/reset/f1.jpg")) is { State: "pending", Detail: null }, "f1 vision error should reset to pending");
            Require((await resetRepo.GetFileAsync("C:/reset/f2.doc")) is { State: "pending", Detail: null }, "f2 host-unavailable skip should reset to pending");
            Require((await resetRepo.GetFileAsync("C:/reset/f3.txt")) is { State: "done" }, "done file must stay untouched");
            foreach (var tp in new[] { "C:/reset/f1.jpg", "C:/reset/f2.doc", "C:/reset/standalone.pdf" })
            {
                var task = await resetRepo.GetTaskAsync(tp);
                Require(task is { State: "Ready", Attempts: 0 }, $"Task {tp} should be Ready with Attempts=0 after reset");
            }
            var dueTasks = await resetRepo.ReadDueTasksAsync(10);
            Require(dueTasks.Count == 3, $"Expected 3 due Ready tasks immediately after ResetFailedFilesAsync, got {dueTasks.Count}");
        });

        await Test("IR-P0-P2-QUERY-SHAPES-AND-LITERAL-FASTPATH", async () =>
        {
            await using var repo = new SqliteIndexRepository(Db("query-shapes"));
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.UpsertFileAsync(new(0, "C:/docs/2026/Q3 report.txt", "doc", 100, 1, "done",
                null, "{\"indexRoot\":\"C:/docs\"}",
                [new("chunk", "text", 0, null, "2026 Q3 quarterly budget summary", Cosine(0.8))]));
            await repo.UpsertFileAsync(new(0, "C:/docs/2026/split_path_excerpt.txt", "doc", 100, 1, "done",
                null, "{\"indexRoot\":\"C:/docs\"}",
                [new("chunk", "text", 0, null, "Q3 quarterly budget summary", Cosine(0.82))]));
            await repo.UpsertFileAsync(new(0, "C:/docs/quantum_plan.txt", "doc", 100, 1, "done",
                null, "{\"indexRoot\":\"C:/docs\"}",
                [new("chunk", "text", 0, null, "量子计算硬件路线图与架构设计", Cosine(0.75))]));
            await repo.UpsertFileAsync(new(0, "C:/docs/scattered.txt", "doc", 100, 1, "done",
                null, "{\"indexRoot\":\"C:/docs\"}",
                [new("chunk", "text", 0, null, "alpha " + new string('x', 120) + " beta", Cosine(0.1))]));
            await repo.UpsertFileAsync(new(0, "C:/docs/adjacent.txt", "doc", 100, 1, "done",
                null, "{\"indexRoot\":\"C:/docs\"}",
                [new("chunk", "text", 0, null, "alpha beta close match", Cosine(0.1))]));

            var svc = new SearchService(repo, new FakeEmbedding());

            // P1-2: Folder + filename combined literal match + P0-1 Hybrid literal fastpath
            var litRes = await svc.SearchAsync(new SearchRequest("2026 Q3", Mode: SearchMode.Hybrid));
            Require(litRes.Hits.Any(h => h.Path.EndsWith("/2026/Q3 report.txt", StringComparison.Ordinal) && (h.Channels?.Contains("filename") ?? false)),
                "Combined folder+filename literal should hit filename channel and pass Hybrid literal fastpath");

            // BLK-01: Split path+excerpt multi-literal query in Semantic mode must pass FilterVectorSegmentsAsync fastpath
            var splitSemRes = await svc.SearchAsync(new SearchRequest("2026 Q3", Mode: SearchMode.Semantic));
            Require(splitSemRes.Hits.Any(h => h.Path.EndsWith("/2026/split_path_excerpt.txt", StringComparison.Ordinal)),
                "Split path (2026) + excerpt (Q3) literal query must recall split_path_excerpt.txt in Semantic mode");

            // P0-2: Chinese natural-language sentence with filler stopwords must not be killed by Coverage
            var sentRes = await svc.SearchAsync(new SearchRequest("帮我找一下关于量子计算的相关方案", Mode: SearchMode.Keyword));
            Require(sentRes.Hits.Any(h => h.Path.EndsWith("/quantum_plan.txt", StringComparison.Ordinal)),
                "Chinese sentence with filler stopwords should recall quantum_plan.txt in Keyword mode");

            // P1-1: Multi-word proximity preference
            var proxRes = await svc.SearchAsync(new SearchRequest("alpha beta", Mode: SearchMode.Keyword));
            Require(proxRes.Hits.Count >= 2 && proxRes.Hits[0].Path.EndsWith("/adjacent.txt", StringComparison.Ordinal),
                "Adjacent multi-word match should outrank scattered match");

            // P2: Per-file max calibration prevents single multi-segment file from distorting Z-score
            await using var calRepo = new SqliteIndexRepository(Db("per-file-cal"));
            await calRepo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            var manyUnits = Enumerable.Range(0, 40)
                .Select(i => new IndexSegment("chunk", "text", i, null, $"unit {i}", Cosine(0.45),
                    Source: new SourceAnchor(new SourceLocation("pdf-page", Page: i + 1), "body", null, [])))
                .ToArray();
            await calRepo.UpsertFileAsync(new(0, "C:/cal/big.txt", "doc", 1000, 1, "done", null, "{\"indexRoot\":\"C:/cal\"}", manyUnits));
            for (int i = 0; i < 5; i++)
                await calRepo.UpsertFileAsync(File($"C:/cal/small_{i}.txt", "text", Cosine(0.1)));
            await calRepo.UpsertFileAsync(File("C:/cal/target.txt", "text", Cosine(0.85)));
            var calRes = await new SearchService(calRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Mode: SearchMode.Semantic));
            Require(calRes.Hits.Any(h => h.Path.EndsWith("/target.txt", StringComparison.Ordinal)),
                "Per-file calibration should recall target.txt even when big.txt has 40 medium-cosine units");

            // Schema6 unified contentless fts + VACUUM inside CompactStorageAsync
            string legacyDb = Db("legacy-fts-seg-compact");
            await using var legacyRepo = new SqliteIndexRepository(legacyDb);
            await legacyRepo.UpsertFileAsync(new(0, "C:/legacy/doc.txt", "doc", 100, 1, "done", null, "{\"indexRoot\":\"C:/legacy\"}",
                [new("chunk", "text", 0, null, "医疗语义层架构", null)]));
            await legacyRepo.DisposeAsync();
            await using var reopenedLegacy = new SqliteIndexRepository(legacyDb);
            await reopenedLegacy.CompactStorageAsync();
            await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={legacyDb};Pooling=false"))
            {
                await raw.OpenAsync();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE name IN ('fts_content','fts_seg','fts_seg_content')";
                Require(Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 0, "Schema6 CompactStorageAsync must keep contentless unified fts");
            }
            var legacySearch = await new SearchService(reopenedLegacy).SearchAsync(new SearchRequest("医疗 语义", Mode: SearchMode.Keyword));
            Require(legacySearch.Hits.Any(h => h.Path == "C:/legacy/doc.txt"), "Unified contentless fts must preserve CJK keyword search");

            // Preview P0-P2: vector-less file snapshot
            await reopenedLegacy.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await reopenedLegacy.UpsertFileAsync(new(0, "C:/legacy/vec.txt", "doc", 50, 1, "done", null, "{\"indexRoot\":\"C:/legacy\"}",
                [new("chunk", "text", 1, null, "vectorless snapshot check", Cosine(0.9),
                    Source: new SourceAnchor(new SourceLocation("pdf-page", Page: 2), "ocr", null, []))]));
            var noVec = await reopenedLegacy.GetFileWithoutVectorsAsync("C:/legacy/vec.txt");
            Require(noVec is not null && noVec.Segments.Any(s => s.Kind != "name" && s.Vector is null && s.Source?.Location.Page == 2),
                "GetFileWithoutVectorsAsync must preserve segments/anchors without decoding vectors");
        });

        await Test("INDEX-P0-P2-QUEUE-ADMISSION-BATCH-STATES-AND-PENDING-PRESERVE", async () =>
        {
            string qSandbox = Path.Combine(root, "idx-p0-p2");
            string docs = Path.Combine(qSandbox, "docs");
            string excludedDir = Path.Combine(docs, "excluded");
            string skippedSub = Path.Combine(docs, "node_modules", "pkg");
            string dotGitSub = Path.Combine(docs, ".git");
            Directory.CreateDirectory(docs);
            Directory.CreateDirectory(excludedDir);
            Directory.CreateDirectory(skippedSub);
            Directory.CreateDirectory(dotGitSub);

            await using var repo = new SqliteIndexRepository(Db("idx-p0-p2"));
            await repo.InitializeAsync();
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await using var queue = new WinSight.Infrastructure.Indexing.IncrementalIndexQueue(
                repo,
                maxQueueTasks: 2,
                quietPeriod: TimeSpan.FromMilliseconds(20),
                maxWait: TimeSpan.FromSeconds(2))
            {
                ExcludedRoots = [excludedDir],
                SkipExtensions = new HashSet<string>(["rtf"], StringComparer.OrdinalIgnoreCase)
            };
            await queue.InitializeAsync();

            string validTxt = Path.Combine(docs, "valid.txt");
            string validMd = Path.Combine(docs, "note.md");
            string dllPath = Path.Combine(docs, "build.dll");
            string pdbPath = Path.Combine(docs, "cache.pdb");
            string rtfPath = Path.Combine(docs, "skipme.rtf");
            string nmMd = Path.Combine(skippedSub, "index.md");
            string gitCfg = Path.Combine(dotGitSub, "config");
            string exTxt = Path.Combine(excludedDir, "ignored.txt");

            System.IO.File.WriteAllText(validTxt, "valid txt content");
            System.IO.File.WriteAllText(validMd, "valid md content");
            System.IO.File.WriteAllText(dllPath, "binary");
            System.IO.File.WriteAllText(pdbPath, "symbols");
            System.IO.File.WriteAllText(rtfPath, @"{\rtf1 skipped}");
            System.IO.File.WriteAllText(nmMd, "# pkg");
            System.IO.File.WriteAllText(gitCfg, "[core]");
            System.IO.File.WriteAllText(exTxt, "excluded");

            foreach (var bad in new[] { dllPath, pdbPath, rtfPath, nmMd, gitCfg, exTxt })
            {
                await queue.EnqueueEventAsync(bad, docs, false, WatcherChangeTypes.Created);
                Require(await repo.GetTaskAsync(bad) is null, $"Non-qualifying path must not enter queue: {bad}");
            }

            await queue.EnqueueEventAsync(validTxt, docs, false, WatcherChangeTypes.Created);
            await queue.EnqueueEventAsync(validMd, docs, false, WatcherChangeTypes.Created);
            Require(await repo.GetTaskAsync(validTxt) is not null && await repo.GetTaskAsync(validMd) is not null, "Valid files must enter queue");

            // Rename valid -> ignored extension must emit Delete for oldPath only
            await repo.AckTasksAsync([WinSight.Infrastructure.Extraction.FilePolicy.Normalize(validTxt), WinSight.Infrastructure.Extraction.FilePolicy.Normalize(validMd)]);
            await queue.EnqueueEventAsync(dllPath, docs, false, WatcherChangeTypes.Renamed, oldPath: validTxt);
            var renDelTask = await repo.GetTaskAsync(validTxt);
            Require(renDelTask is { Kind: "Delete" } && await repo.GetTaskAsync(dllPath) is null,
                "Rename from valid to ignored extension must enqueue Delete for oldPath only");
            await repo.AckTaskAsync(renDelTask!.Path);

            // Upsert validMd as vectorless partial with SemanticUnavailableDetail; ReconcileRootAsync must NOT re-queue it
            var mdInfo = new FileInfo(validMd);
            string normMd = WinSight.Infrastructure.Extraction.FilePolicy.Normalize(validMd);
            await repo.UpsertFileAsync(new(0, normMd, "doc", mdInfo.Length, new DateTimeOffset(mdInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0,
                "partial", WinSight.Infrastructure.Extraction.FilePolicy.SemanticUnavailableDetail, null,
                [new("chunk", "none", 1, null, "partial searchable text", null)]));

            for (int i = 0; i < 3; i++)
                System.IO.File.WriteAllText(Path.Combine(docs, $"extra{i}.txt"), $"extra {i}");

            await queue.ReconcileRootAsync(docs, code: false, force: true);
            foreach (var bad in new[] { dllPath, pdbPath, rtfPath, nmMd, gitCfg, exTxt, validMd })
                Require(await repo.GetTaskAsync(bad) is null, $"Reconcile must not enqueue skipped or text-partial path: {bad}");
            Require((await repo.GetTaskCountsAsync()).Values.Sum() <= 2 && queue.DroppedCount > 0,
                "Reconcile must enforce maxQueueTasks cap via TrimTasksAsync");

            // Non-destructive pre-extraction pending marker preserves segments, FTS matchability, and backfilled vectors
            string normKeep = WinSight.Infrastructure.Extraction.FilePolicy.Normalize(validTxt);
            await repo.UpsertFileAsync(new(0, normKeep, "doc", 17, 1, "done", null, "{\"indexRoot\":\"" + docs.Replace("\\", "\\\\") + "\"}",
                [new("chunk", "text", 1, null, "semantic alpha preserve", Cosine(0.95))]));
            await repo.UpsertFileAsync(new(0, normKeep, "doc", 17, 2, "pending", null, null, []));
            var preserved = await repo.GetFileAsync(normKeep);
            Require(preserved is { State: "pending" } && preserved.Segments.Any(s => s.Excerpt == "semantic alpha preserve" && s.Vector is not null),
                "Pre-extraction pending marker must preserve segments and vectors");
            var kwHits = await repo.KeywordSearchAsync("semantic alpha", 5);
            Require(kwHits.Any(h => h.FileId == preserved!.Id), "Pre-extraction pending marker must preserve FTS visibility");

            // Batch UpdateTasksStateAsync and AckTasksAsync
            var now = DateTimeOffset.UtcNow;
            var batchTasks = Enumerable.Range(0, 3)
                .Select(i => new IndexTask(WinSight.Infrastructure.Extraction.FilePolicy.Normalize(Path.Combine(docs, $"batch{i}.txt")), docs, false, "Add", null, "Ready", 0, now, now))
                .ToArray();
            await repo.AckTasksAsync((await repo.ReadDueTasksAsync(20)).Select(t => t.Path).ToArray());
            await repo.EnqueueIndexTasksAsync(batchTasks);
            await repo.UpdateTasksStateAsync(batchTasks, "Running", now);
            foreach (var bt in batchTasks)
                Require((await repo.GetTaskAsync(bt.Path)) is { State: "Running" }, "Batch UpdateTasksStateAsync must mark Running");
            await repo.AckTasksAsync(batchTasks.Select(t => t.Path).ToArray());
            Require((await repo.GetTaskCountsAsync()).Values.Sum() == 0, "Batch AckTasksAsync must delete all tasks");

            // BLOCKING-1: Nested chosen root inside excluded directory must survive ancestor reconcile (NM-BR-02)
            string chosenDir = Path.Combine(excludedDir, "chosen");
            Directory.CreateDirectory(chosenDir);
            string chosenFile = WinSight.Infrastructure.Extraction.FilePolicy.Normalize(Path.Combine(chosenDir, "allowed.txt"));
            System.IO.File.WriteAllText(chosenFile, "nested allowed content");
            var chosenFi = new FileInfo(chosenFile);
            await repo.UpsertFileAsync(new(0, chosenFile, "doc", chosenFi.Length,
                new DateTimeOffset(chosenFi.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0,
                "done", null, "{\"indexRoot\":\"" + chosenDir.Replace("\\", "\\\\") + "\"}",
                [new("chunk", "none", 1, null, "nested allowed content", null)]));

            await using var nestedQueue = new WinSight.Infrastructure.Indexing.IncrementalIndexQueue(repo, maxQueueTasks: 100)
            {
                AuthorizedRoots = [docs, chosenDir],
                ExcludedRoots = [excludedDir],
                SkipExtensions = new HashSet<string>(["rtf"], StringComparer.OrdinalIgnoreCase)
            };
            await nestedQueue.InitializeAsync();
            await nestedQueue.ReconcileRootsAsync([docs, chosenDir], code: false, force: true, requireStabilization: false);
            var chosenTask = await repo.GetTaskAsync(chosenFile);
            Require(chosenTask is null || chosenTask.Kind != "Delete",
                $"Nested chosen root file must not be marked for deletion on ancestor reconcile (task={chosenTask?.Kind})");
            Require(await repo.GetTaskAsync(exTxt) is null, "Non-overridden excluded file must still be skipped");

            // Case-only rename must emit Update preserving pre-existing casing (NM-BR-08)
            string upperCasePath = Path.Combine(chosenDir, "CaseRename.txt");
            System.IO.File.WriteAllText(upperCasePath, "case rename");
            string lowerCasePath = Path.Combine(chosenDir, "caserename.txt");
            await nestedQueue.EnqueueEventAsync(lowerCasePath, docs, false, WatcherChangeTypes.Renamed, oldPath: upperCasePath);
            var caseTask = await repo.GetTaskAsync(upperCasePath);
            Require(caseTask is { Kind: "Update", Tombstone: null }, "Case-only rename must enqueue Update preserving old path casing");
            await repo.AckTaskAsync(caseTask!.Path);

            // NON-BLOCKING-5: USN V2/V3 record buffer parsing & fail-closed on V3 128-bit FRN / V4+
            byte[] v2Name = System.Text.Encoding.Unicode.GetBytes("v2.txt");
            byte[] v3Name = System.Text.Encoding.Unicode.GetBytes("v3.txt");
            int v2Len = (60 + v2Name.Length + 7) & ~7;
            int v3Len = (76 + v3Name.Length + 7) & ~7;
            uint totalBytes = (uint)(8 + v2Len + v3Len);
            IntPtr usnBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal((int)totalBytes);
            try
            {
                for (int i = 0; i < (int)totalBytes; i++) System.Runtime.InteropServices.Marshal.WriteByte(usnBuf, i, 0);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, 0, 700L);
                // V2 at offset 8
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, 8 + 0, v2Len);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, 8 + 4, 2);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, 8 + 8, 1001L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, 8 + 16, 10L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, 8 + 24, 500L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, 8 + 32, DateTimeOffset.UtcNow.ToFileTime());
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, 8 + 40, unchecked((int)WinSight.Infrastructure.Indexing.UsnJournalReader.USN_REASON_FILE_CREATE));
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, 8 + 52, 0x20);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, 8 + 56, (short)v2Name.Length);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, 8 + 58, 60);
                System.Runtime.InteropServices.Marshal.Copy(v2Name, 0, IntPtr.Add(usnBuf, 8 + 60), v2Name.Length);
                // V3 at offset 8 + v2Len
                int off3 = 8 + v2Len;
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, off3 + 0, v3Len);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, off3 + 4, 3);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 8, 2002L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 16, 0L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 24, 20L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 32, 0L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 40, 600L);
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 48, DateTimeOffset.UtcNow.ToFileTime());
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, off3 + 56, unchecked((int)WinSight.Infrastructure.Indexing.UsnJournalReader.USN_REASON_DATA_EXTEND));
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, off3 + 68, 0x20);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, off3 + 72, (short)v3Name.Length);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, off3 + 74, 76);
                System.Runtime.InteropServices.Marshal.Copy(v3Name, 0, IntPtr.Add(usnBuf, off3 + 76), v3Name.Length);

                var parsedList = new List<WinSight.Infrastructure.Indexing.UsnChangeRecord>();
                var parseOk = WinSight.Infrastructure.Indexing.UsnJournalReader.ParseRecordBuffer(usnBuf, totalBytes, 400L, 5000, parsedList);
                Require(parseOk.Ok && parsedList.Count == 2 && parseOk.NextUsn == 700L
                    && parsedList[0].FileName == "v2.txt" && parsedList[0].FileReferenceNumber == 1001UL
                    && parsedList[1].FileName == "v3.txt" && parsedList[1].FileReferenceNumber == 2002UL && parsedList[1].Usn == 600L,
                    "USN ParseRecordBuffer must parse both V2 and 64-bit V3 records accurately");

                // V3 with non-zero high 64 bits must fail closed
                System.Runtime.InteropServices.Marshal.WriteInt64(usnBuf, off3 + 16, 1L);
                var parseHigh = WinSight.Infrastructure.Indexing.UsnJournalReader.ParseRecordBuffer(usnBuf, totalBytes, 400L, 5000, new List<WinSight.Infrastructure.Indexing.UsnChangeRecord>());
                Require(!parseHigh.Ok && parseHigh.ErrorReason == "unsupported-128bit-frn",
                    $"V3 non-zero frnHigh must fail closed, got ok={parseHigh.Ok} err={parseHigh.ErrorReason}");

                // V4 record must fail closed
                System.Runtime.InteropServices.Marshal.WriteInt32(usnBuf, 8 + 0, 80);
                System.Runtime.InteropServices.Marshal.WriteInt16(usnBuf, 8 + 4, 4);
                var parseV4 = WinSight.Infrastructure.Indexing.UsnJournalReader.ParseRecordBuffer(usnBuf, 88, 400L, 5000, new List<WinSight.Infrastructure.Indexing.UsnChangeRecord>());
                Require(!parseV4.Ok && parseV4.ErrorReason == "unsupported-record-v4",
                    $"USN major v4 must fail closed, got ok={parseV4.Ok} err={parseV4.ErrorReason}");
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(usnBuf);
            }

            // BLOCKING-3: Multi-page USN catch-up (>5000 records) succeeds and >40-page backlog fails closed to directory fallback
            await using var usnRepo = new SqliteIndexRepository(Db("idx-usn-paging"));
            await usnRepo.InitializeAsync();
            await usnRepo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await usnRepo.UpsertFileAsync(new(0, chosenFile, "doc", chosenFi.Length,
                new DateTimeOffset(chosenFi.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0,
                "done", null, null, [new("chunk", "none", 1, null, "nested allowed content", null)]));
            await usnRepo.SaveUsnCheckpointAsync("VOL_PAGING", "00000000000000AA", "1000", DateTimeOffset.UtcNow.AddMinutes(-1));

            var fillerRecord = new WinSight.Infrastructure.Indexing.UsnChangeRecord(1001, 9001, 1, WinSight.Infrastructure.Indexing.UsnJournalReader.USN_REASON_DATA_EXTEND, "filler.txt", DateTimeOffset.UtcNow);
            var targetRecord = new WinSight.Infrastructure.Indexing.UsnChangeRecord(6000, 9002, 2, WinSight.Infrastructure.Indexing.UsnJournalReader.USN_REASON_FILE_CREATE, "allowed.txt", DateTimeOffset.UtcNow);
            var page1 = Enumerable.Repeat(fillerRecord, 5000).ToArray();
            int multiCall = 0;
            var multiPageReader = new ScriptedUsnReader(
                "VOL_PAGING",
                new WinSight.Infrastructure.Indexing.UsnJournalInfo(0xAAUL, 100, 6001),
                (_, _, startUsn, max) =>
                {
                    multiCall++;
                    return startUsn == 1000
                        ? (true, (IReadOnlyList<WinSight.Infrastructure.Indexing.UsnChangeRecord>)page1, 6000L, (string?)null)
                        : (true, (IReadOnlyList<WinSight.Infrastructure.Indexing.UsnChangeRecord>)[targetRecord], 6001L, (string?)null);
                },
                frn => frn == 9002UL ? chosenFile : null);
            await using (var multiQueue = new WinSight.Infrastructure.Indexing.IncrementalIndexQueue(usnRepo, usnReader: multiPageReader)
            {
                AuthorizedRoots = [docs, chosenDir],
                ExcludedRoots = [excludedDir]
            })
            {
                await multiQueue.InitializeAsync();
                bool ok = await multiQueue.ReconcileRootsAsync([docs, chosenDir], code: false, force: true, requireStabilization: false);
                Require(ok && multiCall == 2 && multiQueue.UsnState == "usn_caught_up(1 records)",
                    $"Multi-page USN must catch up in 2 pages, got ok={ok} calls={multiCall} state={multiQueue.UsnState}");
                Require((await usnRepo.GetUsnCheckpointAsync("VOL_PAGING"))?.NextUsn == "6001", "Multi-page USN checkpoint must advance to 6001");
            }

            await usnRepo.SaveUsnCheckpointAsync("VOL_PAGING", "00000000000000AA", "1000", DateTimeOffset.UtcNow.AddMinutes(-1));
            int overflowCalls = 0;
            var backlogReader = new ScriptedUsnReader(
                "VOL_PAGING",
                new WinSight.Infrastructure.Indexing.UsnJournalInfo(0xAAUL, 100, 999999L),
                (_, _, startUsn, max) =>
                {
                    overflowCalls++;
                    return (true, (IReadOnlyList<WinSight.Infrastructure.Indexing.UsnChangeRecord>)page1, startUsn + 100L, (string?)null);
                },
                _ => null);
            await using (var overflowQueue = new WinSight.Infrastructure.Indexing.IncrementalIndexQueue(usnRepo, usnReader: backlogReader)
            {
                AuthorizedRoots = [docs, chosenDir],
                ExcludedRoots = [excludedDir]
            })
            {
                await overflowQueue.InitializeAsync();
                bool ok = await overflowQueue.ReconcileRootsAsync([docs, chosenDir], code: false, force: true, requireStabilization: false);
                Require(ok && overflowCalls == 40 && overflowQueue.UsnState == "usn_unavailable(backlog-exceeded)",
                    $"USN backlog >40 pages must degrade to backlog-exceeded, got ok={ok} calls={overflowCalls} state={overflowQueue.UsnState}");
                var afterFallbackTask = await usnRepo.GetTaskAsync(chosenFile);
                Require(afterFallbackTask is null || afterFallbackTask.Kind != "Delete",
                    "Fallback reconcile after backlog-exceeded must preserve nested chosen root files");
            }

            // INDX-R2-BLK-01 (NM-BR-08): ReadFileHeadersByPathsAsync & queue Delete preserve stored binary casing
            await using var caseRepo = new SqliteIndexRepository(Db("idx-r2-blk01"));
            await caseRepo.InitializeAsync();
            string mixedCasePath = WinSight.Infrastructure.Extraction.FilePolicy.Normalize(Path.Combine(docs, "MixedCaseFile.txt"));
            System.IO.File.WriteAllText(mixedCasePath, "mixed case binary identity content");
            var mixedFi = new FileInfo(mixedCasePath);
            await caseRepo.UpsertFileAsync(new(0, mixedCasePath, "doc", mixedFi.Length,
                new DateTimeOffset(mixedFi.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0,
                "done", null, "{\"indexRoot\":\"" + docs.Replace("\\", "\\\\") + "\"}",
                [new("chunk", "none", 1, null, "mixed case segment", null)]));
            var storedMixed = await caseRepo.GetFileAsync(mixedCasePath);
            Require(storedMixed is not null, "Seeded MixedCaseFile.txt must exist in repository");

            string lowerCaseQueryPath = WinSight.Infrastructure.Extraction.FilePolicy.Normalize(Path.Combine(docs, "mixedcasefile.txt"));
            var headerLookup = await caseRepo.ReadFileHeadersByPathsAsync([lowerCaseQueryPath]);
            Require(headerLookup.Count == 1
                && headerLookup[0].Id == storedMixed!.Id
                && string.Equals(headerLookup[0].Path, storedMixed.Path, StringComparison.Ordinal),
                $"ReadFileHeadersByPathsAsync must match OrdinalIgnoreCase while returning stored binary path/id (count={headerLookup.Count})");

            var delNow = DateTimeOffset.UtcNow;
            await caseRepo.EnqueueIndexTaskAsync(new IndexTask(lowerCaseQueryPath, docs, false, "Delete", null, "Ready", 0, delNow, delNow));
            await using (var delQueue = new WinSight.Infrastructure.Indexing.IncrementalIndexQueue(caseRepo))
            {
                await delQueue.InitializeAsync();
                int delCount = await delQueue.ProcessReadyTasksAsync(10);
                Require(delCount == 1, $"Expected 1 Delete task processed, got {delCount}");
            }
            Require(await caseRepo.GetFileAsync(mixedCasePath) is null, "Case-differing Delete task must remove stored MixedCaseFile row");
            Require(await caseRepo.GetTaskAsync(lowerCaseQueryPath) is null, "Processed Delete task must be acked");
        });

        await Test("PERF-11 schema6 unified fts5 mixed-script fastpath and vecbin.delta incremental log", async () =>
        {
            string s6Db = Db("perf11-schema6");
            await using var repo = new SqliteIndexRepository(s6Db);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.SetMetaAsync("embedding_info", System.Text.Json.JsonSerializer.Serialize(FakeEmbedding.Info("synthetic-profile-v1")));

            // Verify Schema6 DDL & index slimming
            await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={s6Db};Pooling=false"))
            {
                await raw.OpenAsync();
                using var verCmd = raw.CreateCommand();
                verCmd.CommandText = "PRAGMA user_version";
                Require(Convert.ToInt64(await verCmd.ExecuteScalarAsync()) == 6, "Schema6 must have user_version=6");

                using var slimCmd = raw.CreateCommand();
                slimCmd.CommandText = """
                    SELECT count(*) FROM sqlite_master
                    WHERE name IN ('fts_seg','fts_seg_content','fts_content','files_inode','ix_files_meta','ix_files_header','ix_segments_meta','ix_segments_embeddable')
                    """;
                Require(Convert.ToInt64(await slimCmd.ExecuteScalarAsync()) == 0,
                    "Schema6 must omit legacy fts_seg/fts_content and dropped redundant indexes");
            }

            // Mixed Latin + CJK keyword search against unified fts(name,body,seg)
            await repo.UpsertFileAsync(new(0, "C:/perf11/msl_arch.txt", "doc", 100, 1, "done", null, "{\"indexRoot\":\"C:/perf11\"}",
                [new("chunk", "text", 0, null, "WinSight 医疗语义层架构 design specification", Cosine(0.70))]));
            await repo.UpsertFileAsync(new(0, "C:/perf11/other.txt", "doc", 100, 1, "done", null, "{\"indexRoot\":\"C:/perf11\"}",
                [new("chunk", "text", 0, null, "unrelated english report", Cosine(0.20))]));
            await repo.UpsertFileAsync(new(0, "C:/perf11/deferred.txt", "doc", 100, 1, "partial",
                "1 deferred text embeddings", "{\"indexRoot\":\"C:/perf11\"}",
                [new("chunk", "none", 0, null, "deferred backfill target segment", null)]));

            var svc = new SearchService(repo, new FakeEmbedding());
            var mixedRes = await svc.SearchAsync(new SearchRequest("WinSight 医疗语义", Mode: SearchMode.Keyword));
            Require(mixedRes.Hits.Count >= 1 && mixedRes.Hits[0].Path == "C:/perf11/msl_arch.txt",
                $"Mixed Latin+CJK unified FTS search must hit msl_arch.txt, got {mixedRes.Hits.Count}");

            // Build base .vecbin via RefreshVecBinAsync (aux reader)
            bool built = await repo.RefreshVecBinAsync();
            Require(built && System.IO.File.Exists(s6Db + ".vecbin"), "RefreshVecBinAsync must write base .vecbin");
            Require(!System.IO.File.Exists(s6Db + ".vecbin.delta"), ".vecbin.delta must not exist before incremental backfill");

            // Backfill deferred segment -> appends .vecbin.delta incrementally without rewriting .vecbin
            var pending = await repo.ReadPendingEmbeddingSegmentsAsync(10);
            Require(pending.Count == 1, $"Expected 1 pending embedding segment, got {pending.Count}");
            int updated = await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending[0].Id, pending[0].FileId, Cosine(0.95))]);
            Require(updated == 1, $"Expected 1 backfilled segment, got {updated}");
            Require(System.IO.File.Exists(s6Db + ".vecbin.delta"), "SaveBackfilledVectorsAsync must append .vecbin.delta when base .vecbin exists");

            // Cold ReadOnly repository must load base .vecbin + .vecbin.delta and recall deferred.txt first
            await using (var roRepo = new SqliteIndexRepository(s6Db, readOnly: true))
            {
                await roRepo.InitializeAsync();
                var roSem = await new SearchService(roRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Mode: SearchMode.Semantic));
                Require(roSem.Hits.Count >= 2 && roSem.Hits[0].Path == "C:/perf11/deferred.txt",
                    $"Cold ReadOnly search with .vecbin.delta must rank deferred.txt first, got {(roSem.Hits.Count > 0 ? roSem.Hits[0].Path : "none")}");
            }

            // Torn tail resilience on .vecbin.delta
            string deltaPath = s6Db + ".vecbin.delta";
            byte[] deltaBytes = await System.IO.File.ReadAllBytesAsync(deltaPath);
            Require(deltaBytes.Length > 32, "Delta file must have header + record");
            await System.IO.File.WriteAllBytesAsync(deltaPath, deltaBytes[..^10]);

            await using (var tornRoRepo = new SqliteIndexRepository(s6Db, readOnly: true))
            {
                await tornRoRepo.InitializeAsync();
                var tornSem = await new SearchService(tornRoRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Mode: SearchMode.Semantic));
                Require(tornSem.Hits.Any(h => h.Path == "C:/perf11/msl_arch.txt"),
                    "Torn .vecbin.delta tail must recover gracefully via base/fallback without losing msl_arch.txt");
            }
        });

        await Test("PERF-11b consecutive backfill batches align vec_epoch in .vecbin.delta and mismatch skips orphan delta", async () =>
        {
            string p11bDb = Db("perf11b-delta-epoch");
            await using var repo = new SqliteIndexRepository(p11bDb);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.SetMetaAsync("vector_encoding", "int8");

            await repo.UpsertFileAsync(new(0, "C:/perf11b/base.txt", "doc", 100, 1, "done", null, "{\"indexRoot\":\"C:/perf11b\"}",
                [new("chunk", "text", 0, null, "base anchor segment", Cosine(0.50))]));
            await repo.UpsertFileAsync(new(0, "C:/perf11b/batch1.txt", "doc", 100, 1, "partial",
                "1 deferred text embeddings", "{\"indexRoot\":\"C:/perf11b\"}",
                [new("chunk", "none", 0, null, "first deferred segment", null)]));
            await repo.UpsertFileAsync(new(0, "C:/perf11b/batch2.txt", "doc", 100, 1, "partial",
                "1 deferred text embeddings", "{\"indexRoot\":\"C:/perf11b\"}",
                [new("chunk", "none", 0, null, "second deferred segment", null)]));

            Require(await repo.RefreshVecBinAsync(), "RefreshVecBinAsync must write base .vecbin for PERF-11b");

            var pending1 = await repo.ReadPendingEmbeddingSegmentsAsync(1);
            Require(pending1.Count == 1, $"Expected 1 pending segment in batch 1, got {pending1.Count}");
            Require(await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending1[0].Id, pending1[0].FileId, Cosine(0.85))]) == 1,
                "Batch 1 backfill must update 1 segment");

            var pending2 = await repo.ReadPendingEmbeddingSegmentsAsync(1);
            Require(pending2.Count == 1, $"Expected 1 pending segment in batch 2, got {pending2.Count}");
            Require(await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(pending2[0].Id, pending2[0].FileId, Cosine(0.96))]) == 1,
                "Batch 2 backfill must update 1 segment");

            string liveFp;
            using (var rawConn = new SqliteConnection($"Data Source={p11bDb};Mode=ReadOnly"))
            {
                rawConn.Open();
                using var fpCmd = rawConn.CreateCommand();
                fpCmd.CommandText = "SELECT (SELECT value FROM meta WHERE key='vector_encoding') || ':' || (SELECT value FROM meta WHERE key='vec_epoch') || ':' || COUNT(*) || ':' || COALESCE(MAX(id),0) || ':' || COALESCE(SUM(id),0) FROM segments WHERE vec IS NOT NULL";
                liveFp = (string)fpCmd.ExecuteScalar()!;
            }

            Require(CompactVectorIndex.TryInspectVecBinChain(p11bDb + ".vecbin", "synthetic-profile-v1", out _, out var tailFp, out int chainOps)
                && chainOps == 2 && string.Equals(tailFp, liveFp, StringComparison.Ordinal),
                $"Expected .vecbin.delta chain tail '{liveFp}' with 2 ops, got '{tailFp}' (ops={chainOps})");

            var headers = (await repo.ReadFileHeadersAsync()).ToDictionary(f => f.Id);
            Require(CompactVectorIndex.TryLoadVecBinWithDelta(p11bDb + ".vecbin", headers, liveFp, "synthetic-profile-v1", out var mmapped, out int replayed)
                && mmapped is not null && replayed == 2,
                $"TryLoadVecBinWithDelta must match live fingerprint and replay 2 ops (replayed={replayed})");
            mmapped!.ReleaseMmap();

            await using (var roRepo = new SqliteIndexRepository(p11bDb, readOnly: true))
            {
                await roRepo.InitializeAsync();
                var roSem = await new SearchService(roRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Mode: SearchMode.Semantic));
                Require(roSem.Hits.Count >= 2 && roSem.Hits[0].Path == "C:/perf11b/batch2.txt" && roSem.Hits[1].Path == "C:/perf11b/batch1.txt",
                    $"Cold ReadOnly search after 2 backfill batches must rank batch2.txt (#1) and batch1.txt (#2), got {(roSem.Hits.Count > 0 ? roSem.Hits[0].Path : "none")} (count={roSem.Hits.Count})");
            }

            // Mismatch case: bump vec_epoch after RefreshVecBinAsync so base .vecbin is stale; SaveBackfilledVectorsAsync must not leave a 0-byte .vecbin.delta orphan
            string mismatchDb = Db("perf11b-delta-mismatch");
            await using var mismatchRepo = new SqliteIndexRepository(mismatchDb);
            await mismatchRepo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await mismatchRepo.SetMetaAsync("vector_encoding", "int8");
            await mismatchRepo.UpsertFileAsync(new(0, "C:/perf11b_m/base.txt", "doc", 100, 1, "done", null, "{\"indexRoot\":\"C:/perf11b_m\"}",
                [new("chunk", "text", 0, null, "base anchor segment", Cosine(0.50))]));
            Require(await mismatchRepo.RefreshVecBinAsync(), "RefreshVecBinAsync must write base .vecbin for mismatch test");
            await mismatchRepo.UpsertFileAsync(new(0, "C:/perf11b_m/bump_epoch.txt", "doc", 100, 1, "done",
                null, "{\"indexRoot\":\"C:/perf11b_m\"}",
                [new("chunk", "text", 0, null, "bump vec epoch before deferred", Cosine(0.40))]));
            // Simulate missing delta file after epoch advance so base .vecbin is stale without a delta chain.
            if (System.IO.File.Exists(mismatchDb + ".vecbin.delta"))
                System.IO.File.Delete(mismatchDb + ".vecbin.delta");
            await mismatchRepo.UpsertFileAsync(new(0, "C:/perf11b_m/deferred.txt", "doc", 100, 1, "partial",
                "1 deferred text embeddings", "{\"indexRoot\":\"C:/perf11b_m\"}",
                [new("chunk", "none", 0, null, "deferred after vecbin", null)]));
            var mPending = await mismatchRepo.ReadPendingEmbeddingSegmentsAsync(1);
            Require(mPending.Count == 1, "Expected 1 pending segment in mismatch DB");
            Require(await mismatchRepo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(mPending[0].Id, mPending[0].FileId, Cosine(0.90))]) == 1,
                "Backfill in mismatch DB must still persist vector to SQLite");
            Require(!System.IO.File.Exists(mismatchDb + ".vecbin.delta"),
                "Stale .vecbin mismatch must not create an orphan 0-byte .vecbin.delta file");
        });

        await Test("PERF-12 slot-list filtered vector scan, scope cache parity, and empty-excerpt cache invalidation", async () =>
        {
            string p12Db = Db("perf12-filtered");
            await using var repo = new SqliteIndexRepository(p12Db);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
            await repo.SetMetaAsync("vector_encoding", "int8");

            // Seed >256 files across scopeA / scopeB and two kinds (doc / pdf) so slot-list path triggers (>256 vectors)
            var batch = new List<IndexedFile>(280);
            for (int i = 0; i < 280; i++)
            {
                string folder = i < 40 ? "C:/p12/scopeA" : (i < 60 ? "C:/p12/blocked" : "C:/p12/scopeB/sub");
                string fKind = i % 3 == 0 ? "pdf" : "doc";
                string lit = i % 10 == 0 ? " INV-2026-991" : "";
                batch.Add(new IndexedFile(0, $"{folder}/file_{i:D3}.txt", fKind, 100, 1 + i, "done", null, "{\"indexRoot\":\"C:/p12\"}",
                    [
                        new("chunk", "text", 1, null, $"topic record alpha_{i}{lit}", Cosine(0.30 + (i % 7) * 0.08)),
                        new("chunk", "text", 2, null, $"secondary unit beta_{i}", Cosine(0.20 + (i % 5) * 0.05))
                    ]));
            }
            await repo.UpsertFilesBatchAsync(batch);
            Require(await repo.RefreshVecBinAsync(), "RefreshVecBinAsync must write base .vecbin for PERF-12");

            // Live delta + tombstoned mmap slot (update file 0 and add new file 280)
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p12/scopeA/file_000.txt", "doc", 120, 500, "done", null, "{\"indexRoot\":\"C:/p12\"}",
                [new("chunk", "text", 1, null, "topic record alpha_0 INV-2026-991 updated", Cosine(0.92))]));
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p12/scopeA/file_new.txt", "doc", 120, 501, "done", null, "{\"indexRoot\":\"C:/p12\"}",
                [new("chunk", "text", 1, null, "topic new delta INV-2026-991", Cosine(0.88))]));

            // 1. Authorized-scope caching + PathSearchIndex.FilterScope parity
            Func<string, bool> auth = p => !p.StartsWith("C:/p12/blocked", StringComparison.OrdinalIgnoreCase);
            var svc = new SearchService(repo, new FakeEmbedding(), auth);
            var scopeASem = await svc.SearchAsync(new SearchRequest("topic", Kind: "doc", Root: "C:/p12/scopeA", Mode: SearchMode.Semantic, Limit: 20));
            Require(scopeASem.Hits.Count >= 2 && scopeASem.Hits[0].Path == "C:/p12/scopeA/file_000.txt" && scopeASem.Hits[1].Path == "C:/p12/scopeA/file_new.txt",
                $"Scoped slot-list semantic search must rank updated delta file_000.txt (#1) and file_new.txt (#2), got {(scopeASem.Hits.Count > 0 ? scopeASem.Hits[0].Path : "none")}");
            Require(scopeASem.Hits.All(h => h.Path.StartsWith("C:/p12/scopeA/", StringComparison.OrdinalIgnoreCase) && h.Kind == "doc"),
                "Scoped slot-list semantic search must strictly enforce Root and Kind");

            var scopeARes1 = await svc.SearchAsync(new SearchRequest("topic", Kind: "doc", Root: "C:/p12/scopeA", Mode: SearchMode.Hybrid, Limit: 20));
            var scopeARes2 = await svc.SearchAsync(new SearchRequest("topic", Kind: "doc", Root: "C:/p12/scopeA", Mode: SearchMode.Hybrid, Limit: 20));
            Require(scopeARes1.Hits.Count > 0 && scopeARes1.Hits.Any(h => h.Path == "C:/p12/scopeA/file_000.txt"),
                "Scoped hybrid search must recall updated delta file_000.txt");
            Require(scopeARes1.Hits.Select(h => (h.FileId, h.Location)).SequenceEqual(scopeARes2.Hits.Select(h => (h.FileId, h.Location))),
                "Repeated authorized scoped queries must return identical results");
            Require(scopeARes1.Hits.All(h => h.Path.StartsWith("C:/p12/scopeA/", StringComparison.OrdinalIgnoreCase) && h.Kind == "doc"),
                "PathSearchIndex.FilterScope must enforce both Root and Kind strictly");

            var fullAuthRes = await svc.SearchAsync(new SearchRequest("INV-2026-991", Mode: SearchMode.Hybrid, Limit: 20));
            Require(fullAuthRes.Hits.All(h => !h.Path.StartsWith("C:/p12/blocked/", StringComparison.OrdinalIgnoreCase)),
                "Authorized scope cache must exclude C:/p12/blocked");

            // 2. ScanCompactByFileSlots vs linear ScanCompactChunks exact mathematical parity
            var allFiles = (await repo.ReadFilesAsync()).ToDictionary(f => f.Id);
            var vecIdx = new CompactVectorIndex(allFiles);
            // Build an in-memory index matching repo vectors to verify slot walk == chunk walk across delta & tombstones
            var allVecFiles = allFiles.Where(kv => !kv.Value.Path.StartsWith("C:/p12/blocked/", StringComparison.OrdinalIgnoreCase)).ToDictionary(kv => kv.Key, kv => kv.Value);
            long synthSegId = 1;
            foreach (var f in allFiles.Values)
            {
                foreach (var s in f.Segments)
                {
                    if (s.Vector is null) continue;
                    var q = new sbyte[CompactVectorIndex.Dimension];
                    VectorContract.Validate(s.Vector);
                    float maxAbs = 0f;
                    for (int k = 0; k < q.Length; k++) maxAbs = MathF.Max(maxAbs, MathF.Abs(s.Vector[k]));
                    float scale = maxAbs > 0f ? maxAbs / 127f : 1f;
                    for (int k = 0; k < q.Length; k++) q[k] = (sbyte)Math.Clamp((int)MathF.Round(s.Vector[k] / scale), -127, 127);
                    vecIdx.Add(synthSegId++, f.Id, CompactVectorIndex.ComputeUnitHash("file"), vecIdx.InternChannel("text"), q, scale);
                }
            }
            var scopeAFiles = allVecFiles.Where(kv => kv.Value.Path.StartsWith("C:/p12/scopeA/", StringComparison.OrdinalIgnoreCase)).ToDictionary(kv => kv.Key, kv => kv.Value);
            var qVec = Cosine(1.0);
            Span<short> qInt16 = stackalloc short[CompactVectorIndex.Dimension];
            CompactVectorIndex.QuantizeQuery(qVec, qInt16, out float qScale);
            var linearMap = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>();
            SearchService.ScanCompactChunks(vecIdx, 0, vecIdx.ChunkCount, scopeAFiles, qInt16, qScale, null, linearMap, CancellationToken.None);
            var slotMap = new Dictionary<(long FileId, ulong UnitHash, byte ChannelId), (long SegmentId, double Cosine)>();
            SearchService.ScanCompactByFileSlots(vecIdx, scopeAFiles.Keys, null, qInt16, qScale, null, slotMap, CancellationToken.None);
            Require(linearMap.Count == slotMap.Count && linearMap.Count > 0, $"Slot map count {slotMap.Count} must match linear count {linearMap.Count}");
            foreach (var kv in linearMap)
            {
                Require(slotMap.TryGetValue(kv.Key, out var sv) && sv.SegmentId == kv.Value.SegmentId && Math.Abs(sv.Cosine - kv.Value.Cosine) < 1e-12,
                    $"Slot walk diverged from linear chunk walk for file {kv.Key.FileId}");
            }

            // 3. FilterVectorSegmentsAsync empty-excerpt cache invalidation when a vectorized empty-excerpt segment is added
            var litPlan = new DocumentSearchQuery("EMPTYSEG-2026-001", null);
            var emptyFilesMap = allVecFiles;
            var filterBefore = await repo.FilterVectorSegmentsAsync(emptyFilesMap, litPlan, CancellationToken.None);
            Require(filterBefore.AllowedSegmentIds.Count == 0, "No empty-excerpt anchor segments should match before insert");

            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p12/scopeA/EMPTYSEG-2026-001.png", "image", 50, 600, "done", null, "{\"indexRoot\":\"C:/p12\"}",
                [new("image", "image", 1, null, null, Cosine(0.91))]));
            var allAfterEmpty = (await repo.ReadFileHeadersAsync()).ToDictionary(f => f.Id);
            var filterAfter = await repo.FilterVectorSegmentsAsync(allAfterEmpty, litPlan, CancellationToken.None);
            Require(filterAfter.AllowedSegmentIds.Count == 1 && filterAfter.AllowedFileIds.Count == 1,
                $"FilterVectorSegmentsAsync empty-excerpt cache must invalidate on new image insert, got segs={filterAfter.AllowedSegmentIds.Count}");
        });

        await Test("PERF-13 GetFilePreviewSnapshotAsync bounds segment read to target location or first 3 units", async () =>
        {
            string p13Db = Db("perf13-preview-snap");
            await using var repo = new SqliteIndexRepository(p13Db);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

            var bigSegs = new IndexSegment[200];
            for (int i = 0; i < 200; i++)
            {
                bigSegs[i] = new IndexSegment("page", "text", i + 1, i + 1, $"page {i + 1} preview body text", Cosine(0.5),
                    new SourceAnchor(new SourceLocation("pdf-page", Page: i + 1), "body", [new SearchField("page", (i + 1).ToString())]));
            }
            string bigPath = "C:/p13/big_200_pages.pdf";
            await repo.UpsertFileAsync(new IndexedFile(0, bigPath, "pdf", 50000, 123, "done", null, "{\"indexRoot\":\"C:/p13\"}", bigSegs));

            // 1. targetLocation == null returns at most 3 non-name segments with hydrated anchors & no vectors
            var snapNull = await repo.GetFilePreviewSnapshotAsync(bigPath, null);
            Require(snapNull is not null && snapNull.Segments.Count == 3 && snapNull.Segments.All(s => s.Kind != "name" && s.Vector is null && s.Source is not null),
                $"GetFilePreviewSnapshotAsync(null) must return 3 non-name anchored segments without vectors, got {snapNull?.Segments.Count}");

            // 2. targetLocation != null returns only matching-location segment(s)
            var snapPage150 = await repo.GetFilePreviewSnapshotAsync(bigPath, new SourceLocation("pdf-page", Page: 150));
            Require(snapPage150 is not null && snapPage150.Segments.Count == 1 && snapPage150.Segments[0].Source?.Location.Page == 150 && snapPage150.Segments[0].Excerpt == "page 150 preview body text",
                $"GetFilePreviewSnapshotAsync(page 150) must return exact segment, got {snapPage150?.Segments.Count}");

            // 3. absent targetLocation returns empty segment list so Security check rejects stale hit
            var snapAbsent = await repo.GetFilePreviewSnapshotAsync(bigPath, new SourceLocation("pdf-page", Page: 999));
            Require(snapAbsent is not null && snapAbsent.Segments.Count == 0,
                $"GetFilePreviewSnapshotAsync(absent) must return 0 segments, got {snapAbsent?.Segments.Count}");
        });

        await Test("PERF-14-MIGRATE-SCHEMA5-TO-SCHEMA6 lossless migration preserves vectors and enables writable Schema6", async () =>
        {
            string s5Path = Db("perf14-s5");
            string s6Path = Db("perf14-s6");
            byte[] vecBytes = VectorContract.QuantizeInt8(Cosine(0.95));

            // Construct a realistic Schema 5 index (user_version=5, fts + fts_seg, int8 vec BLOBs, anchors, index_tasks, usn_checkpoints)
            using (var s5 = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = s5Path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                s5.Open();
                using var cmd = s5.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE files(id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, size INTEGER NOT NULL, mtime REAL NOT NULL,
                        inode INTEGER NOT NULL, device INTEGER NOT NULL, state TEXT NOT NULL DEFAULT 'done', detail TEXT, info TEXT, indexed_at REAL);
                    CREATE TABLE segments(id INTEGER PRIMARY KEY, file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE, kind TEXT NOT NULL,
                        modality TEXT NOT NULL, loc REAL, loc_end REAL, excerpt TEXT, vec BLOB);
                    CREATE TABLE file_anchors(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, anchors_json TEXT NOT NULL);
                    CREATE VIRTUAL TABLE fts USING fts5(name, body, original UNINDEXED, content='', contentless_delete=1, tokenize="porter unicode61 remove_diacritics 2 categories 'L* N* Co M*'");
                    CREATE VIRTUAL TABLE fts_seg USING fts5(tokens, content='', contentless_delete=1, tokenize="unicode61 remove_diacritics 2");
                    CREATE TABLE index_tasks(path TEXT PRIMARY KEY, root TEXT NOT NULL, code INTEGER NOT NULL, kind TEXT NOT NULL, tombstone TEXT, state TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, due_utc TEXT NOT NULL, seen_utc TEXT NOT NULL, reason TEXT);
                    CREATE TABLE usn_checkpoints(volume_serial TEXT PRIMARY KEY, journal_id TEXT, next_usn TEXT, reconcile_utc TEXT);
                    INSERT INTO meta(key, value) VALUES('native_format', 'winsight-native-schema5-fp16-v1');
                    INSERT INTO meta(key, value) VALUES('profile_id', 'synthetic-profile-v1');
                    INSERT INTO meta(key, value) VALUES('vector_encoding', 'int8');
                    INSERT INTO meta(key, value) VALUES('vec_epoch', '42');
                    INSERT INTO meta(key, value) VALUES('lexicon_schema', '3');
                    INSERT INTO files(id, path, kind, size, mtime, inode, device, state, detail, info, indexed_at)
                        VALUES(1, 'C:/mig/医疗数智化架构.md', 'doc', 120, 100.0, 1, 1, 'done', NULL, '{"indexRoot":"C:/mig"}', 100.0);
                    INSERT INTO files(id, path, kind, size, mtime, inode, device, state, detail, info, indexed_at)
                        VALUES(2, 'C:/mig/photo.png', 'image', 400, 101.0, 2, 1, 'done', NULL, '{"indexRoot":"C:/mig"}', 101.0);
                    INSERT INTO file_anchors(file_id, anchors_json) VALUES(1, '{"2":{"Location":{"Type":"text"},"Channel":"body","Fields":[{"Name":"literal","Value":"MIG-2026-889"}]}}');
                    INSERT INTO index_tasks(path, root, code, kind, state, due_utc, seen_utc) VALUES('C:/mig/pending.txt', 'C:/mig', 0, 'Add', 'Pending', '2026-12-06T00:00:00Z', '2026-12-06T00:00:00Z');
                    INSERT INTO usn_checkpoints(volume_serial, journal_id, next_usn, reconcile_utc) VALUES('VOL-1', 'J-1', '12345', '2026-12-06T00:00:00Z');
                    INSERT INTO segments(id, file, kind, modality, loc, loc_end, excerpt, vec) VALUES(1, 1, 'name', 'none', NULL, NULL, NULL, NULL);
                    INSERT INTO segments(id, file, kind, modality, loc, loc_end, excerpt, vec) VALUES(2, 1, 'chunk', 'text', 1, NULL, '医疗数智化架构 MIG-2026-889 验证文本', $vec);
                    INSERT INTO segments(id, file, kind, modality, loc, loc_end, excerpt, vec) VALUES(3, 2, 'name', 'none', NULL, NULL, NULL, NULL);
                    INSERT INTO segments(id, file, kind, modality, loc, loc_end, excerpt, vec) VALUES(4, 2, 'image', 'image', 1, NULL, NULL, $vec);
                    INSERT INTO fts(rowid, name, body, original) VALUES(1, '医疗数智化架构.md', 'c: mig', NULL);
                    INSERT INTO fts(rowid, name, body, original) VALUES(2, '', '医疗数智化架构 mig-2026-889 验证文本', NULL);
                    INSERT INTO fts(rowid, name, body, original) VALUES(3, 'photo.png', 'c: mig', NULL);
                    INSERT INTO fts_seg(rowid, tokens) VALUES(1, '医疗 数智 化 架构 md c mig');
                    INSERT INTO fts_seg(rowid, tokens) VALUES(2, '医疗 数智 化 架构 mig 2026 889 验证 文本');
                    INSERT INTO fts_seg(rowid, tokens) VALUES(3, 'photo png c mig');
                    PRAGMA user_version = 5;
                    """;
                cmd.Parameters.AddWithValue("$vec", vecBytes);
                cmd.ExecuteNonQuery();
            }

            // Original Schema 5 opens read-only
            await using (var roRepo = new SqliteIndexRepository(s5Path, readOnly: false))
            {
                var st5 = await roRepo.GetStatusAsync();
                Require(st5.Detail is not null && st5.Detail.Contains("schema5", StringComparison.OrdinalIgnoreCase), $"Expected read-only Schema5 status, got: {st5.Detail}");
            }

            var migResult = await SqliteIndexRepository.MigrateSchema5ToSchema6Async(s5Path, s6Path);
            Require(migResult.FilesCount == 2 && migResult.SegmentsCount == 4 && migResult.SegmentsWithVecCount == 2,
                $"Unexpected migration counts: files={migResult.FilesCount} segs={migResult.SegmentsCount} vecs={migResult.SegmentsWithVecCount}");
            Require(migResult.VecByteLengthSum == vecBytes.Length * 2L && migResult.FileAnchorsCount == 1 && migResult.IndexTasksCount == 1 && migResult.UsnCheckpointsCount == 1,
                "Migration sidecar table or vector byte sum mismatch.");
            Require(migResult.FtsDocCount == 3 && migResult.IntegrityCheck == "ok", $"Unexpected FTS count ({migResult.FtsDocCount}) or integrity ({migResult.IntegrityCheck})");

            // Source remained untouched at user_version=5
            using (var ro5 = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = s5Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                ro5.Open();
                using var c = ro5.CreateCommand();
                c.CommandText = "PRAGMA user_version;";
                Require(Convert.ToInt64(c.ExecuteScalar()) == 5, "Source DB user_version must stay 5.");
            }

            // Migrated DB has Schema6 structure, intact int8 vectors, writable UpsertFileAsync, and working FTS6 keyword + Chinese segmented recall
            using (var ro6 = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = s6Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                ro6.Open();
                using var c = ro6.CreateCommand();
                c.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='fts_seg'";
                Require(Convert.ToInt64(c.ExecuteScalar()) == 0, "fts_seg must be removed in Schema 6.");
                c.CommandText = "SELECT vec FROM segments WHERE id=2";
                var storedVec = (byte[])c.ExecuteScalar()!;
                Require(storedVec.AsSpan().SequenceEqual(vecBytes), "Segment 2 int8 vector bytes changed during migration.");
            }

            await using var repo6 = new SqliteIndexRepository(s6Path, readOnly: false);
            var st6 = await repo6.GetStatusAsync();
            Require(st6.Detail is null, $"Expected writable Schema 6 DB without read-only warning, got: {st6.Detail}");

            var searchSvc6 = new SearchService(repo6, new FakeEmbedding());
            var kwLit = await searchSvc6.SearchAsync(new SearchRequest("MIG-2026-889", Limit: 10, Mode: SearchMode.Keyword));
            Require(kwLit.Hits.Count == 1 && kwLit.Hits[0].FileId == 1, $"Expected literal hit after migration, got {kwLit.Hits.Count}");
            var kwZh = await searchSvc6.SearchAsync(new SearchRequest("医疗数智化架构", Limit: 10, Mode: SearchMode.Keyword));
            Require(kwZh.Hits.Count == 1 && kwZh.Hits[0].FileId == 1, $"Expected Chinese segmented hit after migration, got {kwZh.Hits.Count}");

            using var snap6 = await repo6.ReadCompactSearchSnapshotAsync("MIG-2026-889", null, null, vectors: true, words: false, 10, CancellationToken.None);
            Require(snap6.Vectors is not null && snap6.Vectors.Count == 2, $"Expected 2 compact vectors from migrated DB, got {snap6.Vectors?.Count}");

            await repo6.UpsertFileAsync(new IndexedFile(0, "C:/mig/new_after_mig.txt", "doc", 32, 105, "done", null, "{\"indexRoot\":\"C:/mig\"}",
                [new("chunk", "text", 1, null, "post migration writable check", Cosine(0.8))]));
            var kwNew = await searchSvc6.SearchAsync(new SearchRequest("writable", Limit: 10, Mode: SearchMode.Keyword));
            Require(kwNew.Hits.Count == 1, "Migrated Schema 6 DB must support new writable upserts.");
        });

        await Test("PERF-15a streaming .vecbin v3 and v2 match legacy TrySaveVecBin with file_anchors and _sourceAnchorsV1", async () =>
        {
            foreach (bool useMrl in new[] { false, true })
            {
                string p15aDb = Db(useMrl ? "perf15a-v3" : "perf15a-v2");
                await using var repo = new SqliteIndexRepository(p15aDb);
                await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");
                if (useMrl)
                {
                    var embJson = """{"ProfileId":"synthetic-profile-v1","Dimension":768,"Runtime":"ort","Model":"onnx-community/embeddinggemma-2-ONNX","Revision":"rev1","RequestedProvider":"cpu","Validation":"ok","Capabilities":["text"]}""";
                    await repo.SetMetaAsync("embedding_info", embJson);
                }

                // Insert legacy _sourceAnchorsV1 row first (FileId = 1) so RRF rank-0 tiebreak puts it deterministically at index 0,
                // then inject multi-channel file_anchors (table, notes, body) so TryPatchAnchors covers both storage paths.
                long legacySegId = 0;
                await repo.UpsertFileAsync(new IndexedFile(0, "C:/p15a/legacy.docx", "doc", 200, 120, "done", null, "{\"indexRoot\":\"C:/p15a\"}",
                    [
                        new("chunk", "text", 9, 9, "legacy envelope anchor", Cosine(0.92), null),
                        new("chunk", "text", 199, null, "legacy body chunk", Cosine(0.95), null)
                    ]));
                using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p15aDb, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
                {
                    raw.Open();
                    using var qCmd = raw.CreateCommand();
                    qCmd.CommandText = "SELECT s.id, f.id FROM segments s JOIN files f ON f.id=s.file WHERE f.path='C:/p15a/legacy.docx' AND s.kind='chunk' AND s.loc=9";
                    using var r = qCmd.ExecuteReader();
                    Require(r.Read(), "Legacy segment not found.");
                    legacySegId = r.GetInt64(0);
                    long legacyFileId = r.GetInt64(1);
                    r.Close();
                    using var delCmd = raw.CreateCommand();
                    delCmd.CommandText = $"DELETE FROM file_anchors WHERE file_id={legacyFileId}; UPDATE files SET info='{{\"indexRoot\":\"C:/p15a\",\"_sourceAnchorsV1\":{{\"{legacySegId}\":{{\"Location\":{{\"Type\":\"slide\",\"Page\":9}},\"Channel\":\"notes\"}}}}}}' WHERE id={legacyFileId};";
                    delCmd.ExecuteNonQuery();
                }

                for (int i = 0; i < 12; i++)
                {
                    double sim = 0.25 + i * 0.05;
                    var segs = new IndexSegment[]
                    {
                        new("chunk", "text", i + 1, i + 1, $"anchored table section {i}", Cosine(sim),
                            new SourceAnchor(new SourceLocation("paragraph", Paragraph: i + 1), i % 2 == 0 ? "table" : "notes")),
                        new("chunk", "text", i + 100, null, $"body chunk {i}", Cosine(sim * 0.8), null)
                    };
                    await repo.UpsertFileAsync(new IndexedFile(0, $"C:/p15a/doc_{i:D2}.docx", "doc", 256, 100 + i, "done", null, "{\"indexRoot\":\"C:/p15a\"}", segs));
                }

                string vbPath = p15aDb + ".vecbin";
                var legacySlots = new Dictionary<long, (long FileId, ulong UnitHash, string Channel)>();
                List<string> legacyHitPaths;
                Require(await repo.RefreshVecBinAsync(forceStreaming: false), "RefreshVecBinAsync(forceStreaming: false) must create legacy .vecbin");
                await using (var roLegacy = new SqliteIndexRepository(p15aDb, readOnly: true))
                {
                    using var legacySnap = await roLegacy.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, 10, CancellationToken.None);
                    Require(legacySnap.Vectors is not null && legacySnap.Vectors.HasMmapBacking && legacySnap.Vectors.Count == 26,
                        "Fresh read-only repo did not mmap legacy .vecbin.");
                    var legacyVectors = legacySnap.Vectors!;
                    for (int idx = 0; idx < legacyVectors.Count; idx++)
                    {
                        var meta = legacyVectors.GetMeta(idx);
                        legacySlots[meta.SegmentId] = (meta.FileId, meta.UnitHash, legacyVectors.Channels[meta.ChannelId]);
                    }
                    legacyHitPaths = (await new SearchService(roLegacy, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 5, Mode: SearchMode.Semantic))).Hits.Select(h => h.Path).ToList();
                }

                Require(await repo.RefreshVecBinAsync(forceStreaming: true), "RefreshVecBinAsync must create streaming .vecbin");
                Require(CompactVectorIndex.TryInspectVecBinHeader(vbPath, out var hdr), "Header inspection failed for streaming .vecbin");
                int expectedVer = useMrl ? 3 : 2;
                int expectedDim = useMrl ? 256 : 768;
                Require(hdr.Version == expectedVer && hdr.StoredDimension == expectedDim && hdr.Count == 26,
                    $"Unexpected streaming .vecbin header: ver={hdr.Version}, dim={hdr.StoredDimension}, count={hdr.Count}");

                // Reopen fresh read-only repo so it loads via TryLoadVecBin from the streamed file and verify semantic top hit & channels.
                await using var roRepo = new SqliteIndexRepository(p15aDb, readOnly: true);
                using var snap = await roRepo.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, 10, CancellationToken.None);
                Require(snap.Vectors is not null && snap.Vectors.HasMmapBacking && snap.Vectors.Count == 26,
                    "Fresh read-only repo did not mmap streaming .vecbin.");
                var streamedVectors = snap.Vectors!;
                bool sawLegacyNotes = false;
                for (int idx = 0; idx < streamedVectors.Count; idx++)
                {
                    var meta = streamedVectors.GetMeta(idx);
                    var chName = streamedVectors.Channels[meta.ChannelId];
                    Require(legacySlots.TryGetValue(meta.SegmentId, out var legacySlot)
                        && legacySlot.FileId == meta.FileId
                        && legacySlot.UnitHash == meta.UnitHash
                        && string.Equals(legacySlot.Channel, chName, StringComparison.Ordinal),
                        $"Streamed metadata mismatch on segment {meta.SegmentId}: streamed=({meta.FileId},{meta.UnitHash},{chName}) legacy={legacySlot}");
                    if (meta.SegmentId == legacySegId)
                    {
                        Require(chName == "notes", $"Expected legacy _sourceAnchorsV1 channel 'notes', got '{chName}'");
                        sawLegacyNotes = true;
                    }
                }
                Require(sawLegacyNotes, "Legacy _sourceAnchorsV1 segment anchor was not patched into streamed .vecbin.");

                var hits = (await new SearchService(roRepo, new FakeEmbedding()).SearchAsync(new SearchRequest("topic", Limit: 5, Mode: SearchMode.Semantic))).Hits;
                Require(hits.Count > 0 && hits[0].Path == "C:/p15a/legacy.docx",
                    $"Expected top hit C:/p15a/legacy.docx from streamed .vecbin (mrl={useMrl}), got {hits.FirstOrDefault()?.Path}");
                Require(hits.Select(h => h.Path).SequenceEqual(legacyHitPaths),
                    $"Streamed search ranking diverged from legacy TrySaveVecBin (mrl={useMrl}).");
            }
        });

        await Test("PERF-15b zero-vector writes preserve vec_epoch and .vecbin validity while vector mutations advance vec_epoch", async () =>
        {
            string p15bDb = Db("perf15b-epoch");
            await using var repo = new SqliteIndexRepository(p15bDb);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

            await repo.UpsertFileAsync(File("C:/p15b/vec_keep.txt", "keep vector", Cosine(0.9)));
            await repo.UpsertFileAsync(File("C:/p15b/vec_delete_later.txt", "delete vector later", Cosine(0.8)));
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p15b/no_vec_delete.txt", "doc", 10, 1, "failed", "empty", null, []));
            Require(await repo.RefreshVecBinAsync(), "Initial RefreshVecBinAsync failed.");

            long ReadEpoch()
            {
                using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p15bDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(CAST(value AS INTEGER), 0) FROM meta WHERE key='vec_epoch'";
                return Convert.ToInt64(cmd.ExecuteScalar());
            }

            long epochBaseline = ReadEpoch();
            Require(CompactVectorIndex.TryInspectVecBinHeader(p15bDb + ".vecbin", out var baseHdr), "Inspect baseline .vecbin failed.");

            // 1. UpsertPendingFilesAsync (0-vector metadata only) -> vec_epoch MUST stay unchanged
            await repo.UpsertPendingFilesAsync([new IndexedFile(0, "C:/p15b/pending_only.txt", "doc", 12, 2, "pending", null, null, [])]);
            Require(ReadEpoch() == epochBaseline, "UpsertPendingFilesAsync must not advance vec_epoch.");

            // 2. Zero-vector failed file upsert -> vec_epoch MUST stay unchanged
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p15b/failed_only.txt", "doc", 12, 3, "failed", "parse error", null, []));
            Require(ReadEpoch() == epochBaseline, "Zero-vector UpsertFileAsync must not advance vec_epoch.");

            // 3. DeleteFileAsync on a file with 0 vectors -> vec_epoch MUST stay unchanged
            await repo.DeleteFileAsync("C:/p15b/no_vec_delete.txt");
            Require(ReadEpoch() == epochBaseline, "Deleting a zero-vector file must not advance vec_epoch.");

            // 4. SaveBackfilledVectorsAsync updating 0 rows (already embedded) -> vec_epoch MUST stay unchanged
            long existingSegId;
            long existingFileId;
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p15bDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT s.id, s.file FROM segments s JOIN files f ON f.id=s.file WHERE f.path='C:/p15b/vec_keep.txt' AND s.vec IS NOT NULL LIMIT 1";
                using var r = cmd.ExecuteReader();
                Require(r.Read(), "vec_keep segment missing.");
                existingSegId = r.GetInt64(0);
                existingFileId = r.GetInt64(1);
            }
            int zeroSaved = await repo.SaveBackfilledVectorsAsync([new SegmentVectorUpdate(existingSegId, existingFileId, Cosine(0.9))], CancellationToken.None);
            Require(zeroSaved == 0 && ReadEpoch() == epochBaseline, "0-row SaveBackfilledVectorsAsync must not advance vec_epoch.");

            // Verify fresh read-only repo STILL hits mmap .vecbin without rebuilding!
            await using (var roStillValid = new SqliteIndexRepository(p15bDb, readOnly: true))
            {
                using var snap = await roStillValid.ReadCompactSearchSnapshotAsync("", null, null, vectors: true, words: false, 10, CancellationToken.None);
                Require(snap.Vectors is not null && snap.Vectors.HasMmapBacking && snap.Vectors.Count == baseHdr.Count,
                    $"ReadOnly repo must still load .vecbin via mmap after zero-vector writes (vectorsNull={snap.Vectors is null}, hasMmap={snap.Vectors?.HasMmapBacking}, snapCount={snap.Vectors?.Count}, baseCount={baseHdr.Count}, baseFp={baseHdr.Fingerprint}, curEpoch={ReadEpoch()}, deltaExists={System.IO.File.Exists(p15bDb + ".vecbin.delta")}).");
            }

            // 5. Deleting a file that DOES hold vectors MUST advance vec_epoch by +1.
            await repo.DeleteFileAsync("C:/p15b/vec_delete_later.txt");
            Require(ReadEpoch() == epochBaseline + 1, $"Deleting a file with vectors must advance vec_epoch from {epochBaseline} to {epochBaseline + 1}.");
        });

        await Test("PERF-15c writer sets 64 MiB journal_size_limit and CheckpointWalAsync(truncate: true) shrinks WAL", async () =>
        {
            string p15cDb = Db("perf15c-wal");
            await using var repo = new SqliteIndexRepository(p15cDb);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

            var connField = typeof(SqliteIndexRepository).GetField("connection", BindingFlags.NonPublic | BindingFlags.Instance);
            var writerConn = connField?.GetValue(repo) as SqliteConnection;
            Require(writerConn is not null, "Writer connection must be initialized.");
            using (var pCmd = writerConn!.CreateCommand())
            {
                pCmd.CommandText = "PRAGMA journal_size_limit;";
                long limit = Convert.ToInt64(pCmd.ExecuteScalar());
                Require(limit == 67108864L, $"Expected 64 MiB journal_size_limit (67108864), got {limit}");
            }

            for (int i = 0; i < 40; i++)
                await repo.UpsertFileAsync(File($"C:/p15c/{i}.txt", "wal checkpoint verification text", Cosine(0.7)));

            await repo.CheckpointWalAsync(truncate: true, CancellationToken.None);
            string walPath = p15cDb + "-wal";
            long walLen = System.IO.File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
            Require(walLen == 0L, $"Expected truncated WAL length 0 bytes after CheckpointWalAsync(truncate: true), got {walLen}");
        });

        await Test("PERF-16 ix_segments_vec_empty_excerpt covering index and FindWords bounded Top-K literal/kind CTEs", async () =>
        {
            string p16Db = Db("perf16-io");
            await using var repo = new SqliteIndexRepository(p16Db);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p16/DRG2.0/diagram.png", "image", 512, 10, "done", null,
                "{\"indexRoot\":\"C:/p16\"}", [new("image", "image", 1, null, null, Cosine(0.95), new(new("image"), "page-visual"))]));
            for (int i = 0; i < 8; i++)
            {
                string excerpt = i < 4 ? $"report 2025 section {i}" : $"report 2024 archive {i}";
                await repo.UpsertFileAsync(File($"C:/p16/doc_{i}.txt", excerpt, Cosine(0.3 + i * 0.05)));
            }

            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = p16Db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                c.Open();
                using var idxCmd = c.CreateCommand();
                idxCmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_segments_vec_empty_excerpt'";
                Require(Convert.ToInt64(idxCmd.ExecuteScalar()) == 1, "ix_segments_vec_empty_excerpt must exist on Schema 6 DB.");

                using var planCmd = c.CreateCommand();
                planCmd.CommandText = "EXPLAIN QUERY PLAN SELECT id, file FROM segments INDEXED BY ix_segments_vec_empty_excerpt WHERE vec IS NOT NULL AND (excerpt IS NULL OR length(trim(excerpt)) = 0)";
                var planLines = new List<string>();
                using (var pr = planCmd.ExecuteReader())
                    while (pr.Read()) planLines.Add(pr.GetString(3));
                Require(planLines.Any(l => l.Contains("ix_segments_vec_empty_excerpt", StringComparison.Ordinal)),
                    "Empty-excerpt vector scan must use partial index ix_segments_vec_empty_excerpt: " + string.Join(" | ", planLines));
            }

            var strictHits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("DRG2.0", Limit: 5, Mode: SearchMode.Semantic))).Hits;
            Require(strictHits.Any(h => h.Path == "C:/p16/DRG2.0/diagram.png"),
                "StrictLiteral semantic search must still recover empty-excerpt segment via covering index.");

            var litHits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("2025 report", Limit: 10, Mode: SearchMode.Keyword, Kind: "doc"))).Hits;
            Require(litHits.Count == 4 && litHits.All(h => h.Path.EndsWith("0.txt") || h.Path.EndsWith("1.txt") || h.Path.EndsWith("2.txt") || h.Path.EndsWith("3.txt")),
                $"Expected exact 4 docs containing '2025 report', got {litHits.Count}: {string.Join(", ", litHits.Select(h => h.Path))}");

            var unfilteredHits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(new SearchRequest("2025 report", Limit: 10, Mode: SearchMode.Keyword))).Hits;
            Require(unfilteredHits.Count == 4, $"Expected exact 4 unfiltered hits for '2025 report', got {unfilteredHits.Count}");
        });

        await Test("PERF-17 hybrid semantic subchannel dedup, FTS name fallback, and MatchType semantics", async () =>
        {
            string p17Db = Db("perf17-ranking");
            await using var repo = new SqliteIndexRepository(p17Db);
            await repo.SetMetaAsync("profile_id", "synthetic-profile-v1");

            // Background calibration units so statistical significance gate works normally.
            for (int i = 0; i < 8; i++)
                await repo.UpsertFileAsync(File($"C:/p17/bg_{i}.txt", "unrelated quarterly memo", Cosine(0.05 + i * 0.01)));

            // PPTX slide with BOTH semantic:body and semantic:notes high cosine, but zero overlap with query terms.
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p17/overview.pptx", "doc", 1024, 10, "done", null, "{\"indexRoot\":\"C:/p17\"}",
            [
                new("name", "none", null, null, null, null),
                new("page", "text", 6, 6, "unrelated enterprise history slide body", Cosine(0.95), new(new("slide", Page: 6), "body")),
                new("page", "text", 6, 6, "unrelated speaker remarks note", Cosine(0.95), new(new("slide", Page: 6), "notes"))
            ]));

            // Target PDF matching all stemmed query terms in both filename (know->known) and body + semantic:body.
            await repo.UpsertFileAsync(new IndexedFile(0, "C:/p17/the-end-of-erp-as-we-know-it.pdf", "pdf", 2048, 20, "done", null, "{\"indexRoot\":\"C:/p17\"}",
            [
                new("name", "none", null, null, null, null),
                new("page", "text", 2, null, "The end of erp as we know it in modern architecture", Cosine(0.90), new(new("pdf-page", Page: 2), "body"))
            ]));

            var hits = (await new SearchService(repo, new FakeEmbedding()).SearchAsync(
                new SearchRequest("erp as we known", Limit: 10, Mode: SearchMode.Hybrid, MinScore: 0.25))).Hits;
            Require(hits.Count >= 2, $"Expected at least 2 hits, got {hits.Count}");
            Require(hits[0].Path == "C:/p17/the-end-of-erp-as-we-know-it.pdf",
                $"Target PDF must rank #1 over pure-semantic multi-subchannel PPTX, got {hits[0].Path} (score={hits[0].Score:F3})");
            Require(hits[0].MatchType == "hybrid" && (hits[0].Channels?.Contains("filename") == true) && (hits[0].Channels?.Contains("keyword") == true),
                $"Target PDF must fuse filename+keyword+semantic, got matchType={hits[0].MatchType}, channels=[{string.Join(",", hits[0].Channels ?? [])}]");

            var pptxHit = hits.Single(h => h.Path == "C:/p17/overview.pptx");
            Require(pptxHit.MatchType == "semantic",
                $"Pure semantic multi-subchannel slide without lexical match must report matchType='semantic', got '{pptxHit.MatchType}'");
            Require(hits[0].Score > pptxHit.Score * 1.5,
                $"Lexical+semantic PDF ({hits[0].Score:F3}) must strongly outscore pure-semantic PPTX ({pptxHit.Score:F3}).");
        });
    }

    private sealed class ScriptedUsnReader(
        string volumeSerial,
        WinSight.Infrastructure.Indexing.UsnJournalInfo journalInfo,
        Func<string, ulong, long, int, (bool Success, IReadOnlyList<WinSight.Infrastructure.Indexing.UsnChangeRecord> Records, long NextUsn, string? ErrorReason)> onRead,
        Func<ulong, string?> resolveByFrn) : WinSight.Infrastructure.Indexing.IUsnJournalReader
    {
        public bool IsNtfsVolume(string volumePath, out string serial) { serial = volumeSerial; return true; }
        public (bool Success, WinSight.Infrastructure.Indexing.UsnJournalInfo? Info, string? ErrorReason) QueryJournal(string volumePath) => (true, journalInfo, null);
        public (bool Success, IReadOnlyList<WinSight.Infrastructure.Indexing.UsnChangeRecord> Records, long NextUsn, string? ErrorReason) ReadIncrements(
            string volumePath, ulong journalId, long startUsn, int maxRecords = 5000) => onRead(volumePath, journalId, startUsn, maxRecords);
        public string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName) => resolveByFrn(fileReferenceNumber);
    }
}

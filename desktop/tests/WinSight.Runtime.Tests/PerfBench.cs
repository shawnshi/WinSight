using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Data.Sqlite;
using WinSight.Core;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;
using Ppt = DocumentFormat.OpenXml.Presentation;
using Xl = DocumentFormat.OpenXml.Spreadsheet;

internal static class PerfBench
{
    internal static async Task<int> RunAsync(string outputJsonPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputJsonPath))!);
        var benchRoot = Path.Combine(Path.GetTempPath(), "WinSight.PerfBench", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(benchRoot);
        Console.WriteLine($"PERF_BENCH_ROOT={benchRoot}");

        try
        {
            var report = new Dictionary<string, object?>
            {
                ["timestampUtc"] = DateTime.UtcNow.ToString("O"),
                ["machineCpuCount"] = Environment.ProcessorCount,
                ["bench1_indexing"] = await RunBench1Async(Path.Combine(benchRoot, "b1")),
                ["bench2_ingestion"] = await RunBench2Async(Path.Combine(benchRoot, "b2")),
                ["bench3_query_50k"] = await RunBench3Async(Path.Combine(benchRoot, "b3")),
                ["bench4_preview"] = await RunBench4Async(Path.Combine(benchRoot, "b4")),
                ["peakWorkingSetMiB"] = Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0), 2)
            };

            var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(outputJsonPath, json, new UTF8Encoding(false));
            Console.WriteLine(json);
            return 0;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(benchRoot, recursive: true); } catch { }
        }
    }

    private static async Task<object> RunBench1Async(string dir)
    {
        string docsDir = Path.Combine(dir, "docs");
        string codeDir = Path.Combine(dir, "code");
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(codeDir);

        byte[] dummyMedia = new byte[16 * 1024];
        new Random(42).NextBytes(dummyMedia);

        for (int i = 0; i < 300; i++)
        {
            string sub = Path.Combine(docsDir, $"dept_{i % 6}");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(Path.Combine(sub, $"doc_{i:D3}.md"),
                $"# 医院信息化标准评估报告 {i}\n" +
                $"标准条款与互联互通五乙评审要求：临床语义层（MSL）统一患者主索引、检验检查结果及合规审计证据链。\n" +
                $"Standard clinical telemetry checkpoint doc_{i:D3} token_marker_{i % 25}.\n" +
                new string('A', 600));
        }

        for (int i = 0; i < 150; i++)
        {
            string sub = Path.Combine(codeDir, $"mod_{i % 5}");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(Path.Combine(sub, $"Service_{i:D3}.cs"),
                $"namespace Demo.Mod{i % 5};\npublic sealed class Service_{i:D3} {{\n" +
                $"    public int Execute(int x) => x + {i};\n" +
                $"    public string Tag => \"INV-CODE-{i:D3}\";\n}}\n");
        }

        for (int i = 0; i < 150; i++)
        {
            string sub = Path.Combine(docsDir, $"office_{i % 5}");
            Directory.CreateDirectory(sub);
            int kind = i % 3;
            if (kind == 0)
            {
                string p = Path.Combine(sub, $"word_{i:D3}.docx");
                CreateValidDocx(p, $"临床决策支持架构设计文档 {i} word_marker_{i}", dummyMedia);
            }
            else if (kind == 1)
            {
                string p = Path.Combine(sub, $"sheet_{i:D3}.xlsx");
                CreateValidXlsx(p, $"DRG_Group_{i}", 1234.5 + i);
            }
            else
            {
                string p = Path.Combine(sub, $"deck_{i:D3}.pptx");
                CreateValidPptx(p, $"Slide Title {i}", $"医院数字化转型规划要点 slide_marker_{i}");
            }
        }

        // Benchmark (a) Cold lexical-first index of 600 mixed files (450 docs/office + 150 code)
        await using var repo = new SqliteIndexRepository(Path.Combine(dir, "b1-doc.sqlite"));
        await repo.InitializeAsync();
        await repo.SetMetaAsync("profile_id", "bench-profile");
        var indexer = new IndexingService(repo, new ContentExtractor(), null, null, null, null, allowDeferredStages: true, inlineEmbeddingCap: 0);

        var swCold = Stopwatch.StartNew();
        await indexer.IndexAsync(new IndexRequest([docsDir], DeferComplexParse: true));
        swCold.Stop();

        await using var codeRepo = new SqliteIndexRepository(Path.Combine(dir, "b1-code.sqlite"));
        await codeRepo.InitializeAsync();
        await codeRepo.SetMetaAsync("profile_id", "bench-profile");
        var codeIndexer = new IndexingService(codeRepo, new ContentExtractor(), null, null, null, null, allowDeferredStages: true, inlineEmbeddingCap: 0);
        var swCode = Stopwatch.StartNew();
        await codeIndexer.IndexAsync(new IndexRequest([codeDir], Code: true, DeferComplexParse: true));
        swCode.Stop();

        double coldTotalMs = swCold.Elapsed.TotalMilliseconds + swCode.Elapsed.TotalMilliseconds;

        // Benchmark (b) Fallback reconciliation on 450 unchanged docs
        await using var queue = new IncrementalIndexQueue(repo)
        {
            AuthorizedRoots = [docsDir]
        };
        await queue.InitializeAsync();
        var swReconcile = Stopwatch.StartNew();
        await queue.ReconcileRootsAsync([docsDir], code: false, force: true, requireStabilization: false);
        swReconcile.Stop();

        // Benchmark (c) 300-event watcher burst
        var watchFiles = Directory.EnumerateFiles(docsDir, "*.md", SearchOption.AllDirectories).Take(300).ToArray();
        var swBurst = Stopwatch.StartNew();
        foreach (var wf in watchFiles)
            await queue.EnqueueEventAsync(wf, docsDir, false, WatcherChangeTypes.Changed);
        swBurst.Stop();

        // Benchmark (d) NativeSegmenter throughput on 500 CJK+EN paragraphs
        var segSamples = Enumerable.Range(0, 500)
            .Select(i => SearchText.Normalize($"医疗信息化HIS与电子病历语义检索测试样本段落 {i} clinical telemetry pipeline benchmark"))
            .ToArray();
        _ = NativeSegmenter.SegmentForIndexJoined(segSamples[0]); // warmup
        var swSeg = Stopwatch.StartNew();
        foreach (var s in segSamples)
            _ = NativeSegmenter.SegmentForIndexJoined(s);
        swSeg.Stop();

        return new
        {
            filesTotal = 600,
            coldDoc450Ms = Math.Round(swCold.Elapsed.TotalMilliseconds, 2),
            coldCode150Ms = Math.Round(swCode.Elapsed.TotalMilliseconds, 2),
            coldTotal600Ms = Math.Round(coldTotalMs, 2),
            coldFilesPerSec = Math.Round(600.0 / (coldTotalMs / 1000.0), 1),
            reconcileUnchanged450Ms = Math.Round(swReconcile.Elapsed.TotalMilliseconds, 2),
            watcherBurst300Ms = Math.Round(swBurst.Elapsed.TotalMilliseconds, 2),
            segmenter500Ms = Math.Round(swSeg.Elapsed.TotalMilliseconds, 2)
        };
    }

    private static async Task<object> RunBench2Async(string dir)
    {
        Directory.CreateDirectory(dir);
        string dataDir = Path.Combine(dir, "data");
        string docsDir = Path.Combine(dir, "docs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(docsDir);

        await new JsonSettingsStore(Path.Combine(dataDir, "settings.json")).SaveAsync(new AppSettings
        {
            Folders = [docsDir],
            SetUp = true,
            BackgroundIndexingEnabled = false,
            ProcessorOnly = false
        });

        await using (var seed = new SqliteIndexRepository(Path.Combine(dataDir, "index", "index.sqlite")))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", "bench-profile");
            // 200 files * 10 segments = 2000 pending-vector segments with 30% repeated boilerplate + short adjacent cells
            for (int f = 0; f < 200; f++)
            {
                string path = FilePolicy.Normalize(Path.Combine(docsDir, $"f_{f:D3}.xlsx"));
                var segs = new List<IndexSegment>(10);
                for (int s = 0; s < 10; s++)
                {
                    string text = s < 3
                        ? $"医院合规标准化免责声明模板段落_{s}" // 30% boilerplate repeated across files
                        : (s < 6
                            ? $"cell_{s}" // short cells
                            : $"独特业务内容文件 {f} 第 {s} 节：医疗AI智能体与DRG医保控费分析");
                    segs.Add(new IndexSegment(s < 6 ? "cells" : "chunk", "none", s + 1, null, text, null));
                }
                await seed.UpsertFileAsync(new IndexedFile(0, path, "doc", 1024, 100 + f, "partial", FilePolicy.DeferredBackfillOnlyDetail, "{\"indexRoot\":\"" + docsDir.Replace("\\", "\\\\") + "\"}", segs));
            }
        }

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var countingEmb = new BenchCountingEmbeddings("bench-profile");
        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(dataDir, EnableBackgroundIndexing: false));
        typeof(DesktopBackend).GetField("embeddings", flags)!.SetValue(backend, countingEmb);

        var swBackfill = Stopwatch.StartNew();
        int processed = await backend.BackfillMissingEmbeddingsAsync(maxSegments: 0);
        swBackfill.Stop();

        double? tokenizer1000Ms = BenchmarkNativeTokenizer1000();

        return new
        {
            seededSegments = 2000,
            backfillProcessed = processed,
            embedItemsCalled = countingEmb.TotalItemsEmbedded,
            embedBatchesCalled = countingEmb.BatchCalls,
            backfillPipelineMs = Math.Round(swBackfill.Elapsed.TotalMilliseconds, 2),
            backfillSegsPerSec = Math.Round(2000.0 / (swBackfill.Elapsed.TotalMilliseconds / 1000.0), 1),
            tokenizer1000ChunksMs = tokenizer1000Ms is null ? (double?)null : Math.Round(tokenizer1000Ms.Value, 2)
        };
    }

    private static async Task<object> RunBench3Async(string dir)
    {
        Directory.CreateDirectory(dir);
        string rootA = Path.Combine(dir, "scopeA");
        string rootB = Path.Combine(dir, "scopeB");
        string dbPath = Path.Combine(dir, "q50k.sqlite");

        var gemmaInfo = new EmbeddingInfo("bench-gemma-profile", 768, "directml", "onnx-community/embeddinggemma-2-ONNX", "rev1", "gpu", "validated", ["text"]);
        var infoJson = JsonSerializer.Serialize(gemmaInfo, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string lexFp = "bench-lex-fp";
        var qEmb = new BenchDeterministicQueryEmbeddings("bench-gemma-profile");

        // Build 5,000 files * 10 segments = 50,000 vectors with MRL-256 v3 .vecbin
        await using (var seed = new SqliteIndexRepository(dbPath))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", gemmaInfo.ProfileId);
            await seed.SetMetaAsync("embedding_info", infoJson);
            await seed.SetMetaAsync("indexing_fingerprint", lexFp);
            await seed.SetMetaAsync("vector_encoding", "int8");

            var baseVec = new float[768];
            var batch = new List<IndexedFile>(250);
            for (int f = 0; f < 5000; f++)
            {
                bool inScopeA = f < 400; // 8% in scopeA
                string parent = inScopeA ? rootA : Path.Combine(rootB, $"sub_{f % 10}");
                string path = FilePolicy.Normalize(Path.Combine(parent, $"record_{f:D5}.md"));
                var segs = new List<IndexSegment>(10);
                for (int s = 0; s < 10; s++)
                {
                    Array.Clear(baseVec);
                    baseVec[(f + s) % 256] = 1.0f;
                    baseVec[(f * 3 + s) % 256] += 0.5f;
                    Normalize(baseVec);
                    string literalTag = f % 100 == 0 && s == 0 ? " INV-2026-0042 审计报告" : "";
                    segs.Add(new IndexSegment("chunk", "text", s + 1, null,
                        $"医疗信息系统临床检索记录 file={f} seg={s} department={(f % 12)}{literalTag}", (float[])baseVec.Clone()));
                }
                batch.Add(new IndexedFile(0, path, f % 5 == 0 ? "pdf" : "doc", 2048, 1000 + f, "done", null,
                    "{\"indexRoot\":\"" + (inScopeA ? rootA : rootB).Replace("\\", "\\\\") + "\"}", segs));
                if (batch.Count == 250)
                {
                    await seed.UpsertFilesBatchAsync(batch);
                    batch.Clear();
                }
            }
            if (batch.Count > 0) await seed.UpsertFilesBatchAsync(batch);
            await seed.RefreshVecBinAsync();
        }
        SqliteConnection.ClearAllPools();

        await using var roRepo = new SqliteIndexRepository(dbPath, readOnly: true);
        await roRepo.InitializeAsync();
        Func<string, bool> auth = p => p.StartsWith(rootA, StringComparison.OrdinalIgnoreCase) || p.StartsWith(rootB, StringComparison.OrdinalIgnoreCase);
        var svc = new SearchService(roRepo, qEmb, auth);

        // Cold first semantic query
        var swCold = Stopwatch.StartNew();
        var coldResp = await svc.SearchAsync(new SearchRequest("临床检索审计报告", Mode: SearchMode.Hybrid, Limit: 60));
        swCold.Stop();

        async Task<(double MedianMs, double P95Ms)> TimeQueriesAsync(Func<int, SearchRequest> reqFactory)
        {
            // Warmup 3
            for (int w = 0; w < 3; w++) _ = await svc.SearchAsync(reqFactory(w));
            var samples = new List<double>(20);
            for (int i = 0; i < 20; i++)
            {
                var sw = Stopwatch.StartNew();
                _ = await svc.SearchAsync(reqFactory(i));
                sw.Stop();
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            return (Math.Round(samples[samples.Count / 2], 2), Math.Round(samples[(int)(samples.Count * 0.95)], 2));
        }

        int hybridSeq = 0;
        int keywordSeq = 0;
        var hybrid = await TimeQueriesAsync(i => new SearchRequest($"临床检索记录 department {i % 12}", Mode: SearchMode.Hybrid, Limit: 60));
        var hybridUncachedUnique = await TimeQueriesAsync(_ => { int u = Interlocked.Increment(ref hybridSeq); return new SearchRequest($"临床检索记录 department {u % 12} file {100 + u * 17}", Mode: SearchMode.Hybrid, Limit: 60); });
        var semanticOnlyUnique = await TimeQueriesAsync(_ => { int u = Interlocked.Increment(ref hybridSeq); return new SearchRequest($"临床检索记录 department {u % 12} file {2000 + u * 17}", Mode: SearchMode.Semantic, Limit: 60); });
        var filtered = await TimeQueriesAsync(i => new SearchRequest($"临床检索记录 {i % 5}", Root: rootA, Mode: SearchMode.Hybrid, Limit: 60));
        var literal = await TimeQueriesAsync(i => new SearchRequest($"INV-2026-0042 审计报告", Mode: SearchMode.Hybrid, Limit: 60));
        var keyword = await TimeQueriesAsync(i => new SearchRequest($"临床检索记录 department {i % 12}", Mode: SearchMode.Keyword, Limit: 60));
        var keywordUncachedUnique = await TimeQueriesAsync(_ => { int u = Interlocked.Increment(ref keywordSeq); return new SearchRequest($"临床检索记录 department {u % 12} file {1000 + u * 17}", Mode: SearchMode.Keyword, Limit: 60); });

        return new
        {
            files = 5000,
            vectors = 50000,
            activeDotKernel = CompactVectorIndex.ActiveDotKernelName,
            avxVnniSupported = System.Runtime.Intrinsics.X86.AvxVnni.IsSupported,
            coldFirstHybridMs = Math.Round(swCold.Elapsed.TotalMilliseconds, 2),
            coldHits = coldResp.Hits.Count,
            hybridUnfiltered = new { medianMs = hybrid.MedianMs, p95Ms = hybrid.P95Ms },
            hybridUncachedUnique = new { medianMs = hybridUncachedUnique.MedianMs, p95Ms = hybridUncachedUnique.P95Ms },
            semanticOnlyUnique = new { medianMs = semanticOnlyUnique.MedianMs, p95Ms = semanticOnlyUnique.P95Ms },
            filtered8PctScope = new { medianMs = filtered.MedianMs, p95Ms = filtered.P95Ms },
            literalStrict = new { medianMs = literal.MedianMs, p95Ms = literal.P95Ms },
            keywordOnly = new { medianMs = keyword.MedianMs, p95Ms = keyword.P95Ms },
            keywordUncachedUnique = new { medianMs = keywordUncachedUnique.MedianMs, p95Ms = keywordUncachedUnique.P95Ms }
        };
    }

    private static async Task<object> RunBench4Async(string dir)
    {
        Directory.CreateDirectory(dir);
        string dataDir = Path.Combine(dir, "data");
        string docsDir = Path.Combine(dir, "docs");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(docsDir);

        string bigText = FilePolicy.Normalize(Path.Combine(docsDir, "large_10mb.log"));
        var sb = new StringBuilder(10 * 1024 * 1024);
        int lineIdx = 0;
        while (sb.Length < 10 * 1024 * 1024)
            sb.Append($"2026-12-06 INFO line={lineIdx++:D6} clinical telemetry payload marker\n");
        await File.WriteAllTextAsync(bigText, sb.ToString());

        string png1600 = Path.Combine(dir, "page_1600x1200.png");
        WriteValidRgbPng(png1600, 1600, 1200);

        string img4k = FilePolicy.Normalize(Path.Combine(docsDir, "photo_4k.png"));
        WriteValidRgbPng(img4k, 3840, 2160);

        string docxThumb = FilePolicy.Normalize(Path.Combine(docsDir, "thumb_doc.docx"));
        CreateValidDocxWithThumbnail(docxThumb, "包含缩略图的预览测试文档", img4k);

        string? inferenceExe = null;
        foreach (var cand in new[]
        {
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../inference/WinSight.InferenceHost/bin/Release/net11.0-windows10.0.26100.0/win-x64/WinSight.InferenceHost.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../desktop/src/WinSight.App/bin/Release/net11.0-windows10.0.26100.0/win-x64/inference/WinSight.InferenceHost.exe"))
        })
        {
            if (File.Exists(cand)) { inferenceExe = cand; break; }
        }

        await new JsonSettingsStore(Path.Combine(dataDir, "settings.json")).SaveAsync(new AppSettings
        {
            Folders = [docsDir],
            SetUp = true,
            BackgroundIndexingEnabled = false,
            InferenceExecutable = inferenceExe
        });

        await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(dataDir, EnableBackgroundIndexing: false));
        await using (var seed = new SqliteIndexRepository(Path.Combine(dataDir, "index", "index.sqlite")))
        {
            await seed.InitializeAsync();
            await seed.SetMetaAsync("profile_id", "bench-profile");
            var extractor = new ContentExtractor();
            var idx = new IndexingService(seed, extractor, null, null, null, null, allowDeferredStages: true, inlineEmbeddingCap: 0);
            await idx.IndexAsync(new IndexRequest([docsDir], DeferComplexParse: true, MaxFileBytes: 32L << 20));
        }

        // Benchmark PNG validation round-trip directly
        var swPng = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++)
        {
            await using var fs = new FileStream(png1600, FileMode.Open, FileAccess.Read, FileShare.Read);
            NativeMediaPng.ValidateDocumentPage(fs, 1600, 1200, 2600, CancellationToken.None);
        }
        swPng.Stop();

        var textHit = new SearchHit(1, bigText, "doc", 1.0, "keyword", "line", 1, 1, "chunk");
        var swTextCold = Stopwatch.StartNew();
        await using (var p1 = await backend.PreviewSourceAsync(textHit))
            swTextCold.Stop();

        var textTimes = new List<double>(5);
        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            await using var p = await backend.PreviewSourceAsync(textHit);
            sw.Stop();
            textTimes.Add(sw.Elapsed.TotalMilliseconds);
        }
        textTimes.Sort();

        double? imgColdMs = null, imgWarmMs = null;
        if (inferenceExe is not null)
        {
            var imgHit = new SearchHit(2, img4k, "image", 1.0, "keyword", "image", 1, 1, "name");
            var swImgCold = Stopwatch.StartNew();
            await using (var pImg1 = await backend.PreviewSourceAsync(imgHit))
                swImgCold.Stop();
            imgColdMs = Math.Round(swImgCold.Elapsed.TotalMilliseconds, 2);

            var imgWarmSamples = new List<double>(5);
            for (int i = 0; i < 5; i++)
            {
                var sw = Stopwatch.StartNew();
                await using var pImg = await backend.PreviewSourceAsync(imgHit);
                sw.Stop();
                imgWarmSamples.Add(sw.Elapsed.TotalMilliseconds);
            }
            imgWarmSamples.Sort();
            imgWarmMs = Math.Round(imgWarmSamples[imgWarmSamples.Count / 2], 2);
        }

        return new
        {
            inferenceExeFound = inferenceExe is not null,
            pngValidate1600AvgMs = Math.Round(swPng.Elapsed.TotalMilliseconds / 5.0, 2),
            text10MbColdMs = Math.Round(swTextCold.Elapsed.TotalMilliseconds, 2),
            text10MbRepeatMedianMs = Math.Round(textTimes[textTimes.Count / 2], 2),
            image4kDrawerColdMs = imgColdMs,
            image4kDrawerRepeatMedianMs = imgWarmMs
        };
    }

    private static double? BenchmarkNativeTokenizer1000()
    {
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../native/winsight-tokenizer/target/x86_64-pc-windows-msvc/release/winsight_tokenizer.dll"));
        var jsonPath = @"D:\projects\WinSight\.dev\native-migration\deploy-verify-20261204\app\models\IntelOpenVINO\ov_bundle\tokenizer.json";
        if (!File.Exists(dll) || !File.Exists(jsonPath)) return null;

        nint lib = NativeLibrary.Load(dll);
        try
        {
            var newFn = Marshal.GetDelegateForFunctionPointer<TokNewDelegate>(NativeLibrary.GetExport(lib, "ws_tokenizer_new"));
            var batchFn = Marshal.GetDelegateForFunctionPointer<TokBatchDelegate>(NativeLibrary.GetExport(lib, "ws_tokenizer_encode_batch"));
            var freeFn = Marshal.GetDelegateForFunctionPointer<TokFreeDelegate>(NativeLibrary.GetExport(lib, "ws_tokenizer_free"));
            var idsFreeFn = Marshal.GetDelegateForFunctionPointer<TokFreeSliceDelegate>(NativeLibrary.GetExport(lib, "ws_tokenizer_ids_free"));
            var cntFreeFn = Marshal.GetDelegateForFunctionPointer<TokFreeSliceDelegate>(NativeLibrary.GetExport(lib, "ws_tokenizer_counts_free"));
            var errFreeFn = Marshal.GetDelegateForFunctionPointer<TokFreeErrDelegate>(NativeLibrary.GetExport(lib, "ws_tokenizer_error_free"));

            byte[] tokJson = File.ReadAllBytes(jsonPath);
            int status = newFn(tokJson, (nuint)tokJson.Length, out nint handle, out nint err);
            if (err != 0) errFreeFn(err);
            if (status != 0 || handle == 0) return null;
            try
            {
                var texts = Enumerable.Range(0, 1000)
                    .Select(i => $"title: doc_{i:D4} | text: 医院数字化与AI智能体检索语义索引评估片段 {i} with multi-term telemetry payload")
                    .ToArray();
                int totalBytes = 0;
                var offsets = new nuint[texts.Length];
                var lengths = new nuint[texts.Length];
                for (int i = 0; i < texts.Length; i++)
                {
                    offsets[i] = (nuint)totalBytes;
                    int len = Encoding.UTF8.GetByteCount(texts[i]);
                    lengths[i] = (nuint)len;
                    totalBytes += len;
                }
                var flat = new byte[totalBytes];
                for (int i = 0; i < texts.Length; i++)
                    Encoding.UTF8.GetBytes(texts[i], flat.AsSpan((int)offsets[i], (int)lengths[i]));

                // Warmup
                if (batchFn(handle, flat, offsets, lengths, (nuint)texts.Length, 1, out nint wIds, out nuint wTot, out nint wCnt, out nint wErr) == 0)
                {
                    idsFreeFn(wIds, wTot);
                    cntFreeFn(wCnt, (nuint)texts.Length);
                }
                if (wErr != 0) errFreeFn(wErr);

                var sw = Stopwatch.StartNew();
                int rc = batchFn(handle, flat, offsets, lengths, (nuint)texts.Length, 1, out nint outIds, out nuint outTot, out nint outCnt, out nint outErr);
                sw.Stop();
                if (outErr != 0) errFreeFn(outErr);
                if (rc == 0)
                {
                    idsFreeFn(outIds, outTot);
                    cntFreeFn(outCnt, (nuint)texts.Length);
                    return sw.Elapsed.TotalMilliseconds;
                }
                return null;
            }
            finally { freeFn(handle); }
        }
        finally { NativeLibrary.Free(lib); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TokNewDelegate(byte[] json, nuint len, out nint handle, out nint error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TokBatchDelegate(nint handle, byte[] texts, nuint[] offsets, nuint[] lengths, nuint itemCount, byte special, out nint outIds, out nuint outTotalIds, out nint outTokenCounts, out nint error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TokFreeDelegate(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TokFreeSliceDelegate(nint ptr, nuint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TokFreeErrDelegate(nint err);

    private static void Normalize(float[] v)
    {
        double s = 0;
        for (int i = 0; i < v.Length; i++) s += (double)v[i] * v[i];
        float inv = (float)(1.0 / Math.Sqrt(s));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
    }

    private static void CreateValidDocx(string path, string text, byte[] dummyMedia)
    {
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text(text)))));
        }
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Update);
        var e = zip.CreateEntry("word/media/img.bin", CompressionLevel.NoCompression);
        using var ms = e.Open();
        ms.Write(dummyMedia);
    }

    private static void CreateValidDocxWithThumbnail(string path, string text, string thumbPngPath)
    {
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text(text)))));
            var thumb = doc.AddThumbnailPart("image/png");
            using var src = File.OpenRead(thumbPngPath);
            thumb.FeedData(src);
        }
    }

    private static void CreateValidXlsx(string path, string label, double val)
    {
        using var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var wbPart = doc.AddWorkbookPart();
        wbPart.Workbook = new Xl.Workbook();
        var wsPart = wbPart.AddNewPart<WorksheetPart>();
        wsPart.Worksheet = new Xl.Worksheet(new Xl.SheetData(
            new Xl.Row(
                new Xl.Cell { DataType = Xl.CellValues.String, CellValue = new Xl.CellValue(label) },
                new Xl.Cell { DataType = Xl.CellValues.Number, CellValue = new Xl.CellValue(val) })));
        var sheets = wbPart.Workbook.AppendChild(new Xl.Sheets());
        sheets.Append(new Xl.Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = 1, Name = "Sheet1" });
    }

    private static void CreateValidPptx(string path, string title, string body)
    {
        using var doc = PresentationDocument.Create(path, PresentationDocumentType.Presentation);
        var presPart = doc.AddPresentationPart();
        presPart.Presentation = new Ppt.Presentation();
        var slidePart = presPart.AddNewPart<SlidePart>();
        slidePart.Slide = new Ppt.Slide(new Ppt.CommonSlideData(new Ppt.ShapeTree(
            new Ppt.Shape(new Ppt.TextBody(new DocumentFormat.OpenXml.Drawing.Paragraph(new DocumentFormat.OpenXml.Drawing.Run(new DocumentFormat.OpenXml.Drawing.Text(title))))),
            new Ppt.Shape(new Ppt.TextBody(new DocumentFormat.OpenXml.Drawing.Paragraph(new DocumentFormat.OpenXml.Drawing.Run(new DocumentFormat.OpenXml.Drawing.Text(body))))))));
        var list = presPart.Presentation.AppendChild(new Ppt.SlideIdList());
        list.Append(new Ppt.SlideId { Id = 256U, RelationshipId = presPart.GetIdOfPart(slidePart) });
    }

    private static void WriteValidRgbPng(string path, int width, int height)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        static uint Crc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFF_FFFFu;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
            return crc ^ 0xFFFF_FFFFu;
        }
        static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
            Encoding.ASCII.GetBytes(type, buf.Slice(4, 4));
            s.Write(buf[..4]);
            var withType = new byte[4 + data.Length];
            Encoding.ASCII.GetBytes(type, withType.AsSpan(0, 4));
            data.CopyTo(withType.AsSpan(4));
            s.Write(withType);
            Span<byte> crcBuf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBuf, Crc32(withType));
            s.Write(crcBuf);
        }

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(fs, "IHDR", ihdr);

        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] row = new byte[1 + width * 3];
            for (int x = 0; x < width; x++)
            {
                row[1 + x * 3] = (byte)(x & 0xFF);
                row[2 + x * 3] = (byte)((x * 3) & 0xFF);
                row[3 + x * 3] = (byte)((x * 7) & 0xFF);
            }
            for (int y = 0; y < height; y++) zlib.Write(row);
        }
        WriteChunk(fs, "IDAT", idatMs.ToArray());
        WriteChunk(fs, "IEND", []);
    }

    private sealed class BenchCountingEmbeddings(string profile) : IEmbeddingService
    {
        public int BatchCalls;
        public int TotalItemsEmbedded;
        public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EmbeddingInfo(profile, 768, "bench", "bench-model", "r1", "cpu", "validated", ["text"]));
        public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref BatchCalls);
            Interlocked.Add(ref TotalItemsEmbedded, inputs.Count);
            var vec = new float[768];
            vec[0] = 1f;
            return Task.FromResult<IReadOnlyList<EmbeddingResult>>(inputs.Select(_ => new EmbeddingResult(vec)).ToArray());
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BenchDeterministicQueryEmbeddings(string profile) : IHostEmbeddingService
    {
        private readonly EmbeddingInfo info = new(profile, 768, "bench", "onnx-community/embeddinggemma-2-ONNX", "r1", "gpu", "validated", ["text"]);
        public bool TryGetVerifiedIdentity(out EmbeddingInfo verifiedInfo) { verifiedInfo = info; return true; }
        public Task<EmbeddingInfo> GetOrStartInfoAsync(bool interactive, CancellationToken cancellationToken = default) => Task.FromResult(info);
        public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(info);
        public Task<IReadOnlyList<EmbeddingResult>> EmbedInteractiveAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
        {
            var res = new EmbeddingResult[inputs.Count];
            for (int k = 0; k < inputs.Count; k++)
            {
                var v = new float[768];
                v[0] = 1f; v[1] = 0.5f;
                Normalize(v);
                res[k] = new EmbeddingResult(v);
            }
            return Task.FromResult<IReadOnlyList<EmbeddingResult>>(res);
        }
        public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default) =>
            EmbedInteractiveAsync(inputs, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

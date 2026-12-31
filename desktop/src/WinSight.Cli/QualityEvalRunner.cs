using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinSight.Core;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Search;

namespace WinSight.Cli;

internal sealed record QualityEvalOptions(
    string QrelsPath,
    string? DataDirectory,
    bool Synthetic,
    string? ApplicationDirectory,
    string? ModelDirectory,
    string Mode,
    int Limit,
    string? OutPath,
    string? ComparePath,
    double MaxDrop,
    double MinContractPass,
    double MinNdcg,
    double MinMrr);

internal sealed record QrelExpectedDoc(
    [property: JsonPropertyName("docId")] string DocId,
    [property: JsonPropertyName("rel")] int Rel = 1);

internal sealed record QrelSyntheticDoc(
    [property: JsonPropertyName("docId")] string DocId,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("isCode")] bool IsCode = false);

internal sealed record QrelEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("expectedIntent")] string? ExpectedIntent = null,
    [property: JsonPropertyName("requireRerankEligible")] bool? RequireRerankEligible = null,
    [property: JsonPropertyName("expectedSubwords")] string[]? ExpectedSubwords = null,
    [property: JsonPropertyName("expectedExactPhraseTokens")] string[]? ExpectedExactPhraseTokens = null,
    [property: JsonPropertyName("expectedPreservedSymbols")] string[]? ExpectedPreservedSymbols = null,
    [property: JsonPropertyName("minTopK")] int? MinTopK = null,
    [property: JsonPropertyName("suppressArchivePenalty")] bool? SuppressArchivePenalty = null,
    [property: JsonPropertyName("expectMediaQuery")] bool? ExpectMediaQuery = null,
    [property: JsonPropertyName("expectDisableFolding")] bool? ExpectDisableFolding = null,
    [property: JsonPropertyName("expectedFilterCount")] int? ExpectedFilterCount = null,
    [property: JsonPropertyName("expectZeroHits")] bool? ExpectZeroHits = null,
    [property: JsonPropertyName("expectedDocs")] QrelExpectedDoc[]? ExpectedDocs = null,
    [property: JsonPropertyName("syntheticDocs")] QrelSyntheticDoc[]? SyntheticDocs = null,
    [property: JsonPropertyName("expectHop2Triggered")] bool? ExpectHop2Triggered = null,
    [property: JsonPropertyName("notes")] string? Notes = null);

internal sealed record QualityContractFailure(
    string Id,
    string Category,
    string Query,
    string Reason);

internal sealed record QualityCategorySummary(
    string Category,
    int TotalQueries,
    int ContractChecks,
    int ContractPassed,
    int RetrievalQueries,
    double? MacroNdcgAt10,
    double? MacroMrrAt10,
    double? MacroRecallAt10,
    double? MacroPrecisionAt5);

internal sealed record QualityRetrievalSummary(
    string Source,
    string Mode,
    int GradedQueries,
    double MacroNdcgAt10,
    double MacroMrrAt10,
    double MacroRecallAt10,
    double MacroPrecisionAt5,
    int AbstentionQueries,
    double? AbstentionAccuracy,
    int EarlyStopChecks = 0,
    double? EarlyStopAccuracy = null);

internal sealed record QualityEvalReport(
    DateTimeOffset GeneratedAtUtc,
    string QrelsPath,
    int TotalEntries,
    int ContractChecks,
    int ContractPassed,
    double ContractPassRate,
    QualityRetrievalSummary? Retrieval,
    QualityCategorySummary[] Categories,
    QualityContractFailure[] ContractFailures,
    string[] Violations,
    bool Passed);

internal static class QualityEvalRunner
{
    private static readonly JsonSerializerOptions JsonReadOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    internal static async Task<(QualityEvalReport Report, int ExitCode)> RunAsync(
        QualityEvalOptions options,
        JsonSerializerOptions jsonOptions,
        CancellationToken ct)
    {
        if (!File.Exists(options.QrelsPath))
            throw new FileNotFoundException("Qrels JSONL file not found.", options.QrelsPath);

        var entries = LoadQrels(options.QrelsPath);
        if (entries.Count == 0)
            throw new InvalidDataException($"Qrels file is empty: {options.QrelsPath}");

        int contractChecks = 0;
        int contractPassed = 0;
        var contractFailures = new List<QualityContractFailure>();
        var catContractChecks = new Dictionary<string, int>(StringComparer.Ordinal);
        var catContractPassed = new Dictionary<string, int>(StringComparer.Ordinal);
        var catTotal = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            catTotal[entry.Category] = catTotal.GetValueOrDefault(entry.Category) + 1;
            var failures = EvaluateContract(entry, out int checks);
            contractChecks += checks;
            int passed = checks - failures.Count;
            contractPassed += passed;
            catContractChecks[entry.Category] = catContractChecks.GetValueOrDefault(entry.Category) + checks;
            catContractPassed[entry.Category] = catContractPassed.GetValueOrDefault(entry.Category) + passed;
            foreach (var reason in failures)
                contractFailures.Add(new QualityContractFailure(entry.Id, entry.Category, entry.Query, reason));
        }

        double contractPassRate = contractChecks == 0 ? 1.0 : Math.Round((double)contractPassed / contractChecks, 6);

        QualityRetrievalSummary? retrieval = null;
        var catNdcg = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var catMrr = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var catRecall = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var catPrec5 = new Dictionary<string, List<double>>(StringComparer.Ordinal);

        if (options.Synthetic)
        {
            retrieval = await RunSyntheticRetrievalAsync(entries, options, catNdcg, catMrr, catRecall, catPrec5, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            await using var backend = await DesktopBackend.CreateAsync(
                new DesktopOptions(
                    options.DataDirectory,
                    ApplicationDirectory: options.ApplicationDirectory,
                    EnableBackgroundIndexing: false,
                    ReadOnly: true,
                    ModelDirectory: options.ModelDirectory,
                    AllowRerankerWarmup: string.Equals(options.Mode, "hybrid", StringComparison.OrdinalIgnoreCase)),
                ct).ConfigureAwait(false);
            retrieval = await EvaluateRetrievalOnBackendAsync(backend, entries, options.Mode, options.Limit, "live:" + options.DataDirectory, catNdcg, catMrr, catRecall, catPrec5, ct).ConfigureAwait(false);
        }

        var categorySummaries = catTotal.Keys
            .OrderBy(k => k, StringComparer.Ordinal)
            .Select(cat =>
            {
                var ndcgList = catNdcg.GetValueOrDefault(cat);
                var mrrList = catMrr.GetValueOrDefault(cat);
                var recList = catRecall.GetValueOrDefault(cat);
                var p5List = catPrec5.GetValueOrDefault(cat);
                return new QualityCategorySummary(
                    Category: cat,
                    TotalQueries: catTotal[cat],
                    ContractChecks: catContractChecks.GetValueOrDefault(cat),
                    ContractPassed: catContractPassed.GetValueOrDefault(cat),
                    RetrievalQueries: ndcgList?.Count ?? 0,
                    MacroNdcgAt10: ndcgList is { Count: > 0 } ? Math.Round(ndcgList.Average(), 4) : null,
                    MacroMrrAt10: mrrList is { Count: > 0 } ? Math.Round(mrrList.Average(), 4) : null,
                    MacroRecallAt10: recList is { Count: > 0 } ? Math.Round(recList.Average(), 4) : null,
                    MacroPrecisionAt5: p5List is { Count: > 0 } ? Math.Round(p5List.Average(), 4) : null);
            })
            .ToArray();

        var violations = new List<string>();
        if (contractPassRate < options.MinContractPass)
            violations.Add($"contractPassRate {contractPassRate:F4} < minContractPass {options.MinContractPass:F4} ({contractFailures.Count} failure(s))");

        if (retrieval is not null && retrieval.GradedQueries > 0)
        {
            if (retrieval.MacroNdcgAt10 < options.MinNdcg)
                violations.Add($"macroNdcg@10 {retrieval.MacroNdcgAt10:F4} < minNdcg {options.MinNdcg:F4}");
            if (retrieval.MacroMrrAt10 < options.MinMrr)
                violations.Add($"macroMrr@10 {retrieval.MacroMrrAt10:F4} < minMrr {options.MinMrr:F4}");
        }

        if (!string.IsNullOrWhiteSpace(options.ComparePath))
        {
            var baseRaw = await File.ReadAllTextAsync(options.ComparePath, ct).ConfigureAwait(false);
            var baseline = JsonSerializer.Deserialize<QualityEvalReport>(baseRaw, JsonReadOpts)
                ?? throw new InvalidDataException($"Invalid baseline quality report: {options.ComparePath}");
            if (contractPassRate + options.MaxDrop < baseline.ContractPassRate)
                violations.Add($"contractPassRate regressed {baseline.ContractPassRate:F4} -> {contractPassRate:F4} (maxDrop={options.MaxDrop:F4})");
            if (retrieval is not null && baseline.Retrieval is not null && retrieval.GradedQueries > 0 && baseline.Retrieval.GradedQueries > 0)
            {
                if (retrieval.MacroNdcgAt10 + options.MaxDrop < baseline.Retrieval.MacroNdcgAt10)
                    violations.Add($"macroNdcg@10 regressed {baseline.Retrieval.MacroNdcgAt10:F4} -> {retrieval.MacroNdcgAt10:F4} (maxDrop={options.MaxDrop:F4})");
                if (retrieval.MacroMrrAt10 + options.MaxDrop < baseline.Retrieval.MacroMrrAt10)
                    violations.Add($"macroMrr@10 regressed {baseline.Retrieval.MacroMrrAt10:F4} -> {retrieval.MacroMrrAt10:F4} (maxDrop={options.MaxDrop:F4})");
            }
        }

        bool allPassed = violations.Count == 0;
        var report = new QualityEvalReport(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            QrelsPath: Path.GetFullPath(options.QrelsPath),
            TotalEntries: entries.Count,
            ContractChecks: contractChecks,
            ContractPassed: contractPassed,
            ContractPassRate: contractPassRate,
            Retrieval: retrieval,
            Categories: categorySummaries,
            ContractFailures: contractFailures.Take(50).ToArray(),
            Violations: violations.ToArray(),
            Passed: allPassed);

        if (!string.IsNullOrWhiteSpace(options.OutPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(options.OutPath));
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(options.OutPath, JsonSerializer.Serialize(report, jsonOptions), new UTF8Encoding(false), ct).ConfigureAwait(false);
        }

        Console.Error.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "[eval-quality] entries={0} contract={1}/{2} ({3:P2}) passed={4}",
            entries.Count, contractPassed, contractChecks, contractPassRate, allPassed));
        if (retrieval is not null)
        {
            Console.Error.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "[eval-quality] retrieval={0} mode={1} graded={2} nDCG@10={3:F4} MRR@10={4:F4} Recall@10={5:F4} P@5={6:F4} abstention={7}",
                retrieval.Source, retrieval.Mode, retrieval.GradedQueries,
                retrieval.MacroNdcgAt10, retrieval.MacroMrrAt10, retrieval.MacroRecallAt10, retrieval.MacroPrecisionAt5,
                retrieval.AbstentionAccuracy is { } aa ? $"{aa:P1} ({retrieval.AbstentionQueries})" : "n/a"));
        }
        foreach (var v in violations)
            Console.Error.WriteLine($"[eval-quality] VIOLATION: {v}");

        return (report, allPassed ? 0 : 5);
    }

    private static List<QrelEntry> LoadQrels(string path)
    {
        var entries = new List<QrelEntry>();
        int lineNo = 0;
        foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            lineNo++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var entry = JsonSerializer.Deserialize<QrelEntry>(line, JsonReadOpts)
                ?? throw new InvalidDataException($"Invalid JSONL record at line {lineNo} of {path}.");
            if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Category) || string.IsNullOrWhiteSpace(entry.Query))
                throw new InvalidDataException($"Missing required id/category/query at line {lineNo} of {path}.");
            entries.Add(entry);
        }
        return entries;
    }

    private static List<string> EvaluateContract(QrelEntry entry, out int checks)
    {
        checks = 0;
        var failures = new List<string>();
        bool isCode = entry.Query.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase);
        string rawInput = isCode ? entry.Query.TrimStart()[5..].Trim() : entry.Query.Trim();

        DocumentSearchQuery? parsed = null;
        try
        {
            parsed = new DocumentSearchQuery(rawInput, null);
        }
        catch (Exception ex)
        {
            checks++;
            failures.Add($"DocumentSearchQuery threw: {ex.Message}");
            return failures;
        }

        string text = parsed.Text;
        var (latin, cjk) = text.Length == 0 ? (Array.Empty<string>(), Array.Empty<string>()) : SearchText.LexicalTerms(text);
        var lexicalTokens = latin.Concat(cjk).ToArray();
        var intent = QueryIntentClassifier.Classify(text, parsed.Filters, lexicalTokens);

        if (entry.ExpectedIntent is { Length: > 0 } expIntent)
        {
            checks++;
            if (!string.Equals(intent.Intent.ToString(), expIntent, StringComparison.OrdinalIgnoreCase))
                failures.Add($"intent expected '{expIntent}', got '{intent.Intent}'");
        }

        if (entry.RequireRerankEligible is { } reqRerank)
        {
            checks++;
            bool rerankEligible = intent.Intent is not (QueryIntentKind.PathOrFilename or QueryIntentKind.IdentifierCode);
            if (rerankEligible != reqRerank)
                failures.Add($"rerankEligible expected {reqRerank}, got {rerankEligible} (intent={intent.Intent})");
        }

        if (entry.ExpectedSubwords is { Length: > 0 } expSubwords)
        {
            checks++;
            var actual = SearchText.SplitIdentifierSubwords(text);
            var actualSet = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);
            var missing = expSubwords.Where(w => !actualSet.Contains(w)).ToArray();
            if (missing.Length > 0)
                failures.Add($"missing identifier subwords: [{string.Join(", ", missing)}], actual=[{string.Join(", ", actual)}]");
        }

        if (entry.ExpectedExactPhraseTokens is { Length: > 0 } expPhrase)
        {
            checks++;
            var actual = SearchText.Identifier(text) ?? [];
            if (!actual.SequenceEqual(expPhrase, StringComparer.OrdinalIgnoreCase))
                failures.Add($"exact phrase tokens expected [{string.Join(",", expPhrase)}], got [{string.Join(",", actual)}]");
        }

        if (entry.ExpectedPreservedSymbols is { Length: > 0 } expSyms)
        {
            checks++;
            var actual = SearchText.ExtractPreservedSymbols(text);
            var missing = expSyms.Where(sym => !actual.Any(a => a.Equals(sym, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (missing.Length > 0)
                failures.Add($"missing preserved symbols: [{string.Join(", ", missing)}], actual=[{string.Join(", ", actual)}]");
        }

        if (entry.SuppressArchivePenalty is { } expSuppress)
        {
            checks++;
            bool actual = Stage2Rescorer.ShouldSuppressArchivePenalty(text);
            if (actual != expSuppress)
                failures.Add($"suppressArchivePenalty expected {expSuppress}, got {actual}");
        }

        if (entry.ExpectMediaQuery is { } expMedia)
        {
            checks++;
            bool actual = SearchService.IsMediaQuery(text, null);
            if (actual != expMedia)
                failures.Add($"isMediaQuery expected {expMedia}, got {actual}");
        }

        if (entry.ExpectDisableFolding is { } expDisableFold)
        {
            checks++;
            bool actual = DocumentVersionGrouper.ShouldDisableFolding(text, parsed.Filters);
            if (actual != expDisableFold)
                failures.Add($"disableFolding expected {expDisableFold}, got {actual}");
        }

        if (entry.ExpectedFilterCount is { } expFilterCount)
        {
            checks++;
            if (parsed.Filters.Count < expFilterCount)
                failures.Add($"filterCount expected >= {expFilterCount}, got {parsed.Filters.Count}");
        }

        return failures;
    }

    private static async Task<QualityRetrievalSummary> RunSyntheticRetrievalAsync(
        List<QrelEntry> entries,
        QualityEvalOptions options,
        Dictionary<string, List<double>> catNdcg,
        Dictionary<string, List<double>> catMrr,
        Dictionary<string, List<double>> catRecall,
        Dictionary<string, List<double>> catPrec5,
        CancellationToken ct)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "winsight-eval-quality-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(tempRoot, "data");
        var docsDir = Path.Combine(tempRoot, "docs");
        var codeDir = Path.Combine(tempRoot, "code");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(codeDir);

        try
        {
            // Materialize unique synthetic documents covering every expectedDocs reference plus verbatim multi-hop fixtures.
            var docBodies = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            var verbatimDocs = new Dictionary<string, (string Content, bool IsCode)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry.SyntheticDocs is { Length: > 0 })
                {
                    foreach (var sd in entry.SyntheticDocs)
                    {
                        bool isCodeSd = sd.IsCode
                            || sd.DocId.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            || sd.DocId.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
                            || sd.DocId.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                            || sd.DocId.EndsWith(".rs", StringComparison.OrdinalIgnoreCase);
                        verbatimDocs[sd.DocId] = (sd.Content, isCodeSd);
                    }
                    continue;
                }
                if (entry.ExpectedDocs is not { Length: > 0 }) continue;
                bool isCode = entry.Query.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase);
                string cleanQ = isCode ? entry.Query.TrimStart()[5..].Trim() : entry.Query.Trim();
                foreach (var ed in entry.ExpectedDocs)
                {
                    if (!docBodies.TryGetValue(ed.DocId, out var sb))
                        docBodies[ed.DocId] = sb = new StringBuilder();
                    // Higher relevance repeats the query terms naturally so lexical scoring orders rel=3 > rel=2 > rel=1.
                    int reps = Math.Clamp(ed.Rel, 1, 3);
                    for (int r = 0; r < reps; r++)
                        sb.AppendLine(cleanQ);
                }
            }

            foreach (var (docId, (content, isCodeFile)) in verbatimDocs)
            {
                string safeRel = docId.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                string fullPath = Path.Combine(isCodeFile ? codeDir : docsDir, safeRel);
                var parent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(fullPath, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            }

            foreach (var (docId, sb) in docBodies)
            {
                if (verbatimDocs.ContainsKey(docId)) continue;
                string safeRel = docId.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                bool isCodeFile = safeRel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || safeRel.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
                    || safeRel.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
                string fullPath = Path.Combine(isCodeFile ? codeDir : docsDir, safeRel);
                var parent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                string content = isCodeFile
                    ? $"// Synthetic fixture: {docId}\npublic class Fixture_{Math.Abs(docId.GetHashCode())}\n{{\n    /*\n{sb}    */\n}}\n"
                    : $"# Synthetic Fixture: {docId}\n\n{sb}\n";
                await File.WriteAllTextAsync(fullPath, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            }

            // Add distractors that should never trigger abstention queries.
            for (int d = 1; d <= 5; d++)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(docsDir, $"distractor_{d}.md"),
                    $"# Distractor Document {d}\n\nGeneral office meeting notes about quarterly catering logistics and parking permits.\n",
                    new UTF8Encoding(false), ct).ConfigureAwait(false);
            }

            await using (var indexer = await DesktopBackend.CreateAsync(new DesktopOptions(dataDir, EnableBackgroundIndexing: false, ReadOnly: false), ct).ConfigureAwait(false))
            {
                var settings = await indexer.LoadSettingsAsync(ct).ConfigureAwait(false);
                settings.Folders = [docsDir];
                settings.CodeFolders = [codeDir];
                settings.SetUp = true;
                await indexer.SaveSettingsAsync(settings, ct).ConfigureAwait(false);
                await indexer.IndexAsync(new IndexRequest([docsDir], Code: false, Force: true), cancellationToken: ct).ConfigureAwait(false);
                await indexer.IndexAsync(new IndexRequest([codeDir], Code: true, Force: true), cancellationToken: ct).ConfigureAwait(false);
            }

            await using var reader = await DesktopBackend.CreateAsync(new DesktopOptions(dataDir, EnableBackgroundIndexing: false, ReadOnly: true), ct).ConfigureAwait(false);
            return await EvaluateRetrievalOnBackendAsync(reader, entries, options.Mode, options.Limit, "synthetic", catNdcg, catMrr, catRecall, catPrec5, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static async Task<QualityRetrievalSummary> EvaluateRetrievalOnBackendAsync(
        DesktopBackend backend,
        List<QrelEntry> entries,
        string modeStr,
        int limit,
        string sourceLabel,
        Dictionary<string, List<double>> catNdcg,
        Dictionary<string, List<double>> catMrr,
        Dictionary<string, List<double>> catRecall,
        Dictionary<string, List<double>> catPrec5,
        CancellationToken ct)
    {
        bool isMultiHopMode = string.Equals(modeStr, "deep-multihop", StringComparison.OrdinalIgnoreCase);
        bool useLiveHybrid = !sourceLabel.StartsWith("synthetic", StringComparison.OrdinalIgnoreCase)
            && string.Equals(modeStr, "hybrid", StringComparison.OrdinalIgnoreCase);
        var mode = string.Equals(modeStr, "hybrid", StringComparison.OrdinalIgnoreCase) ? SearchMode.Hybrid : SearchMode.Keyword;
        var allNdcg = new List<double>();
        var allMrr = new List<double>();
        var allRecall = new List<double>();
        var allPrec5 = new List<double>();
        int abstentionTotal = 0;
        int abstentionCorrect = 0;
        int earlyStopTotal = 0;
        int earlyStopCorrect = 0;

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            bool hasGraded = entry.ExpectedDocs is { Length: > 0 };
            bool checkZero = entry.ExpectZeroHits == true;
            bool checkHop2 = isMultiHopMode && entry.ExpectHop2Triggered.HasValue;
            if (!hasGraded && !checkZero && !checkHop2) continue;

            IReadOnlyList<SearchHit> hits;
            bool? hop2Triggered = null;
            if (isMultiHopMode)
            {
                var mhMode = sourceLabel.StartsWith("synthetic", StringComparison.OrdinalIgnoreCase) ? SearchMode.Keyword : SearchMode.Hybrid;
                var mhResp = await backend.SearchMultiHopAsync(
                    new MultiHopSearchRequest(entry.Query, Limit: limit, Mode: mhMode, IncludeCodeFederation: true),
                    ct).ConfigureAwait(false);
                hits = mhResp.Hits;
                hop2Triggered = mhResp.Hop2Triggered;
            }
            else
            {
                var resp = await backend.SearchAsync(new SearchRequest(entry.Query, Limit: limit, Mode: useLiveHybrid ? SearchMode.Hybrid : mode, SkipReranker: true), ct).ConfigureAwait(false);
                hits = resp.Hits;
            }

            if (checkHop2 && entry.ExpectHop2Triggered is { } expectedHop2)
            {
                earlyStopTotal++;
                if (hop2Triggered == expectedHop2) earlyStopCorrect++;
            }

            if (checkZero)
            {
                abstentionTotal++;
                if (hits.Count == 0) abstentionCorrect++;
                continue;
            }
            if (!hasGraded) continue;

            var relMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var ed in entry.ExpectedDocs!)
                relMap[Path.GetFileName(ed.DocId)] = Math.Max(relMap.GetValueOrDefault(Path.GetFileName(ed.DocId)), Math.Clamp(ed.Rel, 1, 3));

            var retrievedNames = hits
                .Select(h => Path.GetFileName(h.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            double ndcg = ComputeGradedNdcgAtK(relMap, retrievedNames, 10);
            double mrr = ComputeMrrAtK(relMap, retrievedNames, 10);
            double recall = ComputeRecallAtK(relMap, retrievedNames, 10);
            double prec5 = ComputePrecisionAtK(relMap, retrievedNames, 5);

            allNdcg.Add(ndcg);
            allMrr.Add(mrr);
            allRecall.Add(recall);
            allPrec5.Add(prec5);

            GetOrCreate(catNdcg, entry.Category).Add(ndcg);
            GetOrCreate(catMrr, entry.Category).Add(mrr);
            GetOrCreate(catRecall, entry.Category).Add(recall);
            GetOrCreate(catPrec5, entry.Category).Add(prec5);
        }

        return new QualityRetrievalSummary(
            Source: sourceLabel,
            Mode: modeStr,
            GradedQueries: allNdcg.Count,
            MacroNdcgAt10: allNdcg.Count > 0 ? Math.Round(allNdcg.Average(), 4) : 0,
            MacroMrrAt10: allMrr.Count > 0 ? Math.Round(allMrr.Average(), 4) : 0,
            MacroRecallAt10: allRecall.Count > 0 ? Math.Round(allRecall.Average(), 4) : 0,
            MacroPrecisionAt5: allPrec5.Count > 0 ? Math.Round(allPrec5.Average(), 4) : 0,
            AbstentionQueries: abstentionTotal,
            AbstentionAccuracy: abstentionTotal > 0 ? Math.Round((double)abstentionCorrect / abstentionTotal, 4) : null,
            EarlyStopChecks: earlyStopTotal,
            EarlyStopAccuracy: earlyStopTotal > 0 ? Math.Round((double)earlyStopCorrect / earlyStopTotal, 4) : null);
    }

    private static List<double> GetOrCreate(Dictionary<string, List<double>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        return list;
    }

    private static double ComputeGradedNdcgAtK(Dictionary<string, int> relMap, string[] retrieved, int k)
    {
        if (relMap.Count == 0) return 1.0;
        double dcg = 0.0;
        int lim = Math.Min(k, retrieved.Length);
        for (int i = 0; i < lim; i++)
        {
            if (relMap.TryGetValue(retrieved[i], out int rel) && rel > 0)
                dcg += (Math.Pow(2, rel) - 1.0) / Math.Log2(i + 2.0);
        }
        var idealRels = relMap.Values.OrderByDescending(v => v).Take(k).ToArray();
        double idcg = 0.0;
        for (int i = 0; i < idealRels.Length; i++)
            idcg += (Math.Pow(2, idealRels[i]) - 1.0) / Math.Log2(i + 2.0);
        return idcg <= 0.0 ? 0.0 : dcg / idcg;
    }

    private static double ComputeMrrAtK(Dictionary<string, int> relMap, string[] retrieved, int k)
    {
        int lim = Math.Min(k, retrieved.Length);
        for (int i = 0; i < lim; i++)
        {
            if (relMap.TryGetValue(retrieved[i], out int rel) && rel > 0)
                return 1.0 / (i + 1.0);
        }
        return 0.0;
    }

    private static double ComputeRecallAtK(Dictionary<string, int> relMap, string[] retrieved, int k)
    {
        if (relMap.Count == 0) return 1.0;
        int hit = 0;
        int lim = Math.Min(k, retrieved.Length);
        for (int i = 0; i < lim; i++)
        {
            if (relMap.TryGetValue(retrieved[i], out int rel) && rel > 0)
                hit++;
        }
        return (double)hit / relMap.Count;
    }

    private static double ComputePrecisionAtK(Dictionary<string, int> relMap, string[] retrieved, int k)
    {
        if (k <= 0) return 0.0;
        int lim = Math.Min(k, retrieved.Length);
        if (lim == 0) return 0.0;
        int hit = 0;
        for (int i = 0; i < lim; i++)
        {
            if (relMap.TryGetValue(retrieved[i], out int rel) && rel > 0)
                hit++;
        }
        return (double)hit / Math.Min(k, relMap.Count);
    }
}

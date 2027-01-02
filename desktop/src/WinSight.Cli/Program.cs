using System.Text.Json;
using System.Text.Json.Serialization;
using WinSight.Cli;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Infrastructure.Runtime;
using WinSight.Infrastructure.Storage;

var json = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
    Converters = { new JsonStringEnumConverter() }
};
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (args.Length == 0 || args[0] is "help" or "--help")
    {
        Console.WriteLine("WinSight native migration preview (not a drop-in legacy CLI replacement).\n"
            + "Commands: configure, status, search, index, model-info, backfill, retry-failed, maintain, perf-gate, eval-ranking, eval-quality, diagnostics, migrate-schema6\n"
            + "All require --data-dir ABSOLUTE_PATH (except migrate-schema6: --source PATH --target PATH; eval-quality allows --synthetic or contract-only without --data-dir). configure: --root PATH [--root PATH] [--code-root PATH]\n"
            + "[--host EXE --models DIR --manifest JSON --battery-npu-quiet true|false]. search: --query TEXT [--mode keyword|hybrid|semantic|deep-multihop]\n"
            + "[--root PATH --kind KIND --limit N]. index: --root PATH [--code] [--force].\n"
            + "perf-gate: [--app-dir DIR] [--mode hybrid|keyword] [--iterations N] [--preview-samples N] [--out FILE.json] [--queries-file FILE.json] [--thresholds-file FILE.json] [--strict] [--extended].\n"
            + "eval-ranking: [--app-dir DIR] [--models DIR] [--mode hybrid|keyword] [--out FILE.json] [--compare BASELINE.json] [--max-drop 0.01] [--queries-file FILE.json].\n"
            + "eval-quality: --qrels FILE.jsonl [--data-dir DIR | --synthetic] [--app-dir DIR] [--models DIR] [--mode keyword|hybrid|deep-multihop] [--limit N] [--out FILE.json] [--compare BASELINE.json] [--max-drop 0.01] [--min-contract-pass 1.0] [--min-ndcg 0.75] [--min-mrr 0.75].\n"
            + "backfill: [--limit N] generates missing embeddings for indexed segments.\n"
            + "diagnostics: [--out FILE.zip] writes a redacted support bundle (logs, settings, file listing; no documents).\n"
            + "Only explicit index/model-info/backfill/semantic/hybrid requests start the inference host; no personal roots are inferred.");
        return 0;
    }
    var command = args[0];
    var options = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    for (var i = 1; i < args.Length; i++)
    {
        var key = args[i];
        if (!key.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Unexpected argument {key}.");
        var value = key is "--code" or "--force" or "--sq4" or "--no-vacuum" or "--strict" or "--extended" or "--synthetic" or "--lexbin-only" ? "true"
            : ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {key}.");
        if (!options.TryGetValue(key, out var values)) options[key] = values = [];
        values.Add(value);
    }
    var allowed = command switch
    {
        "configure" => new[] { "--data-dir", "--root", "--code-root", "--host", "--models", "--manifest", "--battery-npu-quiet" },
        "search" => ["--data-dir", "--query", "--mode", "--root", "--kind", "--limit"],
        "index" => ["--data-dir", "--root", "--code", "--force"],
        "status" or "model-info" => ["--data-dir"],
        "maintain" => ["--data-dir", "--sq4", "--no-vacuum", "--lexbin-out", "--lexbin-min-df", "--lexbin-only"],
        "perf-gate" => ["--data-dir", "--app-dir", "--models", "--mode", "--iterations", "--preview-samples", "--out", "--queries-file", "--thresholds-file", "--strict", "--extended"],
        "eval-ranking" => ["--data-dir", "--app-dir", "--models", "--mode", "--out", "--compare", "--max-drop", "--queries-file"],
        "eval-quality" => ["--qrels", "--data-dir", "--synthetic", "--app-dir", "--models", "--mode", "--limit", "--out", "--compare", "--max-drop", "--min-contract-pass", "--min-ndcg", "--min-mrr"],
        "backfill" => ["--data-dir", "--limit"],
        "retry-failed" => ["--data-dir", "--app-dir"],
        "diagnostics" => ["--data-dir", "--out"],
        "migrate-schema6" => ["--source", "--target"],
        _ => throw new ArgumentException($"Unknown command {command}.")
    };
    foreach (var key in options.Keys)
        if (!allowed.Contains(key)) throw new ArgumentException($"Unsupported option {key} for {command}.");
    if (command == "migrate-schema6")
    {
        var sourcePath = ValidateCliPath(One("--source") ?? throw new ArgumentException("--source is required."), "--source");
        var targetPath = ValidateCliPath(One("--target") ?? throw new ArgumentException("--target is required."), "--target");
        var migrated = await SqliteIndexRepository.MigrateSchema5ToSchema6Async(
            sourcePath,
            targetPath,
            msg => Console.Error.WriteLine(msg),
            stop.Token);
        Console.WriteLine(JsonSerializer.Serialize(migrated, json));
        return 0;
    }
    if (command == "eval-quality")
    {
        var qrelsPath = ValidateCliPath(One("--qrels") ?? throw new ArgumentException("--qrels is required for eval-quality."), "--qrels");
        var eqDataDir = One("--data-dir");
        bool eqSynthetic = options.ContainsKey("--synthetic");
        if (eqDataDir is not null && eqSynthetic)
            throw new ArgumentException("--data-dir and --synthetic cannot be used together.");
        if (eqDataDir is not null && !Path.IsPathFullyQualified(eqDataDir))
            throw new ArgumentException("--data-dir must be absolute.");
        var eqMode = (One("--mode") ?? "keyword").ToLowerInvariant();
        if (eqMode is not ("keyword" or "hybrid" or "deep-multihop"))
            throw new ArgumentException("--mode for eval-quality must be keyword, hybrid or deep-multihop.");
        int eqLimit = 20;
        if (One("--limit") is { } eqLimitRaw && (!int.TryParse(eqLimitRaw, out eqLimit) || eqLimit is < 1 or > 100))
            throw new ArgumentException("--limit must be an integer in 1..100.");
        double eqMaxDrop = 0.01;
        if (One("--max-drop") is { } eqDropRaw && (!double.TryParse(eqDropRaw, System.Globalization.CultureInfo.InvariantCulture, out eqMaxDrop) || eqMaxDrop < 0 || eqMaxDrop > 1))
            throw new ArgumentException("--max-drop must be a number in 0..1.");
        double minContract = 1.0;
        if (One("--min-contract-pass") is { } eqMcRaw && (!double.TryParse(eqMcRaw, System.Globalization.CultureInfo.InvariantCulture, out minContract) || minContract < 0 || minContract > 1))
            throw new ArgumentException("--min-contract-pass must be a number in 0..1.");
        double minNdcg = 0.75;
        if (One("--min-ndcg") is { } eqNdcgRaw && (!double.TryParse(eqNdcgRaw, System.Globalization.CultureInfo.InvariantCulture, out minNdcg) || minNdcg < 0 || minNdcg > 1))
            throw new ArgumentException("--min-ndcg must be a number in 0..1.");
        double minMrr = 0.75;
        if (One("--min-mrr") is { } eqMrrRaw && (!double.TryParse(eqMrrRaw, System.Globalization.CultureInfo.InvariantCulture, out minMrr) || minMrr < 0 || minMrr > 1))
            throw new ArgumentException("--min-mrr must be a number in 0..1.");
        var eqOut = One("--out") is { } rawEqOut ? ValidateCliPath(rawEqOut, "--out") : null;
        var eqCompare = One("--compare") is { } rawEqCmp ? ValidateCliPath(rawEqCmp, "--compare") : null;
        var eqAppDir = One("--app-dir");
        var eqModelDir = One("--models") is { } rawEqModels ? ValidateCliPath(rawEqModels, "--models") : null;
        var eqOpts = new QualityEvalOptions(
            QrelsPath: qrelsPath,
            DataDirectory: eqDataDir,
            Synthetic: eqSynthetic,
            ApplicationDirectory: eqAppDir,
            ModelDirectory: eqModelDir,
            Mode: eqMode,
            Limit: eqLimit,
            OutPath: eqOut,
            ComparePath: eqCompare,
            MaxDrop: eqMaxDrop,
            MinContractPass: minContract,
            MinNdcg: minNdcg,
            MinMrr: minMrr);
        var (eqReport, eqExit) = await QualityEvalRunner.RunAsync(eqOpts, json, stop.Token);
        Console.WriteLine(JsonSerializer.Serialize(eqReport, json));
        return eqExit;
    }
    var data = One("--data-dir") ?? throw new ArgumentException("--data-dir is required; the preview never discovers private settings.");
    if (!Path.IsPathFullyQualified(data)) throw new ArgumentException("--data-dir must be absolute.");
    AppLog.Initialize(data, "cli");
    AppLog.InstallGlobalHandlers();
    if (command == "diagnostics")
    {
        var hostSignals = new HostSignals(hardwareProfile: HostSignals.ProbeSystemHardwareProfile);
        var memory = hostSignals.GetMemoryInfo();
        var hardware = hostSignals.GetHardwareProfile();
        var npu = hostSignals.GetNpuDriverDiagnostic();
        var tier = ResourceBudgetController.ClassifyTier(hardware.TotalPhysicalBytes, hardware.LogicalProcessorCount);
        var admission = CrossHostMemoryAdmission.Evaluate(memory, hardware, new ResidentHostState(false, false, 0, false, false));
        bool allowBatteryNpu = false;
        try
        {
            var cfg = await new WinSight.Infrastructure.Configuration.JsonSettingsStore(Path.Combine(data, "settings.json")).LoadAsync(stop.Token);
            allowBatteryNpu = cfg.AllowBatteryNpuQuietBackfill;
        }
        catch { }
        var resourceDiag = new SystemResourceDiagnostics(tier.ToString(), npu, admission, allowBatteryNpu);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["resource-diagnostics.json"] = JsonSerializer.Serialize(resourceDiag, json)
        };
        var bundle = DiagnosticsBundle.Create(data, One("--out"), extra);
        Console.WriteLine(JsonSerializer.Serialize(new { bundle }, json));
        return 0;
    }
    bool readOnlyCommand = command is "status" or "search" or "model-info" or "perf-gate" or "eval-ranking"
        || (command == "maintain" && options.ContainsKey("--lexbin-out"));
    bool allowRerankerWarmup = command is "perf-gate" or "eval-ranking";
    var cliAppDir = One("--app-dir");
    var cliModelDir = command is "perf-gate" or "eval-ranking" && One("--models") is { } pgModels ? ValidateCliPath(pgModels, "--models") : null;
    await using var backend = await DesktopBackend.CreateAsync(new DesktopOptions(data, ApplicationDirectory: cliAppDir, EnableBackgroundIndexing: false, ReadOnly: readOnlyCommand, ModelDirectory: cliModelDir, AllowRerankerWarmup: allowRerankerWarmup), stop.Token);
    object response;
    switch (command)
    {
        case "configure":
            var settings = await backend.LoadSettingsAsync(stop.Token);
            if (options.TryGetValue("--root", out var roots))
            {
                foreach (var root in roots) ValidateCliPath(root, "--root");
                settings.Folders = roots;
            }
            if (options.TryGetValue("--code-root", out var codeRoots))
            {
                foreach (var codeRoot in codeRoots) ValidateCliPath(codeRoot, "--code-root");
                settings.CodeFolders = codeRoots;
            }
            if (One("--host") is { } hostPath) settings.InferenceExecutable = ValidateCliPath(hostPath, "--host");
            if (One("--models") is { } modelsPath) settings.ModelDirectory = ValidateCliPath(modelsPath, "--models");
            if (One("--manifest") is { } manifestPath) settings.ManifestPath = ValidateCliPath(manifestPath, "--manifest");
            if (One("--battery-npu-quiet") is { } batteryNpuQuietRaw)
            {
                if (!bool.TryParse(batteryNpuQuietRaw, out bool parsedBatteryNpu))
                    throw new ArgumentException("--battery-npu-quiet must be true or false.");
                settings.AllowBatteryNpuQuietBackfill = parsedBatteryNpu;
            }
            settings.SetUp = true;
            await backend.SaveSettingsAsync(settings, stop.Token);
            response = new { configured = true, backgroundIndexing = settings.BackgroundIndexingEnabled, allowBatteryNpuQuietBackfill = settings.AllowBatteryNpuQuietBackfill };
            break;
        case "status": response = await backend.GetStatusAsync(stop.Token); break;
        case "search":
            var query = One("--query") ?? throw new ArgumentException("--query is required.");
            var modeValue = One("--mode") ?? "keyword";
            var limit = 200;
            if (One("--limit") is { } text && !int.TryParse(text, out limit))
                throw new ArgumentException("--limit must be an integer.");
            if (limit is < 1 or > 2000) throw new ArgumentException("--limit must be in 1..2000.");
            if (string.Equals(modeValue, "deep-multihop", StringComparison.OrdinalIgnoreCase))
            {
                response = await backend.SearchMultiHopAsync(new MultiHopSearchRequest(query, limit, SearchMode.Hybrid, One("--kind"), One("--root")), stop.Token);
                break;
            }
            var mode = modeValue switch
            {
                "keyword" => SearchMode.Keyword, "hybrid" => SearchMode.Hybrid, "semantic" => SearchMode.Semantic,
                _ => throw new ArgumentException("--mode must be keyword, hybrid, semantic or deep-multihop.")
            };
            response = await backend.SearchAsync(new SearchRequest(query, limit, mode, One("--kind"), One("--root")), stop.Token);
            break;
        case "index":
            if (!options.TryGetValue("--root", out var indexRoots)) throw new ArgumentException("--root is required.");
            await backend.IndexAsync(new IndexRequest(indexRoots, Code: options.ContainsKey("--code"),
                Force: options.ContainsKey("--force")), cancellationToken: stop.Token);
            response = await backend.GetStatusAsync(stop.Token);
            break;
        case "model-info": response = await backend.GetEmbeddingInfoAsync(stop.Token); break;
        case "backfill":
            var maxSegs = 0;
            if (One("--limit") is { } maxText && !int.TryParse(maxText, out maxSegs))
                throw new ArgumentException("--limit must be an integer.");
            var backfillProgress = new Progress<(int Processed, int Remaining)>(p =>
            {
                Console.Error.Write($"\rBackfilling vectors: {p.Processed} segments processed...    ");
            });
            var processed = await backend.BackfillMissingEmbeddingsAsync(maxSegs, backfillProgress, stop.Token);
            Console.Error.WriteLine();
            response = new { ok = true, backfilledSegments = processed, status = await backend.GetStatusAsync(stop.Token) };
            break;
        case "retry-failed":
            var retryProgress = new Progress<IndexProgress>(p =>
            {
                if (p.Phase is "done" or "partial" or "skipped" or "failed")
                    Console.Error.WriteLine($"[{p.Phase}] {p.Path} {(string.IsNullOrEmpty(p.Detail) ? "" : "-> " + p.Detail)}");
            });
            var retried = await backend.RetryFailedOnlyAsync(retryProgress, stop.Token);
            response = new { ok = true, retried, status = await backend.GetStatusAsync(stop.Token) };
            break;
        case "maintain":
            if (options.ContainsKey("--lexbin-only") && options.ContainsKey("--lexbin-out"))
                throw new ArgumentException("--lexbin-only and --lexbin-out cannot be used together.");
            if (options.ContainsKey("--lexbin-only"))
            {
                int lexMinDfOnly = LexBinIndex.DefaultMinDf;
                if (One("--lexbin-min-df") is { } rawMinDfOnly && (!int.TryParse(rawMinDfOnly, out lexMinDfOnly) || lexMinDfOnly < 1))
                    throw new ArgumentException("--lexbin-min-df must be a positive integer.");
                var refreshed = await backend.RefreshLexBinSidecarsAsync(lexMinDfOnly, msg => Console.Error.WriteLine(msg), stop.Token);
                bool allOk = refreshed.Count > 0 && refreshed.All(r => r.Built);
                Console.WriteLine(JsonSerializer.Serialize(new { ok = allOk, minDf = lexMinDfOnly, results = refreshed }, json));
                return allOk ? 0 : 1;
            }
            if (One("--lexbin-out") is { } rawLexOut)
            {
                var lexOutPath = ValidateCliPath(rawLexOut, "--lexbin-out");
                if (!lexOutPath.EndsWith(".lexbin", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("--lexbin-out must end with .lexbin.");
                int lexMinDf = LexBinIndex.DefaultMinDf;
                if (One("--lexbin-min-df") is { } rawMinDf && (!int.TryParse(rawMinDf, out lexMinDf) || lexMinDf < 1))
                    throw new ArgumentException("--lexbin-min-df must be a positive integer.");
                var (built, termCount, fileBytes, elapsedMs) = await backend.ExportMainLexBinAsync(lexOutPath, lexMinDf, stop.Token);
                Console.WriteLine(JsonSerializer.Serialize(new { ok = built, outPath = lexOutPath, minDf = lexMinDf, termCount, fileBytes, elapsedMs = Math.Round(elapsedMs, 1) }, json));
                return built ? 0 : 1;
            }
            bool useSq4 = !options.ContainsKey("--sq4") || string.Equals(One("--sq4"), "true", StringComparison.OrdinalIgnoreCase);
            bool useVacuum = !options.ContainsKey("--no-vacuum");
            var maintReports = await backend.MaintainDatabasesAsync(
                upgradeVecBinSq4: useSq4,
                fullVacuum: useVacuum,
                msg => Console.Error.WriteLine(msg),
                stop.Token);
            response = new { ok = maintReports.All(r => r.QuickCheckOk), reports = maintReports, status = await backend.GetStatusAsync(stop.Token) };
            break;
        case "perf-gate":
            var pgMode = (One("--mode") ?? "hybrid").ToLowerInvariant();
            if (pgMode is not ("hybrid" or "keyword"))
                throw new ArgumentException("--mode for perf-gate must be hybrid or keyword.");
            var pgIterations = 2;
            if (One("--iterations") is { } pgIterText && (!int.TryParse(pgIterText, out pgIterations) || pgIterations is < 1 or > 20))
                throw new ArgumentException("--iterations must be an integer in 1..20.");
            var pgSamples = 8;
            if (One("--preview-samples") is { } pgSampleText && (!int.TryParse(pgSampleText, out pgSamples) || pgSamples is < 0 or > 25))
                throw new ArgumentException("--preview-samples must be an integer in 0..25.");
            var pgOut = One("--out") is { } rawOut ? ValidateCliPath(rawOut, "--out") : null;
            var pgQueries = One("--queries-file") is { } rawQ ? ValidateCliPath(rawQ, "--queries-file") : null;
            var pgThresholds = One("--thresholds-file") is { } rawT ? ValidateCliPath(rawT, "--thresholds-file") : null;
            var pgOpts = new PerfGateOptions(pgMode, pgIterations, pgSamples, pgOut, pgQueries, pgThresholds, options.ContainsKey("--strict"), options.ContainsKey("--extended"));
            var (pgReport, pgExitCode) = await PerfGateRunner.RunAsync(backend, data, cliAppDir, pgOpts, json, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(pgReport, json));
            return pgExitCode;
        case "eval-ranking":
            var erMode = (One("--mode") ?? "hybrid").ToLowerInvariant();
            if (erMode is not ("hybrid" or "keyword"))
                throw new ArgumentException("--mode for eval-ranking must be hybrid or keyword.");
            var erOut = One("--out") is { } rawErOut ? ValidateCliPath(rawErOut, "--out") : null;
            var erCompare = One("--compare") is { } rawErCmp ? ValidateCliPath(rawErCmp, "--compare") : null;
            var erQueries = One("--queries-file") is { } rawErQ ? ValidateCliPath(rawErQ, "--queries-file") : null;
            double maxDrop = 0.01;
            if (One("--max-drop") is { } rawDrop && (!double.TryParse(rawDrop, System.Globalization.CultureInfo.InvariantCulture, out maxDrop) || maxDrop < 0 || maxDrop > 1))
                throw new ArgumentException("--max-drop must be a number in 0..1.");
            var (erReport, erExitCode) = await RankingEvalRunner.RunAsync(backend, new RankingEvalOptions(erMode, erOut, erCompare, maxDrop, erQueries), json, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(erReport, json));
            return erExitCode;
        default: throw new ArgumentException("Unsupported command.");
    }
    Console.WriteLine(JsonSerializer.Serialize(response, json));
    return 0;

    string? One(string key)
    {
        if (!options.TryGetValue(key, out var values)) return null;
        if (values.Count != 1) throw new ArgumentException($"{key} may only be supplied once.");
        return values[0];
    }

    static string ValidateCliPath(string path, string optionName)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException($"{optionName} must be an absolute path.");
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\GLOBALROOT", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"{optionName} cannot use a device path.");
        return path;
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "Canceled", canceled = true }, json));
    return 130;
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = error.GetType().Name, detail = error.Message }, json));
    return 2;
}
catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
    or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or JsonException or System.Data.Common.DbException or NotSupportedException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = error.GetType().Name, detail = error.Message }, json));
    return 3;
}

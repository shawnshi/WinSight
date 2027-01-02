using System.Diagnostics;
using WinSight.Core;
using WinSight.Infrastructure.Storage;

namespace WinSight.Infrastructure.Search.MultiHop;

public sealed class MultiHopSearchCoordinator
{
    private const int DefaultHop2TimeoutMs = 2500;
    private const int RerankTopK = 10;
    private const int RerankTimeoutMs = 750;
    private const double Hop1RrfK = 40.0;
    private const double Hop2RrfK = 30.0;
    private const double Hop2BoostWeight = 1.35;

    private readonly SearchService primarySearch;
    private readonly IIndexRepository primaryRepository;
    private readonly SearchService? codeSearch;
    private readonly IIndexRepository? codeRepository;
    private readonly ISearchReranker? reranker;

    public MultiHopSearchCoordinator(
        SearchService primarySearch,
        IIndexRepository primaryRepository,
        SearchService? codeSearch = null,
        IIndexRepository? codeRepository = null,
        ISearchReranker? reranker = null)
    {
        this.primarySearch = primarySearch ?? throw new ArgumentNullException(nameof(primarySearch));
        this.primaryRepository = primaryRepository ?? throw new ArgumentNullException(nameof(primaryRepository));
        this.codeSearch = codeSearch;
        this.codeRepository = codeRepository;
        this.reranker = reranker;
    }

    public async Task<MultiHopSearchResponse> SearchAsync(MultiHopSearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        SqliteIndexRepository.ValidateQuery(request.Query, request.Limit);
        int maxBridge = Math.Clamp(request.MaxBridgeQueries, 1, 4);
        var clock = Stopwatch.StartNew();

        // Hop-1: single fast recall skipping internal rerank so we decide whether Hop-2 is needed first.
        long tHop1Start = Stopwatch.GetTimestamp();
        var hop1 = await primarySearch.SearchAsync(
            new SearchRequest(
                Query: request.Query,
                Limit: Math.Max(30, request.Limit),
                Mode: request.Mode,
                Kind: request.Kind,
                Root: request.Root,
                Filters: request.Filters,
                MinScore: 0.0,
                SkipReranker: true),
            cancellationToken).ConfigureAwait(false);

        var (shapeLatin, shapeCjk) = SearchText.LexicalTerms(request.Query);
        var lexicalTokens = shapeLatin.Concat(shapeCjk).ToArray();
        var intent = QueryIntentClassifier.Classify(request.Query, request.Filters, lexicalTokens);

        var decision = HopSufficiencyGate.Evaluate(request.Query, hop1.Hits, intent);
        double hop1Ms = Math.Round(Stopwatch.GetElapsedTime(tHop1Start).TotalMilliseconds, 2);
        if (decision.ShouldEarlyStop)
        {
            long tEarlyRr = Stopwatch.GetTimestamp();
            var earlyHits = await MaybeRefineSingleHopAsync(hop1.Hits, request, cancellationToken).ConfigureAwait(false);
            double earlyRrMs = Math.Round(Stopwatch.GetElapsedTime(tEarlyRr).TotalMilliseconds, 2);
            return new MultiHopSearchResponse(
                Hits: FilterAndBound(earlyHits, request.MinScore, request.Limit),
                Elapsed: clock.Elapsed,
                SemanticAvailable: hop1.SemanticAvailable,
                Hop2Triggered: false,
                BridgeQueries: [],
                EarlyStopReason: decision.Reason,
                Notice: hop1.Notice,
                LexicalDegraded: hop1.LexicalDegraded,
                Timings: new MultiHopStageTimings(hop1Ms, 0, 0, earlyRrMs));
        }

        // Build evidence tuples from Top-5 unique files in Hop-1.
        long tBridgeStart = Stopwatch.GetTimestamp();
        var evidence = new List<(string Path, string? Location, string Excerpt)>(5);
        var seenEvidencePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hop1.Hits)
        {
            if (string.IsNullOrWhiteSpace(h.Path) || string.IsNullOrWhiteSpace(h.Excerpt)) continue;
            if (!seenEvidencePaths.Add(h.Path)) continue;
            evidence.Add((h.Path, FormatLocation(h), h.Excerpt));
            if (evidence.Count >= 5) break;
        }

        var selectedSignals = new List<BridgeSignal>(maxBridge);
        var seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var deterministic = BridgeSignalExtractor.ExtractDeterministicSignals(request.Query, evidence, maxSignals: maxBridge);
        foreach (var sig in deterministic)
        {
            if (seenTerms.Add(sig.Term))
                selectedSignals.Add(sig);
            if (selectedSignals.Count >= maxBridge) break;
        }

        // Deterministic-first policy: skip statistical entity padding once >=2 explicit IDs/citations/symbols exist,
        // and add at most 1 entity when exactly 1 deterministic signal exists.
        int entityAllowance = selectedSignals.Count switch
        {
            0 => maxBridge,
            1 => Math.Min(1, maxBridge - 1),
            _ => 0
        };
        if (entityAllowance > 0)
        {
            var entities = BridgeSignalExtractor.ExtractSalientEntitySignals(
                request.Query,
                evidence,
                LookupCombinedDocumentFrequencies,
                seenTerms,
                maxSignals: entityAllowance);
            foreach (var sig in entities)
            {
                if (seenTerms.Add(sig.Term))
                    selectedSignals.Add(sig);
                if (selectedSignals.Count >= maxBridge) break;
            }
        }
        double bridgeExtractMs = Math.Round(Stopwatch.GetElapsedTime(tBridgeStart).TotalMilliseconds, 2);

        if (selectedSignals.Count == 0)
        {
            long tFbRr = Stopwatch.GetTimestamp();
            var fallbackHits = await MaybeRefineSingleHopAsync(hop1.Hits, request, cancellationToken).ConfigureAwait(false);
            double fbRrMs = Math.Round(Stopwatch.GetElapsedTime(tFbRr).TotalMilliseconds, 2);
            return new MultiHopSearchResponse(
                Hits: FilterAndBound(fallbackHits, request.MinScore, request.Limit),
                Elapsed: clock.Elapsed,
                SemanticAvailable: hop1.SemanticAvailable,
                Hop2Triggered: false,
                BridgeQueries: [],
                EarlyStopReason: "no_bridge_signals",
                Notice: hop1.Notice,
                LexicalDegraded: hop1.LexicalDegraded,
                Timings: new MultiHopStageTimings(hop1Ms, bridgeExtractMs, 0, fbRrMs));
        }

        // Hop-2: lexical-first directed parallel probes with bounded timeout (eliminates redundant Query Embedding + 4.6M ANN scans).
        long tHop2Start = Stopwatch.GetTimestamp();
        var hop1TopPaths = hop1.Hits
            .Select(h => h.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var fusedByPath = new Dictionary<string, FusedEntry>(StringComparer.OrdinalIgnoreCase);
        var hop1UniqueRank = 0;
        var seenHop1Files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hop1.Hits.Count; i++)
        {
            var h = hop1.Hits[i];
            if (!seenHop1Files.Add(h.Path)) continue;
            double hop1Scale = 0.55 + 0.45 * Math.Clamp(h.Score, 0.0, 1.0);
            double contrib = hop1Scale / (Hop1RrfK + hop1UniqueRank + 1.0);
            fusedByPath[h.Path] = new FusedEntry(h, contrib, hop2HitCount: 0, bestHop2Priority: 0.0, bestProvenance: null);
            hop1UniqueRank++;
        }

        using var hop2Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hop2Cts.CancelAfter(DefaultHop2TimeoutMs);

        using var hop2Gate = new SemaphoreSlim(2, 2);
        var probeTasks = new List<Task<(BridgeSignal Signal, IReadOnlyList<SearchHit> Hits)>>(selectedSignals.Count * 2);
        foreach (var sig in selectedSignals)
        {
            probeTasks.Add(RunProbeThrottledAsync(hop2Gate, primarySearch, sig, SearchMode.Keyword, request.Kind, request.Root, limit: 15, isCode: false, hop2Cts.Token, cancellationToken));

            if (request.IncludeCodeFederation && codeSearch is not null && request.Kind is null
                && sig.Kind is "identifier" or "code_symbol" or "filename" or "entity")
            {
                probeTasks.Add(RunProbeThrottledAsync(hop2Gate, codeSearch, sig, SearchMode.Keyword, kind: "code", request.Root, limit: 10, isCode: true, hop2Cts.Token, cancellationToken));
            }
        }

        var probeResults = await Task.WhenAll(probeTasks).ConfigureAwait(false);
        foreach (var (sig, hits) in probeResults)
        {
            int rank = 0;
            var seenInProbe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in hits)
            {
                if (string.IsNullOrWhiteSpace(h.Path)) continue;
                if (string.Equals(h.Path, sig.ViaPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (!seenInProbe.Add(h.Path)) continue;

                var provenance = new MultiHopProvenance(Hop: 2, BridgeTerm: sig.Term, ViaPath: sig.ViaPath, ViaLocation: sig.ViaLocation);
                double contrib = (Hop2BoostWeight * sig.Priority) / (Hop2RrfK + rank + 1.0);
                bool isNovel = !hop1TopPaths.Contains(h.Path);

                if (fusedByPath.TryGetValue(h.Path, out var existing))
                {
                    existing.Score += contrib;
                    existing.Hop2HitCount++;
                    if (sig.Priority > existing.BestHop2Priority)
                    {
                        existing.BestHop2Priority = sig.Priority;
                        existing.BestProvenance = provenance;
                    }
                    // Preserve stronger Hop-1 anchor if already high-confidence, otherwise attach Hop-2 provenance for explainability.
                    if (isNovel && (existing.Hit.Provenance is null || sig.Priority >= existing.BestHop2Priority))
                        existing.Hit = h with { Provenance = provenance };
                }
                else
                {
                    double noveltyBoost = isNovel && sig.Priority >= 0.85 ? 1.15 : 1.0;
                    fusedByPath[h.Path] = new FusedEntry(
                        hit: h with { Provenance = provenance },
                        score: contrib * noveltyBoost,
                        hop2HitCount: 1,
                        bestHop2Priority: sig.Priority,
                        bestProvenance: provenance);
                }
                rank++;
            }
        }

        // Cross-document multi-bridge consensus bonus.
        var ordered = new List<FusedEntry>(fusedByPath.Values);
        foreach (var e in ordered)
        {
            if (e.Hop2HitCount >= 2 && !hop1TopPaths.Contains(e.Hit.Path))
                e.Score *= 1.15;
            if (e.BestProvenance is not null && e.Hit.Provenance is null && !hop1TopPaths.Contains(e.Hit.Path))
                e.Hit = e.Hit with { Provenance = e.BestProvenance };
        }
        ordered.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Hit.Path, b.Hit.Path);
        });
        double hop2Ms = Math.Round(Stopwatch.GetElapsedTime(tHop2Start).TotalMilliseconds, 2);

        // Optional single-batch cross-encoder reranking across fused Hop-1 + Hop-2 Top-10.
        double rerankMs = 0;
        if (request.Mode != SearchMode.Keyword && reranker is { IsAvailable: true } && ordered.Count >= 2)
        {
            long tRrStart = Stopwatch.GetTimestamp();
            await ApplyCrossEncoderRerankAsync(request.Query, ordered, cancellationToken).ConfigureAwait(false);
            rerankMs = Math.Round(Stopwatch.GetElapsedTime(tRrStart).TotalMilliseconds, 2);
        }

        double maxScore = ordered.Count > 0 ? ordered[0].Score : 1.0;
        if (maxScore <= 0) maxScore = 1.0;

        var finalHits = new List<SearchHit>(Math.Min(request.Limit, ordered.Count));
        for (int i = 0; i < ordered.Count && finalHits.Count < request.Limit; i++)
        {
            double normalized = Math.Clamp(ordered[i].Score / maxScore, 0.0, 1.0);
            if (normalized < request.MinScore) continue;
            finalHits.Add(ordered[i].Hit with { Score = Math.Round(normalized, 6) });
        }

        return new MultiHopSearchResponse(
            Hits: finalHits,
            Elapsed: clock.Elapsed,
            SemanticAvailable: hop1.SemanticAvailable,
            Hop2Triggered: true,
            BridgeQueries: selectedSignals.Select(s => s.Term).ToArray(),
            EarlyStopReason: null,
            Notice: hop1.Notice,
            LexicalDegraded: hop1.LexicalDegraded,
            Timings: new MultiHopStageTimings(hop1Ms, bridgeExtractMs, hop2Ms, rerankMs));
    }

    private sealed class FusedEntry(SearchHit hit, double score, int hop2HitCount, double bestHop2Priority, MultiHopProvenance? bestProvenance)
    {
        public SearchHit Hit { get; set; } = hit;
        public double Score { get; set; } = score;
        public int Hop2HitCount { get; set; } = hop2HitCount;
        public double BestHop2Priority { get; set; } = bestHop2Priority;
        public MultiHopProvenance? BestProvenance { get; set; } = bestProvenance;
    }

    private IReadOnlyDictionary<string, int> LookupCombinedDocumentFrequencies(IReadOnlyList<string> terms)
    {
        var result = new Dictionary<string, int>(terms.Count, StringComparer.OrdinalIgnoreCase);
        if (terms.Count == 0) return result;

        if (primaryRepository is SqliteIndexRepository primarySqlite)
        {
            foreach (var kv in primarySqlite.EstimateTermDocumentFrequencies(terms, BridgeSignalExtractor.MaxRareEntityDf + 1))
                result[kv.Key] = kv.Value;
        }
        if (codeRepository is SqliteIndexRepository codeSqlite)
        {
            foreach (var kv in codeSqlite.EstimateTermDocumentFrequencies(terms, BridgeSignalExtractor.MaxRareEntityDf + 1))
                result[kv.Key] = result.TryGetValue(kv.Key, out int existing)
                    ? Math.Min(BridgeSignalExtractor.MaxRareEntityDf + 1, existing + kv.Value)
                    : kv.Value;
        }
        return result;
    }

    private static async Task<(BridgeSignal Signal, IReadOnlyList<SearchHit> Hits)> RunProbeThrottledAsync(
        SemaphoreSlim gate,
        SearchService service,
        BridgeSignal sig,
        SearchMode mode,
        string? kind,
        string? root,
        int limit,
        bool isCode,
        CancellationToken hop2Ct,
        CancellationToken callerCt)
    {
        try
        {
            await gate.WaitAsync(hop2Ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (sig, []);
        }
        try
        {
            return await RunProbeSafeAsync(service, sig, mode, kind, root, limit, isCode, hop2Ct, callerCt).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(BridgeSignal Signal, IReadOnlyList<SearchHit> Hits)> RunProbeSafeAsync(
        SearchService service,
        BridgeSignal sig,
        SearchMode mode,
        string? kind,
        string? root,
        int limit,
        bool isCode,
        CancellationToken ct,
        CancellationToken callerCt)
    {
        try
        {
            string probeQuery = isCode && !sig.Term.StartsWith("code:", StringComparison.OrdinalIgnoreCase)
                ? "code:" + sig.Term
                : sig.Term;
            var res = await service.SearchAsync(
                new SearchRequest(probeQuery, Limit: limit, Mode: mode, Kind: kind, Root: root, SkipReranker: true),
                ct).ConfigureAwait(false);
            return (sig, res.Hits);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (sig, []);
        }
        catch
        {
            return (sig, []);
        }
    }

    private async Task<IReadOnlyList<SearchHit>> MaybeRefineSingleHopAsync(
        IReadOnlyList<SearchHit> hits,
        MultiHopSearchRequest request,
        CancellationToken ct)
    {
        if (request.Mode == SearchMode.Keyword || reranker is not { IsAvailable: true } || hits.Count < 2)
            return hits;
        try
        {
            var refined = await SearchService.RefineHitsWithRerankerAsync(request.Query, hits, reranker, request.Filters, ct).ConfigureAwait(false);
            return refined?.Hits ?? hits;
        }
        catch
        {
            return hits;
        }
    }

    private async Task ApplyCrossEncoderRerankAsync(string query, List<FusedEntry> ordered, CancellationToken ct)
    {
        int take = Math.Min(RerankTopK, ordered.Count);
        var candidates = new RerankCandidate[take];
        for (int i = 0; i < take; i++)
        {
            var h = ordered[i].Hit;
            string? excerpt = h.Provenance is { Hop: 2 } p
                ? $"[经由 {Path.GetFileName(p.ViaPath)} · {p.BridgeTerm}] {h.Excerpt}"
                : h.Excerpt;
            candidates[i] = new RerankCandidate(h.FileId, h.Path, h.Kind, excerpt, h.SegmentKind, ordered[i].Score, h.Source);
        }

        double[]? rawScores;
        try
        {
            using var rrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rrCts.CancelAfter(RerankTimeoutMs);
            rawScores = await reranker!.ScoreAsync(query, candidates, rrCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (rawScores is null || rawScores.Length != take) return;

        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        for (int i = 0; i < take; i++)
        {
            double s = rawScores[i];
            if (!double.IsFinite(s)) return;
            if (s < min) min = s;
            if (s > max) max = s;
        }
        double range = max - min;
        if (range <= 1e-6) return;

        for (int i = 0; i < take; i++)
        {
            double norm = (rawScores[i] - min) / range; // 0..1
            double factor = 0.75 + 0.50 * norm; // bounded damped multiplier [0.75, 1.25]
            ordered[i].Score = Math.Max(1e-9, ordered[i].Score * factor);
        }

        ordered.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Hit.Path, b.Hit.Path);
        });
    }

    private static IReadOnlyList<SearchHit> FilterAndBound(IReadOnlyList<SearchHit> hits, double minScore, int limit)
    {
        if (hits.Count == 0) return [];
        var list = new List<SearchHit>(Math.Min(hits.Count, limit));
        for (int i = 0; i < hits.Count && list.Count < limit; i++)
        {
            if (hits[i].Score < minScore) continue;
            list.Add(hits[i]);
        }
        return list;
    }

    private static string? FormatLocation(SearchHit hit)
    {
        if (hit.Source?.Location is { } loc)
        {
            if (loc.Type == "sheet" && !string.IsNullOrEmpty(loc.Sheet))
                return string.IsNullOrEmpty(loc.Range) ? loc.Sheet : $"{loc.Sheet}!{loc.Range}";
            if (loc.Page is > 0)
                return loc.Type == "code" ? $"L{loc.Page}" : $"p.{loc.Page}";
        }
        if (hit.Location.HasValue)
        {
            int val = (int)Math.Round(hit.Location.Value);
            return string.Equals(hit.Kind, "code", StringComparison.OrdinalIgnoreCase) ? $"L{val}" : $"p.{val}";
        }
        return null;
    }
}

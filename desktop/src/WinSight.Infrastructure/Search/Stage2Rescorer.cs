using System.Runtime.CompilerServices;
using System.Text;
using WinSight.Core;

namespace WinSight.Infrastructure.Search;

public static class Stage2Rescorer
{
    public const int WindowSize = 100;
    public const int RerankerTopK = 8;
    private static readonly TimeSpan RerankerTimeout = TimeSpan.FromMilliseconds(750);
    private static readonly ConditionalWeakTable<object, RerankScoreLruCache> RerankCaches = new();
    internal static Action<string, Exception?>? OnWarning { get; set; }

    private static long diagTotalCalls;
    private static long diagConfidenceSkips;
    private static long diagCacheHits;
    private static long diagModelRuns;
    private static long diagTimeouts;
    private static long diagErrors;

    internal readonly record struct DiagnosticsSnapshot(
        long TotalCalls,
        long ConfidenceSkips,
        long CacheHits,
        long ModelRuns,
        long Timeouts,
        long Errors = 0);

    internal static DiagnosticsSnapshot GetDiagnosticsSnapshot() => new(
        Interlocked.Read(ref diagTotalCalls),
        Interlocked.Read(ref diagConfidenceSkips),
        Interlocked.Read(ref diagCacheHits),
        Interlocked.Read(ref diagModelRuns),
        Interlocked.Read(ref diagTimeouts),
        Interlocked.Read(ref diagErrors));

    internal static void ResetDiagnosticsForBenchmark()
    {
        Interlocked.Exchange(ref diagTotalCalls, 0);
        Interlocked.Exchange(ref diagConfidenceSkips, 0);
        Interlocked.Exchange(ref diagCacheHits, 0);
        Interlocked.Exchange(ref diagModelRuns, 0);
        Interlocked.Exchange(ref diagTimeouts, 0);
        Interlocked.Exchange(ref diagErrors, 0);
    }

    internal static void ClearRerankCacheForBenchmark(object? cacheKey)
    {
        if (cacheKey is not null)
            RerankCaches.Remove(cacheKey);
    }
    private static readonly string[] ArchivePathTokens =
        ["归档", "历史版本", "archive", "archived", "backup", "deprecated", "废止", "作废", "备份", "回收站"];
    private static readonly string[] ActivePathTokens =
        ["提交版", "终稿", "定稿", "正式版", "发布版", "活跃", "final", "release"];

    private sealed class RerankScoreLruCache
    {
        private const int MaxEntries = 512;
        private readonly object gate = new();
        private readonly LinkedList<Entry> lru = new();
        private readonly Dictionary<string, List<LinkedListNode<Entry>>> byQuery = new(StringComparer.Ordinal);

        private sealed record Entry(string Query, (long FileId, string Path, string? Excerpt)[] Inputs, double[] Scores);

        private static string NormalizeCacheKey(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return string.Empty;
            var trimmed = query.AsSpan().Trim();
            var sb = new StringBuilder(trimmed.Length);
            bool prevSpace = false;
            foreach (char c in trimmed)
            {
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(c <= '\x7f' ? char.ToLowerInvariant(c) : c);
                    prevSpace = false;
                }
            }
            return sb.ToString();
        }

        public bool TryGet(string query, RerankCandidate[] candidates, out double[] scores)
        {
            string normKey = NormalizeCacheKey(query);
            lock (gate)
            {
                if (byQuery.TryGetValue(normKey, out var list))
                {
                    foreach (var node in list)
                    {
                        if (Matches(node.Value.Inputs, candidates))
                        {
                            lru.Remove(node);
                            lru.AddFirst(node);
                            scores = node.Value.Scores;
                            return true;
                        }
                    }
                }
            }
            scores = null!;
            return false;
        }

        public void Put(string query, RerankCandidate[] candidates, double[] scores)
        {
            string normKey = NormalizeCacheKey(query);
            var snapInputs = new (long, string, string?)[candidates.Length];
            for (int i = 0; i < candidates.Length; i++)
                snapInputs[i] = (candidates[i].FileId, candidates[i].Path, candidates[i].Excerpt);
            var snapScores = (double[])scores.Clone();

            lock (gate)
            {
                if (byQuery.TryGetValue(normKey, out var bucket))
                {
                    foreach (var existing in bucket)
                    {
                        if (Matches(existing.Value.Inputs, candidates))
                        {
                            existing.Value = new Entry(normKey, snapInputs, snapScores);
                            lru.Remove(existing);
                            lru.AddFirst(existing);
                            return;
                        }
                    }
                }
                else
                {
                    bucket = new List<LinkedListNode<Entry>>(2);
                    byQuery[normKey] = bucket;
                }

                var node = new LinkedListNode<Entry>(new Entry(normKey, snapInputs, snapScores));
                lru.AddFirst(node);
                bucket.Add(node);

                while (lru.Count > MaxEntries)
                {
                    var last = lru.Last!;
                    lru.RemoveLast();
                    if (byQuery.TryGetValue(last.Value.Query, out var qList))
                    {
                        qList.Remove(last);
                        if (qList.Count == 0)
                            byQuery.Remove(last.Value.Query);
                    }
                }
            }
        }

        private static bool Matches((long FileId, string Path, string? Excerpt)[] a, RerankCandidate[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i].FileId != b[i].FileId
                    || !string.Equals(a[i].Path, b[i].Path, StringComparison.Ordinal)
                    || !string.Equals(a[i].Excerpt, b[i].Excerpt, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
    }

    public readonly record struct RescoreInput(
        long FileId,
        string Path,
        string Kind,
        string? Excerpt,
        string? SegmentKind,
        double ModifiedTime,
        double BaseScore,
        bool HasSemantic,
        bool HasLexical);

    public static async Task<double[]> RescoreAsync(
        IReadOnlyList<RescoreInput> orderedCandidates,
        string queryText,
        IReadOnlyList<string> lexicalTokens,
        QueryIntentProfile intent,
        ISearchFrecencyStore? frecency = null,
        ISearchReranker? reranker = null,
        CancellationToken cancellationToken = default,
        double scoreCeiling = 0)
    {
        int total = orderedCandidates.Count;
        if (total == 0) return Array.Empty<double>();

        int window = Math.Min(total, WindowSize);
        var scores = new double[total];
        for (int i = 0; i < total; i++)
            scores[i] = orderedCandidates[i].BaseScore;

        string normQuery = string.IsNullOrWhiteSpace(queryText)
            ? string.Empty
            : SearchText.NormalizeLowerFast(queryText.Trim());
        string normQueryCompact = SearchText.CollapseCjkSpaces(normQuery);
        bool queryIsAscii = Ascii.IsValid(normQuery);

        var normTokens = new string[lexicalTokens.Count];
        var tokenWeights = new double[lexicalTokens.Count];
        double totalTokenWeight = 0;
        for (int t = 0; t < lexicalTokens.Count; t++)
        {
            normTokens[t] = SearchText.NormalizeLowerFast(lexicalTokens[t]);
            double w = Math.Min(1.5, 0.5 + normTokens[t].Length * 0.15);
            tokenWeights[t] = w;
            totalTokenWeight += w;
        }

        double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool disableArchivePenalty = ShouldSuppressArchivePenalty(queryText);

        for (int i = 0; i < window; i++)
        {
            var c = orderedCandidates[i];
            double signal = ComputeFeatureSignal(c, queryText, normQuery, normQueryCompact, queryIsAscii, normTokens, tokenWeights, totalTokenWeight, intent, frecency, nowUnix);
            double pathAuth = ComputePathAuthority(c.Path, queryText, disableArchivePenalty);
            double mult = Math.Clamp(1.0 + 0.55 * signal + pathAuth, 0.62, 1.75);
            scores[i] = c.BaseScore * mult;
        }

        var windowOrder = new int[window];
        for (int i = 0; i < window; i++)
            windowOrder[i] = i;
        Array.Sort(windowOrder, (a, b) =>
        {
            int cmp = scores[b].CompareTo(scores[a]);
            if (cmp != 0) return cmp;
            cmp = orderedCandidates[a].FileId.CompareTo(orderedCandidates[b].FileId);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        var selectedIndices = new List<int>(Math.Min(window, RerankerTopK));
        var seenFileIds = new HashSet<long>(Math.Min(window, RerankerTopK));
        for (int i = 0; i < window && selectedIndices.Count < RerankerTopK; i++)
        {
            int idx = windowOrder[i];
            if (seenFileIds.Add(orderedCandidates[idx].FileId))
                selectedIndices.Add(idx);
        }

        if (selectedIndices.Count >= 2 && reranker is { IsAvailable: true } && !string.IsNullOrWhiteSpace(queryText))
        {
            Interlocked.Increment(ref diagTotalCalls);
            var rerankInputs = new RerankCandidate[selectedIndices.Count];
            for (int i = 0; i < selectedIndices.Count; i++)
            {
                int idx = selectedIndices[i];
                var c = orderedCandidates[idx];
                rerankInputs[i] = new RerankCandidate(c.FileId, c.Path, c.Kind, c.Excerpt, c.SegmentKind, scores[idx]);
            }

            double top0Normalized = scoreCeiling > 0
                ? Math.Min(1.0, orderedCandidates[selectedIndices[0]].BaseScore / scoreCeiling)
                : scores[selectedIndices[0]];
            double top1Scaled = scoreCeiling > 0
                ? (scores[selectedIndices[0]] > 0 ? top0Normalized * (scores[selectedIndices[1]] / scores[selectedIndices[0]]) : 0.0)
                : scores[selectedIndices[1]];
            if (ShouldSkipReranker(intent.Intent, normQuery, normQueryCompact, queryIsAscii, orderedCandidates[selectedIndices[0]], top0Normalized, top1Scaled))
            {
                Interlocked.Increment(ref diagConfidenceSkips);
            }
            else
            {
                var factors = await ScoreUniqueCandidatesWithRerankerAsync(queryText, rerankInputs, reranker, cancellationToken).ConfigureAwait(false);
                if (factors is not null)
                {
                    var factorByFileId = new Dictionary<long, double>(selectedIndices.Count);
                    for (int i = 0; i < selectedIndices.Count; i++)
                    {
                        int idx = selectedIndices[i];
                        double f = factors[i];
                        scores[idx] = Math.Max(1e-9, scores[idx] * f);
                        factorByFileId[orderedCandidates[idx].FileId] = f;
                    }

                    var selectedSet = new HashSet<int>(selectedIndices);
                    for (int i = 0; i < window; i++)
                    {
                        if (selectedSet.Contains(i)) continue;
                        if (factorByFileId.TryGetValue(orderedCandidates[i].FileId, out double f))
                        {
                            double damped = 1.0 + 0.5 * (f - 1.0);
                            scores[i] = Math.Max(1e-9, scores[i] * damped);
                        }
                    }
                }
            }
        }

        return scores;
    }

    internal static async Task<IReadOnlyList<SearchHit>?> RefineDirectHitsAsync(
        IReadOnlyList<SearchHit> hits,
        string queryText,
        QueryIntentProfile intent,
        ISearchReranker? reranker,
        CancellationToken cancellationToken = default)
    {
        if (hits.Count < 2 || reranker is not { IsAvailable: true } || string.IsNullOrWhiteSpace(queryText))
            return null;

        string normQuery = SearchText.NormalizeLowerFast(queryText.Trim());
        string normQueryCompact = SearchText.CollapseCjkSpaces(normQuery);
        bool queryIsAscii = Ascii.IsValid(normQuery);

        int window = Math.Min(hits.Count, WindowSize);
        var selectedIndices = new List<int>(Math.Min(window, RerankerTopK));
        var seenFileIds = new HashSet<long>(Math.Min(window, RerankerTopK));
        for (int i = 0; i < window && selectedIndices.Count < RerankerTopK; i++)
        {
            if (seenFileIds.Add(hits[i].FileId))
                selectedIndices.Add(i);
        }
        if (selectedIndices.Count < 2)
            return null;

        var top0 = hits[selectedIndices[0]];
        var top1 = hits[selectedIndices[1]];
        bool top0Lex = top0.Channels is not null
            ? top0.Channels.Any(ch => !ch.StartsWith("semantic:", StringComparison.Ordinal))
            : top0.MatchType is "keyword" or "hybrid";
        bool top0Sem = top0.Channels is not null
            ? top0.Channels.Any(ch => ch.StartsWith("semantic:", StringComparison.Ordinal))
            : top0.MatchType is "semantic" or "hybrid";
        if (ShouldSkipReranker(intent.Intent, normQuery, normQueryCompact, queryIsAscii, top0.Path, top0Lex, top0Sem, top0.Score, top1.Score))
        {
            Interlocked.Increment(ref diagTotalCalls);
            Interlocked.Increment(ref diagConfidenceSkips);
            return null;
        }
        Interlocked.Increment(ref diagTotalCalls);

        var rerankInputs = new RerankCandidate[selectedIndices.Count];
        for (int i = 0; i < selectedIndices.Count; i++)
        {
            var h = hits[selectedIndices[i]];
            rerankInputs[i] = new RerankCandidate(h.FileId, h.Path, h.Kind, h.Excerpt, h.SegmentKind, h.Score, h.Source);
        }

        var factors = await ScoreUniqueCandidatesWithRerankerAsync(queryText, rerankInputs, reranker, cancellationToken).ConfigureAwait(false);
        if (factors is null)
            return null;

        var factorByFileId = new Dictionary<long, double>(selectedIndices.Count);
        for (int i = 0; i < selectedIndices.Count; i++)
            factorByFileId[hits[selectedIndices[i]].FileId] = factors[i];

        var updated = new SearchHit[hits.Count];
        var selectedSet = new HashSet<int>(selectedIndices);
        double maxScore = 0.0;
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            double newScore = h.Score;
            if (selectedSet.Contains(i) && factorByFileId.TryGetValue(h.FileId, out double f))
            {
                newScore = Math.Max(1e-9, h.Score * f);
            }
            else if (i < window && factorByFileId.TryGetValue(h.FileId, out double f2))
            {
                double damped = 1.0 + 0.5 * (f2 - 1.0);
                newScore = Math.Max(1e-9, h.Score * damped);
            }
            if (newScore > maxScore) maxScore = newScore;
            updated[i] = h with { Score = newScore };
        }

        if (maxScore > 1.0)
        {
            for (int i = 0; i < updated.Length; i++)
                updated[i] = updated[i] with { Score = updated[i].Score / maxScore };
        }

        Array.Sort(updated, static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return a.FileId.CompareTo(b.FileId);
        });
        return updated;
    }

    private static bool ShouldSkipReranker(
        QueryIntentKind intentKind,
        string normQuery,
        string normQueryCompact,
        bool queryIsAscii,
        RescoreInput top0,
        double top0Score,
        double top1Score)
        => ShouldSkipReranker(intentKind, normQuery, normQueryCompact, queryIsAscii, top0.Path, top0.HasLexical, top0.HasSemantic, top0Score, top1Score);

    private static bool ShouldSkipReranker(
        QueryIntentKind intentKind,
        string normQuery,
        string normQueryCompact,
        bool queryIsAscii,
        string top0Path,
        bool top0HasLexical,
        bool top0HasSemantic,
        double top0Score,
        double top1Score)
    {
        if (intentKind is QueryIntentKind.PathOrFilename or QueryIntentKind.IdentifierCode)
            return true;
        if (top0HasLexical && top0HasSemantic && top0Score >= 0.72 && top0Score >= top1Score * 1.45)
            return true;
        if (intentKind is QueryIntentKind.ShortKeyword or QueryIntentKind.MultiTermEntity
            && top0HasLexical
            && top0Score >= top1Score * 1.35
            && normQuery.Length > 0)
        {
            string stem0 = FastNormLower(Path.GetFileNameWithoutExtension(top0Path), queryIsAscii);
            if (string.Equals(stem0, normQuery, StringComparison.Ordinal)
                || (normQueryCompact.Length > 0 && string.Equals(stem0, normQueryCompact, StringComparison.Ordinal))
                || (normQuery.Length >= 4 && stem0.Contains(normQuery, StringComparison.Ordinal))
                || (normQueryCompact.Length >= 4 && stem0.Contains(normQueryCompact, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<double[]?> ScoreUniqueCandidatesWithRerankerAsync(
        string queryText,
        RerankCandidate[] rerankInputs,
        ISearchReranker reranker,
        CancellationToken cancellationToken)
    {
        try
        {
            object cacheKey = reranker is InferenceHostReranker ihr ? ihr.CacheKey : reranker;
            var cache = RerankCaches.GetOrCreateValue(cacheKey);
            if (cache.TryGet(queryText, rerankInputs, out double[]? modelScores))
            {
                Interlocked.Increment(ref diagCacheHits);
            }
            else
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(RerankerTimeout);
                modelScores = await reranker.ScoreAsync(queryText, rerankInputs, timeoutCts.Token).ConfigureAwait(false);
                if (modelScores is { Length: > 0 } && modelScores.Length == rerankInputs.Length && AreAllFinite(modelScores))
                {
                    Interlocked.Increment(ref diagModelRuns);
                    cache.Put(queryText, rerankInputs, modelScores);
                }
            }
            if (modelScores is { Length: > 0 } && modelScores.Length == rerankInputs.Length && AreAllFinite(modelScores))
                return ComputeCalibratedRerankFactors(modelScores);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Reranker exceeded its latency budget; keep heuristic Stage-2 scores and log visibly.
            Interlocked.Increment(ref diagTimeouts);
            OnWarning?.Invoke($"Reranker timed out after {RerankerTimeout.TotalMilliseconds:F0}ms; kept Stage-2 scores.", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Faulty or unavailable reranker degrades to Stage-2 heuristic scores with counter + warning.
            Interlocked.Increment(ref diagErrors);
            OnWarning?.Invoke("Reranker failed; kept Stage-2 scores.", ex);
        }
        return null;
    }

    internal static double[] ComputeCalibratedRerankFactors(double[] modelScores)
    {
        int n = modelScores.Length;
        var factors = new double[n];
        if (n == 0) return factors;

        double min = modelScores[0], max = modelScores[0];
        bool inUnitRange = true;
        for (int i = 0; i < n; i++)
        {
            double v = modelScores[i];
            if (v < min) min = v;
            if (v > max) max = v;
            if (v < -0.05 || v > 1.05) inUnitRange = false;
        }

        double span = max - min;
        if (inUnitRange)
        {
            double absConf = Math.Clamp(span / 0.25, 0.0, 1.0);
            double denom = Math.Max(span, 0.20);
            for (int i = 0; i < n; i++)
            {
                double rel = (modelScores[i] - min) / denom;
                double abs = Math.Clamp(modelScores[i], 0.0, 1.0);
                double centered = 0.72 * (rel - 0.35) + 0.28 * (abs - 0.35);
                factors[i] = Math.Clamp(1.0 + absConf * 0.90 * centered, 0.62, 1.65);
            }
        }
        else if (span <= 1e-9)
        {
            Array.Fill(factors, 1.0);
        }
        else
        {
            for (int i = 0; i < n; i++)
                factors[i] = 0.65 + 0.95 * ((modelScores[i] - min) / span);
        }
        return factors;
    }

    public static bool ShouldSuppressArchivePenalty(string queryText)
    {
        if (string.IsNullOrWhiteSpace(queryText)) return false;
        if (DocumentVersionGrouper.ShouldDisableFolding(queryText, null)) return true;
        return queryText.Contains("归档", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("历史", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("废止", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("作废", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("回收站", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("archive", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("archived", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("deprecated", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("backup", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("草稿", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("draft", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("old", StringComparison.OrdinalIgnoreCase)
            || queryText.Contains("bak", StringComparison.OrdinalIgnoreCase);
    }

    internal static double ComputePathAuthority(string path, string rawQuery, bool disableArchivePenalty)
    {
        if (disableArchivePenalty || ShouldSuppressArchivePenalty(rawQuery) || string.IsNullOrWhiteSpace(path))
            return 0.0;

        string fileName = Path.GetFileName(path);
        double auth = 0.0;
        if (fileName.StartsWith("~$", StringComparison.Ordinal) || fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            auth -= 0.20;

        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        if (dir.Length > 0)
        {
            bool hitArchive = false;
            bool hitHistory = false;
            bool hitActive = false;
            foreach (var seg in dir.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg.Equals("历史", StringComparison.OrdinalIgnoreCase)
                    || seg.Equals("old", StringComparison.OrdinalIgnoreCase)
                    || seg.Equals("bak", StringComparison.OrdinalIgnoreCase)
                    || seg.Contains("历史版本", StringComparison.OrdinalIgnoreCase))
                {
                    hitHistory = true;
                }
                else
                {
                    foreach (var tok in ArchivePathTokens)
                    {
                        if (seg.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            hitArchive = true;
                            break;
                        }
                    }
                }

                if (!hitActive)
                {
                    foreach (var act in ActivePathTokens)
                    {
                        if (seg.Contains(act, StringComparison.OrdinalIgnoreCase))
                        {
                            hitActive = true;
                            break;
                        }
                    }
                }
            }

            if (hitArchive) auth -= 0.22;
            if (hitHistory) auth -= 0.18;
            if (!hitArchive && !hitHistory)
            {
                if (!hitActive)
                {
                    var stem = Path.GetFileNameWithoutExtension(fileName);
                    foreach (var act in ActivePathTokens)
                    {
                        if (stem.Contains(act, StringComparison.OrdinalIgnoreCase))
                        {
                            hitActive = true;
                            break;
                        }
                    }
                }
                if (hitActive) auth += 0.10;
            }
        }

        return Math.Clamp(auth, -0.28, 0.12);
    }

    private static double ComputeFeatureSignal(
        RescoreInput c,
        string rawQuery,
        string normQuery,
        string normQueryCompact,
        bool queryIsAscii,
        string[] normTokens,
        double[] tokenWeights,
        double totalTokenWeight,
        QueryIntentProfile intent,
        ISearchFrecencyStore? frecency,
        double nowUnix)
    {
        var fileName = Path.GetFileName(c.Path);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var dirName = Path.GetFileName(Path.GetDirectoryName(c.Path) ?? string.Empty);

        var normFileName = FastNormLower(fileName, queryIsAscii);
        var normStem = FastNormLower(stem, queryIsAscii);
        var normDir = FastNormLower(dirName, queryIsAscii);
        var normExcerpt = string.IsNullOrEmpty(c.Excerpt) ? string.Empty : FastNormLower(c.Excerpt, queryIsAscii);
        bool hasCompact = normQueryCompact.Length > 0 && !string.Equals(normQueryCompact, normQuery, StringComparison.Ordinal);

        double phraseScore = 0.0;
        if (normQuery.Length > 0)
        {
            if (normFileName.Contains(normQuery, StringComparison.Ordinal)
                || (hasCompact && normFileName.Contains(normQueryCompact, StringComparison.Ordinal)))
                phraseScore = 1.0;
            else if (normExcerpt.Length > 0 && (normExcerpt.Contains(normQuery, StringComparison.Ordinal)
                || (hasCompact && normExcerpt.Contains(normQueryCompact, StringComparison.Ordinal))))
                phraseScore = 0.85;
            else if (!string.IsNullOrEmpty(c.Excerpt) && c.Excerpt.Contains(rawQuery.Trim(), StringComparison.OrdinalIgnoreCase))
                phraseScore = 0.85;
        }

        if (phraseScore < 0.75 && normTokens.Length >= 2 && normExcerpt.Length > 0)
        {
            double prox = ComputeTightestProximity(normExcerpt, normTokens);
            if (prox > phraseScore) phraseScore = prox;
        }

        double coverageScore = 0.0;
        if (totalTokenWeight > 0)
        {
            double matchedWeight = 0;
            for (int t = 0; t < normTokens.Length; t++)
            {
                var tok = normTokens[t];
                if (tok.Length == 0) continue;
                if (normFileName.Contains(tok, StringComparison.Ordinal)
                    || normExcerpt.Contains(tok, StringComparison.Ordinal))
                {
                    matchedWeight += tokenWeights[t];
                }
            }
            coverageScore = Math.Clamp(matchedWeight / totalTokenWeight, 0.0, 1.0);
        }

        double titleScore = 0.0;
        if (normQuery.Length > 0)
        {
            if (normStem.Equals(normQuery, StringComparison.Ordinal)
                || (hasCompact && normStem.Equals(normQueryCompact, StringComparison.Ordinal))) titleScore = 1.0;
            else if (normStem.StartsWith(normQuery, StringComparison.Ordinal)
                || (hasCompact && normStem.StartsWith(normQueryCompact, StringComparison.Ordinal))) titleScore = 0.80;
            else if (normStem.Contains(normQuery, StringComparison.Ordinal)
                || (hasCompact && normStem.Contains(normQueryCompact, StringComparison.Ordinal))) titleScore = 0.55;
            else if (normDir.Contains(normQuery, StringComparison.Ordinal)
                || (hasCompact && normDir.Contains(normQueryCompact, StringComparison.Ordinal))) titleScore = 0.30;
        }
        if (titleScore == 0.0 && normTokens.Length >= 2 && normStem.Length > 0)
        {
            int matchedTitleTokens = 0;
            int validTokens = 0;
            for (int t = 0; t < normTokens.Length; t++)
            {
                if (normTokens[t].Length == 0) continue;
                validTokens++;
                if (normStem.Contains(normTokens[t], StringComparison.Ordinal))
                    matchedTitleTokens++;
            }
            if (validTokens > 0)
            {
                double frac = (double)matchedTitleTokens / validTokens;
                if (frac >= 0.65) titleScore = 0.38 * frac;
            }
        }

        double consensusScore = (c.HasSemantic && c.HasLexical) ? 1.0 : 0.0;

        double recencyScore = 0.0;
        if (c.ModifiedTime > 0)
        {
            double ageDays = Math.Max(0.0, (nowUnix - c.ModifiedTime) / 86400.0);
            recencyScore = Math.Pow(0.5, ageDays / 180.0);
        }

        double frecencyBoost = frecency?.GetBoost(c.Path, rawQuery) ?? 0.0;

        double weighted =
            intent.PhraseBonusWeight * phraseScore +
            intent.CoverageBonusWeight * coverageScore +
            intent.TitleBonusWeight * titleScore +
            intent.ConsensusBonusWeight * consensusScore +
            Math.Min(0.42, intent.FrecencyWeight * 4.0) * frecencyBoost +
            Math.Min(0.10, intent.RecencyWeight * 2.0) * recencyScore;

        return Math.Clamp(weighted, 0.0, 1.0);
    }

    private static double ComputeTightestProximity(string normText, string[] normTokens)
    {
        int matched = 0;
        int minStart = int.MaxValue;
        int maxEnd = -1;
        foreach (var tok in normTokens)
        {
            if (tok.Length == 0) continue;
            int idx = normText.IndexOf(tok, StringComparison.Ordinal);
            if (idx >= 0)
            {
                matched++;
                if (idx < minStart) minStart = idx;
                int end = idx + tok.Length;
                if (end > maxEnd) maxEnd = end;
            }
        }
        if (matched < 2 || maxEnd <= minStart) return 0.0;
        int span = maxEnd - minStart;
        double ratio = (double)matched / normTokens.Length;
        double tightness = span <= 32 ? 0.75 : span <= 96 ? 0.55 : span <= 200 ? 0.35 : 0.15;
        return Math.Clamp(ratio * tightness, 0.0, 0.75);
    }

    private static string FastNormLower(string value, bool queryIsAscii)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return (queryIsAscii && Ascii.IsValid(value))
            ? value.ToLowerInvariant()
            : SearchText.NormalizeLowerFast(value);
    }

    private static bool AreAllFinite(double[] values)
    {
        foreach (var v in values)
            if (!double.IsFinite(v)) return false;
        return true;
    }
}

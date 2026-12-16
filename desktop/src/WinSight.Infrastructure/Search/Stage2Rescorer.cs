using System.Text;
using WinSight.Core;

namespace WinSight.Infrastructure.Search;

public static class Stage2Rescorer
{
    public const int WindowSize = 40;
    public const int RerankerTopK = 12;
    private static readonly TimeSpan RerankerTimeout = TimeSpan.FromMilliseconds(750);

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
        CancellationToken cancellationToken = default)
    {
        int total = orderedCandidates.Count;
        if (total == 0) return Array.Empty<double>();

        int window = Math.Min(total, WindowSize);
        var scores = new double[total];
        for (int i = 0; i < total; i++)
            scores[i] = orderedCandidates[i].BaseScore;

        string normQuery = string.IsNullOrWhiteSpace(queryText)
            ? string.Empty
            : SearchText.Normalize(queryText.Trim()).ToLowerInvariant();
        bool queryIsAscii = Ascii.IsValid(normQuery);

        var normTokens = new string[lexicalTokens.Count];
        var tokenWeights = new double[lexicalTokens.Count];
        double totalTokenWeight = 0;
        for (int t = 0; t < lexicalTokens.Count; t++)
        {
            normTokens[t] = SearchText.Normalize(lexicalTokens[t]).ToLowerInvariant();
            double w = Math.Min(1.5, 0.5 + normTokens[t].Length * 0.15);
            tokenWeights[t] = w;
            totalTokenWeight += w;
        }

        double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        double floorScore = window < total ? orderedCandidates[window].BaseScore : 0.0;

        for (int i = 0; i < window; i++)
        {
            var c = orderedCandidates[i];
            double signal = ComputeFeatureSignal(c, queryText, normQuery, queryIsAscii, normTokens, tokenWeights, totalTokenWeight, intent, frecency, nowUnix);
            scores[i] = c.BaseScore * (1.0 + 0.28 * signal);
        }

        bool skipRerankForExactIntent = intent.Intent is QueryIntentKind.PathOrFilename or QueryIntentKind.IdentifierCode;
        if (!skipRerankForExactIntent && reranker is { IsAvailable: true } && window >= 2 && !string.IsNullOrWhiteSpace(queryText))
        {
            int topN = Math.Min(window, RerankerTopK);
            var rerankInputs = new RerankCandidate[topN];
            for (int i = 0; i < topN; i++)
            {
                var c = orderedCandidates[i];
                rerankInputs[i] = new RerankCandidate(c.FileId, c.Path, c.Kind, c.Excerpt, c.SegmentKind, scores[i]);
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(RerankerTimeout);
                var modelScores = await reranker.ScoreAsync(queryText, rerankInputs, timeoutCts.Token).ConfigureAwait(false);
                if (modelScores is { Length: > 0 } && modelScores.Length == topN && AreAllFinite(modelScores))
                {
                    NormalizeMinMax(modelScores, out double[] normalized);
                    for (int i = 0; i < topN; i++)
                    {
                        double blended = scores[i] * (0.65 + 0.70 * normalized[i]);
                        scores[i] = floorScore > 0 ? Math.Max(floorScore * 1.0001, blended) : blended;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Reranker exceeded its latency budget; keep heuristic Stage-2 scores.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Faulty or unavailable reranker degrades silently to Stage-2 heuristic scores.
            }
        }

        return scores;
    }

    private static double ComputeFeatureSignal(
        RescoreInput c,
        string rawQuery,
        string normQuery,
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

        double phraseScore = 0.0;
        if (normQuery.Length > 0)
        {
            if (normFileName.Contains(normQuery, StringComparison.Ordinal))
                phraseScore = 1.0;
            else if (normExcerpt.Length > 0 && normExcerpt.Contains(normQuery, StringComparison.Ordinal))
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
            if (normStem.Equals(normQuery, StringComparison.Ordinal)) titleScore = 1.0;
            else if (normStem.StartsWith(normQuery, StringComparison.Ordinal)) titleScore = 0.75;
            else if (normStem.Contains(normQuery, StringComparison.Ordinal)) titleScore = 0.50;
            else if (normDir.Contains(normQuery, StringComparison.Ordinal)) titleScore = 0.30;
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
            : SearchText.Normalize(value).ToLowerInvariant();
    }

    private static bool AreAllFinite(double[] values)
    {
        foreach (var v in values)
            if (!double.IsFinite(v)) return false;
        return true;
    }

    private static void NormalizeMinMax(double[] values, out double[] normalized)
    {
        normalized = new double[values.Length];
        double min = values[0], max = values[0];
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] < min) min = values[i];
            if (values[i] > max) max = values[i];
        }
        double span = max - min;
        if (span <= 1e-9)
        {
            Array.Fill(normalized, 0.5);
            return;
        }
        for (int i = 0; i < values.Length; i++)
            normalized[i] = (values[i] - min) / span;
    }
}

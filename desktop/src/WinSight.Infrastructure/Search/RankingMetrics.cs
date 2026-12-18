namespace WinSight.Infrastructure.Search;

public static class RankingMetrics
{
    public static double ComputeRecallAtK(IReadOnlyList<long> baselineFileIds, IReadOnlyList<long> candidateFileIds, int k = 10)
    {
        if (k <= 0) throw new ArgumentOutOfRangeException(nameof(k));
        int baselineCount = Math.Min(k, baselineFileIds.Count);
        if (baselineCount == 0) return 1.0;

        var baselineSet = new HashSet<long>(baselineCount);
        for (int i = 0; i < baselineCount; i++)
            baselineSet.Add(baselineFileIds[i]);

        int candLimit = Math.Min(k, candidateFileIds.Count);
        var matched = new HashSet<long>(candLimit);
        for (int i = 0; i < candLimit; i++)
        {
            long id = candidateFileIds[i];
            if (baselineSet.Contains(id))
                matched.Add(id);
        }

        return (double)matched.Count / baselineSet.Count;
    }

    public static double ComputeNdcgAtK(IReadOnlyList<long> baselineFileIds, IReadOnlyList<long> candidateFileIds, int k = 10)
    {
        if (k <= 0) throw new ArgumentOutOfRangeException(nameof(k));
        int baselineCount = Math.Min(k, baselineFileIds.Count);
        if (baselineCount == 0) return 1.0;

        var relByFileId = new Dictionary<long, double>(baselineCount);
        double idcg = 0.0;
        int rankSlot = 0;
        for (int i = 0; i < baselineFileIds.Count && rankSlot < k; i++)
        {
            long fid = baselineFileIds[i];
            if (relByFileId.ContainsKey(fid)) continue;
            double rel = (k + 1) - (rankSlot + 1);
            relByFileId[fid] = rel;
            idcg += rel / Math.Log2(rankSlot + 2);
            rankSlot++;
        }

        if (idcg <= 0.0) return 1.0;

        double dcg = 0.0;
        int candLimit = Math.Min(k, candidateFileIds.Count);
        var seen = new HashSet<long>(candLimit);
        for (int i = 0; i < candLimit; i++)
        {
            long fid = candidateFileIds[i];
            if (!seen.Add(fid)) continue;
            if (relByFileId.TryGetValue(fid, out double rel))
                dcg += rel / Math.Log2(i + 2);
        }

        return Math.Min(1.0, dcg / idcg);
    }

    public static double ComputeTop1Agreement(IReadOnlyList<long> baselineFileIds, IReadOnlyList<long> candidateFileIds)
    {
        if (baselineFileIds.Count == 0 && candidateFileIds.Count == 0) return 1.0;
        if (baselineFileIds.Count == 0 || candidateFileIds.Count == 0) return 0.0;
        return baselineFileIds[0] == candidateFileIds[0] ? 1.0 : 0.0;
    }
}

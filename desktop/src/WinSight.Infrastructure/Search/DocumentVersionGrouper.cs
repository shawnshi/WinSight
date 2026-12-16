using System.Globalization;
using System.Text.RegularExpressions;
using WinSight.Core;

namespace WinSight.Infrastructure.Search;

public static partial class DocumentVersionGrouper
{
    public readonly record struct DocumentFamily(
        string ParentDir,
        string CanonicalStem,
        string Extension,
        int VersionRank,
        bool HasVersionOrCopySuffix);

    [GeneratedRegex(@"[\s_\-\.]*(?:副本|copy)\s*\d*$|\s*[\(（]\s*\d+\s*[\)）]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex CopySuffixRegex();

    [GeneratedRegex(@"[\s_\-\.]*(?:初稿|草稿|讨论稿|征求意见稿|送审稿|draft|wip|bak|backup|old|tmp)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex DraftSuffixRegex();

    [GeneratedRegex(@"[\s_\-\.]*(?:终稿|最终版|最终稿|定稿|发布版|正式版|审定版|final|release)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex FinalSuffixRegex();

    [GeneratedRegex(@"[\s_\-\.]*(?:v|ver|rev|r)\s*(\d+)(?:[\.\s](\d+))?(?:[\.\s](\d+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex NumberedVersionSuffixRegex();

    [GeneratedRegex(@"^[\s]*[【\[](?:第([一二三四五六七八九十\d]+)[次版稿轮]|(修订版?|修改版?)|(初稿|草稿)|(终稿|定稿)|含[^】\]]{1,24})[】\]]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex PrefixRevisionRegex();

    [GeneratedRegex(@"[\s_\-\.]*第?(\d+|[一二三四五六七八九十]+)[版稿]$|[\s_\-\.]*(?:修改版|修订版|修改稿|修订稿)\s*(\d*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex ChineseRevisionSuffixRegex();

    [GeneratedRegex(@"[\s_\-\.]*((?:19|20)\d{2})[-_\.]?(0[1-9]|1[0-2])[-_\.]?(0[1-9]|[12]\d|3[01])$", RegexOptions.CultureInvariant, 500)]
    private static partial Regex TrailingDateSuffixRegex();

    [GeneratedRegex(@"(?:\bv\d|\bver\d|初稿|草稿|终稿|定稿|副本|draft|final|\b(?:19|20)\d{2}[-_]?(?:0[1-9]|1[0-2]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex ExplicitVersionQueryRegex();

    public static DocumentFamily ExtractFamily(string filePath)
    {
        var parentDir = Path.GetDirectoryName(filePath) ?? string.Empty;
        var extension = Path.GetExtension(filePath);
        var stem = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrEmpty(stem))
            return new DocumentFamily(parentDir, string.Empty, extension, 0, false);

        int rank = 0;
        bool stripped = false;

        for (int pPass = 0; pPass < 3; pPass++)
        {
            var pm = PrefixRevisionRegex().Match(stem);
            if (!pm.Success) break;
            var afterPrefix = stem[pm.Length..].TrimStart(' ', '_', '-', '.');
            if (afterPrefix.Length < 4) break;
            stem = afterPrefix;
            stripped = true;
            if (pm.Groups[1].Success) rank += 2 + Math.Min(ParseRevisionToken(pm.Groups[1].Value), 50);
            else if (pm.Groups[2].Success) rank += 3;
            else if (pm.Groups[3].Success) rank -= 10;
            else if (pm.Groups[4].Success) rank += 50;
            else rank += 1;
        }

        for (int pass = 0; pass < 4; pass++)
        {
            if (TryStrip(CopySuffixRegex(), ref stem, out _))
            {
                rank -= 20;
                stripped = true;
                continue;
            }
            if (TryStrip(DraftSuffixRegex(), ref stem, out _))
            {
                rank -= 10;
                stripped = true;
                continue;
            }
            if (TryStrip(FinalSuffixRegex(), ref stem, out _))
            {
                rank += 50;
                stripped = true;
                continue;
            }
            if (TryStrip(NumberedVersionSuffixRegex(), ref stem, out var verMatch))
            {
                int major = int.TryParse(verMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? Math.Min(m, 99) : 1;
                int minor = verMatch.Groups[2].Success && int.TryParse(verMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Min(n, 9) : 0;
                rank += 10 + major * 2 + (minor > 0 ? 1 : 0);
                stripped = true;
                continue;
            }
            if (TryStrip(ChineseRevisionSuffixRegex(), ref stem, out var revMatch))
            {
                int revNum = ParseRevisionToken(revMatch.Groups[1].Success ? revMatch.Groups[1].Value : revMatch.Groups[2].Value);
                rank += 10 + Math.Min(revNum, 50);
                stripped = true;
                continue;
            }
            if (TryStrip(TrailingDateSuffixRegex(), ref stem, out _))
            {
                rank += 1;
                stripped = true;
                continue;
            }
            break;
        }

        var canonical = SearchText.Normalize(stem.TrimEnd(' ', '_', '-', '.')).ToLowerInvariant();
        return new DocumentFamily(parentDir, canonical, extension, rank, stripped);
    }

    public static bool ShouldDisableFolding(string queryText, IReadOnlyList<SearchField>? filters)
    {
        if (filters is { Count: > 0 })
        {
            foreach (var f in filters)
            {
                if (f.Name is "version" or "date")
                    return true;
            }
        }
        return !string.IsNullOrWhiteSpace(queryText) && ExplicitVersionQueryRegex().IsMatch(queryText);
    }

    public static IReadOnlyList<T> ApplyVersionFolding<T>(
        IReadOnlyList<T> orderedCandidates,
        Func<T, long> getFileId,
        Func<T, string> getPath,
        Func<T, double> getScore,
        Func<T, double> getModifiedTime,
        bool disableFolding)
    {
        if (disableFolding || orderedCandidates.Count <= 1)
            return orderedCandidates;

        var infos = new DocumentFamily[orderedCandidates.Count];
        var familyIndices = new Dictionary<(string Dir, string Stem, string Ext), List<int>>(orderedCandidates.Count, FamilyKeyComparer.Instance);
        for (int i = 0; i < orderedCandidates.Count; i++)
        {
            var fam = ExtractFamily(getPath(orderedCandidates[i]));
            infos[i] = fam;
            if (string.IsNullOrEmpty(fam.CanonicalStem)) continue;
            var key = (fam.ParentDir, fam.CanonicalStem, fam.Extension);
            if (!familyIndices.TryGetValue(key, out var list))
                familyIndices[key] = list = [];
            list.Add(i);
        }

        var primaryIndexForItem = new Dictionary<int, int>();
        var isDemoted = new bool[orderedCandidates.Count];
        var selectedPrimaryByFamily = new Dictionary<(string Dir, string Stem, string Ext), int>(FamilyKeyComparer.Instance);

        foreach (var kv in familyIndices)
        {
            var indices = kv.Value;
            if (indices.Count < 2) continue;
            bool anyVersionSuffix = false;
            var distinctFiles = new HashSet<long>();
            foreach (int idx in indices)
            {
                distinctFiles.Add(getFileId(orderedCandidates[idx]));
                if (infos[idx].HasVersionOrCopySuffix) anyVersionSuffix = true;
            }
            if (!anyVersionSuffix || distinctFiles.Count < 2) continue;

            double topFamilyScore = getScore(orderedCandidates[indices[0]]);
            int bestIdx = indices[0];
            for (int j = 1; j < indices.Count; j++)
            {
                int idx = indices[j];
                double score = getScore(orderedCandidates[idx]);
                if (score < topFamilyScore * 0.96) break;

                int cmpRank = infos[idx].VersionRank.CompareTo(infos[bestIdx].VersionRank);
                if (cmpRank > 0
                    || (cmpRank == 0 && getModifiedTime(orderedCandidates[idx]) > getModifiedTime(orderedCandidates[bestIdx])))
                {
                    bestIdx = idx;
                }
            }

            long primaryFileId = getFileId(orderedCandidates[bestIdx]);
            selectedPrimaryByFamily[kv.Key] = bestIdx;
            foreach (int idx in indices)
            {
                if (getFileId(orderedCandidates[idx]) != primaryFileId)
                {
                    isDemoted[idx] = true;
                }
                else
                {
                    primaryIndexForItem[idx] = bestIdx;
                }
            }
        }

        if (selectedPrimaryByFamily.Count == 0)
            return orderedCandidates;

        var primaries = new List<T>(orderedCandidates.Count);
        var demoted = new List<T>();
        var emittedPrimaryIdx = new HashSet<int>();

        // Emit elected family winners at their earliest family slot so promoting a final draft preserves top placement.
        for (int i = 0; i < orderedCandidates.Count; i++)
        {
            if (isDemoted[i])
            {
                var key = (infos[i].ParentDir, infos[i].CanonicalStem, infos[i].Extension);
                if (selectedPrimaryByFamily.TryGetValue(key, out int winIdx) && emittedPrimaryIdx.Add(winIdx))
                    primaries.Add(orderedCandidates[winIdx]);
                demoted.Add(orderedCandidates[i]);
                continue;
            }

            var fam = infos[i];
            if (!string.IsNullOrEmpty(fam.CanonicalStem)
                && selectedPrimaryByFamily.TryGetValue((fam.ParentDir, fam.CanonicalStem, fam.Extension), out int primaryIdx))
            {
                if (emittedPrimaryIdx.Add(primaryIdx))
                    primaries.Add(orderedCandidates[primaryIdx]);
                if (i != primaryIdx)
                    primaries.Add(orderedCandidates[i]);
            }
            else
            {
                primaries.Add(orderedCandidates[i]);
            }
        }

        if (demoted.Count == 0) return primaries;
        primaries.AddRange(demoted);
        return primaries;
    }

    public static IReadOnlyList<T> ApplyCrossDirectoryDuplicateFolding<T>(
        IReadOnlyList<T> orderedCandidates,
        Func<T, long> getFileId,
        Func<T, string> getPath,
        Func<T, long> getFileSize,
        Func<T, double> getScore,
        Func<T, double> getModifiedTime,
        bool disableFolding)
    {
        if (disableFolding || orderedCandidates.Count <= 1)
            return orderedCandidates;

        var groupIndices = new Dictionary<string, List<int>>(orderedCandidates.Count, StringComparer.OrdinalIgnoreCase);
        var paths = new string[orderedCandidates.Count];
        var sizes = new long[orderedCandidates.Count];
        for (int i = 0; i < orderedCandidates.Count; i++)
        {
            string p = getPath(orderedCandidates[i]);
            long sz = getFileSize(orderedCandidates[i]);
            paths[i] = p;
            sizes[i] = sz;
            if (sz <= 0) continue;
            string name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) continue;
            if (!groupIndices.TryGetValue(name, out var list))
                groupIndices[name] = list = [];
            list.Add(i);
        }

        var isDemoted = new bool[orderedCandidates.Count];
        var selectedPrimaryByGroup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in groupIndices)
        {
            var rawIndices = kv.Value;
            if (rawIndices.Count < 2) continue;

            long leaderSize = sizes[rawIndices[0]];
            var indices = new List<int>(rawIndices.Count);
            foreach (int idx in rawIndices)
            {
                long sz = sizes[idx];
                if (Math.Abs(sz - leaderSize) <= Math.Max(sz, leaderSize) * 0.05)
                    indices.Add(idx);
            }
            if (indices.Count < 2) continue;

            var distinctFiles = new HashSet<long>();
            var distinctDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (int idx in indices)
            {
                distinctFiles.Add(getFileId(orderedCandidates[idx]));
                distinctDirs.Add(Path.GetDirectoryName(paths[idx]) ?? string.Empty);
            }
            if (distinctFiles.Count < 2 || distinctDirs.Count < 2) continue;

            double topGroupScore = getScore(orderedCandidates[indices[0]]);
            int bestIdx = indices[0];
            double bestAuth = Stage2Rescorer.ComputePathAuthority(paths[bestIdx], string.Empty, false);
            for (int j = 1; j < indices.Count; j++)
            {
                int idx = indices[j];
                double score = getScore(orderedCandidates[idx]);
                if (score < topGroupScore * 0.92) break;

                double auth = Stage2Rescorer.ComputePathAuthority(paths[idx], string.Empty, false);
                int cmpAuth = auth.CompareTo(bestAuth);
                if (cmpAuth > 0)
                {
                    bestIdx = idx;
                    bestAuth = auth;
                    continue;
                }
                if (cmpAuth < 0) continue;

                int cmpScore = score.CompareTo(getScore(orderedCandidates[bestIdx]));
                if (cmpScore > 0)
                {
                    bestIdx = idx;
                    continue;
                }
                if (cmpScore < 0) continue;

                int cmpMtime = getModifiedTime(orderedCandidates[idx]).CompareTo(getModifiedTime(orderedCandidates[bestIdx]));
                if (cmpMtime > 0 || (cmpMtime == 0 && paths[idx].Length < paths[bestIdx].Length))
                    bestIdx = idx;
            }

            long primaryFileId = getFileId(orderedCandidates[bestIdx]);
            selectedPrimaryByGroup[kv.Key] = bestIdx;
            foreach (int idx in indices)
            {
                if (getFileId(orderedCandidates[idx]) != primaryFileId)
                    isDemoted[idx] = true;
            }
        }

        if (selectedPrimaryByGroup.Count == 0)
            return orderedCandidates;

        var primaries = new List<T>(orderedCandidates.Count);
        var demoted = new List<T>();
        var emittedPrimaryIdx = new HashSet<int>();

        for (int i = 0; i < orderedCandidates.Count; i++)
        {
            long sz = sizes[i];
            string name = sz > 0 ? Path.GetFileName(paths[i]) : string.Empty;
            bool hasGroup = sz > 0 && !string.IsNullOrEmpty(name) && selectedPrimaryByGroup.TryGetValue(name, out int pIdx)
                && Math.Abs(sz - sizes[pIdx]) <= Math.Max(sz, sizes[pIdx]) * 0.05;

            if (isDemoted[i])
            {
                if (hasGroup && selectedPrimaryByGroup.TryGetValue(name, out int winIdx) && emittedPrimaryIdx.Add(winIdx))
                    primaries.Add(orderedCandidates[winIdx]);
                demoted.Add(orderedCandidates[i]);
                continue;
            }

            if (hasGroup && selectedPrimaryByGroup.TryGetValue(name, out int primaryIdx))
            {
                if (emittedPrimaryIdx.Add(primaryIdx))
                    primaries.Add(orderedCandidates[primaryIdx]);
                if (i != primaryIdx)
                    primaries.Add(orderedCandidates[i]);
            }
            else
            {
                primaries.Add(orderedCandidates[i]);
            }
        }

        if (demoted.Count == 0) return primaries;
        primaries.AddRange(demoted);
        return primaries;
    }

    private static bool TryStrip(Regex regex, ref string stem, out Match match)
    {
        match = regex.Match(stem);
        if (!match.Success) return false;
        var candidate = stem[..match.Index].TrimEnd(' ', '_', '-', '.');
        if (candidate.Length < 2) return false;
        stem = candidate;
        return true;
    }

    private static int ParseRevisionToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return 2;
        if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return n;
        return token switch
        {
            "一" => 1, "二" => 2, "三" => 3, "四" => 4, "五" => 5,
            "六" => 6, "七" => 7, "八" => 8, "九" => 9, "十" => 10,
            _ => 2
        };
    }

    private sealed class FamilyKeyComparer : IEqualityComparer<(string Dir, string Stem, string Ext)>
    {
        public static readonly FamilyKeyComparer Instance = new();
        public bool Equals((string Dir, string Stem, string Ext) x, (string Dir, string Stem, string Ext) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Dir, y.Dir)
            && StringComparer.Ordinal.Equals(x.Stem, y.Stem)
            && StringComparer.OrdinalIgnoreCase.Equals(x.Ext, y.Ext);

        public int GetHashCode((string Dir, string Stem, string Ext) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Dir),
                StringComparer.Ordinal.GetHashCode(obj.Stem),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Ext));
    }
}

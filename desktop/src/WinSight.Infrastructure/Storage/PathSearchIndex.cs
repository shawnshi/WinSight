using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using WinSight.Core;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Storage;

/// <summary>
/// Immutable per-snapshot inverted n-gram index over file names and deduplicated ancestor directories,
/// eliminating O(F) linear path normalization and directory-tree walks on every query.
/// </summary>
internal sealed class PathSearchIndex
{
    internal readonly record struct FileEntry(
        IndexedFile File,
        string FileName,
        string NormFileNameLower,
        string NormStemLower,
        int DirId);

    internal readonly record struct DirEntry(
        string Dir,
        string NormDirLower,
        string NormLeafLower,
        double MaxMtime,
        int DirectFileStart,
        int DirectFileCount);

    private readonly FileEntry[] files;
    private readonly DirEntry[] dirs;
    private readonly int[] dirDirectFileIndices;
    private readonly Dictionary<long, int> fileIndexById;
    private readonly Dictionary<ulong, int[]> fileNamePostings;
    private readonly Dictionary<ulong, int[]> dirPostings;

    internal int FileCount => files.Length;

    private PathSearchIndex(
        FileEntry[] files,
        DirEntry[] dirs,
        int[] dirDirectFileIndices,
        Dictionary<long, int> fileIndexById,
        Dictionary<ulong, int[]> fileNamePostings,
        Dictionary<ulong, int[]> dirPostings)
    {
        this.files = files;
        this.dirs = dirs;
        this.dirDirectFileIndices = dirDirectFileIndices;
        this.fileIndexById = fileIndexById;
        this.fileNamePostings = fileNamePostings;
        this.dirPostings = dirPostings;
    }

    internal static PathSearchIndex Build(IReadOnlyDictionary<long, IndexedFile> headers)
    {
        int n = headers.Count;
        var fileEntries = new FileEntry[n];
        var idToIdx = new Dictionary<long, int>(n);

        var dirMap = new Dictionary<string, int>(Math.Max(16, n / 4), StringComparer.OrdinalIgnoreCase);
        var dirPaths = new List<string>(Math.Max(16, n / 4));
        var dirMaxMtime = new List<double>(Math.Max(16, n / 4));
        var dirDirectLists = new List<List<int>>(Math.Max(16, n / 4));

        int GetOrAddDir(string dir, double mtime, bool walkAncestors)
        {
            if (dirMap.TryGetValue(dir, out int existing))
            {
                if (mtime > dirMaxMtime[existing]) dirMaxMtime[existing] = mtime;
                if (walkAncestors)
                {
                    var cur = Path.GetDirectoryName(dir);
                    while (!string.IsNullOrEmpty(cur))
                    {
                        if (dirMap.TryGetValue(cur, out int ancId))
                        {
                            if (mtime > dirMaxMtime[ancId]) dirMaxMtime[ancId] = mtime;
                            else break; // Ancestors already >= mtime if this ancestor >= mtime? Careful: only if invariant holds; safest is check!
                        }
                        else
                        {
                            ancId = dirPaths.Count;
                            dirMap[cur] = ancId;
                            dirPaths.Add(cur);
                            dirMaxMtime.Add(mtime);
                            dirDirectLists.Add([]);
                        }
                        var p = Path.GetDirectoryName(cur);
                        if (string.IsNullOrEmpty(p) || string.Equals(p, cur, StringComparison.OrdinalIgnoreCase)) break;
                        cur = p;
                    }
                }
                return existing;
            }

            int id = dirPaths.Count;
            dirMap[dir] = id;
            dirPaths.Add(dir);
            dirMaxMtime.Add(mtime);
            dirDirectLists.Add([]);

            if (walkAncestors)
            {
                var cur = Path.GetDirectoryName(dir);
                while (!string.IsNullOrEmpty(cur))
                {
                    if (dirMap.TryGetValue(cur, out int ancId))
                    {
                        if (mtime > dirMaxMtime[ancId]) dirMaxMtime[ancId] = mtime;
                    }
                    else
                    {
                        ancId = dirPaths.Count;
                        dirMap[cur] = ancId;
                        dirPaths.Add(cur);
                        dirMaxMtime.Add(mtime);
                        dirDirectLists.Add([]);
                    }
                    var p = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(p) || string.Equals(p, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = p;
                }
            }
            return id;
        }

        var rawFiles = new IndexedFile[n];
        var fileDirIds = new int[n];
        int fIdx = 0;
        foreach (var kv in headers)
        {
            var f = kv.Value;
            string dir = Path.GetDirectoryName(f.Path) ?? "";
            int dirId = -1;
            if (dir.Length > 0)
            {
                dirId = GetOrAddDir(dir, f.ModifiedTime, walkAncestors: true);
                dirDirectLists[dirId].Add(fIdx);
            }
            rawFiles[fIdx] = f;
            fileDirIds[fIdx] = dirId;
            idToIdx[f.Id] = fIdx;
            fIdx++;
        }

        int dirCount = dirPaths.Count;
        var dirEntries = new DirEntry[dirCount];
        var dirOffsets = new int[dirCount];
        int totalDirectRefs = 0;
        for (int d = 0; d < dirCount; d++)
        {
            dirOffsets[d] = totalDirectRefs;
            totalDirectRefs += dirDirectLists[d].Count;
        }
        var flatDirectFiles = new int[totalDirectRefs];
        for (int d = 0; d < dirCount; d++)
        {
            dirDirectLists[d].CopyTo(flatDirectFiles, dirOffsets[d]);
        }

        void BuildDirEntry(int d)
        {
            var dPath = dirPaths[d];
            string leaf = Path.GetFileName(dPath);
            string normDir = dPath.Length == 0 ? "" : SearchText.Normalize(dPath).ToLowerInvariant();
            string normLeaf = leaf.Length == 0 ? "" : SearchText.Normalize(leaf).ToLowerInvariant();
            dirEntries[d] = new DirEntry(dPath, normDir, normLeaf, dirMaxMtime[d], dirOffsets[d], dirDirectLists[d].Count);
        }
        if (dirCount >= 256)
            Parallel.For(0, dirCount, BuildDirEntry);
        else
            for (int d = 0; d < dirCount; d++) BuildDirEntry(d);

        void BuildFileEntry(int i)
        {
            var f = rawFiles[i];
            int dirId = fileDirIds[i];
            string fileName = Path.GetFileName(f.Path);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string normFileName = fileName.Length == 0 ? "" : SearchText.Normalize(fileName).ToLowerInvariant();
            string normStem = stem.Length == 0 ? "" : SearchText.Normalize(stem).ToLowerInvariant();
            fileEntries[i] = new FileEntry(f, fileName, normFileName, normStem, dirId);
        }
        if (n >= 2048)
            Parallel.For(0, n, BuildFileEntry);
        else
            for (int i = 0; i < n; i++) BuildFileEntry(i);

        static Dictionary<ulong, int[]> BuildPostings(int count, Func<int, string> selector)
        {
            if (count == 0) return new Dictionary<ulong, int[]>();
            if (count < 2048)
            {
                var map = new Dictionary<ulong, List<int>>(Math.Max(64, count));
                var keys = new HashSet<ulong>();
                for (int i = 0; i < count; i++)
                {
                    keys.Clear();
                    ExtractGramKeys(selector(i), keys);
                    foreach (ulong k in keys)
                    {
                        if (!map.TryGetValue(k, out var list))
                            map[k] = list = new List<int>(4);
                        list.Add(i);
                    }
                }
                var seqResult = new Dictionary<ulong, int[]>(map.Count);
                foreach (var kv in map) seqResult[kv.Key] = kv.Value.ToArray();
                return seqResult;
            }

            int workers = Math.Clamp(Environment.ProcessorCount, 2, 16);
            int chunk = (count + workers - 1) / workers;
            var partials = new Dictionary<ulong, List<int>>[workers];
            Parallel.For(0, workers, w =>
            {
                int start = w * chunk;
                int end = Math.Min(count, start + chunk);
                if (start >= end) return;
                var localMap = new Dictionary<ulong, List<int>>(Math.Max(64, (end - start) * 2));
                var keys = new HashSet<ulong>();
                for (int i = start; i < end; i++)
                {
                    keys.Clear();
                    ExtractGramKeys(selector(i), keys);
                    foreach (ulong k in keys)
                    {
                        if (!localMap.TryGetValue(k, out var list))
                            localMap[k] = list = new List<int>(4);
                        list.Add(i);
                    }
                }
                partials[w] = localMap;
            });

            var totalCounts = new Dictionary<ulong, int>(Math.Max(64, count));
            foreach (var p in partials)
            {
                if (p is null) continue;
                foreach (var kv in p)
                {
                    ref int total = ref CollectionsMarshal.GetValueRefOrAddDefault(totalCounts, kv.Key, out _);
                    total += kv.Value.Count;
                }
            }

            var merged = new Dictionary<ulong, int[]>(totalCounts.Count);
            var writeOffsets = new Dictionary<ulong, int>(totalCounts.Count);
            foreach (var kv in totalCounts)
            {
                merged[kv.Key] = new int[kv.Value];
                writeOffsets[kv.Key] = 0;
            }

            foreach (var p in partials)
            {
                if (p is null) continue;
                foreach (var kv in p)
                {
                    var arr = merged[kv.Key];
                    ref int pos = ref CollectionsMarshal.GetValueRefOrAddDefault(writeOffsets, kv.Key, out _);
                    kv.Value.CopyTo(arr, pos);
                    pos += kv.Value.Count;
                }
            }
            return merged;
        }

        var fnPostings = BuildPostings(n, i => fileEntries[i].NormFileNameLower);
        var dirPostingsFinal = BuildPostings(dirCount, d => dirEntries[d].NormDirLower);

        return new PathSearchIndex(fileEntries, dirEntries, flatDirectFiles, idToIdx, fnPostings, dirPostingsFinal);
    }

    private const ulong TagUnigram = 1UL << 56;
    private const ulong TagBigram = 2UL << 56;
    private const ulong TagTrigram = 3UL << 56;

    private static bool IsCjkChar(char c) => c is >= '\u3040' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' or >= '\uac00' and <= '\ud7af';

    private static void ExtractGramKeys(string normLower, HashSet<ulong> keys)
    {
        int len = normLower.Length;
        for (int i = 0; i < len; i++)
        {
            char c0 = normLower[i];
            if (IsCjkChar(c0))
            {
                keys.Add(TagUnigram | c0);
                if (i + 1 < len)
                {
                    char c1 = normLower[i + 1];
                    keys.Add(TagBigram | ((ulong)c0 << 16) | c1);
                }
            }
            if (i + 2 < len)
            {
                ulong tri = TagTrigram | ((ulong)c0 << 32) | ((ulong)normLower[i + 1] << 16) | normLower[i + 2];
                keys.Add(tri);
            }
        }
    }

    private static bool TryPickBestKeyForTerm(string termLower, Dictionary<ulong, int[]> postings, out int[]? postingList)
    {
        postingList = null;
        int len = termLower.Length;
        if (len == 0) return false;

        int bestLen = int.MaxValue;
        bool foundAny = false;

        // First try 3-char trigrams across the term
        for (int i = 0; i + 2 < len; i++)
        {
            ulong tri = TagTrigram | ((ulong)termLower[i] << 32) | ((ulong)termLower[i + 1] << 16) | termLower[i + 2];
            if (!postings.TryGetValue(tri, out var list))
            {
                postingList = [];
                return true; // Guaranteed 0 matches
            }
            foundAny = true;
            if (list.Length < bestLen)
            {
                bestLen = list.Length;
                postingList = list;
            }
        }

        // Also check CJK bigrams and unigrams (so 1-2 char CJK terms hit the index, and rare CJK bigrams tighten the filter)
        for (int i = 0; i < len; i++)
        {
            char c0 = termLower[i];
            if (!IsCjkChar(c0)) continue;
            if (i + 1 < len)
            {
                ulong bi = TagBigram | ((ulong)c0 << 16) | termLower[i + 1];
                if (!postings.TryGetValue(bi, out var list))
                {
                    postingList = [];
                    return true;
                }
                foundAny = true;
                if (list.Length < bestLen)
                {
                    bestLen = list.Length;
                    postingList = list;
                }
            }
            else if (len == 1)
            {
                ulong uni = TagUnigram | c0;
                if (!postings.TryGetValue(uni, out var list))
                {
                    postingList = [];
                    return true;
                }
                foundAny = true;
                if (list.Length < bestLen)
                {
                    bestLen = list.Length;
                    postingList = list;
                }
            }
        }

        return foundAny;
    }

    private static int[]? IntersectTerms(string[] lowerTerms, Dictionary<ulong, int[]> postings)
    {
        var lists = new List<int[]>(lowerTerms.Length);
        foreach (var term in lowerTerms)
        {
            if (!TryPickBestKeyForTerm(term, postings, out var list))
                continue; // Term has <3 non-CJK chars; verified via full substring check on candidates
            if (list is { Length: 0 })
                return [];
            lists.Add(list!);
        }
        if (lists.Count == 0) return null; // No indexed n-gram constraints -> fallback scan
        if (lists.Count == 1) return lists[0];

        lists.Sort(static (a, b) => a.Length.CompareTo(b.Length));
        var current = lists[0];
        var buffer = new List<int>(current.Length);
        for (int l = 1; l < lists.Count; l++)
        {
            buffer.Clear();
            IntersectSorted(current, lists[l], buffer);
            if (buffer.Count == 0) return [];
            current = buffer.ToArray();
        }
        return current;
    }

    private static void IntersectSorted(int[] a, int[] b, List<int> output)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            int va = a[i], vb = b[j];
            if (va == vb)
            {
                output.Add(va);
                i++;
                j++;
            }
            else if (va < vb)
            {
                i++;
            }
            else
            {
                j++;
            }
        }
    }

    internal List<(string Dir, int Tier, int Length, double Mtime)> QueryFolders(
        IReadOnlyDictionary<long, IndexedFile> scopedFiles,
        bool isFullScope,
        string[] terms,
        string normPlanTextFolder,
        DocumentSearchQuery plan,
        string? root,
        Func<string, bool>? authorize,
        CancellationToken ct)
    {
        var lowerTerms = new string[terms.Length];
        for (int i = 0; i < terms.Length; i++) lowerTerms[i] = terms[i].ToLowerInvariant();
        string normPlanLower = normPlanTextFolder.ToLowerInvariant();

        string? normRoot = root?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? normRootSlash = normRoot is null ? null : normRoot + Path.DirectorySeparatorChar;
        string? normRootAlt = normRoot is null ? null : normRoot + Path.AltDirectorySeparatorChar;

        int[]? candidates = lowerTerms.Length > 0 ? IntersectTerms(lowerTerms, dirPostings) : null;
        var matched = new List<(string Dir, int Tier, int Length, double Mtime)>();

        bool DirInScope(in DirEntry d, out double mtime)
        {
            mtime = d.MaxMtime;
            if (normRoot is not null)
            {
                if (!d.Dir.Equals(normRoot, StringComparison.OrdinalIgnoreCase)
                    && !d.Dir.StartsWith(normRootSlash!, StringComparison.OrdinalIgnoreCase)
                    && !d.Dir.StartsWith(normRootAlt!, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            if (authorize is not null && !authorize(d.Dir)) return false;
            if (!isFullScope && scopedFiles.Count < files.Length)
            {
                // Verify at least one scoped file sits in or below this directory and compute exact max mtime.
                double bestMtime = double.MinValue;
                bool any = false;
                var dirSlash = Path.EndsInDirectorySeparator(d.Dir) ? d.Dir : d.Dir + Path.DirectorySeparatorChar;
                var dirAlt = d.Dir.EndsWith(Path.AltDirectorySeparatorChar) ? d.Dir : d.Dir + Path.AltDirectorySeparatorChar;
                for (int i = 0; i < d.DirectFileCount; i++)
                {
                    var fe = files[dirDirectFileIndices[d.DirectFileStart + i]];
                    if (scopedFiles.ContainsKey(fe.File.Id))
                    {
                        any = true;
                        if (fe.File.ModifiedTime > bestMtime) bestMtime = fe.File.ModifiedTime;
                    }
                }
                foreach (var sf in scopedFiles.Values)
                {
                    if (sf.Path.StartsWith(dirSlash, StringComparison.OrdinalIgnoreCase)
                        || sf.Path.StartsWith(dirAlt, StringComparison.OrdinalIgnoreCase))
                    {
                        any = true;
                        if (sf.ModifiedTime > bestMtime) bestMtime = sf.ModifiedTime;
                    }
                }
                if (!any) return false;
                mtime = bestMtime;
            }
            return true;
        }

        void EvalDir(int dIdx)
        {
            ct.ThrowIfCancellationRequested();
            ref readonly var d = ref dirs[dIdx];
            if (lowerTerms.Length > 0)
            {
                for (int t = 0; t < lowerTerms.Length; t++)
                    if (!d.NormDirLower.Contains(lowerTerms[t], StringComparison.Ordinal))
                        return;
            }
            var probeFile = d.Dir + Path.DirectorySeparatorChar + "_";
            if (!plan.FolderLiteralsMatch(probeFile)) return;
            if (!DirInScope(in d, out double mtime)) return;

            int tier = normPlanLower.Length == 0 ? 3
                : d.NormLeafLower.Equals(normPlanLower, StringComparison.Ordinal) ? 0
                : d.NormLeafLower.StartsWith(normPlanLower, StringComparison.Ordinal) ? 1
                : d.NormLeafLower.Contains(normPlanLower, StringComparison.Ordinal) ? 2 : 3;
            matched.Add((d.Dir, tier, d.Dir.Length, mtime));
        }

        if (candidates is not null)
        {
            for (int i = 0; i < candidates.Length; i++) EvalDir(candidates[i]);
        }
        else
        {
            for (int dIdx = 0; dIdx < dirs.Length; dIdx++) EvalDir(dIdx);
        }

        matched.Sort(static (a, b) =>
        {
            int cmp = a.Tier.CompareTo(b.Tier);
            if (cmp != 0) return cmp;
            cmp = a.Length.CompareTo(b.Length);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Dir, b.Dir);
        });
        return matched;
    }

    internal IReadOnlyDictionary<long, IndexedFile> FilterScope(
        IReadOnlyDictionary<long, IndexedFile> authorizedFiles,
        bool allAuthorized,
        string? kind,
        string? root)
    {
        if (kind is null && root is null)
            return authorizedFiles;

        if (root is null)
        {
            var kindFiltered = new Dictionary<long, IndexedFile>(Math.Min(authorizedFiles.Count, 256));
            foreach (var f in authorizedFiles.Values)
            {
                if (f.Kind == kind)
                    kindFiltered[f.Id] = f;
            }
            return kindFiltered;
        }

        string normRootForward = root.Replace('\\', '/').TrimEnd('/');
        string normRootBack = normRootForward.Replace('/', '\\');
        string slashFwd = normRootForward + "/";
        string slashBack = normRootBack + "\\";

        var result = new Dictionary<long, IndexedFile>(Math.Min(authorizedFiles.Count, 256));
        for (int dIdx = 0; dIdx < dirs.Length; dIdx++)
        {
            ref readonly var d = ref dirs[dIdx];
            if (d.DirectFileCount == 0) continue;
            string dir = d.Dir;
            bool dirMatch = dir.Equals(normRootBack, StringComparison.OrdinalIgnoreCase)
                || dir.Equals(normRootForward, StringComparison.OrdinalIgnoreCase)
                || dir.StartsWith(slashBack, StringComparison.OrdinalIgnoreCase)
                || dir.StartsWith(slashFwd, StringComparison.OrdinalIgnoreCase);
            if (!dirMatch) continue;

            for (int j = 0; j < d.DirectFileCount; j++)
            {
                ref readonly var fe = ref files[dirDirectFileIndices[d.DirectFileStart + j]];
                if (kind is not null && fe.File.Kind != kind) continue;
                if (!allAuthorized && !authorizedFiles.ContainsKey(fe.File.Id)) continue;
                result[fe.File.Id] = fe.File;
            }
        }
        return result;
    }

    internal void QueryFilenamesAndFolders(
        IReadOnlyDictionary<long, IndexedFile> scopedFiles,
        bool isFullScope,
        string[] terms,
        string normPlanText,
        DocumentSearchQuery plan,
        List<(IndexedFile File, string Name, int Tier, int Length)> filenameMatches,
        List<(IndexedFile File, int Tier, int DirLength)> folderMatches,
        CancellationToken ct)
    {
        if (terms.Length == 0) return;

        var lowerTerms = new string[terms.Length];
        for (int i = 0; i < terms.Length; i++) lowerTerms[i] = terms[i].ToLowerInvariant();
        string normPlanLower = normPlanText.ToLowerInvariant();

        bool ContainsTermsLower(string normLower)
        {
            if (normLower.Length == 0) return false;
            bool all = true;
            for (int t = 0; t < lowerTerms.Length; t++)
            {
                if (!normLower.Contains(lowerTerms[t], StringComparison.Ordinal))
                {
                    all = false;
                    break;
                }
            }
            if (all) return true;
            return normPlanLower.Length > 0 && normLower.Contains(normPlanLower, StringComparison.Ordinal);
        }

        int FilenameRankTier(string normStemLower)
        {
            if (normPlanLower.Length == 0) return 3;
            if (normStemLower.Equals(normPlanLower, StringComparison.Ordinal)) return 0;
            if (normStemLower.StartsWith(normPlanLower, StringComparison.Ordinal)) return 1;
            if (normStemLower.Contains(normPlanLower, StringComparison.Ordinal)) return 2;
            return 3;
        }

        // 1. Directory matches (deduplicated once per directory instead of per file)
        var dirMatchedMap = new Dictionary<int, (int Tier, int DirLength)>();
        int[]? dirCandidates = IntersectTerms(lowerTerms, dirPostings);

        void EvalDirMatch(int dIdx)
        {
            ref readonly var d = ref dirs[dIdx];
            if (!ContainsTermsLower(d.NormDirLower)) return;
            int tier = 3;
            if (normPlanLower.Length > 0)
            {
                tier = d.NormLeafLower.Equals(normPlanLower, StringComparison.Ordinal) ? 0
                    : d.NormLeafLower.Contains(normPlanLower, StringComparison.Ordinal) ? 1
                    : d.NormDirLower.Contains(normPlanLower, StringComparison.Ordinal) ? 2 : 3;
            }
            dirMatchedMap[dIdx] = (tier, d.Dir.Length);
        }

        if (dirCandidates is not null)
        {
            for (int i = 0; i < dirCandidates.Length; i++) EvalDirMatch(dirCandidates[i]);
            // Note: If terms.Length > 1, could normPlanLower match when IntersectTerms(lowerTerms) missed?
            // All words in lowerTerms come from plan.Text, so normPlanLower contains every non-CJK/CJK word except CJK bigrams;
            // CJK bigrams are substrings of normPlanLower too. Thus dirCandidates is a guaranteed superset!
        }
        else
        {
            for (int dIdx = 0; dIdx < dirs.Length; dIdx++) EvalDirMatch(dIdx);
        }

        // Emit folderMatches for all direct files inside matched directories (filtered by scope, FolderLiteralsMatch, and plan.Matches)
        foreach (var kv in dirMatchedMap)
        {
            ct.ThrowIfCancellationRequested();
            ref readonly var d = ref dirs[kv.Key];
            if (d.DirectFileCount == 0) continue;
            // FolderLiteralsMatch depends only on directory path, check once per dir!
            if (!plan.FolderLiteralsMatch(d.Dir + Path.DirectorySeparatorChar + "_")) continue;
            for (int j = 0; j < d.DirectFileCount; j++)
            {
                int fIdx = dirDirectFileIndices[d.DirectFileStart + j];
                ref readonly var fe = ref files[fIdx];
                if (!isFullScope && !scopedFiles.ContainsKey(fe.File.Id)) continue;
                if (!plan.Matches(fe.File.Path, fe.File.Info, null)) continue;
                folderMatches.Add((fe.File, kv.Value.Tier, kv.Value.DirLength));
            }
        }

        // 2. Filename matches:
        // Case A: ContainsTerms(fileName) -> must match ALL terms (or normPlanLower) inside fileName.
        // Case B: terms.Length > 1 && terms.Any(t in fileName) && ContainsTerms(file.Path).
        var evaluatedFileIndices = new HashSet<int>();
        void EvalFileCandidate(int fIdx)
        {
            if (!evaluatedFileIndices.Add(fIdx)) return;
            ct.ThrowIfCancellationRequested();
            ref readonly var fe = ref files[fIdx];
            if (!isFullScope && !scopedFiles.ContainsKey(fe.File.Id)) return;

            bool nameHit = ContainsTermsLower(fe.NormFileNameLower);
            if (!nameHit && lowerTerms.Length > 1)
            {
                bool anyInName = false;
                for (int t = 0; t < lowerTerms.Length; t++)
                {
                    if (fe.NormFileNameLower.Contains(lowerTerms[t], StringComparison.Ordinal))
                    {
                        anyInName = true;
                        break;
                    }
                }
                if (anyInName)
                {
                    string normPath = SearchText.Normalize(fe.File.Path).ToLowerInvariant();
                    nameHit = ContainsTermsLower(normPath);
                }
            }
            if (!nameHit) return;
            if (!plan.PathLiteralsMatch(fe.File.Path)) return;
            if (!plan.Matches(fe.File.Path, fe.File.Info, null)) return;

            filenameMatches.Add((fe.File, fe.FileName, FilenameRankTier(fe.NormStemLower), fe.NormStemLower.Length));
        }

        if (lowerTerms.Length == 1)
        {
            int[]? fnCandidates = IntersectTerms(lowerTerms, fileNamePostings);
            if (fnCandidates is not null)
            {
                for (int i = 0; i < fnCandidates.Length; i++) EvalFileCandidate(fnCandidates[i]);
            }
            else
            {
                for (int fIdx = 0; fIdx < files.Length; fIdx++) EvalFileCandidate(fIdx);
            }
        }
        else
        {
            // Case A: all terms in fileName
            int[]? fnAllCandidates = IntersectTerms(lowerTerms, fileNamePostings);
            if (fnAllCandidates is not null)
            {
                for (int i = 0; i < fnAllCandidates.Length; i++) EvalFileCandidate(fnAllCandidates[i]);
            }

            // Case B: any term in fileName + remaining terms in file.Path
            // Pick a pivot term t with the smallest union(fileNamePostings[t], filesInDir(dirPostings[t])).
            int bestTerm = -1;
            int bestEstCost = int.MaxValue;
            int[]? bestFnList = null;
            int[]? bestDirList = null;
            bool impossible = false;

            for (int t = 0; t < lowerTerms.Length; t++)
            {
                bool hasFn = TryPickBestKeyForTerm(lowerTerms[t], fileNamePostings, out var fnL);
                bool hasDir = TryPickBestKeyForTerm(lowerTerms[t], dirPostings, out var dirL);
                if (!hasFn || !hasDir) continue;
                int fnCount = fnL!.Length;
                int dirFileEst = 0;
                for (int k = 0; k < dirL!.Length && dirFileEst <= bestEstCost; k++)
                    dirFileEst += dirs[dirL[k]].DirectFileCount;
                int total = fnCount + dirFileEst;
                if (total == 0)
                {
                    impossible = true;
                    break;
                }
                if (total < bestEstCost)
                {
                    bestEstCost = total;
                    bestTerm = t;
                    bestFnList = fnL;
                    bestDirList = dirL;
                }
            }

            if (!impossible)
            {
                if (bestTerm >= 0 && bestEstCost < files.Length / 2)
                {
                    for (int i = 0; i < bestFnList!.Length; i++) EvalFileCandidate(bestFnList[i]);
                    for (int k = 0; k < bestDirList!.Length; k++)
                    {
                        ref readonly var d = ref dirs[bestDirList[k]];
                        for (int j = 0; j < d.DirectFileCount; j++)
                            EvalFileCandidate(dirDirectFileIndices[d.DirectFileStart + j]);
                    }
                }
                else
                {
                    // Fallback: union of fileNamePostings across terms (any term must appear in fileName for Case B!)
                    bool canUseFnUnion = true;
                    var unionTermLists = new int[lowerTerms.Length][];
                    int unionSum = 0;
                    for (int t = 0; t < lowerTerms.Length; t++)
                    {
                        if (!TryPickBestKeyForTerm(lowerTerms[t], fileNamePostings, out var fnL))
                        {
                            canUseFnUnion = false;
                            break;
                        }
                        unionTermLists[t] = fnL!;
                        unionSum += fnL!.Length;
                    }
                    if (canUseFnUnion && unionSum < files.Length)
                    {
                        for (int t = 0; t < lowerTerms.Length; t++)
                        {
                            var list = unionTermLists[t];
                            for (int i = 0; i < list.Length; i++) EvalFileCandidate(list[i]);
                        }
                    }
                    else
                    {
                        for (int fIdx = 0; fIdx < files.Length; fIdx++) EvalFileCandidate(fIdx);
                    }
                }
            }
        }

        filenameMatches.Sort(static (a, b) =>
        {
            int cmp = a.Tier.CompareTo(b.Tier);
            if (cmp != 0) return cmp;
            cmp = a.Length.CompareTo(b.Length);
            return cmp != 0 ? cmp : a.File.Id.CompareTo(b.File.Id);
        });
        folderMatches.Sort(static (a, b) =>
        {
            int cmp = a.Tier.CompareTo(b.Tier);
            if (cmp != 0) return cmp;
            cmp = a.DirLength.CompareTo(b.DirLength);
            return cmp != 0 ? cmp : a.File.Id.CompareTo(b.File.Id);
        });
    }
}

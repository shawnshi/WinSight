using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using WinSight.Core;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Storage;

/// <summary>
/// Immutable per-snapshot inverted n-gram index over file names and deduplicated ancestor directories,
/// eliminating O(F) linear path normalization and directory-tree walks on every query.
/// </summary>
internal sealed class PathSearchIndex
{
    private const uint PathBinMagic = 0x42505357; // "WSPB"
    private const uint PathBinEndMagic = 0x45425057; // "WPBE"
    private const int PathBinVersion = 1;

    internal readonly record struct FileEntry(
        IndexedFile File,
        string FileName,
        string NormFileNameLower,
        int DirIndex);

    internal readonly record struct DirEntry(
        string Dir,
        string NormDirLower,
        string NormLeafLower,
        double MaxMtime,
        int DirectFileStart,
        int DirectFileCount);

    internal readonly struct CompactPostingTable
    {
        private readonly ulong[] keys;
        private readonly int[] offsets;
        private readonly int[] postings;

        internal ulong[] Keys => keys;
        internal int[] Offsets => offsets;
        internal int[] Postings => postings;

        internal CompactPostingTable(ulong[] keys, int[] offsets, int[] postings)
        {
            this.keys = keys;
            this.offsets = offsets;
            this.postings = postings;
        }

        internal bool TryGetSlice(ulong key, out int start, out int length)
        {
            int idx = Array.BinarySearch(keys, key);
            if (idx < 0)
            {
                start = 0;
                length = 0;
                return false;
            }
            start = offsets[idx];
            length = offsets[idx + 1] - start;
            return true;
        }

        internal ReadOnlySpan<int> GetSpan(int start, int length) => postings.AsSpan(start, length);
    }

    private readonly FileEntry[] files;
    private readonly DirEntry[] dirs;
    private readonly int[] dirDirectFileIndices;
    private readonly CompactPostingTable fileNamePostings;
    private readonly CompactPostingTable dirPostings;

    internal int FileCount => files.Length;

    private PathSearchIndex(
        FileEntry[] files,
        DirEntry[] dirs,
        int[] dirDirectFileIndices,
        CompactPostingTable fileNamePostings,
        CompactPostingTable dirPostings)
    {
        this.files = files;
        this.dirs = dirs;
        this.dirDirectFileIndices = dirDirectFileIndices;
        this.fileNamePostings = fileNamePostings;
        this.dirPostings = dirPostings;
    }

    internal static PathSearchIndex Build(IReadOnlyDictionary<long, IndexedFile> headers)
    {
        int n = headers.Count;
        var fileEntries = new FileEntry[n];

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
            fileDirIds[fIdx] = dirId;
            rawFiles[fIdx] = f;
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
            string normDir = dPath.Length == 0 ? "" : SearchText.NormalizeLowerFast(dPath);
            string normLeaf = leaf.Length == 0 ? "" : SearchText.NormalizeLowerFast(leaf);
            dirEntries[d] = new DirEntry(dPath, normDir, normLeaf, dirMaxMtime[d], dirOffsets[d], dirDirectLists[d].Count);
        }
        if (dirCount >= 256)
            Parallel.For(0, dirCount, BuildDirEntry);
        else
            for (int d = 0; d < dirCount; d++) BuildDirEntry(d);

        void BuildFileEntry(int i)
        {
            var f = rawFiles[i];
            string fileName = Path.GetFileName(f.Path);
            string normLower = fileName.Length == 0 ? "" : SearchText.NormalizeLowerFast(fileName);
            if (string.Equals(normLower, fileName, StringComparison.Ordinal))
                normLower = fileName;
            fileEntries[i] = new FileEntry(f, fileName, normLower, fileDirIds[i]);
        }
        if (n >= 2048)
            Parallel.For(0, n, BuildFileEntry);
        else
            for (int i = 0; i < n; i++) BuildFileEntry(i);

        static CompactPostingTable BuildPostings(int count, Func<int, string> selector)
        {
            if (count == 0) return new CompactPostingTable([], [0], []);
            if (count < 2048)
            {
                var map = new Dictionary<ulong, List<int>>(Math.Max(64, count));
                ulong[] scratch = new ulong[256];
                int totalRefs = 0;
                for (int i = 0; i < count; i++)
                {
                    int uniqueCount = ExtractSortedUniqueGramKeys(selector(i), ref scratch);
                    for (int k = 0; k < uniqueCount; k++)
                    {
                        ulong key = scratch[k];
                        if (!map.TryGetValue(key, out var list))
                            map[key] = list = new List<int>(4);
                        list.Add(i);
                        totalRefs++;
                    }
                }
                var sortedKeys = new ulong[map.Count];
                int kIdx = 0;
                foreach (ulong k in map.Keys) sortedKeys[kIdx++] = k;
                Array.Sort(sortedKeys);
                var offsets = new int[sortedKeys.Length + 1];
                var flat = new int[totalRefs];
                int cursor = 0;
                for (int i = 0; i < sortedKeys.Length; i++)
                {
                    offsets[i] = cursor;
                    var list = map[sortedKeys[i]];
                    list.CopyTo(flat, cursor);
                    cursor += list.Count;
                }
                offsets[sortedKeys.Length] = cursor;
                return new CompactPostingTable(sortedKeys, offsets, flat);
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
                ulong[] scratch = new ulong[256];
                for (int i = start; i < end; i++)
                {
                    int uniqueCount = ExtractSortedUniqueGramKeys(selector(i), ref scratch);
                    for (int k = 0; k < uniqueCount; k++)
                    {
                        ulong key = scratch[k];
                        if (!localMap.TryGetValue(key, out var list))
                            localMap[key] = list = new List<int>(4);
                        list.Add(i);
                    }
                }
                partials[w] = localMap;
            });

            var totalCounts = new Dictionary<ulong, int>(Math.Max(64, count));
            int grandTotalRefs = 0;
            foreach (var p in partials)
            {
                if (p is null) continue;
                foreach (var kv in p)
                {
                    ref int total = ref CollectionsMarshal.GetValueRefOrAddDefault(totalCounts, kv.Key, out _);
                    total += kv.Value.Count;
                    grandTotalRefs += kv.Value.Count;
                }
            }

            var flatKeys = new ulong[totalCounts.Count];
            int fk = 0;
            foreach (ulong k in totalCounts.Keys) flatKeys[fk++] = k;
            Array.Sort(flatKeys);

            var flatOffsets = new int[flatKeys.Length + 1];
            var cursorsMap = new Dictionary<ulong, int>(flatKeys.Length);
            int curPos = 0;
            for (int i = 0; i < flatKeys.Length; i++)
            {
                ulong k = flatKeys[i];
                flatOffsets[i] = curPos;
                cursorsMap[k] = curPos;
                curPos += totalCounts[k];
            }
            flatOffsets[flatKeys.Length] = curPos;

            var flatPostings = new int[grandTotalRefs];
            foreach (var p in partials)
            {
                if (p is null) continue;
                foreach (var kv in p)
                {
                    ref int writePos = ref CollectionsMarshal.GetValueRefOrAddDefault(cursorsMap, kv.Key, out _);
                    kv.Value.CopyTo(flatPostings, writePos);
                    writePos += kv.Value.Count;
                }
            }
            return new CompactPostingTable(flatKeys, flatOffsets, flatPostings);
        }

        var fnPostings = BuildPostings(n, i => fileEntries[i].NormFileNameLower);
        var dirPostingsFinal = BuildPostings(dirCount, d => dirEntries[d].NormDirLower);

        return new PathSearchIndex(fileEntries, dirEntries, flatDirectFiles, fnPostings, dirPostingsFinal);
    }

    private const ulong TagUnigram = 1UL << 56;
    private const ulong TagBigram = 2UL << 56;
    private const ulong TagTrigram = 3UL << 56;

    private static bool IsCjkChar(char c) => c is >= '\u3040' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' or >= '\uac00' and <= '\ud7af';

    private static int ExtractSortedUniqueGramKeys(string normLower, ref ulong[] buffer)
    {
        int len = normLower.Length;
        if (len == 0) return 0;
        int maxKeys = len * 3;
        if (buffer.Length < maxKeys)
            buffer = new ulong[Math.Max(maxKeys, buffer.Length * 2)];
        int count = 0;
        for (int i = 0; i < len; i++)
        {
            char c0 = normLower[i];
            if (IsCjkChar(c0))
            {
                buffer[count++] = TagUnigram | c0;
                if (i + 1 < len)
                {
                    char c1 = normLower[i + 1];
                    buffer[count++] = TagBigram | ((ulong)c0 << 16) | c1;
                }
            }
            if (i + 2 < len)
            {
                buffer[count++] = TagTrigram | ((ulong)c0 << 32) | ((ulong)normLower[i + 1] << 16) | normLower[i + 2];
            }
        }
        if (count <= 1) return count;
        Array.Sort(buffer, 0, count);
        int unique = 1;
        ulong prev = buffer[0];
        for (int i = 1; i < count; i++)
        {
            ulong cur = buffer[i];
            if (cur != prev)
            {
                buffer[unique++] = cur;
                prev = cur;
            }
        }
        return unique;
    }

    private static bool TryPickBestKeyForTerm(string termLower, in CompactPostingTable postings, out int bestStart, out int bestLen)
    {
        bestStart = 0;
        bestLen = int.MaxValue;
        int len = termLower.Length;
        if (len == 0) return false;

        bool foundAny = false;

        // First try 3-char trigrams across the term
        for (int i = 0; i + 2 < len; i++)
        {
            ulong tri = TagTrigram | ((ulong)termLower[i] << 32) | ((ulong)termLower[i + 1] << 16) | termLower[i + 2];
            if (!postings.TryGetSlice(tri, out int s, out int l))
            {
                bestStart = 0;
                bestLen = 0;
                return true; // Guaranteed 0 matches
            }
            foundAny = true;
            if (l < bestLen)
            {
                bestLen = l;
                bestStart = s;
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
                if (!postings.TryGetSlice(bi, out int s, out int l))
                {
                    bestStart = 0;
                    bestLen = 0;
                    return true;
                }
                foundAny = true;
                if (l < bestLen)
                {
                    bestLen = l;
                    bestStart = s;
                }
            }
            else if (len == 1)
            {
                ulong uni = TagUnigram | c0;
                if (!postings.TryGetSlice(uni, out int s, out int l))
                {
                    bestStart = 0;
                    bestLen = 0;
                    return true;
                }
                foundAny = true;
                if (l < bestLen)
                {
                    bestLen = l;
                    bestStart = s;
                }
            }
        }

        return foundAny;
    }

    private static int[]? IntersectTerms(string[] lowerTerms, in CompactPostingTable postings)
    {
        var slices = new List<(int Start, int Length)>(lowerTerms.Length);
        foreach (var term in lowerTerms)
        {
            if (!TryPickBestKeyForTerm(term, in postings, out int start, out int length))
                continue; // Term has <3 non-CJK chars; verified via full substring check on candidates
            if (length == 0)
                return [];
            slices.Add((start, length));
        }
        if (slices.Count == 0) return null; // No indexed n-gram constraints -> fallback scan
        if (slices.Count == 1) return postings.GetSpan(slices[0].Start, slices[0].Length).ToArray();

        slices.Sort(static (a, b) => a.Length.CompareTo(b.Length));
        var current = postings.GetSpan(slices[0].Start, slices[0].Length).ToArray();
        var buffer = new List<int>(current.Length);
        for (int l = 1; l < slices.Count; l++)
        {
            buffer.Clear();
            IntersectSorted(current, postings.GetSpan(slices[l].Start, slices[l].Length), buffer);
            if (buffer.Count == 0) return [];
            current = buffer.ToArray();
        }
        return current;
    }

    private static void IntersectSorted(ReadOnlySpan<int> a, ReadOnlySpan<int> b, List<int> output)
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

        int[]? candidates = lowerTerms.Length > 0 ? IntersectTerms(lowerTerms, in dirPostings) : null;
        var matched = new List<(string Dir, int Tier, int Length, double Mtime)>();

        Dictionary<string, double>? scopedDirMaxMtime = null;
        if (!isFullScope && scopedFiles.Count < files.Length)
        {
            scopedDirMaxMtime = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var sf in scopedFiles.Values)
            {
                string? curDir = Path.GetDirectoryName(sf.Path);
                while (!string.IsNullOrEmpty(curDir))
                {
                    if (!scopedDirMaxMtime.TryGetValue(curDir, out double prevMtime) || sf.ModifiedTime > prevMtime)
                        scopedDirMaxMtime[curDir] = sf.ModifiedTime;
                    string? parent = Path.GetDirectoryName(curDir);
                    if (string.Equals(parent, curDir, StringComparison.OrdinalIgnoreCase)) break;
                    curDir = parent;
                }
            }
        }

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
            if (scopedDirMaxMtime is not null)
            {
                string key = d.Dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!scopedDirMaxMtime.TryGetValue(key, out double bestMtime))
                {
                    if (!scopedDirMaxMtime.TryGetValue(d.Dir, out bestMtime))
                        return false;
                }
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
        string normPlanCompact = SearchText.CollapseCjkSpaces(normPlanLower);
        bool hasCompactPlan = normPlanCompact.Length > 0 && !string.Equals(normPlanCompact, normPlanLower, StringComparison.Ordinal);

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
            return (normPlanLower.Length > 0 && normLower.Contains(normPlanLower, StringComparison.Ordinal))
                || (hasCompactPlan && normLower.Contains(normPlanCompact, StringComparison.Ordinal));
        }

        static ReadOnlySpan<char> NormStemSpan(string normFileNameLower)
        {
            var span = normFileNameLower.AsSpan();
            int dot = span.LastIndexOf('.');
            return dot < 0 ? span : span[..dot];
        }

        int FilenameRankTier(ReadOnlySpan<char> normStemLower)
        {
            if (normPlanLower.Length == 0) return 3;
            var planSpan = normPlanLower.AsSpan();
            if (normStemLower.Equals(planSpan, StringComparison.Ordinal)) return 0;
            if (hasCompactPlan && normStemLower.Equals(normPlanCompact.AsSpan(), StringComparison.Ordinal)) return 0;
            if (normStemLower.StartsWith(planSpan, StringComparison.Ordinal)) return 1;
            if (hasCompactPlan && normStemLower.StartsWith(normPlanCompact.AsSpan(), StringComparison.Ordinal)) return 1;
            if (normStemLower.Contains(planSpan, StringComparison.Ordinal)) return 2;
            if (hasCompactPlan && normStemLower.Contains(normPlanCompact.AsSpan(), StringComparison.Ordinal)) return 2;
            return 3;
        }

        // 1. Directory matches (deduplicated once per directory instead of per file)
        var dirMatchedMap = new Dictionary<int, (int Tier, int DirLength)>();
        int[]? dirCandidates = IntersectTerms(lowerTerms, in dirPostings);

        void EvalDirMatch(int dIdx)
        {
            ref readonly var d = ref dirs[dIdx];
            if (!ContainsTermsLower(d.NormDirLower)) return;
            int tier = 3;
            if (normPlanLower.Length > 0)
            {
                tier = (d.NormLeafLower.Equals(normPlanLower, StringComparison.Ordinal) || (hasCompactPlan && d.NormLeafLower.Equals(normPlanCompact, StringComparison.Ordinal))) ? 0
                    : (d.NormLeafLower.Contains(normPlanLower, StringComparison.Ordinal) || (hasCompactPlan && d.NormLeafLower.Contains(normPlanCompact, StringComparison.Ordinal))) ? 1
                    : (d.NormDirLower.Contains(normPlanLower, StringComparison.Ordinal) || (hasCompactPlan && d.NormDirLower.Contains(normPlanCompact, StringComparison.Ordinal))) ? 2 : 3;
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
                    if (fe.DirIndex >= 0 && normPlanLower.IndexOfAny(['\\', '/']) < 0)
                    {
                        string normDir = dirs[fe.DirIndex].NormDirLower;
                        bool all = true;
                        for (int t = 0; t < lowerTerms.Length; t++)
                        {
                            if (!fe.NormFileNameLower.Contains(lowerTerms[t], StringComparison.Ordinal)
                                && !normDir.Contains(lowerTerms[t], StringComparison.Ordinal))
                            {
                                all = false;
                                break;
                            }
                        }
                        nameHit = all || (normPlanLower.Length > 0 && (fe.NormFileNameLower.Contains(normPlanLower, StringComparison.Ordinal) || normDir.Contains(normPlanLower, StringComparison.Ordinal)));
                    }
                    else
                    {
                        string normPath = SearchText.NormalizeLowerFast(fe.File.Path);
                        nameHit = ContainsTermsLower(normPath);
                    }
                }
            }
            if (!nameHit) return;
            if (!plan.PathLiteralsMatch(fe.File.Path)) return;
            if (!plan.Matches(fe.File.Path, fe.File.Info, null)) return;

            var normStem = NormStemSpan(fe.NormFileNameLower);
            filenameMatches.Add((fe.File, fe.FileName, FilenameRankTier(normStem), normStem.Length));
        }

        if (lowerTerms.Length == 1)
        {
            int[]? fnCandidates = IntersectTerms(lowerTerms, in fileNamePostings);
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
            int[]? fnAllCandidates = IntersectTerms(lowerTerms, in fileNamePostings);
            if (fnAllCandidates is not null)
            {
                for (int i = 0; i < fnAllCandidates.Length; i++) EvalFileCandidate(fnAllCandidates[i]);
            }

            // Case B: any term in fileName + remaining terms in file.Path
            // Pick a pivot term t with the smallest union(fileNamePostings[t], filesInDir(dirPostings[t])).
            int bestTerm = -1;
            int bestEstCost = int.MaxValue;
            (int Start, int Length) bestFnSlice = default;
            (int Start, int Length) bestDirSlice = default;
            bool impossible = false;

            for (int t = 0; t < lowerTerms.Length; t++)
            {
                bool hasFn = TryPickBestKeyForTerm(lowerTerms[t], in fileNamePostings, out int fnStart, out int fnLen);
                bool hasDir = TryPickBestKeyForTerm(lowerTerms[t], in dirPostings, out int dirStart, out int dirLen);
                if (!hasFn || !hasDir) continue;
                int dirFileEst = 0;
                var dirSpan = dirPostings.GetSpan(dirStart, dirLen);
                for (int k = 0; k < dirSpan.Length && dirFileEst <= bestEstCost; k++)
                    dirFileEst += dirs[dirSpan[k]].DirectFileCount;
                int total = fnLen + dirFileEst;
                if (total == 0)
                {
                    impossible = true;
                    break;
                }
                if (total < bestEstCost)
                {
                    bestEstCost = total;
                    bestTerm = t;
                    bestFnSlice = (fnStart, fnLen);
                    bestDirSlice = (dirStart, dirLen);
                }
            }

            if (!impossible)
            {
                if (bestTerm >= 0 && bestEstCost < files.Length / 2)
                {
                    var fnSpan = fileNamePostings.GetSpan(bestFnSlice.Start, bestFnSlice.Length);
                    for (int i = 0; i < fnSpan.Length; i++) EvalFileCandidate(fnSpan[i]);
                    var dirSpan = dirPostings.GetSpan(bestDirSlice.Start, bestDirSlice.Length);
                    for (int k = 0; k < dirSpan.Length; k++)
                    {
                        ref readonly var d = ref dirs[dirSpan[k]];
                        for (int j = 0; j < d.DirectFileCount; j++)
                            EvalFileCandidate(dirDirectFileIndices[d.DirectFileStart + j]);
                    }
                }
                else
                {
                    // Fallback: union of fileNamePostings across terms (any term must appear in fileName for Case B!)
                    bool canUseFnUnion = true;
                    var unionTermSlices = new (int Start, int Length)[lowerTerms.Length];
                    int unionSum = 0;
                    for (int t = 0; t < lowerTerms.Length; t++)
                    {
                        if (!TryPickBestKeyForTerm(lowerTerms[t], in fileNamePostings, out int fnStart, out int fnLen))
                        {
                            canUseFnUnion = false;
                            break;
                        }
                        unionTermSlices[t] = (fnStart, fnLen);
                        unionSum += fnLen;
                    }
                    if (canUseFnUnion && unionSum < files.Length)
                    {
                        for (int t = 0; t < lowerTerms.Length; t++)
                        {
                            var slice = unionTermSlices[t];
                            var span = fileNamePostings.GetSpan(slice.Start, slice.Length);
                            for (int i = 0; i < span.Length; i++) EvalFileCandidate(span[i]);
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

    internal bool TrySavePathBin(string path, string filesFingerprint)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(filesFingerprint)) return false;
        string? dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return false;
        string tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(PathBinMagic);
                bw.Write(PathBinVersion);
                bw.Write(filesFingerprint);
                bw.Write(files.Length);
                bw.Write(dirs.Length);
                bw.Write(dirDirectFileIndices.Length);
                bw.Write(fileNamePostings.Keys.Length);
                bw.Write(fileNamePostings.Postings.Length);
                bw.Write(dirPostings.Keys.Length);
                bw.Write(dirPostings.Postings.Length);

                for (int i = 0; i < files.Length; i++)
                {
                    ref readonly var fe = ref files[i];
                    var f = fe.File;
                    bw.Write(f.Id);
                    bw.Write(f.Path);
                    bw.Write(f.Kind);
                    bw.Write(f.Size);
                    bw.Write(f.ModifiedTime);
                    bw.Write(f.State);
                    if (f.Detail is not null)
                    {
                        bw.Write(true);
                        bw.Write(f.Detail);
                    }
                    else
                    {
                        bw.Write(false);
                    }
                    bw.Write(fe.FileName);
                    bw.Write(fe.NormFileNameLower);
                    bw.Write(fe.DirIndex);
                }

                for (int d = 0; d < dirs.Length; d++)
                {
                    ref readonly var de = ref dirs[d];
                    bw.Write(de.Dir);
                    bw.Write(de.NormDirLower);
                    bw.Write(de.NormLeafLower);
                    bw.Write(de.MaxMtime);
                    bw.Write(de.DirectFileStart);
                    bw.Write(de.DirectFileCount);
                }

                WriteInt32Array(bw, dirDirectFileIndices);
                WriteUInt64Array(bw, fileNamePostings.Keys);
                WriteInt32Array(bw, fileNamePostings.Offsets);
                WriteInt32Array(bw, fileNamePostings.Postings);
                WriteUInt64Array(bw, dirPostings.Keys);
                WriteInt32Array(bw, dirPostings.Offsets);
                WriteInt32Array(bw, dirPostings.Postings);
                bw.Write(PathBinEndMagic);
                bw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    internal static bool TryLoadPathBin(
        string path,
        string expectedFingerprint,
        out Dictionary<long, IndexedFile>? headers,
        out PathSearchIndex? index)
    {
        headers = null;
        index = null;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(expectedFingerprint) || !File.Exists(path))
            return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
            long fileLen = fs.Length;
            if (fileLen < 36) return false;
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            if (br.ReadUInt32() != PathBinMagic) return false;
            if (br.ReadInt32() != PathBinVersion) return false;
            string fp = br.ReadString();
            if (!string.Equals(fp, expectedFingerprint, StringComparison.Ordinal)) return false;

            int fileCount = br.ReadInt32();
            int dirCount = br.ReadInt32();
            int dirDirectTotal = br.ReadInt32();
            int fnKeyCount = br.ReadInt32();
            int fnPostingsTotal = br.ReadInt32();
            int dirKeyCount = br.ReadInt32();
            int dirPostingsTotal = br.ReadInt32();

            if (fileCount < 0 || dirCount < 0 || dirDirectTotal < 0 || fnKeyCount < 0 || fnPostingsTotal < 0 || dirKeyCount < 0 || dirPostingsTotal < 0)
                return false;
            if (fileCount > 5_000_000 || dirCount > 2_000_000)
                return false;
            long minArrayBytes = (long)fileCount * 36L
                + (long)dirCount * 24L
                + (long)dirDirectTotal * sizeof(int)
                + (long)fnKeyCount * sizeof(ulong) + (long)(fnKeyCount + 1) * sizeof(int) + (long)fnPostingsTotal * sizeof(int)
                + (long)dirKeyCount * sizeof(ulong) + (long)(dirKeyCount + 1) * sizeof(int) + (long)dirPostingsTotal * sizeof(int);
            if (minArrayBytes > fileLen) return false;

            var fileEntries = new FileEntry[fileCount];
            var hdrDict = new Dictionary<long, IndexedFile>(fileCount);
            var emptySegments = Array.Empty<IndexSegment>();
            for (int i = 0; i < fileCount; i++)
            {
                long id = br.ReadInt64();
                string fPath = br.ReadString();
                string kind = br.ReadString();
                long size = br.ReadInt64();
                double mtime = br.ReadDouble();
                string state = br.ReadString();
                string? detail = br.ReadBoolean() ? br.ReadString() : null;
                string fileName = br.ReadString();
                string normFn = br.ReadString();
                int dirIndex = br.ReadInt32();
                if (dirIndex < -1 || dirIndex >= dirCount) return false;
                var f = new IndexedFile(id, fPath, kind, size, mtime, state, detail, null, emptySegments);
                fileEntries[i] = new FileEntry(f, fileName, normFn, dirIndex);
                hdrDict[id] = f;
            }

            var dirEntries = new DirEntry[dirCount];
            for (int d = 0; d < dirCount; d++)
            {
                string dir = br.ReadString();
                string normDir = br.ReadString();
                string normLeaf = br.ReadString();
                double maxMtime = br.ReadDouble();
                int directStart = br.ReadInt32();
                int directCount = br.ReadInt32();
                if (directStart < 0 || directCount < 0 || (long)directStart + directCount > dirDirectTotal)
                    return false;
                dirEntries[d] = new DirEntry(dir, normDir, normLeaf, maxMtime, directStart, directCount);
            }

            var directIndices = ReadInt32Array(br, dirDirectTotal);
            for (int i = 0; i < directIndices.Length; i++)
                if ((uint)directIndices[i] >= (uint)fileCount) return false;

            var fnKeys = ReadUInt64Array(br, fnKeyCount);
            var fnOffsets = ReadInt32Array(br, fnKeyCount + 1);
            var fnPostings = ReadInt32Array(br, fnPostingsTotal);
            if (!ValidatePostingTable(fnKeys, fnOffsets, fnPostings, fileCount)) return false;

            var dKeys = ReadUInt64Array(br, dirKeyCount);
            var dOffsets = ReadInt32Array(br, dirKeyCount + 1);
            var dPostings = ReadInt32Array(br, dirPostingsTotal);
            if (!ValidatePostingTable(dKeys, dOffsets, dPostings, dirCount)) return false;

            if (br.ReadUInt32() != PathBinEndMagic) return false;

            headers = hdrDict;
            index = new PathSearchIndex(
                fileEntries,
                dirEntries,
                directIndices,
                new CompactPostingTable(fnKeys, fnOffsets, fnPostings),
                new CompactPostingTable(dKeys, dOffsets, dPostings));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException or InvalidDataException or OverflowException)
        {
            headers = null;
            index = null;
            return false;
        }
    }

    private static bool ValidatePostingTable(ulong[] keys, int[] offsets, int[] postings, int entryCount)
    {
        if (offsets.Length != keys.Length + 1 || offsets[0] != 0 || offsets[^1] != postings.Length)
            return false;
        for (int i = 0; i < keys.Length; i++)
        {
            if (i > 0 && keys[i] <= keys[i - 1]) return false;
            if (offsets[i + 1] < offsets[i]) return false;
        }
        for (int i = 0; i < postings.Length; i++)
        {
            if ((uint)postings[i] >= (uint)entryCount) return false;
        }
        return true;
    }

    private static void WriteInt32Array(BinaryWriter bw, int[] arr)
    {
        if (arr.Length == 0) return;
        if (BitConverter.IsLittleEndian)
            bw.Write(MemoryMarshal.AsBytes(arr.AsSpan()));
        else
            for (int i = 0; i < arr.Length; i++) bw.Write(arr[i]);
    }

    private static void WriteUInt64Array(BinaryWriter bw, ulong[] arr)
    {
        if (arr.Length == 0) return;
        if (BitConverter.IsLittleEndian)
            bw.Write(MemoryMarshal.AsBytes(arr.AsSpan()));
        else
            for (int i = 0; i < arr.Length; i++) bw.Write(arr[i]);
    }

    private static int[] ReadInt32Array(BinaryReader br, int count)
    {
        var arr = new int[count];
        if (count == 0) return arr;
        ReadExactFromBinaryReader(br, MemoryMarshal.AsBytes(arr.AsSpan()));
        if (!BitConverter.IsLittleEndian)
        {
            for (int i = 0; i < arr.Length; i++)
                arr[i] = BinaryPrimitives.ReverseEndianness(arr[i]);
        }
        return arr;
    }

    private static ulong[] ReadUInt64Array(BinaryReader br, int count)
    {
        var arr = new ulong[count];
        if (count == 0) return arr;
        ReadExactFromBinaryReader(br, MemoryMarshal.AsBytes(arr.AsSpan()));
        if (!BitConverter.IsLittleEndian)
        {
            for (int i = 0; i < arr.Length; i++)
                arr[i] = BinaryPrimitives.ReverseEndianness(arr[i]);
        }
        return arr;
    }

    private static void ReadExactFromBinaryReader(BinaryReader br, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = br.Read(buffer[offset..]);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }
}

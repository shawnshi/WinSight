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
        string NormFileNameLower);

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
        int fIdx = 0;
        foreach (var kv in headers)
        {
            var f = kv.Value;
            string dir = Path.GetDirectoryName(f.Path) ?? "";
            if (dir.Length > 0)
            {
                int dirId = GetOrAddDir(dir, f.ModifiedTime, walkAncestors: true);
                dirDirectLists[dirId].Add(fIdx);
            }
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
            string fileName = Path.GetFileName(f.Path);
            string normLower = fileName.Length == 0 ? "" : SearchText.Normalize(fileName).ToLowerInvariant();
            if (string.Equals(normLower, fileName, StringComparison.Ordinal))
                normLower = fileName;
            fileEntries[i] = new FileEntry(f, fileName, normLower);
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
                var keys = new HashSet<ulong>();
                int totalRefs = 0;
                for (int i = 0; i < count; i++)
                {
                    keys.Clear();
                    ExtractGramKeys(selector(i), keys);
                    foreach (ulong k in keys)
                    {
                        if (!map.TryGetValue(k, out var list))
                            map[k] = list = new List<int>(4);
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
            if (normStemLower.StartsWith(planSpan, StringComparison.Ordinal)) return 1;
            if (normStemLower.Contains(planSpan, StringComparison.Ordinal)) return 2;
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
}

using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Storage;

namespace WinSight.Infrastructure.Search;

/// <summary>Bounded independent source-unit recalls fused by reciprocal rank, not by averaging vectors.</summary>
public sealed partial class SearchService(IIndexRepository repository, IEmbeddingService? embeddings = null) : ISearchService
{
    private readonly IIndexRepository repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly Func<string, bool>? authorize;
    private readonly ISearchFrecencyStore? frecency;
    private readonly ISearchReranker? reranker;
    internal static Action<string>? DiagnosticLog { get; set; }
    private static readonly ConditionalWeakTable<IReadOnlyDictionary<long, IndexedFile>, List<AuthorizedScopeCache>> SharedAuthorizedScopeCaches = new();
    private static readonly ConditionalWeakTable<IEmbeddingService, QueryEmbeddingLruCache> QueryEmbedCaches = new();
    private static readonly ConditionalWeakTable<IIndexRepository, LexicalChannelLruCache> LexicalChannelCaches = new();
    private readonly LexicalChannelLruCache lexicalChannelCache = LexicalChannelCaches.GetOrCreateValue(repository);
    private sealed record CachedLexicalChannels(
        Candidate[] KeywordRows,
        Candidate[] FilenameRows,
        Candidate[] FolderRows);

    private sealed class LexicalChannelLruCache
    {
        private const int MaxEntries = 8;
        private readonly object gate = new();
        private readonly List<(long LexSeq, IReadOnlyDictionary<long, IndexedFile> Headers, Func<string, bool>? Authorize, string Query, string? Kind, string? Root, int ChannelLimit, bool Code, CachedLexicalChannels Value)> items = new(MaxEntries);

        public bool TryGet(
            long lexSeq,
            IReadOnlyDictionary<long, IndexedFile> headers,
            Func<string, bool>? authorize,
            string query,
            string? kind,
            string? root,
            int channelLimit,
            bool code,
            out CachedLexicalChannels? value)
        {
            lock (gate)
            {
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    var e = items[i];
                    if (e.LexSeq == lexSeq
                        && ReferenceEquals(e.Headers, headers)
                        && ReferenceEquals(e.Authorize, authorize)
                        && e.ChannelLimit == channelLimit
                        && e.Code == code
                        && string.Equals(e.Query, query, StringComparison.Ordinal)
                        && string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(e.Root, root, StringComparison.OrdinalIgnoreCase))
                    {
                        if (i != items.Count - 1)
                        {
                            items.RemoveAt(i);
                            items.Add(e);
                        }
                        value = e.Value;
                        return true;
                    }
                }
            }
            value = null;
            return false;
        }

        public void Put(
            long lexSeq,
            IReadOnlyDictionary<long, IndexedFile> headers,
            Func<string, bool>? authorize,
            string query,
            string? kind,
            string? root,
            int channelLimit,
            bool code,
            CachedLexicalChannels value)
        {
            lock (gate)
            {
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    var e = items[i];
                    if (e.LexSeq == lexSeq
                        && ReferenceEquals(e.Headers, headers)
                        && ReferenceEquals(e.Authorize, authorize)
                        && e.ChannelLimit == channelLimit
                        && e.Code == code
                        && string.Equals(e.Query, query, StringComparison.Ordinal)
                        && string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(e.Root, root, StringComparison.OrdinalIgnoreCase))
                    {
                        items.RemoveAt(i);
                        break;
                    }
                }
                if (items.Count >= MaxEntries) items.RemoveAt(0);
                items.Add((lexSeq, headers, authorize, query, kind, root, channelLimit, code, value));
            }
        }

        public void Clear()
        {
            lock (gate) items.Clear();
        }
    }
    private sealed class QueryEmbeddingLruCache
    {
        private const int MaxEntries = 64;
        private readonly object gate = new();
        private readonly LinkedList<(string Key, float[] Vector)> lru = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, float[] Vector)>> map = new(StringComparer.Ordinal);

        public bool TryGet(string profileId, string prompt, out float[] vector)
        {
            string key = string.Concat(profileId, "\n", prompt);
            lock (gate)
            {
                if (map.TryGetValue(key, out var node))
                {
                    if (!ReferenceEquals(node, lru.First))
                    {
                        lru.Remove(node);
                        lru.AddFirst(node);
                    }
                    vector = node.Value.Vector;
                    return true;
                }
            }
            vector = [];
            return false;
        }

        public void Put(string profileId, string prompt, float[] vector)
        {
            string key = string.Concat(profileId, "\n", prompt);
            lock (gate)
            {
                if (map.TryGetValue(key, out var existing))
                {
                    lru.Remove(existing);
                    map.Remove(key);
                }
                else if (lru.Count >= MaxEntries && lru.Last is { } tail)
                {
                    lru.RemoveLast();
                    map.Remove(tail.Value.Key);
                }
                var node = lru.AddFirst((key, vector));
                map[key] = node;
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                lru.Clear();
                map.Clear();
            }
        }
    }

    internal static void ClearPerQueryCachesForBenchmark(IEnumerable<IIndexRepository> repositories, IEmbeddingService? embeddings)
    {
        foreach (var repo in repositories)
        {
            if (repo is not null && LexicalChannelCaches.TryGetValue(repo, out var lexCache))
                lexCache.Clear();
        }
        if (embeddings is not null && QueryEmbedCaches.TryGetValue(embeddings, out var qCache))
            qCache.Clear();
    }
    private sealed record AuthorizedScopeCache(
        Func<string, bool> Authorize,
        IReadOnlyDictionary<long, IndexedFile> AuthorizedFiles,
        bool AllAuthorized);

    internal SearchService(IIndexRepository repository, IEmbeddingService? embeddings, Func<string, bool> authorize)
        : this(repository, embeddings) => this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));

    public SearchService(
        IIndexRepository repository,
        IEmbeddingService? embeddings,
        Func<string, bool>? authorize,
        ISearchFrecencyStore? frecency = null,
        ISearchReranker? reranker = null)
        : this(repository, embeddings)
    {
        this.authorize = authorize;
        this.frecency = frecency;
        this.reranker = reranker;
    }

    private IReadOnlyDictionary<long, IndexedFile> GetAuthorizedFiles(
        IReadOnlyDictionary<long, IndexedFile> headers,
        out bool allAuthorized)
    {
        if (authorize is null)
        {
            allAuthorized = true;
            return headers;
        }
        var cacheList = SharedAuthorizedScopeCaches.GetOrCreateValue(headers);
        lock (cacheList)
        {
            foreach (var entry in cacheList)
            {
                if (ReferenceEquals(entry.Authorize, authorize))
                {
                    allAuthorized = entry.AllAuthorized;
                    return entry.AuthorizedFiles;
                }
            }
        }
        bool anyExcluded = false;
        Dictionary<long, IndexedFile>? scoped = null;
        int seen = 0;
        foreach (var kv in headers)
        {
            if (authorize(kv.Value.Path))
            {
                scoped?.Add(kv.Key, kv.Value);
            }
            else
            {
                if (!anyExcluded)
                {
                    anyExcluded = true;
                    scoped = new Dictionary<long, IndexedFile>(Math.Max(16, headers.Count - 1));
                    if (seen > 0)
                    {
                        foreach (var prev in headers)
                        {
                            if (prev.Key == kv.Key) break;
                            scoped.Add(prev.Key, prev.Value);
                        }
                    }
                }
            }
            seen++;
        }
        allAuthorized = !anyExcluded;
        var result = anyExcluded ? scoped! : headers;
        lock (cacheList)
        {
            for (int i = 0; i < cacheList.Count; i++)
            {
                if (ReferenceEquals(cacheList[i].Authorize, authorize))
                {
                    allAuthorized = cacheList[i].AllAuthorized;
                    return cacheList[i].AuthorizedFiles;
                }
            }
            if (cacheList.Count >= 4) cacheList.RemoveAt(0);
            cacheList.Add(new AuthorizedScopeCache(authorize, result, allAuthorized));
        }
        return result;
    }

    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        SqliteIndexRepository.ValidateQuery(request.Query, request.Limit);
        if (!Enum.IsDefined(request.Mode)) throw new ArgumentOutOfRangeException(nameof(request));
        if (request.Kind is not (null or "doc" or "pdf" or "image" or "screenshot" or "video" or "audio" or "code" or "folder")) throw new ArgumentException("Unknown kind.");
        if (request.Root is not null && (string.IsNullOrWhiteSpace(request.Root) || request.Root.Contains('\0'))) throw new ArgumentException("Invalid root.");
        cancellationToken.ThrowIfCancellationRequested();
        SearchText.SetCurrentThreadQoS(highPerformance: true);
        var clock = Stopwatch.StartNew();
        bool code = string.Equals(Path.GetFileName(repository.DatabasePath), "code.sqlite", StringComparison.OrdinalIgnoreCase);
        var input = request.Query.Trim();
        if (input.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
        {
            if (!code) throw new InvalidOperationException("code: requires the separate code.sqlite repository; no automatic routing/index creation.");
            input = input[5..].Trim();
        }
        var plan = new DocumentSearchQuery(input, request.Filters);
        if (plan.Text.Length == 0 && !plan.HasFilters) return new([], clock.Elapsed, false);
        bool folderOnly = string.Equals(request.Kind, "folder", StringComparison.Ordinal);
        bool wantSemantic = !folderOnly && request.Mode != SearchMode.Keyword && plan.Text.Length != 0;
        var keywordQuery = code ? "code:" + plan.Text : plan.Text;
        var sourceCache = new Dictionary<string, IReadOnlyDictionary<long, SourceAnchor>>(StringComparer.Ordinal);
        bool MatchesSource(string path, string? info, long segmentId)
        {
            if (!plan.HasFilters) return true;
            if (!sourceCache.TryGetValue(path, out var anchors)) sourceCache[path] = anchors = SqliteIndexRepository.ReadAnchors(info);
            var anchor = anchors.GetValueOrDefault(segmentId);
            // Older schema5 metadata has no anchors. Exact excerpt checking still occurs after bounded hydration.
            return plan.Matches(path, info, anchor, checkLiterals: false);
        }
        bool needHeaderInfo = plan.Filters.Any(f => f.Name is "folder1" or "folder2" or "folder3") || (plan.Text.Length == 0 && plan.HasFilters);
        bool needsSourceAnchors = !folderOnly && plan.Filters.Any(f => f.Name is not ("name" or "folder" or "folder1" or "folder2" or "folder3"));
        string? queryPrompt = wantSemantic ? (code ? "task: code retrieval | query: " : "task: search result | query: ") + plan.Text : null;
        bool wasWarmVec = repository is SqliteIndexRepository sqliteWarmCheck && preInfoCheck(embeddings, out var earlyPreInfo) && sqliteWarmCheck.HasWarmVectorsForProfile(earlyPreInfo.ProfileId);
        float[]? earlyCachedVec = null;
        Task<IReadOnlyList<EmbeddingResult>>? earlyEmbedTask = null;
        if (wantSemantic && queryPrompt is not null && embeddings is not null
            && repository is SqliteIndexRepository sqliteCheck)
        {
            if (preInfoCheck(embeddings, out var preInfo))
            {
                if (QueryEmbedCaches.GetOrCreateValue(embeddings).TryGet(preInfo.ProfileId, queryPrompt, out var hitEarlyVec))
                {
                    earlyCachedVec = hitEarlyVec;
                }
                else if (sqliteCheck.CanStartEarlyEmbedForProfile(preInfo.ProfileId)
                         || (!string.IsNullOrEmpty(sqliteCheck.DatabasePath) && File.Exists(sqliteCheck.DatabasePath + ".vecbin")))
                {
                    earlyEmbedTask = embeddings.EmbedInteractiveAsync([new("text", queryPrompt)], cancellationToken);
                }
            }
            else if (embeddings is IHostEmbeddingService
                     && !string.IsNullOrEmpty(sqliteCheck.DatabasePath)
                     && CompactVectorIndex.TryInspectVecBinHeader(sqliteCheck.DatabasePath + ".vecbin", out var vecHdr)
                     && vecHdr.Count > 0)
            {
                earlyEmbedTask = embeddings.EmbedInteractiveAsync([new("text", queryPrompt)], cancellationToken);
            }
        }
        static bool preInfoCheck(IEmbeddingService? emb, out EmbeddingInfo info)
        {
            if (emb is IHostEmbeddingService hostEmb && hostEmb.TryGetVerifiedIdentity(out info))
                return true;
            info = null!;
            return false;
        }
        int earlyChannelLimit = Math.Clamp(request.Limit * 4, 100, 4000);
        var (shapeLatin, shapeCjk) = plan.Text.Length == 0 ? (Array.Empty<string>(), Array.Empty<string>()) : SearchText.LexicalTerms(plan.Text);
        var lexicalTokens = shapeLatin.Concat(shapeCjk).ToArray();
        int lexicalCount = lexicalTokens.Length;
        var intent = QueryIntentClassifier.Classify(plan.Text, plan.Filters, lexicalTokens);
        bool wantLexical = !folderOnly && request.Mode != SearchMode.Semantic && plan.Text.Length != 0;
        bool canReuseLexical = wantLexical && !plan.HasFilters && plan.Literals.Length == 0 && repository is SqliteIndexRepository;
        CachedLexicalChannels? reusedLexical = null;
        long peekLexSeq = 0;
        IReadOnlyDictionary<long, IndexedFile>? peekHeaders = null;
        if (canReuseLexical && repository is SqliteIndexRepository sqlitePeek)
        {
            (peekLexSeq, peekHeaders) = sqlitePeek.PeekReadCacheTokens();
            if (peekHeaders is not null && lexicalChannelCache.TryGet(peekLexSeq, peekHeaders, authorize, plan.Text, request.Kind, request.Root, earlyChannelLimit, code, out var cached))
                reusedLexical = cached;
        }

        IReadOnlyDictionary<long, IndexedFile> ScopeAuthorizedFiles(
            IReadOnlyDictionary<long, IndexedFile> authFiles,
            bool allAuth,
            Lazy<PathSearchIndex>? pathIdx)
        {
            if ((request.Kind is null || folderOnly) && request.Root is null)
                return authFiles;
            if (request.Root is not null && pathIdx is { } lazyFilterIdx)
                return lazyFilterIdx.Value.FilterScope(authFiles, allAuth, folderOnly ? null : request.Kind, request.Root);

            string? targetKind = folderOnly ? null : request.Kind;
            string? normRoot = request.Root?.Replace('\\', '/').TrimEnd('/');
            string? normRootSlash = normRoot is null ? null : normRoot + "/";
            var scoped = new Dictionary<long, IndexedFile>(Math.Min(authFiles.Count, 256));
            foreach (var f in authFiles.Values)
            {
                if (targetKind is not null && f.Kind != targetKind) continue;
                if (normRoot is not null)
                {
                    var p = f.Path.Replace('\\', '/');
                    if (!p.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                        !p.StartsWith(normRootSlash!, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                scoped[f.Id] = f;
            }
            return scoped;
        }

        double snapshotMs = 0, embedMs = 0, annMs = 0, hydrateMs = 0, hydrate1Ms = 0, hydrate2Ms = 0, rerankMs = 0;
        int hydrateSegCount = 0;
        CompactSearchSnapshot? compactSnapshot = null;
        CompactVectorIndex.MmapLease? earlyWarmLease = null;
        CompactVectorIndex? earlyWarmVecs = null;
        IReadOnlyDictionary<long, IndexedFile>? earlyWarmHeaders = null;
        string? earlyWarmProfile = null;
        Task<(float[]? QueryVector, List<CompactChannelGroup>? Groups, double EmbedMs, double AnnMs, string? ErrorNotice)>? earlyAnnTask = null;
        try
        {
        if ((earlyEmbedTask is not null || earlyCachedVec is not null)
            && wantSemantic
            && wantLexical
            && reusedLexical is null
            && !plan.HasFilters
            && plan.Literals.Length == 0
            && repository is SqliteIndexRepository sqlitePar
            && sqlitePar.TryPeekWarmVectorSnapshot(out earlyWarmVecs, out earlyWarmHeaders, out earlyWarmProfile, out var earlyWarmPathIdx, out earlyWarmLease))
        {
            var warmAuth = GetAuthorizedFiles(earlyWarmHeaders!, out bool warmAllAuth);
            var warmScopedFiles = ScopeAuthorizedFiles(warmAuth, warmAllAuth, earlyWarmPathIdx);
            if (HasVectorsInScope(earlyWarmVecs, warmScopedFiles))
            {
                var capturedEmbedTask = earlyEmbedTask;
                earlyEmbedTask = null;
                var capturedCachedVec = earlyCachedVec;
                var capturedVecs = earlyWarmVecs!;
                var capturedHdrs = earlyWarmHeaders!;
                var capturedFiles = warmScopedFiles;
                earlyAnnTask = Task.Run(async () =>
                {
                    double localEmbedMs = 0;
                    double localAnnMs = 0;
                    float[]? qv = capturedCachedVec;
                    try
                    {
                        if (qv is null && capturedEmbedTask is not null)
                        {
                            long tEmb0 = Stopwatch.GetTimestamp();
                            var encoded = await capturedEmbedTask.ConfigureAwait(false);
                            localEmbedMs = Stopwatch.GetElapsedTime(tEmb0).TotalMilliseconds;
                            cancellationToken.ThrowIfCancellationRequested();
                            if (encoded.Count != 1 || encoded[0].Vector is null || encoded[0].Error is not null)
                                throw new InvalidDataException(encoded.Count == 1 ? "Query embedding failed: " + (encoded[0].Error ?? "missing vector") : "Query embedding result count is invalid.");
                            qv = encoded[0].Vector;
                        }
                        VectorContract.Validate(qv!);
                        long tAnnLocal0 = Stopwatch.GetTimestamp();
                        var groups = SemanticCompact(capturedVecs, capturedFiles, qv!, earlyChannelLimit, cancellationToken);
                        localAnnMs = Stopwatch.GetElapsedTime(tAnnLocal0).TotalMilliseconds;
                        return (qv, (List<CompactChannelGroup>?)groups, localEmbedMs, localAnnMs, (string?)null);
                    }
                    catch (Exception error) when (request.Mode == SearchMode.Hybrid && error is InvalidDataException or IOException or InvalidOperationException or TimeoutException or NotSupportedException)
                    {
                        return ((float[]?)null, (List<CompactChannelGroup>?)null, localEmbedMs, localAnnMs,
                            $"Semantic search unavailable; keyword results only. {error.GetType().Name}: {error.Message}");
                    }
                });
            }
            else
            {
                earlyWarmLease?.Dispose();
                earlyWarmLease = null;
                earlyWarmVecs = null;
                earlyWarmHeaders = null;
                earlyWarmProfile = null;
            }
        }
        long tSnap0 = Stopwatch.GetTimestamp();
        if (repository is SqliteIndexRepository sqlite)
        {
            compactSnapshot = await sqlite.ReadCompactSearchSnapshotAsync(keywordQuery, folderOnly ? null : request.Kind, request.Root, wantSemantic,
                wantLexical && reusedLexical is null, request.Limit, cancellationToken,
                authorize, plan.HasFilters ? MatchesSource : null, allHeaders: true, includeHeaderInfo: needHeaderInfo, needsSourceAnchors: needsSourceAnchors,
                filterSignature: (plan.HasFilters || plan.Literals.Length > 0) ? plan.FilterSignature : null,
                minCoverage: wantLexical ? intent.MinCoverage : 0.0).ConfigureAwait(false);
            if (reusedLexical is not null && (compactSnapshot.LexicalSeq != peekLexSeq || !ReferenceEquals(compactSnapshot.Headers, peekHeaders)))
            {
                reusedLexical = null;
                compactSnapshot.Dispose();
                compactSnapshot = await sqlite.ReadCompactSearchSnapshotAsync(keywordQuery, folderOnly ? null : request.Kind, request.Root, wantSemantic,
                    wantLexical, request.Limit, cancellationToken,
                    authorize, plan.HasFilters ? MatchesSource : null, allHeaders: true, includeHeaderInfo: needHeaderInfo, needsSourceAnchors: needsSourceAnchors,
                    filterSignature: (plan.HasFilters || plan.Literals.Length > 0) ? plan.FilterSignature : null,
                    minCoverage: wantLexical ? intent.MinCoverage : 0.0).ConfigureAwait(false);
            }
        }
        snapshotMs = Stopwatch.GetElapsedTime(tSnap0).TotalMilliseconds;
        SearchSnapshot? genericSnapshot = null;
        IReadOnlyDictionary<long, IndexedFile> files;
        IReadOnlyList<WordEvidence> words;
        string? profile;
        bool allAuthorized = authorize is null;
        if (compactSnapshot is not null)
        {
            var authFiles = GetAuthorizedFiles(compactSnapshot.Headers, out allAuthorized);
            files = ScopeAuthorizedFiles(authFiles, allAuthorized, compactSnapshot.PathIndex);
            words = compactSnapshot.Words;
            profile = compactSnapshot.Profile;
        }
        else
        {
            genericSnapshot = await ReadGenericSnapshot(keywordQuery, request, cancellationToken).ConfigureAwait(false);
            var genericDict = new Dictionary<long, IndexedFile>(genericSnapshot.Files.Count);
            string? targetKind = folderOnly ? null : request.Kind;
            string? normRoot = request.Root?.Replace('\\', '/').TrimEnd('/');
            string? normRootSlash = normRoot is null ? null : normRoot + "/";
            bool anyUnauthorized = false;
            foreach (var f in genericSnapshot.Files)
            {
                if (authorize is not null && !authorize(f.Path))
                {
                    anyUnauthorized = true;
                    continue;
                }
                if (targetKind is not null && f.Kind != targetKind) continue;
                if (normRoot is not null)
                {
                    var p = f.Path.Replace('\\', '/');
                    if (!p.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                        !p.StartsWith(normRootSlash!, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                genericDict[f.Id] = f;
            }
            allAuthorized = authorize is null || !anyUnauthorized;
            files = genericDict;
            words = genericSnapshot.Words;
            profile = genericSnapshot.Profile;
        }

        if (folderOnly)
        {
            var terms = plan.Text.Length == 0 ? [] : SearchText.Terms(plan.Text);
            var normPlanTextFolder = string.IsNullOrWhiteSpace(plan.Text) ? "" : SearchText.Normalize(plan.Text);
            List<(string Dir, int Tier, int Length, double Mtime)> matchedDirs;
            if (compactSnapshot?.PathIndex is { } lazyPathIdx)
            {
                bool fullScope = request.Root is null && allAuthorized && files.Count == lazyPathIdx.Value.FileCount;
                matchedDirs = lazyPathIdx.Value.QueryFolders(files, fullScope, terms, normPlanTextFolder, plan, request.Root, authorize, cancellationToken);
            }
            else
            {
                var dirs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files.Values)
                {
                    var dir = Path.GetDirectoryName(f.Path);
                    while (!string.IsNullOrEmpty(dir))
                    {
                        if (request.Root is not null)
                        {
                            var normRoot = request.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            if (!dir.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                                !dir.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                                !dir.StartsWith(normRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                break;
                        }
                        if (authorize is not null && !authorize(dir)) break;
                        if (!dirs.TryGetValue(dir, out var cur) || f.ModifiedTime > cur)
                            dirs[dir] = f.ModifiedTime;
                        var parent = Path.GetDirectoryName(dir);
                        if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                        dir = parent;
                    }
                }
                matchedDirs = new List<(string Dir, int Tier, int Length, double Mtime)>();
                foreach (var (dir, mtime) in dirs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var probeFile = dir + Path.DirectorySeparatorChar + "_";
                    if (!plan.FolderLiteralsMatch(probeFile)) continue;
                    if (terms.Length > 0)
                    {
                        var normDir = SearchText.Normalize(dir);
                        if (!terms.All(t => normDir.Contains(t, StringComparison.OrdinalIgnoreCase))) continue;
                    }
                    var leaf = Path.GetFileName(dir);
                    var normLeaf = string.IsNullOrEmpty(leaf) ? "" : SearchText.Normalize(leaf);
                    int tier = normPlanTextFolder.Length == 0 ? 3
                        : normLeaf.Equals(normPlanTextFolder, StringComparison.OrdinalIgnoreCase) ? 0
                        : normLeaf.StartsWith(normPlanTextFolder, StringComparison.OrdinalIgnoreCase) ? 1
                        : normLeaf.Contains(normPlanTextFolder, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
                    matchedDirs.Add((dir, tier, dir.Length, mtime));
                }
                matchedDirs.Sort(static (a, b) =>
                {
                    int cmp = a.Tier.CompareTo(b.Tier);
                    if (cmp != 0) return cmp;
                    cmp = a.Length.CompareTo(b.Length);
                    return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Dir, b.Dir);
                });
            }
            var folderHits = matchedDirs.Take(request.Limit).Select((d, idx) =>
                new SearchHit(-1L - idx, d.Dir, "folder", d.Tier switch { 0 => 0.98, 1 => 0.92, 2 => 0.85, _ => 0.72 } - idx * 0.001,
                    "keyword", null, null, null, "folder", null, ["folder"], null, d.Mtime)).ToArray();
            return new(folderHits, clock.Elapsed, false, null, !SearchText.SegmentationAvailable);
        }

        float[]? queryVector = null;
        List<CompactChannelGroup>? precomputedCompactGroups = null;
        string? notice = null;
        if (wantSemantic)
        {
            try
            {
                if (embeddings is null) throw new InvalidOperationException("No embedding service configured.");
                if (string.IsNullOrWhiteSpace(profile)) throw new InvalidDataException("Index has no profile_id; reindex separately.");
                ValidateProfile(await GetRequiredInfoAsync(embeddings, cancellationToken).ConfigureAwait(false), profile);
                bool hasVectors = compactSnapshot is not null
                    ? HasVectorsInScope(compactSnapshot.Vectors, files)
                    : files.Values.Any(f => f.Segments.Any(s => s.Vector is not null));
                if (!hasVectors) throw new InvalidOperationException("Index has no semantic vectors.");
                var embCache = QueryEmbedCaches.GetOrCreateValue(embeddings);
                if (earlyAnnTask is not null)
                {
                    var pre = await earlyAnnTask.ConfigureAwait(false);
                    earlyAnnTask = null;
                    embedMs = pre.EmbedMs;
                    if (pre.ErrorNotice is not null)
                    {
                        queryVector = null;
                        notice = pre.ErrorNotice;
                    }
                    else if (pre.QueryVector is not null)
                    {
                        queryVector = pre.QueryVector;
                        VectorContract.Validate(queryVector);
                        if (earlyCachedVec is null)
                            embCache.Put(profile, queryPrompt!, queryVector);
                        if (compactSnapshot is not null
                            && pre.Groups is not null
                            && ReferenceEquals(compactSnapshot.Vectors, earlyWarmVecs)
                            && ReferenceEquals(compactSnapshot.Headers, earlyWarmHeaders)
                            && string.Equals(profile, earlyWarmProfile, StringComparison.Ordinal)
                            && !plan.HasFilters
                            && plan.Literals.Length == 0)
                        {
                            precomputedCompactGroups = pre.Groups;
                            annMs = pre.AnnMs;
                        }
                    }
                }
                else if (embCache.TryGet(profile, queryPrompt!, out var cachedQueryVector))
                {
                    queryVector = cachedQueryVector;
                    VectorContract.Validate(queryVector);
                }
                else
                {
                    long tEmbed0 = Stopwatch.GetTimestamp();
                    var embedAwait = earlyEmbedTask;
                    earlyEmbedTask = null;
                    var encoded = embedAwait is not null
                        ? await embedAwait.ConfigureAwait(false)
                        : await embeddings.EmbedInteractiveAsync([new("text", queryPrompt!)], cancellationToken).ConfigureAwait(false);
                    embedMs = Stopwatch.GetElapsedTime(tEmbed0).TotalMilliseconds;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (encoded.Count != 1 || encoded[0].Vector is null || encoded[0].Error is not null)
                        throw new InvalidDataException(encoded.Count == 1 ? "Query embedding failed: " + (encoded[0].Error ?? "missing vector") : "Query embedding result count is invalid.");
                    queryVector = encoded[0].Vector;
                    VectorContract.Validate(queryVector!);
                    ValidateProfile(await GetRequiredInfoAsync(embeddings, cancellationToken).ConfigureAwait(false), profile);
                    embCache.Put(profile, queryPrompt!, queryVector!);
                }
            }
            catch (Exception error) when (request.Mode == SearchMode.Hybrid && error is InvalidDataException or IOException or InvalidOperationException or TimeoutException or NotSupportedException)
            {
                queryVector = null;
                precomputedCompactGroups = null;
                notice = $"Semantic search unavailable; keyword results only. {error.GetType().Name}: {error.Message}";
            }
        }
        int channelLimit = Math.Clamp(request.Limit * 4, 100, 4000);
        double semanticWeight = intent.SemanticWeight;
        double keywordWeight = intent.KeywordWeight;
        double filenameWeight = intent.FilenameWeight;
        double folderWeight = intent.FolderWeight;
        double minCoverage = intent.MinCoverage;
        var normPlanText = string.IsNullOrWhiteSpace(plan.Text) ? "" : SearchText.Normalize(plan.Text);
        bool queryIsAscii = Ascii.IsValid(plan.Text);
        int ProximityBonus(WordEvidence w)
        {
            if (lexicalCount < 2 || string.IsNullOrEmpty(w.Segment.Excerpt)) return 0;
            var norm = (queryIsAscii && Ascii.IsValid(w.Segment.Excerpt))
                ? w.Segment.Excerpt
                : SearchText.Normalize(w.Segment.Excerpt);
            if (normPlanText.Length > 0 && norm.Contains(normPlanText, StringComparison.OrdinalIgnoreCase)) return 2;
            int minIdx = int.MaxValue, maxIdx = -1;
            foreach (var tok in lexicalTokens)
            {
                int idx = norm.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return 0;
                if (idx < minIdx) minIdx = idx;
                int end = idx + tok.Length;
                if (end > maxIdx) maxIdx = end;
            }
            return (maxIdx - minIdx) <= 64 ? 1 : 0;
        }
        var channels = new List<(string Name, double Weight, IReadOnlyList<Candidate> Rows)>();
        void Channel(string name, double weight, IEnumerable<Candidate> ordered)
        {
            var seen = new HashSet<(long, ulong)>();
            var rows = ordered.Where(c => seen.Add((c.File.Id, c.PendingSegmentId > 0 ? c.UnitHash : CompactVectorIndex.ComputeUnitHash(Unit(c.Segment))))).Take(channelLimit).ToArray();
            if (rows.Length != 0) channels.Add((name, weight, rows));
        }
        bool mediaQuery = IsMediaQuery(plan.Text, request.Kind);
        SqliteIndexRepository? delayedHydrationRepo = null;
        if (queryVector is not null)
        {
            if (compactSnapshot?.Vectors is { } compactVectors && repository is SqliteIndexRepository sqliteRepo)
            {
                IReadOnlyDictionary<long, IndexedFile> semanticFiles = files;
                HashSet<long>? allowedSegmentIds = null;
                HashSet<long>? allowedFileIds = null;
                if (plan.HasFilters && !plan.HasSemanticSegmentFilters)
                {
                    var filtered = new Dictionary<long, IndexedFile>();
                    foreach (var kv in files)
                        if (plan.Matches(kv.Value.Path, kv.Value.Info, null, checkLiterals: false))
                            filtered[kv.Key] = kv.Value;
                    semanticFiles = filtered;
                }
                else if (plan.HasSemanticSegmentFilters)
                {
                    var filterRes = await sqliteRepo.FilterVectorSegmentsAsync(files, plan, cancellationToken).ConfigureAwait(false);
                    allowedSegmentIds = filterRes.AllowedSegmentIds;
                    allowedFileIds = filterRes.AllowedFileIds;
                }

                List<CompactChannelGroup> compactGroups;
                if (precomputedCompactGroups is not null)
                {
                    compactGroups = precomputedCompactGroups;
                }
                else
                {
                    long tAnn0 = Stopwatch.GetTimestamp();
                    compactGroups = SemanticCompact(compactVectors, semanticFiles, queryVector, channelLimit, cancellationToken, allowedSegmentIds, allowedFileIds: allowedFileIds);
                    annMs = Stopwatch.GetElapsedTime(tAnn0).TotalMilliseconds;
                }
                bool useDelayedHydration = !plan.HasFilters && plan.Literals.Length == 0;
                if (useDelayedHydration)
                {
                    delayedHydrationRepo = sqliteRepo;
                    foreach (var group in compactGroups)
                    {
                        if (group.SmallSample) notice = Append(notice, "Small-sample semantic fallback: fewer than 5 calibration source units in a channel; cosine >= 0.5.");
                        double chWeight = semanticWeight;
                        Channel("semantic:" + group.Channel, chWeight, group.Winners
                            .Where(w => semanticFiles.ContainsKey(w.FileId))
                            .Select(w =>
                            {
                                var f = semanticFiles[w.FileId];
                                bool demoteMedia = !mediaQuery && (group.Channel is "image" or "audio" || f.Kind is "image" or "screenshot" or "audio" or "video");
                                double q = SemanticChannelQuality(w.Rank, w.Cosine, group.SmallSample) * (demoteMedia ? 0.58 : 1.0);
                                return new Candidate(f, PlaceholderSemanticSegment, w.SegmentId, w.UnitHash, q);
                            }));
                    }
                }
                else
                {
                    var winnerIds = compactGroups.SelectMany(g => g.Winners.Select(w => w.SegmentId)).Distinct().ToArray();
                    long tHyd0 = Stopwatch.GetTimestamp();
                    var hydrated = await sqliteRepo.HydrateSemanticHitsAsync(winnerIds, cancellationToken, compactSnapshot.Headers).ConfigureAwait(false);
                    double hydElapsed = Stopwatch.GetElapsedTime(tHyd0).TotalMilliseconds;
                    hydrateMs += hydElapsed;
                    hydrate1Ms += hydElapsed;
                    hydrateSegCount += winnerIds.Length;
                    foreach (var group in compactGroups)
                    {
                        if (group.SmallSample) notice = Append(notice, "Small-sample semantic fallback: fewer than 5 calibration source units in a channel; cosine >= 0.5.");
                        double chWeight = semanticWeight;
                        Channel("semantic:" + group.Channel, chWeight, group.Winners
                            .Where(w => hydrated.ContainsKey(w.SegmentId))
                            .Select(w =>
                            {
                                var h = hydrated[w.SegmentId];
                                bool demoteMedia = !mediaQuery && (group.Channel is "image" or "audio" || h.File.Kind is "image" or "screenshot" or "audio" or "video");
                                double q = SemanticChannelQuality(w.Rank, w.Cosine, group.SmallSample) * (demoteMedia ? 0.58 : 1.0);
                                return new Candidate(h.File, h.Segment, ChannelQuality: q);
                            }));
                    }
                }
            }
            else
            {
                // Vectors read from SQLite were validated once when decoded; only foreign repositories need a per-query check.
                foreach (var group in Semantic(files.Values, queryVector, plan, cancellationToken, validateVectors: repository is not SqliteIndexRepository).GroupBy(s => s.Channel))
                {
                    if (group.Any(s => s.SmallSample)) notice = Append(notice, "Small-sample semantic fallback: fewer than 5 calibration source units in a channel; cosine >= 0.5.");
                    double chWeight = semanticWeight;
                    Channel("semantic:" + group.Key, chWeight, group.Where(s => s.Accepted).OrderByDescending(s => s.Rank)
                        .ThenBy(s => s.File.Id).Select(s =>
                        {
                            bool demoteMedia = !mediaQuery && (group.Key is "image" or "audio" || s.File.Kind is "image" or "screenshot" or "audio" or "video");
                            double q = SemanticChannelQuality(s.Rank, s.Cosine, s.SmallSample) * (demoteMedia ? 0.58 : 1.0);
                            return new Candidate(s.File, s.Segment, ChannelQuality: q);
                        }));
                }
            }
        }
        if (request.Mode != SearchMode.Semantic || plan.Text.Length == 0)
        {
            if (reusedLexical is not null && plan.Text.Length != 0)
            {
                if (reusedLexical.KeywordRows.Length != 0) channels.Add(("keyword", keywordWeight, reusedLexical.KeywordRows));
                if (reusedLexical.FilenameRows.Length != 0) channels.Add(("filename", filenameWeight, reusedLexical.FilenameRows));
                if (reusedLexical.FolderRows.Length != 0) channels.Add(("folder", folderWeight, reusedLexical.FolderRows));
            }
            else
            {
            var eligibleWords = words.Where(w => files.ContainsKey(w.FileId) && w.Coverage >= minCoverage
                    && (!plan.HasFilters && plan.Literals.Length == 0
                        || plan.Matches(files[w.FileId].Path, files[w.FileId].Info, w.Segment.Source, w.Segment.Excerpt, checkLiterals: !w.ExactLiteralsVerified)))
                .OrderByDescending(w => w.Coverage).ThenByDescending(ProximityBonus).ThenBy(w => w.Rank).ThenBy(w => w.FileId)
                .ToArray();
            double bestPosBm25 = 1e-6;
            for (int wi = 0; wi < eligibleWords.Length; wi++)
            {
                double pos = eligibleWords[wi].Rank < 0 ? -eligibleWords[wi].Rank : eligibleWords[wi].Rank;
                if (pos > bestPosBm25) bestPosBm25 = pos;
            }
            var keywordCandidates = eligibleWords.Select(w =>
            {
                double pos = w.Rank < 0 ? -w.Rank : w.Rank;
                double bm25Norm = Math.Clamp(pos / bestPosBm25, 0.0, 1.0);
                int prox = ProximityBonus(w);
                double qual = Math.Clamp(0.80 + 0.22 * bm25Norm + 0.10 * w.Coverage + (prox == 2 ? 0.08 : prox == 1 ? 0.04 : 0.0), 0.78, 1.18);
                return new Candidate(files[w.FileId], w.Segment, ChannelQuality: qual);
            });
            Channel("keyword", keywordWeight, keywordCandidates);
            if (plan.Text.Length == 0)
            {
                var fieldRows = new List<Candidate>();
                if (repository is SqliteIndexRepository sqliteFieldRepo)
                {
                    var matched = await sqliteFieldRepo.ReadFieldAnchorCandidatesAsync(files, plan, channelLimit, cancellationToken).ConfigureAwait(false);
                    foreach (var (file, segment) in matched)
                        fieldRows.Add(new Candidate(file, segment));
                }
                else
                {
                    var seenFields = new HashSet<(long, string)>();
                    foreach (var file in files.Values.OrderBy(f => f.Id))
                    {
                        if (fieldRows.Count >= channelLimit) break;
                        cancellationToken.ThrowIfCancellationRequested();
                        var anchors = SqliteIndexRepository.ReadAnchors(file.Info);
                        var sources = anchors.Count != 0 ? anchors.Values : file.Segments.Where(s => s.Source is not null).Select(s => s.Source!);
                        foreach (var source in sources)
                        {
                            if (fieldRows.Count >= channelLimit) break;
                            if (!plan.Matches(file.Path, file.Info, source)) continue;
                            var segment = file.Segments.FirstOrDefault(s => s.Source?.Location == source.Location && s.Source.Channel == source.Channel)
                                ?? new IndexSegment("chunk", "none", source.Location.Page ?? source.Location.Paragraph, null, null, Source: source);
                            if (seenFields.Add((file.Id, Unit(segment)))) fieldRows.Add(new(file, segment));
                        }
                        if (anchors.Count == 0 && plan.Matches(file.Path, file.Info, null)) fieldRows.Add(new(file, new("name", "none", null, null, null)));
                    }
                }
                Channel("fields", 2, fieldRows);
            }
            else
            {
                var terms = SearchText.Terms(plan.Text);
                var filenameMatches = new List<(IndexedFile File, string Name, int Tier, int Length)>();
                var folderMatches = new List<(IndexedFile File, int Tier, int DirLength)>();
                if (compactSnapshot?.PathIndex is { } lazyPathIdx)
                {
                    bool fullScope = (request.Kind is null || folderOnly) && request.Root is null && allAuthorized && files.Count == lazyPathIdx.Value.FileCount;
                    lazyPathIdx.Value.QueryFilenamesAndFolders(files, fullScope, terms, normPlanText, plan, filenameMatches, folderMatches, cancellationToken);
                }
                else
                {
                    var normPlanCompact = SearchText.CollapseCjkSpaces(normPlanText);
                    bool hasCompactPlan = normPlanCompact.Length > 0 && !string.Equals(normPlanCompact, normPlanText, StringComparison.OrdinalIgnoreCase);
                    bool ContainsTerms(string value)
                    {
                        if (terms.Length == 0 || string.IsNullOrEmpty(value)) return false;
                        var norm = SearchText.Normalize(value);
                        return terms.All(t => norm.Contains(t, StringComparison.OrdinalIgnoreCase))
                            || (normPlanText.Length > 0 && norm.Contains(normPlanText, StringComparison.OrdinalIgnoreCase))
                            || (hasCompactPlan && norm.Contains(normPlanCompact, StringComparison.OrdinalIgnoreCase));
                    }
                    int FilenameRankTier(string stemNorm)
                    {
                        if (normPlanText.Length == 0) return 3;
                        if (stemNorm.Equals(normPlanText, StringComparison.OrdinalIgnoreCase)
                            || (hasCompactPlan && stemNorm.Equals(normPlanCompact, StringComparison.OrdinalIgnoreCase))) return 0;
                        if (stemNorm.StartsWith(normPlanText, StringComparison.OrdinalIgnoreCase)
                            || (hasCompactPlan && stemNorm.StartsWith(normPlanCompact, StringComparison.OrdinalIgnoreCase))) return 1;
                        if (stemNorm.Contains(normPlanText, StringComparison.OrdinalIgnoreCase)
                            || (hasCompactPlan && stemNorm.Contains(normPlanCompact, StringComparison.OrdinalIgnoreCase))) return 2;
                        return 3;
                    }
                    var folderMatchCache = new Dictionary<string, (bool Matched, int Tier, int DirLength)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in files.Values)
                    {
                        var fileName = Path.GetFileName(file.Path);
                        var normFileName = string.IsNullOrEmpty(fileName) ? "" : SearchText.Normalize(fileName);
                        bool nameHit = ContainsTerms(fileName)
                            || (terms.Length > 1 && terms.Any(t => normFileName.Contains(t, StringComparison.OrdinalIgnoreCase)) && ContainsTerms(file.Path));
                        nameHit = nameHit && plan.PathLiteralsMatch(file.Path);
                        var dir = Path.GetDirectoryName(file.Path) ?? "";
                        if (!folderMatchCache.TryGetValue(dir, out var dirState))
                        {
                            bool dirMatched = ContainsTerms(dir) && plan.FolderLiteralsMatch(file.Path);
                            int dirTier = 3;
                            if (dirMatched && normPlanText.Length > 0)
                            {
                                var leaf = Path.GetFileName(dir);
                                var normLeaf = string.IsNullOrEmpty(leaf) ? "" : SearchText.Normalize(leaf);
                                var normDir = SearchText.Normalize(dir);
                                dirTier = (normLeaf.Equals(normPlanText, StringComparison.OrdinalIgnoreCase) || (hasCompactPlan && normLeaf.Equals(normPlanCompact, StringComparison.OrdinalIgnoreCase))) ? 0
                                    : (normLeaf.Contains(normPlanText, StringComparison.OrdinalIgnoreCase) || (hasCompactPlan && normLeaf.Contains(normPlanCompact, StringComparison.OrdinalIgnoreCase))) ? 1
                                    : (normDir.Contains(normPlanText, StringComparison.OrdinalIgnoreCase) || (hasCompactPlan && normDir.Contains(normPlanCompact, StringComparison.OrdinalIgnoreCase))) ? 2 : 3;
                            }
                            dirState = (dirMatched, dirTier, dir.Length);
                            folderMatchCache[dir] = dirState;
                        }
                        if (!nameHit && !dirState.Matched) continue;
                        if (!plan.Matches(file.Path, file.Info, null)) continue;
                        if (nameHit)
                        {
                            var normStem = SearchText.Normalize(Path.GetFileNameWithoutExtension(fileName));
                            filenameMatches.Add((file, fileName, FilenameRankTier(normStem), normStem.Length));
                        }
                        if (dirState.Matched)
                            folderMatches.Add((file, dirState.Tier, dirState.DirLength));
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
                Channel("filename", filenameWeight,
                    filenameMatches.Select(m => new Candidate(m.File, new("name", "none", null, null, m.Name),
                            ChannelQuality: m.Tier switch { 0 => 1.25, 1 => 1.15, 2 => 1.02, _ => 0.82 }))
                        .Concat(eligibleWords.Where(w => w.Segment.Kind == "name")
                            .Select(w => new Candidate(files[w.FileId], w.Segment, ChannelQuality: 0.95))));
                Channel("folder", folderWeight, folderMatches.Select(m => new Candidate(m.File, new("name", "none", null, null, null),
                    ChannelQuality: m.Tier switch { 0 => 1.05, 1 => 0.88, 2 => 0.68, _ => 0.55 })));

                if (canReuseLexical && compactSnapshot is not null)
                {
                    Candidate[] FindChannelRows(string chName)
                    {
                        foreach (var c in channels)
                            if (c.Name == chName && c.Rows is Candidate[] arr) return arr;
                        return [];
                    }
                    lexicalChannelCache.Put(
                        compactSnapshot.LexicalSeq,
                        compactSnapshot.Headers,
                        authorize,
                        plan.Text,
                        request.Kind,
                        request.Root,
                        channelLimit,
                        code,
                        new CachedLexicalChannels(
                            FindChannelRows("keyword"),
                            FindChannelRows("filename"),
                            FindChannelRows("folder")));
                }
            }
            }
        }
        var fused = new Dictionary<(long File, ulong UnitHash), Fused>();
        var bestContentUnitByFile = new Dictionary<long, (ulong UnitHash, string? UnitString, double Score)>();
        var deferredNameRows = new List<(string ChannelName, double Weight, int RankIndex, Candidate Row)>();
        double rrfK = intent.RrfK;
        double maxSemanticCeiling = 0;
        double lexicalCeilingSum = 0;
        foreach (var c in channels)
        {
            double ceiling = c.Weight * 1.18 / (rrfK + 1.0);
            if (c.Name.StartsWith("semantic:", StringComparison.Ordinal))
            {
                if (ceiling > maxSemanticCeiling) maxSemanticCeiling = ceiling;
            }
            else
            {
                lexicalCeilingSum += ceiling;
            }
        }
        double maximum = maxSemanticCeiling + lexicalCeilingSum;
        void Accumulate(string channelName, double weight, int rankIndex, Candidate row, bool allowContentRedirect)
        {
            ulong unitHash;
            string? unitString;
            if (allowContentRedirect && bestContentUnitByFile.TryGetValue(row.File.Id, out var bestUnit))
            {
                unitHash = bestUnit.UnitHash;
                unitString = bestUnit.UnitString;
            }
            else if (row.PendingSegmentId > 0)
            {
                unitHash = row.UnitHash;
                unitString = null;
            }
            else
            {
                unitString = Unit(row.Segment);
                unitHash = CompactVectorIndex.ComputeUnitHash(unitString);
            }
            var key = (row.File.Id, unitHash);
            if (!fused.TryGetValue(key, out var hit))
            {
                fused.Add(key, hit = new(row) { UnitString = unitString });
            }
            else if (hit.Channels.Contains(channelName, StringComparer.Ordinal))
            {
                return;
            }
            if (hit.UnitString is null && unitString is not null)
                hit.UnitString = unitString;
            double delta = (weight * row.ChannelQuality) / (rrfK + rankIndex + 1.0);
            if (channelName.StartsWith("semantic:", StringComparison.Ordinal))
            {
                if (delta > hit.BestSemanticScore)
                {
                    double oldBest = hit.BestSemanticScore;
                    hit.BestSemanticScore = delta;
                    if (oldBest > 0)
                        hit.ExtraSemanticScore = Math.Min(0.20 * (weight / (rrfK + 1.0)), hit.ExtraSemanticScore + oldBest * 0.15);
                }
                else
                {
                    hit.ExtraSemanticScore = Math.Min(0.20 * (weight / (rrfK + 1.0)), hit.ExtraSemanticScore + delta * 0.15);
                }
                hit.Score = hit.NonSemanticScore + hit.BestSemanticScore + hit.ExtraSemanticScore;
            }
            else
            {
                hit.NonSemanticScore += delta;
                hit.Score = hit.NonSemanticScore + hit.BestSemanticScore + hit.ExtraSemanticScore;
            }
            double singleCeiling = weight / (rrfK + 1.0);
            if (singleCeiling > hit.MaxSingleChannelScore) hit.MaxSingleChannelScore = singleCeiling;
            hit.Channels.Add(channelName);
            if (hit.Row.Segment.Kind == "name" && row.Segment.Kind != "name") hit.Row = row;
            if (row.PendingSegmentId == 0 && row.Segment.Kind != "name" && hit.FallbackLexicalRow is null)
                hit.FallbackLexicalRow = row;
            if (row.Segment.Kind != "name")
            {
                if (!bestContentUnitByFile.TryGetValue(row.File.Id, out var cur) || hit.Score > cur.Score)
                    bestContentUnitByFile[row.File.Id] = (unitHash, hit.UnitString, hit.Score);
            }
        }
        // Pass 1: fuse non-name content units so each file establishes its strongest content anchor.
        foreach (var channel in channels)
        {
            for (int i = 0; i < channel.Rows.Count; i++)
            {
                var row = channel.Rows[i];
                if (row.Segment.Kind == "name")
                {
                    deferredNameRows.Add((channel.Name, channel.Weight, i, row));
                    continue;
                }
                Accumulate(channel.Name, channel.Weight, i, row, allowContentRedirect: false);
            }
        }
        // Pass 2: merge 'name' rows (keyword filename hits, filename, folder, fallback fields) into best content unit when present.
        foreach (var entry in deferredNameRows)
            Accumulate(entry.ChannelName, entry.Weight, entry.RankIndex, entry.Row, allowContentRedirect: true);
        double topScore = fused.Values.Select(f => f.Score).DefaultIfEmpty(0).Max();
        // Dynamic relevance filter: compare against min(topScore, hit's strongest single-channel ceiling)
        // so multi-channel lexical leaders cannot suppress statistically significant pure-semantic hits.
        var eligibleCandidates = fused.Values
            .Where(f =>
            {
                if (topScore == 0 || request.MinScore <= 0) return true;
                double refScore = f.MaxSingleChannelScore > 0 ? Math.Min(topScore, f.MaxSingleChannelScore) : topScore;
                return refScore == 0 || (f.Score / refScore) >= request.MinScore;
            })
            .OrderByDescending(f => f.Score).ThenBy(f => f.Row.File.Id).ThenBy(f => f.UnitString ?? string.Empty, StringComparer.Ordinal).ThenBy(f => f.Row.PendingSegmentId)
            .ToArray();
        if (delayedHydrationRepo is not null && eligibleCandidates.Length > 0)
        {
            int hydrateBudget = Math.Min(eligibleCandidates.Length, Math.Max(request.Limit * 2, Stage2Rescorer.WindowSize + 20));
            var pendingSegIds = new List<long>(hydrateBudget);
            var seenSegIds = new HashSet<long>(hydrateBudget);
            for (int i = 0; i < hydrateBudget; i++)
            {
                long sid = eligibleCandidates[i].Row.PendingSegmentId;
                if (sid > 0 && seenSegIds.Add(sid))
                    pendingSegIds.Add(sid);
            }
            if (pendingSegIds.Count > 0)
            {
                long tHyd0 = Stopwatch.GetTimestamp();
                var hydrated = await delayedHydrationRepo.HydrateSemanticHitsAsync(pendingSegIds, cancellationToken, compactSnapshot?.Headers).ConfigureAwait(false);
                double h1 = Stopwatch.GetElapsedTime(tHyd0).TotalMilliseconds;
                hydrateMs += h1;
                hydrate1Ms += h1;
                hydrateSegCount += pendingSegIds.Count;
                var kept = new List<Fused>(eligibleCandidates.Length);
                for (int i = 0; i < eligibleCandidates.Length; i++)
                {
                    var f = eligibleCandidates[i];
                    long sid = f.Row.PendingSegmentId;
                    if (sid > 0 && i < hydrateBudget)
                    {
                        if (hydrated.TryGetValue(sid, out var h))
                        {
                            f.Row = new Candidate(h.File, h.Segment);
                            f.UnitString = Unit(h.Segment);
                            kept.Add(f);
                        }
                        else if (f.FallbackLexicalRow is { } lexRow)
                        {
                            f.Row = lexRow;
                            f.UnitString = Unit(lexRow.Segment);
                            kept.Add(f);
                        }
                    }
                    else
                    {
                        kept.Add(f);
                    }
                }
                if (kept.Count != eligibleCandidates.Length)
                    eligibleCandidates = kept.ToArray();
            }
        }
        if (eligibleCandidates.Length > 0)
        {
            var rescoreInputs = new Stage2Rescorer.RescoreInput[eligibleCandidates.Length];
            for (int i = 0; i < eligibleCandidates.Length; i++)
            {
                var f = eligibleCandidates[i];
                bool hasSem = f.Channels.Any(c => c.StartsWith("semantic:", StringComparison.Ordinal));
                bool hasLex = f.Channels.Any(c => !c.StartsWith("semantic:", StringComparison.Ordinal));
                rescoreInputs[i] = new Stage2Rescorer.RescoreInput(
                    f.Row.File.Id,
                    f.Row.File.Path,
                    f.Row.File.Kind,
                    f.Row.Segment.Excerpt,
                    f.Row.Segment.Kind,
                    f.Row.File.ModifiedTime,
                    f.Score,
                    hasSem,
                    hasLex);
            }
            long tRerank0 = Stopwatch.GetTimestamp();
            var rescored = await Stage2Rescorer.RescoreAsync(
                rescoreInputs,
                plan.Text,
                lexicalTokens,
                intent,
                frecency,
                request.SkipReranker ? null : reranker,
                cancellationToken,
                scoreCeiling: maximum).ConfigureAwait(false);
            rerankMs = Stopwatch.GetElapsedTime(tRerank0).TotalMilliseconds;
            for (int i = 0; i < eligibleCandidates.Length; i++)
                eligibleCandidates[i].Score = rescored[i];
            Array.Sort(eligibleCandidates, static (a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                cmp = a.Row.File.Id.CompareTo(b.Row.File.Id);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.UnitString ?? Unit(a.Row.Segment), b.UnitString ?? Unit(b.Row.Segment));
            });
        }
        bool disableFolding = DocumentVersionGrouper.ShouldDisableFolding(plan.Text, plan.Filters);
        var versionOrdered = DocumentVersionGrouper.ApplyVersionFolding(
            eligibleCandidates,
            static f => f.Row.File.Id,
            static f => f.Row.File.Path,
            static f => f.Score,
            static f => f.Row.File.ModifiedTime,
            disableFolding);
        versionOrdered = DocumentVersionGrouper.ApplyCrossDirectoryDuplicateFolding(
            versionOrdered,
            static f => f.Row.File.Id,
            static f => f.Row.File.Path,
            static f => f.Row.File.Size,
            static f => f.Score,
            static f => f.Row.File.ModifiedTime,
            disableFolding);
        var diverseCandidates = PackPrimaryFirstDiversity(versionOrdered, static f => f.Row.File.Id, request.Limit);
        if (delayedHydrationRepo is not null && diverseCandidates.Count > 0)
        {
            List<long>? extraSegIds = null;
            foreach (var cand in diverseCandidates)
            {
                if (cand.Row.PendingSegmentId > 0)
                {
                    extraSegIds ??= [];
                    extraSegIds.Add(cand.Row.PendingSegmentId);
                }
            }
            if (extraSegIds is { Count: > 0 })
            {
                long tHyd1 = Stopwatch.GetTimestamp();
                var extraHydrated = await delayedHydrationRepo.HydrateSemanticHitsAsync(extraSegIds, cancellationToken, compactSnapshot?.Headers).ConfigureAwait(false);
                double h2 = Stopwatch.GetElapsedTime(tHyd1).TotalMilliseconds;
                hydrateMs += h2;
                hydrate2Ms += h2;
                hydrateSegCount += extraSegIds.Count;
                for (int i = diverseCandidates.Count - 1; i >= 0; i--)
                {
                    var cand = diverseCandidates[i];
                    long sid = cand.Row.PendingSegmentId;
                    if (sid > 0)
                    {
                        if (extraHydrated.TryGetValue(sid, out var h))
                            cand.Row = new Candidate(h.File, h.Segment);
                        else if (cand.FallbackLexicalRow is { } lexRow)
                            cand.Row = lexRow;
                        else
                            diverseCandidates.RemoveAt(i);
                    }
                }
            }
        }
        double scoreCeiling = Math.Max(maximum, eligibleCandidates.Length > 0 ? eligibleCandidates[0].Score : 0.0);
        var hits = diverseCandidates
            .Select(f =>
            {
                var file = f.Row.File; var segment = f.Row.Segment;
                bool hasSemantic = f.Channels.Any(c => c.StartsWith("semantic:", StringComparison.Ordinal));
                bool hasLexical = f.Channels.Any(c => !c.StartsWith("semantic:", StringComparison.Ordinal));
                string match = hasSemantic ? (hasLexical ? "hybrid" : "semantic") : "keyword";
                double normalizedScore = scoreCeiling == 0 ? 0 : Math.Min(1.0, f.Score / scoreCeiling);
                return new SearchHit(file.Id, file.Path, file.Kind, normalizedScore, match,
                    segment.Excerpt, segment.Location, segment.LocationEnd, segment.Kind, segment.Source, f.Channels.ToArray(), file.Size, file.ModifiedTime);
            }).ToArray();
        if (request.Limit > channelLimit) notice = Append(notice, $"Recall capped at{channelLimit} source units per channel before fusion.");
        // The segmented lexical channel depends on a native library; when it is missing the response says so
        // instead of silently returning weaker results.
        var degraded = !SearchText.SegmentationAvailable;
        if (clock.ElapsedMilliseconds >= 500)
        {
            DiagnosticLog?.Invoke(
                $"Slow search: mode={request.Mode}; limit={request.Limit}; hits={hits.Length}; vecs={compactSnapshot?.Vectors?.Count ?? 0}; warmVec={wasWarmVec}; snapshotMs={snapshotMs:F0}; embedMs={embedMs:F0}; annMs={annMs:F0}; hydrateMs={hydrateMs:F0}; rerankMs={rerankMs:F0}; totalMs={clock.Elapsed.TotalMilliseconds:F0}");
        }
        if (SearchDiagnosticsContext.Current is { } stTrace)
        {
            stTrace.LexicalChannelCacheHit = reusedLexical is not null;
            stTrace.SnapshotMs = snapshotMs;
            stTrace.EmbedMs = embedMs;
            stTrace.AnnMs = annMs;
            stTrace.Hydrate1Ms = hydrate1Ms;
            stTrace.Hydrate2Ms = hydrate2Ms;
            stTrace.HydrateSegCount = hydrateSegCount;
            stTrace.RerankMs = rerankMs;
            stTrace.TotalMs = clock.Elapsed.TotalMilliseconds;
        }
        return new(hits, clock.Elapsed, queryVector is not null,
            degraded ? (notice is null ? "Chinese segmentation is unavailable; lexical results use the original text index only." : notice + " Chinese segmentation is unavailable; lexical results use the original text index only.") : notice,
            degraded);
        }
        finally
        {
            if (earlyAnnTask is not null)
            {
                try { await earlyAnnTask.ConfigureAwait(false); }
                catch { }
            }
            earlyWarmLease?.Dispose();
            compactSnapshot?.Dispose();
            if (earlyEmbedTask is not null)
                _ = earlyEmbedTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public static async Task<SearchResponse?> RefineHitsWithRerankerAsync(
        string query,
        IReadOnlyList<SearchHit> hits,
        ISearchReranker? reranker,
        IReadOnlyList<SearchField>? filters = null,
        CancellationToken cancellationToken = default)
    {
        if (reranker is not { IsAvailable: true } || hits is null || hits.Count < 2 || string.IsNullOrWhiteSpace(query))
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        var input = query.Trim();
        if (input.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
            input = input[5..].Trim();
        if (input.Length == 0)
            return null;

        var plan = new DocumentSearchQuery(input, filters);
        if (plan.Text.Length == 0)
            return null;

        var (shapeLatin, shapeCjk) = SearchText.LexicalTerms(plan.Text);
        var lexicalTokens = shapeLatin.Concat(shapeCjk).ToArray();
        var intent = QueryIntentClassifier.Classify(plan.Text, plan.Filters, lexicalTokens);

        var refined = await Stage2Rescorer.RefineDirectHitsAsync(hits, plan.Text, intent, reranker, cancellationToken).ConfigureAwait(false);
        if (SearchDiagnosticsContext.Current is { } rrTrace)
        {
            rrTrace.RerankMs += clock.Elapsed.TotalMilliseconds;
            rrTrace.TotalMs = clock.Elapsed.TotalMilliseconds;
        }
        if (refined is null)
            return null;

        bool disableFolding = DocumentVersionGrouper.ShouldDisableFolding(plan.Text, plan.Filters);
        refined = DocumentVersionGrouper.ApplyVersionFolding(
            refined,
            static h => h.FileId,
            static h => h.Path,
            static h => h.Score,
            static h => h.ModifiedTime ?? 0.0,
            disableFolding);
        refined = DocumentVersionGrouper.ApplyCrossDirectoryDuplicateFolding(
            refined,
            static h => h.FileId,
            static h => h.Path,
            static h => h.FileSize ?? 0L,
            static h => h.Score,
            static h => h.ModifiedTime ?? 0.0,
            disableFolding);
        refined = PackPrimaryFirstDiversity(refined, static h => h.FileId, hits.Count);

        return new SearchResponse(refined, clock.Elapsed, SemanticAvailable: true);
    }

    private static readonly IndexSegment PlaceholderSemanticSegment = new("chunk", "text", null, null, null);
    private sealed record Candidate(IndexedFile File, IndexSegment Segment, long PendingSegmentId = 0, ulong UnitHash = 0, double ChannelQuality = 1.0);
    private static readonly string[] MediaQueryPhrases =
    [
        "照片", "截图", "海报", "架构图", "流程图", "示意图", "图片", "配图", "插图", "封面图", "原型图", "电路图", "地图", "图表", "录音", "音频", "视频",
        "image", "photo", "screenshot", "diagram", "chart", "audio", "video", "png", "jpg", "jpeg", "webp"
    ];
    private static readonly HashSet<string> MediaExactWords = new(
    [
        "图", "音", "画", "image", "images", "photo", "photos", "pic", "pics", "screenshot", "screenshots",
        "diagram", "diagrams", "chart", "charts", "audio", "video", "videos", "png", "jpg", "jpeg", "webp"
    ], StringComparer.OrdinalIgnoreCase);

    public static bool IsMediaQuery(string text, string? kind)
    {
        if (kind is "image" or "screenshot" or "audio" or "video")
            return true;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.Trim();
        if (MediaExactWords.Contains(trimmed))
            return true;
        foreach (var phrase in MediaQueryPhrases)
        {
            if (trimmed.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        // Check standalone tokens so "意图"/"试图" never falsely trigger the single-char "图" cue.
        foreach (var tok in SearchText.Words(trimmed))
        {
            if (MediaExactWords.Contains(tok))
                return true;
        }
        return false;
    }
    private static List<T> PackPrimaryFirstDiversity<T>(IReadOnlyList<T> ordered, Func<T, long> getFileId, int limit)
    {
        var result = new List<T>(Math.Min(limit, ordered.Count));
        if (limit <= 0 || ordered.Count == 0)
            return result;

        const int perFileDiversityCap = 4;
        int primarySlots = Math.Min(limit, 12);
        var seenCounts = new Dictionary<long, int>(Math.Min(limit, ordered.Count));
        var deferredSecondary = new List<T>();
        var tailCandidates = new List<T>();
        var overflowCandidates = new List<T>();

        foreach (var cand in ordered)
        {
            long fid = getFileId(cand);
            int seen = seenCounts.GetValueOrDefault(fid);
            if (result.Count < primarySlots)
            {
                if (seen == 0)
                {
                    seenCounts[fid] = 1;
                    result.Add(cand);
                }
                else if (seen < perFileDiversityCap)
                {
                    seenCounts[fid] = seen + 1;
                    deferredSecondary.Add(cand);
                }
                else
                {
                    overflowCandidates.Add(cand);
                }
            }
            else if (seen < perFileDiversityCap)
            {
                seenCounts[fid] = seen + 1;
                tailCandidates.Add(cand);
            }
            else
            {
                overflowCandidates.Add(cand);
            }
        }

        void AppendList(List<T> source)
        {
            for (int i = 0; i < source.Count && result.Count < limit; i++)
                result.Add(source[i]);
        }

        AppendList(tailCandidates);
        AppendList(deferredSecondary);
        AppendList(overflowCandidates);
        return result;
    }

    private static double SemanticChannelQuality(double rank, double cosine, bool smallSample) => smallSample
        ? Math.Clamp(0.75 + (cosine - 0.5) * 0.8, 0.75, 1.15)
        : Math.Clamp(0.82 + 0.34 * Math.Clamp((rank - 1.5) / 4.5, 0.0, 1.0), 0.80, 1.16);
    private sealed class Fused(Candidate row)
    {
        internal Candidate Row = row;
        internal Candidate? FallbackLexicalRow;
        internal string? UnitString;
        internal double Score;
        internal double NonSemanticScore;
        internal double BestSemanticScore;
        internal double ExtraSemanticScore;
        internal double MaxSingleChannelScore;
        internal List<string> Channels { get; } = [];
    }
    private readonly record struct SemanticRow(IndexedFile File, IndexSegment Segment, string Channel, double Cosine,
        double Rank = 0, bool Accepted = false, bool SmallSample = false);
    private static string Unit(IndexSegment segment) => SearchText.SourceUnit(segment);
    private static string Append(string? notice, string message) => notice is null ? message : notice.Contains(message, StringComparison.Ordinal) ? notice : notice + " " + message;
    private static ValueTask<EmbeddingInfo> GetRequiredInfoAsync(IEmbeddingService embeddings, CancellationToken cancellationToken) =>
        embeddings is IHostEmbeddingService host && host.TryGetVerifiedIdentity(out var cached)
            ? ValueTask.FromResult(cached)
            : new ValueTask<EmbeddingInfo>(embeddings.GetInfoAsync(cancellationToken));

    private static void ValidateProfile(EmbeddingInfo info, string profile)
    {
        if (info.Dimension != VectorContract.Dimension || !FilePolicy.IsCompatibleProfile(info.ProfileId, profile))
            throw new InvalidDataException("Query model profile/dimension does not match index profile_id.");
        if (!info.Capabilities.Contains("text", StringComparer.Ordinal)) throw new NotSupportedException("Embedding service does not support text queries.");
    }
    private static bool InScope(IndexedFile file, SearchRequest request)
    {
        if (request.Kind is not null && request.Kind != "folder" && request.Kind != file.Kind) return false;
        if (request.Root is null) return true;
        var path = file.Path.Replace('\\', '/'); var root = request.Root.Replace('\\', '/').TrimEnd('/');
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }
    private async Task<SearchSnapshot> ReadGenericSnapshot(string query, SearchRequest request, CancellationToken ct)
    {
        var files = await repository.ReadFilesAsync(ct).ConfigureAwait(false);
        var matches = request.Mode == SearchMode.Semantic || string.IsNullOrWhiteSpace(query) ? [] : await repository.KeywordSearchAsync(query, 10000, ct).ConfigureAwait(false);
        var shares = new Dictionary<long, double>();
        var terms = SearchText.Terms(query.StartsWith("code:", StringComparison.Ordinal) ? query[5..] : query);
        foreach (var term in request.Mode == SearchMode.Semantic ? [] : terms)
            foreach (var id in (await repository.KeywordSearchAsync(term, 10000, ct).ConfigureAwait(false)).Select(m => m.FileId).Distinct())
                shares[id] = shares.GetValueOrDefault(id) + 1.0 / terms.Length;
        var byId = files.ToDictionary(f => f.Id);
        var words = matches.Where(m => byId.ContainsKey(m.FileId) && InScope(byId[m.FileId], request)).Select(m =>
        {
            var segment = byId[m.FileId].Segments.FirstOrDefault(s => s.Kind != "name") ?? new IndexSegment("name", "none", null, null, null);
            return new WordEvidence(m.FileId, m.Rank, shares.GetValueOrDefault(m.FileId), segment, segment.Excerpt);
        }).ToArray();
        return new(files, words, await repository.GetMetaAsync("profile_id", ct).ConfigureAwait(false));
    }
    // A channel is a population of source units (text units, page visuals, OCR units ...). With fewer than this many
    // units no statistic is meaningful, so the legacy absolute cosine floor applies.
    internal const int MinCalibratedUnits = 5;
    internal const double SmallSampleCosineFloor = 0.5;
    internal const double MinCalibratedCosineFloor = 0.15;
    internal const double HighConfidenceCosineFloor = 0.72;
    // Expected number of false positives per channel per query when the query matches nothing in the corpus.
    // Controlling the family-wise error instead of a fixed top percentile keeps the noise level independent of
    // corpus size (a fixed z>=2 admits ~2% of every channel, i.e. thousands of irrelevant units in a large index).
    internal const double FalsePositiveBudget = 1.0;
    internal const double MinimumSignificance = 1.0;

    /// <summary>z that an outlier must reach so that at most <see cref="FalsePositiveBudget"/> units pass by chance.</summary>
    internal static double SignificanceThreshold(int populationSize) =>
        populationSize < MinCalibratedUnits ? double.PositiveInfinity
            : Math.Max(MinimumSignificance, NormalQuantile(1 - Math.Min(0.5, FalsePositiveBudget / populationSize)));

    /// <summary>Standard normal quantile (Acklam's rational approximation, relative error about 1e-9).</summary>
    internal static double NormalQuantile(double p)
    {
        if (!(p > 0 && p < 1)) throw new ArgumentOutOfRangeException(nameof(p));
        double[] a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
        double[] b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01];
        double[] c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
        double[] d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00];
        const double low = 0.02425;
        if (p < low)
        {
            double q = Math.Sqrt(-2 * Math.Log(p));
            return (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        if (p <= 1 - low)
        {
            double q = p - 0.5, r = q * q;
            return (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * q / (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1);
        }
        double u = Math.Sqrt(-2 * Math.Log(1 - p));
        return -(((((c[0] * u + c[1]) * u + c[2]) * u + c[3]) * u + c[4]) * u + c[5]) / ((((d[0] * u + d[1]) * u + d[2]) * u + d[3]) * u + 1);
    }

    private static void CalibrateCosineStats(
        IEnumerable<(long FileId, double Cosine)> items,
        int unitCount,
        out double center,
        out double deviation,
        out double threshold,
        out bool small,
        int? overridePopSize = null)
    {
        var fileMax = new Dictionary<long, double>();
        int total = 0;
        foreach (var (fid, cosine) in items)
        {
            total++;
            if (!fileMax.TryGetValue(fid, out var prev) || cosine > prev)
                fileMax[fid] = cosine;
        }
        bool usePerFile = fileMax.Count >= MinCalibratedUnits;
        int popSize = overridePopSize ?? (usePerFile ? fileMax.Count : unitCount);
        small = popSize < MinCalibratedUnits;
        if (small || total == 0)
        {
            center = 0;
            deviation = 0;
            threshold = double.PositiveInfinity;
            return;
        }
        int valCount = usePerFile ? fileMax.Count : total;
        double[] valuesBuf = ArrayPool<double>.Shared.Rent(valCount);
        double[] absBuf = ArrayPool<double>.Shared.Rent(valCount);
        try
        {
            int idx = 0;
            if (usePerFile)
            {
                foreach (var v in fileMax.Values) valuesBuf[idx++] = v;
            }
            else
            {
                foreach (var (_, c) in items) valuesBuf[idx++] = c;
            }
            var values = valuesBuf.AsSpan(0, valCount);
            center = MedianInPlace(values);
            var absDevs = absBuf.AsSpan(0, valCount);
            for (int i = 0; i < valCount; i++)
                absDevs[i] = Math.Abs(values[i] - center);
            double robustDev = 1.4826 * MedianInPlace(absDevs);
            if (robustDev > 1e-6)
            {
                deviation = robustDev;
            }
            else
            {
                double variance = 0;
                for (int i = 0; i < valCount; i++)
                {
                    double diff = values[i] - center;
                    variance += diff * diff;
                }
                deviation = Math.Sqrt(variance / valCount);
            }
            threshold = SignificanceThreshold(popSize);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(valuesBuf);
            ArrayPool<double>.Shared.Return(absBuf);
        }
    }

    internal static double MedianInPlace(Span<double> span)
    {
        int n = span.Length;
        if (n == 0) return 0;
        if (n == 1) return span[0];
        int mid = n / 2;
        NthElement(span, mid);
        double right = span[mid];
        if ((n & 1) == 1) return right;
        double left = span[0];
        for (int i = 1; i < mid; i++)
        {
            if (span[i] > left) left = span[i];
        }
        return 0.5 * (left + right);
    }

    private static void NthElement(Span<double> span, int target)
    {
        int lo = 0, hi = span.Length - 1;
        int depthLimit = 2 * BitOperations.Log2((uint)span.Length + 1);
        while (hi - lo > 16)
        {
            if (depthLimit-- == 0)
            {
                span.Slice(lo, hi - lo + 1).Sort();
                return;
            }
            int mid = lo + ((hi - lo) >> 1);
            if (span[mid] < span[lo]) (span[lo], span[mid]) = (span[mid], span[lo]);
            if (span[hi] < span[lo]) (span[lo], span[hi]) = (span[hi], span[lo]);
            if (span[hi] < span[mid]) (span[mid], span[hi]) = (span[hi], span[mid]);
            double pivot = span[mid];
            (span[mid], span[hi - 1]) = (span[hi - 1], span[mid]);
            int i = lo, j = hi - 1;
            while (true)
            {
                while (span[++i] < pivot) { }
                while (span[--j] > pivot) { }
                if (i >= j) break;
                (span[i], span[j]) = (span[j], span[i]);
            }
            (span[i], span[hi - 1]) = (span[hi - 1], span[i]);
            if (i == target) return;
            if (i < target) lo = i + 1;
            else hi = i - 1;
        }
        span.Slice(lo, hi - lo + 1).Sort();
    }

    private static void EvaluateCalibratedScore(
        double cosine, double center, double deviation, double threshold, bool small,
        out double rank, out bool accepted)
    {
        if (small)
        {
            rank = cosine;
            accepted = cosine >= SmallSampleCosineFloor;
            return;
        }
        double z = deviation > 1e-12 ? (cosine - center) / deviation : 0;
        bool highConfidence = cosine >= HighConfidenceCosineFloor;
        accepted = (cosine >= MinCalibratedCosineFloor && deviation > 1e-12 && z >= threshold) || highConfidence;
        rank = deviation > 1e-12 ? z : cosine;
    }

    private static IReadOnlyList<SemanticRow> Semantic(IEnumerable<IndexedFile> files, float[] query, DocumentSearchQuery plan, CancellationToken ct, bool validateVectors = true)
    {
        // Single-pass: directly aggregate the best vector per (file, unit, channel) to reduce memory allocations
        var best = new Dictionary<(long, string, string), SemanticRow>();
        foreach (var file in files)
            foreach (var segment in file.Segments)
            {
                ct.ThrowIfCancellationRequested();
                if (segment.Vector is not { } vector || !plan.Matches(file.Path, file.Info, segment.Source, segment.Excerpt, checkLiterals: plan.StrictLiterals.Length > 0, strictLiteralsOnly: true)) continue;
                if (validateVectors) VectorContract.Validate(vector);
                double cosine = VectorMath.Dot(vector, query);
                var channel = segment.Source?.Channel ?? (segment.Modality == "image" ? "page-visual" : segment.Modality);
                var key = (file.Id, SearchText.SourceUnit(segment), channel);
                if (!best.TryGetValue(key, out var old) || cosine > old.Cosine)
                    best[key] = new(file, segment, channel, cosine);
            }
        var result = new List<SemanticRow>(best.Count);
        foreach (var channel in best.Values.GroupBy(r => r.Channel))
        {
            var group = channel.ToArray();
            CalibrateCosineStats(group.Select(r => (r.File.Id, r.Cosine)), group.Length, out double center, out double deviation, out double threshold, out bool small);
            foreach (var row in group)
            {
                EvaluateCalibratedScore(row.Cosine, center, deviation, threshold, small, out double rank, out bool accepted);
                result.Add(row with { Rank = rank, Accepted = accepted, SmallSample = small });
            }
        }
        return result;
    }

}

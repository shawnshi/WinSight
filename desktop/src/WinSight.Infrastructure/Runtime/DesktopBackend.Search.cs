using System.Diagnostics;
using System.Text.Json;
using WinSight.Core;
using WinSight.Core.Diagnostics;
using WinSight.Infrastructure.Configuration;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;
using WinSight.Infrastructure.Inference;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;

namespace WinSight.Infrastructure.Runtime;

public sealed partial class DesktopBackend
{
public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Query);
        if (request.Limit is < 1 or > 2000) throw new ArgumentOutOfRangeException(nameof(request), "Limit must be in 1..2000.");
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
        cancellationToken = linked.Token;
        SearchService service;
        Stopwatch clock;
        ReaderLease? readerLease = null;
        if (SearchDiagnosticsContext.Current is { } lcTrace)
        {
            long tLc = Stopwatch.GetTimestamp();
            await lifecycle.WaitAsync(cancellationToken);
            lcTrace.LifecycleWaitMs += Stopwatch.GetElapsedTime(tLc).TotalMilliseconds;
        }
        else
        {
            await lifecycle.WaitAsync(cancellationToken);
        }
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var codeQuery = request.Kind == "code" || request.Query.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase);
            var roots = (codeQuery ? settings.CodeFolders : settings.Folders).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (request.Root is not null && !IsAuthorizedResult(request.Root, codeQuery))
                throw new UnauthorizedAccessException("Search root is outside the authorized selection or is an application data directory.");
            if (roots.Length == 0) return new SearchResponse([], TimeSpan.Zero, false, "Choose an authorized folder before searching.");
            readerLease = EnterReader();
            clock = System.Diagnostics.Stopwatch.StartNew();
            SearchService.DiagnosticLog ??= AppLog.Info;
            var targetRepo = await GetRepositoryAsync(codeQuery, cancellationToken);
            var embeddingService = request.Mode == SearchMode.Keyword ? null : GetEmbeddings();
            ISearchReranker? reranker = embeddingService is InferenceHostClient hostClient
                ? new InferenceHostReranker(hostClient)
                : null;
            service = new SearchService(targetRepo, embeddingService,
                CreateAuthorizer(codeQuery), frecencyStore, reranker);
        }
        catch
        {
            readerLease?.Dispose();
            throw;
        }
        finally { lifecycle.Release(); }
        using (readerLease)
        {
            if (request.Mode != SearchMode.Keyword)
                background?.PreemptForInteractiveQuery();
            var response = await service.SearchAsync(request, cancellationToken);
            return response with { Elapsed = clock.Elapsed };
        }
    }

    public async Task<MultiHopSearchResponse> SearchMultiHopAsync(MultiHopSearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Query);
        if (request.Limit is < 1 or > 2000) throw new ArgumentOutOfRangeException(nameof(request), "Limit must be in 1..2000.");
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
        cancellationToken = linked.Token;

        SearchService primaryService;
        IIndexRepository primaryRepo;
        SearchService? codeService = null;
        IIndexRepository? codeRepo = null;
        ISearchReranker? reranker = null;
        Stopwatch clock;
        ReaderLease? readerLease = null;

        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var codeQuery = request.Kind == "code" || request.Query.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase);
            var roots = (codeQuery ? settings.CodeFolders : settings.Folders).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (request.Root is not null && !IsAuthorizedResult(request.Root, codeQuery))
                throw new UnauthorizedAccessException("Search root is outside the authorized selection or is an application data directory.");
            if (roots.Length == 0)
                return new MultiHopSearchResponse([], TimeSpan.Zero, false, Hop2Triggered: false, BridgeQueries: [], EarlyStopReason: "no_authorized_roots", Notice: "Choose an authorized folder before searching.");

            readerLease = EnterReader();
            clock = Stopwatch.StartNew();
            SearchService.DiagnosticLog ??= AppLog.Info;
            primaryRepo = await GetRepositoryAsync(codeQuery, cancellationToken).ConfigureAwait(false);
            var embeddingService = request.Mode == SearchMode.Keyword ? null : GetEmbeddings();
            reranker = embeddingService is InferenceHostClient hostClient
                ? new InferenceHostReranker(hostClient)
                : null;
            primaryService = new SearchService(primaryRepo, embeddingService, CreateAuthorizer(codeQuery), frecencyStore, reranker);

            if (!codeQuery && request.IncludeCodeFederation && settings.CodeFolders.Count > 0)
            {
                string codeDbPath = Path.Combine(IndexDirectory, "code.sqlite");
                if (File.Exists(codeDbPath))
                {
                    try
                    {
                        codeRepo = await GetRepositoryAsync(code: true, cancellationToken).ConfigureAwait(false);
                        codeService = new SearchService(codeRepo, embeddings: null, CreateAuthorizer(code: true), frecencyStore, reranker: null);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        AppLog.Warn("MultiHop code federation unavailable; continuing with primary index only.", ex);
                        codeRepo = null;
                        codeService = null;
                    }
                }
            }
        }
        catch
        {
            readerLease?.Dispose();
            throw;
        }
        finally { lifecycle.Release(); }

        using (readerLease)
        {
            if (request.Mode != SearchMode.Keyword)
                background?.PreemptForInteractiveQuery();
            var coordinator = new WinSight.Infrastructure.Search.MultiHop.MultiHopSearchCoordinator(
                primaryService,
                primaryRepo,
                codeService,
                codeRepo,
                reranker);
            var response = await coordinator.SearchAsync(request, cancellationToken).ConfigureAwait(false);
            return response with { Elapsed = clock.Elapsed };
        }
    }

    public bool SupportsRerank => GetEmbeddings() is InferenceHostClient { SupportsRerank: true };

    public async Task<SearchResponse?> RefineHitsWithRerankerAsync(
        string query,
        IReadOnlyList<SearchHit> hits,
        IReadOnlyList<SearchField>? filters = null,
        bool code = false,
        CancellationToken cancellationToken = default,
        bool allowColdLoad = false)
    {
        if (string.IsNullOrWhiteSpace(query) || hits is null || hits.Count < 2)
            return null;
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeStop.Token);
        cancellationToken = linked.Token;

        ReaderLease? readerLease = null;
        ISearchReranker? reranker = null;
        bool shouldTrimIdleHosts = false;
        if (SearchDiagnosticsContext.Current is { } rrTrace)
        {
            long tLc = Stopwatch.GetTimestamp();
            await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
            rrTrace.LifecycleWaitMs += Stopwatch.GetElapsedTime(tLc).TotalMilliseconds;
        }
        else
        {
            await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var embeddings = GetEmbeddings();
            if (embeddings is not InferenceHostClient hostClient || !hostClient.SupportsRerank)
                return null;
            if (!hostClient.IsRerankerWarm)
            {
                var admission = CrossHostMemoryAdmission.Evaluate(
                    runtimeHostSignals.GetMemoryInfo(),
                    runtimeHostSignals.GetHardwareProfile(),
                    CaptureResidentHostState(),
                    requestedExtraBytes: CrossHostMemoryAdmission.RerankerResidentBytes);
                shouldTrimIdleHosts = admission.TrimRecommended;
            }
            reranker = new InferenceHostReranker(hostClient, allowColdLoad: allowColdLoad);
            readerLease = EnterReader();
        }
        catch
        {
            readerLease?.Dispose();
            throw;
        }
        finally { lifecycle.Release(); }

        using (readerLease)
        {
            if (shouldTrimIdleHosts)
            {
                _ = Task.Run(async () =>
                {
                    try { await RetirePreviewServerIfIdleAsync().ConfigureAwait(false); } catch { }
                    try { await DisposeBackgroundMediaClientAsync(reportUnsettled: false, onlyIfIdle: true).ConfigureAwait(false); } catch { }
                });
            }
            var clock = Stopwatch.StartNew();
            var refined = await SearchService.RefineHitsWithRerankerAsync(query, hits, reranker, filters, cancellationToken).ConfigureAwait(false);
            return refined is null ? null : refined with { Elapsed = clock.Elapsed };
        }
    }

    public void RecordHitInteraction(string path, string? query = null, double weight = 1.0)
    {
        if (disposed || stopping != 0 || string.IsNullOrWhiteSpace(path)) return;
        if (!IsAuthorizedResult(path, code: false) && !IsAuthorizedResult(path, code: true)) return;
        frecencyStore.RecordInteraction(path, query, weight);
    }

    private readonly object prefetchSync = new();
    private CancellationTokenSource? activePrefetchCts;

    private void CancelActivePrefetch()
    {
        CancellationTokenSource? prev;
        lock (prefetchSync)
        {
            prev = activePrefetchCts;
            activePrefetchCts = null;
        }
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
        }
    }

    public void PrefetchQueryEmbedding(string query, bool code = false)
    {
        if (disposed || stopping != 0 || string.IsNullOrWhiteSpace(query)) return;
        var trimmed = query.Trim();
        if (trimmed.Length == 0) return;

        CancellationTokenSource myCts;
        CancellationTokenSource? prevCts;
        lock (prefetchSync)
        {
            if (disposed || stopping != 0) return;
            prevCts = activePrefetchCts;
            myCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeStop.Token);
            activePrefetchCts = myCts;
        }
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
        }

        string prompt = (code ? "task: code retrieval | query: " : "task: search result | query: ") + trimmed;
        var token = myCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(60, token).ConfigureAwait(false);
                if (disposed || stopping != 0 || token.IsCancellationRequested) return;
                var embeddings = GetEmbeddings();
                _ = await embeddings.EmbedInteractiveAsync([new("text", prompt)], token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cancellable speculative prefetch; foreground search handles diagnostics or fallback.
            }
            finally
            {
                lock (prefetchSync)
                {
                    if (ReferenceEquals(activePrefetchCts, myCts))
                        activePrefetchCts = null;
                }
                myCts.Dispose();
            }
        });
    }

private string IndexDirectory => settings.IndexDirectory ?? Path.Combine(dataDirectory, "index");

private async Task<IIndexRepository> GetRepositoryAsync(bool code, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        await repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            var existing = code ? codeRepository : docRepository;
            if (existing is not null) return existing;
            Directory.CreateDirectory(IndexDirectory);
            var dbPath = Path.Combine(IndexDirectory, code ? "code.sqlite" : "index.sqlite");
            var repo = new SqliteIndexRepository(dbPath, readOnly: readOnlyRepositories);
            try
            {
                await repo.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await repo.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            if (code) codeRepository = repo;
            else docRepository = repo;
            repositories.Clear();
            if (docRepository is not null) repositories.Add(docRepository);
            if (codeRepository is not null) repositories.Add(codeRepository);
            return repo;
        }
        finally { repositoryGate.Release(); }
    }

private async Task<IReadOnlyList<IIndexRepository>> GetRepositoriesAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(stopping != 0, this);
        await repositoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != 0, this);
            if (docRepository is not null && codeRepository is not null)
                return new[] { docRepository, codeRepository };
            Directory.CreateDirectory(IndexDirectory);
            var created = new List<IIndexRepository>(2);
            try
            {
                if (docRepository is null)
                {
                    var repo = new SqliteIndexRepository(Path.Combine(IndexDirectory, "index.sqlite"), readOnly: readOnlyRepositories);
                    created.Add(repo);
                    await repo.InitializeAsync(cancellationToken).ConfigureAwait(false);
                    docRepository = repo;
                }
                if (codeRepository is null)
                {
                    var repo = new SqliteIndexRepository(Path.Combine(IndexDirectory, "code.sqlite"), readOnly: readOnlyRepositories);
                    created.Add(repo);
                    await repo.InitializeAsync(cancellationToken).ConfigureAwait(false);
                    codeRepository = repo;
                }
                repositories.Clear();
                repositories.Add(docRepository);
                repositories.Add(codeRepository);
                return new[] { docRepository, codeRepository };
            }
            catch
            {
                foreach (var repository in created)
                {
                    if (ReferenceEquals(repository, docRepository)) docRepository = null;
                    if (ReferenceEquals(repository, codeRepository)) codeRepository = null;
                    await repository.DisposeAsync().ConfigureAwait(false);
                }
                repositories.Clear();
                if (docRepository is not null) repositories.Add(docRepository);
                if (codeRepository is not null) repositories.Add(codeRepository);
                throw;
            }
        }
        finally { repositoryGate.Release(); }
    }

/// <summary>Counts indexed rows for one subtree so a completion message can state a real number.</summary>
    private async Task<int> CountIndexedFilesAsync(string root, CancellationToken cancellationToken, bool code = false)
    {
        var repository = await GetRepositoryAsync(code, cancellationToken).ConfigureAwait(false);
        return await repository.CountFilesUnderAsync(root, cancellationToken).ConfigureAwait(false);
    }

/// <summary>
    /// Builds the per-query scope check once: roots, skips and the excluded data directories are normalised a single time,
    /// so each of the (possibly hundreds of thousands of) indexed paths costs only ordinal prefix comparisons.
    /// Stored paths are already canonical; anything that is not falls back to the full normalising check.
    /// </summary>
    private readonly object authorizerCacheLock = new();
    private (string Signature, Func<string, bool> Fn)? cachedDocAuthorizer, cachedCodeAuthorizer;

    internal Func<string, bool> CreateAuthorizer(bool code)
    {
        var excluded = new[] { PathAuthorization.Canonical(dataDirectory), PathAuthorization.Canonical(IndexDirectory) };
        var skips = (code ? settings.CodeSkipped : settings.Skipped).Select(PathAuthorization.Canonical).ToArray();
        var roots = (code ? settings.CodeFolders : settings.Folders).Select(PathAuthorization.Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var skipExtensions = code
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : SkipTypesPolicy.ToExtensionSet(settings.SkipTypes);
        var skipSignature = skipExtensions.Count == 0
            ? string.Empty
            : string.Join('\0', skipExtensions.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        var signature = string.Join('\0', excluded) + "\x01" + string.Join('\0', roots) + "\x01" + string.Join('\0', skips) + "\x01" + skipSignature;
        lock (authorizerCacheLock)
        {
            var existing = code ? cachedCodeAuthorizer : cachedDocAuthorizer;
            if (existing is { } hit && string.Equals(hit.Signature, signature, StringComparison.Ordinal))
                return hit.Fn;
        }
        var scopes = roots
            .Select(root => (Root: root, Skips: skips.Where(skip => PathAuthorization.Within(skip, root) && !skip.Equals(root, StringComparison.OrdinalIgnoreCase)).ToArray()))
            .ToArray();
        Func<string, bool> fn = path =>
        {
            if (string.IsNullOrEmpty(path)) return false;
            // Mixed separators, dot segments and trailing separators are the only shapes GetFullPath would change.
            var plain = path.IndexOf('/') < 0 && !path.Contains("\\.", StringComparison.Ordinal) && !path.EndsWith('\\');
            var target = plain && Path.IsPathFullyQualified(path) ? path : PathAuthorization.Canonical(path);
            foreach (var blocked in excluded) if (PathAuthorization.Within(target, blocked)) return false;
            if (!code && skipExtensions.Count > 0 && SkipTypesPolicy.MatchesPath(target, skipExtensions))
                return false;
            foreach (var (root, rootSkips) in scopes)
            {
                if (!PathAuthorization.Within(target, root)) continue;
                var skipped = false;
                foreach (var skip in rootSkips) if (PathAuthorization.Within(target, skip)) { skipped = true; break; }
                if (!skipped) return true;
            }
            return false;
        };
        lock (authorizerCacheLock)
        {
            if (code) cachedCodeAuthorizer = (signature, fn);
            else cachedDocAuthorizer = (signature, fn);
        }
        return fn;
    }

    internal bool IsAuthorizedResult(string path, bool code)
    {
        if (IsUnder(path, dataDirectory) || IsUnder(path, IndexDirectory)) return false;
        var target = PathAuthorization.Canonical(path);
        var roots = code ? settings.CodeFolders : settings.Folders;
        var skipped = code ? settings.CodeSkipped : settings.Skipped;
        return PathAuthorization.MatchesScope(target, roots, skipped);
    }

    private static bool PathsEqual(string left, string right) => PathAuthorization.PathsEqual(left, right);

    internal static bool IsUnder(string path, string root) => PathAuthorization.IsUnder(path, root);
}

using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using WinSight.App.Services;
using WinSight.Core;
using WinSight.Core.Diagnostics;

namespace WinSight.App.ViewModels;

public enum SearchViewState { Idle, Searching, Results, NoResults, Error }

public sealed class SearchHitGroup : ObservableCollection<SearchItemViewModel>
{
    public string Key { get; }
    public string Title { get; }
    private string countText = string.Empty;
    public string CountText => countText;
    public string? DrillKind { get; }
    public Visibility DrillVisibility => !string.IsNullOrEmpty(DrillKind) ? Visibility.Visible : Visibility.Collapsed;

    public SearchHitGroup(string key, string title, string? drillKind, IEnumerable<SearchItemViewModel> items) : base(items)
    {
        Key = key;
        Title = title;
        DrillKind = drillKind;
        RefreshCountText();
    }

    internal void RefreshCountText()
    {
        string next = Count > 0 ? (Count >= 29 ? "29+" : Count.ToString()) : string.Empty;
        if (!string.Equals(countText, next, StringComparison.Ordinal))
        {
            countText = next;
            OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(CountText)));
        }
    }

    internal void SyncItems(IReadOnlyList<SearchItemViewModel> incoming)
    {
        for (int i = 0; i < incoming.Count; i++)
        {
            if (i < Count)
            {
                if (!ReferenceEquals(this[i], incoming[i]))
                    this[i] = incoming[i];
            }
            else
            {
                Add(incoming[i]);
            }
        }
        while (Count > incoming.Count)
            RemoveAt(Count - 1);
        RefreshCountText();
    }
}

public sealed class QuickSearchViewModel : ObservableObject
{
    private readonly IDesktopBackend backend;
    private readonly string? dataDir;
    private FrameworkElement? themeAnchor;
    private string query = string.Empty;
    private string? selectedKind;
    private string? inlineOperatorKind;
    private SearchMode selectedMode = SearchMode.Hybrid;
    private int selectedIndex = -1;
    private bool isLoading;
    private bool hasNotice;
    private string? noticeText;
    private string statusText = UiText.Ready;
    private SearchViewState viewState = SearchViewState.Idle;
    private CancellationTokenSource? activeCts;
    private long querySequence;
    private readonly TimeSpan searchDebounce;
    private readonly Stack<(string Query, string? Kind)> navBackStack = new();

    private bool userNavigatedSinceQuery;
    private PendingSemanticSnapshot? pendingSemanticResult;
    private IReadOnlyDictionary<string, int>? facetCounts;
    private IReadOnlyList<string>? cachedTopLevelFolders;
    private Task? topLevelFoldersTask;

    private sealed record PendingSemanticSnapshot(
        IReadOnlyList<SearchHit> Hits,
        string? Notice,
        string RawQuery,
        string? Kind,
        double FirstMs,
        double FullMs,
        bool SemanticAvailable);

    /// <summary>Quiet period after the last keystroke before lexical search starts; keeps fast typing responsive with minimal churn.</summary>
    public static readonly TimeSpan DefaultSearchDebounce = TimeSpan.FromMilliseconds(25);

    /// <summary>Extra quiet window after lexical hits render before firing the ONNX semantic pass.</summary>
    public static readonly TimeSpan SemanticRefinementDelay = TimeSpan.Zero;

    public ObservableCollection<SearchItemViewModel> Hits { get; } = [];
    public event Action? ActivityOccurred;
    private ObservableCollection<SearchHitGroup> hitGroups = [];
    public ObservableCollection<SearchHitGroup> HitGroups
    {
        get => hitGroups;
        private set => SetProperty(ref hitGroups, value);
    }

    public void SetThemeAnchor(FrameworkElement anchor)
    {
        themeAnchor = anchor;
        RefreshItemThemes();
    }

    public void RefreshItemThemes()
    {
        foreach (var item in Hits)
            item.AttachThemeAnchor(themeAnchor);
    }

    public string? EffectiveSelectedKind => inlineOperatorKind ?? selectedKind;

    public bool CanGoBack => navBackStack.Count > 0 || SelectedKind is not null;

    public string Query
    {
        get => query;
        set
        {
            if (SetProperty(ref query, value))
            {
                TriggerSearch();
            }
        }
    }

    public string? SelectedKind
    {
        get => selectedKind;
        set
        {
            string? normalized = value?.ToLowerInvariant();
            if (normalized is "document") normalized = "doc";
            else if (normalized is "media") normalized = "video";
            else if (normalized is not (null or "doc" or "pdf" or "image" or "screenshot" or "video" or "audio" or "code" or "folder"))
            {
                normalized = null;
            }

            if (SetProperty(ref selectedKind, normalized))
            {
                if (inlineOperatorKind is not null && !string.Equals(inlineOperatorKind, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    var cleaned = SearchOperators.StripTypeOperators(query);
                    inlineOperatorKind = null;
                    if (!string.Equals(cleaned, query, StringComparison.Ordinal))
                    {
                        query = cleaned;
                        OnPropertyChanged(nameof(Query));
                    }
                }
                OnPropertyChanged(nameof(EffectiveSelectedKind));
                OnPropertyChanged(nameof(CanGoBack));
                TriggerSearch();
            }
            else if (inlineOperatorKind is not null)
            {
                var cleaned = SearchOperators.StripTypeOperators(query);
                inlineOperatorKind = null;
                OnPropertyChanged(nameof(EffectiveSelectedKind));
                if (!string.Equals(cleaned, query, StringComparison.Ordinal))
                {
                    query = cleaned;
                    OnPropertyChanged(nameof(Query));
                    TriggerSearch();
                }
            }
        }
    }

    public void DrillIntoKind(string? kind)
    {
        if (string.Equals(selectedKind, kind, StringComparison.OrdinalIgnoreCase)) return;
        if (navBackStack.Count < 16)
            navBackStack.Push((query, selectedKind));
        SelectedKind = kind;
        OnPropertyChanged(nameof(CanGoBack));
    }

    public void GoBack()
    {
        if (navBackStack.Count > 0)
        {
            var (prevQuery, prevKind) = navBackStack.Pop();
            bool changed = !string.Equals(query, prevQuery, StringComparison.Ordinal)
                || !string.Equals(selectedKind, prevKind, StringComparison.OrdinalIgnoreCase)
                || inlineOperatorKind is not null;
            query = prevQuery;
            selectedKind = prevKind;
            inlineOperatorKind = null;
            OnPropertyChanged(nameof(Query));
            OnPropertyChanged(nameof(SelectedKind));
            OnPropertyChanged(nameof(EffectiveSelectedKind));
            OnPropertyChanged(nameof(CanGoBack));
            if (changed) TriggerSearch();
            return;
        }
        if (inlineOperatorKind is not null)
        {
            inlineOperatorKind = null;
            OnPropertyChanged(nameof(EffectiveSelectedKind));
            TriggerSearch();
            return;
        }
        if (selectedKind is not null)
        {
            SelectedKind = null;
        }
    }

    public IReadOnlyList<string> TopLevelFolders => cachedTopLevelFolders ?? [];

    public Task EnsureTopLevelFoldersLoadedAsync()
    {
        if (cachedTopLevelFolders is not null) return Task.CompletedTask;
        return topLevelFoldersTask ??= LoadTopLevelFoldersCoreAsync();
    }

    private async Task LoadTopLevelFoldersCoreAsync()
    {
        try
        {
            var settings = await backend.LoadSettingsAsync();
            var roots = settings.Folders ?? [];
            var names = await Task.Run(() =>
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var root in roots)
                {
                    if (string.IsNullOrWhiteSpace(root) || !System.IO.Directory.Exists(root)) continue;
                    try
                    {
                        foreach (var sub in System.IO.Directory.GetDirectories(root))
                        {
                            var name = System.IO.Path.GetFileName(sub.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
                            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || name.StartsWith('$')) continue;
                            set.Add(name);
                        }
                    }
                    catch { }
                }
                return set.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(40).ToArray();
            });
            cachedTopLevelFolders = names;
        }
        catch
        {
            cachedTopLevelFolders = [];
        }
    }

    public void ScopeIntoFolder(SearchItemViewModel? folderItem)
    {
        if (folderItem is null || !folderItem.IsFolder) return;
        if (navBackStack.Count < 16)
            navBackStack.Push((query, selectedKind));

        if (string.Equals(selectedKind, "folder", StringComparison.OrdinalIgnoreCase))
        {
            selectedKind = null;
            OnPropertyChanged(nameof(SelectedKind));
            OnPropertyChanged(nameof(EffectiveSelectedKind));
        }

        OnPropertyChanged(nameof(CanGoBack));
        var scoped = QueryTokenHelper.BuildFolderScopeQuery(query, folderItem.Path);
        if (!string.Equals(scoped, query, StringComparison.Ordinal))
            Query = scoped;
        else
            TriggerSearch();
    }

    public SearchMode SelectedMode
    {
        get => selectedMode;
        set
        {
            if (SetProperty(ref selectedMode, value))
            {
                TriggerSearch();
            }
        }
    }

    public int SelectedIndex
    {
        get => selectedIndex;
        set
        {
            if (SetProperty(ref selectedIndex, value))
            {
                if (value >= 0) ActivityOccurred?.Invoke();
                OnPropertyChanged(nameof(SelectedItem));
            }
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        private set { if (SetProperty(ref isLoading, value)) OnPropertyChanged(nameof(IsRefining)); }
    }

    public bool HasNotice
    {
        get => hasNotice;
        private set => SetProperty(ref hasNotice, value);
    }

    public string? NoticeText
    {
        get => noticeText;
        private set => SetProperty(ref noticeText, value);
    }

    public string StatusText
    {
        get => statusText;
        internal set => SetProperty(ref statusText, value);
    }

    public SearchViewState ViewState
    {
        get => viewState;
        private set
        {
            if (!SetProperty(ref viewState, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(IsSearching));
            OnPropertyChanged(nameof(IsNoResults));
            OnPropertyChanged(nameof(IsError));
        }
    }

    public bool IsIdle => viewState == SearchViewState.Idle;
    public bool IsSearching => viewState == SearchViewState.Searching;
    public bool IsNoResults => viewState == SearchViewState.NoResults;
    public bool IsError => viewState == SearchViewState.Error;

    public bool HasPendingSemanticRefinement => pendingSemanticResult is not null;

    public string PendingSemanticText => pendingSemanticResult is not null ? "语义排序已就绪 · 按 Tab 应用" : string.Empty;

    public IReadOnlyDictionary<string, int>? FacetCounts
    {
        get => facetCounts;
        private set => SetProperty(ref facetCounts, value);
    }

    public void MarkUserNavigated() => userNavigatedSinceQuery = true;

    public void ApplyPendingSemanticRefinement()
    {
        if (pendingSemanticResult is not { } pending) return;
        pendingSemanticResult = null;
        OnPropertyChanged(nameof(HasPendingSemanticRefinement));
        OnPropertyChanged(nameof(PendingSemanticText));

        ApplyHits(pending.Hits, preserveSelection: true, pending.RawQuery, pending.Kind);
        SetNotice(pending.Notice);
        StatusText = pending.Hits.Count == 0
            ? UiText.NoResult
            : UiText.Completed(pending.Hits.Count, FileCount(pending.Hits), pending.FirstMs, pending.FullMs,
                keywordOnly: !pending.SemanticAvailable && pending.Hits.All(h => h.MatchType == "keyword"));
        ViewState = Hits.Count == 0 ? SearchViewState.NoResults : SearchViewState.Results;
    }

    private void ClearPendingSemanticRefinement()
    {
        if (pendingSemanticResult is null) return;
        pendingSemanticResult = null;
        OnPropertyChanged(nameof(HasPendingSemanticRefinement));
        OnPropertyChanged(nameof(PendingSemanticText));
    }

    public bool MoveSelection(int delta)
    {
        if (Hits.Count == 0) return false;
        userNavigatedSinceQuery = true;
        int current = SelectedIndex;
        int next = current < 0 ? (delta >= 0 ? 0 : Hits.Count - 1) : Math.Clamp(current + delta, 0, Hits.Count - 1);
        SelectedIndex = next;
        return true;
    }

    /// <summary>True while results are already on screen and the slower semantic pass is still merging in.</summary>
    public bool IsRefining => isLoading && Hits.Count > 0;

    public SearchItemViewModel? SelectedItem =>
        selectedIndex >= 0 && selectedIndex < Hits.Count ? Hits[selectedIndex] : null;

    /// <summary>Committed queries, most recent first. In-memory unless the host passes a persistent store.</summary>
    public SearchHistoryStore History { get; }

    public QuickSearchViewModel(IDesktopBackend backend, string? dataDir = null, TimeSpan? searchDebounce = null, SearchHistoryStore? history = null)
    {
        this.backend = backend;
        this.dataDir = dataDir;
        History = history ?? new SearchHistoryStore();
        this.searchDebounce = searchDebounce is { } value && value >= TimeSpan.Zero ? value : DefaultSearchDebounce;
    }

    public void TriggerSearch()
    {
        activeCts?.Cancel();
        activeCts?.Dispose();
        activeCts = new CancellationTokenSource();
        var ct = activeCts.Token;

        userNavigatedSinceQuery = false;
        ClearPendingSemanticRefinement();
        long currentSeq = Interlocked.Increment(ref querySequence);
        _ = ExecuteSearchAsync(query, selectedKind, currentSeq, ct);
    }

    public async Task RunDeepMultiHopAsync()
    {
        var (q, operatorKind) = SearchOperators.Parse(query);
        if (string.IsNullOrWhiteSpace(q))
        {
            StatusText = "请先输入检索内容再触发跨文档深度追查";
            return;
        }

        activeCts?.Cancel();
        activeCts?.Dispose();
        activeCts = new CancellationTokenSource();
        var ct = activeCts.Token;

        userNavigatedSinceQuery = false;
        ClearPendingSemanticRefinement();
        long seq = Interlocked.Increment(ref querySequence);
        var kind = operatorKind ?? selectedKind;

        ActivityOccurred?.Invoke();
        IsLoading = true;
        StatusText = "正在执行跨文档两跳深度检索…";
        try
        {
            var resp = await backend.SearchMultiHopAsync(
                new MultiHopSearchRequest(
                    Query: q,
                    Limit: 60,
                    Mode: selectedMode,
                    Kind: kind,
                    MinScore: 0.0,
                    MaxBridgeQueries: 4,
                    IncludeCodeFederation: true),
                ct);
            if (IsStale(seq, ct)) return;

            ApplyHits(resp.Hits, preserveSelection: false, q, kind);
            SetNotice(resp.Notice);
            double ms = resp.Elapsed.TotalMilliseconds;
            if (resp.Hits.Count == 0)
            {
                StatusText = UiText.NoResult;
                ViewState = SearchViewState.NoResults;
            }
            else
            {
                StatusText = resp.Hop2Triggered && resp.BridgeQueries.Count > 0
                    ? $"深度两跳完成：{resp.Hits.Count} 条 · 桥接词 {string.Join(" / ", resp.BridgeQueries)}（{ms:F0} ms）"
                    : $"首跳已充分：{resp.Hits.Count} 条（{ms:F0} ms）";
                ViewState = SearchViewState.Results;
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a newer search.
        }
        catch (Exception ex)
        {
            if (IsStale(seq, ct)) return;
            SetNotice($"深度检索失败：{ex.Message}");
            StatusText = "深度检索异常";
        }
        finally
        {
            if (Interlocked.Read(ref querySequence) == seq)
                IsLoading = false;
        }
    }

    /// <summary>Remembers the current query once the user commits to it (Enter, or acting on a result).</summary>
    public void RecordCurrentQuery() => History.Add(query);

    public void WarmupForInteractiveIntent() => backend.WarmupForInteractiveIntent();

    public void PrewarmPreviewWorker() => backend.PrewarmPreviewWorker();

    private void MaybePrewarmPreviewWorker()
    {
        int checkCount = Math.Min(5, Hits.Count);
        for (int i = 0; i < checkCount; i++)
        {
            var item = Hits[i];
            var ext = Path.GetExtension(item.Path).TrimStart('.').ToLowerInvariant();
            if (ext is "pdf" or "docx" or "doc" or "pptx" or "ppt" or "xlsx" or "xls"
                || item.IsImageVisibility == Visibility.Visible)
            {
                backend.PrewarmPreviewWorker();
                return;
            }
        }
    }

    private async Task ExecuteSearchAsync(string rawQuery, string? barKind, long seq, CancellationToken ct)
    {
        var (q, operatorKind) = SearchOperators.Parse(rawQuery);
        if (!string.Equals(inlineOperatorKind, operatorKind, StringComparison.OrdinalIgnoreCase))
        {
            inlineOperatorKind = operatorKind;
            OnPropertyChanged(nameof(EffectiveSelectedKind));
        }
        var kind = operatorKind ?? barKind;
        if (string.IsNullOrWhiteSpace(q))
        {
            selectedIndex = -1;
            Hits.Clear();
            ReplaceHitGroups([]);
            FacetCounts = null;
            OnPropertyChanged(nameof(SelectedIndex));
            OnPropertyChanged(nameof(SelectedItem));
            IsLoading = false;
            HasNotice = false;
            NoticeText = null;
            StatusText = UiText.Ready;
            ViewState = SearchViewState.Idle;
            return;
        }

        ActivityOccurred?.Invoke();
        IsLoading = true;
        StatusText = UiText.Searching;
        if (Hits.Count == 0) ViewState = SearchViewState.Searching;

        var keywordShown = false;
        var firstMs = 0.0;
        try
        {
            if (searchDebounce > TimeSpan.Zero) await Task.Delay(searchDebounce, ct);

            if (selectedMode != SearchMode.Keyword)
                backend.PrefetchQueryEmbedding(q, code: string.Equals(kind, "code", StringComparison.OrdinalIgnoreCase));

            // Phase 1: lexical index only (skipped in pure Semantic mode, and bypassed on long natural-language
            // queries in Hybrid mode so high-DF lexical FTS joins cannot stall Phase 2 vector/fusion delivery).
            SearchResponse? fast = null;
            if (selectedMode != SearchMode.Semantic && !SearchPhasePolicy.ShouldSkipBlockingKeywordPhase(q, selectedMode))
            {
                try
                {
                    fast = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: SearchMode.Keyword, Kind: kind, MinScore: 0.25), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && selectedMode != SearchMode.Keyword)
                {
                    // The hybrid pass below reports the real failure; a keyword fault alone must not blank the page.
                }
                if (IsStale(seq, ct)) return;

                if (fast is { Hits.Count: > 0 })
                {
                    firstMs = fast.Elapsed.TotalMilliseconds;
                    ApplyHits(fast.Hits, preserveSelection: false, q, kind);
                    keywordShown = true;
                    SetNotice(fast.Notice);
                    StatusText = selectedMode == SearchMode.Keyword
                        ? UiText.Completed(fast.Hits.Count, FileCount(fast.Hits), firstMs, firstMs, keywordOnly: true)
                        : UiText.KeywordPhase(fast.Hits.Count);
                }
                else
                {
                    if (fast is not null) firstMs = fast.Elapsed.TotalMilliseconds;
                    if (selectedMode == SearchMode.Keyword)
                    {
                        if (Hits.Count > 0) ApplyHits(Array.Empty<SearchHit>(), preserveSelection: false, q, kind);
                        ViewState = SearchViewState.NoResults;
                        StatusText = UiText.NoResult;
                        return;
                    }
                    // In Hybrid mode, keep previous results on screen during semantic lookup instead of flashing blank.
                    StatusText = UiText.KeywordPhase(0);
                }

                if (selectedMode == SearchMode.Keyword)
                {
                    ViewState = Hits.Count == 0 ? SearchViewState.NoResults : SearchViewState.Results;
                    return;
                }

                if (keywordShown && searchDebounce > TimeSpan.Zero && SemanticRefinementDelay > TimeSpan.Zero)
                    await Task.Delay(SemanticRefinementDelay, ct);
            }

            // Phase 2: fast hybrid or semantic pass (skipping cold/slow rerank so results render immediately).
            SearchResponse full;
            try
            {
                full = await backend.SearchAsync(new SearchRequest(q, Limit: 60, Mode: selectedMode, Kind: kind, MinScore: 0.25, SkipReranker: true), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && keywordShown)
            {
                if (IsStale(seq, ct)) return;
                SetNotice(UiText.SemanticUnavailable);
                StatusText = UiText.Completed(fast!.Hits.Count, FileCount(fast.Hits), firstMs, firstMs, keywordOnly: true);
                AppLog.Warn("hybrid search failed; keeping keyword results", ex);
                return;
            }
            if (IsStale(seq, ct)) return;

            if (keywordShown && userNavigatedSinceQuery && SelectedIndex > 0)
            {
                var (candidateRows, _) = BuildRowsAndGroups(full.Hits, existingByKey: null, q, kind);
                var candidateKeys = candidateRows.Select(RowKey).ToArray();
                if (!candidateKeys.SequenceEqual(Hits.Select(RowKey), StringComparer.Ordinal))
                {
                    pendingSemanticResult = new PendingSemanticSnapshot(
                        full.Hits, full.Notice, q, kind, firstMs, full.Elapsed.TotalMilliseconds, full.SemanticAvailable);
                    OnPropertyChanged(nameof(HasPendingSemanticRefinement));
                    OnPropertyChanged(nameof(PendingSemanticText));
                    StatusText = UiText.Completed(Hits.Count, FileCount(fast!.Hits), firstMs, full.Elapsed.TotalMilliseconds,
                        keywordOnly: !full.SemanticAvailable);
                    return;
                }
            }

            ApplyHits(full.Hits, preserveSelection: keywordShown, q, kind);
            SetNotice(full.Notice);
            if (!keywordShown) firstMs = full.Elapsed.TotalMilliseconds;
            StatusText = full.Hits.Count == 0
                ? UiText.NoResult
                : UiText.Completed(full.Hits.Count, FileCount(full.Hits), firstMs, full.Elapsed.TotalMilliseconds, keywordOnly: !full.SemanticAvailable && full.Hits.All(h => h.MatchType == "keyword"));
            ViewState = Hits.Count == 0 ? SearchViewState.NoResults : SearchViewState.Results;

            // Phase 3: zero-re-search direct neural rerank refinement on Phase-2 hydrated hits.
            // Keep IsLoading active until Phase 3 settles so the user never sees a premature "locked" state.
            if (full.SemanticAvailable && full.Hits.Count >= 2)
            {
                try
                {
                    var reranked = await backend.RefineHitsWithRerankerAsync(
                        q,
                        full.Hits,
                        filters: null,
                        code: string.Equals(kind, "code", StringComparison.OrdinalIgnoreCase),
                        ct);
                    if (IsStale(seq, ct) || reranked is null || reranked.Hits.Count == 0) return;

                    var (candidateRows, _) = BuildRowsAndGroups(reranked.Hits, existingByKey: null, q, kind);
                    var candidateKeys = candidateRows.Select(RowKey).ToArray();
                    if (candidateKeys.SequenceEqual(Hits.Select(RowKey), StringComparer.Ordinal))
                        return;

                    if (userNavigatedSinceQuery)
                    {
                        pendingSemanticResult = new PendingSemanticSnapshot(
                            reranked.Hits, reranked.Notice ?? full.Notice, q, kind, firstMs, full.Elapsed.TotalMilliseconds + reranked.Elapsed.TotalMilliseconds, reranked.SemanticAvailable);
                        OnPropertyChanged(nameof(HasPendingSemanticRefinement));
                        OnPropertyChanged(nameof(PendingSemanticText));
                        return;
                    }

                    ApplyHits(reranked.Hits, preserveSelection: true, q, kind);
                    SetNotice(reranked.Notice ?? full.Notice);
                    StatusText = UiText.Completed(reranked.Hits.Count, FileCount(reranked.Hits), firstMs, full.Elapsed.TotalMilliseconds + reranked.Elapsed.TotalMilliseconds,
                        keywordOnly: !reranked.SemanticAvailable && reranked.Hits.All(h => h.MatchType == "keyword"));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Keep fast Phase-2 Hybrid hits if optional background rerank fails.
                }
                finally
                {
                    if (Interlocked.Read(ref querySequence) == seq)
                        IsLoading = false;
                }
            }
            else if (Interlocked.Read(ref querySequence) == seq)
            {
                IsLoading = false;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal when typing fast
        }
        catch (Exception ex)
        {
            AppLog.Warn("QuickSearchViewModel.ExecuteSearchAsync", ex);
            if (!IsStale(seq, ct))
            {
                selectedIndex = -1;
                try
                {
                    Hits.Clear();
                    ReplaceHitGroups([]);
                }
                catch (Exception clearEx)
                {
                    AppLog.Warn("QuickSearchViewModel.ClearOnError", clearEx);
                }
                OnPropertyChanged(nameof(SelectedIndex));
                OnPropertyChanged(nameof(SelectedItem));
                HasNotice = true;
                NoticeText = UiText.SearchError(ex.Message);
                StatusText = UiText.SearchFailed;
                ViewState = SearchViewState.Error;
            }
        }
        finally
        {
            if (Interlocked.Read(ref querySequence) == seq)
            {
                IsLoading = false;
                if (ViewState == SearchViewState.Searching)
                    ViewState = Hits.Count == 0 ? SearchViewState.NoResults : SearchViewState.Results;
            }
        }
    }

    private static int FileCount(IReadOnlyList<SearchHit> hits) => hits.Select(h => h.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    private bool IsStale(long seq, CancellationToken ct) => ct.IsCancellationRequested || Interlocked.Read(ref querySequence) != seq;

    private void SetNotice(string? notice)
    {
        var text = UiText.LocalizeNotice(notice);
        HasNotice = !string.IsNullOrEmpty(text);
        NoticeText = text;
    }

    private static string HitIdentityKey(SearchHit hit) =>
        $"{hit.Kind}|{hit.Path}|{hit.Source?.Location.Page}|{hit.Source?.Location.Paragraph}|{hit.Source?.Location.Sheet}|{hit.Source?.Location.Range}|{hit.Location}|{hit.SegmentKind}";

    private static string RowIdentityKey(SearchItemViewModel row) =>
        (row.IsSecondary ? "2|" : "1|") + HitIdentityKey(row.Hit);

    private static string RowKey(SearchItemViewModel row) =>
        $"{RowIdentityKey(row)}|{row.MoreHits.Count}|{(row.IsBestMatch ? 1 : 0)}|{row.SectionHeaderTitle}|{row.SectionHeaderCount}";

    /// <summary>Files whose extra hits are currently shown. Survives refinement so a refresh never folds a group the user opened.</summary>
    private readonly HashSet<string> expandedFiles = new(StringComparer.OrdinalIgnoreCase);

    private static List<SearchHit> SynthesizeMatchingFolders(IReadOnlyList<SearchHit> hits, string rawQuery)
    {
        if (hits.Count == 0 || string.IsNullOrWhiteSpace(rawQuery) || rawQuery.TrimStart().StartsWith("code:", StringComparison.OrdinalIgnoreCase))
            return [];

        var terms = rawQuery.Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.Contains(':', StringComparison.Ordinal))
            .Select(t => t.Trim('"', '\'', '，', '。', ',', ';'))
            .Where(t => t.Length >= 2 || (t.Length == 1 && t[0] >= 0x4E00 && t[0] <= 0x9FFF))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (terms.Length == 0) return [];

        var dirMtimes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hits)
        {
            if (string.Equals(h.Kind, "folder", StringComparison.OrdinalIgnoreCase)) continue;
            var dir = Path.GetDirectoryName(h.Path);
            for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(dir); depth++)
            {
                var leaf = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(leaf)) break;
                if (terms.All(t => leaf.Contains(t, StringComparison.OrdinalIgnoreCase)))
                {
                    double mt = h.ModifiedTime ?? 0;
                    if (!dirMtimes.TryGetValue(dir, out var cur) || mt > cur)
                        dirMtimes[dir] = mt;
                }
                var parent = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                dir = parent;
            }
        }
        if (dirMtimes.Count == 0) return [];

        var trimmedQuery = rawQuery.Trim();
        var ordered = dirMtimes
            .OrderByDescending(kv => string.Equals(Path.GetFileName(kv.Key), trimmedQuery, StringComparison.OrdinalIgnoreCase))
            .ThenBy(kv => kv.Key.Length)
            .Take(3)
            .ToArray();

        return ordered.Select((kv, idx) => new SearchHit(
            FileId: -1000L - idx,
            Path: kv.Key,
            Kind: "folder",
            Score: Math.Clamp(hits[0].Score, 0.5, 0.99),
            MatchType: "keyword",
            Excerpt: null,
            Location: null,
            LocationEnd: null,
            SegmentKind: "folder",
            Source: null,
            Channels: new[] { "folder" },
            FileSize: null,
            ModifiedTime: kv.Value > 0 ? kv.Value : null)).ToList();
    }

    private static (string Key, string Title, string DrillKind) BucketFor(SearchItemViewModel row)
    {
        if (row.IsFolder) return ("folder", "文件夹", "folder");
        return row.Kind.ToLowerInvariant() switch
        {
            "doc" or "document" => ("doc", "文档", "doc"),
            "pdf" => ("pdf", "PDF 文档", "pdf"),
            "image" or "picture" => ("image", "图片", "image"),
            "screenshot" => ("screenshot", "屏幕截图", "screenshot"),
            "audio" => ("audio", "音频", "audio"),
            "video" => ("video", "视频", "video"),
            "code" => ("code", "代码", "code"),
            _ => ("doc", "文档", "doc")
        };
    }

    private static readonly string[] BucketOrder = ["文件夹", "文档", "PDF 文档", "图片", "屏幕截图", "音频", "视频", "代码"];

    private (List<SearchItemViewModel> Rows, List<SearchHitGroup> Groups) BuildRowsAndGroups(
        IReadOnlyList<SearchHit> hits,
        Dictionary<string, SearchItemViewModel>? existingByKey,
        string rawQuery = "",
        string? effectiveKind = null)
    {
        var order = new List<string>();
        var byPath = new Dictionary<string, List<SearchHit>>(StringComparer.OrdinalIgnoreCase);
        foreach (var hit in hits)
        {
            if (!byPath.TryGetValue(hit.Path, out var list))
            {
                byPath[hit.Path] = list = [];
                order.Add(hit.Path);
            }
            list.Add(hit);
        }

        SearchItemViewModel ReuseOrCreate(SearchHit h, IReadOnlyList<SearchHit>? more, bool isSecondary)
        {
            var probe = new SearchItemViewModel(h, more, isSecondary);
            var idKey = RowIdentityKey(probe);
            if (existingByKey is not null && existingByKey.TryGetValue(idKey, out var cached) && cached.MoreHits.Count == (more?.Count ?? 0))
            {
                cached.IsBestMatch = false;
                cached.SectionHeaderTitle = null;
                cached.SectionHeaderCount = 0;
                cached.SectionDrillKind = null;
                cached.HighlightQuery = rawQuery;
                cached.AttachThemeAnchor(themeAnchor);
                return cached;
            }
            probe.HighlightQuery = rawQuery;
            probe.AttachThemeAnchor(themeAnchor);
            return probe;
        }

        var primaries = new List<SearchItemViewModel>(order.Count + 3);
        foreach (var path in order)
        {
            var list = byPath[path];
            var primary = ReuseOrCreate(list[0], list.Skip(1).ToArray(), false);
            if (primary.MoreHits.Count > 0 && expandedFiles.Contains(path))
                primary.GroupExpanded = true;
            primaries.Add(primary);
        }

        if (effectiveKind is null && primaries.Count > 0 && !primaries.Any(p => p.IsFolder))
        {
            var folders = SynthesizeMatchingFolders(hits, rawQuery);
            if (folders.Count > 0)
            {
                bool promoteFolder = WinSight.Infrastructure.Search.BestMatchEvaluator.ShouldPromoteSynthesizedFolder(
                    folders[0].Path, primaries[0].Hit, rawQuery);

                var folderVms = folders.Select(f => ReuseOrCreate(f, null, false)).ToList();
                if (promoteFolder) primaries.InsertRange(0, folderVms);
                else primaries.InsertRange(1, folderVms);
            }
        }

        if (primaries.Count == 0) return ([], []);

        bool promoteBest = WinSight.Infrastructure.Search.BestMatchEvaluator.ShouldPromoteBestMatch(
            primaries.Select(p => p.Hit).ToArray(), rawQuery);
        primaries[0].IsBestMatch = promoteBest;
        var builtGroups = new List<SearchHitGroup>();

        void AppendWithChildren(List<SearchItemViewModel> target, SearchItemViewModel p)
        {
            target.Add(p);
            if (p.GroupExpanded && p.MoreHits.Count > 0)
                target.AddRange(p.MoreHits.Select(more => ReuseOrCreate(more, null, true)));
        }

        if (effectiveKind is null && primaries.Count > 1)
        {
            int bucketStart = 0;
            if (promoteBest)
            {
                var bestItems = new List<SearchItemViewModel>();
                AppendWithChildren(bestItems, primaries[0]);
                builtGroups.Add(new SearchHitGroup("best", "最佳匹配", null, bestItems));
                bucketStart = 1;
            }

            var buckets = new Dictionary<string, (string Key, string DrillKind, List<SearchItemViewModel> Items)>(StringComparer.Ordinal);
            for (int i = bucketStart; i < primaries.Count; i++)
            {
                var (key, title, drill) = BucketFor(primaries[i]);
                if (!buckets.TryGetValue(title, out var entry))
                    buckets[title] = entry = (key, drill, []);
                AppendWithChildren(entry.Items, primaries[i]);
            }

            foreach (var title in BucketOrder)
            {
                if (!buckets.TryGetValue(title, out var entry) || entry.Items.Count == 0) continue;
                builtGroups.Add(new SearchHitGroup(entry.Key, title, entry.DrillKind, entry.Items));
            }
        }
        else
        {
            var flatItems = new List<SearchItemViewModel>(primaries.Count * 2);
            foreach (var p in primaries) AppendWithChildren(flatItems, p);
            var (_, singleTitle, _) = BucketFor(primaries[0]);
            var groupTitle = effectiveKind is null ? (promoteBest ? "最佳匹配" : singleTitle) : singleTitle;
            builtGroups.Add(new SearchHitGroup(effectiveKind ?? "all", groupTitle, null, flatItems));
        }

        var flatRows = new List<SearchItemViewModel>(primaries.Count * 2);
        foreach (var g in builtGroups) flatRows.AddRange(g);
        return (flatRows, builtGroups);
    }

    private void ApplyHits(IReadOnlyList<SearchHit> hits, bool preserveSelection, string rawQuery = "", string? effectiveKind = null)
    {
        var existingByKey = new Dictionary<string, SearchItemViewModel>(Hits.Count, StringComparer.Ordinal);
        foreach (var item in Hits)
            existingByKey.TryAdd(RowIdentityKey(item), item);

        var (rows, groups) = BuildRowsAndGroups(hits, existingByKey, rawQuery, effectiveKind);
        if (string.IsNullOrEmpty(effectiveKind))
        {
            if (rows.Count == 0)
            {
                FacetCounts = null;
            }
            else
            {
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                int primaryTotal = 0;
                foreach (var r in rows)
                {
                    if (r.IsSecondary) continue;
                    primaryTotal++;
                    var key = BucketFor(r).Key;
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                counts["all"] = primaryTotal;
                FacetCounts = counts;
            }
        }
        var incoming = rows.Select(RowKey).ToArray();
        if (incoming.Length == Hits.Count && incoming.SequenceEqual(Hits.Select(RowKey), StringComparer.Ordinal))
        {
            foreach (var item in Hits) item.HighlightQuery = rawQuery;
            if (Hits.Count > 0 && selectedIndex < 0) SelectedIndex = 0;
            OnPropertyChanged(nameof(IsRefining));
            MaybePrewarmPreviewWorker();
            return;
        }

        var keep = preserveSelection && SelectedItem is { } current ? RowIdentityKey(current) : null;
        var prevItem = SelectedItem;
        selectedIndex = -1;

        SyncFlatHits(rows);
        ReplaceHitGroups(groups);

        var incomingIds = rows.Select(RowIdentityKey).ToArray();
        var index = keep is null ? -1 : Array.IndexOf(incomingIds, keep);
        var nextIndex = index >= 0 ? index : Hits.Count > 0 ? 0 : -1;
        SelectedIndex = nextIndex;
        if (nextIndex < 0 && prevItem is not null)
            OnPropertyChanged(nameof(SelectedItem));

        OnPropertyChanged(nameof(IsRefining));
        ViewState = Hits.Count == 0 ? SearchViewState.Searching : SearchViewState.Results;
        MaybePrewarmPreviewWorker();
    }

    private void SyncFlatHits(List<SearchItemViewModel> rows)
    {
        if (Hits.Count == 0 || rows.Count == 0)
        {
            Hits.Clear();
            foreach (var r in rows) Hits.Add(r);
            return;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            if (i < Hits.Count)
            {
                if (!ReferenceEquals(Hits[i], rows[i])) Hits[i] = rows[i];
            }
            else Hits.Add(rows[i]);
        }
        while (Hits.Count > rows.Count) Hits.RemoveAt(Hits.Count - 1);
    }

    private void ReplaceHitGroups(IReadOnlyList<SearchHitGroup> groups)
    {
        if (groups.Count == 0)
        {
            if (hitGroups.Count > 0)
                hitGroups.Clear();
            return;
        }

        for (int i = 0; i < groups.Count; i++)
        {
            var incoming = groups[i];
            if (i < hitGroups.Count)
            {
                var current = hitGroups[i];
                if (string.Equals(current.Key, incoming.Key, StringComparison.Ordinal)
                    && string.Equals(current.Title, incoming.Title, StringComparison.Ordinal)
                    && string.Equals(current.DrillKind, incoming.DrillKind, StringComparison.Ordinal))
                {
                    current.SyncItems(incoming);
                }
                else
                {
                    hitGroups[i] = incoming;
                }
            }
            else
            {
                hitGroups.Add(incoming);
            }
        }
        while (hitGroups.Count > groups.Count)
            hitGroups.RemoveAt(hitGroups.Count - 1);
    }

    public void ToggleGroup(SearchItemViewModel? primary)
    {
        if (primary is null || primary.IsSecondary || primary.MoreHits.Count == 0) return;
        var index = Hits.IndexOf(primary);
        if (index < 0) return;
        var targetGroup = HitGroups.FirstOrDefault(g => g.Contains(primary));
        var groupIndex = targetGroup?.IndexOf(primary) ?? -1;
        var selected = SelectedItem;
        var path = primary.Path;

        if (primary.GroupExpanded)
        {
            while (index + 1 < Hits.Count && Hits[index + 1].IsSecondary && string.Equals(Hits[index + 1].Path, path, StringComparison.OrdinalIgnoreCase))
                Hits.RemoveAt(index + 1);
            if (targetGroup is not null && groupIndex >= 0)
            {
                while (groupIndex + 1 < targetGroup.Count && targetGroup[groupIndex + 1].IsSecondary && string.Equals(targetGroup[groupIndex + 1].Path, path, StringComparison.OrdinalIgnoreCase))
                    targetGroup.RemoveAt(groupIndex + 1);
            }
            primary.GroupExpanded = false;
            expandedFiles.Remove(path);
            if (selected is { IsSecondary: true } && !Hits.Contains(selected)) selected = primary;
        }
        else
        {
            var at = index + 1;
            var gAt = groupIndex + 1;
            foreach (var more in primary.MoreHits)
            {
                var child = new SearchItemViewModel(more, null, isSecondary: true) { HighlightQuery = query };
                child.AttachThemeAnchor(themeAnchor);
                Hits.Insert(at++, child);
                if (targetGroup is not null && groupIndex >= 0) targetGroup.Insert(gAt++, child);
            }
            primary.GroupExpanded = true;
            expandedFiles.Add(path);
        }

        selectedIndex = -1;
        targetGroup?.RefreshCountText();
        SelectedIndex = selected is null ? -1 : Hits.IndexOf(selected);
        OnPropertyChanged(nameof(SelectedItem));
    }

    /// <summary>Folds the group a secondary row belongs to and selects its file row (keyboard Left on a child).</summary>
    public void CollapseGroupOf(SearchItemViewModel? row)
    {
        if (row is null) return;
        var primary = row.IsSecondary
            ? Hits.FirstOrDefault(h => !h.IsSecondary && string.Equals(h.Path, row.Path, StringComparison.OrdinalIgnoreCase))
            : row;
        if (primary is { GroupExpanded: true }) ToggleGroup(primary);
    }

    /// <summary>Drops every row of a file, e.g. after its authorization was revoked.</summary>
    private void RemoveRows(SearchItemViewModel item)
    {
        for (var i = Hits.Count - 1; i >= 0; i--)
            if (string.Equals(Hits[i].Path, item.Path, StringComparison.OrdinalIgnoreCase)) Hits.RemoveAt(i);
        for (var g = HitGroups.Count - 1; g >= 0; g--)
        {
            var group = HitGroups[g];
            for (var j = group.Count - 1; j >= 0; j--)
                if (string.Equals(group[j].Path, item.Path, StringComparison.OrdinalIgnoreCase)) group.RemoveAt(j);
            if (group.Count == 0) HitGroups.RemoveAt(g);
            else group.RefreshCountText();
        }
        expandedFiles.Remove(item.Path);
    }

    public async Task<bool> OpenHitAsync(SearchItemViewModel? item)
    {
        if (item is null) return false;
        RecordCurrentQuery();

        // NM-UI-06: Asynchronously load latest settings before action
        var settings = await backend.LoadSettingsAsync();
        var plan = FileActionPlanner.PlanOpen(item.Path, item.Kind, item.Location, settings, dataDir);

        if (!plan.IsAuthorized)
        {
            // Revoked scope: remove outdated hit from results list
            RemoveRows(item);
            HasNotice = true;
            NoticeText = UiText.NotAuthorized(plan.DenialReason);
            StatusText = UiText.ActionBlocked;
            return false;
        }

        var result = await FileActionService.ExecutePlanAsync(plan);
        if (!result.Success)
        {
            HasNotice = true;
            NoticeText = result.Message;
            StatusText = UiText.ActionFailed;
            return false;
        }

        if (!string.IsNullOrEmpty(result.Message))
        {
            HasNotice = true;
            NoticeText = result.Message;
            StatusText = result.Message;
        }
        backend.RecordHitInteraction(item.Path, query, 1.0);
        return true;
    }

    public async Task<bool> RevealHitAsync(SearchItemViewModel? item)
    {
        if (item is null) return false;

        var settings = await backend.LoadSettingsAsync();
        var plan = FileActionPlanner.PlanReveal(item.Path, item.Kind, settings, dataDir);

        if (!plan.IsAuthorized)
        {
            RemoveRows(item);
            HasNotice = true;
            NoticeText = UiText.NotAuthorized(plan.DenialReason);
            StatusText = UiText.ActionBlocked;
            return false;
        }

        var result = await FileActionService.ExecutePlanAsync(plan);
        if (result.Success)
            backend.RecordHitInteraction(item.Path, query, 0.6);
        return result.Success;
    }

    public async Task<bool> CopyHitAsync(SearchItemViewModel? item)
    {
        if (item is null) return false;

        var settings = await backend.LoadSettingsAsync();
        var plan = FileActionPlanner.PlanCopy(item.Path, item.Kind, settings, dataDir);

        if (!plan.IsAuthorized)
        {
            RemoveRows(item);
            HasNotice = true;
            NoticeText = UiText.NotAuthorized(plan.DenialReason);
            StatusText = UiText.ActionBlocked;
            return false;
        }

        var result = await FileActionService.ExecutePlanAsync(plan);
        if (!string.IsNullOrEmpty(result.Message))
        {
            StatusText = result.Message;
        }
        if (result.Success)
            backend.RecordHitInteraction(item.Path, query, 0.5);
        return result.Success;
    }

    public async Task<bool> ShareHitAsync(SearchItemViewModel? item, IntPtr hwnd)
    {
        if (item is null) return false;

        var settings = await backend.LoadSettingsAsync();
        var (allowed, reason) = FileActionPlanner.CheckAuthorization(item.Path, item.Kind, settings, dataDir);
        if (!allowed)
        {
            RemoveRows(item);
            HasNotice = true;
            NoticeText = UiText.NotAuthorized(reason);
            StatusText = UiText.ActionBlocked;
            return false;
        }

        var result = WindowsShareService.TryShowShareUI(hwnd, item.Path, item.FileName, item.IsFolder);
        if (!result.Success && !string.IsNullOrEmpty(result.Message))
        {
            HasNotice = true;
            NoticeText = result.Message;
        }
        return result.Success;
    }

    public Task<ISourcePreview> PreviewAsync(SearchItemViewModel item,CancellationToken token=default) =>
        backend.PreviewSourceAsync(item.Hit,item.Kind.Equals("code",StringComparison.OrdinalIgnoreCase),token);
    public Task<ISourcePreview> PreviewPageAsync(SearchItemViewModel item, int pageNumber, CancellationToken token = default) =>
        backend.PreviewSourcePageAsync(item.Hit, pageNumber, item.Kind.Equals("code", StringComparison.OrdinalIgnoreCase), token);
    public bool HasCachedPreview(SearchItemViewModel item, int? overridePage = null) =>
        backend.HasCachedPreview(item.Hit, overridePage);
    public void PrefetchPreview(SearchItemViewModel item, int? overridePage = null) =>
        backend.PrefetchPreview(item.Hit, overridePage, item.Kind.Equals("code", StringComparison.OrdinalIgnoreCase));
    public Task<SourceNavigationResult> NavigateAsync(SearchItemViewModel item,CancellationToken token=default) =>
        backend.NavigateSourceAsync(item.Hit,item.Kind.Equals("code",StringComparison.OrdinalIgnoreCase),token);

    public async Task<bool> OpenCurrentAsync() => await OpenHitAsync(SelectedItem);
    public async Task<bool> RevealCurrentAsync() => await RevealHitAsync(SelectedItem);
    public async Task<bool> CopyCurrentAsync() => await CopyHitAsync(SelectedItem);

}

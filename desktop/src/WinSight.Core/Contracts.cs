namespace WinSight.Core;

public enum SearchMode { Hybrid, Keyword, Semantic }
public enum IndexingControlState { Running, Pausing, Paused }
public sealed class IndexingPausedException() : InvalidOperationException("Indexing is paused or pausing.");
public sealed record SearchRequest(string Query, int Limit = 200, SearchMode Mode = SearchMode.Hybrid,
    string? Kind = null, string? Root = null, IReadOnlyList<SearchField>? Filters = null,
    double MinScore = 0.0, bool SkipReranker = false);
public sealed record MultiHopProvenance(int Hop, string BridgeTerm, string ViaPath, string? ViaLocation = null);
public sealed record MultiHopStageTimings(double Hop1Ms, double BridgeExtractMs, double Hop2Ms, double RerankMs);
public sealed record MultiHopSearchRequest(string Query, int Limit = 60, SearchMode Mode = SearchMode.Hybrid,
    string? Kind = null, string? Root = null, IReadOnlyList<SearchField>? Filters = null,
    double MinScore = 0.0, int MaxBridgeQueries = 4, bool IncludeCodeFederation = true);
public sealed record MultiHopSearchResponse(IReadOnlyList<SearchHit> Hits, TimeSpan Elapsed,
    bool SemanticAvailable, bool Hop2Triggered, IReadOnlyList<string> BridgeQueries,
    string? EarlyStopReason = null, string? Notice = null, bool LexicalDegraded = false,
    MultiHopStageTimings? Timings = null);
public sealed record SearchHit(long FileId, string Path, string Kind, double Score, string MatchType,
    string? Excerpt = null, double? Location = null, double? LocationEnd = null, string? SegmentKind = null,
    SourceAnchor? Source = null, IReadOnlyList<string>? Channels = null, long? FileSize = null, double? ModifiedTime = null,
    MultiHopProvenance? Provenance = null)
{
    // Two searches over unchanged data must give equal hits; the default record equality would compare the channel list by reference.
    public bool Equals(SearchHit? other) => other is not null && FileId == other.FileId && Path == other.Path && Kind == other.Kind
        && Score.Equals(other.Score) && MatchType == other.MatchType && Excerpt == other.Excerpt && Location == other.Location
        && LocationEnd == other.LocationEnd && SegmentKind == other.SegmentKind && Equals(Source, other.Source)
        && FileSize == other.FileSize && Nullable.Equals(ModifiedTime, other.ModifiedTime)
        && Equals(Provenance, other.Provenance)
        && (Channels is null ? other.Channels is null : other.Channels is not null && Channels.SequenceEqual(other.Channels));

    public override int GetHashCode() => HashCode.Combine(
        HashCode.Combine(FileId, Path, Kind, Score, MatchType, Location, SegmentKind, Channels?.Count ?? -1),
        FileSize, ModifiedTime, Provenance);
}
public sealed record SearchResponse(IReadOnlyList<SearchHit> Hits, TimeSpan Elapsed,
    bool SemanticAvailable, string? Notice = null, bool LexicalDegraded = false);
public sealed record IndexSegment(string Kind, string Modality, double? Location, double? LocationEnd,
    string? Excerpt, float[]? Vector = null, SourceAnchor? Source = null);
public sealed record SearchField(string Name, string Value);
public sealed record SourceLocation(string Type, int? Page = null, int? Paragraph = null,
    string? Sheet = null, string? Range = null, string? Part = null);
public sealed record OcrTextRegion(int Line, double Left, double Top, double Width, double Height, string? Text = null);
public sealed record SourceAnchor(SourceLocation Location, string Channel = "body",
    IReadOnlyList<SearchField>? Fields = null, IReadOnlyList<OcrTextRegion>? Regions = null)
{
    public bool Equals(SourceAnchor? other) => other is not null
        && Equals(Location, other.Location)
        && string.Equals(Channel, other.Channel, StringComparison.Ordinal)
        && (Fields is null ? other.Fields is null : other.Fields is not null && Fields.SequenceEqual(other.Fields))
        && (Regions is null ? other.Regions is null : other.Regions is not null && Regions.SequenceEqual(other.Regions));

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Location);
        hc.Add(Channel, StringComparer.Ordinal);
        if (Fields is not null)
        {
            hc.Add(Fields.Count);
            foreach (var f in Fields) hc.Add(f);
        }
        if (Regions is not null)
        {
            hc.Add(Regions.Count);
            foreach (var r in Regions) hc.Add(r);
        }
        return hc.ToHashCode();
    }
}
public sealed record DocumentExtractionOptions(bool IncludeWordComments = false, bool IncludeWordHeadersFooters = false);
public sealed record IndexedFile(long Id, string Path, string Kind, long Size, double ModifiedTime,
    string State, string? Detail, string? Info, IReadOnlyList<IndexSegment> Segments);
public sealed record ReconcileFileHeader(long Id, string Path, string Kind, long Size, double ModifiedTime,
    string State, string? Detail, bool HasNativeMediaRev, bool HasLegacyOfficeRev, bool HasSourceSha256);
public sealed record BatchFileUpsert(IndexedFile File, string TaskPath, string? Tombstone = null, string? ExpectedTaskState = null, DateTimeOffset? ExpectedTaskDueUtc = null, int? ExpectedTaskAttempts = null);
public sealed record KeywordMatch(long FileId, double Rank);
public sealed record IndexProgress(string Phase, string? Path, int Completed, int Failed, int Partial,
    string? Detail = null);
public sealed record IndexTask(string Path, string Root, bool Code, string Kind, string? Tombstone,
    string State, int Attempts, DateTimeOffset DueUtc, DateTimeOffset SeenUtc, string? Reason = null);
public sealed record IndexRequest(IReadOnlyList<string> Roots, IReadOnlyList<string>? Excluded = null,
    IReadOnlyList<string>? SkipTypes = null, bool Code = false, bool Force = false,
    long MaxFileBytes = 32 * 1024 * 1024, DocumentExtractionOptions? Documents = null, bool AllowPowerPointAutomation = false,
    bool DeferComplexParse = true, int MaxFileSeconds = 25, bool GeneratePageImages = false);
public sealed record EngineStatus(int Files, int Done, int Pending, int Partial, int Failed,
    string IndexPath, string? Detail = null, IndexingControlState IndexingState = IndexingControlState.Running,
    SystemResourceDiagnostics? Resources = null);
public sealed record FoundryProbe(string Sdk, IReadOnlyList<string> DeviceTypes, IReadOnlyList<FoundryProvider> Providers, string? Error = null);
public sealed record FoundryProvider(string Name, bool Registered);
public sealed record McpConsoleStatus(int Pending, int Claimed, int Completed, IReadOnlyList<string> Recent,
    string HttpState, string BridgePath, IReadOnlyList<string> Notes);

public sealed record IndexMigrationResult(string Phase, string Source, string Target, string Detail);

public sealed record ModelInventory(string EmbeddingModel, string EmbeddingRevision, string EmbeddingProfile, string EmbeddingDevice,
    string OcrEngine, string OcrVersion, string OcrProfile, string OcrDevice, string Notes);

public sealed record ClientConfigPreview(bool FileExists, bool AlreadyConnected, bool Blocked, string Summary, string? BlockReason = null, string? BackupPath = null);

public sealed record WinMlProbe(string OrtVersion, IReadOnlyList<string> Libraries, IReadOnlyList<string> Available, IReadOnlyList<WinMlDevice> Devices, string? Error = null);
public sealed record WinMlDevice(string Ep, string Type, int DeviceId, int VendorId);

public sealed record FoundryInstallResult(bool Success, string Status, IReadOnlyList<string> Registered, IReadOnlyList<string> Failed, string? Error = null);

public sealed record IndexBudgetState(string Class, int ExtractConcurrency, int InferenceConcurrency, string State);
public sealed record NpuDriverDiagnostic(bool Detected, string DeviceName, string? ProviderName,
    string? DriverVersion, string? MatchingDeviceId, bool? MeetsAmdXdna2Baseline, string Status);
public sealed record ResidentHostEstimate(string Host, long EstimatedBytes, int ActiveSlots);
public sealed record MemoryAdmissionSnapshot(ulong TotalPhysicalBytes, ulong AvailablePhysicalBytes, double CommitPercent,
    ulong NpuSharedCapBytes, ulong OsFloorBytes, ulong SafeResidentBudgetBytes, ulong EstimatedResidentBytes,
    ulong RemainingHeadroomBytes, int RecommendedOcrWorkers, bool TrimRecommended, string Verdict,
    IReadOnlyList<ResidentHostEstimate> ActiveHosts);
public sealed record SystemResourceDiagnostics(string HardwareTier, NpuDriverDiagnostic Npu,
    MemoryAdmissionSnapshot Admission, bool AllowBatteryNpuQuietBackfill);
public sealed record IndexingQueueStatus(int Pending, int Stabilizing, int Ready, int Running, int Failed, int Deferred, long Dropped,
    long WatcherOverflows, DateTimeOffset? LastReconcileUtc, string UsnState, IReadOnlyList<IndexBudgetState> Budgets);
public sealed record FailedFileRecord(string Path, string Kind, long Size, string Detail);
public sealed record EmbeddingInput(string Operation, string Value, int Budget = 280);
public sealed record EmbeddingResult(float[]? Vector, string? Error = null);
public sealed record EmbeddingInfo(string ProfileId, int Dimension, string Runtime, string Model,
    string Revision, string RequestedProvider, string Validation,
    IReadOnlyList<string> Capabilities, string BackendStatus = "");

public interface ISearchService
{
    Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default);
}
public interface IIndexService
{
    Task IndexAsync(IndexRequest request, IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<IndexingQueueStatus> GetIndexingQueueStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new IndexingQueueStatus(0, 0, 0, 0, 0, 0, 0, 0, null, "not-implemented", Array.Empty<IndexBudgetState>()));
    Task<IReadOnlyList<string>> GetFailureSummaryAsync(int limit = 5, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
    Task<IReadOnlyList<FailedFileRecord>> GetFailedFilesAsync(int limit = 500, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<FailedFileRecord>>([]);
}
public interface IIndexRepository : IAsyncDisposable
{
    string DatabasePath { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IndexedFile>> ReadFilesAsync(CancellationToken cancellationToken = default);
    /// <summary>Reads only the file metadata (path, kind, size, mtime, state, detail, info) without materialising segments or vectors.</summary>
    Task<IReadOnlyList<IndexedFile>> ReadFileHeadersAsync(CancellationToken cancellationToken = default) => ReadFilesAsync(cancellationToken);
    /// <summary>Reads lightweight file headers plus boolean revision flags for reconciliation without materializing info JSON blobs.</summary>
    async Task<IReadOnlyList<ReconcileFileHeader>> ReadFileReconcileHeadersAsync(CancellationToken cancellationToken = default)
    {
        var headers = await ReadFileHeadersAsync(cancellationToken).ConfigureAwait(false);
        return headers.Select(f => new ReconcileFileHeader(
            f.Id, f.Path, f.Kind, f.Size, f.ModifiedTime, f.State, f.Detail,
            HasNativeMediaRev: f.Info?.Contains("\"native_media_revision\":\"native-media-sampling-v1\"", StringComparison.Ordinal) == true,
            HasLegacyOfficeRev: f.Info?.Contains("\"sourceRevision\":\"office-source-units-v1", StringComparison.Ordinal) == true,
            HasSourceSha256: f.Info?.Contains("\"sourceSha256V1\"", StringComparison.Ordinal) == true)).ToArray();
    }
    Task<IReadOnlyList<IndexedFile>> ReadFileHeadersByPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => ReadFileHeadersAsync(cancellationToken);
    Task<IndexedFile?> GetFileAsync(string path, CancellationToken cancellationToken = default);
    Task UpsertFileAsync(IndexedFile file, CancellationToken cancellationToken = default);
    Task DeleteFileAsync(string path, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KeywordMatch>> KeywordSearchAsync(string query, int limit,
        CancellationToken cancellationToken = default);
    Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default);
    Task SetMetaAsync(string key, string value, CancellationToken cancellationToken = default);
    Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task ResetHangingTasksAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task EnqueueIndexTaskAsync(IndexTask task, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task AckTaskAsync(string taskPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task AckTasksAsync(IReadOnlyList<string> taskPaths, CancellationToken cancellationToken = default) =>
        taskPaths.Count == 0 ? Task.CompletedTask
        : taskPaths.Aggregate(Task.CompletedTask, async (previous, path) =>
        {
            await previous.ConfigureAwait(false);
            await AckTaskAsync(path, cancellationToken).ConfigureAwait(false);
        });
    Task AckTasksIfUnchangedAsync(IReadOnlyList<IndexTask> tasks, CancellationToken cancellationToken = default) =>
        AckTasksAsync(tasks.Select(t => t.Path).ToArray(), cancellationToken);

    Task EnqueueIndexTasksAsync(IReadOnlyList<IndexTask> tasks, CancellationToken cancellationToken = default) =>
        tasks.Count == 0 ? Task.CompletedTask
        : tasks.Aggregate(Task.CompletedTask, async (previous, task) =>
        {
            await previous.ConfigureAwait(false);
            await EnqueueIndexTaskAsync(task, cancellationToken).ConfigureAwait(false);
        });
    Task<IReadOnlyList<IndexTask>> ReadDueTasksAsync(int limit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<IndexTask>>([]);
    Task<IndexTask?> GetTaskAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<IndexTask?>(null);
    Task UpdateTaskStateAsync(string path, string state, int attempts, DateTimeOffset dueUtc, string? reason = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task UpdateTaskStateIfUnchangedAsync(IndexTask expected, string state, int attempts, DateTimeOffset dueUtc, string? reason = null, CancellationToken cancellationToken = default) =>
        UpdateTaskStateAsync(expected.Path, state, attempts, dueUtc, reason, cancellationToken);
    Task UpdateTasksStateAsync(IReadOnlyList<IndexTask> tasks, string state, DateTimeOffset dueUtc, CancellationToken cancellationToken = default) =>
        tasks.Count == 0 ? Task.CompletedTask
        : tasks.Aggregate(Task.CompletedTask, async (previous, task) =>
        {
            await previous.ConfigureAwait(false);
            await UpdateTaskStateAsync(task.Path, state, task.Attempts, dueUtc, task.Reason, cancellationToken).ConfigureAwait(false);
        });
    Task UpdateTasksStateIfUnchangedAsync(IReadOnlyList<IndexTask> tasks, string state, DateTimeOffset dueUtc, CancellationToken cancellationToken = default) =>
        UpdateTasksStateAsync(tasks, state, dueUtc, cancellationToken);
    Task AckTaskWithUpsertAsync(IndexedFile file, string taskPath, string? tombstone = null, CancellationToken cancellationToken = default) => UpsertFileAsync(file, cancellationToken);
    Task AckTaskWithUpsertIfUnchangedAsync(IndexedFile file, IndexTask expectedTask, string? tombstone = null, CancellationToken cancellationToken = default) =>
        AckTaskWithUpsertAsync(file, expectedTask.Path, tombstone, cancellationToken);
    async Task AckTasksWithUpsertsAsync(IReadOnlyList<BatchFileUpsert> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (var item in items)
            await AckTaskWithUpsertAsync(item.File, item.TaskPath, item.Tombstone, cancellationToken).ConfigureAwait(false);
    }
    async Task UpsertPendingFilesAsync(IReadOnlyList<IndexedFile> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var file in files)
            await UpsertFileAsync(file, cancellationToken).ConfigureAwait(false);
    }
    async Task UpsertFilesBatchAsync(IReadOnlyList<IndexedFile> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var file in files)
            await UpsertFileAsync(file, cancellationToken).ConfigureAwait(false);
    }
    bool SkipPendingMarkerForLargeBatch => false;
    Task AckTaskWithDeleteAsync(string filePath, string taskPath, CancellationToken cancellationToken = default) => DeleteFileAsync(filePath, cancellationToken);
    Task<IReadOnlyDictionary<string, IndexTask>> ReadTasksByPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        paths.Count == 0 ? Task.FromResult<IReadOnlyDictionary<string, IndexTask>>(new Dictionary<string, IndexTask>(StringComparer.OrdinalIgnoreCase))
        : ReadTasksByPathsFallbackAsync(paths, cancellationToken);

    private async Task<IReadOnlyDictionary<string, IndexTask>> ReadTasksByPathsFallbackAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, IndexTask>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var task = await GetTaskAsync(path, cancellationToken).ConfigureAwait(false);
            if (task is not null) map[path] = task;
        }
        return map;
    }

    Task UpdateTaskStatesIfUnchangedAsync(
        IReadOnlyList<(IndexTask Expected, string State, int Attempts, DateTimeOffset DueUtc, string? Reason)> updates,
        CancellationToken cancellationToken = default) =>
        updates.Count == 0 ? Task.CompletedTask
        : updates.Aggregate(Task.CompletedTask, async (previous, u) =>
        {
            await previous.ConfigureAwait(false);
            await UpdateTaskStateIfUnchangedAsync(u.Expected, u.State, u.Attempts, u.DueUtc, u.Reason, cancellationToken).ConfigureAwait(false);
        });

    Task AckTasksWithDeletesAsync(
        IReadOnlyList<(string FilePath, string TaskPath)> deletes,
        CancellationToken cancellationToken = default) =>
        deletes.Count == 0 ? Task.CompletedTask
        : deletes.Aggregate(Task.CompletedTask, async (previous, d) =>
        {
            await previous.ConfigureAwait(false);
            await AckTaskWithDeleteAsync(d.FilePath, d.TaskPath, cancellationToken).ConfigureAwait(false);
        });
    Task<int> TrimTasksAsync(int maxTasks = 50000, CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<int> ResetFailedFilesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<int> CountRetryableFailedTasksAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<DateTimeOffset?> GetNextRetryableDueUtcAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
    Task<IReadOnlyDictionary<string, int>> GetTaskCountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
    /// <summary>Counts indexed files at or below <paramref name="root"/> without materialising segments or vectors.</summary>
    async Task<int> CountFilesUnderAsync(string root, CancellationToken cancellationToken = default)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var prefix = Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + Path.DirectorySeparatorChar;
        var files = await ReadFilesAsync(cancellationToken).ConfigureAwait(false);
        return files.Count(file => string.Equals(file.Path, normalized, StringComparison.OrdinalIgnoreCase)
            || file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
    /// <summary>Counts stored segment vectors without loading them.</summary>
    async Task<long> CountVectorsAsync(CancellationToken cancellationToken = default)
    {
        var files = await ReadFilesAsync(cancellationToken).ConfigureAwait(false);
        return files.Sum(file => (long)file.Segments.Count(segment => segment.Vector is not null));
    }
    Task<IReadOnlyList<PendingEmbeddingSegment>> ReadPendingEmbeddingSegmentsAsync(int limit, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PendingEmbeddingSegment>>([]);
    Task<IReadOnlyList<PendingEmbeddingSegment>> ReadPendingEmbeddingSegmentsAsync(int limit, long afterId, CancellationToken cancellationToken = default) =>
        ReadPendingEmbeddingSegmentsAsync(limit, cancellationToken);
    Task<int> SaveBackfilledVectorsAsync(IReadOnlyList<SegmentVectorUpdate> updates, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);
    Task<IReadOnlyDictionary<string, byte[]>> ReadEmbeddingCacheAsync(
        string profileId, IReadOnlyList<byte[]> promptHashes, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, byte[]>>(new Dictionary<string, byte[]>(StringComparer.Ordinal));
    Task UpsertEmbeddingCacheAsync(
        string profileId, IReadOnlyList<(byte[] PromptHash, byte[] VecBlob)> entries, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<IReadOnlyDictionary<int, CachedOcrPage>> ReadOcrCacheAsync(
        byte[] fileSha256, string modelProfile, IReadOnlyList<int> pageIndices, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<int, CachedOcrPage>>(new Dictionary<int, CachedOcrPage>());
    Task UpsertOcrCacheAsync(
        byte[] fileSha256, string modelProfile, IReadOnlyList<CachedOcrPage> entries, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
public sealed record CachedOcrPage(int PageIndex, string Text, IReadOnlyList<OcrTextRegion> Regions, bool Truncated);
public sealed record PendingEmbeddingSegment(long Id, long FileId, string Path, string Title, string Excerpt, string Kind);
public sealed record SegmentVectorUpdate(long Id, long FileId, float[] Vector);
public interface IEmbeddingService : IAsyncDisposable
{
    Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Latency-sensitive embedding for a user query. Implementations may let it overtake queued bulk work and must not
    /// tear down shared state when the caller stops waiting. The default simply delegates to <see cref="EmbedAsync"/>.
    /// </summary>
    Task<IReadOnlyList<EmbeddingResult>> EmbedInteractiveAsync(IReadOnlyList<EmbeddingInput> inputs,
        CancellationToken cancellationToken = default) => EmbedAsync(inputs, cancellationToken);
}

public interface IHostEmbeddingService : IEmbeddingService
{
    bool TryGetVerifiedIdentity(out EmbeddingInfo info);
    Task<EmbeddingInfo> GetOrStartInfoAsync(bool interactive, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs,
        CancellationToken cancellationToken, CancellationToken preemptToken, int maxTextBatch = 32) =>
        EmbedAsync(inputs, cancellationToken);
}
public sealed record ExtractionResult(IReadOnlyList<IndexSegment> Segments, string State,
    string? Detail = null, string? Info = null);
public interface IContentExtractor
{
    bool CanExtract(string path, bool code);
    Task<ExtractionResult> ExtractAsync(string path, bool code, CancellationToken cancellationToken = default);
    Task<ExtractionResult> ExtractAsync(string path, bool code, DocumentExtractionOptions options,
        CancellationToken cancellationToken = default) => ExtractAsync(path, code, cancellationToken);
}

public sealed class AppSettings
{
    public int Version { get; set; } = 1;
    public long Revision { get; set; }
    public List<string> Folders { get; set; } = [];
    public List<string> Skipped { get; set; } = [];
    public List<string> SkipTypes { get; set; } = [];
    public List<string> CodeFolders { get; set; } = [];
    public List<string> CodeSkipped { get; set; } = [];
    public string CodeEditor { get; set; } = "default";
    public bool IncludeWordComments { get; set; }
    public bool IncludeWordHeadersFooters { get; set; }
    public string Hotkey { get; set; } = "Control+Shift+Space";
    public bool SetUp { get; set; }
    public bool BackgroundIndexingEnabled { get; set; }
    public bool CenterPanel { get; set; } = true;
    public bool IndexHoursOn { get; set; }
    public IndexHours IndexHours { get; set; } = new();
    public bool ProcessorOnly { get; set; } = true;
    /// <summary>Page rasterisation during indexing. Off by default: it dominates a full pass.</summary>
    public bool GeneratePageImages { get; set; }
    // Deferred parsing indexes text and structure first and leaves page vision, OCR and media parsing
    // to a later pass; turning this off makes every document pay the full parse cost immediately.
    public bool DeferComplexParse { get; set; } = true;
    public bool UpdateChecksOff { get; set; } = true;
    public string TrayClick { get; set; } = "panel";
    public bool OpenAtLogin { get; set; }
    // Optional HTTPS address of a small JSON feed for the manual "Check for updates" button; empty means the feature is off.
    public string? UpdateFeedUrl { get; set; }
    public string Theme { get; set; } = "Default";
    public string? IndexDirectory { get; set; }
    public string? ModelDirectory { get; set; }
    public string? InferenceExecutable { get; set; }
    public string? ManifestPath { get; set; }
    public WindowPlacement? Window { get; set; }
    public string Accelerator { get; set; } = "auto";
    // Downloads components over the network, so it is opt-in. Settings files written before this field existed stay off.
    public bool InstallExecutionProviders { get; set; } = false;
    public bool EnableMcpServer { get; set; } = false;
    /// <summary>Opt-in: allow low-power NPU quiet vector backfill on battery when charge >= 60% and battery saver is off.</summary>
    public bool AllowBatteryNpuQuietBackfill { get; set; } = false;
}
public sealed class IndexHours
{
    public int Start { get; set; } = 60;
    public int End { get; set; } = 420;
}
public sealed record WindowPlacement(double Width, double Height, int? X = null, int? Y = null,
    bool Maximized = false);
public interface ISettingsStore
{
    string SettingsPath { get; }
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

public interface ISourcePreview : IAsyncDisposable
{
    string Excerpt { get; }
    SourceAnchor? Source { get; }
    string? RasterPath { get; }
    int PixelWidth { get; }
    int PixelHeight { get; }
    string Notice { get; }
    bool SourceCurrent { get; }
    bool CanNavigate { get; }
    int PageNumber => 1;
    int? TotalPages => null;
}
public sealed record SourceNavigationResult(bool Exact, string Message, int? ProcessId = null);
public sealed record StorageMetrics(long DatabaseBytes, long TotalSegments, long EmbeddedSegments, long PreviewCacheBytes, int PreviewCacheFiles);

/// <summary>Reads and writes persisted settings.</summary>
public interface ISettingsBackend
{
    Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);
    event Action<AppSettings>? SettingsSaved { add { } remove { } }
}

public interface ISearchFrecencyStore
{
    void RecordInteraction(string path, string? query = null, double weight = 1.0);
    double GetBoost(string path, string? query = null, DateTimeOffset? nowUtc = null);
}

public sealed record RerankCandidate(long FileId, string Path, string Kind, string? Excerpt, string? SegmentKind, double BaseScore, SourceAnchor? Source = null);

public interface IHostRerankClient
{
    bool SupportsRerank { get; }
    Task<double[]> RerankAsync(string query, IReadOnlyList<string> candidates, CancellationToken cancellationToken = default);
    Task<double[]?> RerankAsync(string query, IReadOnlyList<string> candidates, bool allowColdLoad, CancellationToken cancellationToken = default) =>
        RerankAsync(query, candidates, cancellationToken).ContinueWith<double[]?>(static t => t.GetAwaiter().GetResult(), TaskContinuationOptions.ExecuteSynchronously);
    Task<double[]?> RerankAsync(string query, IReadOnlyList<string> candidates, bool allowColdLoad, int timeoutMs, CancellationToken cancellationToken = default) =>
        RerankAsync(query, candidates, allowColdLoad, cancellationToken);
}

public interface ISearchReranker
{
    bool IsAvailable { get; }
    Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default);
}

/// <summary>Queries, source preview and the model identity queries depend on.</summary>
public interface ISearchBackend
{
    Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default);
    async Task<MultiHopSearchResponse> SearchMultiHopAsync(MultiHopSearchRequest request, CancellationToken cancellationToken = default)
    {
        var r = await SearchAsync(new SearchRequest(request.Query, request.Limit, request.Mode, request.Kind, request.Root, request.Filters, request.MinScore), cancellationToken).ConfigureAwait(false);
        return new MultiHopSearchResponse(r.Hits, r.Elapsed, r.SemanticAvailable, Hop2Triggered: false, BridgeQueries: [], EarlyStopReason: "unsupported", Notice: r.Notice, LexicalDegraded: r.LexicalDegraded);
    }
    Task<SearchResponse?> RefineHitsWithRerankerAsync(string query, IReadOnlyList<SearchHit> hits, IReadOnlyList<SearchField>? filters = null, bool code = false, CancellationToken cancellationToken = default) =>
        Task.FromResult<SearchResponse?>(null);
    Task<EmbeddingInfo> GetEmbeddingInfoAsync(CancellationToken cancellationToken = default);
    void RecordHitInteraction(string path, string? query = null, double weight = 1.0) { }
    Task<ISourcePreview> PreviewSourceAsync(SearchHit hit, bool code = false, CancellationToken cancellationToken = default) =>
        Task.FromException<ISourcePreview>(new NotSupportedException("Source preview is unavailable in this backend."));
    Task<ISourcePreview> PreviewSourcePageAsync(SearchHit hit, int pageNumber, bool code = false, CancellationToken cancellationToken = default) =>
        PreviewSourceAsync(hit, code, cancellationToken);
    bool HasCachedPreview(SearchHit hit, int? overridePage = null) => false;
    void PrefetchPreview(SearchHit hit, int? overridePage = null, bool code = false) { }
    void PrefetchQueryEmbedding(string query, bool code = false) { }
    Task<SourceNavigationResult> NavigateSourceAsync(SearchHit hit, bool code = false, CancellationToken cancellationToken = default) =>
        Task.FromException<SourceNavigationResult>(new NotSupportedException("Precise source navigation is unavailable in this backend."));
}

/// <summary>Indexing runs, their status and pause control.</summary>
public interface IIndexingBackend
{
    Task IndexAsync(IndexRequest request, IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<IndexingQueueStatus> GetIndexingQueueStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new IndexingQueueStatus(0, 0, 0, 0, 0, 0, 0, 0, null, "not-implemented", Array.Empty<IndexBudgetState>()));
    Task<IReadOnlyList<string>> GetFailureSummaryAsync(int limit = 5, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
    Task<IReadOnlyList<FailedFileRecord>> GetFailedFilesAsync(int limit = 500, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<FailedFileRecord>>([]);
    Task<int> ResetFailedFilesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task SetIndexingPausedAsync(bool paused, CancellationToken cancellationToken = default);
    Task TrimIdleMemoryAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<SystemResourceDiagnostics?> GetResourceDiagnosticsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<SystemResourceDiagnostics?>(null);
    Task<string> DescribeVectorScaleAsync(CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    Task<StorageMetrics?> GetStorageMetricsAsync(CancellationToken cancellationToken = default) => Task.FromResult<StorageMetrics?>(null);
    Task<int> RunVectorBackfillAsync(int maxSegments = 0, IProgress<(int Processed, int Remaining)>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<int> ClearPreviewCacheAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<int> CompactDatabaseAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    Task<int> CountFolderFilesAsync(string root, CancellationToken cancellationToken = default) => Task.FromResult(-1);
}

/// <summary>Inference providers, probes and the model inventory.</summary>
public interface IModelBackend
{
    Task<FoundryProbe?> ProbeFoundryAsync(CancellationToken cancellationToken = default) => Task.FromResult<FoundryProbe?>(null);
    Task<FoundryInstallResult?> InstallFoundryProvidersAsync(CancellationToken cancellationToken = default) => Task.FromResult<FoundryInstallResult?>(null);
    Task<WinMlProbe?> ProbeWinMlAsync(CancellationToken cancellationToken = default) => Task.FromResult<WinMlProbe?>(null);
    Task<ModelInventory?> GetModelInventoryAsync(CancellationToken cancellationToken = default) => Task.FromResult<ModelInventory?>(null);
}

/// <summary>The local MCP bridge: client configuration, the maintenance grant and queued requests.</summary>
public interface IMcpBackend
{
    Task<string> GetMcpClientConfigSnippetAsync(string transport = "stdio", int httpPort = 0, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    Task<ClientConfigPreview?> PreviewClientConfigAsync(string configPath, string transport = "stdio", int httpPort = 0, CancellationToken cancellationToken = default) => Task.FromResult<ClientConfigPreview?>(null);
    Task<ClientConfigPreview?> ApplyClientConfigAsync(string configPath, string transport = "stdio", int httpPort = 0, CancellationToken cancellationToken = default) => Task.FromResult<ClientConfigPreview?>(null);
    Task<McpConsoleStatus?> GetMcpConsoleStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult<McpConsoleStatus?>(null);
    Task<string?> GetMaintenanceGrantAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    Task<string?> GrantMaintenanceAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    Task RevokeMaintenanceAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<IReadOnlyList<string>> DrainMaintenanceJobsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>Index location, generation rebuilds and their blockers.</summary>
public interface IMaintenanceBackend
{
    Task<IReadOnlyList<string>> DescribeMigrationBlockersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
    Task<IndexMigrationResult?> InspectMigrationAsync(string targetDirectory, CancellationToken cancellationToken = default) => Task.FromResult<IndexMigrationResult?>(null);
    Task<IndexMigrationResult?> MigrateIndexAsync(string targetDirectory, CancellationToken cancellationToken = default) => Task.FromResult<IndexMigrationResult?>(null);
    Task<bool> RebuildNeededAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task<string> StartRebuildAsync(CancellationToken cancellationToken = default) => Task.FromResult("unsupported");
    string RebuildStatus => "idle";
}

/// <summary>
/// Everything the desktop shell can ask of the backend. Consumers should depend on the narrowest role interface they need;
/// this composite exists for the composition root and for fakes.
/// </summary>
public interface IDesktopBackend : ISettingsBackend, ISearchBackend, IIndexingBackend, IModelBackend, IMcpBackend, IMaintenanceBackend, IAsyncDisposable
{
    void WarmupForInteractiveIntent() { }
    void PrewarmPreviewWorker() { }
}

public static class VectorContract
{
    public const int Dimension = 768;
    public const int Float16ByteCount = Dimension * sizeof(short); // 1536
    public const int Int8ByteCount = Dimension + sizeof(float);    // 772 (4-byte float scale + 768 sbytes)

    public static void Validate(ReadOnlySpan<float> vector)
    {
        if (vector.Length != Dimension) throw new InvalidDataException("Embedding dimension must be 768.");
        double norm = 0;
        foreach (var value in vector)
        {
            if (!float.IsFinite(value)) throw new InvalidDataException("Embedding contains a non-finite value.");
            norm += (double)value * value;
        }
        if (norm < 1e-12 || Math.Abs(Math.Sqrt(norm) - 1) > 0.025)
            throw new InvalidDataException("Embedding must be nonzero and L2-normalized.");
    }

    /// <summary>Symmetric scalar quantization from L2-normalized float32 into int8 (4-byte scale + 768 sbytes, 772 bytes total).</summary>
    public static byte[] QuantizeInt8(ReadOnlySpan<float> vector)
    {
        Validate(vector);
        var bytes = new byte[Int8ByteCount];
        float maxVal = 0;
        for (int i = 0; i < Dimension; i++)
        {
            float abs = Math.Abs(vector[i]);
            if (abs > maxVal) maxVal = abs;
        }
        float scale = maxVal <= 1e-12f ? 1.0f / 127.0f : maxVal / 127.0f;
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(0, 4), scale);
        float invScale = 1.0f / scale;
        for (int i = 0; i < Dimension; i++)
        {
            bytes[4 + i] = (byte)(sbyte)Math.Clamp((int)Math.Round(vector[i] * invScale), -127, 127);
        }
        return bytes;
    }

    /// <summary>Dequantizes a 772-byte int8 vector blob back to normalized float32 with guaranteed L2 contract compliance.</summary>
    public static float[] DequantizeInt8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Int8ByteCount)
            throw new InvalidDataException($"Int8 vector blob must be {Int8ByteCount} bytes (4-byte scale + 768 bytes).");
        float scale = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes[..4]);
        if (!float.IsFinite(scale) || scale <= 0)
            throw new InvalidDataException("Invalid vector quantization scale.");
        var vector = new float[Dimension];
        double normSq = 0;
        for (int i = 0; i < Dimension; i++)
        {
            sbyte q = (sbyte)bytes[4 + i];
            float val = q * scale;
            vector[i] = val;
            normSq += (double)val * val;
        }
        if (!double.IsFinite(normSq) || normSq < 1e-12)
            throw new InvalidDataException("Embedding must be nonzero and L2-normalized.");
        float invNorm = (float)(1.0 / Math.Sqrt(normSq));
        for (int i = 0; i < Dimension; i++) vector[i] *= invNorm;
        return vector;
    }
}

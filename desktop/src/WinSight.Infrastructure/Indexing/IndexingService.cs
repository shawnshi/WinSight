using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Threading.Channels;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Media;
using WinSight.Infrastructure.Search;

namespace WinSight.Infrastructure.Indexing;

public sealed class IndexingService(IIndexRepository repository, IContentExtractor extractor, IEmbeddingService? embeddings = null) : IIndexService
{
    private readonly SemaphoreSlim runGate = new(1, 1);
    private readonly NativeMediaSamplingService? mediaSampling;
    private readonly NativeDocumentPages? documentPages;
    private readonly NativePresentationPages? presentationPages;
    private readonly bool reportMissingMediaAsPartial;
    private readonly int inlineEmbeddingCap = FilePolicy.InlineEmbeddingCap;
    private EmbeddingInfo? cachedEmbeddingInfo;

    internal IndexingService(IIndexRepository repository, IContentExtractor extractor, IEmbeddingService? embeddings,
        NativeMediaSamplingService? mediaSampling, NativeDocumentPages? documentPages = null) : this(repository,extractor,embeddings,mediaSampling,documentPages,null) { }

    internal IndexingService(IIndexRepository repository, IContentExtractor extractor, IEmbeddingService? embeddings,
        NativeMediaSamplingService? mediaSampling, NativeDocumentPages? documentPages, NativePresentationPages? presentationPages,
        bool allowDeferredStages = false, bool reportMissingMediaAsPartial = false, int inlineEmbeddingCap = FilePolicy.InlineEmbeddingCap) : this(repository, extractor, embeddings)
    {
        // A service with no media/page stages is the deferred text-and-structure pass; it is only valid when
        // the caller asks for it explicitly, so a genuinely misconfigured caller still fails.
        if (mediaSampling is null && documentPages is null && presentationPages is null && !allowDeferredStages)
            throw new ArgumentNullException(nameof(mediaSampling));
        this.mediaSampling = mediaSampling;
        this.documentPages = documentPages;
        this.presentationPages = presentationPages;
        this.reportMissingMediaAsPartial = reportMissingMediaAsPartial;
        this.inlineEmbeddingCap = Math.Max(0, inlineEmbeddingCap);
    }

    private const int MaxWalkEntries = 250000;
    private const int EmbeddingBatchSize = 128;
    private const int MaxSegmentDedupCache = 4096;
    private sealed class EmbeddingDependencyException(Exception cause, string? mediaSafeMessage = null)
        : IOException(mediaSafeMessage ?? "Embedding service failed: " + Describe(cause), cause);
    private sealed record Candidate(string Path, string Kind, long Size, double Mtime, string? Skip);
    private sealed record Crawl(string Root, string? Identity, int Entries, IReadOnlyList<IndexingFailure> Failures, HashSet<string> Seen, List<Candidate> Files, int UnsafeSkipped = 0)
    {
        internal bool Complete => Failures.Count == 0;
    }

    public async Task IndexAsync(IndexRequest request, IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(request), "MaxFileBytes must be positive.");
        var roots = request.Roots.Select(FilePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length > 128) throw new ArgumentException("At most 128 roots can be indexed in a single request.", nameof(request));
        var exclusions = (request.Excluded ?? []).Select(FilePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var types = SkipTypesPolicy.ToExtensionSet(request.SkipTypes);
        cancellationToken.ThrowIfCancellationRequested();
        if (roots.Length == 0) return;
        await runGate.WaitAsync(cancellationToken);
        try
        {
            await repository.InitializeAsync(cancellationToken);
            var existing = await repository.ReadFileHeadersAsync(cancellationToken);
            var info = await GetBackgroundEmbeddingInfoAsync(cancellationToken);
            await GuardMetadataAsync(existing, info, request.Code, cancellationToken);
            var crawls = new List<Crawl>();
            var walkedEntries = 0;
            var git = request.Code ? new GitKeptFiles() : null;
            foreach (var root in roots)
            {
                var crawl = await WalkAsync(root, exclusions, types, request, git, progress, MaxWalkEntries - walkedEntries, cancellationToken);
                crawls.Add(crawl);
                walkedEntries += crawl.Entries;
            }
            var failures = crawls.SelectMany(c => c.Failures).ToList();
            var unsafeSkipped = crawls.Sum(c => c.UnsafeSkipped);
            if (unsafeSkipped > 0)
            {
                // Cloud placeholders and reparse entries are not indexed; say so instead of dropping them silently.
                progress?.Report(new IndexProgress("skipped", null, 0, 0, unsafeSkipped,
                    $"{unsafeSkipped} cloud/offline/reparse entries were skipped; keep them on this device to index them."));
            }
            var previous = existing.ToDictionary(f => FilePolicy.Normalize(f.Path), StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var completed = 0;
            var failed = 0;
            var partial = 0;
            var docOpts = request.Documents ?? new DocumentExtractionOptions();
            var pendingMarkers = new List<IndexedFile>();
            var skippedBatch = new List<(string NormPath, IndexedFile Row)>();
            var complexItems = new List<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)>();
            var pipelineItems = new List<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)>();

            foreach (var item in crawls.SelectMany(c => c.Files.Select(file => (File: file, Root: c.Root))))
            {
                var file = item.File;
                cancellationToken.ThrowIfCancellationRequested();
                if (!visited.Add(file.Path)) continue;
                previous.TryGetValue(file.Path, out var old);
                bool stablePolicyPartial = !request.Code && file.Kind == "pdf" && documentPages is { IsFallbackOnly: false }
                    && old is { State: "partial" } && NativeDocumentPages.IsStablePolicyPartial(old.Info);
                bool reusablePresentation = !request.Code && FilePolicy.Extension(file.Path) == "pptx" && presentationPages is not null
                    && old is { State: "partial" } && NativePresentationPages.ReusePartial(old.Info, request.AllowPowerPointAutomation);
                if (!request.Force && file.Skip is null && old is not null && (old.State == "done" || stablePolicyPartial || reusablePresentation) && old.Kind == file.Kind && old.Size == file.Size && Math.Abs(old.ModifiedTime - file.Mtime) < 0.002
                    && (!IsNativeMedia(file, request.Code) || file.Size <= ContentExtractor.MaxBytes && HasCurrentMediaRevision(old.Info))
                    && (request.Code || file.Kind is not ("image" or "screenshot") || NativeImageExtraction.IsCurrent(old.Info))
                    && HasCurrentUnchangedInfo(file.Path, request.Code, old.Info, docOpts)
                    && (request.Code || file.Kind != "pdf" || documentPages is not { IsFallbackOnly: false } || NativeDocumentPages.IsCurrent(old.Info))
                    && (request.Code || FilePolicy.Extension(file.Path) != "pptx" || presentationPages is null || NativePresentationPages.IsCurrent(old.Info)))
                {
                    completed++;
                    if (stablePolicyPartial || reusablePresentation) partial++;
                    progress?.Report(new("unchanged", file.Path, completed, failed, partial));
                    continue;
                }
                // NM-BR-08: Windows matches case-insensitively; repository IDs are bound to their stored binary path.
                var row = new IndexedFile(old?.Id ?? 0, old?.Path ?? file.Path, file.Kind, file.Size, file.Mtime, "pending", null, null, []);
                if (old is not { State: "pending" } || old.Size != file.Size || Math.Abs(old.ModifiedTime - file.Mtime) >= 0.002)
                    pendingMarkers.Add(row);

                if (IsNativeMedia(file, request.Code) && file.Size > ContentExtractor.MaxBytes)
                {
                    var result = new ExtractionResult([], "partial", $"Native media coverage incomplete: source exceeds {ContentExtractor.MaxBytes} byte limit.");
                    skippedBatch.Add((file.Path, row with { State = result.State, Detail = result.Detail, Info = result.Info, Segments = result.Segments }));
                    continue;
                }
                if (file.Skip is not null)
                {
                    string? skippedInfo = null;
                    if (!request.Code && NeedsSourceSnapshot(file.Path) && file.Size is > 0 and <= 256L * 1024 * 1024)
                    {
                        try
                        {
                            using var skipLease = SafeFile.Open(file.Path);
                            if (skipLease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 })
                            {
                                skipLease.Stream.Position = 0;
                                var skippedHash = Convert.ToHexString(await SHA256.HashDataAsync(skipLease.Stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
                                var metaObj = new JsonObject
                                {
                                    ["title"] = Path.GetFileNameWithoutExtension(file.Path),
                                    ["sourceSha256V1"] = skippedHash,
                                    ["indexRoot"] = item.Root,
                                    ["lexicalRevision"] = "chinese-width-exact-v1"
                                };
                                skippedInfo = metaObj.ToJsonString();
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                    skippedBatch.Add((file.Path, row with { State = "skipped", Detail = file.Skip, Info = skippedInfo, Segments = [] }));
                    continue;
                }

                bool isComplex = IsNativeMedia(file, request.Code)
                    || (!request.Code && file.Kind == "pdf" && documentPages is { IsFallbackOnly: false })
                    || (!request.Code && FilePolicy.Extension(file.Path) == "pptx" && presentationPages is not null && request.AllowPowerPointAutomation);
                if (isComplex)
                    complexItems.Add((file.Path, item.Root, file, row));
                else
                    pipelineItems.Add((file.Path, item.Root, file, row));
            }

            IReadOnlyDictionary<string, Dictionary<(string Kind, string Modality, string Prompt), float[]>>? priorVectorsByPath = null;
            if (!request.Force && pipelineItems.Count > 0 && pipelineItems.Count <= 256)
            {
                priorVectorsByPath = await LoadPriorSegmentVectorsByPathAsync(
                    pipelineItems, previous, request.Code, info, cancellationToken).ConfigureAwait(false);
            }

            if (pendingMarkers.Count > 0)
            {
                if (repository is not System.Reflection.DispatchProxy && repository.SkipPendingMarkerForLargeBatch && pipelineItems.Count > 8)
                {
                    if (complexItems.Count > 0)
                    {
                        var complexSet = new HashSet<string>(complexItems.Select(x => x.Row.Path), StringComparer.OrdinalIgnoreCase);
                        var complexPending = pendingMarkers.Where(m => complexSet.Contains(m.Path)).ToList();
                        if (complexPending.Count > 0)
                            await UpsertPendingAsync(complexPending, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await UpsertPendingAsync(pendingMarkers, cancellationToken).ConfigureAwait(false);
                }
            }

            if (skippedBatch.Count > 0)
            {
                foreach (var chunk in skippedBatch.Chunk(128))
                {
                    await UpsertBatchAsync(chunk.Select(x => x.Row).ToArray(), cancellationToken).ConfigureAwait(false);
                    foreach (var (nPath, row) in chunk)
                    {
                        completed++;
                        if (row.State == "partial") partial++;
                        progress?.Report(new(row.State, nPath, completed, failed, partial, row.Detail));
                    }
                }
            }

            if (pipelineItems.Count > 0)
            {
                var (pCompleted, pFailed, pPartial) = await ProcessPipelineBatchAsync(
                    pipelineItems, request.Code, info, docOpts, completed, failed, partial, progress, cancellationToken,
                    ackTasks: false, maxFileSeconds: request.MaxFileSeconds, probeFirstFile: true,
                    priorVectorsByPath: priorVectorsByPath, bypassCacheRead: request.Force).ConfigureAwait(false);
                completed = pCompleted;
                failed = pFailed;
                partial = pPartial;
            }

            if (complexItems.Count > 0)
            {
                int complexConcurrency = complexItems.Count == 1 ? 1 : NativeMediaProcessClient.ResolveWarmConcurrency();
                using var complexGate = new SemaphoreSlim(complexConcurrency, complexConcurrency);
                using var pptxGate = new SemaphoreSlim(1, 1);
                using var commitGate = new SemaphoreSlim(1, 1);
                using var failCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var complexToken = failCts.Token;

                var tasks = new List<Task>(complexItems.Count);
                foreach (var (normPath, root, file, row) in complexItems)
                {
                    tasks.Add(Task.Run(async () =>
                    {
                        bool isPptx = !request.Code && FilePolicy.Extension(file.Path) == "pptx" && presentationPages is not null;
                        await complexGate.WaitAsync(complexToken).ConfigureAwait(false);
                        if (isPptx) await pptxGate.WaitAsync(complexToken).ConfigureAwait(false);
                        try
                        {
                            complexToken.ThrowIfCancellationRequested();
                            progress?.Report(new("pending", file.Path, Volatile.Read(ref completed), Volatile.Read(ref failed), Volatile.Read(ref partial)));
                            ExtractionResult result;
                            try
                            {
                                if (request.AllowPowerPointAutomation && isPptx)
                                    progress?.Report(new("powerpoint-exclusive", file.Path, Volatile.Read(ref completed), Volatile.Read(ref failed), Volatile.Read(ref partial), "Keep PowerPoint closed during this manual indexing interval."));
                                using var budget = CancellationTokenSource.CreateLinkedTokenSource(complexToken);
                                var bounded = request.MaxFileSeconds > 0;
                                if (bounded) budget.CancelAfter(TimeSpan.FromSeconds(request.MaxFileSeconds));
                                try
                                {
                                    result = await ProcessAsync(file, request.Code, info, docOpts, request.AllowPowerPointAutomation, budget.Token, bypassCacheRead: request.Force).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (bounded && !complexToken.IsCancellationRequested)
                                {
                                    result = new([], "partial", $"deferred: parsing exceeded the {request.MaxFileSeconds}s per-file budget; retried on a later pass.");
                                }
                            }
                            catch (EmbeddingDependencyException error)
                            {
                                await commitGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                                try
                                {
                                    await repository.UpsertFileAsync(row with { State = "failed", Detail = error.Message }, CancellationToken.None).ConfigureAwait(false);
                                    progress?.Report(new("failed", file.Path, completed + 1, failed + 1, partial, error.Message));
                                }
                                finally
                                {
                                    commitGate.Release();
                                }
                                failCts.Cancel();
                                throw;
                            }
                            complexToken.ThrowIfCancellationRequested();
                            if (result.State is "done" or "partial" || IsNativeMedia(file, request.Code) && result.State == "skipped")
                            {
                                try
                                {
                                    var now = new FileInfo(file.Path);
                                    if (!now.Exists || FilePolicy.Unsafe(now.Attributes) || now.Length != file.Size || Math.Abs(Mtime(now) - file.Mtime) >= 0.002)
                                        result = new([], "pending", "File changed during extraction; retry on next indexing pass.");
                                }
                                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                                { result = new([], "failed", IsNativeMedia(file, request.Code) ? DescribeMediaFailure("snapshot validation", error) : Describe(error)); }
                            }
                            if (result.Info is not null)
                            {
                                var metadata = JsonNode.Parse(result.Info)!.AsObject();
                                metadata["indexRoot"] = root;
                                metadata["lexicalRevision"] = "chinese-width-exact-v1";
                                result = result with { Info = metadata.ToJsonString() };
                            }
                            await commitGate.WaitAsync(complexToken).ConfigureAwait(false);
                            try
                            {
                                await repository.UpsertFileAsync(row with { State = result.State, Detail = result.Detail, Info = result.Info, Segments = result.Segments }, complexToken).ConfigureAwait(false);
                                completed++;
                                if (result.State == "failed") failed++;
                                if (result.State == "partial") partial++;
                                progress?.Report(new(result.State, file.Path, completed, failed, partial, result.Detail));
                            }
                            finally
                            {
                                commitGate.Release();
                            }
                        }
                        finally
                        {
                            if (isPptx) pptxGate.Release();
                            complexGate.Release();
                        }
                    }, complexToken));
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var old in existing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = FilePolicy.Normalize(old.Path);
                var responsible = crawls.Where(c => FilePolicy.Inside(path, c.Root)).ToArray();
                if (responsible.Length == 0 || responsible.Any(c => !c.Complete) || responsible.Any(c => c.Seen.Contains(path))) continue;
                // NM-BR-04: every covering root must be validated AND pinned until the deletion commits.
                var leases = new List<SafeFile>();
                try
                {
                    var valid = true;
                    foreach (var crawl in responsible)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var lease = TryOpenDirectory(crawl.Root, out var problem);
                        if (lease is not null) leases.Add(lease);
                        if (lease is null || lease.Identity != crawl.Identity)
                        {
                            valid = false;
                            var failure = new IndexingFailure(crawl.Root, old.Path, "reconcile_failed", problem ?? "Root identity changed since enumeration; existing rows retained.");
                            failures.Add(failure);
                            progress?.Report(new(failure.Phase, failure.Path, completed, failed, partial, failure.Detail));
                        }
                    }
                    if (!valid) continue;
                    await repository.DeleteFileAsync(old.Path, cancellationToken);
                    progress?.Report(new("deleted", old.Path, completed, failed, partial));
                }
                finally
                {
                    for (var i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (failures.Count != 0)
            {
                var incomplete = new IncompleteIndexingException(failures, completed, failed, partial);
                progress?.Report(new("incomplete", null, completed, failed, partial, incomplete.Message));
                throw incomplete;
            }
            progress?.Report(new("finished", null, completed, failed, partial));
        }
        finally { runGate.Release(); }
    }

    public async Task IndexPathsAsync(IReadOnlyList<string> roots, IReadOnlyList<string> paths, bool code,
        IProgress<IndexProgress>? progress = null, CancellationToken cancellationToken = default,
        DocumentExtractionOptions? documentOptions = null, bool force = false,
        IReadOnlyDictionary<string, IndexTask>? tasksByPath = null, long maxFileBytes = 32 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        if (paths.Count == 0) return;
        await runGate.WaitAsync(cancellationToken);
        try
        {
            await repository.InitializeAsync(cancellationToken);
            var normalizedPaths = paths.Select(FilePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var stored = await repository.GetMetaAsync("indexing_fingerprint", cancellationToken);
            var profile = await repository.GetMetaAsync("profile_id", cancellationToken);
            var info = cachedEmbeddingInfo ??= await GetBackgroundEmbeddingInfoAsync(cancellationToken);
            if (stored is null || (info is not null && profile is null))
            {
                var allFiles = await repository.ReadFileHeadersAsync(cancellationToken);
                await GuardMetadataAsync(allFiles, info, code, cancellationToken, writeIfUnchanged: false);
            }
            else
            {
                await GuardMetadataAsync([], info, code, cancellationToken, writeIfUnchanged: false);
            }
            var existing = await repository.ReadFileHeadersByPathsAsync(normalizedPaths, cancellationToken);
            var previous = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in existing)
                previous[FilePolicy.Normalize(f.Path)] = f;

            var completed = 0;
            var failed = 0;
            var partial = 0;
            var docOpts = documentOptions ?? new DocumentExtractionOptions();
            var ackOnlyPaths = new List<string>();
            var unchangedPaths = new List<string>();
            var pendingMarkers = new List<IndexedFile>();
            var complexItems = new List<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)>();
            var pipelineItems = new List<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)>();

            foreach (var normPath in normalizedPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var root = roots.FirstOrDefault(r => FilePolicy.Inside(normPath, r) || string.Equals(normPath, r, StringComparison.OrdinalIgnoreCase));
                if (root is null)
                {
                    failed++;
                    progress?.Report(new("skipped", normPath, completed, failed, partial, "Outside authorized roots."));
                    continue;
                }

                if (!File.Exists(normPath))
                {
                    if (previous.TryGetValue(normPath, out var old))
                    {
                        await repository.AckTaskWithDeleteAsync(old.Path, normPath, cancellationToken);
                        completed++;
                        progress?.Report(new("deleted", normPath, completed, failed, partial));
                    }
                    else
                    {
                        ackOnlyPaths.Add(normPath);
                    }
                    continue;
                }

                var kind = FilePolicy.Kind(normPath, code);
                if (kind is null) continue;

                long fileSize;
                double fileMtime;
                try
                {
                    var fi = new FileInfo(normPath);
                    if (!fi.Exists || FilePolicy.Unsafe(fi.Attributes)) continue;
                    fileSize = fi.Length;
                    fileMtime = Mtime(fi);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var maximum = maxFileBytes > 0
                    ? (code ? Math.Min(maxFileBytes, FilePolicy.Extension(normPath) == "ipynb" ? 20L << 20 : 1L << 20) : maxFileBytes)
                    : long.MaxValue;
                var sizeReason = fileSize > maximum ? $"File exceeds MaxFileBytes/type limit ({maximum})." : null;
                var candidate = new Candidate(normPath, kind, fileSize, fileMtime, sizeReason);
                previous.TryGetValue(normPath, out var oldFile);

                if (!force && oldFile is not null && oldFile.State == "done"
                    && oldFile.Kind == candidate.Kind && oldFile.Size == candidate.Size && Math.Abs(oldFile.ModifiedTime - candidate.Mtime) < 0.002
                    && (!IsNativeMedia(candidate, code) || (candidate.Size <= ContentExtractor.MaxBytes && HasCurrentMediaRevision(oldFile.Info)))
                    && (code || candidate.Kind is not ("image" or "screenshot") || NativeImageExtraction.IsCurrent(oldFile.Info))
                    && HasCurrentUnchangedInfo(candidate.Path, code, oldFile.Info, docOpts)
                    && (code || candidate.Kind != "pdf" || documentPages is not { IsFallbackOnly: false } || NativeDocumentPages.IsCurrent(oldFile.Info))
                    && (code || FilePolicy.Extension(candidate.Path) != "pptx" || presentationPages is null || NativePresentationPages.IsCurrent(oldFile.Info)))
                {
                    unchangedPaths.Add(normPath);
                    completed++;
                    progress?.Report(new("unchanged", normPath, completed, failed, partial));
                    continue;
                }

                var row = new IndexedFile(oldFile?.Id ?? 0, oldFile?.Path ?? normPath, candidate.Kind, candidate.Size, candidate.Mtime, "pending", null, null, []);
                if (oldFile is not { State: "pending" } || oldFile.Size != candidate.Size || Math.Abs(oldFile.ModifiedTime - candidate.Mtime) >= 0.002)
                    pendingMarkers.Add(row);
                bool isComplex = IsNativeMedia(candidate, code)
                    || (!code && candidate.Kind == "pdf" && documentPages is { IsFallbackOnly: false });
                if (isComplex)
                    complexItems.Add((normPath, root, candidate, row));
                else
                    pipelineItems.Add((normPath, root, candidate, row));
            }

            async Task AckBatchPathsAsync(List<string> pathList)
            {
                if (pathList.Count == 0) return;
                if (tasksByPath is null)
                {
                    await repository.AckTasksAsync(pathList, cancellationToken).ConfigureAwait(false);
                    return;
                }
                var casTasks = new List<IndexTask>(pathList.Count);
                var plainPaths = new List<string>();
                foreach (var p in pathList)
                {
                    if (tasksByPath.TryGetValue(p, out var expectedTask))
                        casTasks.Add(expectedTask);
                    else
                        plainPaths.Add(p);
                }
                if (casTasks.Count > 0)
                    await repository.AckTasksIfUnchangedAsync(casTasks, cancellationToken).ConfigureAwait(false);
                if (plainPaths.Count > 0)
                    await repository.AckTasksAsync(plainPaths, cancellationToken).ConfigureAwait(false);
            }

            IReadOnlyDictionary<string, Dictionary<(string Kind, string Modality, string Prompt), float[]>>? priorVectorsByPath = null;
            if (!force && pipelineItems.Count > 0 && pipelineItems.Count <= 256)
            {
                priorVectorsByPath = await LoadPriorSegmentVectorsByPathAsync(
                    pipelineItems, previous, code, info, cancellationToken).ConfigureAwait(false);
            }

            await AckBatchPathsAsync(ackOnlyPaths).ConfigureAwait(false);
            await AckBatchPathsAsync(unchangedPaths).ConfigureAwait(false);

            if (pendingMarkers.Count > 0)
            {
                if (repository is not System.Reflection.DispatchProxy && repository.SkipPendingMarkerForLargeBatch && pipelineItems.Count > 8)
                {
                    if (complexItems.Count > 0)
                    {
                        var complexSet = new HashSet<string>(complexItems.Select(x => x.Row.Path), StringComparer.OrdinalIgnoreCase);
                        var complexPending = pendingMarkers.Where(m => complexSet.Contains(m.Path)).ToList();
                        if (complexPending.Count > 0)
                            await UpsertPendingAsync(complexPending, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await UpsertPendingAsync(pendingMarkers, cancellationToken).ConfigureAwait(false);
                }
            }

            if (pipelineItems.Count > 0)
            {
                var (pCompleted, pFailed, pPartial) = await ProcessPipelineBatchAsync(
                    pipelineItems, code, info, docOpts, completed, failed, partial, progress, cancellationToken,
                    tasksByPath: tasksByPath, priorVectorsByPath: priorVectorsByPath, bypassCacheRead: force).ConfigureAwait(false);
                completed = pCompleted;
                failed = pFailed;
                partial = pPartial;
            }

            foreach (var (normPath, root, candidate, row) in complexItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new("pending", normPath, completed, failed, partial));

                var result = await ProcessAsync(candidate, code, info, docOpts, false, cancellationToken, bypassCacheRead: force);

                if (result.State is "done" or "partial" || IsNativeMedia(candidate, code) && result.State == "skipped")
                {
                    try
                    {
                        var now = new FileInfo(candidate.Path);
                        if (!now.Exists || FilePolicy.Unsafe(now.Attributes) || now.Length != candidate.Size || Math.Abs(Mtime(now) - candidate.Mtime) >= 0.002)
                            result = new([], "pending", "File changed during extraction; retry on next indexing pass.");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        result = new([], "failed", IsNativeMedia(candidate, code) ? DescribeMediaFailure("snapshot validation", error) : Describe(error));
                    }
                }

                if (result.Info is not null)
                {
                    var metadata = JsonNode.Parse(result.Info)!.AsObject();
                    metadata["indexRoot"] = root;
                    metadata["lexicalRevision"] = "chinese-width-exact-v1";
                    result = result with { Info = metadata.ToJsonString() };
                }

                var finalRow = row with { State = result.State, Detail = result.Detail, Info = result.Info, Segments = result.Segments };
                if (tasksByPath is not null && tasksByPath.TryGetValue(normPath, out var complexTask))
                    await repository.AckTaskWithUpsertIfUnchangedAsync(finalRow, complexTask, complexTask.Tombstone, cancellationToken).ConfigureAwait(false);
                else
                    await repository.AckTaskWithUpsertAsync(finalRow, normPath, null, cancellationToken).ConfigureAwait(false);
                completed++;
                if (result.State == "failed") failed++;
                if (result.State == "partial") partial++;
                progress?.Report(new(result.State, normPath, completed, failed, partial, result.Detail));
            }
            progress?.Report(new("finished", null, completed, failed, partial));
        }
        finally { runGate.Release(); }
    }

    private sealed record PreparedPipelineFile(
        string NormPath,
        string Root,
        Candidate Candidate,
        IndexedFile Row,
        ExtractionResult? EarlyResult,
        IndexSegment[] Segments,
        string RawState,
        string? RawDetail,
        string? RawInfo,
        List<(int Index, EmbeddingInput Input)> Jobs,
        bool Unavailable,
        bool TruncatedForBackfill,
        bool DeferredAllTextForBackfill,
        string? SourceSha256V1,
        int ReusedCount = 0,
        byte[]? PendingOcrSha256 = null,
        CachedOcrPage[]? PendingOcrEntries = null);

    private static (ExtractionResult? Terminal, IndexSegment[] Segments, string RawState, string? RawDetail, string? RawInfo,
        List<(int Index, EmbeddingInput Input)> Jobs, bool Unavailable, bool TruncatedForBackfill, bool DeferredAllTextForBackfill, int ReusedCount)
        PrepareExtractedSegments(
            Candidate file,
            ExtractionResult result,
            bool code,
            IEmbeddingService? embeddings,
            EmbeddingInfo? info,
            int inlineEmbeddingCap,
            IReadOnlyDictionary<(string Kind, string Modality, string Prompt), float[]>? priorVectors = null)
    {
        if (result.State is not ("done" or "partial" or "skipped" or "failed"))
            throw new InvalidDataException("Extractor returned an invalid terminal state.");
        if (result.Segments.Any(s => s.Excerpt?.Length > 65536))
            throw new InvalidDataException("Extractor exceeded segment/text limits.");

        var rawState = result.State;
        var rawDetail = result.Detail;
        IReadOnlyList<IndexSegment> boundedSegments = result.Segments;
        bool truncatedSegments = false;
        if (boundedSegments.Count > ContentExtractor.MaxSegments)
        {
            boundedSegments = boundedSegments.Take(ContentExtractor.MaxSegments).ToArray();
            truncatedSegments = true;
        }
        long totalChars = 0;
        var charKeepCount = boundedSegments.Count;
        for (int i = 0; i < boundedSegments.Count; i++)
        {
            long len = boundedSegments[i].Excerpt?.Length ?? 0;
            if (totalChars + len > ContentExtractor.MaxCharacters)
            {
                charKeepCount = i;
                truncatedSegments = true;
                break;
            }
            totalChars += len;
        }
        if (charKeepCount < boundedSegments.Count)
            boundedSegments = boundedSegments.Take(charKeepCount).ToArray();
        if (truncatedSegments)
        {
            if (rawState == "done") rawState = "partial";
            rawDetail = Join(rawDetail, $"Truncated to {boundedSegments.Count} segments / {ContentExtractor.MaxCharacters} chars.");
        }

        if (boundedSegments.Any(s => s.Excerpt?.Contains("PRIVATE KEY-----", StringComparison.Ordinal) == true))
            return (new([], "skipped", "Content holds private-key material."), [], "skipped", null, null, [], false, false, false, 0);

        var segments = boundedSegments.Select(s => s with { Vector = null }).ToArray();
        if (!code && FilePolicy.Extension(file.Path) == "pptx" && rawState == "skipped" && result.Info is not null)
        {
            // PresentationPages flag handled cleanly by callers when presentationPages is non-null.
        }
        if (rawState is "failed" or "skipped")
            return (result with { Segments = [], State = rawState, Detail = rawDetail }, [], rawState, rawDetail, result.Info, [], false, false, false, 0);

        var textJobs = new List<(int Index, EmbeddingInput Input)>();
        var nonTextJobs = new List<(int Index, EmbeddingInput Input)>();
        var unavailable = false;
        int reusedCount = 0;
        var title = FilePolicy.ResolveEmbeddingTitle(file.Path, code, result.Info);
        for (int index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            EmbeddingInput? input = segment.Modality switch
            {
                "none" => null,
                "text" when segment.Excerpt is null || !HasWords(segment.Excerpt) => null,
                "text" => new("text", FilePolicy.FormatContextualEmbeddingPrompt(title, segment.Excerpt!, segment.Kind, file.Path, segment.Source)),
                "image" when segment.Kind == "image" => new("image", file.Path, file.Kind == "screenshot" ? 280 : 140),
                _ => throw new NotSupportedException("Extractor modality has no safe media path/ownership contract.")
            };
            if (input is null) continue;
            if (embeddings is null || info is null || !info.Capabilities.Contains(input.Operation, StringComparer.OrdinalIgnoreCase))
            {
                unavailable = true;
                continue;
            }
            if (input.Operation == "text"
                && priorVectors is not null
                && priorVectors.TryGetValue((segment.Kind, segment.Modality, input.Value), out var reusedVec))
            {
                segments[index] = segment with { Vector = reusedVec };
                reusedCount++;
                continue;
            }
            if (input.Operation == "text") textJobs.Add((index, input));
            else nonTextJobs.Add((index, input));
        }

        bool truncatedForBackfill;
        bool deferredAllText = false;
        List<(int Index, EmbeddingInput Input)> jobs;
        if (inlineEmbeddingCap == 0)
        {
            truncatedForBackfill = textJobs.Count > 0;
            deferredAllText = truncatedForBackfill;
            jobs = nonTextJobs;
        }
        else if (textJobs.Count > inlineEmbeddingCap)
        {
            truncatedForBackfill = true;
            var sampled = new List<(int Index, EmbeddingInput Input)>(inlineEmbeddingCap + nonTextJobs.Count);
            if (inlineEmbeddingCap == 1)
            {
                sampled.Add(textJobs[0]);
            }
            else
            {
                for (int i = 0; i < inlineEmbeddingCap; i++)
                {
                    int idx = (int)Math.Round(i * (textJobs.Count - 1.0) / (inlineEmbeddingCap - 1.0));
                    sampled.Add(textJobs[idx]);
                }
            }
            sampled.AddRange(nonTextJobs);
            jobs = sampled;
        }
        else
        {
            truncatedForBackfill = false;
            jobs = new List<(int Index, EmbeddingInput Input)>(textJobs.Count + nonTextJobs.Count);
            jobs.AddRange(textJobs);
            jobs.AddRange(nonTextJobs);
        }
        return (null, segments, rawState, rawDetail, result.Info, jobs, unavailable, truncatedForBackfill, deferredAllText, reusedCount);
    }

    private async Task<IReadOnlyDictionary<string, Dictionary<(string Kind, string Modality, string Prompt), float[]>>?> LoadPriorSegmentVectorsByPathAsync(
        IReadOnlyList<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)> pipelineItems,
        IReadOnlyDictionary<string, IndexedFile> previous,
        bool code,
        EmbeddingInfo? info,
        CancellationToken cancellationToken)
    {
        if (embeddings is null || info is null || inlineEmbeddingCap == 0)
            return null;

        string? storedProfile = await repository.GetMetaAsync("profile_id", cancellationToken).ConfigureAwait(false);
        if (!string.Equals(storedProfile, info.ProfileId, StringComparison.Ordinal))
            return null;

        Dictionary<string, Dictionary<(string Kind, string Modality, string Prompt), float[]>>? result = null;
        foreach (var item in pipelineItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!previous.TryGetValue(item.NormPath, out var old) || old.State is not ("done" or "partial"))
                continue;

            var full = await repository.GetFileAsync(old.Path, cancellationToken).ConfigureAwait(false);
            if (full is null || full.Segments.Count == 0) continue;

            var title = FilePolicy.ResolveEmbeddingTitle(item.Candidate.Path, code, full.Info);
            Dictionary<(string Kind, string Modality, string Prompt), float[]>? segMap = null;
            foreach (var seg in full.Segments)
            {
                if (seg.Modality != "text" || seg.Vector is not { } vec || string.IsNullOrEmpty(seg.Excerpt))
                    continue;
                try { VectorContract.Validate(vec); }
                catch (InvalidDataException) { continue; }

                string prompt = FilePolicy.FormatContextualEmbeddingPrompt(title, seg.Excerpt, seg.Kind, item.Candidate.Path, seg.Source);
                segMap ??= new Dictionary<(string Kind, string Modality, string Prompt), float[]>();
                segMap.TryAdd((seg.Kind, seg.Modality, prompt), vec);
            }

            if (segMap is { Count: > 0 })
            {
                result ??= new Dictionary<string, Dictionary<(string Kind, string Modality, string Prompt), float[]>>(StringComparer.OrdinalIgnoreCase);
                result[item.NormPath] = segMap;
            }
        }
        return result;
    }

    private async Task<(int Completed, int Failed, int Partial)> ProcessPipelineBatchAsync(
        IReadOnlyList<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)> items,
        bool code,
        EmbeddingInfo? info,
        DocumentExtractionOptions docOpts,
        int completed,
        int failed,
        int partial,
        IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken,
        bool ackTasks = true,
        int maxFileSeconds = 0,
        bool probeFirstFile = false,
        IReadOnlyDictionary<string, IndexTask>? tasksByPath = null,
        IReadOnlyDictionary<string, Dictionary<(string Kind, string Modality, string Prompt), float[]>>? priorVectorsByPath = null,
        bool bypassCacheRead = false)
    {
        var workQueue = new ConcurrentQueue<(string NormPath, string Root, Candidate Candidate, IndexedFile Row)>(items);
        var channel = Channel.CreateBounded<PreparedPipelineFile>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false
        });
        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int ocrWorkers = NativeMediaProcessClient.ResolveWarmConcurrency();
        using var mediaInspectGate = new SemaphoreSlim(ocrWorkers, ocrWorkers);
        var workerToken = pipelineCts.Token;

        int workerCount = inlineEmbeddingCap == 0
            ? Math.Min(items.Count, Math.Clamp(Environment.ProcessorCount, 4, 16))
            : Math.Min(items.Count, Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
        int remainingProducers = workerCount;

        async Task RunProducerAsync()
        {
            try
            {
                while (!workerToken.IsCancellationRequested && workQueue.TryDequeue(out var entry))
                {
                    workerToken.ThrowIfCancellationRequested();
                    bool usesMediaHost = !code && (entry.Candidate.Kind is "image" or "screenshot"
                        || FilePolicy.LegacyOfficeText.Contains(FilePolicy.Extension(entry.Candidate.Path)));
                    var priorSegs = priorVectorsByPath is not null && priorVectorsByPath.TryGetValue(entry.NormPath, out var foundPrior)
                        ? foundPrior
                        : null;
                    PreparedPipelineFile prepared;
                    if (usesMediaHost)
                    {
                        await mediaInspectGate.WaitAsync(workerToken).ConfigureAwait(false);
                        try
                        {
                            prepared = await ExtractForPipelineAsync(entry.NormPath, entry.Root, entry.Candidate, entry.Row, code, info, docOpts, maxFileSeconds, workerToken, priorSegs, bypassCacheRead).ConfigureAwait(false);
                        }
                        finally
                        {
                            mediaInspectGate.Release();
                        }
                    }
                    else
                    {
                        prepared = await ExtractForPipelineAsync(entry.NormPath, entry.Root, entry.Candidate, entry.Row, code, info, docOpts, maxFileSeconds, workerToken, priorSegs, bypassCacheRead).ConfigureAwait(false);
                    }
                    await channel.Writer.WriteAsync(prepared, workerToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
            {
            }
            finally
            {
                if (Interlocked.Decrement(ref remainingProducers) == 0)
                    channel.Writer.TryComplete();
            }
        }

        var producers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
            producers[i] = Task.Run(RunProducerAsync, CancellationToken.None);

        bool consumerCompleted = false;
        bool firstFileProbed = !probeFirstFile;
        Task? pendingCommit = null;
        (string NormPath, string State, string? Detail)[]? pendingMeta = null;

        async Task FlushPendingCommitAsync()
        {
            if (pendingCommit is null) return;
            var task = pendingCommit;
            var meta = pendingMeta!;
            pendingCommit = null;
            pendingMeta = null;
            await task.ConfigureAwait(false);
            for (int i = 0; i < meta.Length; i++)
            {
                var (nPath, st, det) = meta[i];
                completed++;
                if (st == "failed") failed++;
                if (st == "partial") partial++;
                progress?.Report(new(st, nPath, completed, failed, partial, det));
            }
        }

        // Bounded content-hash dedup cache for repeated chunk texts within an indexing pass.
        bool enableDedup = items.Count > 4;
        var dedupCache = enableDedup
            ? new Dictionary<(string Op, int Budget, ulong H1, ulong H2), float[]>()
            : null;
        var dedupFifo = enableDedup
            ? new Queue<(string Op, int Budget, ulong H1, ulong H2)>()
            : null;

        static (string Op, int Budget, ulong H1, ulong H2) DedupKey(EmbeddingInput input)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(input.Value.AsSpan()), hash);
            ulong h1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]);
            ulong h2 = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash[8..16]);
            return (input.Operation, input.Budget, h1, h2);
        }

        try
        {
            var batch = new List<PreparedPipelineFile>(64);
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                batch.Clear();
                int totalJobs = 0;
                int batchFileCap = firstFileProbed ? 128 : 1;
                int batchJobCap = firstFileProbed ? 256 : 16;
                while (batch.Count < batchFileCap && totalJobs < batchJobCap && channel.Reader.TryRead(out var next))
                {
                    batch.Add(next);
                    totalJobs += next.Jobs.Count;
                }
                // Coalesce rapid producer arrivals up to a full embedding batch without stalling on slow files.
                if (firstFileProbed && batch.Count < batchFileCap && totalJobs < EmbeddingBatchSize && Volatile.Read(ref remainingProducers) > 0)
                {
                    using var coalesceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    coalesceCts.CancelAfter(8);
                    try
                    {
                        while (batch.Count < batchFileCap && totalJobs < EmbeddingBatchSize
                               && await channel.Reader.WaitToReadAsync(coalesceCts.Token).ConfigureAwait(false))
                        {
                            while (batch.Count < batchFileCap && totalJobs < batchJobCap && channel.Reader.TryRead(out var more))
                            {
                                batch.Add(more);
                                totalJobs += more.Jobs.Count;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                    }
                }
                if (batch.Count == 0) continue;

                var fileErrors = new List<string>?[batch.Count];
                var fileSucceeded = new int[batch.Count];
                for (int fIdx = 0; fIdx < batch.Count; fIdx++)
                    fileSucceeded[fIdx] = batch[fIdx].ReusedCount;
                progress?.Report(new("pending", batch[0].NormPath, completed, failed, partial));

                if (totalJobs > 0)
                {
                    var flatJobs = new List<(int FileIdx, int SegIdx, EmbeddingInput Input, (string Op, int Budget, ulong H1, ulong H2) Key)>(totalJobs);
                    for (int fIdx = 0; fIdx < batch.Count; fIdx++)
                    {
                        foreach (var job in batch[fIdx].Jobs)
                        {
                            if (dedupCache is not null)
                            {
                                var key = DedupKey(job.Input);
                                if (dedupCache.TryGetValue(key, out var cachedVec))
                                {
                                    batch[fIdx].Segments[job.Index] = batch[fIdx].Segments[job.Index] with { Vector = cachedVec };
                                    fileSucceeded[fIdx]++;
                                    continue;
                                }
                                flatJobs.Add((fIdx, job.Index, job.Input, key));
                            }
                            else
                            {
                                flatJobs.Add((fIdx, job.Index, job.Input, default));
                            }
                        }
                    }

                    if (flatJobs.Count > 0)
                    {
                        var segArrays = new IndexSegment[batch.Count][];
                        for (int fIdx = 0; fIdx < batch.Count; fIdx++)
                            segArrays[fIdx] = batch[fIdx].Segments;

                        await EmbedWithPersistentCacheAndDedupAsync(
                            flatJobs,
                            segArrays,
                            info?.ProfileId,
                            dedupCache,
                            dedupFifo,
                            static (fIdx, vec, segArrays, ctx) => ctx.Succeeded[fIdx]++,
                            static (fIdx, err, ctx) => (ctx.Errors[fIdx] ??= []).Add(err),
                            (Succeeded: fileSucceeded, Errors: fileErrors),
                            async (chunkInputs, ct) =>
                            {
                                try
                                {
                                    return embeddings is IHostEmbeddingService hostClient
                                        ? await hostClient.EmbedAsync(chunkInputs, ct, CancellationToken.None, EmbeddingBatchSize).ConfigureAwait(false)
                                        : await embeddings!.EmbedAsync(chunkInputs, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                                {
                                    var depErr = new EmbeddingDependencyException(error);
                                    if (!ackTasks && batch.Count > 0)
                                    {
                                        await FlushPendingCommitAsync().ConfigureAwait(false);
                                        await repository.UpsertFileAsync(batch[0].Row with { State = "failed", Detail = depErr.Message }, ct).ConfigureAwait(false);
                                        progress?.Report(new("failed", batch[0].NormPath, completed + 1, failed + 1, partial, depErr.Message));
                                    }
                                    throw depErr;
                                }
                            },
                            cancellationToken,
                            bypassCacheRead).ConfigureAwait(false);
                        firstFileProbed = true;
                    }
                }

                var upsertFiles = ackTasks ? null : new IndexedFile[batch.Count];
                var upserts = ackTasks ? new BatchFileUpsert[batch.Count] : null;
                var committedMeta = new (string NormPath, string State, string? Detail)[batch.Count];

                for (int fIdx = 0; fIdx < batch.Count; fIdx++)
                {
                    var item = batch[fIdx];
                    ExtractionResult result;
                    if (item.EarlyResult is { } early)
                    {
                        result = early;
                    }
                    else if (fileErrors[fIdx] is { Count: > 0 } errs)
                    {
                        result = new(item.Segments, fileSucceeded[fIdx] == 0 ? "failed" : "partial",
                            Join(item.RawDetail, $"{errs.Count} embedding errors: {string.Join("; ", errs.Distinct().Take(3))}"), item.RawInfo);
                    }
                    else if (item.Unavailable)
                    {
                        result = new(item.Segments, "partial", Join(item.RawDetail, FilePolicy.SemanticUnavailableDetail), item.RawInfo);
                    }
                    else
                    {
                        var finalState = item.Segments.Length == 0 && item.RawState == "done" ? "skipped" : item.RawState;
                        var finalDetail = item.RawDetail;
                        if (item.TruncatedForBackfill && finalState == "done")
                        {
                            finalState = "partial";
                            finalDetail = Join(finalDetail, item.DeferredAllTextForBackfill
                                ? FilePolicy.DeferredBackfillOnlyDetail
                                : FilePolicy.SampledInlineBackfillDetail);
                        }
                        result = new(item.Segments, finalState, finalDetail, item.RawInfo);
                    }

                    if (!code && FilePolicy.Extension(item.Candidate.Path) == "pptx" && presentationPages is not null && item.EarlyResult is null && result.Info is not null)
                    {
                        var title = FilePolicy.ResolveEmbeddingTitle(item.Candidate.Path, code, result.Info);
                        try { result = await presentationPages.AppendAsync(item.Candidate.Path, title, result, embeddings, info, allowAutomation: false, cancellationToken).ConfigureAwait(false); }
                        catch (NativePresentationEmbeddingException error) { throw new EmbeddingDependencyException(error, error.Message); }
                    }

                    if (result.State is "done" or "partial")
                    {
                        try
                        {
                            var now = new FileInfo(item.Candidate.Path);
                            if (!now.Exists || FilePolicy.Unsafe(now.Attributes) || now.Length != item.Candidate.Size || Math.Abs(Mtime(now) - item.Candidate.Mtime) >= 0.002)
                                result = new([], "pending", "File changed during extraction; retry on next indexing pass.");
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            result = new([], "failed", Describe(error));
                        }
                    }

                    string? finalInfo = result.Info;
                    if (finalInfo is null && item.SourceSha256V1 is not null && result.State is "done" or "partial" or "skipped")
                    {
                        finalInfo = JsonSerializer.Serialize(new { title = Path.GetFileNameWithoutExtension(item.Candidate.Path) });
                    }
                    if (finalInfo is not null)
                    {
                        var metadata = JsonNode.Parse(finalInfo)!.AsObject();
                        if (item.SourceSha256V1 is not null && result.State is "done" or "partial" or "skipped")
                            metadata["sourceSha256V1"] = item.SourceSha256V1;
                        metadata["indexRoot"] = item.Root;
                        metadata["lexicalRevision"] = "chinese-width-exact-v1";
                        finalInfo = metadata.ToJsonString();
                    }

                    var finalRow = item.Row with { State = result.State, Detail = result.Detail, Info = finalInfo, Segments = result.Segments };
                    if (ackTasks)
                    {
                        IndexTask? batchTask = null;
                        tasksByPath?.TryGetValue(item.NormPath, out batchTask);
                        upserts![fIdx] = new BatchFileUpsert(finalRow, item.NormPath, batchTask?.Tombstone, batchTask?.State, batchTask?.DueUtc, batchTask?.Attempts);
                    }
                    else
                        upsertFiles![fIdx] = finalRow;
                    committedMeta[fIdx] = (item.NormPath, result.State, result.Detail);
                }

                await FlushPendingCommitAsync().ConfigureAwait(false);
                if (repository is not System.Reflection.DispatchProxy)
                {
                    for (int fIdx = 0; fIdx < batch.Count; fIdx++)
                    {
                        var item = batch[fIdx];
                        if (item.PendingOcrSha256 is { Length: 32 } shaBytes && item.PendingOcrEntries is { Length: > 0 } entries)
                            await repository.UpsertOcrCacheAsync(shaBytes, WinSight.Shared.OcrIdentity.ModelProfile, entries, cancellationToken).ConfigureAwait(false);
                    }
                }
                pendingMeta = committedMeta;
                pendingCommit = ackTasks
                    ? repository.AckTasksWithUpsertsAsync(upserts!, cancellationToken)
                    : UpsertBatchAsync(upsertFiles!, cancellationToken);
            }

            await FlushPendingCommitAsync().ConfigureAwait(false);
            await Task.WhenAll(producers).ConfigureAwait(false);
            consumerCompleted = true;
            return (completed, failed, partial);
        }
        finally
        {
            await pipelineCts.CancelAsync().ConfigureAwait(false);
            channel.Writer.TryComplete();
            if (pendingCommit is not null)
            {
                try { await pendingCommit.ConfigureAwait(false); }
                catch (Exception) when (!consumerCompleted) { }
            }
            try { await Task.WhenAll(producers).ConfigureAwait(false); }
            catch (OperationCanceledException) when (pipelineCts.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException && !consumerCompleted)
            {
                // Preserve the primary consumer failure rather than overwriting it during unwind.
            }
        }
    }

    private async Task<PreparedPipelineFile> ExtractForPipelineAsync(
        string normPath,
        string root,
        Candidate file,
        IndexedFile row,
        bool code,
        EmbeddingInfo? info,
        DocumentExtractionOptions options,
        CancellationToken token) =>
        await ExtractForPipelineAsync(normPath, root, file, row, code, info, options, maxFileSeconds: 0, token).ConfigureAwait(false);

    private async Task<PreparedPipelineFile> ExtractForPipelineAsync(
        string normPath,
        string root,
        Candidate file,
        IndexedFile row,
        bool code,
        EmbeddingInfo? info,
        DocumentExtractionOptions options,
        int maxFileSeconds,
        CancellationToken token,
        IReadOnlyDictionary<(string Kind, string Modality, string Prompt), float[]>? priorVectors = null,
        bool bypassCacheRead = false)
    {
        try
        {
            using var lease = SafeFile.Open(file.Path);
            if (reportMissingMediaAsPartial && !code && file.Kind is "audio" or "video" && FilePolicy.Kind(file.Path, false) == file.Kind)
            {
                return new(normPath, root, file, row,
                    new([], "partial", "Native media coverage incomplete: inference host not found."),
                    [], "partial", null, null, [], false, false, false, null);
            }
            if (!extractor.CanExtract(file.Path, code))
            {
                return new(normPath, root, file, row,
                    new([], "skipped", "Unsupported extractor type."),
                    [], "skipped", null, null, [], false, false, false, null);
            }

            bool includeSourceSnapshot = !code && NeedsSourceSnapshot(file.Path);
            using ContentExtractor.HashingReadStream? hashingStream = includeSourceSnapshot
                && extractor is ContentExtractor
                && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 }
                ? new ContentExtractor.HashingReadStream(lease.Stream)
                : null;

            ExtractionResult result;
            byte[]? precomputedShaBytes = null;
            CachedOcrPage[]? pendingOcrEntries = null;
            using var budget = maxFileSeconds > 0 ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            if (budget is not null) budget.CancelAfter(TimeSpan.FromSeconds(maxFileSeconds));
            var extractToken = budget?.Token ?? token;
            try
            {
                if (!code && file.Kind is "image" or "screenshot"
                    && extractor is ContentExtractor imgExt && imgExt.HasNativeMedia
                    && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 }
                    && repository is not System.Reflection.DispatchProxy)
                {
                    lease.Stream.Position = 0;
                    precomputedShaBytes = await SHA256.HashDataAsync(lease.Stream, extractToken).ConfigureAwait(false);
                    lease.Stream.Position = 0;
                    CachedOcrPage? hit = null;
                    if (!bypassCacheRead)
                    {
                        var map = await repository.ReadOcrCacheAsync(precomputedShaBytes, WinSight.Shared.OcrIdentity.ModelProfile, [0], extractToken).ConfigureAwait(false);
                        map.TryGetValue(0, out hit);
                    }
                    var (imgRes, newEntry) = await imgExt.ExtractImageWithOcrCacheAsync(file.Path, hit, extractToken).ConfigureAwait(false);
                    result = imgRes;
                    if (newEntry is not null && result.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) != true)
                        pendingOcrEntries = [newEntry];
                }
                else
                {
                    if (!code && file.Kind == "pdf" && documentPages is { IsFallbackOnly: true }
                        && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 }
                        && repository is not System.Reflection.DispatchProxy)
                    {
                        lease.Stream.Position = 0;
                        precomputedShaBytes = await SHA256.HashDataAsync(lease.Stream, extractToken).ConfigureAwait(false);
                        lease.Stream.Position = 0;
                    }
                    result = extractor is ContentExtractor concreteExtractor && lease.Stream is not null
                        ? await concreteExtractor.ExtractAsync(file.Path, (Stream?)hashingStream ?? lease.Stream, code, options, extractToken).ConfigureAwait(false)
                        : await extractor.ExtractAsync(file.Path, code, options, extractToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (maxFileSeconds > 0 && !token.IsCancellationRequested)
            {
                return new(normPath, root, file, row,
                    new([], "partial", $"deferred: parsing exceeded the {maxFileSeconds}s per-file budget; retried on a later pass."),
                    [], "partial", null, null, [], false, false, false, null);
            }
            token.ThrowIfCancellationRequested();
            if (!code && FilePolicy.Extension(file.Path) == "pptx" && presentationPages is not null && result.State == "skipped" && result.Info is not null)
            {
                using var metadata = JsonDocument.Parse(result.Info);
                if (metadata.RootElement.TryGetProperty("nativeVisualEligible", out var eligible) && eligible.ValueKind == JsonValueKind.True)
                    result = result with { State = "done", Detail = null };
            }
            async Task<ExtractionResult> AttachEarlySnapshotAsync(ExtractionResult target)
            {
                if (includeSourceSnapshot
                    && target.State is "done" or "skipped" or "partial"
                    && target.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) != true
                    && target.Detail?.Contains("private key", StringComparison.OrdinalIgnoreCase) != true
                    && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 })
                {
                    try
                    {
                        string skippedHash;
                        if (precomputedShaBytes is { Length: 32 })
                        {
                            skippedHash = Convert.ToHexString(precomputedShaBytes).ToLowerInvariant();
                        }
                        else if (hashingStream is not null)
                        {
                            skippedHash = await hashingStream.CompleteHashAsync(token).ConfigureAwait(false);
                        }
                        else
                        {
                            lease.Stream.Position = 0;
                            skippedHash = Convert.ToHexString(await SHA256.HashDataAsync(lease.Stream, token).ConfigureAwait(false)).ToLowerInvariant();
                        }
                        var metaObj = target.Info is not null
                            ? JsonNode.Parse(target.Info)!.AsObject()
                            : new JsonObject { ["title"] = Path.GetFileNameWithoutExtension(file.Path) };
                        metaObj["sourceSha256V1"] = skippedHash;
                        target = target with { Info = metaObj.ToJsonString() };
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
                }
                return target;
            }
            if (!code && file.Kind == "pdf" && documentPages is { IsFallbackOnly: true } && NativeDocumentPages.NeedsPdfPigFallback(result.Info))
            {
                var fallbackTitle = FilePolicy.ResolveEmbeddingTitle(file.Path, code, result.Info);
                ExtractionResult fallbackResult;
                try
                {
                    fallbackResult = await documentPages.AppendAsync(file.Path, fallbackTitle, result, embeddings, info, token, precomputedShaBytes, bypassCacheRead).ConfigureAwait(false);
                }
                catch (NativeDocumentEmbeddingException error)
                {
                    throw new EmbeddingDependencyException(error, error.Message);
                }
                fallbackResult = await AttachEarlySnapshotAsync(fallbackResult).ConfigureAwait(false);
                return new(normPath, root, file, row, fallbackResult, [], fallbackResult.State, fallbackResult.Detail, fallbackResult.Info, [], false, false, false, null);
            }
            var (early, segments, rawState, rawDetail, rawInfo, jobs, unavailable, truncated, deferredAllText, reusedCount) =
                PrepareExtractedSegments(file, result, code, embeddings, info, inlineEmbeddingCap, priorVectors);
            if (early is not null)
            {
                early = await AttachEarlySnapshotAsync(early).ConfigureAwait(false);
                return new(normPath, root, file, row, early, [], early.State, early.Detail, early.Info, [], false, false, false, null, reusedCount, precomputedShaBytes, pendingOcrEntries);
            }

            string? hash = null;
            bool potentialSnapshot = rawState is "done" or "partial";
            if (includeSourceSnapshot && potentialSnapshot && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 })
            {
                try
                {
                    if (precomputedShaBytes is { Length: 32 })
                    {
                        hash = Convert.ToHexString(precomputedShaBytes).ToLowerInvariant();
                    }
                    else if (hashingStream is not null)
                    {
                        hash = await hashingStream.CompleteHashAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        lease.Stream.Position = 0;
                        hash = Convert.ToHexString(await SHA256.HashDataAsync(lease.Stream, token).ConfigureAwait(false)).ToLowerInvariant();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    return new(normPath, root, file, row,
                        new([], "failed", "Source snapshot failed: " + e.Message),
                        [], "failed", null, null, [], false, false, false, null);
                }
            }

            return new(normPath, root, file, row, null, segments, rawState, rawDetail, rawInfo, jobs, unavailable, truncated, deferredAllText, hash, reusedCount, precomputedShaBytes, pendingOcrEntries);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            return new(normPath, root, file, row,
                new([], "failed", Describe(error)),
                [], "failed", null, null, [], false, false, false, null);
        }
    }

    private async Task GuardMetadataAsync(IReadOnlyList<IndexedFile> files, EmbeddingInfo? info, bool code, CancellationToken token, bool writeIfUnchanged = true)
    {
        var fingerprint = "native-extraction-v2|" + (code ? "code-lines1800-cells" : "documents-tok450-ov50-pdfpig0.1.16-imagehost");
        var stored = await repository.GetMetaAsync("indexing_fingerprint", token);
        var profile = await repository.GetMetaAsync("profile_id", token);
        if (stored is not null && stored != fingerprint || stored is null && files.Count != 0)
            throw new InvalidDataException("Index extraction fingerprint differs or is missing. Rebuild in a separate empty index; Force does not reset metadata.");
        if (info is not null)
        {
            if (string.IsNullOrWhiteSpace(info.ProfileId) || info.Dimension != VectorContract.Dimension)
                throw new InvalidDataException("Embedding profile must be identified and have dimension 768.");
            if (profile is not null && !FilePolicy.IsCompatibleProfile(info.ProfileId, profile) || profile is null && files.Any(f => f.Segments.Any(s => s.Vector is not null)))
                throw new InvalidDataException("Index model profile differs or is missing. Rebuild in a separate empty index; Force never mixes vectors.");
        }
        // All guards precede all metadata writes. A crash between writes remains fail-closed on the next run.
        if (stored is null)
        {
            await repository.SetMetaAsync("indexing_fingerprint", fingerprint, token);
            if (await repository.GetMetaAsync("vector_encoding", token) is null)
                await repository.SetMetaAsync("vector_encoding", "int8", token);
            var storedDictionary = await repository.GetMetaAsync("dictionary_fingerprint", token);
            if (string.IsNullOrEmpty(storedDictionary))
            {
                await repository.SetMetaAsync("dictionary_fingerprint", NativeSegmenter.Fingerprint(Array.Empty<string>()), token);
            }
        }
        if (info is not null && (writeIfUnchanged || profile != info.ProfileId))
        {
            await repository.SetMetaAsync("profile_id", info.ProfileId, token);
            await repository.SetMetaAsync("embedding_info", JsonSerializer.Serialize(info), token);
        }
    }

    private static async Task<Crawl> WalkAsync(string root, string[] excluded, HashSet<string> types, IndexRequest request, GitKeptFiles? git, IProgress<IndexProgress>? progress, int remainingEntries, CancellationToken token)
    {
        var failures = new List<IndexingFailure>();
        var count = 0;
        string? identity = null;
        var files = new List<Candidate>();
        var skippedUnsafe = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skips = excluded.Where(p => FilePolicy.Inside(p, root)).ToArray();
        var queue = new Stack<(string Path, int Depth, bool Project, GitKeptFiles.Repository? Repository)>();
        queue.Push((root, 0, false, null));
        while (queue.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (item.Depth > 128) throw new IOException("Directory depth exceeds 128; reconciliation disabled for this root.");
                if (remainingEntries <= 0) throw new IOException($"Walk exceeds {MaxWalkEntries} entries; reconciliation disabled for this root.");
                using var lease = SafeFile.Open(item.Path, true);
                if (item.Depth == 0) identity = lease.Identity;
                var repositoryFiles = item.Repository;
                if (git is not null)
                {
                    if (item.Depth == 0) repositoryFiles = await git.FindAsync(item.Path, token);
                    else if (GitKeptFiles.HasMarker(item.Path, out var metadataDirectory))
                    {
                        if (!metadataDirectory) continue; // Frozen crawler excludes nested submodules/worktrees.
                        repositoryFiles = await git.LoadAsync(item.Path, token);
                    }
                }
                var project = item.Project || FilePolicy.ProjectMarkers.Any(m => File.Exists(Path.Combine(item.Path, m)) || Directory.Exists(Path.Combine(item.Path, m)));
                var entries = new System.IO.Enumeration.FileSystemEnumerable<(string FullPath, FileAttributes Attributes, long Length, double Mtime)>(
                    item.Path,
                    (ref System.IO.Enumeration.FileSystemEntry entry) =>
                        (entry.ToFullPath(), entry.Attributes, entry.Length, (entry.LastWriteTimeUtc - DateTimeOffset.UnixEpoch).TotalSeconds),
                    new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 });
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > remainingEntries) throw new IOException($"Walk exceeds {MaxWalkEntries} entries; reconciliation disabled for this root.");
                    var path = FilePolicy.NormalizeEnumeratedPath(entry.FullPath);
                    if (!FilePolicy.Inside(path, root)) throw new IOException("Enumeration escaped authorized root.");
                    if (skips.Any(s => FilePolicy.Under(path, s))) continue;
                    var attributes = entry.Attributes;
                    if (FilePolicy.Unsafe(attributes))
                    {
                        skippedUnsafe++;
                        seen.Add(path);
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            var failure = new IndexingFailure(root, path, "crawl_failed", "Unsafe/reparse/cloud directory not enumerated; root reconciliation disabled.");
                            failures.Add(failure);
                            progress?.Report(new(failure.Phase, failure.Path, 0, 0, 0, failure.Detail));
                        }
                        continue;
                    }
                    if ((attributes & FileAttributes.Hidden) != 0 || Path.GetFileName(path).StartsWith('.')) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!FilePolicy.SkipFolder(path, request.Code)) queue.Push((path, item.Depth + 1, project, repositoryFiles));
                        continue;
                    }
                    if (types.Contains(FilePolicy.Extension(path))) continue;
                    var kind = FilePolicy.Kind(path, request.Code);
                    if (kind is null || (!request.Code && project && kind != "screenshot")) continue;
                    if (repositoryFiles is not null && !repositoryFiles.Keeps(path)) continue;
                    seen.Add(path);
                    var maximum = request.Code ? Math.Min(request.MaxFileBytes, FilePolicy.Extension(path) == "ipynb" ? 20L << 20 : 1L << 20) : request.MaxFileBytes;
                    var reason = entry.Length > maximum ? $"File exceeds MaxFileBytes/type limit ({maximum})." : null;
                    files.Add(new(path, kind, entry.Length, entry.Mtime, reason));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var failure = new IndexingFailure(root, item.Path, "crawl_failed", Describe(error));
                failures.Add(failure);
                progress?.Report(new(failure.Phase, failure.Path, 0, 0, 0, failure.Detail));
                if (count > remainingEntries) break;
            }
        }
        return new(root, identity, count, failures, seen, files, skippedUnsafe);
    }

    private static bool HasCurrentUnchangedInfo(string path, bool code, string? info, DocumentExtractionOptions options)
    {
        bool needOffice = !code && FilePolicy.Extension(path) is "docx" or "pptx" or "xlsx";
        bool needLexical = !code;
        bool needSnapshot = !code && NeedsSourceSnapshot(path);
        if (!needOffice && !needLexical && !needSnapshot) return true;
        if (info is null) return false;
        using var document = JsonDocument.Parse(info);
        var root = document.RootElement;
        if (needOffice && (!root.TryGetProperty("sourceRevision", out var sr) || sr.GetString() != CurrentOfficeIdentity(options)))
            return false;
        if (needLexical && (!root.TryGetProperty("lexicalRevision", out var lr) || lr.GetString() != "chinese-width-exact-v1"))
            return false;
        if (needSnapshot && (!root.TryGetProperty("sourceSha256V1", out var sh) || sh.ValueKind != JsonValueKind.String
            || sh.GetString() is not { Length: 64 } hex || !hex.All(Uri.IsHexDigit)))
            return false;
        return true;
    }

    private static bool HasCurrentLexicalRevision(string? info)
    {
        if (info is null) return false;
        using var document = JsonDocument.Parse(info);
        return document.RootElement.TryGetProperty("lexicalRevision", out var value) && value.GetString() == "chinese-width-exact-v1";
    }

    private static bool HasCurrentOfficeRevision(string path, bool code, string? info, DocumentExtractionOptions options)
    {
        if (code || FilePolicy.Extension(path) is not ("docx" or "pptx" or "xlsx")) return true;
        if (info is null) return false;
        using var metadata = JsonDocument.Parse(info);
        return metadata.RootElement.TryGetProperty("sourceRevision", out var value) && value.GetString() == CurrentOfficeIdentity(options);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string CurrentOfficeIdentity(DocumentExtractionOptions options) => OfficeDocumentExtractor.Identity(options);

    internal static bool NeedsSourceSnapshot(string path) => FilePolicy.NeedsSourceSnapshot(path);
    private static bool HasSourceSnapshot(string? info)
    {
        if(info is null)return false;using var json=JsonDocument.Parse(info);
        return json.RootElement.TryGetProperty("sourceSha256V1",out var hash)&&hash.ValueKind==JsonValueKind.String&&hash.GetString() is {Length:64} text&&text.All(Uri.IsHexDigit);
    }
    private async Task<ExtractionResult> ProcessAsync(Candidate file, bool code, EmbeddingInfo? info, DocumentExtractionOptions options, bool allowPowerPointAutomation, CancellationToken token, bool bypassCacheRead = false)
    {
        return await ProcessContentAsync(file, code, info, options, allowPowerPointAutomation, token, includeSourceSnapshot: !code && NeedsSourceSnapshot(file.Path), bypassCacheRead: bypassCacheRead);
    }

    private async Task<ExtractionResult> ProcessContentAsync(Candidate file, bool code, EmbeddingInfo? info, DocumentExtractionOptions options, bool allowPowerPointAutomation, CancellationToken token, bool includeSourceSnapshot = false, bool bypassCacheRead = false)
    {
        try
        {
            using var lease = SafeFile.Open(file.Path);
            byte[]? cachedSourceSha256 = null;
            async Task<ExtractionResult> ExtractCoreAsync()
            {
                if (IsNativeMedia(file, code))
                {
                    if (lease.Stream!.Length > ContentExtractor.MaxBytes)
                        return new([], "partial", $"Native media coverage incomplete: source exceeds {ContentExtractor.MaxBytes} byte limit.");
                    return await ProcessNativeMediaAsync(file, info, token);
                }
                if (reportMissingMediaAsPartial && !code && file.Kind is "audio" or "video" && FilePolicy.Kind(file.Path, false) == file.Kind)
                    return new([], "partial", "Native media coverage incomplete: inference host not found.");
                if (!extractor.CanExtract(file.Path, code)) return new([], "skipped", "Unsupported extractor type.");
                ExtractionResult result;
                if (!code && file.Kind is "image" or "screenshot"
                    && extractor is ContentExtractor imgExtractor && imgExtractor.HasNativeMedia
                    && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 }
                    && repository is not System.Reflection.DispatchProxy)
                {
                    lease.Stream.Position = 0;
                    cachedSourceSha256 = await SHA256.HashDataAsync(lease.Stream, token).ConfigureAwait(false);
                    lease.Stream.Position = 0;
                    CachedOcrPage? hit = null;
                    if (!bypassCacheRead)
                    {
                        var map = await repository.ReadOcrCacheAsync(cachedSourceSha256, WinSight.Shared.OcrIdentity.ModelProfile, [0], token).ConfigureAwait(false);
                        map.TryGetValue(0, out hit);
                    }
                    var (imgRes, newEntry) = await imgExtractor.ExtractImageWithOcrCacheAsync(file.Path, hit, token).ConfigureAwait(false);
                    result = imgRes;
                    if (newEntry is not null && result.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) != true)
                        await repository.UpsertOcrCacheAsync(cachedSourceSha256, WinSight.Shared.OcrIdentity.ModelProfile, [newEntry], token).ConfigureAwait(false);
                }
                else
                {
                    if (!code && file.Kind == "pdf" && documentPages is not null
                        && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 }
                        && repository is not System.Reflection.DispatchProxy)
                    {
                        lease.Stream.Position = 0;
                        cachedSourceSha256 = await SHA256.HashDataAsync(lease.Stream, token).ConfigureAwait(false);
                        lease.Stream.Position = 0;
                    }
                    result = await extractor.ExtractAsync(file.Path, code, options, token);
                }
                token.ThrowIfCancellationRequested();
                if (!code && FilePolicy.Extension(file.Path) == "pptx" && presentationPages is not null && result.State == "skipped" && result.Info is not null)
                {
                    using var metadata = JsonDocument.Parse(result.Info);
                    if (metadata.RootElement.TryGetProperty("nativeVisualEligible", out var eligible) && eligible.ValueKind == JsonValueKind.True)
                        result = result with { State = "done", Detail = null };
                }
                var (early, segments, rawState, rawDetail, rawInfo, jobs, unavailable, truncatedForBackfill, deferredAllText, _) =
                    PrepareExtractedSegments(file, result, code, embeddings, info, inlineEmbeddingCap);
                if (early is not null)
                {
                    if (!code && NeedsSourceSnapshot(file.Path)
                        && early.State is "skipped" or "partial"
                        && early.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) != true
                        && early.Detail?.Contains("private key", StringComparison.OrdinalIgnoreCase) != true
                        && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 }
                        && early.Info is null)
                    {
                        early = early with { Info = JsonSerializer.Serialize(new { title = Path.GetFileNameWithoutExtension(file.Path) }) };
                    }
                    return early;
                }

                var errors = new List<string>();
                var succeeded = 0;
                if (jobs.Count > 0)
                {
                    var flatJobs = new List<(int FileIdx, int SegIdx, EmbeddingInput Input, (string Op, int Budget, ulong H1, ulong H2) Key)>(jobs.Count);
                    foreach (var job in jobs)
                        flatJobs.Add((0, job.Index, job.Input, default));

                    var state = (Succeeded: 0, Errors: errors);
                    await EmbedWithPersistentCacheAndDedupAsync(
                        flatJobs,
                        [segments],
                        info?.ProfileId,
                        dedupCache: null,
                        dedupFifo: null,
                        static (_, _, _, s) => { },
                        static (_, err, s) => s.Errors.Add(err),
                        state,
                        async (chunkInputs, ct) =>
                        {
                            try { return await embeddings!.EmbedAsync(chunkInputs, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                            { throw new EmbeddingDependencyException(error); }
                        },
                        token,
                        bypassCacheRead).ConfigureAwait(false);
                    for (int i = 0; i < flatJobs.Count; i++)
                    {
                        if (segments[flatJobs[i].SegIdx].Vector is not null)
                            succeeded++;
                    }
                }
                if (errors.Count != 0) return new(segments, succeeded == 0 ? "failed" : "partial", Join(rawDetail, $"{errors.Count} embedding errors: {string.Join("; ", errors.Distinct().Take(3))}"), rawInfo);
                if (unavailable) return new(segments, "partial", Join(rawDetail, FilePolicy.SemanticUnavailableDetail), rawInfo);
                var finalState = segments.Length == 0 && rawState == "done" ? "skipped" : rawState;
                var finalDetail = rawDetail;
                if (truncatedForBackfill && finalState == "done")
                {
                    finalState = "partial";
                    finalDetail = Join(finalDetail, deferredAllText
                        ? FilePolicy.DeferredBackfillOnlyDetail
                        : FilePolicy.SampledInlineBackfillDetail);
                }
                var encoded = new ExtractionResult(segments, finalState, finalDetail, rawInfo);
                var title = FilePolicy.ResolveEmbeddingTitle(file.Path, code, rawInfo);
                if (!code && file.Kind == "pdf" && documentPages is not null)
                {
                    try { return await documentPages.AppendAsync(file.Path, title, encoded, embeddings, info, token, cachedSourceSha256, bypassCacheRead); }
                    catch (NativeDocumentEmbeddingException error) { throw new EmbeddingDependencyException(error, error.Message); }
                }
                if (!code && FilePolicy.Extension(file.Path) == "pptx" && presentationPages is not null)
                {
                    try { return await presentationPages.AppendAsync(file.Path, title, encoded, embeddings, info, allowPowerPointAutomation, token); }
                    catch (NativePresentationEmbeddingException error) { throw new EmbeddingDependencyException(error, error.Message); }
                }
                return encoded;
            }

            var finalResult = await ExtractCoreAsync();
            if (includeSourceSnapshot
                && finalResult.State is "done" or "partial" or "skipped"
                && finalResult.Detail?.Contains("private-key", StringComparison.OrdinalIgnoreCase) != true
                && finalResult.Detail?.Contains("private key", StringComparison.OrdinalIgnoreCase) != true
                && lease.Stream is { Length: > 0 and <= 256L * 1024 * 1024 })
            {
                try
                {
                    byte[] hashBytes;
                    if (cachedSourceSha256 is { Length: 32 })
                    {
                        hashBytes = cachedSourceSha256;
                    }
                    else
                    {
                        lease.Stream.Position = 0;
                        hashBytes = await SHA256.HashDataAsync(lease.Stream, token);
                    }
                    var hash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                    var metadata = finalResult.Info is not null
                        ? JsonNode.Parse(finalResult.Info)!.AsObject()
                        : new JsonObject { ["title"] = Path.GetFileNameWithoutExtension(file.Path) };
                    metadata["sourceSha256V1"] = hash;
                    return finalResult with { Info = metadata.ToJsonString() };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                {
                    return new([], "failed", "Source snapshot failed: " + e.Message);
                }
            }
            return finalResult;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (EmbeddingDependencyException) { throw; }
        // This boundary records real per-file extraction errors, never converts them into empty success/no_data.
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        { return new([], "failed", IsNativeMedia(file, code) ? DescribeMediaFailure("source access", error) : Describe(error)); }
    }

    private bool IsNativeMedia(Candidate file, bool code) => mediaSampling is not null && !code
        && file.Kind is "audio" or "video" && FilePolicy.Kind(file.Path, false) == file.Kind;

    private static bool HasCurrentMediaRevision(string? info)
    {
        if (info is null) return false;
        try
        {
            using var metadata = JsonDocument.Parse(info);
            return metadata.RootElement.ValueKind == JsonValueKind.Object
                && metadata.RootElement.TryGetProperty("native_media_revision", out var revision)
                && revision.ValueKind == JsonValueKind.String && revision.GetString() == NativeMediaSamplingService.Revision;
        }
        catch (JsonException) { return false; }
    }

    private async Task<ExtractionResult> ProcessNativeMediaAsync(Candidate file, EmbeddingInfo? info, CancellationToken token)
    {
        var segments = new List<IndexSegment>();
        var errors = new List<string>();
        EmbeddingDependencyException? embeddingFailure = null;
        var stage = "source acquisition";
        if (embeddings is null || info is null)
            return new([], "partial", "Native media coverage incomplete: embedding service/information unavailable.");
        var includeImage = info.Capabilities.Contains("image", StringComparer.OrdinalIgnoreCase);
        var includeAudio = info.Capabilities.Contains("audio", StringComparer.OrdinalIgnoreCase);
        if (file.Kind == "audio" && !includeAudio || file.Kind == "video" && !includeImage && !includeAudio)
            return new([], "partial", "Native media coverage incomplete: no usable embedding modality capability.");
        try
        {
            using var source = NativeMediaSource.Acquire(file.Path, file.Kind);
            stage = "metadata";
            await using var session = await mediaSampling!.OpenAsync(source, token);
            stage = "sampling/decode/protocol/cleanup";
            var metadata = session.Metadata;
            if (metadata.Kind != file.Kind || !double.IsFinite(metadata.DurationSeconds) || metadata.DurationSeconds <= 0)
                throw new InvalidDataException("Native sampler returned invalid source metadata.");
            var omitted = file.Kind == "video" && !includeImage || (file.Kind == "audio" || metadata.HasAudio) && !includeAudio;
            var count = 0;
            var hitSegmentCap = false;
            await foreach (var sample in session.ReadAsync(includeImage, includeAudio, token))
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (count >= ContentExtractor.MaxSegments)
                    {
                        hitSegmentCap = true;
                        break;
                    }
                    count++;
                    var segment = sample.Segment;
                    if ((segment.Kind, segment.Modality, sample.Input.Operation) is not (("frame", "image", "image") or ("audio", "audio", "audio"))
                        || segment.Location is not double start || segment.LocationEnd is not double end
                        || !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start || end > metadata.DurationSeconds)
                        throw new InvalidDataException("Native sampler returned an invalid modality or source interval.");
                    IReadOnlyList<EmbeddingResult> vectors;
                    try { vectors = await embeddings.EmbedAsync([sample.Input], token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                    { embeddingFailure = new EmbeddingDependencyException(error, DescribeMediaFailure(
                        FormattableString.Invariant($"embedding [{start:R}, {end:R})"), error)); throw embeddingFailure; }
                    token.ThrowIfCancellationRequested();
                    if (vectors.Count != 1)
                    { errors.Add(MediaEmbeddingError(start, end, "item-count")); continue; }
                    var vector = vectors[0];
                    if (vector.Error is not null || vector.Vector is null)
                    { errors.Add(MediaEmbeddingError(start, end, vector.Error is not null ? "item-error" : "missing-vector")); continue; }
                    try { VectorContract.Validate(vector.Vector); }
                    catch (InvalidDataException) { errors.Add(MediaEmbeddingError(start, end, "invalid-vector")); continue; }
                    // Only typed sampler leases supply paths; neither an artifact path nor untrusted extractor text is persisted.
                    segments.Add(segment with { Excerpt = null, Vector = vector.Vector });
                }
                finally { await sample.DisposeAsync(); }
            }
            token.ThrowIfCancellationRequested();
            if (errors.Count != 0)
                return new(segments, segments.Count == 0 ? "failed" : "partial",
                    Join(session.Detail, $"{errors.Count} embedding errors: {string.Join("; ", errors.Distinct().Take(3))}"));
            if (omitted || hitSegmentCap || !session.CoverageComplete)
                return new(segments, "partial", Join(session.Detail, hitSegmentCap
                    ? $"Native media coverage truncated at {ContentExtractor.MaxSegments} segments."
                    : "Native media coverage incomplete: omitted modality or sampling limit."));
            var nativeInfo = JsonSerializer.Serialize(new
            {
                native_media_revision = NativeMediaSamplingService.Revision,
                duration = metadata.DurationSeconds,
                has_audio = metadata.HasAudio,
                segments = segments.Count
            });
            return new(segments, segments.Count == 0 ? "skipped" : "done", session.Detail, nativeInfo);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (EmbeddingDependencyException) { throw; }
        // Keep already embedded items when a later decode/protocol/cleanup operation fails, without claiming complete coverage.
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            token.ThrowIfCancellationRequested();
            if (embeddingFailure is not null)
                throw new EmbeddingDependencyException(new AggregateException(embeddingFailure, error),
                    embeddingFailure.Message + " " + DescribeMediaFailure("cleanup after embedding failure", error));
            return new(segments, segments.Count == 0 ? "failed" : "partial", DescribeMediaFailure(stage, error));
        }
    }

    // NM-N2B1R-01: external messages/type names can encode artifact or task paths in arbitrary forms.
    // Only trusted stages/categories and numeric diagnostics cross the media persistence boundary; causes stay transient.
    private static string DescribeMediaFailure(string stage, Exception error)
    {
        var category = error switch
        {
            InvalidDataException => "invalid-data",
            IOException => "io",
            UnauthorizedAccessException => "permission",
            JsonException => "protocol",
            TimeoutException => "timeout",
            NotSupportedException => "unsupported",
            ArgumentException => "argument",
            ObjectDisposedException => "disposed",
            InvalidOperationException => "invalid-state",
            AggregateException => "aggregate",
            OperationCanceledException => "cancelled",
            _ => "other"
        };
        return FormattableString.Invariant($"Native media {stage} failed (category: {category}, HResult: {error.HResult}).");
    }

    private static string MediaEmbeddingError(double start, double end, string category)
        => FormattableString.Invariant($"Native media embedding [{start:R}, {end:R}) failed (category: {category}).");

    private static SafeFile? TryOpenDirectory(string path, out string? problem)
    {
        problem = null;
        try { return SafeFile.Open(path, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { problem = Describe(error); return null; }
    }
    private static double Mtime(FileInfo file) => (file.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
    private async Task<EmbeddingInfo?> GetBackgroundEmbeddingInfoAsync(CancellationToken cancellationToken)
    {
        if (embeddings is null) return null;
        if (embeddings is IHostEmbeddingService host)
            return await host.GetOrStartInfoAsync(interactive: false, cancellationToken).ConfigureAwait(false);
        return await embeddings.GetInfoAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Describe(Exception error) => $"{error.GetType().Name}: {ContentExtractor.Prefix(error.Message, 1024)}";
    private static string Join(string? first, string second) => first is null ? second : first + " " + second;
    private static bool HasWords(string text)
    {
        var letters = 0;
        var others = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            if (Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark) letters++;
            else others++;
        }
        return letters > 0 && letters * 4 >= others;
    }

    private async Task EmbedWithPersistentCacheAndDedupAsync<TState>(
        IReadOnlyList<(int FileIdx, int SegIdx, EmbeddingInput Input, (string Op, int Budget, ulong H1, ulong H2) Key)> flatJobs,
        IndexSegment[][] segArrays,
        string? profileId,
        Dictionary<(string Op, int Budget, ulong H1, ulong H2), float[]>? dedupCache,
        Queue<(string Op, int Budget, ulong H1, ulong H2)>? dedupFifo,
        Action<int, float[], IndexSegment[][], TState> onSucceeded,
        Action<int, string, TState> onError,
        TState state,
        Func<EmbeddingInput[], CancellationToken, Task<IReadOnlyList<EmbeddingResult>>> embedBatchAsync,
        CancellationToken ct,
        bool bypassCacheRead = false)
    {
        bool usePersistentCache = !string.IsNullOrWhiteSpace(profileId) && repository is not System.Reflection.DispatchProxy;
        var textHashes = new Dictionary<int, (string Hex, byte[] Bytes)>();
        if (usePersistentCache)
        {
            var uniqueHashes = new Dictionary<string, byte[]>(flatJobs.Count, StringComparer.Ordinal);
            for (int i = 0; i < flatJobs.Count; i++)
            {
                if (flatJobs[i].Input.Operation != "text") continue;
                var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(flatJobs[i].Input.Value));
                var hex = Convert.ToHexString(hashBytes);
                textHashes[i] = (hex, hashBytes);
                uniqueHashes.TryAdd(hex, hashBytes);
            }
            if (!bypassCacheRead && uniqueHashes.Count > 0)
            {
                var dbCache = await repository.ReadEmbeddingCacheAsync(profileId!, uniqueHashes.Values.ToArray(), ct).ConfigureAwait(false);
                if (dbCache.Count > 0)
                {
                    var remaining = new List<(int FileIdx, int SegIdx, EmbeddingInput Input, (string Op, int Budget, ulong H1, ulong H2) Key, byte[]? HashBytes)>(flatJobs.Count);
                    for (int i = 0; i < flatJobs.Count; i++)
                    {
                        var job = flatJobs[i];
                        if (textHashes.TryGetValue(i, out var hInfo) && dbCache.TryGetValue(hInfo.Hex, out var blob))
                        {
                            try
                            {
                                var cachedVec = VectorContract.DequantizeInt8(blob);
                                segArrays[job.FileIdx][job.SegIdx] = segArrays[job.FileIdx][job.SegIdx] with { Vector = cachedVec };
                                if (dedupCache is not null && dedupFifo is not null && !dedupCache.ContainsKey(job.Key))
                                {
                                    if (dedupCache.Count >= MaxSegmentDedupCache && dedupFifo.TryDequeue(out var oldest))
                                        dedupCache.Remove(oldest);
                                    dedupCache[job.Key] = cachedVec;
                                    dedupFifo.Enqueue(job.Key);
                                }
                                onSucceeded(job.FileIdx, cachedVec, segArrays, state);
                                continue;
                            }
                            catch (InvalidDataException)
                            {
                            }
                        }
                        remaining.Add((job.FileIdx, job.SegIdx, job.Input, job.Key, textHashes.TryGetValue(i, out var hi) ? hi.Bytes : null));
                    }
                    await EmbedMissesAsync(remaining).ConfigureAwait(false);
                    return;
                }
            }
        }

        var allMisses = new List<(int FileIdx, int SegIdx, EmbeddingInput Input, (string Op, int Budget, ulong H1, ulong H2) Key, byte[]? HashBytes)>(flatJobs.Count);
        for (int i = 0; i < flatJobs.Count; i++)
        {
            var job = flatJobs[i];
            allMisses.Add((job.FileIdx, job.SegIdx, job.Input, job.Key, textHashes.TryGetValue(i, out var hi) ? hi.Bytes : null));
        }
        await EmbedMissesAsync(allMisses).ConfigureAwait(false);

        async Task EmbedMissesAsync(List<(int FileIdx, int SegIdx, EmbeddingInput Input, (string Op, int Budget, ulong H1, ulong H2) Key, byte[]? HashBytes)> misses)
        {
            if (misses.Count == 0) return;
            var cacheWrites = usePersistentCache ? new List<(byte[] PromptHash, byte[] VecBlob)>() : null;
            foreach (var group in misses.GroupBy(j => (j.Input.Operation, j.Input.Budget)))
            {
                var uniqueInputs = new List<EmbeddingInput>();
                var uniqueHashes = new List<byte[]?>();
                var valueToTargets = new Dictionary<string, List<(int FileIdx, int SegIdx, (string Op, int Budget, ulong H1, ulong H2) Key)>>(StringComparer.Ordinal);
                var valueToSlot = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var item in group)
                {
                    if (!valueToSlot.TryGetValue(item.Input.Value, out int slot))
                    {
                        slot = uniqueInputs.Count;
                        valueToSlot[item.Input.Value] = slot;
                        uniqueInputs.Add(item.Input);
                        uniqueHashes.Add(item.HashBytes);
                        valueToTargets[item.Input.Value] = [];
                    }
                    valueToTargets[item.Input.Value].Add((item.FileIdx, item.SegIdx, item.Key));
                }

                var orderedSlots = Enumerable.Range(0, uniqueInputs.Count)
                    .OrderBy(idx => uniqueInputs[idx].Value.Length)
                    .ToArray();

                foreach (var slotChunk in orderedSlots.Chunk(EmbeddingBatchSize))
                {
                    ct.ThrowIfCancellationRequested();
                    var chunkInputs = new EmbeddingInput[slotChunk.Length];
                    for (int c = 0; c < slotChunk.Length; c++)
                        chunkInputs[c] = uniqueInputs[slotChunk[c]];
                    var vectors = await embedBatchAsync(chunkInputs, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (vectors.Count != chunkInputs.Length)
                    {
                        foreach (int uIdx in slotChunk)
                            foreach (var target in valueToTargets[uniqueInputs[uIdx].Value])
                                onError(target.FileIdx, "Embedding item count differs from request.", state);
                        continue;
                    }

                    for (int c = 0; c < slotChunk.Length; c++)
                    {
                        int uIdx = slotChunk[c];
                        var inputVal = uniqueInputs[uIdx].Value;
                        var targets = valueToTargets[inputVal];
                        var vector = vectors[c];
                        if (vector.Error is not null || vector.Vector is null)
                        {
                            string err = vector.Error ?? "Embedding is missing.";
                            foreach (var target in targets)
                                onError(target.FileIdx, err, state);
                            continue;
                        }
                        try
                        {
                            VectorContract.Validate(vector.Vector);
                        }
                        catch (InvalidDataException error)
                        {
                            foreach (var target in targets)
                                onError(target.FileIdx, error.Message, state);
                            continue;
                        }

                        if (cacheWrites is not null && uniqueInputs[uIdx].Operation == "text" && uniqueHashes[uIdx] is { Length: 32 } hBytes)
                            cacheWrites.Add((hBytes, VectorContract.QuantizeInt8(vector.Vector)));

                        foreach (var (fIdx, segIdx, key) in targets)
                        {
                            if (dedupCache is not null && dedupFifo is not null && !dedupCache.ContainsKey(key))
                            {
                                if (dedupCache.Count >= MaxSegmentDedupCache && dedupFifo.TryDequeue(out var oldest))
                                    dedupCache.Remove(oldest);
                                dedupCache[key] = vector.Vector;
                                dedupFifo.Enqueue(key);
                            }
                            segArrays[fIdx][segIdx] = segArrays[fIdx][segIdx] with { Vector = vector.Vector };
                            onSucceeded(fIdx, vector.Vector, segArrays, state);
                        }
                    }
                }
            }

            if (cacheWrites is { Count: > 0 })
                await repository.UpsertEmbeddingCacheAsync(profileId!, cacheWrites, ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertPendingAsync(IReadOnlyList<IndexedFile> files, CancellationToken cancellationToken)
    {
        if (repository is System.Reflection.DispatchProxy)
        {
            foreach (var file in files)
                await repository.UpsertFileAsync(file, cancellationToken).ConfigureAwait(false);
            return;
        }
        await repository.UpsertPendingFilesAsync(files, cancellationToken).ConfigureAwait(false);
    }

    private async Task UpsertBatchAsync(IReadOnlyList<IndexedFile> files, CancellationToken cancellationToken)
    {
        if (repository is System.Reflection.DispatchProxy)
        {
            foreach (var file in files)
                await repository.UpsertFileAsync(file, cancellationToken).ConfigureAwait(false);
            return;
        }
        await repository.UpsertFilesBatchAsync(files, cancellationToken).ConfigureAwait(false);
    }
}

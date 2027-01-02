using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WinSight.Core;

namespace WinSight.Infrastructure.Inference;

/// <summary>Owns one lazy, dual-lane JSONL/SHM inference host. Callers supply task prompts verbatim.</summary>
public sealed class InferenceHostClient : IHostEmbeddingService, IHostRerankClient
{
    internal const int MaxLineBytes = 1024 * 1024;
    private const int MaxPending = 32;
    private const int MaxQueryCacheEntries = 256;
    private const int MaxInteractiveYieldMilliseconds = 2000;
    private const int YieldPollMilliseconds = 5;
    internal const int ShmSlotCount = 2;
    internal const int ShmSlotBytes = 1024 * 1024; // 1 MiB/slot -> up to 341 vectors of 768 floats per zero-copy batch
    private const int ShmBulkSlot = 0;
    private const int ShmInteractiveSlot = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SearchValues<char> Base64NoPadChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/");
    private readonly string executable, modelDirectory, manifestPath;
    private readonly string accelerator;
    private readonly TimeSpan startupTimeout, requestTimeout;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim interactiveGate = new(1, 1);
    private readonly SemaphoreSlim rerankGate = new(1, 1);
    private readonly object queryCacheLock = new();
    private readonly Dictionary<(string ProfileId, string Prompt), LinkedListNode<(string ProfileId, string Prompt, float[] Vector)>> queryCacheMap = new();
    private readonly LinkedList<(string ProfileId, string Prompt, float[] Vector)> queryCacheLru = new();
    private readonly object inflightInteractiveSync = new();
    private readonly Dictionary<(string Value, int Budget), Task<IReadOnlyList<EmbeddingResult>>> inflightInteractiveQueries = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource disposedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Timer idleWatchdogTimer;
    private volatile Session? session;
    private EmbeddingInfo? identity;
    private volatile EmbeddingInfo? verifiedIdentity;
    private int pending, disposed, interactiveWaiting;
    private int supportsNpuQuiet;
    private int supportsRerank;
    private int rerankerWarm;
    private long nextId, lastInteractiveTick = -10000;
    private long lastActivityTick = Environment.TickCount64;
    private long lastIdleTrimActivityTick = -1;

    internal TimeSpan IdleTrimTimeout { get; set; } = TimeSpan.FromMinutes(2);
    internal TimeSpan IdleRetireTimeout { get; set; } = TimeSpan.FromMinutes(10);
    public bool AllowRerankerWarmup { get; set; } = true;

    public bool SupportsNpuQuiet => Volatile.Read(ref supportsNpuQuiet) != 0;
    public bool SupportsRerank => Volatile.Read(ref supportsRerank) != 0;
    public bool IsSessionLive => session is not null && Volatile.Read(ref disposed) == 0;
    public bool IsRerankerWarm => Volatile.Read(ref rerankerWarm) != 0 && IsSessionLive;
    internal bool HasPendingInteractiveRequest => Volatile.Read(ref interactiveWaiting) > 0;

    public InferenceHostClient(string executable, string modelDirectory, string manifestPath,
        string accelerator = "auto")
        : this(executable, modelDirectory, manifestPath, accelerator,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)) { }

    public InferenceHostClient(string executable, string modelDirectory, string manifestPath,
        bool automaticProviders)
        : this(executable, modelDirectory, manifestPath, automaticProviders ? "auto" : "cpu",
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(120)) { }

    internal InferenceHostClient(string executable, string modelDirectory, string manifestPath,
        string accelerator,
        TimeSpan startupTimeout, TimeSpan requestTimeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(accelerator);
        if (startupTimeout <= TimeSpan.Zero || requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        this.executable = executable;
        this.modelDirectory = modelDirectory;
        this.manifestPath = manifestPath;
        this.accelerator = accelerator;
        this.startupTimeout = startupTimeout;
        this.requestTimeout = requestTimeout;
        idleWatchdogTimer = new Timer(OnIdleWatchdogTick, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    internal InferenceHostClient(string executable, string modelDirectory, string manifestPath,
        bool automaticProviders, TimeSpan startupTimeout, TimeSpan requestTimeout)
        : this(executable, modelDirectory, manifestPath, automaticProviders ? "auto" : "cpu",
            startupTimeout, requestTimeout) { }

    public bool TryGetVerifiedIdentity(out EmbeddingInfo info)
    {
        if (Volatile.Read(ref disposed) == 0 && session is not null && verifiedIdentity is { } current)
        {
            info = current;
            return true;
        }
        info = null!;
        return false;
    }

    public Task<EmbeddingInfo> GetOrStartInfoAsync(bool interactive, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetVerifiedIdentity(out var cached))
            return Task.FromResult(cached);
        return GetInfoAsync(interactive, cancellationToken);
    }

    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        GetInfoAsync(interactive: true, cancellationToken);

    internal Task<EmbeddingInfo> GetInfoAsync(bool interactive, CancellationToken cancellationToken = default) => ExecuteAsync(async token =>
    {
        var reqId = Interlocked.Increment(ref nextId);
        using var reply = await ExchangeAsync(new { id = reqId, op = "info" }, reqId, token);
        var info = ReadInfo(reply.RootElement);
        CheckIdentity(info);
        verifiedIdentity = info;
        return info;
    }, cancellationToken, start: true, interactive: interactive, recordActivity: false);

    public async Task TrimIdleSessionsAsync(CancellationToken cancellationToken = default)
    {
        if (session is null || disposed != 0) return;
        try
        {
            await ExecuteAsync(async token =>
            {
                if (session is null) return 0;
                var reqId = Interlocked.Increment(ref nextId);
                using var reply = await ExchangeAsync(new { id = reqId, op = "trim" }, reqId, token);
                bool loaded = reply.RootElement.TryGetProperty("reranker_loaded", out var rl) && rl.ValueKind == JsonValueKind.True;
                Volatile.Write(ref rerankerWarm, loaded ? 1 : 0);
                return 0;
            }, cancellationToken, start: false, interactive: false, recordActivity: false).ConfigureAwait(false);
        }
        catch { }
    }

    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default) =>
        EmbedCoreAsync(inputs, interactive: false, cancellationToken);

    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken, CancellationToken preemptToken, int maxTextBatch = 32) =>
        EmbedCoreAsync(inputs, interactive: false, cancellationToken, preemptToken, maxTextBatch);

    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken, CancellationToken preemptToken, int maxTextBatch, bool preferNpuQuiet) =>
        EmbedCoreAsync(inputs, interactive: false, cancellationToken, preemptToken, maxTextBatch, preferNpuQuiet);

    /// <summary>
    /// User-query path. It overtakes queued bulk batches and, once the host has accepted the request, a caller that stops
    /// waiting (the next keystroke) abandons only its own wait: the host finishes the short request, the reply is consumed,
    /// and the model stays loaded instead of being killed and cold-started.
    /// </summary>
    public Task<IReadOnlyList<EmbeddingResult>> EmbedInteractiveAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default) =>
        EmbedCoreAsync(inputs, interactive: true, cancellationToken);

    private async Task<IReadOnlyList<EmbeddingResult>> EmbedCoreAsync(IReadOnlyList<EmbeddingInput> inputs, bool interactive, CancellationToken cancellationToken, CancellationToken preemptToken = default, int maxTextBatch = 32, bool preferNpuQuiet = false, bool allowDualLane = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count > 4096) throw new ArgumentOutOfRangeException(nameof(inputs), "At most 4096 items per call.");
        var snapshot = inputs.ToArray();
        foreach (var input in snapshot)
        {
            if (input is null || input.Operation is not ("text" or "image" or "audio") || input.Value is null || input.Budget is < 1 or > 1120)
                throw new ArgumentException("Each input requires text/image/audio, a non-null value and budget in 1..1120.", nameof(inputs));
            // Strict encoding rejects unpaired surrogates instead of silently replacing caller text.
            if (StrictUtf8.GetByteCount(input.Value) > MaxLineBytes / 2)
                throw new ArgumentException("An input exceeds the bounded JSONL request size.", nameof(inputs));
        }
        if (snapshot.Length == 0)
        {
            // Preserve the historical contract: an empty call still observes disposal and cancellation.
            return await ExecuteAsync<IReadOnlyList<EmbeddingResult>>(_ => Task.FromResult<IReadOnlyList<EmbeddingResult>>([]),
                cancellationToken, start: false, interactive, preemptToken).ConfigureAwait(false);
        }
        if (interactive && snapshot.Length == 1 && snapshot[0].Operation == "text"
            && TryGetCachedInteractiveQuery(snapshot[0].Value, out var cachedVector))
        {
            return [new EmbeddingResult(cachedVector)];
        }
        if (allowDualLane && interactive && snapshot.Length == 1 && snapshot[0].Operation == "text" && session is { DualLaneReady: true })
        {
            var queryKey = (snapshot[0].Value, snapshot[0].Budget);
            Task<IReadOnlyList<EmbeddingResult>> sharedTask;
            lock (inflightInteractiveSync)
            {
                if (!inflightInteractiveQueries.TryGetValue(queryKey, out sharedTask!))
                {
                    sharedTask = RunSharedInteractiveDualLaneAsync(snapshot[0], queryKey);
                    inflightInteractiveQueries[queryKey] = sharedTask;
                }
            }
            return await sharedTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        // Each wire batch takes the host separately, so a waiting user query can slip in between two bulk batches.
        var results = new List<EmbeddingResult>(snapshot.Length);
        for (var offset = 0; offset < snapshot.Length;)
        {
            var from = offset;
            var (batch, count) = await ExecuteAsync(async token =>
            {
                var first = snapshot[from];
                if (!identity!.Capabilities.Contains(first.Operation, StringComparer.Ordinal))
                    throw new PreWireValidationException(new NotSupportedException($"Host does not advertise {first.Operation} capability."));
                var curSession = session!;
                bool dualLane = curSession.DualLaneReady;
                var maxBatch = !interactive && !dualLane && (Volatile.Read(ref interactiveWaiting) > 0
                    || (Interlocked.Read(ref lastInteractiveTick) is >= 0 and var tick && Environment.TickCount64 - tick < 500))
                    ? 4
                    : (first.Operation == "text" ? Math.Clamp(maxTextBatch, 1, 256) : 32);
                var size = 1;
                while (size < maxBatch && from + size < snapshot.Length && snapshot[from + size].Operation == first.Operation
                    && snapshot[from + size].Budget == first.Budget) size++;
                int? shmSlot = curSession.ShmReady && (long)size * VectorContract.Dimension * sizeof(float) <= ShmSlotBytes
                    ? ShmBulkSlot
                    : null;
                var id = Interlocked.Increment(ref nextId);
                bool sendNpuQuiet = preferNpuQuiet && !interactive && first.Operation == "text";
                byte[] payload;
                while (true)
                {
                    var items = snapshot.Skip(from).Take(size).Select(item => item.Value).ToArray();
                    payload = shmSlot.HasValue
                        ? (sendNpuQuiet
                            ? JsonSerializer.SerializeToUtf8Bytes(new { id, op = first.Operation, budget = first.Budget, priority = "bulk", npu_quiet = true, shm_slot = shmSlot.Value, inputs = items })
                            : JsonSerializer.SerializeToUtf8Bytes(new { id, op = first.Operation, budget = first.Budget, priority = interactive ? "interactive" : "bulk", shm_slot = shmSlot.Value, inputs = items }))
                        : (sendNpuQuiet
                            ? JsonSerializer.SerializeToUtf8Bytes(new { id, op = first.Operation, budget = first.Budget, priority = "bulk", npu_quiet = true, inputs = items })
                            : JsonSerializer.SerializeToUtf8Bytes(new { id, op = first.Operation, budget = first.Budget, priority = interactive ? "interactive" : "bulk", inputs = items }));
                    if (payload.Length <= MaxLineBytes) break;
                    if (size == 1) throw new PreWireValidationException(new ArgumentException("An input exceeds the bounded JSONL request size.", nameof(inputs)));
                    size = Math.Max(1, size / 2);
                }
                using var reply = await ExchangeBytesAsync(payload, id, token).ConfigureAwait(false);
                return (ReadBatch(reply.RootElement, size, curSession, shmSlot), size);
            }, cancellationToken, start: true, interactive, preemptToken).ConfigureAwait(false);
            results.AddRange(batch);
            offset += count;
        }
        if (interactive && snapshot.Length == 1 && snapshot[0].Operation == "text"
            && results.Count == 1 && results[0].Error is null && results[0].Vector is { } vec
            && verifiedIdentity is { } curIdentity)
        {
            CacheInteractiveQuery(curIdentity.ProfileId, snapshot[0].Value, vec);
        }
        return results;
    }

    private async Task<IReadOnlyList<EmbeddingResult>> RunSharedInteractiveDualLaneAsync(EmbeddingInput input, (string Value, int Budget) queryKey)
    {
        try
        {
            var fast = await RunInteractiveDualLaneAsync(input, lifetime.Token).ConfigureAwait(false);
            if (fast.Count == 1 && fast[0].Error is null && fast[0].Vector is { } fastVec && verifiedIdentity is { } fastId)
                CacheInteractiveQuery(fastId.ProfileId, queryKey.Value, fastVec);
            return fast;
        }
        finally
        {
            lock (inflightInteractiveSync)
            {
                inflightInteractiveQueries.Remove(queryKey);
            }
        }
    }

    public async Task<double[]> RerankAsync(string query, IReadOnlyList<string> candidates, CancellationToken cancellationToken = default)
        => (await RerankAsync(query, candidates, allowColdLoad: true, cancellationToken).ConfigureAwait(false)) ?? Array.Empty<double>();

    public async Task<double[]?> RerankAsync(string query, IReadOnlyList<string> candidates, bool allowColdLoad, CancellationToken cancellationToken = default)
        => await RerankAsync(query, candidates, allowColdLoad, timeoutMs: 0, cancellationToken).ConfigureAwait(false);

    public async Task<double[]?> RerankAsync(string query, IReadOnlyList<string> candidates, bool allowColdLoad, int timeoutMs, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0) return Array.Empty<double>();
        if (candidates.Count > 30) throw new ArgumentOutOfRangeException(nameof(candidates), "At most 30 candidates per rerank call.");
        cancellationToken.ThrowIfCancellationRequested();

        _ = await GetOrStartInfoAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        if (!SupportsRerank)
            throw new NotSupportedException("Host does not advertise rerank capability.");

        var candidateArray = candidates as string[] ?? candidates.ToArray();
        bool allowWarmup = AllowRerankerWarmup;
        var curSession = session;
        if (curSession is { DualLaneReady: true })
        {
            if (!await rerankGate.WaitAsync(requestTimeout, cancellationToken).ConfigureAwait(false))
                throw new TimeoutException("Rerank queue wait timed out.");
            var gateTransferred = false;
            try
            {
                curSession = session;
                if (curSession is not null && curSession.DualLaneReady)
                {
                    var reqId = Interlocked.Increment(ref nextId);
                    var payload = timeoutMs > 0
                        ? JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, op = "rerank", query, candidates = candidateArray, allow_cold_load = allowColdLoad, allow_warmup = allowWarmup, timeout_ms = timeoutMs })
                        : JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, op = "rerank", query, candidates = candidateArray, allow_cold_load = allowColdLoad, allow_warmup = allowWarmup });
                    if (payload.Length > MaxLineBytes)
                        throw new ArgumentException("Rerank request exceeds the bounded JSONL size.");

                    Interlocked.Exchange(ref lastActivityTick, Environment.TickCount64);
                    var replyTask = curSession.SendMultiplexedAsync(payload, reqId, requestTimeout, lifetime.Token);
                    JsonDocument reply;
                    try
                    {
                        reply = await replyTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
                    {
                        gateTransferred = true;
                        var abandonedSession = curSession;
                        _ = replyTask.ContinueWith(t =>
                        {
                            if (t.IsCompletedSuccessfully) t.Result.Dispose();
                            else { _ = t.Exception; Reset(abandonedSession); }
                            rerankGate.Release();
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        throw;
                    }
                    using (reply)
                    {
                        var scores = ReadRerankScores(reply.RootElement, candidateArray.Length);
                        if (scores is { Length: > 0 })
                            Volatile.Write(ref rerankerWarm, 1);
                        return scores;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException)
            {
                Reset(curSession);
                throw;
            }
            finally
            {
                if (!gateTransferred) rerankGate.Release();
            }
        }

        return await ExecuteAsync(async token =>
        {
            if (!SupportsRerank)
                throw new PreWireValidationException(new NotSupportedException("Host does not advertise rerank capability."));
            var reqId = Interlocked.Increment(ref nextId);
            var payload = timeoutMs > 0
                ? JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, op = "rerank", query, candidates = candidateArray, allow_cold_load = allowColdLoad, allow_warmup = allowWarmup, timeout_ms = timeoutMs })
                : JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, op = "rerank", query, candidates = candidateArray, allow_cold_load = allowColdLoad, allow_warmup = allowWarmup });
            if (payload.Length > MaxLineBytes)
                throw new PreWireValidationException(new ArgumentException("Rerank request exceeds the bounded JSONL size."));
            using var reply = await ExchangeBytesAsync(payload, reqId, token).ConfigureAwait(false);
            var scores = ReadRerankScores(reply.RootElement, candidateArray.Length);
            if (scores is { Length: > 0 })
                Volatile.Write(ref rerankerWarm, 1);
            return scores;
        }, cancellationToken, start: true, interactive: true).ConfigureAwait(false);
    }

    private static double[]? ReadRerankScores(JsonElement root, int expectedCount)
    {
        Require(Flag(root, "ok"), "Host rerank request failed.");
        if ((root.TryGetProperty("skipped_cold", out var scEl) && scEl.ValueKind == JsonValueKind.True)
            || (root.TryGetProperty("skipped_deadline", out var sdEl) && sdEl.ValueKind == JsonValueKind.True)
            || (root.TryGetProperty("skipped_superseded", out var ssEl) && ssEl.ValueKind == JsonValueKind.True))
            return null;
        var scoresEl = Field(root, "scores", JsonValueKind.Array);
        Require(scoresEl.GetArrayLength() == expectedCount, "Host rerank score count mismatch.");
        var scores = new double[expectedCount];
        int i = 0;
        foreach (var item in scoresEl.EnumerateArray())
        {
            double val = 0;
            Require(item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out val) && double.IsFinite(val),
                "Host rerank returned non-finite score.");
            scores[i++] = val;
        }
        return scores;
    }

    private async Task<IReadOnlyList<EmbeddingResult>> RunInteractiveDualLaneAsync(EmbeddingInput input, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var curSession = session;
        if (curSession is not { DualLaneReady: true })
            return await EmbedCoreAsync([input], interactive: true, cancellationToken, allowDualLane: false).ConfigureAwait(false);

        if (!await interactiveGate.WaitAsync(requestTimeout, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException("Interactive inference queue wait timed out.");

        var gateTransferred = false;
        try
        {
            curSession = session;
            if (curSession is null || !curSession.DualLaneReady)
            {
                interactiveGate.Release();
                gateTransferred = true;
                return await EmbedCoreAsync([input], interactive: true, cancellationToken, allowDualLane: false).ConfigureAwait(false);
            }
            if (!identity!.Capabilities.Contains(input.Operation, StringComparer.Ordinal))
                throw new NotSupportedException($"Host does not advertise {input.Operation} capability.");

            int? shmSlot = curSession.ShmReady && (long)VectorContract.Dimension * sizeof(float) <= ShmSlotBytes
                ? ShmInteractiveSlot
                : null;
            var id = Interlocked.Increment(ref nextId);
            byte[] payload = shmSlot.HasValue
                ? JsonSerializer.SerializeToUtf8Bytes(new { id, op = input.Operation, budget = input.Budget, priority = "interactive", shm_slot = shmSlot.Value, inputs = new[] { input.Value } })
                : JsonSerializer.SerializeToUtf8Bytes(new { id, op = input.Operation, budget = input.Budget, priority = "interactive", inputs = new[] { input.Value } });
            if (payload.Length > MaxLineBytes)
                throw new ArgumentException("An input exceeds the bounded JSONL request size.", nameof(input));

            Interlocked.Exchange(ref lastActivityTick, Environment.TickCount64);
            var replyTask = curSession.SendMultiplexedAsync(payload, id, requestTimeout, lifetime.Token);
            JsonDocument reply;
            try
            {
                reply = await replyTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                // Abandon wait while letting the background dual-lane exchange finish and release interactiveGate + ShmInteractiveSlot safely.
                gateTransferred = true;
                var abandonedSession = curSession;
                _ = replyTask.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        t.Result.Dispose();
                    }
                    else
                    {
                        _ = t.Exception;
                        Reset(abandonedSession);
                    }
                    interactiveGate.Release();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            using (reply)
            {
                return ReadBatch(reply.RootElement, 1, curSession, shmSlot);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException)
        {
            Reset(curSession);
            throw;
        }
        finally
        {
            if (!gateTransferred) interactiveGate.Release();
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken, bool start = true, bool interactive = false, CancellationToken preemptToken = default, bool recordActivity = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        preemptToken.ThrowIfCancellationRequested();
        if (recordActivity) Interlocked.Exchange(ref lastActivityTick, Environment.TickCount64);
        if (Interlocked.Increment(ref pending) > MaxPending)
        {
            Interlocked.Decrement(ref pending);
            throw new InvalidOperationException("Inference request admission limit reached.");
        }
        if (!interactive) return await RunSerializedAsync(action, cancellationToken, start, interactive: false, preemptToken, recordActivity).ConfigureAwait(false);
        // The work runs to completion once the host owns it; only this caller's wait is abandoned on cancellation.
        Interlocked.Increment(ref interactiveWaiting);
        var work = RunSerializedAsync(action, cancellationToken, start, interactive: true, recordActivity: recordActivity);
        try { return await work.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !work.IsCompleted)
        {
            _ = work.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<T> RunSerializedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken callerToken, bool start, bool interactive, CancellationToken preemptToken = default, bool recordActivity = true)
    {
        CancellationTokenSource? waitLink = null;
        CancellationTokenSource? activeLink = null;
        CancellationTokenSource? shielded = null;
        var acquired = false;
        var counted = interactive;
        try
        {
            waitLink = preemptToken.CanBeCanceled && !interactive
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken, lifetime.Token, preemptToken)
                : CancellationTokenSource.CreateLinkedTokenSource(callerToken, lifetime.Token);
            activeLink = CancellationTokenSource.CreateLinkedTokenSource(callerToken, lifetime.Token);
            // Interactive work is shielded from caller cancellation once the gate is taken; it still ends with the client and the request timeout.
            shielded = interactive ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token) : activeLink;

            var yieldDeadline = Environment.TickCount64 + MaxInteractiveYieldMilliseconds;
            while (true)
            {
                if (!interactive) await YieldToInteractiveAsync(waitLink.Token, yieldDeadline).ConfigureAwait(false);
                // Queueing is bounded in both size and time; cancelling a waiter must not reset another caller's child.
                if (!await gate.WaitAsync(requestTimeout, waitLink.Token).ConfigureAwait(false)) throw new TimeoutException("Inference queue wait timed out.");
                if (!interactive && Volatile.Read(ref interactiveWaiting) > 0 && Environment.TickCount64 < yieldDeadline)
                {
                    gate.Release();
                    continue;
                }
                acquired = true;
                break;
            }
            shielded.Token.ThrowIfCancellationRequested();
            if (start) await EnsureStartedAsync(shielded.Token).ConfigureAwait(false);
            if (interactive) session?.SetInteractiveBoost(true);
            return await action(shielded.Token).ConfigureAwait(false);
        }
        catch (PreWireValidationException preWire)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(preWire.InnerException!).Throw();
            throw;
        }
        catch (OperationCanceledException) when ((callerToken.IsCancellationRequested || preemptToken.IsCancellationRequested) && !lifetime.IsCancellationRequested && session is { DualLaneReady: true })
        {
            throw;
        }
        catch
        {
            if (acquired) Reset();
            throw;
        }
        finally
        {
            if (interactive) shielded?.Dispose();
            activeLink?.Dispose();
            waitLink?.Dispose();
            if (interactive) Interlocked.Exchange(ref lastInteractiveTick, Environment.TickCount64);
            if (recordActivity) Interlocked.Exchange(ref lastActivityTick, Environment.TickCount64);
            if (counted && Interlocked.Decrement(ref interactiveWaiting) == 0) session?.SetInteractiveBoost(false);
            if (acquired) gate.Release();
            Interlocked.Decrement(ref pending);
        }
    }

    private void OnIdleWatchdogTick(object? state)
    {
        if (Volatile.Read(ref disposed) != 0 || session is null || Volatile.Read(ref pending) > 0) return;
        long actTick = Interlocked.Read(ref lastActivityTick);
        long idleMs = Environment.TickCount64 - actTick;
        if (idleMs >= (long)IdleRetireTimeout.TotalMilliseconds)
        {
            if (!gate.Wait(0)) return;
            try
            {
                if (Volatile.Read(ref disposed) == 0
                    && Volatile.Read(ref pending) == 0
                    && session is not null
                    && Environment.TickCount64 - Interlocked.Read(ref lastActivityTick) >= (long)IdleRetireTimeout.TotalMilliseconds)
                {
                    Reset();
                }
            }
            catch { }
            finally { gate.Release(); }
            return;
        }
        if (idleMs >= (long)IdleTrimTimeout.TotalMilliseconds
            && Interlocked.Exchange(ref lastIdleTrimActivityTick, actTick) != actTick)
        {
            _ = TrimIdleSessionsAsync(lifetime.Token);
        }
    }

    private sealed class PreWireValidationException(Exception inner) : Exception(inner.Message, inner);

    /// <summary>Bulk batches step aside while a user query is queued; the wait is capped so a typing burst cannot starve indexing.</summary>
    private Task YieldToInteractiveAsync(CancellationToken token, long yieldDeadlineTick)
    {
        if ((Volatile.Read(ref interactiveWaiting) == 0 && Environment.TickCount64 - Interlocked.Read(ref lastInteractiveTick) >= 35)
            || Environment.TickCount64 >= yieldDeadlineTick)
            return Task.CompletedTask;
        return YieldToInteractiveCoreAsync(token, yieldDeadlineTick);
    }

    private async Task YieldToInteractiveCoreAsync(CancellationToken token, long yieldDeadlineTick)
    {
        while ((Volatile.Read(ref interactiveWaiting) > 0 || Environment.TickCount64 - Interlocked.Read(ref lastInteractiveTick) < 35)
               && Environment.TickCount64 < yieldDeadlineTick)
        {
            await Task.Delay(YieldPollMilliseconds, token).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<string> BuildArguments(string modelDirectory, string manifestPath,
        string accelerator)
    {
        // Provider acquisition lives in the isolated Foundry host; the inference host only registers what is
        // already on the machine, so it takes no install switch.
        return new List<string> { "--stdio", "--models", modelDirectory, "--manifest", manifestPath, "--device", accelerator };
    }

    internal static string ExpectedRequestedProvider(string accelerator) => accelerator switch
    {
        "cpu" => "CPUExecutionProvider",
        "auto" => "device-auto-with-real-model-gates",
        "discrete-gpu" => "device-discrete-gpu-with-real-model-gates",
        "npu" => "device-npu-with-real-model-gates",
        "gpu" => "device-gpu-with-real-model-gates",
        _ => throw new ArgumentException($"Unsupported accelerator: '{accelerator}'. Allowed: auto, discrete-gpu, npu, gpu, cpu.", nameof(accelerator))
    };

    private async Task EnsureStartedAsync(CancellationToken token)
    {
        if (session is not null) return;
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException($"Inference host executable not found: '{executable}'. Please check installation.", executable);
        }
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in BuildArguments(modelDirectory, manifestPath, accelerator))
            start.ArgumentList.Add(argument);
        session = Session.Start(start, accelerator);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(startupTimeout);
        try
        {
            using var ready = await session.ReadDirectAsync(deadline.Token);
            var root = ready.RootElement;
            Require(Number(root, "protocol") == 1, "Unsupported inference protocol.");
            if (!Flag(root, "ready")) throw new InvalidDataException("Inference host startup failed: " + Text(root, "error"));
            var info = ReadInfo(root);
            CheckIdentity(info);
            identity ??= info;
            verifiedIdentity = info;

            bool hostShm = root.TryGetProperty("shm_v1", out var shmProp) && shmProp.ValueKind == JsonValueKind.True;
            bool hostDual = root.TryGetProperty("dual_lane_v1", out var dualProp) && dualProp.ValueKind == JsonValueKind.True;
            if (hostShm)
            {
                var shmName = $"Local\\WinSight_VecShm_{Environment.ProcessId}_{Guid.NewGuid():N}";
                MemoryMappedFile? mmf = null;
                MemoryMappedViewAccessor? view = null;
                try
                {
                    try
                    {
                        long totalBytes = (long)ShmSlotCount * ShmSlotBytes;
                        mmf = MemoryMappedFile.CreateNew(shmName, totalBytes, MemoryMappedFileAccess.ReadWrite);
                        view = mmf.CreateViewAccessor(0, totalBytes, MemoryMappedFileAccess.ReadWrite);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        // Degrade cleanly to Base64 JSONL if OS policy restricts shared memory creation.
                        view?.Dispose();
                        mmf?.Dispose();
                        view = null;
                        mmf = null;
                    }
                    if (mmf is not null && view is not null)
                    {
                        var attachId = Interlocked.Increment(ref nextId);
                        var attachBytes = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            id = attachId,
                            op = "shm_attach",
                            name = shmName,
                            slots = ShmSlotCount,
                            slot_bytes = ShmSlotBytes
                        });
                        using var attachReply = await ExchangeDirectAsync(session, attachBytes, attachId, deadline.Token);
                        if (Flag(attachReply.RootElement, "ok"))
                        {
                            session.AttachShm(mmf, view);
                            mmf = null;
                            view = null;
                        }
                    }
                }
                finally
                {
                    view?.Dispose();
                    mmf?.Dispose();
                }
            }
            if (hostDual)
            {
                session.EnableDualLane();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Inference host startup timed out.");
        }
    }

    private Task<JsonDocument> ExchangeAsync(object request, long id, CancellationToken token) =>
        ExchangeBytesAsync(JsonSerializer.SerializeToUtf8Bytes(request), id, token);

    private Task<JsonDocument> ExchangeBytesAsync(byte[] request, long id, CancellationToken token)
    {
        var cur = session!;
        if (cur.DualLaneReady)
            return cur.SendMultiplexedAsync(request, id, requestTimeout, token);
        return ExchangeDirectAsync(cur, request, id, token);
    }

    private async Task<JsonDocument> ExchangeDirectAsync(Session cur, byte[] request, long id, CancellationToken token)
    {
        Require(request.Length <= MaxLineBytes, "Request exceeds 1 MiB.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(requestTimeout);
        JsonDocument? reply = null;
        try
        {
            byte[] lineBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(request.Length + 1);
            try
            {
                Buffer.BlockCopy(request, 0, lineBuf, 0, request.Length);
                lineBuf[request.Length] = (byte)'\n';
                await cur.Input.WriteAsync(lineBuf.AsMemory(0, request.Length + 1), deadline.Token).ConfigureAwait(false);
                await cur.Input.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(lineBuf);
            }
            reply = await cur.ReadDirectAsync(deadline.Token);
            Require(Number(reply.RootElement, "id") == id, "Inference reply id mismatch.");
            _ = Flag(reply.RootElement, "ok");
            return reply;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            reply?.Dispose();
            throw new TimeoutException("Inference request timed out.");
        }
        catch
        {
            reply?.Dispose();
            throw;
        }
    }

    private EmbeddingInfo ReadInfo(JsonElement root)
    {
        Require(Number(root, "protocol") == 1, "Unsupported inference protocol.");
        if (root.TryGetProperty("ok", out _)) Require(Flag(root, "ok"), "Host info request failed.");
        var info = Field(root, "info", JsonValueKind.Object);
        Require(Number(info, "dim") == VectorContract.Dimension, "Host dimension mismatch.");
        var profile = Text(info, "profile_id");
        Require(IsHash(profile), "Invalid embedding profile id.");
        var model = Text(info, "model");
        var revision = Text(info, "revision");
        Require(model == "onnx-community/embeddinggemma-2-ONNX" && revision == "daa72c51243991dfcaf9f9137d2c573d8f7790c0", "Host model identity mismatch.");
        Require(Text(info, "dtype") is "q4" or "fp32-static" or "int8-fp32", "Host dtype mismatch.");
        var runtime = Text(info, "runtime");
        Require(runtime.StartsWith("windows-ml-ort-", StringComparison.Ordinal) && runtime.Length > 15, "Invalid host runtime.");
        var provider = Text(info, "requested_provider");
        var expectedProvider = ExpectedRequestedProvider(accelerator);
        Require(provider == expectedProvider, "Host requested provider mismatch.");
        Require(!Flag(info, "provider_downloads_allowed"), "Host must never allow provider downloads.");
        var textOnly = Flag(info, "text_only");
        var capabilities = Field(root, "capabilities", JsonValueKind.Object);
        var text = Flag(capabilities, "text");
        var image = Flag(capabilities, "image");
        var audio = Flag(capabilities, "audio");
        bool npuQuietCap = capabilities.TryGetProperty("npu_quiet", out var nqProp) && nqProp.ValueKind == JsonValueKind.True;
        Volatile.Write(ref supportsNpuQuiet, npuQuietCap ? 1 : 0);
        bool rerankCap = capabilities.TryGetProperty("rerank", out var rrProp) && rrProp.ValueKind == JsonValueKind.True;
        Volatile.Write(ref supportsRerank, rerankCap ? 1 : 0);
        Require(!textOnly && text, "Host mode/capabilities differ from the requested full-media mode.");
        var backendStatus = "";
        if (info.TryGetProperty("backend_status", out var statusProp)
            && statusProp.ValueKind != JsonValueKind.Null && statusProp.ValueKind != JsonValueKind.Undefined)
        {
            backendStatus = statusProp.ValueKind == JsonValueKind.String
                ? statusProp.GetString() ?? ""
                : statusProp.GetRawText();
        }
        return new EmbeddingInfo(profile, VectorContract.Dimension, runtime, model, revision, provider,
            Text(info, "validation"), Array.AsReadOnly(new[] { ("text", text), ("image", image), ("audio", audio) }
                .Where(item => item.Item2).Select(item => item.Item1).ToArray()), backendStatus);
    }

    private void CheckIdentity(EmbeddingInfo info)
    {
        if (identity is null) return;
        // BackendStatus is live diagnostic state (epoch, provider qualification progress), not identity:
        // comparing it made a legitimate host restart look like an identity change and failed indexing.
        Require(identity.ProfileId == info.ProfileId && identity.Dimension == info.Dimension && identity.Runtime == info.Runtime
            && identity.Model == info.Model && identity.Revision == info.Revision && identity.RequestedProvider == info.RequestedProvider
            && identity.Validation == info.Validation && identity.Capabilities.SequenceEqual(info.Capabilities),
            "Host embedding identity changed.");
    }

    private bool TryGetCachedInteractiveQuery(string prompt, out float[]? vector)
    {
        if (Volatile.Read(ref disposed) == 0 && session is not null && verifiedIdentity is { } id)
        {
            lock (queryCacheLock)
            {
                if (queryCacheMap.TryGetValue((id.ProfileId, prompt), out var node))
                {
                    queryCacheLru.Remove(node);
                    queryCacheLru.AddFirst(node);
                    vector = (float[])node.Value.Vector.Clone();
                    return true;
                }
            }
        }
        vector = null;
        return false;
    }

    private void CacheInteractiveQuery(string profileId, string prompt, float[] vector)
    {
        var key = (profileId, prompt);
        var copy = (float[])vector.Clone();
        lock (queryCacheLock)
        {
            if (queryCacheMap.TryGetValue(key, out var existing))
            {
                queryCacheLru.Remove(existing);
                existing.Value = (profileId, prompt, copy);
                queryCacheLru.AddFirst(existing);
                return;
            }
            var node = queryCacheLru.AddFirst((profileId, prompt, copy));
            queryCacheMap[key] = node;
            while (queryCacheMap.Count > MaxQueryCacheEntries && queryCacheLru.Last is { } oldest)
            {
                queryCacheMap.Remove((oldest.Value.ProfileId, oldest.Value.Prompt));
                queryCacheLru.RemoveLast();
            }
        }
    }

    internal void ClearQueryEmbeddingCacheForBenchmark() => ClearQueryCache();

    private void ClearQueryCache()
    {
        lock (queryCacheLock)
        {
            queryCacheMap.Clear();
            queryCacheLru.Clear();
        }
    }

    private static IReadOnlyList<EmbeddingResult> ReadBatch(JsonElement root, int count, Session? activeSession = null, int? expectedShmSlot = null)
    {
        if (root.TryGetProperty("error", out _))
        {
            Require(!Flag(root, "ok"), "Contradictory host request error.");
            throw new IOException("Inference host rejected request: " + Text(root, "error"));
        }
        Require(Number(root, "dim") == VectorContract.Dimension && Number(root, "count") == count, "Batch shape mismatch.");
        var errors = Field(root, "errors", JsonValueKind.Array);
        Require(errors.GetArrayLength() == count, "Batch error count mismatch.");
        var byteCount = count * VectorContract.Dimension * sizeof(float);
        byte[] bytes;
        bool rented = false;
        if (expectedShmSlot is int expectedSlot && root.TryGetProperty("shm_slot", out _))
        {
            Require(!root.TryGetProperty("vectors", out _), "Response cannot combine shm_slot and vectors.");
            Require(Number(root, "shm_slot") == expectedSlot, "Shared memory slot mismatch.");
            Require(Number(root, "shm_bytes") == byteCount, "Shared memory byte count mismatch.");
            Require(activeSession is { ShmReady: true }, "Shared memory response without active mapping.");
            bytes = ArrayPool<byte>.Shared.Rent(byteCount);
            rented = true;
            try { activeSession!.ReadShmSlot(expectedSlot, bytes, byteCount); }
            catch { ArrayPool<byte>.Shared.Return(bytes); throw; }
        }
        else
        {
            var encoded = Text(root, "vectors");
            Require(encoded.Length == (byteCount + 2) / 3 * 4 && !encoded.AsSpan().ContainsAnyExcept(Base64NoPadChars), "Invalid base64 vector encoding.");
            try { bytes = Convert.FromBase64String(encoded); }
            catch (FormatException error) { throw new InvalidDataException("Invalid base64 vector encoding.", error); }
            Require(bytes.Length == byteCount, "Vector byte count mismatch.");
        }
        try
        {
            var results = new List<EmbeddingResult>(count);
            foreach (var error in errors.EnumerateArray())
            {
                Require(error.ValueKind == JsonValueKind.Null || (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString())), "Invalid item error.");
                var vector = new float[VectorContract.Dimension];
                int vecByteOffset = results.Count * vector.Length * sizeof(float);
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.Cast<byte, float>(bytes.AsSpan(vecByteOffset, vector.Length * sizeof(float))).CopyTo(vector);
                    for (var column = 0; column < vector.Length; column++)
                        Require(float.IsFinite(vector[column]), "Non-finite vector payload.");
                }
                else
                {
                    for (var column = 0; column < vector.Length; column++)
                    {
                        vector[column] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(vecByteOffset + column * sizeof(float), sizeof(float)));
                        Require(float.IsFinite(vector[column]), "Non-finite vector payload.");
                    }
                }
                if (error.ValueKind == JsonValueKind.Null)
                {
                    VectorContract.Validate(vector);
                    results.Add(new EmbeddingResult(vector));
                }
                else
                {
                    Require(vector.All(value => value == 0), "Failed item must contain only the host's zero placeholder.");
                    results.Add(new EmbeddingResult(null, error.GetString()));
                }
            }
            Require(Flag(root, "ok") == results.All(result => result.Error is null), "Batch status disagrees with item errors.");
            if (root.TryGetProperty("performance_profile_id", out var performance))
                Require(performance.ValueKind == JsonValueKind.Null || (performance.ValueKind == JsonValueKind.String && IsHash(performance.GetString()!)), "Invalid performance profile.");
            return results;
        }
        finally
        {
            if (rented) ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private static bool IsHash(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static JsonElement Field(JsonElement root, string name, JsonValueKind kind)
    {
        Require(root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out _), $"Missing host field: {name}.");
        var value = root.GetProperty(name);
        Require(value.ValueKind == kind, $"Invalid host field: {name}.");
        return value;
    }
    private static string Text(JsonElement root, string name)
    {
        var text = Field(root, name, JsonValueKind.String).GetString()!;
        Require(!string.IsNullOrWhiteSpace(text), $"Empty host field: {name}.");
        return text;
    }
    private static long Number(JsonElement root, string name)
    {
        var value = Field(root, name, JsonValueKind.Number);
        Require(value.TryGetInt64(out var number), $"Invalid host integer: {name}.");
        return number;
    }
    private static bool Flag(JsonElement root, string name)
    {
        Require(root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False, $"Invalid host flag: {name}.");
        return value.GetBoolean();
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private void Reset(Session? expected = null)
    {
        var old = expected is null
            ? Interlocked.Exchange(ref session, null)
            : Interlocked.CompareExchange(ref session, null, expected);
        if (old is null || (expected is not null && !ReferenceEquals(old, expected)))
            return;
        verifiedIdentity = null;
        Volatile.Write(ref supportsNpuQuiet, 0);
        Volatile.Write(ref supportsRerank, 0);
        Volatile.Write(ref rerankerWarm, 0);
        ClearQueryCache();
        old.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { await disposedCompletion.Task; return; }
        try { idleWatchdogTimer.Dispose(); } catch { }
        lifetime.Cancel();
        bool rerankLocked = false;
        await gate.WaitAsync();
        await interactiveGate.WaitAsync();
        try
        {
            rerankLocked = await rerankGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (session is not null)
            {
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    var id = Interlocked.Increment(ref nextId);
                    using var reply = await ExchangeAsync(new { id, op = "quit" }, id, quit.Token);
                    Require(Flag(reply.RootElement, "ok"), "Host rejected quit.");
                    await session.Process.WaitForExitAsync(quit.Token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or InvalidDataException or InvalidOperationException or TimeoutException)
                {
                    // Shutdown is best effort only; Reset still closes the job and kills the entire tree.
                }
            }
        }
        finally
        {
            Reset();
            if (rerankLocked) rerankGate.Release();
            interactiveGate.Release();
            gate.Release();
            disposedCompletion.TrySetResult();
        }
    }

    private sealed class Session : IDisposable
    {
        internal Process Process { get; }
        internal Stream Input => Process.StandardInput.BaseStream;
        internal bool ShmReady => shmView is not null;
        internal bool DualLaneReady => Volatile.Read(ref dualLaneEnabled);
        private readonly Stream output;
        private readonly byte[] chunk = new byte[8192];
        private int position, available;
        private readonly Task stderr;
        private readonly WindowsChildJob? job;
        private readonly EventHandler onExit;
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonDocument>> inflight = new();
        private readonly CancellationTokenSource readCts = new();
        private readonly object shmSync = new();
        private MemoryMappedFile? shmFile;
        private MemoryMappedViewAccessor? shmView;
        private bool dualLaneEnabled;
        private readonly object stderrTailLock = new();
        private readonly byte[] stderrTailBuf = new byte[16 * 1024];
        private int stderrTailPos;
        private int stderrTailCount;
        private Exception? readLoopFault;
        private int disposed;
        private Task? readLoop;

        internal string RecentStderrTail
        {
            get
            {
                lock (stderrTailLock)
                {
                    if (stderrTailCount == 0) return string.Empty;
                    var ordered = new byte[stderrTailCount];
                    int start = (stderrTailPos - stderrTailCount + stderrTailBuf.Length) % stderrTailBuf.Length;
                    int firstLen = Math.Min(stderrTailCount, stderrTailBuf.Length - start);
                    Buffer.BlockCopy(stderrTailBuf, start, ordered, 0, firstLen);
                    if (firstLen < stderrTailCount)
                        Buffer.BlockCopy(stderrTailBuf, 0, ordered, firstLen, stderrTailCount - firstLen);
                    return Encoding.UTF8.GetString(ordered).Trim();
                }
            }
        }

        private Session(Process process, string accelerator)
        {
            Process = process;
            output = process.StandardOutput.BaseStream;
            var lowEnv = Environment.GetEnvironmentVariable("WINSIGHT_INFERENCE_LOW_PRIORITY");
            bool defaultLowPriority = string.Equals(accelerator, "cpu", StringComparison.OrdinalIgnoreCase);
            var lowPriority = lowEnv is not null
                ? !string.Equals(lowEnv, "0", StringComparison.Ordinal)
                    && !string.Equals(lowEnv, "false", StringComparison.OrdinalIgnoreCase)
                : defaultLowPriority;
            if (OperatingSystem.IsWindows()) job = WindowsChildJob.Attach(process, lowPriority: lowPriority);
            stderr = DrainAsync(process.StandardError.BaseStream);
            onExit = (_, _) => Kill();
            AppDomain.CurrentDomain.ProcessExit += onExit;
        }

        internal static Session Start(ProcessStartInfo start, string accelerator = "auto")
        {
            var process = new Process { StartInfo = start };
            try
            {
                if (!process.Start()) throw new IOException("Inference host did not start.");
                return new Session(process, accelerator);
            }
            catch (Exception ex)
            {
                try { if (!process.HasExited) process.Kill(true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                process.Dispose();
                if (ex is IOException) throw;
                throw new IOException($"Failed to start inference process '{start.FileName}': {ex.Message}", ex);
            }
        }

        internal void AttachShm(MemoryMappedFile mmf, MemoryMappedViewAccessor view)
        {
            lock (shmSync)
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    view.Dispose();
                    mmf.Dispose();
                    throw new ObjectDisposedException(nameof(Session));
                }
                shmFile = mmf;
                shmView = view;
            }
        }

        internal void ReadShmSlot(int slot, byte[] destination, int byteCount)
        {
            lock (shmSync)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                var view = shmView ?? throw new InvalidOperationException("Shared memory view is not active.");
                view.ReadArray((long)slot * ShmSlotBytes, destination, 0, byteCount);
            }
        }

        internal void EnableDualLane()
        {
            if (Volatile.Read(ref dualLaneEnabled)) return;
            Volatile.Write(ref dualLaneEnabled, true);
            readLoop = Task.Run(ReadLoopAsync);
        }

        private static Task WriteJsonLineAsync(Stream input, byte[] request)
        {
            byte[] lineBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(request.Length + 1);
            Buffer.BlockCopy(request, 0, lineBuf, 0, request.Length);
            lineBuf[request.Length] = (byte)'\n';
            return WriteAndReturnAsync(input, lineBuf, request.Length + 1);

            static async Task WriteAndReturnAsync(Stream dst, byte[] buf, int count)
            {
                try
                {
                    await dst.WriteAsync(buf.AsMemory(0, count), CancellationToken.None).ConfigureAwait(false);
                    await dst.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buf);
                }
            }
        }

        internal async Task<JsonDocument> SendMultiplexedAsync(byte[] request, long id, TimeSpan timeout, CancellationToken token)
        {
            Require(request.Length <= MaxLineBytes, "Request exceeds 1 MiB.");
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Volatile.Read(ref readLoopFault) is { } loopFault)
                throw new IOException("Inference host read loop terminated.", loopFault);
            var tcs = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!inflight.TryAdd(id, tcs))
                throw new InvalidOperationException("Duplicate inflight inference request id.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, readCts.Token);
            deadline.CancelAfter(timeout);
            var writeAcquired = false;
            try
            {
                await writeGate.WaitAsync(deadline.Token).ConfigureAwait(false);
                writeAcquired = true;
                await WriteJsonLineAsync(Input, request).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !readCts.IsCancellationRequested)
            {
                if (inflight.TryRemove(id, out _)) tcs.TrySetCanceled();
                if (tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Dispose();
                throw new TimeoutException("Inference request timed out.");
            }
            catch (Exception ex)
            {
                if (inflight.TryRemove(id, out _)) tcs.TrySetException(ex);
                if (tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Dispose();
                throw;
            }
            finally
            {
                if (writeAcquired) writeGate.Release();
            }

            JsonDocument? reply = null;
            try
            {
                reply = await tcs.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                _ = Flag(reply.RootElement, "ok");
                var ownedReply = reply;
                reply = null;
                return ownedReply;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !readCts.IsCancellationRequested)
            {
                reply?.Dispose();
                if (inflight.TryRemove(id, out var removed)) removed.TrySetCanceled();
                if (tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Dispose();
                throw new TimeoutException("Inference request timed out.");
            }
            catch
            {
                reply?.Dispose();
                if (inflight.TryRemove(id, out var removed)) removed.TrySetCanceled();
                if (tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Dispose();
                throw;
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!readCts.IsCancellationRequested)
                {
                    var doc = await ReadDirectAsync(readCts.Token).ConfigureAwait(false);
                    long replyId;
                    try
                    {
                        replyId = Number(doc.RootElement, "id");
                    }
                    catch (Exception ex)
                    {
                        doc.Dispose();
                        Volatile.Write(ref readLoopFault, ex);
                        return;
                    }
                    if (inflight.TryRemove(replyId, out var tcs))
                    {
                        if (!tcs.TrySetResult(doc)) doc.Dispose();
                    }
                    else
                    {
                        doc.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Volatile.Write(ref readLoopFault, ex);
            }
            finally
            {
                Volatile.Write(ref dualLaneEnabled, false);
                var tail = RecentStderrTail;
                var faultMsg = string.IsNullOrEmpty(tail)
                    ? "Inference host dual-lane read loop exited."
                    : $"Inference host dual-lane read loop exited. stderr: {tail}";
                var fault = Volatile.Read(ref readLoopFault) ?? new EndOfStreamException(faultMsg);
                Volatile.Write(ref readLoopFault, fault);
                try { readCts.Cancel(); } catch (ObjectDisposedException) { }
                FailAllInflight(fault);
            }
        }

        private void FailAllInflight(Exception ex)
        {
            foreach (var kv in inflight)
            {
                if (inflight.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(ex);
            }
        }

        internal void SetInteractiveBoost(bool boost)
        {
            if (OperatingSystem.IsWindows()) job?.SetInteractiveBoost(boost);
        }

        internal async Task<JsonDocument> ReadDirectAsync(CancellationToken token)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (position == available)
                {
                    available = await output.ReadAsync(chunk, token).AsTask().WaitAsync(token);
                    position = 0;
                    if (available == 0) throw new EndOfStreamException("Inference host stdout ended before a complete JSONL reply.");
                }
                var span = chunk.AsSpan(position, available - position);
                int nl = span.IndexOf((byte)10);
                int copyCount = nl >= 0 ? nl : span.Length;
                Require(line.Length + copyCount <= MaxLineBytes, "Inference reply exceeds 1 MiB.");
                if (copyCount > 0) line.Write(chunk, position, copyCount);
                if (nl >= 0)
                {
                    position += nl + 1;
                    break;
                }
                position = available;
            }
            JsonDocument? document = null;
            try
            {
                var buffer = line.GetBuffer();
                var length = (int)line.Length;
                // Single-pass strict JSON parsing (eliminates triple-pass UTF-8 pre-scan + recursive HashSet<string> duplicate check).
                document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 16 });
                Require(document.RootElement.ValueKind == JsonValueKind.Object, "Inference reply must be an object.");
                return document;
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException)
            {
                document?.Dispose();
                throw new InvalidDataException("Invalid inference JSONL/UTF8.", error);
            }
            catch { document?.Dispose(); throw; }
        }

        private static void CheckDuplicates(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    Require(fields.Add(property.Name), "Duplicate inference JSON field.");
                    CheckDuplicates(property.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) CheckDuplicates(item);
        }

        private async Task DrainAsync(Stream stream)
        {
            var buffer = new byte[4096];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer)) != 0)
                {
                    lock (stderrTailLock)
                    {
                        for (int i = 0; i < read; i++)
                        {
                            stderrTailBuf[stderrTailPos] = buffer[i];
                            stderrTailPos = (stderrTailPos + 1) % stderrTailBuf.Length;
                            if (stderrTailCount < stderrTailBuf.Length) stderrTailCount++;
                        }
                    }
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        }

        private void Kill()
        {
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception) { }
            if (OperatingSystem.IsWindows()) job?.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Volatile.Write(ref dualLaneEnabled, false);
            AppDomain.CurrentDomain.ProcessExit -= onExit;
            try { readCts.Cancel(); } catch (ObjectDisposedException) { }
            Kill();
            FailAllInflight(new EndOfStreamException("Inference host session disposed."));
            try { Process.WaitForExit(1000); }
            catch (InvalidOperationException) { }
            if (readLoop is not null)
            {
                try { readLoop.Wait(TimeSpan.FromMilliseconds(200)); } catch { }
            }
            lock (shmSync)
            {
                try { shmView?.Dispose(); } catch { }
                try { shmFile?.Dispose(); } catch { }
                shmView = null;
                shmFile = null;
            }
            Process.StandardInput.Dispose();
            Process.StandardOutput.Dispose();
            Process.StandardError.Dispose();
            // The bounded drain owns no writes and terminates on pipe close; observe any unexpected fault.
            _ = stderr.Exception;
            Process.Dispose();
            try { readCts.Dispose(); } catch { }
            try { writeGate.Dispose(); } catch { }
        }
    }
}

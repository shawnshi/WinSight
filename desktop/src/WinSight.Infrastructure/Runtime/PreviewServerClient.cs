using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using WinSight.Infrastructure.Inference;
using WinSight.Infrastructure.Media;

namespace WinSight.Infrastructure.Runtime;

internal sealed class PreviewServerClient : IAsyncDisposable
{
    private sealed class WorkerSession(Process process, StreamWriter stdin, StreamReader stdout)
    {
        private int closing;
        private int tornDown;

        internal Process Process { get; } = process;
        internal StreamWriter Stdin { get; } = stdin;
        internal StreamReader Stdout { get; } = stdout;
        internal SemaphoreSlim WriteGate { get; } = new(1, 1);
        internal ConcurrentDictionary<long, TaskCompletionSource<string>> Pending { get; } = new();
        internal Task ReadLoop { get; set; } = Task.CompletedTask;

        internal bool IsClosing => Volatile.Read(ref closing) != 0;
        internal bool MarkClosing() => Interlocked.Exchange(ref closing, 1) == 0;
        internal bool TryBeginTeardown() => Interlocked.Exchange(ref tornDown, 1) == 0;
    }

    private readonly string hostPath;
    private readonly string workspacePath;
    private readonly TimeSpan startupTimeout;
    private readonly string[]? extraStartupArgs;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object disposeLock = new();
    private readonly TimeSpan idleTimeout;
    private readonly Timer idleTimer;
    private WorkerSession? activeSession;
    private Task? disposeTask;
    private SafeFileHandle? jobHandle;
    private long nextId;
    private long lastActivityTicks = Environment.TickCount64;
    private int disposed;

    internal PreviewServerClient(string hostExecutable, string workspaceRoot)
        : this(hostExecutable, workspaceRoot, TimeSpan.FromSeconds(15))
    {
    }

    internal PreviewServerClient(string hostExecutable, string workspaceRoot, TimeSpan startupTimeout, string[]? extraStartupArgs = null, TimeSpan? idleTimeoutOverride = null)
    {
        hostPath = MediaTaskFiles.LocalPath(hostExecutable);
        workspacePath = MediaTaskFiles.LocalPath(workspaceRoot);
        this.startupTimeout = startupTimeout;
        this.extraStartupArgs = extraStartupArgs;
        idleTimeout = idleTimeoutOverride is { } ov && ov > TimeSpan.Zero ? ov : TimeSpan.FromSeconds(90);
        var timerInterval = idleTimeout < TimeSpan.FromSeconds(30)
            ? TimeSpan.FromMilliseconds(Math.Max(40, (long)idleTimeout.TotalMilliseconds / 2))
            : TimeSpan.FromSeconds(30);
        idleTimer = new Timer(OnIdleTimerTick, null, timerInterval, timerInterval);
    }

    internal async Task PrewarmAsync(CancellationToken token)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        _ = await EnsureStartedAsync(token).ConfigureAwait(false);
    }

    internal async Task<NativePdfPageLease> RenderPdfPageAsync(NativePdfPageRequest request, CancellationToken token, bool isPrefetch = false)
    {
        request.Validate();
        request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
        return await RunRenderAsync(
            MediaTaskFiles.CreatePdfPage(hostPath, workspacePath, request),
            "render-pdf-page",
            TimeSpan.FromSeconds(30),
            (payload, files) => NativePdfPageLease.Parse(payload, request, files, token),
            token,
            isPrefetch).ConfigureAwait(false);
    }

    internal async Task<NativeWordPageLease> RenderWordPageAsync(NativeWordPageRequest request, CancellationToken token, bool isPrefetch = false)
    {
        request.Validate();
        request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
        return await RunRenderAsync(
            MediaTaskFiles.CreateWordPage(hostPath, workspacePath, request),
            "render-word-page",
            TimeSpan.FromSeconds(45),
            (payload, files) => NativeWordPageLease.Parse(payload, request, files, token),
            token,
            isPrefetch).ConfigureAwait(false);
    }

    internal async Task<NativeExcelPageLease> RenderExcelPageAsync(NativeExcelPageRequest request, CancellationToken token, bool isPrefetch = false)
    {
        request.Validate();
        request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
        return await RunRenderAsync(
            MediaTaskFiles.CreateExcelPage(hostPath, workspacePath, request),
            "render-excel-page",
            TimeSpan.FromSeconds(45),
            (payload, files) => NativeExcelPageLease.Parse(payload, request, files, token),
            token,
            isPrefetch).ConfigureAwait(false);
    }

    internal async Task<NativePresentationLease> RenderPresentationPageAsync(NativePresentationPageRequest request, CancellationToken token, bool isPrefetch = false)
    {
        request.Validate();
        request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
        return await RunRenderAsync(
            MediaTaskFiles.CreatePresentationPage(hostPath, workspacePath, request),
            "render-presentation-page",
            TimeSpan.FromSeconds(45),
            (payload, files) => NativePresentationLease.ParsePage(payload, request, files, token),
            token,
            isPrefetch).ConfigureAwait(false);
    }

    internal async Task<NativeRasterPreviewLease> RenderRasterPreviewAsync(NativeRasterPreviewRequest request, CancellationToken token, bool isPrefetch = false)
    {
        request.Validate();
        request = request with { SourcePath = MediaTaskFiles.LocalPath(request.SourcePath) };
        return await RunRenderAsync(
            MediaTaskFiles.CreateRasterPreview(hostPath, workspacePath, request),
            "render-raster-preview",
            TimeSpan.FromSeconds(20),
            (payload, files) => NativeRasterPreviewLease.Parse(payload, request, files, token),
            token,
            isPrefetch).ConfigureAwait(false);
    }

    internal Task<string> InvokeForTestAsync(string op, string requestPath, TimeSpan timeout, CancellationToken token = default) =>
        InvokeAsync(op, requestPath, timeout, _ => { }, token);

    private async Task<TLease> RunRenderAsync<TLease>(
        MediaTaskFiles files,
        string op,
        TimeSpan timeout,
        Func<string, MediaTaskFiles, TLease> parse,
        CancellationToken token,
        bool isPrefetch = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            Task? remoteInflight = null;
            try
            {
                var payload = await InvokeAsync(op, files.RequestPath, timeout, task => remoteInflight = task, token, isPrefetch).ConfigureAwait(false);
                return parse(payload, files);
            }
            catch (IOException) when (attempt == 0 && !token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
            {
                try
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
                catch
                {
                    CleanupOnFailure(files, remoteInflight, token.IsCancellationRequested);
                    throw;
                }
                continue;
            }
            catch
            {
                CleanupOnFailure(files, remoteInflight, token.IsCancellationRequested);
                throw;
            }
        }
    }

    private async Task<string> InvokeAsync(string op, string requestPath, TimeSpan timeout, Action<Task> onRemoteStarted, CancellationToken token, bool isPrefetch = false)
    {
        Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
        var session = await EnsureStartedAsync(token).ConfigureAwait(false);
        var id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Pending[id] = tcs;

        bool remoteDispatched = false;
        bool callerCancelledWhileInflight = false;
        try
        {
            var line = isPrefetch
                ? JsonSerializer.Serialize(new { id, op, requestPath, prefetch = true })
                : JsonSerializer.Serialize(new { id, op, requestPath });
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);

            bool writePoisoned = false;
            await session.WriteGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                if (session.IsClosing)
                    throw new IOException("Preview worker is not running.");
                try
                {
                    await WriteLineAndFlushAsync(session.Stdin, line, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    writePoisoned = true;
                    session.MarkClosing();
                    throw;
                }
                remoteDispatched = true;
                onRemoteStarted(tcs.Task);
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref disposed) == 0)
            {
                throw new IOException("Preview worker is not running.");
            }
            finally
            {
                session.WriteGate.Release();
                if (writePoisoned)
                    _ = Task.Run(() => ResetAfterTimeoutAsync(session));
            }

            // Distinguish worker timeout (reset wedged worker) from caller cancellation (keep warm worker alive).
            return await tcs.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && remoteDispatched)
        {
            // Keep session.Pending[id] registered so ReadStdoutLoopAsync settles tcs.Task only after the remote worker completes.
            callerCancelledWhileInflight = true;
            _ = SendCancelBestEffortAsync(session, id);
            throw;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            await ResetAfterTimeoutAsync(session).ConfigureAwait(false);
            throw new TimeoutException($"Preview worker operation '{op}' timed out after {timeout.TotalSeconds:F0}s.");
        }
        finally
        {
            Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
            if (!callerCancelledWhileInflight)
                session.Pending.TryRemove(id, out _);
        }
    }

    private static async Task SendCancelBestEffortAsync(WorkerSession session, long targetId)
    {
        try
        {
            if (session.IsClosing) return;
            var line = JsonSerializer.Serialize(new { op = "cancel", targetId });
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            if (!await session.WriteGate.WaitAsync(TimeSpan.FromMilliseconds(200), cts.Token).ConfigureAwait(false))
                return;
            try
            {
                if (session.IsClosing) return;
                await WriteLineAndFlushAsync(session.Stdin, line, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                session.WriteGate.Release();
            }
        }
        catch
        {
        }
    }

    private void OnIdleTimerTick(object? state)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var current = Volatile.Read(ref activeSession);
        if (current is null || current.IsClosing || !current.Pending.IsEmpty) return;
        if (Environment.TickCount64 - Interlocked.Read(ref lastActivityTicks) < (long)idleTimeout.TotalMilliseconds) return;
        _ = RetireIfIdleAsync();
    }

    internal async Task RetireIfIdleAsync()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var current = Volatile.Read(ref activeSession);
        if (current is null || current.IsClosing || !current.Pending.IsEmpty) return;
        if (!lifecycleGate.Wait(0)) return;
        try
        {
            if (Volatile.Read(ref disposed) != 0) return;
            current = Volatile.Read(ref activeSession);
            if (current is null || current.IsClosing || !current.Pending.IsEmpty) return;
            await TeardownSessionAsync(current, "Preview worker idle timeout.").ConfigureAwait(false);
        }
        catch { }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task ResetAfterTimeoutAsync(WorkerSession timedOutSession)
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(Volatile.Read(ref activeSession), timedOutSession))
                await TeardownSessionAsync(timedOutSession, "Preview worker reset.").ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private static void CleanupOnFailure(MediaTaskFiles files, Task? inflight, bool callerCancelled)
    {
        if (callerCancelled && inflight is not null && !inflight.IsCompleted)
        {
            _ = inflight.ContinueWith(t => { _ = t.Exception; TryCleanup(files); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return;
        }
        TryCleanup(files);
    }

    private async Task<WorkerSession> EnsureStartedAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var existing = Volatile.Read(ref activeSession);
        if (existing is not null && !existing.IsClosing) return existing;

        await lifecycleGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            existing = Volatile.Read(ref activeSession);
            if (existing is not null && !existing.IsClosing && !HasExitedSafe(existing.Process))
                return existing;
            if (existing is not null)
                await TeardownSessionAsync(existing, "Preview worker reset.").ConfigureAwait(false);

            var psi = new ProcessStartInfo(hostPath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(hostPath)!
            };
            psi.ArgumentList.Add("--preview-stdio");
            if (extraStartupArgs is not null)
            {
                foreach (var arg in extraStartupArgs)
                    psi.ArgumentList.Add(arg);
            }

            var proc = Process.Start(psi) ?? throw new IOException("Failed to start WinSight preview host.");
            StreamReader? reader = null;
            StreamWriter? writer = null;
            Task<string?>? readTask = null;
            try
            {
                AssignKillOnCloseJob(proc);
                proc.ErrorDataReceived += (_, _) => { };
                proc.BeginErrorReadLine();
                reader = proc.StandardOutput;
                writer = proc.StandardInput;

                using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
                startupCts.CancelAfter(startupTimeout);
                readTask = reader.ReadLineAsync(startupCts.Token).AsTask();
                string? readyLine;
                try
                {
                    readyLine = await readTask.WaitAsync(startupCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    _ = readTask.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }
                if (readyLine is null) throw new IOException("Preview worker exited before ready handshake.");

                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
                var session = new WorkerSession(proc, writer, reader);
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) => session.MarkClosing();
                if (HasExitedSafe(proc))
                    throw new IOException("Preview worker exited during startup.");

                session.ReadLoop = Task.Run(() => ReadStdoutLoopAsync(session));
                Volatile.Write(ref activeSession, session);
                return session;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref disposed) != 0 && !token.IsCancellationRequested)
            {
                await CleanupUnpublishedProcessAsync(proc, writer, reader, readTask).ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(PreviewServerClient));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                await CleanupUnpublishedProcessAsync(proc, writer, reader, readTask).ConfigureAwait(false);
                throw new TimeoutException($"Preview worker startup timed out after {startupTimeout.TotalSeconds:F1}s.");
            }
            catch
            {
                await CleanupUnpublishedProcessAsync(proc, writer, reader, readTask).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private static async Task ReadStdoutLoopAsync(WorkerSession session)
    {
        try
        {
            string? line;
            while ((line = await session.Stdout.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var id)) continue;
                    if (!session.Pending.TryRemove(id, out var tcs)) continue;
                    if (root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True)
                    {
                        if (root.TryGetProperty("payload", out var payloadProp) && payloadProp.ValueKind == JsonValueKind.String)
                            tcs.TrySetResult(payloadProp.GetString()!);
                        else
                            tcs.TrySetException(new IOException("Preview worker returned malformed payload."));
                    }
                    else
                    {
                        var err = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                            ? errProp.GetString()
                            : "Preview worker error";
                        tcs.TrySetException(new IOException(err ?? "Preview worker error"));
                    }
                }
                catch (JsonException ex)
                {
                    session.MarkClosing();
                    FailPending(session, $"Preview worker sent non-JSON output: {ex.Message}");
                    break;
                }
            }
        }
        catch { }
        finally
        {
            session.MarkClosing();
            FailPending(session, "Preview worker exited unexpectedly.");
        }
    }

    private void AssignKillOnCloseJob(Process proc)
    {
        jobHandle ??= WindowsChildJob.TryCreateKillOnCloseJob();
        WindowsChildJob.TryAssign(jobHandle, proc);
    }

    private async Task TeardownSessionAsync(WorkerSession session, string reason)
    {
        Interlocked.CompareExchange(ref activeSession, null, session);
        session.MarkClosing();
        FailPending(session, reason);
        if (!session.TryBeginTeardown()) return;

        // Send graceful quit first so PreviewServer shuts down owned Office apps and deletes %TEMP%\ws-office-warm-<pid>.
        if (!HasExitedSafe(session.Process))
        {
            try
            {
                using var quitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                if (await session.WriteGate.WaitAsync(TimeSpan.FromMilliseconds(200), quitCts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await WriteLineAndFlushAsync(session.Stdin, "{\"id\":0,\"op\":\"quit\"}", quitCts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        session.WriteGate.Release();
                    }
                }
            }
            catch { }
            try
            {
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await session.Process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        try
        {
            if (!HasExitedSafe(session.Process))
                session.Process.Kill(entireProcessTree: true);
        }
        catch { }
        try
        {
            using var exitCts = new CancellationTokenSource(3000);
            await session.Process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
        }
        catch { }
        try { await session.ReadLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }

        bool writeGateAcquired = false;
        try
        {
            writeGateAcquired = await session.WriteGate.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            try { session.Stdin.Dispose(); } catch { }
        }
        catch
        {
            try { session.Stdin.Dispose(); } catch { }
        }
        finally
        {
            if (writeGateAcquired)
                session.WriteGate.Release();
        }

        try { session.Stdout.Dispose(); } catch { }
        try { session.Process.Dispose(); } catch { }
        FailPending(session, reason);
    }

    private static void FailPending(WorkerSession session, string message)
    {
        foreach (var kv in session.Pending)
        {
            if (session.Pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(new IOException(message));
        }
    }

    private static bool HasExitedSafe(Process proc)
    {
        try { return proc.HasExited; }
        catch { return true; }
    }

    private static async Task WriteLineAndFlushAsync(StreamWriter stdin, string line, CancellationToken token)
    {
        var writeTask = WriteCoreAsync(stdin, line, token);
        try
        {
            await writeTask.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            _ = writeTask.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task WriteCoreAsync(StreamWriter stdin, string line, CancellationToken token)
    {
        await stdin.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
        await stdin.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task CleanupUnpublishedProcessAsync(Process proc, StreamWriter? writer, StreamReader? reader, Task? readTask)
    {
        try { if (!HasExitedSafe(proc)) proc.Kill(entireProcessTree: true); } catch { }
        try
        {
            using var exitCts = new CancellationTokenSource(1000);
            await proc.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
        }
        catch { }
        if (readTask is not null)
        {
            try { await readTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        try { writer?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        try { proc.Dispose(); } catch { }
    }

    private static void TryCleanup(MediaTaskFiles files)
    {
        try { files.Cleanup(releaseSharedPinsOnFailure: true); }
        catch (Exception ex) { WinSight.Core.Diagnostics.AppLog.Warn("Preview task cleanup failed", ex); }
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        lock (disposeLock)
        {
            task = disposeTask ??= DisposeCoreAsync();
        }
        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref disposed, 1);
        try { idleTimer.Dispose(); } catch { }
        try { disposeCts.Cancel(); } catch { }
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var session = Interlocked.Exchange(ref activeSession, null);
            if (session is not null)
            {
                if (session.MarkClosing())
                {
                    FailPending(session, "Preview worker disposed.");
                    try
                    {
                        if (!HasExitedSafe(session.Process))
                        {
                            if (await session.WriteGate.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false))
                            {
                                try
                                {
                                    using var writeCts = new CancellationTokenSource(500);
                                    await WriteLineAndFlushAsync(session.Stdin, "{\"id\":0,\"op\":\"quit\"}", writeCts.Token).ConfigureAwait(false);
                                }
                                finally { session.WriteGate.Release(); }
                            }
                            using var exitCts = new CancellationTokenSource(2500);
                            await session.Process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch { }
                }
                await TeardownSessionAsync(session, "Preview worker disposed.").ConfigureAwait(false);
            }
            if (jobHandle is not null)
            {
                jobHandle.Dispose();
                jobHandle = null;
            }
            try { disposeCts.Dispose(); } catch { }
        }
        finally
        {
            lifecycleGate.Release();
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinSight.Infrastructure.Media;

internal static class MediaLauncher
{
    internal static (SafeFileHandle Job, SafeFileHandle Process, SafeFileHandle? StdinWrite, SafeFileHandle StdoutRead, SafeFileHandle StderrRead) SpawnSuspended(
        string executable, string commandLine, string directory, TimeSpan terminationTimeout,
        uint extraJobFlags, ulong? jobMemoryBytes, bool atomicNavigation, bool keepStdin)
    {
        SafeFileHandle? job = null, process = null, thread = null, outputRead = null, outputWrite = null,
            errorRead = null, errorWrite = null, inputRead = null, inputWrite = null;
        IntPtr attributes = IntPtr.Zero, handles = IntPtr.Zero, jobList = IntPtr.Zero;
        int attributeCount = atomicNavigation ? 2 : 1;
        var initialized = false;
        var assigned = false;
        try
        {
            job = CreateJobObjectW(IntPtr.Zero, null);
            Check(!job.IsInvalid, "Create media job");
            var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = 0x2000u | extraJobFlags } };
            if (jobMemoryBytes.HasValue)
            {
                limits.Basic.LimitFlags |= 0x0200u;
                limits.JobMemory = checked((nuint)jobMemoryBytes.Value);
            }
            Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()), "Set kill-on-close");
            Pipe(out outputRead, out outputWrite);
            Pipe(out errorRead, out errorWrite);
            Pipe(out inputRead, out inputWrite);
            Check(SetHandleInformation(outputRead, 1, 0), "Protect stdout reader");
            Check(SetHandleInformation(errorRead, 1, 0), "Protect stderr reader");
            Check(SetHandleInformation(inputWrite, 1, 0), "Protect stdin writer");
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref size);
            if (size == 0) throw Error("Size inherited handle list");
            attributes = Marshal.AllocHGlobal(checked((nint)size));
            Check(InitializeProcThreadAttributeList(attributes, attributeCount, 0, ref size), "Initialize inherited handle list");
            initialized = true;
            handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, 0, inputRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, outputWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, errorWrite.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(attributes, 0, (nuint)0x20002, handles,
                (nuint)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero), "Set exact inherited handle list");
            if (atomicNavigation)
            {
                jobList = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(attributes, 0, (nuint)0x2000D, jobList, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero), "Atomic Office job-list attribute");
            }
            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = 0x100,
                    Input = inputRead.DangerousGetHandle(),
                    Output = outputWrite.DangerousGetHandle(),
                    Error = errorWrite.DangerousGetHandle()
                },
                Attributes = attributes
            };
            var command = new StringBuilder(commandLine);
            Check(CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, true,
                0x00000004 | 0x00080000 | 0x08000000 | (atomicNavigation ? 0x01000000u : 0u), IntPtr.Zero, directory, ref startup, out var info),
                "Create suspended media worker");
            process = new SafeFileHandle(info.Process, true);
            thread = new SafeFileHandle(info.Thread, true);
            if (!atomicNavigation) Check(AssignProcessToJobObject(job, process), "Assign suspended media worker");
            assigned = true;
            Check(ResumeThread(thread) != uint.MaxValue, "Resume controlled media worker");
            var resJob = job;
            var resProcess = process;
            var resStdin = keepStdin ? inputWrite : null;
            var resStdout = outputRead;
            var resStderr = errorRead;
            job = process = outputRead = errorRead = null;
            if (keepStdin) inputWrite = null;
            return (resJob, resProcess, resStdin, resStdout, resStderr);
        }
        catch (Exception startError)
        {
            if (process is not null && !process.IsInvalid)
            {
                try
                {
                    Check(assigned ? TerminateJobObject(job!, 1) : TerminateProcess(process, 1), "Stop failed media launch");
                    var clock = Stopwatch.StartNew();
                    while (WaitForSingleObject(process, 0) != 0 || (assigned && ActiveProcesses(job!) != 0))
                    {
                        if (clock.Elapsed >= terminationTimeout) throw new IOException("Failed media launch did not settle.");
                        Thread.Sleep(10);
                    }
                }
                catch (Exception settlementError)
                {
                    MediaRetention.Keep(job, process);
                    job = process = null;
                    throw new MediaTerminationException("Suspended worker could not be confirmed stopped.",
                        new AggregateException(startError, settlementError));
                }
            }
            throw;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
            if (jobList != IntPtr.Zero) Marshal.FreeHGlobal(jobList);
            thread?.Dispose(); inputRead?.Dispose(); inputWrite?.Dispose();
            outputWrite?.Dispose(); errorWrite?.Dispose(); outputRead?.Dispose(); errorRead?.Dispose();
            process?.Dispose(); job?.Dispose();
        }
    }

    internal static bool MainExited(SafeFileHandle process)
    {
        var wait = WaitForSingleObject(process, 0);
        if (wait == 0) return true;
        if (wait == 258) return false;
        throw Error("Poll media process handle");
    }

    internal static uint ActiveProcesses(SafeFileHandle job)
    {
        Check(QueryInformationJobObject(job, 1, out var info, (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero),
            "Query media job active processes");
        return info.ActiveProcesses;
    }

    internal static async Task TerminateAndConfirmAsync(SafeFileHandle job, SafeFileHandle process, TimeSpan timeout, bool forceUnconfirmedTerminationForTesting)
    {
        Check(TerminateJobObject(job, 1), "Terminate media job");
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (MainExited(process) && ActiveProcesses(job) == 0)
            {
                if (forceUnconfirmedTerminationForTesting)
                    throw new MediaTerminationException("Injected unconfirmed media termination for testing after OS-confirmed exit.",
                        new IOException("Instance-local confirmation failure injection; task protections must remain retained."));
                return;
            }
            if (clock.Elapsed >= timeout) throw new IOException("Media job still has live processes after termination deadline.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    internal static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    internal static IOException Error(string operation) => new(operation, new Win32Exception(Marshal.GetLastWin32Error()));
    internal static void Check(bool success, string operation) { if (!success) throw Error(operation); }

    private static void Pipe(out SafeFileHandle read, out SafeFileHandle write)
    {
        var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        Check(CreatePipe(out read, out write, ref security, 0), "Create media stdio pipe");
    }

    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { internal int Size; internal IntPtr Descriptor; internal int Inherit; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo
    {
        internal int Size; internal IntPtr Reserved, Desktop, Title;
        internal uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal ushort ShowWindow, Reserved2Size; internal IntPtr Reserved2, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { internal StartupInfo Startup; internal IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        internal long ProcessTime, JobTime; internal uint LimitFlags;
        internal nuint MinWorkingSet, MaxWorkingSet; internal uint ActiveProcessLimit;
        internal nuint Affinity; internal uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    {
        internal BasicLimits Basic; internal IoCounters Io;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Accounting
    {
        internal long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        internal uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, uint size, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool member);
    [DllImport("kernel32.dll")] internal static extern uint GetProcessId(SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes security, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr attributes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation info);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool PeekNamedPipe(SafeFileHandle pipe, IntPtr buffer, uint size, IntPtr read, out uint available, IntPtr left);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ReadFile(SafeFileHandle file, byte[] buffer, uint count, out uint read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool WriteFile(SafeFileHandle file, IntPtr buffer, uint count, out uint written, IntPtr overlapped);
}

/// <summary>Owns a suspended-born worker, its non-inheritable job and only its stdio pipes.</summary>
internal sealed class WindowsNativeMediaProcess : IDisposable
{
    private readonly SafeFileHandle job;
    private readonly SafeFileHandle process;
    private readonly SafeFileHandle stdout;
    private readonly SafeFileHandle stderr;
    private readonly bool forceUnconfirmedTerminationForTesting;
    private readonly bool preserveSuccessfulOfficeExit;
    internal bool Settled { get; private set; }
    internal uint ProcessId => MediaLauncher.GetProcessId(process);
    internal bool DetachedForUser { get; private set; }
    internal bool ContainsProcess(uint pid)
    {
        using var candidate = MediaLauncher.OpenProcess(0x1000, false, pid);
        if (candidate.IsInvalid) return false;
        MediaLauncher.Check(MediaLauncher.IsProcessInJob(candidate, job, out var member), "Check exact Office job membership");
        return member;
    }
    internal void HandoffForUser(uint windowProcess)
    {
        if (DetachedForUser || !ContainsProcess(windowProcess)) throw new IOException("Office handoff target is not owned by this job.");
        var limits = new JobClearLimits();
        MediaLauncher.Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobClearLimits>()), "Clear limits for explicit user handoff");
        DetachedForUser = true;
    }

    private WindowsNativeMediaProcess(SafeFileHandle job, SafeFileHandle process,
        SafeFileHandle stdout, SafeFileHandle stderr, bool forceUnconfirmedTerminationForTesting, bool preserveSuccessfulOfficeExit) =>
        (this.job, this.process, this.stdout, this.stderr, this.forceUnconfirmedTerminationForTesting, this.preserveSuccessfulOfficeExit) =
            (job, process, stdout, stderr, forceUnconfirmedTerminationForTesting, preserveSuccessfulOfficeExit);

    internal static WindowsNativeMediaProcess Start(string executable, string requestPath, string directory, TimeSpan terminationTimeout,
        bool forceUnconfirmedTerminationForTesting, NativeMediaOperation operation = NativeMediaOperation.Extract)
    {
        var verb = operation switch
        {
            NativeMediaOperation.Extract => "extract-media",
            NativeMediaOperation.Inspect => "inspect-media",
            NativeMediaOperation.InspectImage => "inspect-image",
            NativeMediaOperation.ExtractLegacyText => "extract-legacy-text",
            NativeMediaOperation.InspectOcr => "inspect-ocr",
            NativeMediaOperation.RenderPdfPage => "render-pdf-page",
            NativeMediaOperation.OcrPdfPage => "ocr-pdf-page",
            NativeMediaOperation.RenderPresentation => "render-presentation",
            NativeMediaOperation.RenderPresentationPage => "render-presentation-page",
            NativeMediaOperation.RenderWordPage => "render-word-page",
            NativeMediaOperation.RenderExcelPage => "render-excel-page",
            NativeMediaOperation.RenderRasterPreview => "render-raster-preview",
            NativeMediaOperation.OfficeNavigation => "navigate-office",
            NativeMediaOperation.OfficeNavigationServer => Path.GetFileName(executable).ToUpperInvariant() switch
            { "WINWORD.EXE" => "/n", "EXCEL.EXE" => "/x", "POWERPNT.EXE" => "/AUTOMATION", _ => throw new NotSupportedException("Unsupported Office handoff server.") },
            NativeMediaOperation.PowerPointServer => "/AUTOMATION",
            NativeMediaOperation.Soundtrack => "extract-soundtrack",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        bool atomicNavigation = operation == NativeMediaOperation.OfficeNavigationServer;
        bool powerpointServer = operation == NativeMediaOperation.PowerPointServer || (atomicNavigation && Path.GetFileName(executable).Equals("POWERPNT.EXE", StringComparison.OrdinalIgnoreCase));
        ulong? jobMemoryBytes = null;
        if (operation is NativeMediaOperation.RenderPdfPage or NativeMediaOperation.RenderRasterPreview or NativeMediaOperation.RenderWordPage or NativeMediaOperation.RenderExcelPage)
            jobMemoryBytes = 512uL * 1024uL * 1024uL;
        if (powerpointServer)
            jobMemoryBytes = 1024uL * 1024uL * 1024uL;
        uint extraJobFlags = operation == NativeMediaOperation.OfficeNavigation ? 0x0800u : 0u;
        var command = powerpointServer
            ? $"{MediaLauncher.Quote(executable)} {verb}"
            : $"{MediaLauncher.Quote(executable)} {verb} {MediaLauncher.Quote(requestPath)}";

        var launched = MediaLauncher.SpawnSuspended(executable, command, directory, terminationTimeout, extraJobFlags, jobMemoryBytes, atomicNavigation, keepStdin: false);
        return new WindowsNativeMediaProcess(launched.Job, launched.Process, launched.StdoutRead, launched.StderrRead,
            forceUnconfirmedTerminationForTesting, operation == NativeMediaOperation.OfficeNavigation);
    }

    internal async Task<(string Output, string Error, uint ExitCode)> RunAsync(int maxBytes,
        TimeSpan terminationTimeout, CancellationToken cancellationToken)
    {
        if(DetachedForUser)throw new InvalidOperationException("An Office process handed to the user cannot be terminated by this owner.");
        using var stopReaders = new CancellationTokenSource();
        var output = ReadPipeAsync(stdout, maxBytes, stopReaders.Token, discardOlderOnOverflow: false);
        var error = ReadPipeAsync(stderr, 16 * 1024, stopReaders.Token, discardOlderOnOverflow: true);
        Exception? failure = null;
        uint exitCode = 0;
        bool naturalExitObserved=false, successfulOfficeExit=false;
        try
        {
            while (!MainExited())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (output.IsFaulted) await output.ConfigureAwait(false);
                if (error.IsFaulted) await error.ConfigureAwait(false);
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
            MediaLauncher.Check(MediaLauncher.GetExitCodeProcess(process, out exitCode), "Read media exit status");
            naturalExitObserved=true;
        }
        catch (Exception ex) { failure = ex; }

        if(preserveSuccessfulOfficeExit)
        {
            try
            {
                // Capture natural exit BEFORE TerminateJobObject. A killed/unknown worker must never become success.
                if(!naturalExitObserved&&failure is OperationCanceledException&&MainExited())
                {
                    MediaLauncher.Check(MediaLauncher.GetExitCodeProcess(process, out exitCode), "Read natural Office navigation exit status");
                    naturalExitObserved=true;
                }
                successfulOfficeExit=naturalExitObserved&&exitCode==0;
                if(successfulOfficeExit&&failure is OperationCanceledException)failure=null;
            }
            catch(Exception statusError){failure=failure is null?statusError:new AggregateException(failure,statusError);}
        }

        try
        {
            // Main exit alone does not establish that descendants have stopped writing or holding pipes.
            await TerminateAndConfirmAsync(terminationTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            stopReaders.Cancel();
            await ObserveReadersAsync(output, error).ConfigureAwait(false);
            throw new MediaTerminationException("Media job termination was not confirmed; task protections retained.",
                failure is null ? ex : new AggregateException(failure, ex));
        }
        try
        {
            await Task.WhenAll(output, error).WaitAsync(terminationTimeout).ConfigureAwait(false);
        }
        catch (Exception ex) { failure ??= ex is TimeoutException ? new IOException("Media pipe drain deadline exceeded.", ex) : ex; }
        finally
        {
            stopReaders.Cancel();
            await ObserveReadersAsync(output, error).ConfigureAwait(false);
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        // Only an observed natural Office exit0, confirmed job settlement and fully validated pipe drain win over late cancel.
        if(!successfulOfficeExit)cancellationToken.ThrowIfCancellationRequested();
        return (await output.ConfigureAwait(false), await error.ConfigureAwait(false), exitCode);
    }

    private static async Task ObserveReadersAsync(Task<string> output, Task<string> error)
    {
        // Polling readers have no blocking read/EOF dependency once cancellation is requested.
        try { await Task.WhenAll(output, error).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or DecoderFallbackException) { }
    }

    private bool MainExited() => MediaLauncher.MainExited(process);

    private async Task TerminateAndConfirmAsync(TimeSpan timeout)
    {
        await MediaLauncher.TerminateAndConfirmAsync(job, process, timeout, forceUnconfirmedTerminationForTesting).ConfigureAwait(false);
        Settled = true;
    }

    private static async Task<string> ReadPipeAsync(SafeFileHandle pipe, int maxBytes, CancellationToken token, bool discardOlderOnOverflow)
    {
        var encoding = discardOlderOnOverflow ? new UTF8Encoding(false, false) : new UTF8Encoding(false, true);
        var decoder = encoding.GetDecoder();
        var bytes = new byte[Math.Min(4096, Math.Max(1, maxBytes))];
        var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
        using var collected = new MemoryStream();
        byte[]? ring = discardOlderOnOverflow ? new byte[Math.Max(1, maxBytes)] : null;
        int ringPos = 0, ringCount = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!MediaLauncher.PeekNamedPipe(pipe, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
            {
                if (Marshal.GetLastWin32Error() == 109) break;
                throw MediaLauncher.Error("Peek media output pipe");
            }
            if (available == 0) { await Task.Delay(10, token).ConfigureAwait(false); continue; }
            MediaLauncher.Check(MediaLauncher.ReadFile(pipe, bytes, (uint)Math.Min(bytes.Length, available), out var read, IntPtr.Zero), "Read media output pipe");
            if (read == 0) break;
            if (ring is not null)
            {
                for (int i = 0; i < (int)read; i++)
                {
                    ring[ringPos] = bytes[i];
                    ringPos = (ringPos + 1) % ring.Length;
                    if (ringCount < ring.Length) ringCount++;
                }
            }
            else
            {
                if (collected.Length + read > maxBytes) throw new InvalidDataException("Media output exceeds MaxOutputBytes.");
                decoder.GetChars(bytes, 0, (int)read, chars, 0, false);
                collected.Write(bytes, 0, (int)read);
            }
        }
        if (ring is not null)
        {
            if (ringCount == 0) return string.Empty;
            var ordered = new byte[ringCount];
            int start = (ringPos - ringCount + ring.Length) % ring.Length;
            int firstLen = Math.Min(ringCount, ring.Length - start);
            Buffer.BlockCopy(ring, start, ordered, 0, firstLen);
            if (firstLen < ringCount)
                Buffer.BlockCopy(ring, 0, ordered, firstLen, ringCount - firstLen);
            return encoding.GetString(ordered);
        }
        decoder.GetChars([], 0, 0, chars, 0, true);
        return encoding.GetString(collected.GetBuffer(), 0, checked((int)collected.Length));
    }

    public void Dispose()
    {
        if (!Settled && !DetachedForUser) throw new IOException("Cannot release an unsettled media job.");
        stdout.Dispose(); stderr.Dispose(); process.Dispose(); job.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct JobBasicLimits
    {
        internal long ProcessTime, JobTime; internal uint LimitFlags;
        internal nuint MinWorkingSet, MaxWorkingSet; internal uint ActiveProcessLimit;
        internal nuint Affinity; internal uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct JobIoCounters { internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct JobClearLimits
    {
        internal JobBasicLimits Basic; internal JobIoCounters Io;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobClearLimits limits, uint size);
}

/// <summary>Persistent suspended-born job-bound stdio worker reusing pipes across bounded requests.</summary>
internal sealed class WindowsPersistentStdioWorker : IDisposable
{
    private const int MaxStderrChars = 8192;
    private readonly SafeFileHandle job;
    private readonly SafeFileHandle process;
    private readonly SafeFileHandle stdin;
    private readonly SafeFileHandle stdout;
    private readonly SafeFileHandle stderr;
    private readonly TimeSpan defaultTerminationTimeout;
    private readonly bool forceUnconfirmedTerminationForTesting;
    private readonly CancellationTokenSource stopStderr = new();
    private readonly object stderrLock = new();
    private readonly StringBuilder stderrTail = new();
    private readonly Task stderrTask;
    private readonly UTF8Encoding strictUtf8 = new(false, true);
    private readonly byte[] readChunk = new byte[8192];
    private int chunkPos, chunkAvail;
    private readonly MemoryStream lineBuffer = new(4096);
    private int disposed;
    internal bool Settled { get; private set; }
    internal uint ProcessId => MediaLauncher.GetProcessId(process);
    internal bool IsAlive => Volatile.Read(ref disposed) == 0 && !Settled && MediaLauncher.WaitForSingleObject(process, 0) == 258;
    internal string LastStderr { get { lock (stderrLock) return stderrTail.ToString(); } }

    internal long TryGetPrivateMemoryBytes()
    {
        if (Volatile.Read(ref disposed) != 0 || Settled) return 0;
        try
        {
            uint pid = ProcessId;
            if (pid == 0) return 0;
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            return proc.PrivateMemorySize64;
        }
        catch
        {
            return 0;
        }
    }

    private WindowsPersistentStdioWorker(SafeFileHandle job, SafeFileHandle process, SafeFileHandle stdin,
        SafeFileHandle stdout, SafeFileHandle stderr, TimeSpan terminationTimeout, bool forceUnconfirmedTerminationForTesting)
    {
        this.job = job;
        this.process = process;
        this.stdin = stdin;
        this.stdout = stdout;
        this.stderr = stderr;
        defaultTerminationTimeout = terminationTimeout;
        this.forceUnconfirmedTerminationForTesting = forceUnconfirmedTerminationForTesting;
        stderrTask = DrainStderrAsync();
    }

    internal static WindowsPersistentStdioWorker Start(string executable, string argument, string directory,
        TimeSpan terminationTimeout, ulong? jobMemoryBytes = null, bool forceUnconfirmedTerminationForTesting = false)
    {
        var command = $"{MediaLauncher.Quote(executable)} {argument}";
        var launched = MediaLauncher.SpawnSuspended(executable, command, directory, terminationTimeout,
            extraJobFlags: 0u, jobMemoryBytes: jobMemoryBytes, atomicNavigation: false, keepStdin: true);
        return new WindowsPersistentStdioWorker(launched.Job, launched.Process, launched.StdinWrite!,
            launched.StdoutRead, launched.StderrRead, terminationTimeout, forceUnconfirmedTerminationForTesting);
    }

    internal async Task WriteLineAsync(byte[] utf8PayloadNoNewline, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var frame = new byte[utf8PayloadNoNewline.Length + 1];
        Buffer.BlockCopy(utf8PayloadNoNewline, 0, frame, 0, utf8PayloadNoNewline.Length);
        frame[^1] = (byte)'\n';
        var writeTask = Task.Run(() =>
        {
            var pin = GCHandle.Alloc(frame, GCHandleType.Pinned);
            try
            {
                int offset = 0;
                while (offset < frame.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    uint toWrite = (uint)(frame.Length - offset);
                    if (!MediaLauncher.WriteFile(stdin, IntPtr.Add(pin.AddrOfPinnedObject(), offset), toWrite, out uint written, IntPtr.Zero))
                        throw MediaLauncher.Error("Write persistent media stdin");
                    if (written == 0) throw new IOException("Write to persistent media stdin made no progress.");
                    offset += checked((int)written);
                }
            }
            finally { pin.Free(); }
        });
        try { await writeTask.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch
        {
            _ = writeTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    internal async Task<string> ReadLineAsync(int maxBytes, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        lineBuffer.SetLength(0);
        if (lineBuffer.Capacity > 65536) lineBuffer.Capacity = 4096;
        int idlePollMs = 1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunkPos == chunkAvail)
            {
                if (!MediaLauncher.PeekNamedPipe(stdout, IntPtr.Zero, 0, IntPtr.Zero, out uint available, IntPtr.Zero))
                {
                    if (Marshal.GetLastWin32Error() == 109)
                    {
                        if (lineBuffer.Length > 0)
                            throw new EndOfStreamException("Persistent media worker stdout ended mid-line.");
                        throw new EndOfStreamException("Persistent media worker stdout ended before a reply.");
                    }
                    throw MediaLauncher.Error("Peek persistent media stdout pipe");
                }
                if (available == 0)
                {
                    await Task.Delay(idlePollMs, cancellationToken).ConfigureAwait(false);
                    if (idlePollMs < 5) idlePollMs++;
                    continue;
                }
                idlePollMs = 1;
                MediaLauncher.Check(MediaLauncher.ReadFile(stdout, readChunk, (uint)Math.Min(readChunk.Length, available), out uint read, IntPtr.Zero),
                    "Read persistent media stdout pipe");
                if (read == 0)
                {
                    if (lineBuffer.Length > 0)
                        throw new EndOfStreamException("Persistent media worker stdout ended mid-line.");
                    throw new EndOfStreamException("Persistent media worker stdout ended before a reply.");
                }
                chunkPos = 0;
                chunkAvail = checked((int)read);
            }

            var span = readChunk.AsSpan(chunkPos, chunkAvail - chunkPos);
            int nl = span.IndexOf((byte)10);
            int copyCount = nl >= 0 ? nl : span.Length;
            if (lineBuffer.Length + copyCount > maxBytes)
                throw new InvalidDataException("Persistent media reply exceeds MaxOutputBytes.");
            if (copyCount > 0) lineBuffer.Write(readChunk, chunkPos, copyCount);
            if (nl >= 0)
            {
                chunkPos += nl + 1;
                var buf = lineBuffer.GetBuffer();
                int len = checked((int)lineBuffer.Length);
                if (len > 0 && buf[len - 1] == (byte)'\r') len--;
                return strictUtf8.GetString(buf, 0, len);
            }
            chunkPos = chunkAvail;
        }
    }

    internal async Task<bool> TryGracefulExitAsync(TimeSpan gracefulWait, TimeSpan? terminationTimeout = null)
    {
        bool exitedCleanly = false;
        if (!Settled)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < gracefulWait)
            {
                if (MediaLauncher.MainExited(process) && MediaLauncher.ActiveProcesses(job) == 0)
                {
                    exitedCleanly = true;
                    break;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
        }
        await TerminateAndConfirmAsync(terminationTimeout ?? defaultTerminationTimeout).ConfigureAwait(false);
        return exitedCleanly;
    }

    internal async Task TerminateAndConfirmAsync(TimeSpan timeout)
    {
        if (Settled) return;
        stopStderr.Cancel();
        try
        {
            await MediaLauncher.TerminateAndConfirmAsync(job, process, timeout, forceUnconfirmedTerminationForTesting).ConfigureAwait(false);
            Settled = true;
        }
        finally
        {
            try { await stderrTask.ConfigureAwait(false); } catch { }
        }
    }

    private async Task DrainStderrAsync()
    {
        var encoding = new UTF8Encoding(false, false);
        var buf = new byte[4096];
        var token = stopStderr.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!MediaLauncher.PeekNamedPipe(stderr, IntPtr.Zero, 0, IntPtr.Zero, out uint available, IntPtr.Zero))
                    break;
                if (available == 0)
                {
                    await Task.Delay(10, token).ConfigureAwait(false);
                    continue;
                }
                if (!MediaLauncher.ReadFile(stderr, buf, (uint)Math.Min(buf.Length, available), out uint read, IntPtr.Zero) || read == 0)
                    break;
                var text = encoding.GetString(buf, 0, checked((int)read));
                lock (stderrLock)
                {
                    stderrTail.Append(text);
                    if (stderrTail.Length > MaxStderrChars)
                        stderrTail.Remove(0, stderrTail.Length - MaxStderrChars);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public void Dispose()
    {
        if (!Settled) throw new IOException("Cannot release an unsettled persistent media job.");
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopStderr.Cancel();
        try { stderrTask.Wait(TimeSpan.FromMilliseconds(200)); } catch { }
        stopStderr.Dispose();
        lineBuffer.Dispose();
        stdin.Dispose();
        stdout.Dispose();
        stderr.Dispose();
        process.Dispose();
        job.Dispose();
    }
}

internal enum NativeMediaOperation { Extract, Inspect, Soundtrack, InspectImage, ExtractLegacyText, InspectOcr, RenderPdfPage, OcrPdfPage, RenderPresentation, PowerPointServer, RenderPresentationPage, RenderWordPage, RenderExcelPage, RenderRasterPreview, OfficeNavigation, OfficeNavigationServer }

internal sealed class MediaTerminationException(string message, Exception inner) : IOException(message, inner);

internal static class MediaRetention
{
    private static readonly List<object> retained = [];
    internal static void Keep(params object?[] resources)
    {
        lock (retained) foreach (var resource in resources) if (resource is not null) retained.Add(resource);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinSight.InferenceHost;

internal static partial class NativeMediaCommand
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    internal static IDisposable RegisterStaMessageFilter()
    {
        var filter = new StaMessageFilter();
        int hr = CoRegisterMessageFilter(filter, out var previous);
        return hr >= 0 ? new MessageFilterScope(previous) : NoopDisposable.Instance;
    }

    internal static OfficeObject OpenWordReadOnlyNoDialogs(OfficeObject documents, string filePath) =>
        // Documents.Open(FileName, ConfirmConversions, ReadOnly, AddToRecentFiles, PasswordDocument, PasswordTemplate,
        //                Revert, WritePasswordDocument, WritePasswordTemplate, Format, Encoding, Visible,
        //                OpenAndRepair, DocumentDirection, NoEncodingDialog)
        documents.Object("Open", true,
            filePath,
            false,
            true,
            false,
            "__winsight_invalid_pwd__",
            "__winsight_invalid_pwd__",
            Type.Missing,
            "__winsight_invalid_pwd__",
            "__winsight_invalid_pwd__",
            Type.Missing,
            Type.Missing,
            false,
            false,
            Type.Missing,
            true);

    internal static OfficeObject OpenExcelReadOnlyNoDialogs(OfficeObject workbooks, string filePath) =>
        // Workbooks.Open(Filename, UpdateLinks, ReadOnly, Format, Password, WriteResPassword,
        //                IgnoreReadOnlyRecommended, Origin, Delimiter, Editable, Notify, Converter,
        //                AddToMru, Local, CorruptLoad)
        workbooks.Object("Open", true,
            filePath,
            0,
            true,
            Type.Missing,
            "__winsight_invalid_pwd__",
            "__winsight_invalid_pwd__",
            true,
            Type.Missing,
            Type.Missing,
            false,
            false,
            Type.Missing,
            false,
            Type.Missing,
            0);

    internal static (object Instance, bool Owned) CreateOwnedOfficeApp(
        string progId,
        string procName,
        string docsCollectionProp,
        string missingMessage,
        ref IntPtr jobHandle) =>
        CreateOwnedOfficeApp(progId, procName, docsCollectionProp, missingMessage, ref jobHandle, out _);

    internal static (object Instance, bool Owned) AcquireInteractiveOfficeApp(
        string progId,
        string procName,
        string docsCollectionProp,
        string missingMessage,
        ref IntPtr jobHandle,
        out int ownedPid)
    {
        if (string.Equals(procName, "POWERPNT", StringComparison.OrdinalIgnoreCase) && HasRunningProcess(procName))
        {
            var type = Type.GetTypeFromProgID(progId) ?? throw new NotSupportedException(missingMessage);
            ownedPid = 0;
            return (Activator.CreateInstance(type)!, false);
        }

        try
        {
            return CreateOwnedOfficeApp(progId, procName, docsCollectionProp, missingMessage, ref jobHandle, out ownedPid);
        }
        catch (InvalidOperationException)
        {
            var type = Type.GetTypeFromProgID(progId) ?? throw new NotSupportedException(missingMessage);
            ownedPid = 0;
            return (Activator.CreateInstance(type)!, false);
        }
    }

    internal static (object Instance, bool Owned) CreateOwnedOfficeApp(
        string progId,
        string procName,
        string docsCollectionProp,
        string missingMessage,
        ref IntPtr jobHandle,
        out int ownedPid)
    {
        if (string.Equals(procName, "POWERPNT", StringComparison.OrdinalIgnoreCase) && HasRunningProcess(procName))
            throw new InvalidOperationException("PowerPoint is already running; refusing COM attachment to an existing user session.");

        var type = Type.GetTypeFromProgID(progId) ?? throw new NotSupportedException(missingMessage);
        var beforePids = SnapshotProcessIds(procName);
        var instance = Activator.CreateInstance(type)!;

        var refs = new List<object>();
        bool transferOwnership = false;
        bool confirmedEmptyHidden = false;
        ownedPid = 0;
        try
        {
            var app = new OfficeObject(instance, refs);
            int openDocs = app.Object(docsCollectionProp).Get<int>("Count");
            var vis = app.Get<object>("Visible");
            bool isVisible = vis is bool b ? b : Convert.ToInt32(vis) != 0;
            if (openDocs != 0 || isVisible)
            {
                throw new InvalidOperationException(
                    $"Refusing COM attachment to existing {procName} session (openDocs={openDocs}, visible={isVisible}).");
            }
            confirmedEmptyHidden = true;

            Process? ownedProcess = ResolveOwnedOfficeProcess(app, procName, beforePids);
            try
            {
                if (ownedProcess is null)
                {
                    throw new InvalidOperationException(
                        $"Refusing COM attachment: cannot verify exclusive ownership of newly launched {procName} process.");
                }

                ownedPid = ownedProcess.Id;
                EnsureKillOnCloseJob(ref jobHandle);
                if (jobHandle == IntPtr.Zero || !AssignProcessToJobObject(jobHandle, ownedProcess.Handle))
                {
                    CloseOfficeJobHandle(ref jobHandle);
                    try { if (!ownedProcess.HasExited) ownedProcess.Kill(entireProcessTree: true); } catch { }
                    throw new IOException($"Failed to assign spawned {procName} process to Job Object.");
                }
            }
            finally
            {
                ownedProcess?.Dispose();
            }

            transferOwnership = true;
            return (instance, true);
        }
        finally
        {
            for (int n = refs.Count - 1; n >= 0; n--)
            {
                if (!ReferenceEquals(refs[n], instance) && Marshal.IsComObject(refs[n]))
                    try { Marshal.FinalReleaseComObject(refs[n]); } catch { }
            }

            if (!transferOwnership)
            {
                if (confirmedEmptyHidden)
                {
                    var quitRefs = new List<object>();
                    try
                    {
                        var quitApp = new OfficeObject(instance, quitRefs);
                        if (string.Equals(docsCollectionProp, "Documents", StringComparison.Ordinal))
                            quitApp.Call("Quit", false);
                        else
                            quitApp.Call("Quit");
                    }
                    catch { }
                    finally
                    {
                        for (int q = quitRefs.Count - 1; q >= 0; q--)
                        {
                            if (!ReferenceEquals(quitRefs[q], instance) && Marshal.IsComObject(quitRefs[q]))
                                try { Marshal.FinalReleaseComObject(quitRefs[q]); } catch { }
                        }
                    }
                }
                try
                {
                    if (Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance);
                }
                catch { }
            }
        }
    }

    internal static void ReleaseOwnedOfficeApp(
        ref object? comObj,
        ref IntPtr jobHandle,
        bool owned,
        string docsCollectionProp,
        bool saveFalseArg,
        int waitForExitPid = 0)
    {
        var obj = comObj;
        comObj = null;
        if (obj is null)
        {
            if (!owned)
                DetachAndCloseJob(ref jobHandle);
            return;
        }

        bool canSafelyQuit = false;
        bool userAdopted = false;
        try
        {
            if (owned)
            {
                var refs = new List<object>();
                var app = new OfficeObject(obj, refs);
                try
                {
                    var vis = app.Get<object>("Visible");
                    bool isHidden = vis is bool b ? !b : Convert.ToInt32(vis) == 0;
                    int openDocs = app.Object(docsCollectionProp).Get<int>("Count");
                    if (isHidden && openDocs == 0)
                        canSafelyQuit = true;
                    else
                        userAdopted = true;
                }
                catch { canSafelyQuit = false; }
                finally
                {
                    for (int n = refs.Count - 1; n >= 0; n--)
                        if (!ReferenceEquals(refs[n], obj) && Marshal.IsComObject(refs[n]))
                            try { Marshal.FinalReleaseComObject(refs[n]); } catch { }
                }

                if (canSafelyQuit)
                {
                    if (saveFalseArg) app.Call("Quit", false);
                    else app.Call("Quit");
                }
            }
        }
        catch { }

        if (!owned || userAdopted)
            DetachAndCloseJob(ref jobHandle);

        try
        {
            if (Marshal.IsComObject(obj)) Marshal.FinalReleaseComObject(obj);
        }
        catch { }

        if (canSafelyQuit && waitForExitPid > 0)
        {
            try
            {
                using var proc = Process.GetProcessById(waitForExitPid);
                proc.WaitForExit(1500);
            }
            catch { }
        }
    }

    internal static void CloseOfficeJobHandle(ref IntPtr jobHandle)
    {
        var handle = Interlocked.Exchange(ref jobHandle, IntPtr.Zero);
        if (handle == IntPtr.Zero) return;
        CloseHandle(handle);
    }

    private static bool HasRunningProcess(string procName)
    {
        var procs = Process.GetProcessesByName(procName);
        try
        {
            return procs.Length > 0;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    private static HashSet<int> SnapshotProcessIds(string procName)
    {
        var pids = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName(procName))
        {
            using (p) pids.Add(p.Id);
        }
        return pids;
    }

    private static Process? ResolveOwnedOfficeProcess(OfficeObject app, string procName, HashSet<int> beforePids)
    {
        if (string.Equals(procName, "EXCEL", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                int hwndInt = app.Get<int>("Hwnd");
                if (hwndInt != 0)
                {
                    GetWindowThreadProcessId(new IntPtr(hwndInt), out uint pid);
                    if (pid != 0)
                    {
                        if (beforePids.Contains((int)pid))
                            return null;
                        return Process.GetProcessById((int)pid);
                    }
                }
            }
            catch (InvalidOperationException) { throw; }
            catch { }
        }

        var newProcs = new List<Process>();
        foreach (var p in Process.GetProcessesByName(procName))
        {
            if (!beforePids.Contains(p.Id)) newProcs.Add(p);
            else p.Dispose();
        }

        if (newProcs.Count == 1)
            return newProcs[0];

        foreach (var p in newProcs) p.Dispose();
        return null;
    }

    private static void EnsureKillOnCloseJob(ref IntPtr jobHandle)
    {
        if (jobHandle != IntPtr.Zero) return;
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) return;
        if (!SetJobKillOnClose(handle, enabled: true))
        {
            CloseHandle(handle);
            return;
        }
        if (Interlocked.CompareExchange(ref jobHandle, handle, IntPtr.Zero) != IntPtr.Zero)
            CloseHandle(handle);
    }

    private static void DetachAndCloseJob(ref IntPtr jobHandle)
    {
        var handle = Interlocked.Exchange(ref jobHandle, IntPtr.Zero);
        if (handle == IntPtr.Zero) return;
        SetJobKillOnClose(handle, enabled: false);
        CloseHandle(handle);
    }

    private static bool SetJobKillOnClose(IntPtr jobHandle, bool enabled)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = enabled ? JobObjectLimitKillOnJobClose : 0u;
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            return SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class MessageFilterScope(IOleMessageFilter? previous) : IDisposable
    {
        public void Dispose()
        {
            try { CoRegisterMessageFilter(previous, out _); } catch { }
        }
    }

    private sealed class StaMessageFilter : IOleMessageFilter
    {
        public int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo) => 0;

        public int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType) =>
            dwRejectType == 2 && dwTickCount < 10_000 ? 150 : -1;

        public int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType) => 2;
    }

    [ComImport]
    [Guid("00000016-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleMessageFilter
    {
        [PreserveSig]
        int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo);
        [PreserveSig]
        int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType);
        [PreserveSig]
        int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType);
    }

    [DllImport("ole32.dll")]
    private static extern int CoRegisterMessageFilter(IOleMessageFilter? newFilter, out IOleMessageFilter? oldFilter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryLimit, PeakJobMemoryLimit;
    }
}

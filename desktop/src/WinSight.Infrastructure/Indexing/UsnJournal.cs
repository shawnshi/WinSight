using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinSight.Infrastructure.Indexing;

public interface IUsnCheckpointRepository
{
    Task SaveUsnCheckpointAsync(string volumeSerial, string journalId, string nextUsn, DateTimeOffset reconcileUtc, CancellationToken cancellationToken = default);
    Task<(string JournalId, string NextUsn, DateTimeOffset ReconcileUtc)?> GetUsnCheckpointAsync(string volumeSerial, CancellationToken cancellationToken = default);
    Task ClearUsnCheckpointsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed record UsnJournalInfo(ulong JournalId, long LowestValidUsn, long NextUsn);

public sealed record UsnChangeRecord(
    long Usn,
    ulong FileReferenceNumber,
    ulong ParentFileReferenceNumber,
    uint Reason,
    string FileName,
    DateTimeOffset Timestamp,
    uint FileAttributes = 0);

public interface IUsnJournalReader
{
    bool IsNtfsVolume(string volumePath, out string volumeSerial);
    (bool Success, UsnJournalInfo? Info, string? ErrorReason) QueryJournal(string volumePath);
    (bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason) ReadIncrements(
        string volumePath,
        ulong journalId,
        long startUsn,
        int maxRecords = 5000);
    string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName);
    SafeFileHandle? OpenVolumeForBatch(string volumePath) => null;
    string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName, SafeFileHandle? volumeHandle) =>
        ResolvePath(volumePath, fileReferenceNumber, parentFileReferenceNumber, fileName);
    void ClearCache() { }
}

public class UsnJournalReader : IUsnJournalReader
{
    public const uint USN_REASON_DATA_OVERWRITE = 0x00000001;
    public const uint USN_REASON_DATA_EXTEND = 0x00000002;
    public const uint USN_REASON_DATA_TRUNCATION = 0x00000004;
    public const uint USN_REASON_FILE_CREATE = 0x00000100;
    public const uint USN_REASON_FILE_DELETE = 0x00000200;
    public const uint USN_REASON_RENAME_OLD_NAME = 0x00001000;
    public const uint USN_REASON_RENAME_NEW_NAME = 0x00002000;
    public const uint USN_REASON_CLOSE = 0x80000000;

    public const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    public const uint FSCTL_READ_USN_JOURNAL = 0x000900BB;
    public const uint FSCTL_READ_UNPRIVILEGED_USN_JOURNAL = 0x0009036B;
    public const uint RelevantReasonMask = USN_REASON_DATA_OVERWRITE | USN_REASON_DATA_EXTEND | USN_REASON_DATA_TRUNCATION
        | USN_REASON_FILE_CREATE | USN_REASON_FILE_DELETE | USN_REASON_RENAME_OLD_NAME | USN_REASON_RENAME_NEW_NAME | USN_REASON_CLOSE;

    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INVALID_PARAMETER = 87;
    public const int ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178;
    public const int ERROR_JOURNAL_NOT_ACTIVE = 1179;

    [StructLayout(LayoutKind.Sequential)]
    public struct USN_JOURNAL_DATA_V0
    {
        public ulong UsnJournalID;
        public long LowestValidUsn;
        public long NextUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct READ_USN_JOURNAL_DATA_V0
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalID;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_DESCRIPTOR
    {
        public uint dwSize;
        public uint Type;
        public ulong FileId;
        public ulong FileIdHigh;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(
        SafeFileHandle hVolumeHint,
        ref FILE_ID_DESCRIPTOR lpFileId,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwFlagsAndAttributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName,
        StringBuilder lpszVolumePathName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName,
        uint cchVolumeName);

    private readonly Func<string, SafeFileHandle>? handleOpener;
    private readonly ConcurrentDictionary<(string Volume, ulong Frn), string> parentPathCache = new();
    private long cacheGeneration;

    public UsnJournalReader(Func<string, SafeFileHandle>? handleOpener = null)
    {
        this.handleOpener = handleOpener;
    }

    public void ClearCache()
    {
        Interlocked.Increment(ref cacheGeneration);
        parentPathCache.Clear();
    }

    public static string NormalizeVolumePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Volume path must be rooted.", nameof(path));

        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed.Substring(8);
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            trimmed = trimmed.Substring(4);
        }

        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed.Substring(0, 2).ToUpperInvariant();
        }

        var root = Path.GetPathRoot(trimmed);
        if (string.IsNullOrEmpty(root))
            throw new ArgumentException("Volume path must be rooted.", nameof(path));
        return root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
    }

    public static string ResolveVolumeRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Volume path must be rooted.", nameof(path));

        if (OperatingSystem.IsWindows())
        {
            var probe = path.Trim();
            if (probe.Length == 2 && char.IsAsciiLetter(probe[0]) && probe[1] == ':')
                probe += Path.DirectorySeparatorChar;
            var volumePath = new StringBuilder(1024);
            if (GetVolumePathNameW(probe, volumePath, (uint)volumePath.Capacity))
            {
                var resolved = volumePath.ToString();
                if (!resolved.EndsWith(Path.DirectorySeparatorChar))
                    resolved += Path.DirectorySeparatorChar;
                return resolved;
            }
        }

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) root = "C:\\";
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;
        return root;
    }

    public static string GetVolumeDevicePath(string volumePath)
    {
        if (OperatingSystem.IsWindows())
        {
            var mountRoot = ResolveVolumeRoot(volumePath);
            var volumeGuid = new StringBuilder(128);
            if (GetVolumeNameForVolumeMountPointW(mountRoot, volumeGuid, (uint)volumeGuid.Capacity))
            {
                return volumeGuid.ToString().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        var norm = NormalizeVolumePath(volumePath);
        return $@"\\.\{norm}";
    }

    private SafeFileHandle OpenVolume(string volumePath, out int win32Error)
    {
        win32Error = 0;
        if (handleOpener != null)
        {
            var custom = handleOpener(volumePath);
            if (custom.IsInvalid)
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error == 0) win32Error = ERROR_ACCESS_DENIED;
            }
            return custom;
        }

        if (!OperatingSystem.IsWindows())
        {
            win32Error = 1; // ERROR_INVALID_FUNCTION
            return new SafeFileHandle(IntPtr.Zero, true);
        }

        var devicePath = GetVolumeDevicePath(volumePath);
        // Minimum read-only rights: FILE_READ_DATA (1) | FILE_READ_ATTRIBUTES (0x80)
        uint access = 0x00000001 | 0x00000080;
        uint share = 1 | 2 | 4; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
        var handle = CreateFileW(devicePath, access, share, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            if (win32Error == ERROR_ACCESS_DENIED)
            {
                handle.Dispose();
                win32Error = 0;
                handle = CreateFileW(devicePath, 0x00000080 /* FILE_READ_ATTRIBUTES */, share, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
                if (handle.IsInvalid)
                    win32Error = Marshal.GetLastWin32Error();
            }
        }
        return handle;
    }

    public virtual bool IsNtfsVolume(string volumePath, out string volumeSerial)
    {
        volumeSerial = string.Empty;
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            var root = ResolveVolumeRoot(volumePath);

            var fsBuffer = new StringBuilder(64);
            if (GetVolumeInformationW(root, null, 0, out uint serial, out _, out _, fsBuffer, (uint)fsBuffer.Capacity))
            {
                volumeSerial = serial.ToString("X8");
                return string.Equals(fsBuffer.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }

    public virtual (bool Success, UsnJournalInfo? Info, string? ErrorReason) QueryJournal(string volumePath)
    {
        using var handle = OpenVolume(volumePath, out int openErr);
        if (handle.IsInvalid)
        {
            return (false, null, MapWin32Error(openErr));
        }

        int size = 1024;
        IntPtr pOut = Marshal.AllocHGlobal(size);
        try
        {
            bool ok = DeviceIoControl(handle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, pOut, (uint)size, out uint returned, IntPtr.Zero);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                return (false, null, MapWin32Error(err));
            }

            var data = Marshal.PtrToStructure<USN_JOURNAL_DATA_V0>(pOut);
            return (true, new UsnJournalInfo(data.UsnJournalID, data.LowestValidUsn, data.NextUsn), null);
        }
        finally
        {
            Marshal.FreeHGlobal(pOut);
        }
    }

    public virtual (bool Success, IReadOnlyList<UsnChangeRecord> Records, long NextUsn, string? ErrorReason) ReadIncrements(
        string volumePath,
        ulong journalId,
        long startUsn,
        int maxRecords = 5000)
    {
        using var handle = OpenVolume(volumePath, out int openErr);
        if (handle.IsInvalid)
        {
            return (false, Array.Empty<UsnChangeRecord>(), startUsn, MapWin32Error(openErr));
        }

        var results = new List<UsnChangeRecord>();
        long currentUsn = startUsn;
        int bufferSize = 65536;
        IntPtr pOut = Marshal.AllocHGlobal(bufferSize);
        int inputSize = Marshal.SizeOf<READ_USN_JOURNAL_DATA_V0>();
        IntPtr pIn = Marshal.AllocHGlobal(inputSize);

        try
        {
            uint readIoctl = FSCTL_READ_USN_JOURNAL;
            while (results.Count < maxRecords)
            {
                var input = new READ_USN_JOURNAL_DATA_V0
                {
                    StartUsn = currentUsn,
                    ReasonMask = RelevantReasonMask,
                    ReturnOnlyOnClose = 0,
                    Timeout = 0,
                    BytesToWaitFor = 0,
                    UsnJournalID = journalId
                };
                Marshal.StructureToPtr(input, pIn, false);

                bool ok = DeviceIoControl(handle, readIoctl, pIn, (uint)inputSize, pOut, (uint)bufferSize, out uint bytesReturned, IntPtr.Zero);
                if (!ok && readIoctl == FSCTL_READ_USN_JOURNAL && Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                {
                    readIoctl = FSCTL_READ_UNPRIVILEGED_USN_JOURNAL;
                    ok = DeviceIoControl(handle, readIoctl, pIn, (uint)inputSize, pOut, (uint)bufferSize, out bytesReturned, IntPtr.Zero);
                }
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    return (false, results, currentUsn, MapWin32Error(err));
                }

                if (bytesReturned < 8)
                {
                    break;
                }

                var parseRes = ParseRecordBuffer(pOut, bytesReturned, currentUsn, maxRecords, results);
                if (parseRes.DirTopologyChanged)
                {
                    ClearCache();
                }
                if (!parseRes.Ok)
                {
                    return (false, results, startUsn, parseRes.ErrorReason);
                }

                if (parseRes.NextUsn < currentUsn)
                    return (false, results, startUsn, "usn-cursor-regressed");

                if (parseRes.HitMax)
                {
                    currentUsn = parseRes.NextUsn;
                    break;
                }

                if (bytesReturned == 8 || parseRes.NextUsn == currentUsn || parseRes.BatchCount == 0)
                {
                    currentUsn = parseRes.NextUsn;
                    break;
                }

                currentUsn = parseRes.NextUsn;
            }

            return (true, results, currentUsn, null);
        }
        finally
        {
            Marshal.FreeHGlobal(pIn);
            Marshal.FreeHGlobal(pOut);
        }
    }

    public static (bool Ok, int BatchCount, long NextUsn, bool HitMax, bool DirTopologyChanged, string? ErrorReason) ParseRecordBuffer(
        IntPtr pOut,
        uint bytesReturned,
        long currentUsn,
        int maxRecords,
        List<UsnChangeRecord> results)
    {
        if (bytesReturned < 8)
            return (true, 0, currentUsn, false, false, null);

        long nextUsn = Marshal.ReadInt64(pOut);
        if (bytesReturned == 8)
            return (true, 0, nextUsn, false, false, null);

        int offset = 8;
        int batchCount = 0;
        bool hitMax = false;
        bool dirTopologyChanged = false;

        while (offset + 8 <= bytesReturned)
        {
            uint recordLength = (uint)Marshal.ReadInt32(pOut + offset);
            if (recordLength < 8 || offset + recordLength > bytesReturned)
                return (false, batchCount, currentUsn, false, dirTopologyChanged, "truncated-usn-record");

            ushort major = (ushort)Marshal.ReadInt16(pOut + offset + 4);
            long usn;
            ulong frn, pfrn;
            long timeStamp;
            uint reason, fileAttributes;
            ushort fnLen, fnOff;

            if (major == 2)
            {
                if (recordLength < 60 || offset + 60 > bytesReturned)
                    return (false, batchCount, currentUsn, false, dirTopologyChanged, "truncated-v2-record");
                usn = Marshal.ReadInt64(pOut + offset + 24);
                frn = (ulong)Marshal.ReadInt64(pOut + offset + 8);
                pfrn = (ulong)Marshal.ReadInt64(pOut + offset + 16);
                timeStamp = Marshal.ReadInt64(pOut + offset + 32);
                reason = (uint)Marshal.ReadInt32(pOut + offset + 40);
                fileAttributes = (uint)Marshal.ReadInt32(pOut + offset + 52);
                fnLen = (ushort)Marshal.ReadInt16(pOut + offset + 56);
                fnOff = (ushort)Marshal.ReadInt16(pOut + offset + 58);
            }
            else if (major == 3)
            {
                if (recordLength < 76 || offset + 76 > bytesReturned)
                    return (false, batchCount, currentUsn, false, dirTopologyChanged, "truncated-v3-record");
                ulong frnHigh = (ulong)Marshal.ReadInt64(pOut + offset + 16);
                ulong pfrnHigh = (ulong)Marshal.ReadInt64(pOut + offset + 32);
                if (frnHigh != 0 || pfrnHigh != 0)
                    return (false, batchCount, currentUsn, false, dirTopologyChanged, "unsupported-128bit-frn");
                frn = (ulong)Marshal.ReadInt64(pOut + offset + 8);
                pfrn = (ulong)Marshal.ReadInt64(pOut + offset + 24);
                usn = Marshal.ReadInt64(pOut + offset + 40);
                timeStamp = Marshal.ReadInt64(pOut + offset + 48);
                reason = (uint)Marshal.ReadInt32(pOut + offset + 56);
                fileAttributes = (uint)Marshal.ReadInt32(pOut + offset + 68);
                fnLen = (ushort)Marshal.ReadInt16(pOut + offset + 72);
                fnOff = (ushort)Marshal.ReadInt16(pOut + offset + 74);
            }
            else
            {
                return (false, batchCount, currentUsn, false, dirTopologyChanged, $"unsupported-record-v{major}");
            }

            if (results.Count >= maxRecords)
            {
                nextUsn = usn;
                hitMax = true;
                break;
            }

            string fileName = string.Empty;
            if (fnOff > 0 && fnLen > 0 && offset + fnOff + fnLen <= bytesReturned)
            {
                fileName = Marshal.PtrToStringUni(pOut + offset + fnOff, fnLen / 2) ?? string.Empty;
            }

            DateTimeOffset ts;
            try { ts = DateTimeOffset.FromFileTime(timeStamp); }
            catch { ts = DateTimeOffset.UtcNow; }

            if ((fileAttributes & 0x10) != 0 &&
                (reason & (USN_REASON_FILE_DELETE | USN_REASON_RENAME_OLD_NAME | USN_REASON_RENAME_NEW_NAME)) != 0)
            {
                dirTopologyChanged = true;
            }

            results.Add(new UsnChangeRecord(usn, frn, pfrn, reason, fileName, ts, fileAttributes));
            batchCount++;
            offset += (int)recordLength;
        }

        return (true, batchCount, nextUsn, hitMax, dirTopologyChanged, null);
    }

    public SafeFileHandle? OpenVolumeForBatch(string volumePath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var handle = OpenVolume(volumePath, out _);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    public virtual string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName) =>
        ResolvePath(volumePath, fileReferenceNumber, parentFileReferenceNumber, fileName, null);

    public virtual string? ResolvePath(string volumePath, ulong fileReferenceNumber, ulong parentFileReferenceNumber, string fileName, SafeFileHandle? volumeHandle)
    {
        bool emptyFileName = string.IsNullOrEmpty(fileName);
        if (emptyFileName && fileReferenceNumber == 0) return null;

        var volumeKey = GetVolumeDevicePath(volumePath) ?? NormalizeVolumePath(volumePath);
        var cacheKey = (volumeKey, parentFileReferenceNumber);
        if (!emptyFileName && parentPathCache.TryGetValue(cacheKey, out var cachedParent))
        {
            return Path.Combine(cachedParent, fileName);
        }

        if (!OperatingSystem.IsWindows()) return null;
        long gen = Volatile.Read(ref cacheGeneration);

        SafeFileHandle? ownedHandle = null;
        SafeFileHandle handle;
        if (volumeHandle != null && !volumeHandle.IsInvalid && !volumeHandle.IsClosed)
        {
            handle = volumeHandle;
        }
        else
        {
            ownedHandle = OpenVolume(volumePath, out _);
            if (ownedHandle.IsInvalid)
            {
                ownedHandle.Dispose();
                return null;
            }
            handle = ownedHandle;
        }

        try
        {
            if (emptyFileName)
            {
                var fileDesc = new FILE_ID_DESCRIPTOR
                {
                    dwSize = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(),
                    Type = 0, // FileIdType
                    FileId = fileReferenceNumber,
                    FileIdHigh = 0
                };
                using var hFile = OpenFileById(handle, ref fileDesc, 0x00000080 /* FILE_READ_ATTRIBUTES */, 1 | 2 | 4, IntPtr.Zero, 0x00200000 /* FILE_FLAG_OPEN_REPARSE_POINT */);
                if (hFile.IsInvalid) return null;
                return TryGetCleanFinalPath(hFile);
            }

            var desc = new FILE_ID_DESCRIPTOR
            {
                dwSize = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(),
                Type = 0, // FileIdType
                FileId = parentFileReferenceNumber,
                FileIdHigh = 0
            };

            // Open directory with FILE_FLAG_BACKUP_SEMANTICS (0x02000000)
            using var hDir = OpenFileById(handle, ref desc, 0x00000080 /* FILE_READ_ATTRIBUTES */, 1 | 2 | 4, IntPtr.Zero, 0x02000000);
            if (!hDir.IsInvalid)
            {
                var dirPath = TryGetCleanFinalPath(hDir);
                if (dirPath is not null)
                {
                    if (Volatile.Read(ref cacheGeneration) == gen)
                    {
                        if (parentPathCache.Count >= 16384)
                        {
                            parentPathCache.Clear();
                        }
                        parentPathCache[cacheKey] = dirPath;
                    }
                    return Path.Combine(dirPath, fileName);
                }
            }

            return null;
        }
        finally
        {
            ownedHandle?.Dispose();
        }
    }

    private static string? TryGetCleanFinalPath(SafeFileHandle handle)
    {
        var sb = new StringBuilder(1024);
        uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
        if (len >= sb.Capacity)
        {
            sb = new StringBuilder(checked((int)len + 1));
            len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
        }
        if (len == 0 || len >= sb.Capacity) return null;
        var resolved = sb.ToString();
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + resolved.Substring(8);
        if (resolved.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            return resolved.Substring(4);
        return resolved;
    }

    public static string MapWin32Error(int errorCode)
    {
        return errorCode switch
        {
            ERROR_ACCESS_DENIED => "access-denied",
            ERROR_JOURNAL_DELETE_IN_PROGRESS => "journal-delete-in-progress",
            ERROR_JOURNAL_NOT_ACTIVE => "journal-not-active",
            ERROR_INVALID_PARAMETER => "invalid-parameter",
            1 => "invalid-function",
            _ => $"win32-{errorCode}"
        };
    }
}

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinSight.InferenceHost;

/// <summary>
/// Isolates the JSON-RPC protocol stdout channel from any third-party native DLL writes to C stdout (fd 1)
/// or Win32 STD_OUTPUT_HANDLE or managed Console.Out. Call <see cref="Isolate"/> before loading native runtimes.
/// </summary>
internal static class ProtocolStdout
{
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint DuplicateSameAccess = 0x00000002;
    private static readonly nint InvalidHandleValue = new(-1);

    private static readonly object WriteLock = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static Stream? isolatedStream;
    private static int isolated;

    internal static Stream Isolate()
    {
        lock (WriteLock)
        {
            if (isolatedStream is not null)
                return isolatedStream;

            if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref isolated, 1) == 0)
            {
                try
                {
                    nint origOut = GetStdHandle(StdOutputHandle);
                    nint origErr = GetStdHandle(StdErrorHandle);
                    if (origOut != IntPtr.Zero && origOut != InvalidHandleValue)
                    {
                        nint proc = GetCurrentProcess();
                        if (DuplicateHandle(proc, origOut, proc, out nint dupOut, 0, inheritHandle: false, DuplicateSameAccess)
                            && dupOut != IntPtr.Zero && dupOut != InvalidHandleValue)
                        {
                            var handle = new SafeFileHandle(dupOut, ownsHandle: true);
                            isolatedStream = new FileStream(handle, FileAccess.Write, 4096, isAsync: false);
                            // Redirect Win32 STD_OUTPUT_HANDLE, CRT fd 1, and managed Console.Out to stderr.
                            if (origErr != IntPtr.Zero && origErr != InvalidHandleValue)
                                SetStdHandle(StdOutputHandle, origErr);
                            try
                            {
                                int dupCheck = _dup(1);
                                if (dupCheck >= 0)
                                {
                                    _close(dupCheck);
                                    _dup2(2, 1);
                                }
                            }
                            catch { }
                            try { Console.SetOut(Console.Error); } catch { }
                            return isolatedStream;
                        }
                    }
                }
                catch
                {
                }
            }

            isolatedStream = Console.OpenStandardOutput();
            return isolatedStream;
        }
    }

    internal static void WriteLine(ReadOnlySpan<byte> utf8Line)
    {
        var stream = isolatedStream ?? Isolate();
        lock (WriteLock)
        {
            stream.Write(utf8Line);
            stream.WriteByte((byte)'\n');
            stream.Flush();
        }
    }

    internal static void WriteLine(string line)
    {
        var bytes = Utf8NoBom.GetBytes(line);
        WriteLine(bytes);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, nint hHandle);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        nint hSourceProcessHandle,
        nint hSourceHandle,
        nint hTargetProcessHandle,
        out nint lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint dwOptions);

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int _dup(int fd);

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int _dup2(int fd1, int fd2);

    [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int _close(int fd);
}

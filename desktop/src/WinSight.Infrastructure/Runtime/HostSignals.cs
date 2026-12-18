using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using WinSight.Core;

namespace WinSight.Infrastructure.Runtime;

public sealed record SystemPowerInfo(bool IsAcPower, bool IsBatterySaver, int BatteryPercent);
public sealed record SystemMemoryInfo(ulong AvailablePhysicalBytes, double CommitPercent);
public sealed record SystemHardwareProfile(ulong TotalPhysicalBytes, int LogicalProcessorCount, bool NpuQuietAvailable = false);

public sealed class HostSignals
{
    public const string AmdXdna2RecommendedBaselineVersion = "32.0.203.311";
    private const string ComputeAcceleratorClassKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{f01a9d53-3ff6-48d2-9f97-c8a7004be10c}";

    private readonly Func<SystemPowerInfo>? powerStatusDouble;
    private readonly Func<TimeSpan>? idleTimeDouble;
    private readonly Func<SystemMemoryInfo>? memoryStatusDouble;
    private readonly Func<SystemHardwareProfile>? hardwareProfileDouble;
    private readonly Func<NpuDriverDiagnostic>? npuDriverDouble;
    private readonly Action<Exception>? onError;
    private Func<bool>? npuQuietDouble;
    private SystemHardwareProfile? cachedWindowsHardwareProfile;
    private NpuDriverDiagnostic? cachedNpuDriverDiagnostic;

    public HostSignals(
        Func<SystemPowerInfo>? powerStatus = null,
        Func<TimeSpan>? idleTime = null,
        Func<SystemMemoryInfo>? memoryStatus = null,
        Action<Exception>? onError = null,
        Func<SystemHardwareProfile>? hardwareProfile = null,
        Func<bool>? npuQuietAvailable = null,
        Func<NpuDriverDiagnostic>? npuDriverDiagnostic = null)
    {
        powerStatusDouble = powerStatus;
        idleTimeDouble = idleTime;
        memoryStatusDouble = memoryStatus;
        this.onError = onError;
        hardwareProfileDouble = hardwareProfile;
        npuQuietDouble = npuQuietAvailable;
        npuDriverDouble = npuDriverDiagnostic;
    }

    public void SetNpuQuietProvider(Func<bool>? provider) => Volatile.Write(ref npuQuietDouble, provider);

    public SystemHardwareProfile GetHardwareProfile()
    {
        bool npuQuiet = false;
        var quietProbe = Volatile.Read(ref npuQuietDouble);
        if (quietProbe is not null)
        {
            try { npuQuiet = quietProbe(); }
            catch (Exception ex) { onError?.Invoke(ex); }
        }

        if (hardwareProfileDouble != null)
        {
            try
            {
                var p = hardwareProfileDouble();
                return quietProbe is not null ? p with { NpuQuietAvailable = npuQuiet || p.NpuQuietAvailable } : p;
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                return new SystemHardwareProfile(0, 0, false);
            }
        }

        // Preserve deterministic Constrained defaults for legacy 3-delegate unit-test doubles unless hardwareProfile is supplied.
        if (powerStatusDouble != null || idleTimeDouble != null || memoryStatusDouble != null)
            return new SystemHardwareProfile(0, 0, npuQuiet);

        var baseline = cachedWindowsHardwareProfile ??= ProbeSystemHardwareProfile();
        return baseline with { NpuQuietAvailable = npuQuiet };
    }

    public NpuDriverDiagnostic GetNpuDriverDiagnostic()
    {
        if (npuDriverDouble != null)
        {
            try { return npuDriverDouble(); }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                return new NpuDriverDiagnostic(false, "Probe error", null, null, null, null, "probe-error");
            }
        }

        if (cachedNpuDriverDiagnostic is { } cached)
            return cached;

        try
        {
            var probed = ProbeNpuDriverDiagnostic();
            cachedNpuDriverDiagnostic = probed;
            return probed;
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new NpuDriverDiagnostic(false, "Probe error", null, null, null, null, "probe-error");
        }
    }

    public static NpuDriverDiagnostic ProbeNpuDriverDiagnostic()
    {
        if (!OperatingSystem.IsWindows())
            return new NpuDriverDiagnostic(false, "Unavailable (non-Windows)", null, null, null, null, "unsupported-os");

        using var baseKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(ComputeAcceleratorClassKeyPath);
        if (baseKey is null)
            return new NpuDriverDiagnostic(false, "Not detected", null, null, null, null, "not-detected");

        NpuDriverDiagnostic? firstMatch = null;
        foreach (var subName in baseKey.GetSubKeyNames())
        {
            if (subName.Length != 4 || !subName.All(char.IsAsciiDigit))
                continue;

            using var subKey = baseKey.OpenSubKey(subName);
            if (subKey is null)
                continue;

            var desc = subKey.GetValue("DriverDesc")?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(desc))
                continue;

            var provider = subKey.GetValue("ProviderName")?.ToString()?.Trim();
            var version = subKey.GetValue("DriverVersion")?.ToString()?.Trim();
            var deviceId = subKey.GetValue("MatchingDeviceId")?.ToString()?.Trim();
            bool isAmd = IsAmdNpu(provider, deviceId);
            bool? meetsBaseline = EvaluateAmdXdna2Baseline(provider, deviceId, version);
            string status = isAmd
                ? meetsBaseline switch
                {
                    true => "ok",
                    false => "driver-below-baseline",
                    null => "driver-version-unknown"
                }
                : "detected";

            var candidate = new NpuDriverDiagnostic(true, desc, provider, version, deviceId, meetsBaseline, status);
            if (isAmd)
                return candidate;

            firstMatch ??= candidate;
        }

        return firstMatch ?? new NpuDriverDiagnostic(false, "Not detected", null, null, null, null, "not-detected");
    }

    private static bool IsAmdNpu(string? providerName, string? matchingDeviceId) =>
        (!string.IsNullOrWhiteSpace(providerName) && providerName.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(matchingDeviceId) && matchingDeviceId.Contains("VEN_1022", StringComparison.OrdinalIgnoreCase));

    public static bool? EvaluateAmdXdna2Baseline(string? providerName, string? matchingDeviceId, string? driverVersion)
    {
        if (!IsAmdNpu(providerName, matchingDeviceId))
            return null;
        int? cmp = CompareFourPartVersion(driverVersion, 32, 0, 203, 311);
        return cmp.HasValue ? cmp.Value >= 0 : null;
    }

    public static int? CompareFourPartVersion(string? version, int minMajor, int minMinor, int minBuild, int minRevision)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var parts = version.Trim().Split('.');
        if (parts.Length != 4)
            return null;

        Span<int> actual = stackalloc int[4];
        for (int i = 0; i < 4; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out actual[i]))
                return null;
        }

        Span<int> baseline = [minMajor, minMinor, minBuild, minRevision];
        for (int i = 0; i < 4; i++)
        {
            int cmp = actual[i].CompareTo(baseline[i]);
            if (cmp != 0)
                return cmp;
        }
        return 0;
    }

    public static SystemHardwareProfile ProbeSystemHardwareProfile()
    {
        int logicalProcessors = Math.Max(1, Environment.ProcessorCount);
        if (!OperatingSystem.IsWindows())
            return new SystemHardwareProfile(0, logicalProcessors, false);
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
                return new SystemHardwareProfile(status.ullTotalPhys, logicalProcessors, false);
        }
        catch { }
        return new SystemHardwareProfile(0, logicalProcessors, false);
    }

    public SystemPowerInfo GetPowerInfo()
    {
        if (powerStatusDouble != null)
        {
            try
            {
                return powerStatusDouble();
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                // Fail-closed: assume battery, low power, saver active
                return new SystemPowerInfo(IsAcPower: false, IsBatterySaver: true, BatteryPercent: 0);
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return new SystemPowerInfo(IsAcPower: true, IsBatterySaver: false, BatteryPercent: 100);
        }

        try
        {
            if (!PowerSource.TryGetSystemPowerStatus(out var status))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read system power status.");
                onError?.Invoke(error);
                return new SystemPowerInfo(IsAcPower: false, IsBatterySaver: true, BatteryPercent: 0);
            }

            bool isAc = status.AcLineStatus == 1;
            bool isSaver = status.SystemStatusFlag == 1;
            int percent = status.BatteryLifePercent == 255 ? 100 : (int)status.BatteryLifePercent;
            return new SystemPowerInfo(isAc, isSaver, percent);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new SystemPowerInfo(IsAcPower: false, IsBatterySaver: true, BatteryPercent: 0);
        }
    }

    public TimeSpan GetIdleTime()
    {
        if (idleTimeDouble != null)
        {
            try
            {
                return idleTimeDouble();
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                return TimeSpan.Zero; // Fail-closed: treat as user active (not idle)
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return TimeSpan.Zero;
        }

        try
        {
            var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref lii))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read last input info.");
                onError?.Invoke(error);
                return TimeSpan.Zero;
            }

            uint currentTick = (uint)Environment.TickCount;
            uint idleTicks = currentTick >= lii.dwTime ? currentTick - lii.dwTime : (uint.MaxValue - lii.dwTime + currentTick);
            return TimeSpan.FromMilliseconds(idleTicks);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return TimeSpan.Zero;
        }
    }

    public SystemMemoryInfo GetMemoryInfo()
    {
        if (memoryStatusDouble != null)
        {
            try
            {
                return memoryStatusDouble();
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                // Fail-closed: report memory pressure
                return new SystemMemoryInfo(AvailablePhysicalBytes: 0, CommitPercent: 100.0);
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return new SystemMemoryInfo(AvailablePhysicalBytes: 16UL * 1024 * 1024 * 1024, CommitPercent: 30.0);
        }

        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read memory status.");
                onError?.Invoke(error);
                return new SystemMemoryInfo(AvailablePhysicalBytes: 0, CommitPercent: 100.0);
            }

            double commitPercent = 0.0;
            if (status.ullTotalPageFile > 0)
            {
                ulong committed = status.ullTotalPageFile - status.ullAvailPageFile;
                commitPercent = (double)committed / status.ullTotalPageFile * 100.0;
            }
            return new SystemMemoryInfo(status.ullAvailPhys, commitPercent);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new SystemMemoryInfo(AvailablePhysicalBytes: 0, CommitPercent: 100.0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}

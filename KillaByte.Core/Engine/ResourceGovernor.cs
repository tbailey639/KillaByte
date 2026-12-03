using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using KillaByte.Core.Models;

namespace KillaByte.Core.Engine;

public sealed record GovernorStatus(
    bool ShouldPause,
    string? PauseReason,
    double SystemCpuPercent,
    double AppCpuPercent,
    double? CpuTempCelsius,
    string? ThermalSource,
    int RecommendedDelayMs);

public sealed class ResourceGovernor
{
    private const int ThreadPowerThrottling = 4;
    private const uint THREAD_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint THREAD_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const uint THREAD_MODE_BACKGROUND_BEGIN = 0x00010000;

    [StructLayout(LayoutKind.Sequential)]
    private struct THREAD_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    private enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadInformation(
        IntPtr hThread,
        int ThreadInformationClass,
        ref THREAD_POWER_THROTTLING_STATE ThreadInformation,
        uint ThreadInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FILETIME lpIdleTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE pquns);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private TimeSpan _prevProcessCpu;
    private DateTime _prevSampleTime = DateTime.UtcNow;
    private bool _hasBaseline;
    private int _watchdogHighCount;
    private DateTime _lastSlowCheckUtc = DateTime.MinValue;
    private double? _cachedTempC;
    private string? _cachedThermalSource;
    private string? _cachedHeavyProcess;

    public static void ApplyBackgroundAndEcoQoS()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            IntPtr thread = GetCurrentThread();
            SetThreadPriority(thread, (int)THREAD_MODE_BACKGROUND_BEGIN);

            var throttling = new THREAD_POWER_THROTTLING_STATE
            {
                Version = THREAD_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = THREAD_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = THREAD_POWER_THROTTLING_EXECUTION_SPEED
            };
            SetThreadInformation(thread, ThreadPowerThrottling, ref throttling, (uint)Marshal.SizeOf<THREAD_POWER_THROTTLING_STATE>());
        }
        catch { }
    }

    public static int GetAdaptiveWorkerCount(double cpuCapPercent)
    {
        int cores = Environment.ProcessorCount;
        if (cpuCapPercent <= 10.0)
        {
            return 1;
        }

        return Math.Clamp((int)Math.Floor(cores * (cpuCapPercent / 100.0)), 1, 2);
    }

    public GovernorStatus Evaluate(
        AppSettings settings,
        bool isManualOverride = false,
        IReadOnlyCollection<string>? watchedGameProcessNames = null)
    {
        var (sysCpu, appCpu) = SampleCpuUsage();
        RefreshSlowChecksIfNeeded(settings, watchedGameProcessNames);

        if (settings.AutoPauseOnFullscreen && IsFullscreenOrGameActive())
        {
            return new GovernorStatus(true, "Paused: Fullscreen app or game is active", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 400);
        }

        if (settings.AutoPauseOnFullscreen && _cachedHeavyProcess is not null)
        {
            return new GovernorStatus(true, $"Paused: Watched process running ({_cachedHeavyProcess})", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 400);
        }

        if (settings.AutoPauseOnBattery && IsOnBattery())
        {
            return new GovernorStatus(true, "Paused: Running on battery power", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 400);
        }

        if (settings.AutoPauseOnThermal && _cachedTempC.HasValue && _cachedTempC.Value >= settings.MaxTemperatureCelsius)
        {
            return new GovernorStatus(true, $"Paused: High CPU temperature ({_cachedTempC.Value:F0}°C)", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 500);
        }

        if (settings.AutoPauseOnUserActive && IsUserRecentlyActive(TimeSpan.FromMinutes(2)))
        {
            return new GovernorStatus(true, "Paused: Waiting for user to be idle", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 400);
        }

        if (!isManualOverride && settings.Schedule == ScheduleMode.IdleOnly && IsUserRecentlyActive(TimeSpan.FromMinutes(2)))
        {
            return new GovernorStatus(true, "Scheduled: Waiting for idle window (or click Compress Now)", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 400);
        }

        int delayMs = 5;
        if (appCpu > settings.CpuCapPercent * 1.25)
        {
            _watchdogHighCount++;
            if (_watchdogHighCount >= 3)
            {
                return new GovernorStatus(true, $"Watchdog throttled: App CPU ({appCpu:F1}%) exceeded budget ({settings.CpuCapPercent:F0}%)", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 300);
            }
            delayMs = 50;
        }
        else
        {
            _watchdogHighCount = 0;
        }

        if (sysCpu > 75.0)
        {
            return new GovernorStatus(true, $"Paused: System CPU is busy ({sysCpu:F0}%)", sysCpu, appCpu, _cachedTempC, _cachedThermalSource, 400);
        }

        return new GovernorStatus(false, null, sysCpu, appCpu, _cachedTempC, _cachedThermalSource, delayMs);
    }

    public string GetThermalDisplayText()
    {
        if ((DateTime.UtcNow - _lastSlowCheckUtc).TotalSeconds >= 5.0)
        {
            (_cachedTempC, _cachedThermalSource) = TryReadCpuTempCelsius();
            _lastSlowCheckUtc = DateTime.UtcNow;
        }

        return _cachedTempC.HasValue
            ? $"{_cachedTempC.Value:F0}°C ({_cachedThermalSource})"
            : "temperature unavailable";
    }

    private void RefreshSlowChecksIfNeeded(AppSettings settings, IReadOnlyCollection<string>? watchedGameProcessNames)
    {
        if ((DateTime.UtcNow - _lastSlowCheckUtc).TotalSeconds < 4.0)
        {
            return;
        }

        _lastSlowCheckUtc = DateTime.UtcNow;
        (_cachedTempC, _cachedThermalSource) = TryReadCpuTempCelsius();
        _cachedHeavyProcess = FindRunningWatchedOrUpdateProcess(settings, watchedGameProcessNames);
    }

    public static (double? TempC, string? Source) TryReadCpuTempCelsius()
    {
        if (!OperatingSystem.IsWindows()) return (null, null);

        // 1. Optional HWiNFO read-only shared memory (if user runs HWiNFO)
        var hwInfoTemp = TryReadHwInfoSharedMemoryTemp();
        if (hwInfoTemp.HasValue) return (hwInfoTemp, "HWiNFO");

        // 2. ACPI thermal zone WMI
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            double? maxC = null;
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is uint tenthsKelvin && tenthsKelvin > 2732)
                {
                    double c = (tenthsKelvin - 2732.0) / 10.0;
                    if (c is > 10.0 and < 120.0 && (!maxC.HasValue || c > maxC.Value))
                    {
                        maxC = c;
                    }
                }
            }
            if (maxC.HasValue) return (maxC, "ACPI");
        }
        catch { }

        // 3. Windows CIMV2 Thermal Zone Performance Counter (works on some boards without root\WMI access)
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\CIMV2", "SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
            double? maxC = null;
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["Temperature"] is uint kelvin && kelvin > 273)
                {
                    double c = kelvin - 273.15;
                    if (c is > 10.0 and < 120.0 && (!maxC.HasValue || c > maxC.Value))
                    {
                        maxC = c;
                    }
                }
            }
            if (maxC.HasValue) return (maxC, "Win32");
        }
        catch { }

        return (null, null);
    }

    private static double? TryReadHwInfoSharedMemoryTemp()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read);
            using var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (view.Capacity < 44) return null;

            uint magic = view.ReadUInt32(0);
            if (magic != 0x48576953 && magic != 0x53695748) return null; // "HWiS"

            uint readingOffset = view.ReadUInt32(24);
            uint readingElementSize = view.ReadUInt32(28);
            uint readingCount = view.ReadUInt32(32);

            if (readingElementSize < 300 || readingCount == 0 || readingCount > 2048) return null;

            byte[] labelBuf = new byte[128];
            double? maxCpuTemp = null;
            for (uint i = 0; i < readingCount; i++)
            {
                long pos = readingOffset + (long)i * readingElementSize;
                if (pos + readingElementSize > view.Capacity) break;

                uint readingType = view.ReadUInt32(pos);
                if (readingType != 1) continue; // SENSOR_TYPE_TEMP = 1

                view.ReadArray(pos + 12, labelBuf, 0, labelBuf.Length);
                string label = Encoding.ASCII.GetString(labelBuf).TrimEnd('\0');
                if (label.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("Package", StringComparison.OrdinalIgnoreCase))
                {
                    double val = view.ReadDouble(pos + 12 + 128 + 128 + 16);
                    if (val is > 15.0 and < 120.0 && (!maxCpuTemp.HasValue || val > maxCpuTemp.Value))
                    {
                        maxCpuTemp = val;
                    }
                }
            }
            return maxCpuTemp;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindRunningWatchedOrUpdateProcess(AppSettings settings, IReadOnlyCollection<string>? watchedGameProcessNames)
    {
        try
        {
            var running = Process.GetProcesses();
            var watchSet = new HashSet<string>(settings.ProcessWatchList, StringComparer.OrdinalIgnoreCase);
            if (watchedGameProcessNames is not null)
            {
                foreach (var name in watchedGameProcessNames)
                {
                    watchSet.Add(name);
                }
            }

            foreach (var proc in running)
            {
                try
                {
                    var pname = proc.ProcessName;
                    if (settings.AutoPauseOnWindowsUpdate &&
                        (pname.Equals("TiWorker", StringComparison.OrdinalIgnoreCase) ||
                         pname.Equals("TrustedInstaller", StringComparison.OrdinalIgnoreCase)))
                    {
                        return "Windows Update";
                    }

                    if (watchSet.Contains(pname))
                    {
                        return pname;
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }

        return null;
    }

    private (double SystemCpu, double AppCpu) SampleCpuUsage()
    {
        if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return (0, 0);
        }

        ulong idleVal = idle.ToUInt64();
        ulong kernelVal = kernel.ToUInt64();
        ulong userVal = user.ToUInt64();
        var now = DateTime.UtcNow;
        var procCpu = Process.GetCurrentProcess().TotalProcessorTime;

        if (!_hasBaseline)
        {
            _prevIdle = idleVal;
            _prevKernel = kernelVal;
            _prevUser = userVal;
            _prevProcessCpu = procCpu;
            _prevSampleTime = now;
            _hasBaseline = true;
            return (0, 0);
        }

        ulong idleDiff = idleVal - _prevIdle;
        ulong kernelDiff = kernelVal - _prevKernel;
        ulong userDiff = userVal - _prevUser;
        ulong totalSys = kernelDiff + userDiff;

        double sysCpu = totalSys > 0 ? Math.Clamp((double)(totalSys - idleDiff) / totalSys * 100.0, 0, 100) : 0;

        double elapsedMs = (now - _prevSampleTime).TotalMilliseconds;
        double appCpu = 0;
        if (elapsedMs > 50)
        {
            double procMs = (procCpu - _prevProcessCpu).TotalMilliseconds;
            appCpu = Math.Clamp(procMs / (elapsedMs * Environment.ProcessorCount) * 100.0, 0, 100);
        }

        _prevIdle = idleVal;
        _prevKernel = kernelVal;
        _prevUser = userVal;
        _prevProcessCpu = procCpu;
        _prevSampleTime = now;

        return (sysCpu, appCpu);
    }

    private static bool IsFullscreenOrGameActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0)
            {
                return state == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN ||
                       state == QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY ||
                       state == QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE;
            }
        }
        catch { }

        return false;
    }

    private static bool IsOnBattery()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                return status.ACLineStatus == 0;
            }
        }
        catch { }

        return false;
    }

    private static bool IsUserRecentlyActive(TimeSpan idleThreshold)
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (GetLastInputInfo(ref info))
            {
                uint idleMs = (uint)Environment.TickCount - info.dwTime;
                return TimeSpan.FromMilliseconds(idleMs) < idleThreshold;
            }
        }
        catch { }

        return false;
    }
}

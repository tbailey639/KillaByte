using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using KillaByte.Core.Models;

namespace KillaByte.Core.Engine;

public sealed record GovernorStatus(
    bool ShouldPause,
    string? PauseReason,
    double SystemCpuPercent,
    double AppCpuPercent,
    double? CpuTempCelsius,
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
        catch
        {
            // Best effort on older Windows builds
        }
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
            return new GovernorStatus(true, "Paused: Fullscreen app or game is active", sysCpu, appCpu, _cachedTempC, 400);
        }

        if (settings.AutoPauseOnFullscreen && _cachedHeavyProcess is not null)
        {
            return new GovernorStatus(true, $"Paused: Watched process running ({_cachedHeavyProcess})", sysCpu, appCpu, _cachedTempC, 400);
        }

        if (settings.AutoPauseOnBattery && IsOnBattery())
        {
            return new GovernorStatus(true, "Paused: Running on battery power", sysCpu, appCpu, _cachedTempC, 400);
        }

        if (settings.AutoPauseOnThermal && _cachedTempC.HasValue && _cachedTempC.Value >= settings.MaxTemperatureCelsius)
        {
            return new GovernorStatus(true, $"Paused: High CPU temperature ({_cachedTempC.Value:F0}°C)", sysCpu, appCpu, _cachedTempC, 500);
        }

        if (settings.AutoPauseOnUserActive && IsUserRecentlyActive(TimeSpan.FromMinutes(2)))
        {
            return new GovernorStatus(true, "Paused: Waiting for user to be idle", sysCpu, appCpu, _cachedTempC, 400);
        }

        if (!isManualOverride && settings.Schedule == ScheduleMode.IdleOnly && IsUserRecentlyActive(TimeSpan.FromMinutes(2)))
        {
            return new GovernorStatus(true, "Scheduled: Waiting for idle window (or click Compress Now)", sysCpu, appCpu, _cachedTempC, 400);
        }

        // Self-monitoring CPU watchdog
        int delayMs = 5;
        if (appCpu > settings.CpuCapPercent * 1.25)
        {
            _watchdogHighCount++;
            if (_watchdogHighCount >= 3)
            {
                return new GovernorStatus(true, $"Watchdog throttled: App CPU ({appCpu:F1}%) exceeded budget ({settings.CpuCapPercent:F0}%)", sysCpu, appCpu, _cachedTempC, 300);
            }
            delayMs = 50;
        }
        else
        {
            _watchdogHighCount = 0;
        }

        if (sysCpu > 75.0)
        {
            return new GovernorStatus(true, $"Paused: System CPU is busy ({sysCpu:F0}%)", sysCpu, appCpu, _cachedTempC, 400);
        }

        return new GovernorStatus(false, null, sysCpu, appCpu, _cachedTempC, delayMs);
    }

    public string GetThermalDisplayText()
    {
        if ((DateTime.UtcNow - _lastSlowCheckUtc).TotalSeconds >= 5.0)
        {
            _cachedTempC = TryReadCpuTempCelsius();
            _lastSlowCheckUtc = DateTime.UtcNow;
        }

        return _cachedTempC.HasValue ? $"{_cachedTempC.Value:F0}°C" : "temperature unavailable";
    }

    private void RefreshSlowChecksIfNeeded(AppSettings settings, IReadOnlyCollection<string>? watchedGameProcessNames)
    {
        if ((DateTime.UtcNow - _lastSlowCheckUtc).TotalSeconds < 4.0)
        {
            return;
        }

        _lastSlowCheckUtc = DateTime.UtcNow;
        _cachedTempC = TryReadCpuTempCelsius();
        _cachedHeavyProcess = FindRunningWatchedOrUpdateProcess(settings, watchedGameProcessNames);
    }

    private static double? TryReadCpuTempCelsius()
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            double? maxC = null;
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is uint tenthsKelvin && tenthsKelvin > 2732)
                {
                    double c = (tenthsKelvin - 2732.0) / 10.0;
                    if (!maxC.HasValue || c > maxC.Value) maxC = c;
                }
            }
            return maxC;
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
                catch
                {
                    // Ignore exited processes
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore
        }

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
        catch
        {
            // Ignore
        }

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
        catch
        {
            // Ignore
        }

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
        catch
        {
            // Ignore
        }

        return false;
    }
}

namespace KillaByte.Core.Models;

public enum WofAlgorithm
{
    Xpress4K = 0,
    Lzx = 1,
    Xpress8K = 2,
    Xpress16K = 3
}

public enum CompressionPreference
{
    Auto = -1,
    Xpress4K = 0,
    Lzx = 1,
    Xpress8K = 2,
    Xpress16K = 3
}

public enum SafetyStatus
{
    Safe,
    NotRecommended,
    Unsupported
}

public enum LauncherType
{
    Steam,
    Epic,
    Gog,
    Ea,
    Ubisoft,
    BattleNet,
    XboxGamePass,
    Manual
}

public enum ScheduleMode
{
    IdleOnly,
    ManualOnly
}

public enum CloseBehavior
{
    Ask,
    MinimizeToTray,
    Exit
}

public enum DriveMediaType
{
    Unknown,
    Ssd,
    Hdd
}

public sealed class GameOverride
{
    public bool Excluded { get; set; }
    public CompressionPreference? AlgorithmOverride { get; set; }
}

public sealed class GameInfo
{
    public required string Id { get; init; }
    public required string Title { get; set; }
    public required string InstallPath { get; init; }
    public LauncherType Launcher { get; init; }
    public long SizeBytes { get; set; }
    public long CompressedSizeBytes { get; set; }
    public long ProjectedSavingsBytes { get; set; }
    public long ProjectedLzxSavingsBytes { get; set; }
    public long ActualSavedBytes { get; set; }
    public double CompressedCoveragePercent { get; set; }
    public int OfflineChangedFilesCount { get; set; }
    public DriveMediaType DriveMedia { get; set; } = DriveMediaType.Unknown;
    public int VolumeClusterSizeBytes { get; set; } = 4096;
    public SafetyStatus Safety { get; set; } = SafetyStatus.Safe;
    public string SafetyReason { get; set; } = "Ready for transparent NTFS compression.";
    public bool IsDirectStorage { get; set; }
    public bool IsProtectedPackage { get; set; }
    public bool HasAntiCheat { get; set; }
    public string? AntiCheatEngine { get; set; }
    public bool AntiCheatVerifiedSafe { get; set; }
    public bool IsAlreadyCompressed { get; set; }
    public bool HasLegacyNtfsCompression { get; set; }
    public WofAlgorithm RecommendedAlgorithm { get; set; } = WofAlgorithm.Xpress8K;
    public WofAlgorithm? CurrentAlgorithm { get; set; }
    public DateTime? LastCompressedUtc { get; set; }
    public bool NeedsRecompression { get; set; }
    public bool VerifyResetDetected { get; set; }
    public bool HasRegression { get; set; }
    public string? RegressionNote { get; set; }
    public string? CompatibilityNotes { get; set; }
    public bool IsExcluded { get; set; }
    public CompressionPreference? AlgorithmOverride { get; set; }
}

public sealed class CompressionProgress
{
    public required string GameId { get; init; }
    public required string GameTitle { get; init; }
    public string CurrentFile { get; init; } = string.Empty;
    public int ProcessedFiles { get; init; }
    public int TotalFiles { get; init; }
    public long OriginalBytesProcessed { get; init; }
    public long CompressedBytesResult { get; init; }
    public bool IsPaused { get; init; }
    public string? PauseReason { get; init; }
    public double CurrentCpuPercent { get; init; }
    public double CpuBudgetPercent { get; init; }
    public double? CpuTempCelsius { get; init; }
    public string? ThermalSource { get; init; }
    public bool IsDecompressing { get; init; }
    public bool IsAutoScheduled { get; init; }
}

public sealed class AppSettings
{
    public double CpuCapPercent { get; set; } = 10.0;
    public double IoLimitMbPerSec { get; set; } = 120.0;
    public double MaxTemperatureCelsius { get; set; } = 85.0;
    public double MinSavingsPercentSsd { get; set; } = 8.0;
    public double MinSavingsPercentHdd { get; set; } = 5.0;
    public bool AutoTuneForDriveType { get; set; } = true;
    public bool SkipExecutablesAndShaders { get; set; } = false;
    public ScheduleMode Schedule { get; set; } = ScheduleMode.IdleOnly;
    public CompressionPreference PreferredAlgorithm { get; set; } = CompressionPreference.Auto;
    public bool AutoPauseOnFullscreen { get; set; } = true;
    public bool AutoPauseOnBattery { get; set; } = true;
    public bool AutoPauseOnUserActive { get; set; } = false;
    public bool AutoPauseOnThermal { get; set; } = true;
    public bool AutoPauseOnWindowsUpdate { get; set; } = true;
    public bool CreateDesktopShortcut { get; set; } = false;
    public CloseBehavior CloseAction { get; set; } = CloseBehavior.Ask;
    public List<string> CustomLibraryPaths { get; set; } = [];
    public List<string> ExtraSkipExtensions { get; set; } = [];
    public Dictionary<string, List<string>> PerFolderSkipLists { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, GameOverride> PerGameOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ProcessWatchList { get; set; } = [];
    public string? CompatibilityFeedUrl { get; set; } = "https://raw.githubusercontent.com/tbailey639/KillaByte/main/compat-db.json";
    public bool TelemetryOptIn { get; set; } = false;
    public bool HasCompletedFirstRun { get; set; } = false;
}

public sealed class CompatibilityEntry
{
    public required string GameName { get; init; }
    public string? Version { get; init; }
    public required SafetyStatus Status { get; init; }
    public required string Notes { get; init; }
}

public sealed class GameHistoryEntry
{
    public required DateTime TimestampUtc { get; init; }
    public required string Action { get; init; }
    public WofAlgorithm? Algorithm { get; init; }
    public long SpaceSavedBytes { get; init; }
    public double? ReadThroughputMbPerSec { get; init; }
    public double? AverageReadLatencyMs { get; init; }
    public double? LaunchTimeSeconds { get; init; }
    public double? OnePercentLowFps { get; init; }
    public double? PointOnePercentLowFps { get; init; }
    public string? BenchmarkNotes { get; init; }
}

public sealed record ExtensionBreakdownItem(
    string Extension,
    int FileCount,
    long TotalBytes,
    long ProjectedSavingsBytes,
    string StatusNote);

public sealed record AuditSummary(
    int TotalFiles,
    int WofCompressedFiles,
    int LegacyCompressedFiles,
    int UncompressedFiles,
    long LogicalBytes,
    long SizeOnDiskBytes)
{
    public long SpaceSavedBytes => Math.Max(0, LogicalBytes - SizeOnDiskBytes);
    public double CoveragePercent => TotalFiles > 0 ? (double)WofCompressedFiles / TotalFiles * 100.0 : 0.0;
}

public sealed record DriveVolumeSummary(
    string Root,
    string FileSystem,
    DriveMediaType MediaType,
    int ClusterSizeBytes,
    long TotalBytes,
    long FreeBytes);

using System.Collections.Concurrent;
using System.Diagnostics;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.Core.Engine;

public sealed class CompressionJobRunner
{
    private readonly WofEngine _wof = new();
    private readonly ResourceGovernor _governor = new();
    private readonly OperationJournal _journal;
    private readonly GameHistoryStore _history;
    private readonly CalibrationStore _calibration;
    private readonly GameManifestStore _manifestStore;

    public CompressionJobRunner(
        OperationJournal journal,
        GameHistoryStore? history = null,
        CalibrationStore? calibration = null,
        GameManifestStore? manifestStore = null)
    {
        _journal = journal;
        _history = history ?? new GameHistoryStore();
        _calibration = calibration ?? new CalibrationStore();
        _manifestStore = manifestStore ?? new GameManifestStore();
    }

    public async Task RunGameJobAsync(
        GameInfo game,
        bool decompress,
        CompressionPreference preference,
        AppSettings settings,
        IProgress<CompressionProgress> progress,
        CancellationToken ct,
        bool isManualOverride = true,
        bool isAutoScheduled = false,
        IReadOnlyCollection<string>? watchedGameProcessNames = null)
    {
        if (PathSafety.IsSystemOrProtectedPath(game.InstallPath))
        {
            throw new InvalidOperationException("Cannot modify protected system folders.");
        }

        if (!decompress && !PathSafety.HasSufficientDiskSpace(game.InstallPath))
        {
            throw new InvalidOperationException("Low disk space on target drive. Free at least 256 MB before compressing.");
        }

        var mediaType = VolumeInspector.GetDriveMediaType(game.InstallPath);
        int clusterSize = VolumeInspector.GetClusterSizeBytes(game.InstallPath);
        game.DriveMedia = mediaType;
        game.VolumeClusterSizeBytes = clusterSize;

        double minSavingsPct = settings.AutoTuneForDriveType && mediaType == DriveMediaType.Hdd
            ? settings.MinSavingsPercentHdd
            : settings.MinSavingsPercentSsd;

        int maxWorkers = 1;
        if (!decompress &&
            mediaType != DriveMediaType.Hdd &&
            settings.CpuCapPercent >= 15.0)
        {
            maxWorkers = ResourceGovernor.GetAdaptiveWorkerCount(settings.CpuCapPercent);
        }

        var journalAlgo = preference == CompressionPreference.Auto
            ? WofAlgorithm.Xpress8K
            : (WofAlgorithm)(int)preference;

        var journalState = _journal.LoadJournal(game.Id);
        if (journalState is null || journalState.IsDecompressing != decompress)
        {
            journalState = new JournalState
            {
                GameId = game.Id,
                GameTitle = game.Title,
                InstallPath = game.InstallPath,
                IsDecompressing = decompress,
                Algorithm = journalAlgo
            };
        }

        settings.PerFolderSkipLists.TryGetValue(game.InstallPath, out var folderSkipExts);
        var combinedSkip = new HashSet<string>(settings.ExtraSkipExtensions, StringComparer.OrdinalIgnoreCase);
        if (folderSkipExts is not null)
        {
            foreach (var ext in folderSkipExts)
            {
                combinedSkip.Add(ext);
            }
        }

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        var files = Directory.EnumerateFiles(game.InstallPath, "*", enumOptions).ToList();
        int totalFiles = files.Count;
        int processedFiles = journalState.CompletedFiles.Count;
        long totalOriginal = 0;
        long totalResult = 0;
        long lastReportTicks = 0;
        var ioWindowStart = Stopwatch.StartNew();
        long ioWindowBytes = 0;
        var usedAlgorithms = new ConcurrentDictionary<WofAlgorithm, int>();
        int skippedLowGainCount = 0;
        var stateLock = new object();

        _journal.AppendGameLog(game.Id,
            $"{(decompress ? "Decompression" : "Compression")} started ({preference}, media={mediaType}, cluster={clusterSize}B, workers={maxWorkers}, minGain={minSavingsPct:F0}%). Files: {totalFiles}");

        var pendingFiles = files.Where(f => !journalState.CompletedFiles.Contains(f)).ToList();

        await Parallel.ForEachAsync(
            pendingFiles,
            new ParallelOptions { MaxDegreeOfParallelism = maxWorkers, CancellationToken = ct },
            async (file, token) =>
            {
                ResourceGovernor.ApplyBackgroundAndEcoQoS();

                GovernorStatus govNow;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    lock (stateLock)
                    {
                        govNow = _governor.Evaluate(settings, isManualOverride, watchedGameProcessNames);
                    }

                    if (!govNow.ShouldPause)
                    {
                        break;
                    }

                    if (govNow.PauseReason?.StartsWith("Watchdog", StringComparison.Ordinal) == true)
                    {
                        _journal.AppendGameLog(game.Id, govNow.PauseReason);
                    }

                    ReportThrottled(progress, ref lastReportTicks, stateLock, new CompressionProgress
                    {
                        GameId = game.Id,
                        GameTitle = game.Title,
                        CurrentFile = Path.GetFileName(file),
                        ProcessedFiles = Volatile.Read(ref processedFiles),
                        TotalFiles = totalFiles,
                        OriginalBytesProcessed = Interlocked.Read(ref totalOriginal),
                        CompressedBytesResult = Interlocked.Read(ref totalResult),
                        IsPaused = true,
                        PauseReason = govNow.PauseReason,
                        CurrentCpuPercent = govNow.AppCpuPercent,
                        CpuBudgetPercent = settings.CpuCapPercent,
                        CpuTempCelsius = govNow.CpuTempCelsius,
                        ThermalSource = govNow.ThermalSource,
                        IsDecompressing = decompress,
                        IsAutoScheduled = isAutoScheduled
                    }, force: true);

                    await Task.Delay(govNow.RecommendedDelayMs, token).ConfigureAwait(false);
                }

                long fileLen = 0;
                try
                {
                    fileLen = new FileInfo(PathSafety.ToExtendedLongPath(file)).Length;
                }
                catch
                {
                    Interlocked.Increment(ref processedFiles);
                    return;
                }

                if (!decompress && SmartEstimator.ShouldSkipFile(file, fileLen, combinedSkip, clusterSize, settings.SkipExecutablesAndShaders))
                {
                    Interlocked.Add(ref totalOriginal, fileLen);
                    Interlocked.Add(ref totalResult, fileLen);
                    RecordCompleted(journalState, file, stateLock, ref processedFiles, _journal);
                    return;
                }

                FileSampleMetrics? sampleMetrics = null;
                if (!decompress && fileLen >= 256 * 1024 && minSavingsPct > 0)
                {
                    sampleMetrics = await SmartEstimator.ProbeFileMultiOffsetAsync(file, fileLen, token).ConfigureAwait(false);
                    if (!SmartEstimator.IsWorthCompressing(sampleMetrics, minSavingsPct, fileLen))
                    {
                        Interlocked.Increment(ref skippedLowGainCount);
                        Interlocked.Add(ref totalOriginal, fileLen);
                        Interlocked.Add(ref totalResult, fileLen);
                        RecordCompleted(journalState, file, stateLock, ref processedFiles, _journal);
                        return;
                    }
                }

                WofAlgorithm chosenAlgo = SmartEstimator.RecommendAlgorithmForFile(file, fileLen, preference, sampleMetrics);
                FileOperationResult res = decompress
                    ? await _wof.DecompressFileAsync(file, token).ConfigureAwait(false)
                    : await _wof.CompressFileAsync(file, chosenAlgo, token).ConfigureAwait(false);

                // Post-compression worth-it check on large files to avoid negligible gain overhead
                if (!decompress &&
                    res.Outcome == FileCompressionOutcome.Compressed &&
                    fileLen >= 5L * 1024 * 1024 &&
                    minSavingsPct > 0)
                {
                    long savedBytes = res.OriginalSize - res.SizeOnDisk;
                    double actualPct = fileLen > 0 ? (double)savedBytes / fileLen * 100.0 : 0;
                    bool hugeMeaningfulGain = fileLen >= 100L * 1024 * 1024 && savedBytes >= 50L * 1024 * 1024;
                    if (!hugeMeaningfulGain && actualPct < minSavingsPct * 0.5)
                    {
                        await _wof.DecompressFileAsync(file, token).ConfigureAwait(false);
                        Interlocked.Increment(ref skippedLowGainCount);
                        res = new FileOperationResult(FileCompressionOutcome.SkippedLowGain, res.OriginalSize, res.OriginalSize);
                    }
                }

                if (!decompress && res.Outcome == FileCompressionOutcome.Compressed)
                {
                    usedAlgorithms.AddOrUpdate(chosenAlgo, 1, (_, cur) => cur + 1);
                }

                Interlocked.Add(ref totalOriginal, res.OriginalSize);
                Interlocked.Add(ref totalResult, res.SizeOnDisk);
                RecordCompleted(journalState, file, stateLock, ref processedFiles, _journal);

                // Disk I/O throttling
                if (settings.IoLimitMbPerSec > 0 && res.OriginalSize > 0)
                {
                    int ioSleepMs = 0;
                    lock (stateLock)
                    {
                        ioWindowBytes += res.OriginalSize;
                        double targetSeconds = ioWindowBytes / (settings.IoLimitMbPerSec * 1024.0 * 1024.0);
                        double elapsedSeconds = ioWindowStart.Elapsed.TotalSeconds;
                        if (targetSeconds > elapsedSeconds)
                        {
                            ioSleepMs = (int)Math.Clamp((targetSeconds - elapsedSeconds) * 1000.0, 5, 500);
                        }
                        if (ioWindowStart.Elapsed.TotalSeconds >= 2.0)
                        {
                            ioWindowStart.Restart();
                            ioWindowBytes = 0;
                        }
                    }

                    if (ioSleepMs > 0)
                    {
                        await Task.Delay(ioSleepMs, token).ConfigureAwait(false);
                    }
                }

                ReportThrottled(progress, ref lastReportTicks, stateLock, new CompressionProgress
                {
                    GameId = game.Id,
                    GameTitle = game.Title,
                    CurrentFile = Path.GetFileName(file),
                    ProcessedFiles = Volatile.Read(ref processedFiles),
                    TotalFiles = totalFiles,
                    OriginalBytesProcessed = Interlocked.Read(ref totalOriginal),
                    CompressedBytesResult = Interlocked.Read(ref totalResult),
                    IsPaused = false,
                    CurrentCpuPercent = govNow.AppCpuPercent,
                    CpuBudgetPercent = settings.CpuCapPercent,
                    CpuTempCelsius = govNow.CpuTempCelsius,
                    ThermalSource = govNow.ThermalSource,
                    IsDecompressing = decompress,
                    IsAutoScheduled = isAutoScheduled
                });

                await Task.Delay(govNow.RecommendedDelayMs, token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        _journal.ClearJournal(game.Id);
        long saved = Math.Max(0, totalOriginal - totalResult);
        var dominantAlgo = usedAlgorithms.Count > 0
            ? usedAlgorithms.OrderByDescending(kv => kv.Value).First().Key
            : journalAlgo;

        if (!decompress && game.ProjectedSavingsBytes > 0 && saved > 0)
        {
            _calibration.RecordActualVsProjected(dominantAlgo, game.ProjectedSavingsBytes, saved);
        }

        if (decompress)
        {
            _manifestStore.ClearManifest(game.Id);
            game.ActualSavedBytes = 0;
            game.CompressedCoveragePercent = 0;
        }
        else
        {
            _manifestStore.SavePostCompressionManifest(game.Id, game.InstallPath);
            var audit = await CompressionAudit.AuditGameAsync(game.InstallPath, ct).ConfigureAwait(false);
            game.ActualSavedBytes = audit.SpaceSavedBytes;
            game.CompressedCoveragePercent = audit.CoveragePercent;
            game.HasLegacyNtfsCompression = audit.LegacyCompressedFiles > 0;
        }

        _journal.AppendGameLog(game.Id,
            $"{(decompress ? "Decompression" : "Compression")} completed. Processed {processedFiles}/{totalFiles} files, skippedLowGain={skippedLowGainCount}. Saved: {saved} bytes.");

        _history.AppendEntry(game.Id, new GameHistoryEntry
        {
            TimestampUtc = DateTime.UtcNow,
            Action = decompress ? "Decompress" : "Compress",
            Algorithm = decompress ? null : dominantAlgo,
            SpaceSavedBytes = saved
        });

        game.IsAlreadyCompressed = !decompress;
        game.CurrentAlgorithm = decompress ? null : dominantAlgo;
        game.LastCompressedUtc = DateTime.UtcNow;
        game.NeedsRecompression = false;
        game.VerifyResetDetected = false;
        game.OfflineChangedFilesCount = 0;
        if (!decompress && totalResult > 0)
        {
            game.CompressedSizeBytes = totalResult;
        }

        // Guarantee final 100% progress event arrives after all worker iterations
        progress.Report(new CompressionProgress
        {
            GameId = game.Id,
            GameTitle = game.Title,
            CurrentFile = string.Empty,
            ProcessedFiles = totalFiles,
            TotalFiles = totalFiles,
            OriginalBytesProcessed = totalOriginal,
            CompressedBytesResult = totalResult,
            IsPaused = false,
            CurrentCpuPercent = 0,
            CpuBudgetPercent = settings.CpuCapPercent,
            IsDecompressing = decompress,
            IsAutoScheduled = isAutoScheduled
        });
    }

    private static void RecordCompleted(
        JournalState state,
        string file,
        object stateLock,
        ref int processedFiles,
        OperationJournal journal)
    {
        lock (stateLock)
        {
            state.CompletedFiles.Add(file);
            processedFiles++;
            if (processedFiles % 25 == 0)
            {
                journal.SaveJournal(state);
            }
        }
    }

    private static void ReportThrottled(
        IProgress<CompressionProgress> progress,
        ref long lastReportTicks,
        object stateLock,
        CompressionProgress value,
        bool force = false)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        bool shouldSend = false;
        lock (stateLock)
        {
            if (force || (nowTicks - lastReportTicks) >= TimeSpan.FromMilliseconds(150).Ticks)
            {
                lastReportTicks = nowTicks;
                shouldSend = true;
            }
        }
        if (shouldSend)
        {
            progress.Report(value);
        }
    }
}

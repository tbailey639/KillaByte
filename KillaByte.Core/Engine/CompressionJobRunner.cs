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

    public CompressionJobRunner(
        OperationJournal journal,
        GameHistoryStore? history = null,
        CalibrationStore? calibration = null)
    {
        _journal = journal;
        _history = history ?? new GameHistoryStore();
        _calibration = calibration ?? new CalibrationStore();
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
        var lastReport = DateTime.MinValue;
        var ioWindowStart = Stopwatch.StartNew();
        long ioWindowBytes = 0;
        var usedAlgorithms = new Dictionary<WofAlgorithm, int>();

        _journal.AppendGameLog(game.Id, $"{(decompress ? "Decompression" : "Compression")} started ({preference}, manualOverride={isManualOverride}, autoScheduled={isAutoScheduled}). Total files: {totalFiles}");

        await Task.Run(async () =>
        {
            ResourceGovernor.ApplyBackgroundAndEcoQoS();

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                if (journalState.CompletedFiles.Contains(file))
                {
                    continue;
                }

                GovernorStatus govNow;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    govNow = _governor.Evaluate(settings, isManualOverride, watchedGameProcessNames);
                    if (!govNow.ShouldPause)
                    {
                        break;
                    }

                    if (govNow.PauseReason?.StartsWith("Watchdog", StringComparison.Ordinal) == true)
                    {
                        _journal.AppendGameLog(game.Id, govNow.PauseReason);
                    }

                    ReportThrottled(progress, ref lastReport, new CompressionProgress
                    {
                        GameId = game.Id,
                        GameTitle = game.Title,
                        CurrentFile = Path.GetFileName(file),
                        ProcessedFiles = processedFiles,
                        TotalFiles = totalFiles,
                        OriginalBytesProcessed = totalOriginal,
                        CompressedBytesResult = totalResult,
                        IsPaused = true,
                        PauseReason = govNow.PauseReason,
                        CurrentCpuPercent = govNow.AppCpuPercent,
                        CpuBudgetPercent = settings.CpuCapPercent,
                        CpuTempCelsius = govNow.CpuTempCelsius,
                        IsDecompressing = decompress,
                        IsAutoScheduled = isAutoScheduled
                    }, force: true);

                    await Task.Delay(govNow.RecommendedDelayMs, ct).ConfigureAwait(false);
                }

                long fileLen = 0;
                try
                {
                    fileLen = new FileInfo(PathSafety.ToExtendedLongPath(file)).Length;
                }
                catch
                {
                    processedFiles++;
                    continue;
                }

                if (!decompress && SmartEstimator.ShouldSkipFile(file, fileLen, combinedSkip))
                {
                    totalOriginal += fileLen;
                    totalResult += fileLen;
                    journalState.CompletedFiles.Add(file);
                    processedFiles++;
                    continue;
                }

                WofAlgorithm chosenAlgo = SmartEstimator.RecommendAlgorithmForFile(file, fileLen, preference);
                FileOperationResult res = decompress
                    ? await _wof.DecompressFileAsync(file, ct).ConfigureAwait(false)
                    : await _wof.CompressFileAsync(file, chosenAlgo, ct).ConfigureAwait(false);

                if (!decompress && res.Outcome == FileCompressionOutcome.Compressed)
                {
                    usedAlgorithms[chosenAlgo] = usedAlgorithms.GetValueOrDefault(chosenAlgo) + 1;
                }

                totalOriginal += res.OriginalSize;
                totalResult += res.SizeOnDisk;
                ioWindowBytes += res.OriginalSize;
                journalState.CompletedFiles.Add(file);
                processedFiles++;

                if (processedFiles % 25 == 0)
                {
                    _journal.SaveJournal(journalState);
                }

                if (settings.IoLimitMbPerSec > 0 && ioWindowBytes > 0)
                {
                    double targetSeconds = ioWindowBytes / (settings.IoLimitMbPerSec * 1024.0 * 1024.0);
                    double elapsedSeconds = ioWindowStart.Elapsed.TotalSeconds;
                    if (targetSeconds > elapsedSeconds)
                    {
                        int ioSleepMs = (int)Math.Clamp((targetSeconds - elapsedSeconds) * 1000.0, 5, 500);
                        await Task.Delay(ioSleepMs, ct).ConfigureAwait(false);
                    }

                    if (ioWindowStart.Elapsed.TotalSeconds >= 2.0)
                    {
                        ioWindowStart.Restart();
                        ioWindowBytes = 0;
                    }
                }

                ReportThrottled(progress, ref lastReport, new CompressionProgress
                {
                    GameId = game.Id,
                    GameTitle = game.Title,
                    CurrentFile = Path.GetFileName(file),
                    ProcessedFiles = processedFiles,
                    TotalFiles = totalFiles,
                    OriginalBytesProcessed = totalOriginal,
                    CompressedBytesResult = totalResult,
                    IsPaused = false,
                    CurrentCpuPercent = govNow.AppCpuPercent,
                    CpuBudgetPercent = settings.CpuCapPercent,
                    CpuTempCelsius = govNow.CpuTempCelsius,
                    IsDecompressing = decompress,
                    IsAutoScheduled = isAutoScheduled
                });

                await Task.Delay(govNow.RecommendedDelayMs, ct).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        _journal.ClearJournal(game.Id);
        long saved = Math.Max(0, totalOriginal - totalResult);
        var dominantAlgo = usedAlgorithms.Count > 0
            ? usedAlgorithms.OrderByDescending(kv => kv.Value).First().Key
            : journalAlgo;

        if (!decompress && game.ProjectedSavingsBytes > 0 && saved > 0)
        {
            _calibration.RecordActualVsProjected(dominantAlgo, game.ProjectedSavingsBytes, saved);
        }

        _journal.AppendGameLog(game.Id, $"{(decompress ? "Decompression" : "Compression")} completed. Processed {processedFiles}/{totalFiles} files. Saved: {saved} bytes.");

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
        if (!decompress && totalResult > 0)
        {
            game.CompressedSizeBytes = totalResult;
        }
    }

    private static void ReportThrottled(
        IProgress<CompressionProgress> progress,
        ref DateTime lastReport,
        CompressionProgress value,
        bool force = false)
    {
        var now = DateTime.UtcNow;
        if (force || (now - lastReport).TotalMilliseconds >= 150)
        {
            lastReport = now;
            progress.Report(value);
        }
    }
}

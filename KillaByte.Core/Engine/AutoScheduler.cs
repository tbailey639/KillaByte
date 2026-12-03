using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.Core.Engine;

public sealed class AutoScheduler
{
    private readonly CompressionJobRunner _runner;
    private readonly GameHistoryStore _history;
    private readonly OperationJournal _journal;
    private readonly ResourceGovernor _governor = new();

    public AutoScheduler(
        CompressionJobRunner runner,
        GameHistoryStore history,
        OperationJournal journal)
    {
        _runner = runner;
        _history = history;
        _journal = journal;
    }

    public static bool IsEligibleForAuto(GameInfo game) =>
        game.Safety == SafetyStatus.Safe &&
        !game.IsExcluded &&
        !game.IsDirectStorage &&
        !game.IsProtectedPackage &&
        !game.HasRegression &&
        (!game.IsAlreadyCompressed || game.NeedsRecompression) &&
        !WofEngine.RequiresElevationForFolder(game.InstallPath);

    public async Task<GameInfo?> TryRunNextIdleGameAsync(
        IEnumerable<GameInfo> games,
        AppSettings settings,
        bool inSafeMode,
        IProgress<CompressionProgress> progress,
        IReadOnlyCollection<string> watchedGameExes,
        CancellationToken ct)
    {
        if (inSafeMode || settings.Schedule != ScheduleMode.IdleOnly)
        {
            return null;
        }

        var gov = _governor.Evaluate(settings, isManualOverride: false, watchedGameExes);
        if (gov.ShouldPause)
        {
            return null;
        }

        var target = games.FirstOrDefault(IsEligibleForAuto);
        if (target is null)
        {
            return null;
        }

        var pref = target.AlgorithmOverride ?? settings.PreferredAlgorithm;

        // Safeguard 1: Benchmark BEFORE compressing
        _journal.AppendGameLog(target.Id, "Auto-schedule: running pre-compression baseline benchmark.");
        var beforeBench = await BenchmarkRunner.RunReadBenchmarkAsync(target.InstallPath, ct).ConfigureAwait(false);
        var beforeEntry = new GameHistoryEntry
        {
            TimestampUtc = DateTime.UtcNow,
            Action = "Benchmark",
            ReadThroughputMbPerSec = beforeBench.ReadThroughputMbPerSec,
            AverageReadLatencyMs = beforeBench.AverageReadLatencyMs,
            BenchmarkNotes = $"Auto baseline: {beforeBench.ReadThroughputMbPerSec:F1} MB/s"
        };
        _history.AppendEntry(target.Id, beforeEntry);

        // Safeguard 2: Compress respecting ALL governor pauses (isManualOverride: false)
        await _runner.RunGameJobAsync(
            target,
            decompress: false,
            pref,
            settings,
            progress,
            ct,
            isManualOverride: false,
            isAutoScheduled: true,
            watchedGameProcessNames: watchedGameExes).ConfigureAwait(false);

        // Safeguard 3: Benchmark AFTER compressing and auto-rollback on regression
        var afterBench = await BenchmarkRunner.RunReadBenchmarkAsync(target.InstallPath, ct).ConfigureAwait(false);
        var (hasRegression, regNote) = BenchmarkRunner.EvaluateRegression(beforeEntry, afterBench);
        _history.AppendEntry(target.Id, new GameHistoryEntry
        {
            TimestampUtc = DateTime.UtcNow,
            Action = "Benchmark",
            ReadThroughputMbPerSec = afterBench.ReadThroughputMbPerSec,
            AverageReadLatencyMs = afterBench.AverageReadLatencyMs,
            BenchmarkNotes = $"Auto post-compress: {afterBench.ReadThroughputMbPerSec:F1} MB/s"
        });

        if (hasRegression)
        {
            target.HasRegression = true;
            target.RegressionNote = regNote;
            _journal.AppendGameLog(target.Id, $"Auto-schedule detected regression ({regNote}). Automatically rolling back.");
            await _runner.RunGameJobAsync(
                target,
                decompress: true,
                pref,
                settings,
                progress,
                ct,
                isManualOverride: false,
                isAutoScheduled: true,
                watchedGameProcessNames: watchedGameExes).ConfigureAwait(false);
        }

        return target;
    }
}

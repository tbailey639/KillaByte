using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KillaByte.App.Resources;
using KillaByte.Core.Engine;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;
using KillaByte.Core.Scanner;
using Microsoft.Win32;

namespace KillaByte.App;

public sealed class GameRowViewModel
{
    public required GameInfo Model { get; init; }
    public string Title => Model.Title;

    public string LauncherDisplay
    {
        get
        {
            var media = Model.DriveMedia != DriveMediaType.Unknown ? $" · {Model.DriveMedia}" : "";
            var pin = Model.AlgorithmOverride.HasValue ? $" · Pin: {Model.AlgorithmOverride}" : "";
            return $"{Model.Launcher}{media}{pin}";
        }
    }

    public string SizeDisplay => FormatBytes(Model.SizeBytes);

    public string ProjectedSavingDisplay
    {
        get
        {
            if (Model.Safety == SafetyStatus.Unsupported) return "—";
            if (Model.IsExcluded) return "Excluded";
            if (Model.IsAlreadyCompressed)
            {
                return Model.ActualSavedBytes > 0
                    ? $"Saved {FormatBytes(Model.ActualSavedBytes)}"
                    : "Compressed";
            }
            return $"~{FormatBytes(Model.ProjectedSavingsBytes)}";
        }
    }

    public string ProjectedLzxNote
    {
        get
        {
            if (Model.Safety == SafetyStatus.Unsupported || Model.IsExcluded || Model.IsAlreadyCompressed)
                return string.Empty;
            if (Model.ProjectedLzxSavingsBytes > Model.ProjectedSavingsBytes * 1.12)
                return $"LZX: ~{FormatBytes(Model.ProjectedLzxSavingsBytes)}";
            return string.Empty;
        }
    }

    public Visibility HasLzxNoteVisibility =>
        string.IsNullOrEmpty(ProjectedLzxNote) ? Visibility.Collapsed : Visibility.Visible;

    public string SafetyIcon => Model.IsExcluded ? "⊘" : Model.Safety switch
    {
        SafetyStatus.Safe => Model.NeedsRecompression ? "↻" : "✓",
        SafetyStatus.NotRecommended => "⚠",
        SafetyStatus.Unsupported => "✕",
        _ => "•"
    };

    public string SafetyLabel
    {
        get
        {
            if (Model.IsExcluded) return "Excluded by user";
            return Model.Safety switch
            {
                SafetyStatus.Safe when Model.OfflineChangedFilesCount > 0 =>
                    $"{Model.OfflineChangedFilesCount} files changed since compression",
                SafetyStatus.Safe when Model.NeedsRecompression => "Patch/Verify detected · Recompress suggested",
                SafetyStatus.Safe when Model.HasRegression => "Benchmark regression detected · Consider Undo",
                SafetyStatus.Safe when Model.IsAlreadyCompressed => $"Safe · Compressed ({Model.CurrentAlgorithm})",
                SafetyStatus.Safe when Model.AntiCheatVerifiedSafe => $"Safe · Verified ({Model.AntiCheatEngine})",
                SafetyStatus.Safe => "Safe",
                SafetyStatus.NotRecommended when Model.IsDirectStorage => "Not recommended (DirectStorage)",
                SafetyStatus.NotRecommended when Model.HasAntiCheat => $"Not recommended ({Model.AntiCheatEngine})",
                SafetyStatus.NotRecommended => "Not recommended",
                SafetyStatus.Unsupported => "Unsupported",
                _ => "Unknown"
            };
        }
    }

    public string SafetyReason => Model.SafetyReason;
    public string PrimaryActionText => Model.IsAlreadyCompressed ? "Decompress / Undo" : "Compress Now";
    public bool CanRunPrimaryAction => Model.Safety != SafetyStatus.Unsupported && !Model.IsExcluded;

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int i = 0;
        double val = bytes;
        while (val >= 1024 && i < units.Length - 1)
        {
            val /= 1024;
            i++;
        }
        return $"{val:F1} {units[i]}";
    }
}

public partial class MainWindow : Window
{
    private readonly List<GameRowViewModel> _allGames = [];
    private readonly ObservableCollection<GameRowViewModel> _games = [];
    private readonly OperationJournal _journal = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly GameHistoryStore _historyStore = new();
    private readonly CalibrationStore _calibrationStore = new();
    private readonly GameManifestStore _manifestStore = new();
    private readonly CompatibilityDatabase _compatDb = new();
    private readonly GameScanner _scanner = new();
    private readonly UpdateWatcher _updateWatcher = new();
    private readonly ResourceGovernor _statusGovernor = new();
    private readonly CompressionJobRunner _runner;
    private readonly AutoScheduler _autoScheduler;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _idleTimer;
    private readonly TrayIconManager _trayManager;
    private IReadOnlyCollection<string> _watchedGameExes = [];
    private CancellationTokenSource? _activeCts;
    private bool _inSafeMode;
    private bool _isMinimized;
    private bool _allowExit;
    private bool _initializingFilters = true;
    private volatile bool _isJobActive;

    public MainWindow()
    {
        InitializeComponent();
        _settings = _settingsStore.Load();
        _runner = new CompressionJobRunner(_journal, _historyStore, _calibrationStore, _manifestStore);
        _autoScheduler = new AutoScheduler(_runner, _historyStore, _journal);
        _trayManager = new TrayIconManager(
            onOpenRequested: () => Dispatcher.Invoke(RestoreFromTray),
            onExitRequested: () => Dispatcher.Invoke(ExitFromTray));
        GamesListView.ItemsSource = _games;

        FilterCombo.ItemsSource = new[] { "All Games", "Safe Only", "Compressed", "Not Recommended", "Needs Recompression", "Excluded" };
        FilterCombo.SelectedIndex = 0;
        SortCombo.ItemsSource = new[] { "Sort: Name", "Sort: Size", "Sort: Est. Saving", "Sort: Space Saved" };
        SortCombo.SelectedIndex = 0;
        _initializingFilters = false;

        if (_settings.HasCompletedFirstRun)
        {
            FirstRunBanner.Visibility = Visibility.Collapsed;
        }

        if (_journal.DidCrashLastRun())
        {
            _inSafeMode = true;
            SafeModeBanner.Visibility = Visibility.Visible;
        }

        UpdateIdleStatusBar();
        _journal.MarkAppStarted();

        _updateWatcher.GameFilesChanged += (game, changedFile) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                ApplyFilters();
                _trayManager.NotifyInfo("Patch / Verify Detected", $"{game.Title}: {Path.GetFileName(changedFile)} modified.");
                ShowInlineMessage($"Game update or launcher 'verify files' modified uncompressed files in {game.Title} ({Path.GetFileName(changedFile)}). Recompression suggested.");
            });
        };

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _idleTimer.Tick += async (_, _) => await TryAutoScheduleTickAsync();
        _idleTimer.Start();

        StateChanged += (_, _) => _isMinimized = WindowState == WindowState.Minimized;
        Closing += MainWindow_Closing;

        Closed += (_, _) =>
        {
            _idleTimer.Stop();
            _trayManager.Dispose();
            _updateWatcher.Dispose();
            _journal.MarkAppCleanExit();
        };

        Loaded += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_settings.CompatibilityFeedUrl))
            {
                await _compatDb.RefreshRemoteAsync(_settings.CompatibilityFeedUrl, CancellationToken.None);
            }
            await ScanLibrariesAsync();
        };
    }

    private void UpdateIdleStatusBar()
    {
        var temp = _statusGovernor.GetThermalDisplayText();
        var sched = _inSafeMode
            ? "Safe Mode"
            : _settings.Schedule == ScheduleMode.IdleOnly ? "Auto (Idle)" : "Manual";
        LiveStatusText.Text = $"{sched} · Budget: {_settings.CpuCapPercent:F0}% · Temp: {temp}";
    }

    private void UpdateSummaryStrip()
    {
        long totalSaved = _allGames.Sum(g => Math.Max(0, g.Model.ActualSavedBytes));
        int compressedCount = _allGames.Count(g => g.Model.IsAlreadyCompressed);
        var volumes = VolumeInspector.GetFixedNtfsVolumes()
            .Select(v => $"{v.Root.TrimEnd('\\')} {GameRowViewModel.FormatBytes(v.FreeBytes)} free ({v.MediaType})");

        SummaryStripText.Text = $"Total Saved: {GameRowViewModel.FormatBytes(totalSaved)} across {compressedCount} games · {string.Join(" | ", volumes)}";
    }

    private void FilterChanged(object sender, EventArgs e)
    {
        if (!_initializingFilters)
        {
            ApplyFilters();
        }
    }

    private void ApplyFilters()
    {
        var query = SearchBox?.Text?.Trim() ?? string.Empty;
        var filter = FilterCombo?.SelectedItem as string ?? "All Games";
        var sort = SortCombo?.SelectedItem as string ?? "Sort: Name";

        IEnumerable<GameRowViewModel> filtered = _allGames;

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(g => g.Title.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        filtered = filter switch
        {
            "Safe Only" => filtered.Where(g => g.Model.Safety == SafetyStatus.Safe && !g.Model.IsExcluded),
            "Compressed" => filtered.Where(g => g.Model.IsAlreadyCompressed),
            "Not Recommended" => filtered.Where(g => g.Model.Safety == SafetyStatus.NotRecommended),
            "Needs Recompression" => filtered.Where(g => g.Model.NeedsRecompression),
            "Excluded" => filtered.Where(g => g.Model.IsExcluded),
            _ => filtered
        };

        filtered = sort switch
        {
            "Sort: Size" => filtered.OrderByDescending(g => g.Model.SizeBytes),
            "Sort: Est. Saving" => filtered.OrderByDescending(g => g.Model.ProjectedSavingsBytes),
            "Sort: Space Saved" => filtered.OrderByDescending(g => g.Model.ActualSavedBytes),
            _ => filtered.OrderBy(g => g.Title)
        };

        _games.Clear();
        foreach (var row in filtered)
        {
            _games.Add(row);
        }
        UpdateSummaryStrip();
    }

    private async Task TryAutoScheduleTickAsync()
    {
        if (!_isMinimized && _activeCts is null)
        {
            UpdateIdleStatusBar();
        }

        if (_inSafeMode || _settings.Schedule != ScheduleMode.IdleOnly || _activeCts is not null || _allGames.Count == 0)
        {
            return;
        }

        _activeCts = new CancellationTokenSource();
        _isJobActive = true;
        CancelJobButton.IsEnabled = true;

        var progress = CreateProgressReporter();
        try
        {
            var processed = await _autoScheduler.TryRunNextIdleGameAsync(
                _allGames.Select(x => x.Model).ToList(),
                _settings,
                _inSafeMode,
                progress,
                _watchedGameExes,
                _activeCts.Token);

            _isJobActive = false;
            if (processed is not null)
            {
                _updateWatcher.WatchGames(_allGames.Select(x => x.Model));
                ApplyFilters();
                var summary = processed.HasRegression
                    ? $"Auto-rolled back {processed.Title} due to benchmark regression"
                    : $"Auto-compressed {processed.Title} (saved {GameRowViewModel.FormatBytes(processed.ActualSavedBytes)})";
                JobProgressBar.Value = 100;
                ProgressTitleText.Text = summary;
                ProgressDetailText.Text = "100% · Complete";
                _trayManager.NotifyInfo("KillaByte Idle Compression", summary);
                UpdateIdleStatusBar();
            }
        }
        catch (OperationCanceledException)
        {
            _isJobActive = false;
            JobProgressBar.Value = 0;
            ProgressTitleText.Text = "Auto-compression paused/cancelled (progress saved)";
            ProgressDetailText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            _isJobActive = false;
            JobProgressBar.Value = 0;
            ProgressDetailText.Text = "Stopped";
            ShowInlineMessage($"Auto-scheduler stopped: {ex.Message}");
        }
        finally
        {
            _isJobActive = false;
            _activeCts.Dispose();
            _activeCts = null;
            CancelJobButton.IsEnabled = false;
            _trayManager.UpdateTooltip("KillaByte - Background Game Compression");
        }
    }

    private async Task ScanLibrariesAsync()
    {
        ScanButton.IsEnabled = false;
        ProgressTitleText.Text = Strings.ScanningStatus;
        JobProgressBar.IsIndeterminate = true;

        try
        {
            var found = await Task.Run(() =>
                _scanner.ScanAllLibraries(_settings.CustomLibraryPaths, _compatDb, _historyStore, _settings, _manifestStore));
            _watchedGameExes = await Task.Run(() => GameScanner.CollectGameExecutableNames(found));

            _allGames.Clear();
            foreach (var g in found.OrderBy(x => x.Title))
            {
                _allGames.Add(new GameRowViewModel { Model = g });
            }

            _updateWatcher.WatchGames(found);
            ApplyFilters();

            await Task.Run(async () =>
            {
                foreach (var row in _allGames.ToList())
                {
                    if (row.Model.Safety == SafetyStatus.Unsupported) continue;
                    _settings.PerFolderSkipLists.TryGetValue(row.Model.InstallPath, out var folderSkip);
                    var combined = _settings.ExtraSkipExtensions.Concat(folderSkip ?? []).ToList();
                    var pref = row.Model.AlgorithmOverride ?? _settings.PreferredAlgorithm;
                    double minPct = _settings.AutoTuneForDriveType && row.Model.DriveMedia == DriveMediaType.Hdd
                        ? _settings.MinSavingsPercentHdd
                        : _settings.MinSavingsPercentSsd;

                    var est = await SmartEstimator.EstimateGameSavingsAsync(
                        row.Model.InstallPath,
                        pref,
                        combined,
                        CancellationToken.None,
                        _calibrationStore,
                        minPct,
                        _settings.SkipExecutablesAndShaders);

                    row.Model.SizeBytes = est.TotalSizeBytes;
                    row.Model.ProjectedSavingsBytes = est.ProjectedSavingsBytes;
                    row.Model.ProjectedLzxSavingsBytes = est.ProjectedLzxSavingsBytes;

                    if (row.Model.IsAlreadyCompressed)
                    {
                        var audit = await CompressionAudit.AuditGameAsync(row.Model.InstallPath, CancellationToken.None);
                        row.Model.ActualSavedBytes = audit.SpaceSavedBytes;
                        row.Model.CompressedCoveragePercent = audit.CoveragePercent;
                    }
                }
            });

            ApplyFilters();
            ProgressTitleText.Text = $"{Strings.ReadyStatus} · {_allGames.Count} games found";
            UpdateIdleStatusBar();
        }
        catch (Exception ex)
        {
            ShowInlineMessage($"Scan failed: {ex.Message}");
        }
        finally
        {
            JobProgressBar.IsIndeterminate = false;
            JobProgressBar.Value = 0;
            ScanButton.IsEnabled = true;
        }
    }

    private Progress<CompressionProgress> CreateProgressReporter() => new(p =>
    {
        if (!_isJobActive) return;

        double pct = p.TotalFiles > 0 ? (double)p.ProcessedFiles / p.TotalFiles * 100.0 : 0;
        _trayManager.UpdateTooltip($"KillaByte - {p.GameTitle} ({pct:F0}%)");

        if (_isMinimized) return;

        JobProgressBar.Value = pct;
        var modeTag = p.IsAutoScheduled ? "[Auto] " : "";
        ProgressTitleText.Text = $"{modeTag}{(p.IsDecompressing ? "Decompressing" : "Compressing")} {p.GameTitle}: {p.CurrentFile}";
        ProgressDetailText.Text = $"{p.ProcessedFiles}/{p.TotalFiles} files ({pct:F0}%)";
        var tempText = p.CpuTempCelsius.HasValue ? $"{p.CpuTempCelsius.Value:F0}°C" : "temperature unavailable";

        if (p.IsPaused)
        {
            StatusIconText.Text = "⏸";
            LiveStatusText.Text = $"{p.PauseReason ?? "Paused"} · Temp: {tempText}";
        }
        else
        {
            StatusIconText.Text = "●";
            LiveStatusText.Text = $"Running · App CPU: {p.CurrentCpuPercent:F1}% / {p.CpuBudgetPercent:F0}% · Temp: {tempText}";
        }
    });

    private async void ScanButton_Click(object sender, RoutedEventArgs e) => await ScanLibrariesAsync();

    private async void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select a game folder" };
        if (dialog.ShowDialog() == true)
        {
            if (PathSafety.IsSystemOrProtectedPath(dialog.FolderName))
            {
                ShowInlineMessage("System and WindowsApps folders cannot be added.");
                return;
            }

            if (!_settings.CustomLibraryPaths.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase))
            {
                _settings.CustomLibraryPaths.Add(dialog.FolderName);
                _settingsStore.Save(_settings);
            }

            await ScanLibrariesAsync();
        }
    }

    private async void CompressAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeCts is not null)
        {
            ShowInlineMessage("Another compression or decompression job is already running.");
            return;
        }

        var targets = _allGames
            .Select(r => r.Model)
            .Where(g => g.Safety == SafetyStatus.Safe && !g.IsExcluded && (!g.IsAlreadyCompressed || g.NeedsRecompression))
            .ToList();

        if (targets.Count == 0)
        {
            ShowInlineMessage("No uncompressed Safe games are waiting in the queue.");
            return;
        }

        _activeCts = new CancellationTokenSource();
        _isJobActive = true;
        CancelJobButton.IsEnabled = true;
        ProgressDetailText.Text = "Starting batch...";
        var progress = CreateProgressReporter();
        int completed = 0;

        try
        {
            foreach (var game in targets)
            {
                if (WofEngine.RequiresElevationForFolder(game.InstallPath))
                {
                    continue;
                }

                var pref = game.AlgorithmOverride ?? _settings.PreferredAlgorithm;
                await _runner.RunGameJobAsync(
                    game, false, pref, _settings, progress, _activeCts.Token,
                    isManualOverride: true, isAutoScheduled: false, watchedGameProcessNames: _watchedGameExes);
                completed++;
                ApplyFilters();
            }

            _isJobActive = false;
            _updateWatcher.WatchGames(_allGames.Select(x => x.Model));
            JobProgressBar.Value = 100;
            ProgressTitleText.Text = $"Batch finished · Compressed {completed} Safe game(s)";
            ProgressDetailText.Text = "100% · Complete";
            _trayManager.NotifyInfo("Batch Complete", $"Compressed {completed} Safe game(s).");
            UpdateIdleStatusBar();
        }
        catch (OperationCanceledException)
        {
            _isJobActive = false;
            JobProgressBar.Value = 0;
            ProgressTitleText.Text = "Batch cancelled (progress saved for resume)";
            ProgressDetailText.Text = "Cancelled";
            UpdateIdleStatusBar();
        }
        catch (Exception ex)
        {
            _isJobActive = false;
            JobProgressBar.Value = 0;
            ProgressDetailText.Text = "Stopped";
            ShowInlineMessage($"Batch stopped: {ex.Message}");
        }
        finally
        {
            _isJobActive = false;
            _activeCts.Dispose();
            _activeCts = null;
            CancelJobButton.IsEnabled = false;
            _trayManager.UpdateTooltip("KillaByte - Background Game Compression");
        }
    }

    private async void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameRowViewModel row }) return;
        if (_activeCts is not null)
        {
            ShowInlineMessage("Another compression or decompression job is already running.");
            return;
        }

        bool decompress = row.Model.IsAlreadyCompressed;
        if (!decompress && row.Model.IsDirectStorage)
        {
            var confirm = MessageBox.Show(
                $"{row.Title} uses DirectStorage. Microsoft advises against NTFS compression for DirectStorage games because it can hurt streaming performance.\n\nDo you still want to compress it?",
                Strings.DirectStorageWarningTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }
        else if (!decompress && row.Model.HasAntiCheat && !row.Model.AntiCheatVerifiedSafe)
        {
            var confirm = MessageBox.Show(
                $"{row.Title} uses {row.Model.AntiCheatEngine}. Untested anti-cheat titles carry unknown risk of failing file integrity checks.\n\nDo you still want to proceed?",
                Strings.AntiCheatWarningTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        if (WofEngine.RequiresElevationForFolder(row.Model.InstallPath))
        {
            var elevate = MessageBox.Show(
                $"The folder '{row.Model.InstallPath}' requires Administrator rights to modify NTFS compression attributes.\n\nRestart KillaByte as Administrator?",
                Strings.ElevationPromptTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (elevate == MessageBoxResult.Yes)
            {
                try
                {
                    var exe = Process.GetCurrentProcess().MainModule?.FileName;
                    if (exe is not null)
                    {
                        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
                        _allowExit = true;
                        Application.Current.Shutdown();
                    }
                }
                catch (Exception ex)
                {
                    ShowInlineMessage($"Could not elevate: {ex.Message}");
                }
            }
            return;
        }

        _activeCts = new CancellationTokenSource();
        _isJobActive = true;
        CancelJobButton.IsEnabled = true;
        JobProgressBar.Value = 0;
        ProgressDetailText.Text = "Starting...";

        var pref = row.Model.AlgorithmOverride ?? _settings.PreferredAlgorithm;
        var progress = CreateProgressReporter();

        try
        {
            await _runner.RunGameJobAsync(
                row.Model,
                decompress,
                pref,
                _settings,
                progress,
                _activeCts.Token,
                isManualOverride: true,
                isAutoScheduled: false,
                watchedGameProcessNames: _watchedGameExes);

            _isJobActive = false;
            GameScanner.ClassifyGameSafety(row.Model, _historyStore);
            _updateWatcher.WatchGames(_allGames.Select(x => x.Model));
            ApplyFilters();
            JobProgressBar.Value = 100;
            ProgressTitleText.Text = $"{(decompress ? "Decompressed" : "Compressed")} {row.Title}";
            ProgressDetailText.Text = "100% · Complete";
            UpdateIdleStatusBar();
        }
        catch (OperationCanceledException)
        {
            _isJobActive = false;
            JobProgressBar.Value = 0;
            ProgressTitleText.Text = "Operation cancelled (progress saved for resume)";
            ProgressDetailText.Text = "Cancelled";
            UpdateIdleStatusBar();
        }
        catch (Exception ex)
        {
            _isJobActive = false;
            JobProgressBar.Value = 0;
            ProgressDetailText.Text = "Failed";
            ShowInlineMessage($"Operation failed: {ex.Message} (Click 'Log' on {row.Title} for details)");
        }
        finally
        {
            _isJobActive = false;
            _activeCts.Dispose();
            _activeCts = null;
            CancelJobButton.IsEnabled = false;
            _trayManager.UpdateTooltip("KillaByte - Background Game Compression");
        }
    }

    private async void Options_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameRowViewModel row }) return;
        var win = new GameOverrideWindow(row.Model, _settings) { Owner = this };
        if (win.ShowDialog() == true)
        {
            row.Model.IsExcluded = win.Excluded;
            row.Model.AlgorithmOverride = win.AlgorithmOverride;
            _settings.PerGameOverrides[row.Model.Id] = new GameOverride
            {
                Excluded = win.Excluded,
                AlgorithmOverride = win.AlgorithmOverride
            };

            if (win.FolderSkipExtensions.Count > 0)
            {
                _settings.PerFolderSkipLists[row.Model.InstallPath] = win.FolderSkipExtensions;
            }
            else
            {
                _settings.PerFolderSkipLists.Remove(row.Model.InstallPath);
            }

            _settingsStore.Save(_settings);

            var pref = row.Model.AlgorithmOverride ?? _settings.PreferredAlgorithm;
            var combined = _settings.ExtraSkipExtensions.Concat(win.FolderSkipExtensions).ToList();
            var est = await SmartEstimator.EstimateGameSavingsAsync(
                row.Model.InstallPath, pref, combined, CancellationToken.None, _calibrationStore);
            row.Model.ProjectedSavingsBytes = est.ProjectedSavingsBytes;
            row.Model.ProjectedLzxSavingsBytes = est.ProjectedLzxSavingsBytes;
            ApplyFilters();
        }
    }

    private void CancelJobButton_Click(object sender, RoutedEventArgs e) => _activeCts?.Cancel();

    private async void Benchmark_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameRowViewModel row }) return;

        ProgressTitleText.Text = $"Benchmarking {row.Title}...";
        var res = await BenchmarkRunner.RunReadBenchmarkAsync(row.Model.InstallPath, CancellationToken.None);

        var priorHistory = _historyStore.LoadHistory(row.Model.Id);
        var beforeBench = priorHistory.LastOrDefault(h => h.Action == "Benchmark" && h.ReadThroughputMbPerSec.HasValue);
        var (hasReg, regNote) = BenchmarkRunner.EvaluateRegression(beforeBench, res);

        var msg = $"Benchmark ({row.Title}): {res.ReadThroughputMbPerSec:F1} MB/s · Avg latency {res.AverageReadLatencyMs:F2} ms · CPU {res.CpuUsagePercent:F1}% ({res.FilesSampled} files)";
        if (hasReg && regNote is not null)
        {
            row.Model.HasRegression = true;
            row.Model.RegressionNote = regNote;
            msg += $" - WARNING: {regNote}";
        }

        _historyStore.AppendEntry(row.Model.Id, new GameHistoryEntry
        {
            TimestampUtc = DateTime.UtcNow,
            Action = "Benchmark",
            ReadThroughputMbPerSec = res.ReadThroughputMbPerSec,
            AverageReadLatencyMs = res.AverageReadLatencyMs,
            OnePercentLowFps = res.OnePercentLowFps,
            PointOnePercentLowFps = res.PointOnePercentLowFps,
            BenchmarkNotes = msg
        });

        GameScanner.ClassifyGameSafety(row.Model, _historyStore);
        ApplyFilters();
        _journal.AppendGameLog(row.Model.Id, msg);
        ShowInlineMessage(msg);
        ProgressTitleText.Text = Strings.ReadyStatus;
    }

    private void ViewHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameRowViewModel row }) return;
        var entries = _historyStore.LoadHistory(row.Model.Id);
        if (entries.Count == 0)
        {
            ShowInlineMessage($"No compression or benchmark history recorded yet for {row.Title}.");
            return;
        }

        var lines = entries
            .OrderByDescending(x => x.TimestampUtc)
            .Take(10)
            .Select(x => $"{x.TimestampUtc.ToLocalTime():g} | {x.Action} | {x.Algorithm?.ToString() ?? "-"} | Saved: {GameRowViewModel.FormatBytes(x.SpaceSavedBytes)} {(x.BenchmarkNotes is not null ? $"| {x.BenchmarkNotes}" : "")}");

        MessageBox.Show(string.Join(Environment.NewLine, lines), $"History - {row.Title}", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ViewLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameRowViewModel row }) return;
        var logPath = _journal.GetGameLogPath(row.Model.Id);
        if (!File.Exists(logPath))
        {
            ShowInlineMessage($"No log entries yet for {row.Title}.");
            return;
        }

        Process.Start(new ProcessStartInfo(logPath) { UseShellExecute = true });
    }

    private void DiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Diagnostics Bundle",
            Filter = "Zip Archive (*.zip)|*.zip",
            FileName = $"KillaByte-Diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip"
        };

        if (dialog.ShowDialog() == true)
        {
            _journal.ExportDiagnosticsBundle(dialog.FileName);
            ShowInlineMessage($"Diagnostics exported to {dialog.FileName}");
        }
    }

    private async void UpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        UpdatesButton.IsEnabled = false;
        try
        {
            var info = await AppUpdateChecker.CheckForUpdatesAsync("1.1.2", CancellationToken.None);
            if (info.UpdateAvailable)
            {
                var open = MessageBox.Show(
                    $"KillaByte {info.LatestTag} is available (current: v{info.CurrentVersion}).\n\nOpen the release page on GitHub?",
                    "Update Available",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (open == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(info.ReleaseUrl) { UseShellExecute = true });
                }
            }
            else
            {
                ShowInlineMessage($"KillaByte v{info.CurrentVersion} is up to date (latest tag: {info.LatestTag}).");
            }
        }
        finally
        {
            UpdatesButton.IsEnabled = true;
        }
    }

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new AboutPrivacyWindow { Owner = this };
        win.ShowDialog();
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_settings) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _settingsStore.Save(_settings);
            UpdateIdleStatusBar();
            await ScanLibrariesAsync();
        }
    }

    private void LeaveSafeMode_Click(object sender, RoutedEventArgs e)
    {
        _inSafeMode = false;
        SafeModeBanner.Visibility = Visibility.Collapsed;
        _journal.MarkAppCleanExit();
        _journal.MarkAppStarted();
        UpdateIdleStatusBar();
        ShowInlineMessage("Safe Mode cleared. Normal scheduling has been restored.");
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowExit)
        {
            _activeCts?.Cancel();
            return;
        }

        if (_settings.CloseAction == CloseBehavior.MinimizeToTray)
        {
            e.Cancel = true;
            MinimizeToTray();
            return;
        }

        if (_settings.CloseAction == CloseBehavior.Exit)
        {
            _allowExit = true;
            _activeCts?.Cancel();
            return;
        }

        e.Cancel = true;
        Dispatcher.BeginInvoke(() =>
        {
            var prompt = new ClosePromptWindow(_activeCts is not null) { Owner = this };
            if (prompt.ShowDialog() == true && prompt.ChosenAction is CloseBehavior chosen)
            {
                if (prompt.DoNotAskAgain)
                {
                    _settings.CloseAction = chosen;
                    _settingsStore.Save(_settings);
                }

                if (chosen == CloseBehavior.MinimizeToTray)
                {
                    MinimizeToTray();
                }
                else if (chosen == CloseBehavior.Exit)
                {
                    _allowExit = true;
                    _activeCts?.Cancel();
                    Close();
                }
            }
        });
    }

    private void MinimizeToTray()
    {
        _isMinimized = true;
        Hide();
        _trayManager.ShowTrayIcon(showNotification: true);
    }

    private void RestoreFromTray()
    {
        _trayManager.HideTrayIcon();
        Show();
        WindowState = WindowState.Normal;
        _isMinimized = false;
        Activate();
    }

    private void ExitFromTray()
    {
        _allowExit = true;
        _activeCts?.Cancel();
        Close();
    }

    private void DismissFirstRun_Click(object sender, RoutedEventArgs e)
    {
        FirstRunBanner.Visibility = Visibility.Collapsed;
        _settings.HasCompletedFirstRun = true;
        _settingsStore.Save(_settings);
    }

    private void CloseInlineMessage_Click(object sender, RoutedEventArgs e) =>
        InlineMessageBanner.Visibility = Visibility.Collapsed;

    private void ShowInlineMessage(string message)
    {
        InlineMessageText.Text = message;
        InlineMessageBanner.Visibility = Visibility.Visible;
    }
}

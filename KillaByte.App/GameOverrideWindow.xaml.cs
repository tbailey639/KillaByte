using System.Windows;
using KillaByte.Core.Engine;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.App;

public sealed class BreakdownRowViewModel
{
    public required ExtensionBreakdownItem Item { get; init; }
    public string Extension => Item.Extension;
    public int FileCount => Item.FileCount;
    public string SizeDisplay => GameRowViewModel.FormatBytes(Item.TotalBytes);
    public string EstSavingDisplay => Item.ProjectedSavingsBytes > 0 ? $"~{GameRowViewModel.FormatBytes(Item.ProjectedSavingsBytes)}" : "—";
    public string StatusNote => Item.StatusNote;
}

public partial class GameOverrideWindow : Window
{
    private readonly GameInfo _game;
    private readonly AppSettings _settings;

    public bool Excluded { get; private set; }
    public CompressionPreference? AlgorithmOverride { get; private set; }
    public List<string> FolderSkipExtensions { get; private set; } = [];

    public GameOverrideWindow(GameInfo game, AppSettings settings)
    {
        InitializeComponent();
        _game = game;
        _settings = settings;

        GameTitleText.Text = game.Title;
        DriveInfoText.Text = $"{game.InstallPath} · Drive: {game.DriveMedia} · Cluster: {game.VolumeClusterSizeBytes} B";
        ExcludeCheck.IsChecked = game.IsExcluded;

        var items = new List<string> { "Use Global Default", "Auto", "Xpress4K", "Xpress8K", "Xpress16K", "Lzx" };
        AlgoCombo.ItemsSource = items;
        AlgoCombo.SelectedItem = game.AlgorithmOverride switch
        {
            null => "Use Global Default",
            CompressionPreference.Auto => "Auto",
            CompressionPreference.Xpress4K => "Xpress4K",
            CompressionPreference.Xpress8K => "Xpress8K",
            CompressionPreference.Xpress16K => "Xpress16K",
            CompressionPreference.Lzx => "Lzx",
            _ => "Use Global Default"
        };

        if (settings.PerFolderSkipLists.TryGetValue(game.InstallPath, out var existing))
        {
            FolderSkipBox.Text = string.Join(", ", existing);
        }
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e)
    {
        InspectButton.IsEnabled = false;
        AuditSummaryText.Text = "Auditing files and sampling extensions...";
        try
        {
            var audit = await CompressionAudit.AuditGameAsync(_game.InstallPath, CancellationToken.None);
            _game.ActualSavedBytes = audit.SpaceSavedBytes;
            _game.CompressedCoveragePercent = audit.CoveragePercent;
            _game.HasLegacyNtfsCompression = audit.LegacyCompressedFiles > 0;

            AuditSummaryText.Text =
                $"Audit: {audit.WofCompressedFiles}/{audit.TotalFiles} WOF-compressed ({audit.CoveragePercent:F0}%), " +
                $"{audit.LegacyCompressedFiles} legacy LZNT1, saved {GameRowViewModel.FormatBytes(audit.SpaceSavedBytes)} on disk.";

            var pref = _game.AlgorithmOverride ?? _settings.PreferredAlgorithm;
            var breakdown = await SmartEstimator.InspectGameBreakdownAsync(
                _game.InstallPath, pref, _settings.ExtraSkipExtensions, CancellationToken.None);

            BreakdownListView.ItemsSource = breakdown.Select(b => new BreakdownRowViewModel { Item = b }).ToList();
        }
        catch (Exception ex)
        {
            AuditSummaryText.Text = $"Audit error: {ex.Message}";
        }
        finally
        {
            InspectButton.IsEnabled = true;
        }
    }

    private async void LaunchBench_Click(object sender, RoutedEventArgs e)
    {
        LaunchBenchButton.IsEnabled = false;
        AuditSummaryText.Text = $"Launching {_game.Title} to measure cold startup...";
        try
        {
            var (launchSec, ok, pm) = await BenchmarkRunner.RunLaunchBenchmarkAsync(_game.InstallPath, 0, CancellationToken.None);
            var msg = ok
                ? $"Cold launch ready in {launchSec:F2}s (responded cleanly)."
                : $"Launch check finished ({launchSec:F2}s, responded={ok}).";
            if (pm is not null && pm.OnePercentLowFps.HasValue)
            {
                msg += $" PresentMon 1% low: {pm.OnePercentLowFps:F1} FPS.";
            }

            new GameHistoryStore().AppendEntry(_game.Id, new GameHistoryEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Action = "Benchmark",
                LaunchTimeSeconds = launchSec,
                OnePercentLowFps = pm?.OnePercentLowFps,
                PointOnePercentLowFps = pm?.PointOnePercentLowFps,
                BenchmarkNotes = msg
            });
            AuditSummaryText.Text = msg;
        }
        catch (Exception ex)
        {
            AuditSummaryText.Text = $"Launch benchmark failed: {ex.Message}";
        }
        finally
        {
            LaunchBenchButton.IsEnabled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Excluded = ExcludeCheck.IsChecked == true;
        AlgorithmOverride = (AlgoCombo.SelectedItem as string) switch
        {
            "Auto" => CompressionPreference.Auto,
            "Xpress4K" => CompressionPreference.Xpress4K,
            "Xpress8K" => CompressionPreference.Xpress8K,
            "Xpress16K" => CompressionPreference.Xpress16K,
            "Lzx" => CompressionPreference.Lzx,
            _ => null
        };

        FolderSkipExtensions = FolderSkipBox.Text
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.StartsWith('.') ? x.Trim() : "." + x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

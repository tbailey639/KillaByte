using System.Windows;
using KillaByte.Core.Models;

namespace KillaByte.App;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        CpuCapSlider.Value = settings.CpuCapPercent;
        IoLimitSlider.Value = settings.IoLimitMbPerSec;
        MaxTempSlider.Value = settings.MaxTemperatureCelsius;
        MinSavingsSsdSlider.Value = settings.MinSavingsPercentSsd;
        AutoTuneDriveCheck.IsChecked = settings.AutoTuneForDriveType;
        SkipExesShadersCheck.IsChecked = settings.SkipExecutablesAndShaders;

        ScheduleCombo.ItemsSource = Enum.GetValues<ScheduleMode>();
        ScheduleCombo.SelectedItem = settings.Schedule;
        AlgorithmCombo.ItemsSource = Enum.GetValues<CompressionPreference>();
        AlgorithmCombo.SelectedItem = settings.PreferredAlgorithm;
        PauseFullscreenCheck.IsChecked = settings.AutoPauseOnFullscreen;
        PauseBatteryCheck.IsChecked = settings.AutoPauseOnBattery;
        PauseThermalCheck.IsChecked = settings.AutoPauseOnThermal;
        PauseUpdateCheck.IsChecked = settings.AutoPauseOnWindowsUpdate;
        PauseUserActiveCheck.IsChecked = settings.AutoPauseOnUserActive;
        ExtraSkipBox.Text = string.Join(", ", settings.ExtraSkipExtensions);
        CompatUrlBox.Text = settings.CompatibilityFeedUrl ?? string.Empty;
        CloseBehaviorCombo.ItemsSource = Enum.GetValues<CloseBehavior>();
        CloseBehaviorCombo.SelectedItem = settings.CloseAction;
        ShortcutCheck.IsChecked = settings.CreateDesktopShortcut;
        TelemetryCheck.IsChecked = settings.TelemetryOptIn;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _settings.CpuCapPercent = CpuCapSlider.Value;
        _settings.IoLimitMbPerSec = IoLimitSlider.Value;
        _settings.MaxTemperatureCelsius = MaxTempSlider.Value;
        _settings.MinSavingsPercentSsd = MinSavingsSsdSlider.Value;
        _settings.AutoTuneForDriveType = AutoTuneDriveCheck.IsChecked == true;
        _settings.SkipExecutablesAndShaders = SkipExesShadersCheck.IsChecked == true;

        if (ScheduleCombo.SelectedItem is ScheduleMode sched)
        {
            _settings.Schedule = sched;
        }
        if (AlgorithmCombo.SelectedItem is CompressionPreference algo)
        {
            _settings.PreferredAlgorithm = algo;
        }
        _settings.AutoPauseOnFullscreen = PauseFullscreenCheck.IsChecked == true;
        _settings.AutoPauseOnBattery = PauseBatteryCheck.IsChecked == true;
        _settings.AutoPauseOnThermal = PauseThermalCheck.IsChecked == true;
        _settings.AutoPauseOnWindowsUpdate = PauseUpdateCheck.IsChecked == true;
        _settings.AutoPauseOnUserActive = PauseUserActiveCheck.IsChecked == true;
        _settings.ExtraSkipExtensions = ExtraSkipBox.Text
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.StartsWith('.') ? x.Trim() : "." + x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _settings.CompatibilityFeedUrl = string.IsNullOrWhiteSpace(CompatUrlBox.Text) ? null : CompatUrlBox.Text.Trim();
        if (CloseBehaviorCombo.SelectedItem is CloseBehavior closeBehavior)
        {
            _settings.CloseAction = closeBehavior;
        }
        _settings.CreateDesktopShortcut = ShortcutCheck.IsChecked == true;
        _settings.TelemetryOptIn = TelemetryCheck.IsChecked == true;

        if (_settings.CreateDesktopShortcut)
        {
            DesktopShortcutHelper.EnsureDesktopShortcut();
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

using System.Windows;
using KillaByte.Core.Models;

namespace KillaByte.App;

public partial class GameOverrideWindow : Window
{
    public bool Excluded { get; private set; }
    public CompressionPreference? AlgorithmOverride { get; private set; }

    public GameOverrideWindow(GameInfo game)
    {
        InitializeComponent();
        GameTitleText.Text = game.Title;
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
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

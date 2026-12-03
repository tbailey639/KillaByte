using System.Windows;
using KillaByte.Core.Models;

namespace KillaByte.App;

public partial class ClosePromptWindow : Window
{
    public CloseBehavior? ChosenAction { get; private set; }
    public bool DoNotAskAgain => DoNotShowAgainCheck.IsChecked == true;

    public ClosePromptWindow(bool jobRunning)
    {
        InitializeComponent();
        DescriptionText.Text = jobRunning
            ? "A compression or decompression job is currently running. Minimizing to the system tray lets it finish safely and keeps idle scheduling active. Exiting now will cancel the active job and stop background watching."
            : "Minimizing to the system tray keeps idle scheduling and patch watching running safely in the background without interrupting your work. Exiting closes KillaByte completely.";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        ChosenAction = CloseBehavior.MinimizeToTray;
        DialogResult = true;
        Close();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        ChosenAction = CloseBehavior.Exit;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        ChosenAction = null;
        DialogResult = false;
        Close();
    }
}

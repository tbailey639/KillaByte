using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace KillaByte.App;

public partial class AboutPrivacyWindow : Window
{
    public AboutPrivacyWindow()
    {
        InitializeComponent();
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
        e.Handled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

using System.IO;
using System.Windows;
using KillaByte.Core.Safety;

namespace KillaByte.App;

public partial class App : Application
{
    private readonly OperationJournal _journal = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        var settings = new SettingsStore().Load();
        if (settings.CreateDesktopShortcut)
        {
            DesktopShortcutHelper.EnsureDesktopShortcut();
        }

        Exit += (_, _) => _journal.MarkAppCleanExit();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _journal.MarkAppCleanExit();
        DispatcherUnhandledException += (_, exArgs) =>
        {
            try
            {
                var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KillaByte");
                Directory.CreateDirectory(logDir);
                File.WriteAllText(Path.Combine(logDir, "last_crash.txt"), exArgs.Exception.ToString());
            }
            catch { }
            _journal.MarkAppCleanExit();
        };

        base.OnStartup(e);
    }
}

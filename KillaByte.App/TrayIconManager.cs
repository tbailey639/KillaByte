using System.Drawing;

namespace KillaByte.App;

public sealed class TrayIconManager : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;

    public TrayIconManager(Action onOpenRequested, Action onExitRequested)
    {
        Icon? appIcon = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }
        }
        catch { }

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open KillaByte", null, (_, _) => onOpenRequested());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit KillaByte", null, (_, _) => onExitRequested());

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = "KillaByte - Background Game Compression",
            Visible = false,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => onOpenRequested();
    }

    public void ShowTrayIcon(bool showNotification = false)
    {
        _notifyIcon.Visible = true;
        if (showNotification)
        {
            _notifyIcon.ShowBalloonTip(
                2500,
                "KillaByte is running in the tray",
                "Background compression and idle scheduling remain active. Double-click the tray icon to reopen.",
                System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    public void HideTrayIcon() => _notifyIcon.Visible = false;

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}

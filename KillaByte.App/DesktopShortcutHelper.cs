using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace KillaByte.App;

public static class DesktopShortcutHelper
{
    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static string GetDesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "KillaByte.lnk");

    public static void EnsureDesktopShortcut(bool forceUpdate = false)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) ||
            !File.Exists(exePath) ||
            Path.GetFileName(exePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return;
        }

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return;

            var shortcutPath = GetDesktopShortcutPath();
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                [shortcutPath]);

            if (shortcut is null) return;

            var scType = shortcut.GetType();
            var currentTarget = scType.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
            var currentWorkDir = scType.InvokeMember("WorkingDirectory", BindingFlags.GetProperty, null, shortcut, null) as string;
            var currentIcon = scType.InvokeMember("IconLocation", BindingFlags.GetProperty, null, shortcut, null) as string;
            var exeDir = Path.GetDirectoryName(exePath) ?? string.Empty;
            var expectedIcon = $"{exePath},0";

            if (forceUpdate ||
                !string.Equals(currentTarget, exePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(currentWorkDir, exeDir, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(currentIcon, expectedIcon, StringComparison.OrdinalIgnoreCase))
            {
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [exePath]);
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [exeDir]);
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, ["KillaByte - NTFS Game Compression"]);
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [expectedIcon]);
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);

                // Notify Windows Shell to refresh Desktop shortcut icon cache
                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch
        {
            // Non-fatal if desktop folder or WScript.Shell is unavailable
        }
        finally
        {
            if (shortcut is not null && OperatingSystem.IsWindows())
            {
                try { Marshal.FinalReleaseComObject(shortcut); } catch { }
            }
            if (shell is not null && OperatingSystem.IsWindows())
            {
                try { Marshal.FinalReleaseComObject(shell); } catch { }
            }
        }
    }
}

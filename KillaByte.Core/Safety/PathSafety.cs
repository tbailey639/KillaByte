using System.Runtime.InteropServices;
using System.Text;

namespace KillaByte.Core.Safety;

public sealed record DriveCompatibilityResult(bool IsSupported, string FileSystem, string Message);

public static class PathSafety
{
    private static readonly string[] ProtectedPrefixes =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"),
    ];

    public static bool IsSystemOrProtectedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return true;
        }

        if (fullPath.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains("System Volume Information", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var prefix in ProtectedPrefixes)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                continue;
            }

            var normalizedPrefix = Path.GetFullPath(prefix).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullPath.Equals(normalizedPrefix, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(normalizedPrefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string ToExtendedLongPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + full[2..];
        }

        return @"\\?\" + full;
    }

    public static DriveCompatibilityResult CheckDriveCompatibility(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
            {
                return new DriveCompatibilityResult(false, "Unknown", "Could not determine the drive for this folder.");
            }

            var driveInfo = new DriveInfo(root);
            if (driveInfo.DriveType == DriveType.Network)
            {
                return new DriveCompatibilityResult(false, "Network", "Network drives do not support Windows WOF compression.");
            }

            if (driveInfo.DriveType == DriveType.Removable)
            {
                return new DriveCompatibilityResult(false, driveInfo.DriveFormat, "Removable drives are excluded because disconnecting mid-operation can cause errors.");
            }

            if (driveInfo.DriveType != DriveType.Fixed)
            {
                return new DriveCompatibilityResult(false, driveInfo.DriveFormat, $"Drive type '{driveInfo.DriveType}' is not supported.");
            }

            var fs = driveInfo.DriveFormat;
            if (!fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            {
                return new DriveCompatibilityResult(false, fs, $"Drive is formatted as {fs}. Windows WOF compression requires an NTFS drive.");
            }

            return new DriveCompatibilityResult(true, fs, "NTFS drive supported.");
        }
        catch (Exception ex)
        {
            return new DriveCompatibilityResult(false, "Unknown", $"Unable to inspect drive: {ex.Message}");
        }
    }

    public static bool HasSufficientDiskSpace(string path, long minimumFreeBytes = 256L * 1024 * 1024)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            var driveInfo = new DriveInfo(root);
            return driveInfo.AvailableFreeSpace >= minimumFreeBytes;
        }
        catch
        {
            return false;
        }
    }
}

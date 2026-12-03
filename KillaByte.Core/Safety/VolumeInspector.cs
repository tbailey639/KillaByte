using System.Runtime.InteropServices;
using KillaByte.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace KillaByte.Core.Safety;

public static class VolumeInspector
{
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint StorageDeviceSeekPenaltyProperty = 7;
    private const uint PropertyStandardQuery = 0;

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY
    {
        public uint PropertyId;
        public uint QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_SEEK_PENALTY_DESCRIPTOR
    {
        public uint Version;
        public uint Size;
        [MarshalAs(UnmanagedType.U1)]
        public bool IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(
        string lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref STORAGE_PROPERTY_QUERY lpInBuffer,
        uint nInBufferSize,
        out DEVICE_SEEK_PENALTY_DESCRIPTOR lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    public static int GetClusterSizeBytes(string path)
    {
        if (!OperatingSystem.IsWindows()) return 4096;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return 4096;

            if (GetDiskFreeSpaceW(root, out uint spc, out uint bps, out _, out _))
            {
                long cluster = (long)spc * bps;
                if (cluster >= 512 && cluster <= 2 * 1024 * 1024)
                {
                    return (int)cluster;
                }
            }
        }
        catch { }

        return 4096;
    }

    public static DriveMediaType GetDriveMediaType(string path)
    {
        if (!OperatingSystem.IsWindows()) return DriveMediaType.Unknown;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':')
            {
                return DriveMediaType.Unknown;
            }

            var volumePath = $@"\\.\{char.ToUpperInvariant(root[0])}:";
            using var handle = CreateFileW(
                volumePath,
                0, // Metadata query only, no admin required
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return DriveMediaType.Unknown;
            }

            var query = new STORAGE_PROPERTY_QUERY
            {
                PropertyId = StorageDeviceSeekPenaltyProperty,
                QueryType = PropertyStandardQuery
            };

            bool ok = DeviceIoControl(
                handle,
                IOCTL_STORAGE_QUERY_PROPERTY,
                ref query,
                (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
                out var desc,
                (uint)Marshal.SizeOf<DEVICE_SEEK_PENALTY_DESCRIPTOR>(),
                out _,
                IntPtr.Zero);

            if (ok)
            {
                return desc.IncursSeekPenalty ? DriveMediaType.Hdd : DriveMediaType.Ssd;
            }
        }
        catch { }

        return DriveMediaType.Unknown;
    }

    public static List<DriveVolumeSummary> GetFixedNtfsVolumes()
    {
        var list = new List<DriveVolumeSummary>();
        foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed && x.IsReady))
        {
            try
            {
                if (!d.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) continue;
                var root = d.RootDirectory.FullName;
                list.Add(new DriveVolumeSummary(
                    root,
                    d.DriveFormat,
                    GetDriveMediaType(root),
                    GetClusterSizeBytes(root),
                    d.TotalSize,
                    d.AvailableFreeSpace));
            }
            catch { }
        }
        return list;
    }
}

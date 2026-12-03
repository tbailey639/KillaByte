using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KillaByte.Core.Engine;

internal static class WofNative
{
    internal const uint FSCTL_SET_EXTERNAL_BACKING = 0x0009030C;
    internal const uint FSCTL_GET_EXTERNAL_BACKING = 0x00090310;
    internal const uint FSCTL_DELETE_EXTERNAL_BACKING = 0x00090314;
    internal const uint FSCTL_SET_COMPRESSION = 0x0009C040;
    internal const ushort COMPRESSION_FORMAT_NONE = 0;

    internal const uint WOF_CURRENT_VERSION = 1;
    internal const uint WOF_PROVIDER_FILE = 2;
    internal const uint FILE_PROVIDER_CURRENT_VERSION = 1;

    internal const uint GENERIC_READ = 0x80000000;
    internal const uint GENERIC_WRITE = 0x40000000;
    internal const uint FILE_SHARE_READ = 0x00000001;
    internal const uint FILE_SHARE_WRITE = 0x00000002;
    internal const uint OPEN_EXISTING = 3;
    internal const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    internal const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

    internal const int ERROR_OBJECT_NOT_EXTERNALLY_BACKED = 342;
    internal const int ERROR_COMPRESSION_NOT_BENEFICIAL = 344;
    internal const int ERROR_MR_MID_NOT_FOUND = 317;
    internal const uint FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000;
    internal const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WOF_FILE_COMPRESSION_INFO
    {
        public uint WofVersion;
        public uint WofProvider;
        public uint FileProviderVersion;
        public uint Algorithm;
        public uint Flags;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetCompressedFileSizeW(
        string lpFileName,
        out uint lpFileSizeHigh);
}

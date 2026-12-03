using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.Core.Engine;

public enum FileCompressionOutcome
{
    Compressed,
    Decompressed,
    AlreadyInTargetState,
    NotBeneficial,
    SkippedReparsePoint,
    SkippedSparseOrCloudFile,
    SkippedHardLinked,
    SkippedLowGain,
    SkippedInUse,
    SkippedPermissionDenied,
    Failed
}

public sealed record FileOperationResult(
    FileCompressionOutcome Outcome,
    long OriginalSize,
    long SizeOnDisk,
    string? ErrorMessage = null);

public sealed class WofEngine
{
    public static bool IsWofSupportedOnOs()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // Windows 10 RTM (build 10240) introduced WOF file provider compression.
        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240);
    }

    public static bool IsAlgorithmSupportedOnCurrentBuild(WofAlgorithm algorithm) =>
        IsWofSupportedOnOs();

    public static bool IsRunningAsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool RequiresElevationForFolder(string folderPath)
    {
        if (IsRunningAsAdministrator()) return false;

        try
        {
            var probe = Path.Combine(folderPath, $".killabyte_perm_{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static long GetCompressedSizeOnDisk(string filePath)
    {
        var extPath = PathSafety.ToExtendedLongPath(filePath);
        uint low = WofNative.GetCompressedFileSizeW(extPath, out uint high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)
        {
            try
            {
                return new FileInfo(extPath).Length;
            }
            catch
            {
                return 0;
            }
        }

        return ((long)high << 32) | low;
    }

    public static bool TryGetCompressionState(string filePath, out WofAlgorithm? algorithm)
    {
        algorithm = null;
        var extPath = PathSafety.ToExtendedLongPath(filePath);

        using var handle = WofNative.CreateFileW(
            extPath,
            WofNative.GENERIC_READ,
            WofNative.FILE_SHARE_READ | WofNative.FILE_SHARE_WRITE,
            IntPtr.Zero,
            WofNative.OPEN_EXISTING,
            WofNative.FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return false;
        }

        int size = Marshal.SizeOf<WofNative.WOF_FILE_COMPRESSION_INFO>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            bool ok = WofNative.DeviceIoControl(
                handle,
                WofNative.FSCTL_GET_EXTERNAL_BACKING,
                IntPtr.Zero,
                0,
                buffer,
                (uint)size,
                out _,
                IntPtr.Zero);

            if (!ok)
            {
                return false;
            }

            var info = Marshal.PtrToStructure<WofNative.WOF_FILE_COMPRESSION_INFO>(buffer);
            if (info.WofProvider == WofNative.WOF_PROVIDER_FILE &&
                Enum.IsDefined(typeof(WofAlgorithm), (int)info.Algorithm))
            {
                algorithm = (WofAlgorithm)info.Algorithm;
                return true;
            }

            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public async Task<FileOperationResult> CompressFileAsync(
        string filePath,
        WofAlgorithm algorithm,
        CancellationToken ct)
    {
        if (PathSafety.IsSystemOrProtectedPath(filePath))
        {
            return new FileOperationResult(FileCompressionOutcome.SkippedPermissionDenied, 0, 0, "Protected system path.");
        }

        var extPath = PathSafety.ToExtendedLongPath(filePath);
        FileInfo fi;
        try
        {
            fi = new FileInfo(extPath);
            if (!fi.Exists)
            {
                return new FileOperationResult(FileCompressionOutcome.Failed, 0, 0, "File not found.");
            }

            if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return new FileOperationResult(FileCompressionOutcome.SkippedReparsePoint, fi.Length, fi.Length);
            }

            uint rawAttrs = (uint)fi.Attributes;
            if (fi.Attributes.HasFlag(FileAttributes.SparseFile) ||
                fi.Attributes.HasFlag(FileAttributes.Offline) ||
                (rawAttrs & WofNative.FILE_ATTRIBUTE_RECALL_ON_OPEN) != 0 ||
                (rawAttrs & WofNative.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0)
            {
                return new FileOperationResult(FileCompressionOutcome.SkippedSparseOrCloudFile, fi.Length, fi.Length);
            }
        }
        catch (Exception ex)
        {
            return new FileOperationResult(FileCompressionOutcome.Failed, 0, 0, ex.Message);
        }

        long originalSize = fi.Length;
        if (TryGetCompressionState(filePath, out var currentAlgo) && currentAlgo == algorithm)
        {
            return new FileOperationResult(
                FileCompressionOutcome.AlreadyInTargetState,
                originalSize,
                GetCompressedSizeOnDisk(filePath));
        }

        // Convert legacy NTFS LZNT1 (compact /c) to uncompressed before applying faster WOF
        if (fi.Attributes.HasFlag(FileAttributes.Compressed))
        {
            TryClearLegacyNtfsCompression(extPath);
        }

        bool wasReadOnly = fi.Attributes.HasFlag(FileAttributes.ReadOnly);
        if (wasReadOnly)
        {
            try
            {
                fi.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch
            {
                return new FileOperationResult(FileCompressionOutcome.SkippedPermissionDenied, originalSize, originalSize, "Cannot clear read-only attribute.");
            }
        }

        try
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                using var handle = WofNative.CreateFileW(
                    extPath,
                    WofNative.GENERIC_READ | WofNative.GENERIC_WRITE,
                    WofNative.FILE_SHARE_READ,
                    IntPtr.Zero,
                    WofNative.OPEN_EXISTING,
                    WofNative.FILE_FLAG_BACKUP_SEMANTICS | WofNative.FILE_FLAG_SEQUENTIAL_SCAN,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if ((err == 32 || err == 33) && attempt < maxAttempts) // Sharing / lock violation
                    {
                        await Task.Delay(150 * attempt, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (err == 5)
                    {
                        return new FileOperationResult(FileCompressionOutcome.SkippedPermissionDenied, originalSize, originalSize, "Access denied.");
                    }

                    if (err == 32 || err == 33)
                    {
                        return new FileOperationResult(FileCompressionOutcome.SkippedInUse, originalSize, originalSize, "File is in use by another process.");
                    }

                    return new FileOperationResult(FileCompressionOutcome.Failed, originalSize, originalSize, new Win32Exception(err).Message);
                }

                if (WofNative.GetFileInformationByHandle(handle, out var handleInfo) && handleInfo.NumberOfLinks > 1)
                {
                    return new FileOperationResult(FileCompressionOutcome.SkippedHardLinked, originalSize, originalSize, "Hard-linked file skipped to preserve shared links.");
                }

                var info = new WofNative.WOF_FILE_COMPRESSION_INFO
                {
                    WofVersion = WofNative.WOF_CURRENT_VERSION,
                    WofProvider = WofNative.WOF_PROVIDER_FILE,
                    FileProviderVersion = WofNative.FILE_PROVIDER_CURRENT_VERSION,
                    Algorithm = (uint)algorithm,
                    Flags = 0
                };

                int size = Marshal.SizeOf<WofNative.WOF_FILE_COMPRESSION_INFO>();
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, buffer, false);
                    bool ok = WofNative.DeviceIoControl(
                        handle,
                        WofNative.FSCTL_SET_EXTERNAL_BACKING,
                        buffer,
                        (uint)size,
                        IntPtr.Zero,
                        0,
                        out _,
                        IntPtr.Zero);

                    if (ok)
                    {
                        long diskSize = GetCompressedSizeOnDisk(filePath);
                        return new FileOperationResult(FileCompressionOutcome.Compressed, originalSize, diskSize);
                    }

                    int err = Marshal.GetLastWin32Error();
                    if (err == WofNative.ERROR_COMPRESSION_NOT_BENEFICIAL || err == WofNative.ERROR_MR_MID_NOT_FOUND)
                    {
                        return new FileOperationResult(FileCompressionOutcome.NotBeneficial, originalSize, originalSize);
                    }

                    return new FileOperationResult(FileCompressionOutcome.Failed, originalSize, originalSize, new Win32Exception(err).Message);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return new FileOperationResult(FileCompressionOutcome.SkippedInUse, originalSize, originalSize, "File remained locked after retries.");
        }
        finally
        {
            if (wasReadOnly)
            {
                try
                {
                    fi.Attributes |= FileAttributes.ReadOnly;
                }
                catch
                {
                    // Best effort restore
                }
            }
        }
    }

    public async Task<FileOperationResult> DecompressFileAsync(string filePath, CancellationToken ct)
    {
        if (PathSafety.IsSystemOrProtectedPath(filePath))
        {
            return new FileOperationResult(FileCompressionOutcome.SkippedPermissionDenied, 0, 0, "Protected system path.");
        }

        var extPath = PathSafety.ToExtendedLongPath(filePath);
        FileInfo fi;
        try
        {
            fi = new FileInfo(extPath);
            if (!fi.Exists)
            {
                return new FileOperationResult(FileCompressionOutcome.Failed, 0, 0, "File not found.");
            }
        }
        catch (Exception ex)
        {
            return new FileOperationResult(FileCompressionOutcome.Failed, 0, 0, ex.Message);
        }

        long originalSize = fi.Length;
        if (!TryGetCompressionState(filePath, out _))
        {
            return new FileOperationResult(FileCompressionOutcome.AlreadyInTargetState, originalSize, originalSize);
        }

        bool wasReadOnly = fi.Attributes.HasFlag(FileAttributes.ReadOnly);
        if (wasReadOnly)
        {
            try
            {
                fi.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch
            {
                return new FileOperationResult(FileCompressionOutcome.SkippedPermissionDenied, originalSize, originalSize, "Cannot clear read-only attribute.");
            }
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            using var handle = WofNative.CreateFileW(
                extPath,
                WofNative.GENERIC_READ | WofNative.GENERIC_WRITE,
                WofNative.FILE_SHARE_READ,
                IntPtr.Zero,
                WofNative.OPEN_EXISTING,
                WofNative.FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 32 || err == 33)
                {
                    return new FileOperationResult(FileCompressionOutcome.SkippedInUse, originalSize, originalSize, "File is in use.");
                }

                return new FileOperationResult(FileCompressionOutcome.Failed, originalSize, originalSize, new Win32Exception(err).Message);
            }

            bool ok = WofNative.DeviceIoControl(
                handle,
                WofNative.FSCTL_DELETE_EXTERNAL_BACKING,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);

            if (ok)
            {
                return new FileOperationResult(FileCompressionOutcome.Decompressed, originalSize, originalSize);
            }

            int ioErr = Marshal.GetLastWin32Error();
            if (ioErr == WofNative.ERROR_OBJECT_NOT_EXTERNALLY_BACKED && !TryGetCompressionState(filePath, out _))
            {
                // Opening a WOF-compressed file with GENERIC_WRITE causes wof.sys to hydrate it automatically.
                return new FileOperationResult(FileCompressionOutcome.Decompressed, originalSize, GetCompressedSizeOnDisk(filePath));
            }

            return new FileOperationResult(FileCompressionOutcome.Failed, originalSize, originalSize, new Win32Exception(ioErr).Message);
        }
        finally
        {
            if (wasReadOnly)
            {
                try
                {
                    fi.Attributes |= FileAttributes.ReadOnly;
                }
                catch { }
            }
        }
    }

    private static void TryClearLegacyNtfsCompression(string extPath)
    {
        try
        {
            using var handle = WofNative.CreateFileW(
                extPath,
                WofNative.GENERIC_READ | WofNative.GENERIC_WRITE,
                WofNative.FILE_SHARE_READ,
                IntPtr.Zero,
                WofNative.OPEN_EXISTING,
                WofNative.FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (handle.IsInvalid) return;

            IntPtr buf = Marshal.AllocHGlobal(sizeof(ushort));
            try
            {
                Marshal.WriteInt16(buf, (short)WofNative.COMPRESSION_FORMAT_NONE);
                WofNative.DeviceIoControl(handle, WofNative.FSCTL_SET_COMPRESSION, buf, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { }
    }
}

using System.IO.Compression;
using System.Runtime.InteropServices;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.Core.Engine;

public sealed record EstimationResult(
    long TotalSizeBytes,
    long ProjectedSavingsBytes,
    long ProjectedLzxSavingsBytes,
    int EligibleFilesCount);

public static class SmartEstimator
{
    private const long MinFileSizeBytes = 4096;
    private const int SampleChunkBytes = 64 * 1024;
    private const long LargeRarelyReadThresholdBytes = 50L * 1024 * 1024;
    private const long MediumFileThresholdBytes = 2L * 1024 * 1024;

    private const uint COMPRESS_ALGORITHM_XPRESS = 3;
    private const uint COMPRESS_ALGORITHM_XPRESS_HUFF = 4;

    [DllImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateCompressor(uint Algorithm, IntPtr AllocationRoutines, out IntPtr CompressorHandle);

    [DllImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Compress(
        IntPtr CompressorHandle,
        byte[] UncompressedData,
        nuint UncompressedDataSize,
        byte[]? CompressedBuffer,
        nuint CompressedBufferSize,
        out nuint CompressedDataSize);

    [DllImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseCompressor(IntPtr CompressorHandle);

    private static readonly HashSet<string> DefaultSkipExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".bik", ".bk2",
        ".ogg", ".mp3", ".flac", ".aac", ".opus", ".wav",
        ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst",
        ".jpg", ".jpeg", ".png", ".webp", ".gif"
    };

    private static readonly HashSet<string> FrequentReadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".so", ".ini", ".cfg", ".json", ".xml", ".txt", ".shader", ".hlsl", ".spv", ".cso"
    };

    public static bool ShouldSkipFile(string filePath, long sizeBytes, IReadOnlyCollection<string>? extraSkipExtensions = null)
    {
        if (sizeBytes < MinFileSizeBytes)
        {
            return true;
        }

        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }

        if (DefaultSkipExtensions.Contains(ext))
        {
            return true;
        }

        return extraSkipExtensions is not null && extraSkipExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static WofAlgorithm RecommendAlgorithmForFile(
        string filePath,
        long sizeBytes,
        CompressionPreference preference)
    {
        if (preference != CompressionPreference.Auto)
        {
            return (WofAlgorithm)(int)preference;
        }

        var ext = Path.GetExtension(filePath);
        if (FrequentReadExtensions.Contains(ext) || sizeBytes < MediumFileThresholdBytes)
        {
            return WofAlgorithm.Xpress4K;
        }

        if (sizeBytes >= LargeRarelyReadThresholdBytes)
        {
            return WofAlgorithm.Lzx;
        }

        return WofAlgorithm.Xpress8K;
    }

    public static async Task<EstimationResult> EstimateGameSavingsAsync(
        string folderPath,
        CompressionPreference preference,
        IReadOnlyCollection<string>? extraSkipExtensions,
        CancellationToken ct,
        CalibrationStore? calibration = null)
    {
        if (!Directory.Exists(folderPath) || PathSafety.IsSystemOrProtectedPath(folderPath))
        {
            return new EstimationResult(0, 0, 0, 0);
        }

        calibration ??= new CalibrationStore();
        long totalSize = 0;
        long projectedSavings = 0;
        long projectedLzxSavings = 0;
        int eligibleCount = 0;
        int sampledCount = 0;
        const int maxSamples = 25;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        double lzxMultiplier = calibration.GetMultiplier(WofAlgorithm.Lzx);

        foreach (var file in Directory.EnumerateFiles(folderPath, "*", enumOptions))
        {
            ct.ThrowIfCancellationRequested();

            long len;
            try
            {
                len = new FileInfo(PathSafety.ToExtendedLongPath(file)).Length;
            }
            catch
            {
                continue;
            }

            totalSize += len;

            if (ShouldSkipFile(file, len, extraSkipExtensions))
            {
                continue;
            }

            eligibleCount++;
            var targetAlgo = RecommendAlgorithmForFile(file, len, preference);
            double targetMultiplier = calibration.GetMultiplier(targetAlgo);

            if (sampledCount < maxSamples && len >= SampleChunkBytes)
            {
                sampledCount++;
                double compressedFraction = await SampleXpressRatioAsync(file, ct).ConfigureAwait(false);
                double baseSavingFraction = Math.Max(0.0, 1.0 - compressedFraction);

                double targetRatio = Math.Clamp(baseSavingFraction * targetMultiplier, 0.0, 0.70);
                double lzxRatio = Math.Clamp(baseSavingFraction * lzxMultiplier, 0.0, 0.75);

                projectedSavings += (long)(len * targetRatio);
                projectedLzxSavings += (long)(len * lzxRatio);
            }
            else
            {
                projectedSavings += (long)(len * 0.12 * targetMultiplier);
                projectedLzxSavings += (long)(len * 0.12 * lzxMultiplier);
            }
        }

        return new EstimationResult(totalSize, projectedSavings, projectedLzxSavings, eligibleCount);
    }

    private static async Task<double> SampleXpressRatioAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var extPath = PathSafety.ToExtendedLongPath(filePath);
            byte[] buffer = new byte[SampleChunkBytes];
            int bytesRead;

            await using (var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, SampleChunkBytes, useAsync: true))
            {
                bytesRead = await fs.ReadAsync(buffer.AsMemory(0, SampleChunkBytes), ct).ConfigureAwait(false);
            }

            if (bytesRead <= 0)
            {
                return 1.0;
            }

            if (OperatingSystem.IsWindows() && TryCompressCabinetXpress(buffer, bytesRead, out int compressedLen))
            {
                return (double)compressedLen / bytesRead;
            }

            using var ms = new MemoryStream();
            await using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                await deflate.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            }

            return (double)ms.Length / bytesRead;
        }
        catch
        {
            return 1.0;
        }
    }

    private static bool TryCompressCabinetXpress(byte[] input, int inputLen, out int compressedLen)
    {
        compressedLen = inputLen;
        IntPtr handle = IntPtr.Zero;
        try
        {
            uint algo = Environment.OSVersion.Version.Major >= 10 ? COMPRESS_ALGORITHM_XPRESS_HUFF : COMPRESS_ALGORITHM_XPRESS;
            if (!CreateCompressor(algo, IntPtr.Zero, out handle))
            {
                return false;
            }

            byte[] dest = new byte[inputLen * 2];
            if (!Compress(handle, input, (nuint)inputLen, dest, (nuint)dest.Length, out nuint outSize))
            {
                return false;
            }

            compressedLen = (int)outSize;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { CloseCompressor(handle); } catch { }
            }
        }
    }
}

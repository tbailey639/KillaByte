using System.Globalization;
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

public sealed record FileSampleMetrics(
    double XpressSavedFraction,
    double LzmsSavedFraction,
    double MaxEntropyBitsPerByte,
    bool HasPackedMagic);

public static class SmartEstimator
{
    private const int SampleChunkBytes = 32 * 1024;
    private const long LargeRarelyReadThresholdBytes = 50L * 1024 * 1024;
    private const long MediumFileThresholdBytes = 2L * 1024 * 1024;
    private const double HighEntropyThreshold = 7.88; // Max is 8.0 bits/byte

    private const uint COMPRESS_ALGORITHM_XPRESS = 3;
    private const uint COMPRESS_ALGORITHM_XPRESS_HUFF = 4;
    private const uint COMPRESS_ALGORITHM_LZMS = 5;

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
        ".ogg", ".mp3", ".flac", ".aac", ".opus",
        ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst",
        ".jpg", ".jpeg", ".png", ".webp", ".gif"
    };

    private static readonly HashSet<string> FrequentReadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".so", ".ini", ".cfg", ".json", ".xml", ".txt", ".shader", ".hlsl", ".spv", ".cso"
    };

    private static readonly HashSet<string> ExecutableAndShaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".so", ".shader", ".hlsl", ".spv", ".cso"
    };

    private static readonly (string Token, string LangCode)[] LanguageTokens =
    [
        ("_fr", "fr"), ("french", "fr"), ("_de", "de"), ("german", "de"),
        ("_es", "es"), ("spanish", "es"), ("_it", "it"), ("italian", "it"),
        ("_ru", "ru"), ("russian", "ru"), ("_jp", "ja"), ("_ja", "ja"), ("japanese", "ja"),
        ("_ko", "ko"), ("korean", "ko"), ("_zh", "zh"), ("chinese", "zh"),
        ("_pt", "pt"), ("portuguese", "pt"), ("_pl", "pl"), ("polish", "pl")
    ];

    public static bool ShouldSkipFile(
        string filePath,
        long sizeBytes,
        IReadOnlyCollection<string>? extraSkipExtensions = null,
        int clusterSizeBytes = 4096,
        bool skipExecutablesAndShaders = false)
    {
        long minFloor = Math.Max(4096, (long)clusterSizeBytes * 2);
        if (sizeBytes < minFloor)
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

        if (skipExecutablesAndShaders && ExecutableAndShaderExtensions.Contains(ext))
        {
            return true;
        }

        return extraSkipExtensions is not null && extraSkipExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsUnusedLanguagePack(string filePath)
    {
        var currentLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var lower = filePath.ToLowerInvariant();
        foreach (var (token, langCode) in LanguageTokens)
        {
            if (!langCode.Equals(currentLang, StringComparison.OrdinalIgnoreCase) &&
                lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static WofAlgorithm RecommendAlgorithmForFile(
        string filePath,
        long sizeBytes,
        CompressionPreference preference,
        FileSampleMetrics? sampleMetrics = null)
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

        // Non-system language/voice packs are rarely read -> LZX for maximum space recovery
        if (sizeBytes >= MediumFileThresholdBytes && IsUnusedLanguagePack(filePath))
        {
            return WofAlgorithm.Lzx;
        }

        // Only escalate >= 50 MB files to LZX if LZMS proxy beats XPRESS by >= 5%
        if (sizeBytes >= LargeRarelyReadThresholdBytes)
        {
            if (sampleMetrics is not null &&
                (sampleMetrics.LzmsSavedFraction - sampleMetrics.XpressSavedFraction) < 0.05)
            {
                return WofAlgorithm.Xpress8K;
            }
            return WofAlgorithm.Lzx;
        }

        return WofAlgorithm.Xpress8K;
    }

    public static async Task<FileSampleMetrics> ProbeFileMultiOffsetAsync(string filePath, long fileSize, CancellationToken ct)
    {
        try
        {
            var extPath = PathSafety.ToExtendedLongPath(filePath);
            if (fileSize < SampleChunkBytes)
            {
                return new FileSampleMetrics(0.15, 0.18, 5.0, false);
            }

            await using var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, SampleChunkBytes, useAsync: true);
            byte[] headerBuf = new byte[(int)Math.Min(64L, fileSize)];
            int headRead = await fs.ReadAsync(headerBuf, ct).ConfigureAwait(false);
            if (HasKnownPackedMagic(filePath, headerBuf.AsSpan(0, headRead)))
            {
                return new FileSampleMetrics(0.0, 0.0, 7.98, true);
            }

            double[] fractions = fileSize > 1024 * 1024 ? [0.10, 0.35, 0.65, 0.90] : [0.20, 0.70];
            double sumXpress = 0;
            double sumLzms = 0;
            double maxEntropy = 0;
            int validOffsets = 0;
            byte[] buf = new byte[SampleChunkBytes];

            foreach (double frac in fractions)
            {
                ct.ThrowIfCancellationRequested();
                long pos = Math.Clamp((long)(fileSize * frac), 0, Math.Max(0, fileSize - SampleChunkBytes));
                fs.Seek(pos, SeekOrigin.Begin);
                int read = await fs.ReadAsync(buf.AsMemory(0, SampleChunkBytes), ct).ConfigureAwait(false);
                if (read < 512) continue;

                double ent = ComputeShannonEntropy(buf.AsSpan(0, read));
                if (ent > maxEntropy) maxEntropy = ent;

                double xRatio = TryCompressCabinet(buf, read, COMPRESS_ALGORITHM_XPRESS_HUFF, out int xOut)
                    ? (double)xOut / read
                    : await DeflateRatioAsync(buf, read, ct).ConfigureAwait(false);

                double lzmsRatio = TryCompressCabinet(buf, read, COMPRESS_ALGORITHM_LZMS, out int lOut)
                    ? (double)lOut / read
                    : xRatio * 0.92;

                sumXpress += Math.Max(0, 1.0 - xRatio);
                sumLzms += Math.Max(0, 1.0 - lzmsRatio);
                validOffsets++;
            }

            if (validOffsets == 0)
            {
                return new FileSampleMetrics(0, 0, 7.99, false);
            }

            return new FileSampleMetrics(
                sumXpress / validOffsets,
                sumLzms / validOffsets,
                maxEntropy,
                false);
        }
        catch
        {
            return new FileSampleMetrics(0.0, 0.0, 7.99, false);
        }
    }

    public static bool IsWorthCompressing(FileSampleMetrics metrics, double minSavingsPercent, long fileSizeBytes = 0)
    {
        if (metrics.HasPackedMagic) return false;
        double maxFrac = Math.Max(metrics.XpressSavedFraction, metrics.LzmsSavedFraction);
        if (metrics.MaxEntropyBitsPerByte >= HighEntropyThreshold && metrics.LzmsSavedFraction < (minSavingsPercent / 100.0))
        {
            return false;
        }

        // For huge files (>= 100 MB), 3-7% savings can still reclaim >= 50 MB to several GB
        if (fileSizeBytes >= 100L * 1024 * 1024 && maxFrac >= 0.03 && (fileSizeBytes * maxFrac) >= 50L * 1024 * 1024)
        {
            return true;
        }

        return maxFrac * 100.0 >= minSavingsPercent;
    }

    public static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data)
        {
            counts[b]++;
        }

        double entropy = 0.0;
        double len = data.Length;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    private static bool HasKnownPackedMagic(string filePath, ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return false;

        // Zstd: 28 B5 2F FD
        if (header[0] == 0x28 && header[1] == 0xB5 && header[2] == 0x2F && header[3] == 0xFD) return true;
        // LZ4 frame: 04 22 4D 18
        if (header[0] == 0x04 && header[1] == 0x22 && header[2] == 0x4D && header[3] == 0x18) return true;
        // PKZip: 50 4B 03 04
        if (header[0] == 0x50 && header[1] == 0x4B && header[2] == 0x03 && header[3] == 0x04) return true;
        // Ogg: 4F 67 67 53
        if (header[0] == 0x4F && header[1] == 0x67 && header[2] == 0x67 && header[3] == 0x53) return true;
        // Bink video: BIK / KB2
        if ((header[0] == 'B' && header[1] == 'I' && header[2] == 'K') ||
            (header[0] == 'K' && header[1] == 'B' && header[2] == '2')) return true;

        // RIFF WAVE/Wwise: if PCM (tag 0x0001) allow compression; if Vorbis/Opus/Wwise compressed (non-PCM), skip
        var ext = Path.GetExtension(filePath);
        if ((ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) || ext.Equals(".wem", StringComparison.OrdinalIgnoreCase)) &&
            header.Length >= 22 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F')
        {
            ushort formatTag = BitConverter.ToUInt16(header.Slice(20, 2));
            if (formatTag != 1 && formatTag != 3) // Not PCM / IEEE float
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<EstimationResult> EstimateGameSavingsAsync(
        string folderPath,
        CompressionPreference preference,
        IReadOnlyCollection<string>? extraSkipExtensions,
        CancellationToken ct,
        CalibrationStore? calibration = null,
        double minSavingsPercent = 5.0,
        bool skipExecutablesAndShaders = false)
    {
        if (!Directory.Exists(folderPath) || PathSafety.IsSystemOrProtectedPath(folderPath))
        {
            return new EstimationResult(0, 0, 0, 0);
        }

        calibration ??= new CalibrationStore();
        int clusterSize = VolumeInspector.GetClusterSizeBytes(folderPath);
        long totalSize = 0;
        long projectedSavings = 0;
        long projectedLzxSavings = 0;
        int eligibleCount = 0;
        const int maxSamples = 40;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        var allEligible = new List<(string Path, long Length)>();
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

            if (ShouldSkipFile(file, len, extraSkipExtensions, clusterSize, skipExecutablesAndShaders))
            {
                continue;
            }

            eligibleCount++;
            allEligible.Add((file, len));
        }

        // Sample the largest files first so multi-GB packs are always measured directly
        var ordered = allEligible.OrderByDescending(x => x.Length).ToList();
        double lzxMultiplier = calibration.GetMultiplier(WofAlgorithm.Lzx);
        long sampledBytes = 0;
        long sampledProjBytes = 0;
        long sampledLzxProjBytes = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (file, len) = ordered[i];

            if (i < maxSamples && len >= SampleChunkBytes)
            {
                var metrics = await ProbeFileMultiOffsetAsync(file, len, ct).ConfigureAwait(false);
                sampledBytes += len;

                if (!IsWorthCompressing(metrics, minSavingsPercent, len))
                {
                    continue;
                }

                var targetAlgo = RecommendAlgorithmForFile(file, len, preference, metrics);
                double targetMult = calibration.GetMultiplier(targetAlgo);
                double baseFrac = targetAlgo == WofAlgorithm.Lzx ? metrics.LzmsSavedFraction : metrics.XpressSavedFraction;
                long rawEst = (long)(len * Math.Clamp(baseFrac * targetMult, 0.0, 0.72));
                long lzxEst = (long)(len * Math.Clamp(metrics.LzmsSavedFraction * lzxMultiplier, 0.0, 0.78));

                long rTarget = RoundDownToCluster(rawEst, clusterSize);
                long rLzx = RoundDownToCluster(lzxEst, clusterSize);
                projectedSavings += rTarget;
                projectedLzxSavings += rLzx;
                sampledProjBytes += rTarget;
                sampledLzxProjBytes += rLzx;
            }
            else
            {
                // Apply observed ratio from sampled files (conservative fallback)
                double obsRatio = sampledBytes > 0 ? (double)sampledProjBytes / sampledBytes : 0.05;
                double obsLzxRatio = sampledBytes > 0 ? (double)sampledLzxProjBytes / sampledBytes : 0.06;
                projectedSavings += RoundDownToCluster((long)(len * obsRatio), clusterSize);
                projectedLzxSavings += RoundDownToCluster((long)(len * obsLzxRatio), clusterSize);
            }
        }

        return new EstimationResult(totalSize, projectedSavings, projectedLzxSavings, eligibleCount);
    }

    public static async Task<List<ExtensionBreakdownItem>> InspectGameBreakdownAsync(
        string folderPath,
        CompressionPreference preference,
        IReadOnlyCollection<string>? extraSkipExtensions,
        CancellationToken ct)
    {
        if (!Directory.Exists(folderPath) || PathSafety.IsSystemOrProtectedPath(folderPath))
        {
            return [];
        }

        int clusterSize = VolumeInspector.GetClusterSizeBytes(folderPath);
        var groups = new Dictionary<string, (int Count, long TotalBytes, long Projected, string Note)>(StringComparer.OrdinalIgnoreCase);

        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        foreach (var file in Directory.EnumerateFiles(folderPath, "*", enumOpts))
        {
            ct.ThrowIfCancellationRequested();
            long len;
            try { len = new FileInfo(PathSafety.ToExtendedLongPath(file)).Length; }
            catch { continue; }

            var ext = Path.GetExtension(file);
            if (string.IsNullOrEmpty(ext)) ext = "(no ext)";

            bool skip = ShouldSkipFile(file, len, extraSkipExtensions, clusterSize);
            groups.TryGetValue(ext, out var cur);

            long est = 0;
            string note = skip ? "Skipped (media / tiny)" : "Eligible";
            if (!skip && len >= SampleChunkBytes && cur.Count < 3)
            {
                var metrics = await ProbeFileMultiOffsetAsync(file, len, ct).ConfigureAwait(false);
                if (!IsWorthCompressing(metrics, 5.0, len))
                {
                    note = metrics.HasPackedMagic ? "Already packed (magic)" : "High entropy / low gain";
                }
                else
                {
                    var algo = RecommendAlgorithmForFile(file, len, preference, metrics);
                    double frac = algo == WofAlgorithm.Lzx ? metrics.LzmsSavedFraction : metrics.XpressSavedFraction;
                    est = (long)(len * frac);
                    note = $"Compressible ({algo})";
                }
            }
            else if (!skip)
            {
                est = (long)(len * 0.10);
            }

            groups[ext] = (cur.Count + 1, cur.TotalBytes + len, cur.Projected + est, cur.Note ?? note);
        }

        return groups
            .OrderByDescending(kv => kv.Value.TotalBytes)
            .Take(15)
            .Select(kv => new ExtensionBreakdownItem(kv.Key, kv.Value.Count, kv.Value.TotalBytes, kv.Value.Projected, kv.Value.Note))
            .ToList();
    }

    private static long RoundDownToCluster(long bytes, int clusterSize) =>
        bytes <= 0 ? 0 : (bytes / clusterSize) * clusterSize;

    private static async Task<double> DeflateRatioAsync(byte[] input, int len, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            await deflate.WriteAsync(input.AsMemory(0, len), ct).ConfigureAwait(false);
        }
        return (double)ms.Length / len;
    }

    private static bool TryCompressCabinet(byte[] input, int inputLen, uint algorithm, out int compressedLen)
    {
        compressedLen = inputLen;
        IntPtr handle = IntPtr.Zero;
        try
        {
            if (!CreateCompressor(algorithm, IntPtr.Zero, out handle))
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

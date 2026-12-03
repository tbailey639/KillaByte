using System.Diagnostics;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.Core.Engine;

public sealed record BenchmarkResult(
    double ReadThroughputMbPerSec,
    double AverageReadLatencyMs,
    double CpuUsagePercent,
    int FilesSampled,
    double? OnePercentLowFps = null,
    double? PointOnePercentLowFps = null,
    bool UsedPresentMon = false);

public static class BenchmarkRunner
{
    public static async Task<BenchmarkResult> RunReadBenchmarkAsync(string folderPath, CancellationToken ct)
    {
        if (!Directory.Exists(folderPath) || PathSafety.IsSystemOrProtectedPath(folderPath))
        {
            return new BenchmarkResult(0, 0, 0, 0);
        }

        var files = Directory.EnumerateFiles(folderPath, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        }).Take(15).ToList();

        if (files.Count == 0)
        {
            return new BenchmarkResult(0, 0, 0, 0);
        }

        byte[] buffer = new byte[128 * 1024];
        long totalBytes = 0;
        var sw = Stopwatch.StartNew();
        var proc = Process.GetCurrentProcess();
        var cpuStart = proc.TotalProcessorTime;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var fs = new FileStream(
                    PathSafety.ToExtendedLongPath(file),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    buffer.Length,
                    useAsync: true);

                int read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false);
                totalBytes += read;
            }
            catch
            {
                // Skip unreadable
            }
        }

        sw.Stop();
        var cpuEnd = proc.TotalProcessorTime;
        double elapsedSec = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        double mbPerSec = (totalBytes / (1024.0 * 1024.0)) / elapsedSec;
        double avgLatencyMs = sw.Elapsed.TotalMilliseconds / files.Count;
        double cpuPct = Math.Clamp((cpuEnd - cpuStart).TotalMilliseconds / (sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0, 0, 100);

        return new BenchmarkResult(mbPerSec, avgLatencyMs, cpuPct, files.Count);
    }

    public static async Task<(double LaunchSeconds, bool Responded, BenchmarkResult? PresentMon)> RunLaunchBenchmarkAsync(
        string gameFolder,
        int captureSeconds,
        CancellationToken ct)
    {
        var exe = Directory.EnumerateFiles(gameFolder, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
            .FirstOrDefault(f => !Path.GetFileName(f).Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                                 !Path.GetFileName(f).Contains("crash", StringComparison.OrdinalIgnoreCase) &&
                                 !Path.GetFileName(f).Contains("redist", StringComparison.OrdinalIgnoreCase));

        if (exe is null)
        {
            return (0, false, null);
        }

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe) ?? gameFolder,
            UseShellExecute = true
        });

        if (proc is null) return (0, false, null);

        try
        {
            while (!proc.HasExited && sw.Elapsed.TotalSeconds < 12)
            {
                ct.ThrowIfCancellationRequested();
                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero && proc.Responding)
                {
                    break;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            sw.Stop();
            bool ok = !proc.HasExited && proc.Responding;
            BenchmarkResult? pm = null;
            if (ok && captureSeconds > 0)
            {
                pm = await TryCapturePresentMonAsync(proc.ProcessName, captureSeconds, ct).ConfigureAwait(false);
            }

            return (sw.Elapsed.TotalSeconds, ok, pm);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.CloseMainWindow();
                    await Task.Delay(400, CancellationToken.None).ConfigureAwait(false);
                    if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
        }
    }

    public static async Task<BenchmarkResult?> TryCapturePresentMonAsync(string processName, int durationSeconds, CancellationToken ct)
    {
        var presentMonPath = FindPresentMonExecutable();
        if (presentMonPath is null)
        {
            return null;
        }

        var tempCsv = Path.Combine(Path.GetTempPath(), $"kb_presentmon_{Guid.NewGuid():N}.csv");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = presentMonPath,
                Arguments = $"--process_name {processName} --timed {durationSeconds} --output_file \"{tempCsv}\" --terminate_after_timed",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            if (!File.Exists(tempCsv)) return null;
            var frameTimesMs = ParseMsBetweenPresents(tempCsv);
            if (frameTimesMs.Count < 10) return null;

            frameTimesMs.Sort();
            double p99 = frameTimesMs[(int)(frameTimesMs.Count * 0.99)];
            double p999 = frameTimesMs[Math.Min(frameTimesMs.Count - 1, (int)(frameTimesMs.Count * 0.999))];
            double onePctLowFps = p99 > 0 ? 1000.0 / p99 : 0;
            double pointOnePctLowFps = p999 > 0 ? 1000.0 / p999 : 0;

            return new BenchmarkResult(0, frameTimesMs.Average(), 0, frameTimesMs.Count, onePctLowFps, pointOnePctLowFps, true);
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempCsv)) File.Delete(tempCsv); } catch { }
        }
    }

    public static (bool HasRegression, string? Note) EvaluateRegression(GameHistoryEntry? before, BenchmarkResult after)
    {
        if (before is null) return (false, null);

        if (before.ReadThroughputMbPerSec is > 0 &&
            after.ReadThroughputMbPerSec > 0 &&
            after.ReadThroughputMbPerSec < before.ReadThroughputMbPerSec * 0.80)
        {
            return (true, $"Read throughput dropped from {before.ReadThroughputMbPerSec:F1} MB/s to {after.ReadThroughputMbPerSec:F1} MB/s. Consider Decompress / Undo.");
        }

        if (before.OnePercentLowFps is > 0 &&
            after.OnePercentLowFps is > 0 &&
            after.OnePercentLowFps < before.OnePercentLowFps * 0.93)
        {
            return (true, $"1% low FPS dropped from {before.OnePercentLowFps:F1} to {after.OnePercentLowFps:F1}. Consider rolling back.");
        }

        return (false, null);
    }

    private static string? FindPresentMonExecutable()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "PresentMon.exe");
        if (File.Exists(local)) return local;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "PresentMon.exe");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static List<double> ParseMsBetweenPresents(string csvPath)
    {
        var list = new List<double>();
        var lines = File.ReadAllLines(csvPath);
        if (lines.Length < 2) return list;

        var headers = lines[0].Split(',');
        int col = Array.FindIndex(headers, h => h.Trim().Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase));
        if (col < 0) return list;

        for (int i = 1; i < lines.Length; i++)
        {
            var cols = lines[i].Split(',');
            if (col < cols.Length && double.TryParse(cols[col], out double ms) && ms > 0)
            {
                list.Add(ms);
            }
        }

        return list;
    }
}

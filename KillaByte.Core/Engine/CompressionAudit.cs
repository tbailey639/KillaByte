using KillaByte.Core.Models;
using KillaByte.Core.Safety;

namespace KillaByte.Core.Engine;

public static class CompressionAudit
{
    public static Task<AuditSummary> AuditGameAsync(string folderPath, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(folderPath) || PathSafety.IsSystemOrProtectedPath(folderPath))
            {
                return new AuditSummary(0, 0, 0, 0, 0, 0);
            }

            int total = 0;
            int wofCount = 0;
            int legacyCount = 0;
            int uncompCount = 0;
            long logical = 0;
            long onDisk = 0;

            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var file in Directory.EnumerateFiles(folderPath, "*", enumOpts))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var extPath = PathSafety.ToExtendedLongPath(file);
                    var fi = new FileInfo(extPath);
                    long len = fi.Length;
                    long disk = WofEngine.GetCompressedSizeOnDisk(file);

                    total++;
                    logical += len;
                    onDisk += disk;

                    if (WofEngine.TryGetCompressionState(file, out _))
                    {
                        wofCount++;
                    }
                    else if (fi.Attributes.HasFlag(FileAttributes.Compressed))
                    {
                        legacyCount++;
                    }
                    else
                    {
                        uncompCount++;
                    }
                }
                catch { }
            }

            return new AuditSummary(total, wofCount, legacyCount, uncompCount, logical, onDisk);
        }, ct);
    }
}

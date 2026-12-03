using System.Text.Json;
using KillaByte.Core.Engine;
using KillaByte.Core.Models;

namespace KillaByte.Core.Safety;

public sealed class ManifestFileRecord
{
    public required string RelativePath { get; init; }
    public long Length { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public bool WasWofCompressed { get; init; }
}

public sealed class GameManifest
{
    public required string GameId { get; init; }
    public DateTime CapturedUtc { get; init; } = DateTime.UtcNow;
    public List<ManifestFileRecord> Files { get; init; } = [];
}

public sealed record OfflineChangeReport(int ChangedOrAddedCount, int UncompressedResetCount, bool HadManifest);

public sealed class GameManifestStore
{
    private readonly string _manifestDir;

    public GameManifestStore(string? baseDir = null)
    {
        var dir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KillaByte");
        _manifestDir = Path.Combine(dir, "manifests");
        Directory.CreateDirectory(_manifestDir);
    }

    public void SavePostCompressionManifest(string gameId, string installPath)
    {
        try
        {
            var records = new List<ManifestFileRecord>();
            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var file in Directory.EnumerateFiles(installPath, "*", enumOpts))
            {
                try
                {
                    var fi = new FileInfo(PathSafety.ToExtendedLongPath(file));
                    bool isWof = WofEngine.TryGetCompressionState(file, out _);
                    records.Add(new ManifestFileRecord
                    {
                        RelativePath = Path.GetRelativePath(installPath, file),
                        Length = fi.Length,
                        LastWriteUtc = fi.LastWriteTimeUtc,
                        WasWofCompressed = isWof
                    });
                }
                catch { }
            }

            var manifest = new GameManifest
            {
                GameId = gameId,
                CapturedUtc = DateTime.UtcNow,
                Files = records
            };

            var path = GetManifestPath(gameId);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(manifest));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public void ClearManifest(string gameId)
    {
        var path = GetManifestPath(gameId);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public OfflineChangeReport CheckOfflineChanges(string gameId, string installPath)
    {
        var path = GetManifestPath(gameId);
        if (!File.Exists(path) || !Directory.Exists(installPath))
        {
            return new OfflineChangeReport(0, 0, false);
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<GameManifest>(File.ReadAllText(path));
            if (manifest is null || manifest.Files.Count == 0)
            {
                return new OfflineChangeReport(0, 0, false);
            }

            var map = manifest.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            int changedOrAdded = 0;
            int resetToUncompressed = 0;

            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var file in Directory.EnumerateFiles(installPath, "*", enumOpts))
            {
                var rel = Path.GetRelativePath(installPath, file);
                if (!map.TryGetValue(rel, out var prev))
                {
                    changedOrAdded++;
                    continue;
                }

                try
                {
                    var fi = new FileInfo(PathSafety.ToExtendedLongPath(file));
                    bool timestampChanged = Math.Abs((fi.LastWriteTimeUtc - prev.LastWriteUtc).TotalSeconds) > 2.0;
                    if (fi.Length != prev.Length || timestampChanged)
                    {
                        changedOrAdded++;
                    }
                    else if (prev.WasWofCompressed && !WofEngine.TryGetCompressionState(file, out _))
                    {
                        resetToUncompressed++;
                    }
                }
                catch { }
            }

            return new OfflineChangeReport(changedOrAdded, resetToUncompressed, true);
        }
        catch
        {
            return new OfflineChangeReport(0, 0, false);
        }
    }

    private string GetManifestPath(string gameId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(gameId.Select(c => invalid.Contains(c) ? '_' : c));
        return Path.Combine(_manifestDir, $"{safe}.json");
    }
}

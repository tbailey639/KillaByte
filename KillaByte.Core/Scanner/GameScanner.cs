using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KillaByte.Core.Engine;
using KillaByte.Core.Models;
using KillaByte.Core.Safety;
using Microsoft.Win32;

namespace KillaByte.Core.Scanner;

public sealed partial class GameScanner
{
    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex("\"name\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AcfNameRegex();

    [GeneratedRegex("\"installdir\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AcfInstallDirRegex();

    [GeneratedRegex("\"appid\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AcfAppIdRegex();

    private static readonly (string Pattern, string EngineName)[] AntiCheatSignatures =
    [
        ("EasyAntiCheat", "Easy Anti-Cheat"),
        ("EAC", "Easy Anti-Cheat"),
        ("BattlEye", "BattlEye"),
        ("BEService", "BattlEye"),
        ("vanguard", "Riot Vanguard"),
        ("GameGuard", "nProtect GameGuard"),
        ("XIGNCODE", "XIGNCODE3"),
        ("Ricochet", "RICOCHET Anti-Cheat")
    ];

    public List<GameInfo> ScanAllLibraries(
        IEnumerable<string>? customFolders = null,
        CompatibilityDatabase? compatDb = null,
        GameHistoryStore? historyStore = null,
        AppSettings? settings = null,
        GameManifestStore? manifestStore = null)
    {
        var games = new List<GameInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(IEnumerable<GameInfo> batch)
        {
            foreach (var g in batch)
            {
                if (seenPaths.Add(g.InstallPath))
                {
                    games.Add(g);
                }
            }
        }

        AddUnique(ScanSteam());
        AddUnique(ScanEpic());
        AddUnique(ScanGogFromRegistry());
        AddUnique(ScanUbisoftFromRegistry());
        AddUnique(ScanEaFromRegistry());
        AddUnique(ScanBattleNetFromRegistry());
        AddUnique(ScanAdditionalLaunchersAndXbox());

        if (customFolders is not null)
        {
            foreach (var folder in customFolders)
            {
                if (!Directory.Exists(folder) || PathSafety.IsSystemOrProtectedPath(folder))
                {
                    continue;
                }

                if (seenPaths.Add(folder))
                {
                    var name = new DirectoryInfo(folder).Name;
                    games.Add(new GameInfo
                    {
                        Id = $"manual:{folder.ToLowerInvariant()}",
                        Title = name,
                        InstallPath = folder,
                        Launcher = LauncherType.Manual
                    });
                }
            }
        }

        var db = compatDb ?? new CompatibilityDatabase();
        var history = historyStore ?? new GameHistoryStore();
        var manifests = manifestStore ?? new GameManifestStore();

        foreach (var g in games)
        {
            g.DriveMedia = VolumeInspector.GetDriveMediaType(g.InstallPath);
            g.VolumeClusterSizeBytes = VolumeInspector.GetClusterSizeBytes(g.InstallPath);

            ClassifyGameSafety(g, history);

            var match = db.FindMatch(g.Title);
            if (match is not null)
            {
                g.Safety = match.Status;
                g.CompatibilityNotes = match.Notes;
                g.SafetyReason = match.Notes;
            }

            if (settings?.PerGameOverrides.TryGetValue(g.Id, out var ov) == true)
            {
                g.IsExcluded = ov.Excluded;
                g.AlgorithmOverride = ov.AlgorithmOverride;
            }

            // Detect offline patches or launcher Verify Integrity resets
            var offline = manifests.CheckOfflineChanges(g.Id, g.InstallPath);
            if (offline.HadManifest && (offline.ChangedOrAddedCount > 0 || offline.UncompressedResetCount > 0))
            {
                g.OfflineChangedFilesCount = offline.ChangedOrAddedCount + offline.UncompressedResetCount;
                g.NeedsRecompression = true;
                g.VerifyResetDetected = offline.UncompressedResetCount > 0;
            }
        }

        return games;
    }

    public static IReadOnlyCollection<string> CollectGameExecutableNames(IEnumerable<GameInfo> games)
    {
        var exes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            if (!Directory.Exists(game.InstallPath) || game.IsProtectedPackage) continue;

            try
            {
                foreach (var exe in Directory.EnumerateFiles(game.InstallPath, "*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }).Take(12))
                {
                    var name = Path.GetFileNameWithoutExtension(exe);
                    if (!name.Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("crash", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("redist", StringComparison.OrdinalIgnoreCase))
                    {
                        exes.Add(name);
                    }
                }
            }
            catch { }
        }

        return exes;
    }

    private IEnumerable<GameInfo> ScanSteam()
    {
        var results = new List<GameInfo>();
        var steamCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam")
        };

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (key?.GetValue("SteamPath") is string regPath)
                {
                    steamCandidates.Add(regPath.Replace('/', '\\'));
                }
            }
            catch { }
        }

        var libraryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in steamCandidates)
        {
            var vdfPath = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath)) continue;

            try
            {
                var content = File.ReadAllText(vdfPath);
                foreach (Match m in VdfPathRegex().Matches(content))
                {
                    var rawPath = m.Groups[1].Value.Replace(@"\\", @"\");
                    var steamApps = Path.Combine(rawPath, "steamapps");
                    if (Directory.Exists(steamApps)) libraryFolders.Add(steamApps);
                }
            }
            catch { }
        }

        foreach (var steamApps in libraryFolders)
        {
            IEnumerable<string> manifests;
            try { manifests = Directory.EnumerateFiles(steamApps, "appmanifest_*.acf"); }
            catch { continue; }

            foreach (var acf in manifests)
            {
                try
                {
                    var text = File.ReadAllText(acf);
                    var nameMatch = AcfNameRegex().Match(text);
                    var dirMatch = AcfInstallDirRegex().Match(text);
                    var idMatch = AcfAppIdRegex().Match(text);

                    if (!nameMatch.Success || !dirMatch.Success) continue;

                    var installPath = Path.Combine(steamApps, "common", dirMatch.Groups[1].Value);
                    if (!Directory.Exists(installPath)) continue;

                    results.Add(new GameInfo
                    {
                        Id = idMatch.Success ? $"steam:{idMatch.Groups[1].Value}" : $"steam:{dirMatch.Groups[1].Value}",
                        Title = nameMatch.Groups[1].Value,
                        InstallPath = installPath,
                        Launcher = LauncherType.Steam
                    });
                }
                catch { }
            }
        }

        return results;
    }

    private IEnumerable<GameInfo> ScanEpic()
    {
        var results = new List<GameInfo>();
        var manifestDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");

        if (!Directory.Exists(manifestDir)) return results;

        foreach (var itemFile in Directory.EnumerateFiles(manifestDir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(itemFile));
                var root = doc.RootElement;
                if (!root.TryGetProperty("DisplayName", out var nameProp) ||
                    !root.TryGetProperty("InstallLocation", out var locProp))
                {
                    continue;
                }

                var installPath = locProp.GetString();
                if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) continue;

                var appName = root.TryGetProperty("AppName", out var appProp) ? appProp.GetString() : installPath;
                results.Add(new GameInfo
                {
                    Id = $"epic:{appName}",
                    Title = nameProp.GetString() ?? "Unknown Epic Game",
                    InstallPath = installPath,
                    Launcher = LauncherType.Epic
                });
            }
            catch { }
        }

        return results;
    }

    private IEnumerable<GameInfo> ScanGogFromRegistry()
    {
        var results = new List<GameInfo>();
        if (!OperatingSystem.IsWindows()) return results;

        try
        {
            using var gogKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
            if (gogKey is null) return results;

            foreach (var subName in gogKey.GetSubKeyNames())
            {
                using var gameKey = gogKey.OpenSubKey(subName);
                var path = gameKey?.GetValue("path") as string;
                var name = gameKey?.GetValue("gameName") as string;
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;

                results.Add(new GameInfo
                {
                    Id = $"gog:{subName}",
                    Title = string.IsNullOrWhiteSpace(name) ? new DirectoryInfo(path).Name : name,
                    InstallPath = path,
                    Launcher = LauncherType.Gog
                });
            }
        }
        catch { }

        return results;
    }

    private IEnumerable<GameInfo> ScanUbisoftFromRegistry()
    {
        var results = new List<GameInfo>();
        if (!OperatingSystem.IsWindows()) return results;

        try
        {
            using var ubiKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
            if (ubiKey is null) return results;

            foreach (var subName in ubiKey.GetSubKeyNames())
            {
                using var gameKey = ubiKey.OpenSubKey(subName);
                var path = gameKey?.GetValue("InstallDir") as string;
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;

                var cleanPath = path.Replace('/', '\\').TrimEnd('\\');
                results.Add(new GameInfo
                {
                    Id = $"ubisoft:{subName}",
                    Title = new DirectoryInfo(cleanPath).Name,
                    InstallPath = cleanPath,
                    Launcher = LauncherType.Ubisoft
                });
            }
        }
        catch { }

        return results;
    }

    private IEnumerable<GameInfo> ScanEaFromRegistry()
    {
        var results = new List<GameInfo>();
        if (!OperatingSystem.IsWindows()) return results;

        foreach (var regRoot in new[] { @"SOFTWARE\WOW6432Node\EA Games", @"SOFTWARE\EA Games" })
        {
            try
            {
                using var eaKey = Registry.LocalMachine.OpenSubKey(regRoot);
                if (eaKey is null) continue;

                foreach (var subName in eaKey.GetSubKeyNames())
                {
                    using var gameKey = eaKey.OpenSubKey(subName);
                    var path = gameKey?.GetValue("Install Dir") as string;
                    if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;

                    var clean = path.TrimEnd('\\');
                    results.Add(new GameInfo
                    {
                        Id = $"ea:{subName.ToLowerInvariant()}",
                        Title = subName,
                        InstallPath = clean,
                        Launcher = LauncherType.Ea
                    });
                }
            }
            catch { }
        }

        return results;
    }

    private IEnumerable<GameInfo> ScanBattleNetFromRegistry()
    {
        var results = new List<GameInfo>();
        if (!OperatingSystem.IsWindows()) return results;

        try
        {
            using var uninst = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninst is null) return results;

            foreach (var subName in uninst.GetSubKeyNames())
            {
                using var appKey = uninst.OpenSubKey(subName);
                var pub = appKey?.GetValue("Publisher") as string;
                var loc = appKey?.GetValue("InstallLocation") as string;
                var name = appKey?.GetValue("DisplayName") as string;

                if (string.IsNullOrWhiteSpace(pub) ||
                    !pub.Contains("Blizzard", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(loc) ||
                    !Directory.Exists(loc) ||
                    string.Equals(name, "Battle.net", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                results.Add(new GameInfo
                {
                    Id = $"battlenet:{subName.ToLowerInvariant()}",
                    Title = name ?? new DirectoryInfo(loc).Name,
                    InstallPath = loc.TrimEnd('\\'),
                    Launcher = LauncherType.BattleNet
                });
            }
        }
        catch { }

        return results;
    }

    private IEnumerable<GameInfo> ScanAdditionalLaunchersAndXbox()
    {
        var results = new List<GameInfo>();
        var candidates = new List<(LauncherType Launcher, string Path, bool IsProtected)>
        {
            (LauncherType.Gog, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GOG Galaxy", "Games"), false),
            (LauncherType.Ea, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EA Games"), false),
            (LauncherType.Ubisoft, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Ubisoft", "Ubisoft Game Launcher", "games"), false),
            (LauncherType.BattleNet, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Battle.net"), false)
        };

        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var root = drive.RootDirectory.FullName;
            candidates.Add((LauncherType.XboxGamePass, Path.Combine(root, "XboxGames"), true));
            candidates.Add((LauncherType.Ea, Path.Combine(root, "EA Games"), false));

            // Parse .GamingRoot if Xbox app uses a custom folder on this drive
            var gamingRootFile = Path.Combine(root, ".GamingRoot");
            if (File.Exists(gamingRootFile))
            {
                try
                {
                    byte[] raw = File.ReadAllBytes(gamingRootFile);
                    var decoded = Encoding.Unicode.GetString(raw).Trim('\0', ' ', '\r', '\n');
                    // .GamingRoot starts with RGBX header bytes followed by relative folder path
                    int idx = decoded.IndexOf('\u0001');
                    var relFolder = idx >= 0 && idx + 1 < decoded.Length ? decoded[(idx + 1)..].Trim('\0') : "XboxGames";
                    var xboxPath = Path.Combine(root, relFolder);
                    if (Directory.Exists(xboxPath))
                    {
                        candidates.Add((LauncherType.XboxGamePass, xboxPath, true));
                    }
                }
                catch { }
            }
        }

        foreach (var (launcher, root, isProtected) in candidates)
        {
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root); }
            catch { continue; }

            foreach (var dir in dirs)
            {
                var name = new DirectoryInfo(dir).Name;
                if (name.Equals("Battle.net", StringComparison.OrdinalIgnoreCase)) continue;

                results.Add(new GameInfo
                {
                    Id = $"{launcher.ToString().ToLowerInvariant()}:{name.ToLowerInvariant()}",
                    Title = name,
                    InstallPath = dir,
                    Launcher = launcher,
                    IsProtectedPackage = isProtected
                });
            }
        }

        return results;
    }

    public static void ClassifyGameSafety(GameInfo game, GameHistoryStore? historyStore = null)
    {
        if (game.IsProtectedPackage || PathSafety.IsSystemOrProtectedPath(game.InstallPath))
        {
            game.Safety = SafetyStatus.Unsupported;
            game.IsProtectedPackage = true;
            game.SafetyReason = "Protected system or Xbox/Game Pass package; cannot be compressed.";
            return;
        }

        var drive = PathSafety.CheckDriveCompatibility(game.InstallPath);
        if (!drive.IsSupported)
        {
            game.Safety = SafetyStatus.Unsupported;
            game.SafetyReason = drive.Message;
            return;
        }

        if (HasDirectStorage(game.InstallPath))
        {
            game.IsDirectStorage = true;
            game.Safety = SafetyStatus.NotRecommended;
            game.SafetyReason = "Uses DirectStorage (detected via DLL, executable import, or loaded module). Excluded by default because Microsoft advises against NTFS compression for DirectStorage titles.";
            return;
        }

        var antiCheat = DetectAntiCheatEngine(game.InstallPath);
        if (antiCheat is not null)
        {
            game.HasAntiCheat = true;
            game.AntiCheatEngine = antiCheat;

            if (HasVerifiedAntiCheatHistory(game.Id, historyStore))
            {
                game.AntiCheatVerifiedSafe = true;
                game.Safety = SafetyStatus.Safe;
                game.SafetyReason = $"Verified by your local compression and benchmark history (originally flagged for {antiCheat}).";
            }
            else
            {
                game.AntiCheatVerifiedSafe = false;
                game.Safety = SafetyStatus.NotRecommended;
                game.SafetyReason = $"Includes {antiCheat}. Risk on untested anti-cheat titles is unknown; warning relaxes after you compress and benchmark cleanly.";
            }
        }
        else
        {
            game.Safety = SafetyStatus.Safe;
            game.SafetyReason = "Ready for transparent NTFS compression.";
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(game.InstallPath, "*", SearchOption.TopDirectoryOnly).Take(10))
            {
                if (WofEngine.TryGetCompressionState(file, out var algo))
                {
                    game.IsAlreadyCompressed = true;
                    game.CurrentAlgorithm = algo;
                    break;
                }
            }
        }
        catch { }
    }

    private static bool HasVerifiedAntiCheatHistory(string gameId, GameHistoryStore? historyStore)
    {
        if (historyStore is null) return false;
        var entries = historyStore.LoadHistory(gameId);
        int lastCompressIdx = entries.FindLastIndex(e => e.Action == "Compress");
        if (lastCompressIdx < 0) return false;

        int lastDecompressIdx = entries.FindLastIndex(e => e.Action == "Decompress");
        if (lastDecompressIdx > lastCompressIdx) return false;

        return entries.Skip(lastCompressIdx + 1).Any(e => e.Action == "Benchmark");
    }

    public static bool HasDirectStorage(string installPath)
    {
        try
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 6,
                IgnoreInaccessible = true
            };

            if (Directory.EnumerateFiles(installPath, "dstorage*.dll", enumOptions).Any())
            {
                return true;
            }

            if (HasLoadedDirectStorageModule(installPath))
            {
                return true;
            }

            foreach (var exe in Directory.EnumerateFiles(installPath, "*.exe", enumOptions).Take(6))
            {
                if (FileContainsAsciiBytes(exe, "dstorage.dll") || FileContainsAsciiBytes(exe, "dstoragecore.dll"))
                {
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static bool HasLoadedDirectStorageModule(string installPath)
    {
        try
        {
            var fullFolder = Path.GetFullPath(installPath).TrimEnd('\\') + "\\";
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var exePath = proc.MainModule?.FileName;
                    if (exePath is null || !exePath.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase)) continue;

                    foreach (ProcessModule mod in proc.Modules)
                    {
                        if (mod.ModuleName.Contains("dstorage", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        return false;
    }

    private static bool FileContainsAsciiBytes(string filePath, string needle)
    {
        try
        {
            var needleBytes = Encoding.ASCII.GetBytes(needle);
            using var fs = new FileStream(PathSafety.ToExtendedLongPath(filePath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int maxRead = (int)Math.Min(fs.Length, 4 * 1024 * 1024);
            byte[] buf = new byte[maxRead];
            int read = fs.Read(buf, 0, maxRead);
            return buf.AsSpan(0, read).IndexOf(needleBytes) >= 0;
        }
        catch { return false; }
    }

    public static string? DetectAntiCheatEngine(string installPath)
    {
        try
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 3,
                IgnoreInaccessible = true
            };

            foreach (var entry in Directory.EnumerateFileSystemEntries(installPath, "*", enumOptions).Take(600))
            {
                var name = Path.GetFileName(entry);
                foreach (var (pattern, engineName) in AntiCheatSignatures)
                {
                    if (name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        return engineName;
                    }
                }
            }
        }
        catch { }

        return null;
    }
}

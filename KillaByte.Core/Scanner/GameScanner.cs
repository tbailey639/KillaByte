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
        AppSettings? settings = null)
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
        AddUnique(ScanAdditionalLaunchers());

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
                    var info = new GameInfo
                    {
                        Id = $"manual:{folder.ToLowerInvariant()}",
                        Title = name,
                        InstallPath = folder,
                        Launcher = LauncherType.Manual
                    };
                    ClassifyGameSafety(info, historyStore);
                    games.Add(info);
                }
            }
        }

        var db = compatDb ?? new CompatibilityDatabase();
        var history = historyStore ?? new GameHistoryStore();

        foreach (var g in games)
        {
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
        }

        return games;
    }

    public static IReadOnlyCollection<string> CollectGameExecutableNames(IEnumerable<GameInfo> games)
    {
        var exes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            if (!Directory.Exists(game.InstallPath) || game.IsProtectedPackage)
            {
                continue;
            }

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
                    if (Directory.Exists(steamApps))
                    {
                        libraryFolders.Add(steamApps);
                    }
                }
            }
            catch { }
        }

        foreach (var steamApps in libraryFolders)
        {
            IEnumerable<string> manifests;
            try
            {
                manifests = Directory.EnumerateFiles(steamApps, "appmanifest_*.acf");
            }
            catch
            {
                continue;
            }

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

                    var game = new GameInfo
                    {
                        Id = idMatch.Success ? $"steam:{idMatch.Groups[1].Value}" : $"steam:{dirMatch.Groups[1].Value}",
                        Title = nameMatch.Groups[1].Value,
                        InstallPath = installPath,
                        Launcher = LauncherType.Steam
                    };
                    results.Add(game);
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

    private IEnumerable<GameInfo> ScanAdditionalLaunchers()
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
            candidates.Add((LauncherType.XboxGamePass, Path.Combine(drive.RootDirectory.FullName, "XboxGames"), true));
        }

        foreach (var (launcher, root, isProtected) in candidates)
        {
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (var dir in dirs)
            {
                var name = new DirectoryInfo(dir).Name;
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

        // Require at least one post-compression benchmark recorded after the latest Compress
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

            // Check loaded modules of any running process located inside this game folder
            if (HasLoadedDirectStorageModule(installPath))
            {
                return true;
            }

            // Scan main game executables for explicit dstorage.dll / dstoragecore.dll import references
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
                    if (exePath is null || !exePath.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (ProcessModule mod in proc.Modules)
                    {
                        if (mod.ModuleName.Contains("dstorage", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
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
        catch
        {
            return false;
        }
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

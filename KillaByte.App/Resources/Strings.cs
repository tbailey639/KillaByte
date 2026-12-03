using System.Globalization;
using System.Resources;

namespace KillaByte.App.Resources;

public static class Strings
{
    private static readonly ResourceManager ResourceManager =
        new("KillaByte.App.Resources.Strings", typeof(Strings).Assembly);

    public static CultureInfo? Culture { get; set; }

    public static string Get(string key) =>
        ResourceManager.GetString(key, Culture) ?? key;

    public static string AppTitle => Get(nameof(AppTitle));
    public static string AppSubtitle => Get(nameof(AppSubtitle));
    public static string FirstRunHeader => Get(nameof(FirstRunHeader));
    public static string FirstRunBody => Get(nameof(FirstRunBody));
    public static string SafeModeNotice => Get(nameof(SafeModeNotice));
    public static string DirectStorageWarningTitle => Get(nameof(DirectStorageWarningTitle));
    public static string AntiCheatWarningTitle => Get(nameof(AntiCheatWarningTitle));
    public static string ElevationPromptTitle => Get(nameof(ElevationPromptTitle));
    public static string ReadyStatus => Get(nameof(ReadyStatus));
    public static string ScanningStatus => Get(nameof(ScanningStatus));
}

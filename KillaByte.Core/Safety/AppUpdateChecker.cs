using System.Text.Json;

namespace KillaByte.Core.Safety;

public sealed record AppUpdateInfo(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestTag,
    string ReleaseUrl,
    string? DownloadUrl);

public static class AppUpdateChecker
{
    private const string LatestReleaseApi = "https://api.github.com/repos/tbailey639/KillaByte/releases/latest";

    public static async Task<AppUpdateInfo> CheckForUpdatesAsync(string currentVersion, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"KillaByte/{currentVersion}");

            var json = await client.GetStringAsync(LatestReleaseApi, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? currentVersion : currentVersion;
            var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? "https://github.com/tbailey639/KillaByte/releases" : "https://github.com/tbailey639/KillaByte/releases";
            string? assetUrl = null;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    if (asset.TryGetProperty("browser_download_url", out var dlProp))
                    {
                        assetUrl = dlProp.GetString();
                        break;
                    }
                }
            }

            bool newer = IsNewerVersion(currentVersion, tag);
            return new AppUpdateInfo(newer, currentVersion, tag, htmlUrl, assetUrl);
        }
        catch
        {
            return new AppUpdateInfo(false, currentVersion, currentVersion, "https://github.com/tbailey639/KillaByte/releases", null);
        }
    }

    public static bool IsNewerVersion(string current, string remoteTag)
    {
        if (Version.TryParse(current.TrimStart('v', 'V'), out var curVer) &&
            Version.TryParse(remoteTag.TrimStart('v', 'V'), out var remVer))
        {
            return remVer > curVer;
        }
        return false;
    }
}

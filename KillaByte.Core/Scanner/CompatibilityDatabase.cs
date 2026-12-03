using System.Text.Json;
using KillaByte.Core.Models;

namespace KillaByte.Core.Scanner;

public sealed class CompatibilityDatabase
{
    private readonly List<CompatibilityEntry> _entries = [];
    private readonly string _localDbPath;
    private readonly string _cacheDbPath;

    public CompatibilityDatabase(string? baseDir = null)
    {
        var dir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KillaByte");
        Directory.CreateDirectory(dir);
        _localDbPath = Path.Combine(dir, "compat-db.json");
        _cacheDbPath = Path.Combine(dir, "compat-db-cache.json");
        LoadDefaultsAndLocal();
    }

    private void LoadDefaultsAndLocal()
    {
        _entries.Clear();
        _entries.AddRange(
        [
            new CompatibilityEntry { GameName = "Forza Horizon 5", Status = SafetyStatus.NotRecommended, Notes = "Uses DirectStorage; excluded by default." },
            new CompatibilityEntry { GameName = "Ratchet & Clank: Rift Apart", Status = SafetyStatus.NotRecommended, Notes = "Uses DirectStorage; excluded by default." },
            new CompatibilityEntry { GameName = "Forspoken", Status = SafetyStatus.NotRecommended, Notes = "Uses DirectStorage; excluded by default." }
        ]);

        LoadJsonListIntoEntries(_cacheDbPath);
        LoadJsonListIntoEntries(_localDbPath);
    }

    public async Task<bool> RefreshRemoteAsync(string? feedUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(feedUrl) || !Uri.TryCreate(feedUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var json = await client.GetStringAsync(uri, ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<List<CompatibilityEntry>>(json);
            if (parsed is null || parsed.Count == 0)
            {
                return false;
            }

            var tmp = _cacheDbPath + ".tmp";
            await File.WriteAllTextAsync(tmp, json, ct).ConfigureAwait(false);
            File.Move(tmp, _cacheDbPath, overwrite: true);
            LoadDefaultsAndLocal();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void LoadJsonListIntoEntries(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<CompatibilityEntry>>(File.ReadAllText(path));
            if (items is null) return;
            foreach (var item in items)
            {
                // Local/newer overrides earlier entry with same name
                _entries.RemoveAll(e => e.GameName.Equals(item.GameName, StringComparison.OrdinalIgnoreCase));
                _entries.Add(item);
            }
        }
        catch
        {
            // Ignore malformed JSON
        }
    }

    public CompatibilityEntry? FindMatch(string gameTitle) =>
        _entries.FirstOrDefault(e => e.GameName.Equals(gameTitle, StringComparison.OrdinalIgnoreCase));
}

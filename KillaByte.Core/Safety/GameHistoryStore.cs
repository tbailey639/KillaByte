using System.Text.Json;
using KillaByte.Core.Models;

namespace KillaByte.Core.Safety;

public sealed class GameHistoryStore
{
    private readonly string _historyDir;

    public GameHistoryStore(string? baseDir = null)
    {
        var dir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KillaByte");
        _historyDir = Path.Combine(dir, "history");
        Directory.CreateDirectory(_historyDir);
    }

    public List<GameHistoryEntry> LoadHistory(string gameId)
    {
        var path = GetPath(gameId);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<GameHistoryEntry>>(File.ReadAllText(path)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void AppendEntry(string gameId, GameHistoryEntry entry)
    {
        var entries = LoadHistory(gameId);
        entries.Add(entry);
        var path = GetPath(gameId);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }

    private string GetPath(string gameId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(gameId.Select(c => invalid.Contains(c) ? '_' : c));
        return Path.Combine(_historyDir, $"{safe}.json");
    }
}

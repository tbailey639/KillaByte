using KillaByte.Core.Models;

namespace KillaByte.Core.Engine;

public sealed class UpdateWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];

    public event Action<GameInfo, string>? GameFilesChanged;

    public void WatchGames(IEnumerable<GameInfo> games)
    {
        Dispose();
        foreach (var game in games.Where(g => g.IsAlreadyCompressed && Directory.Exists(g.InstallPath)))
        {
            try
            {
                var watcher = new FileSystemWatcher(game.InstallPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    EnableRaisingEvents = true
                };

                watcher.Changed += (_, e) => OnChanged(game, e.FullPath);
                watcher.Created += (_, e) => OnChanged(game, e.FullPath);
                _watchers.Add(watcher);
            }
            catch
            {
                // Ignore folders that cannot be watched
            }
        }
    }

    private void OnChanged(GameInfo game, string filePath)
    {
        if (!WofEngine.TryGetCompressionState(filePath, out _))
        {
            game.NeedsRecompression = true;
            GameFilesChanged?.Invoke(game, filePath);
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers)
        {
            w.Dispose();
        }
        _watchers.Clear();
    }
}

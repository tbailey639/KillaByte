using System.IO.Compression;
using System.Text.Json;
using KillaByte.Core.Models;

namespace KillaByte.Core.Safety;

public sealed class JournalState
{
    public required string GameId { get; init; }
    public required string GameTitle { get; init; }
    public required string InstallPath { get; init; }
    public required bool IsDecompressing { get; init; }
    public WofAlgorithm Algorithm { get; init; }
    public HashSet<string> CompletedFiles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
}

public sealed class OperationJournal
{
    private readonly string _baseDir;
    private readonly string _journalDir;
    private readonly string _logsDir;
    private readonly string _crashMarkerPath;

    public OperationJournal(string? baseDir = null)
    {
        _baseDir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KillaByte");
        _journalDir = Path.Combine(_baseDir, "journal");
        _logsDir = Path.Combine(_baseDir, "logs");
        _crashMarkerPath = Path.Combine(_baseDir, "running.lock");

        Directory.CreateDirectory(_journalDir);
        Directory.CreateDirectory(_logsDir);
    }

    public bool DidCrashLastRun() => File.Exists(_crashMarkerPath);

    public void MarkAppStarted()
    {
        try
        {
            File.WriteAllText(_crashMarkerPath, DateTime.UtcNow.ToString("O"));
        }
        catch
        {
            // Ignore
        }
    }

    public void MarkAppCleanExit()
    {
        try
        {
            if (File.Exists(_crashMarkerPath))
            {
                File.Delete(_crashMarkerPath);
            }
        }
        catch
        {
            // Ignore
        }
    }

    public JournalState? LoadJournal(string gameId)
    {
        var path = GetJournalPath(gameId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<JournalState>(json);
        }
        catch
        {
            return null;
        }
    }

    public void SaveJournal(JournalState state)
    {
        var path = GetJournalPath(state.GameId);
        var tempPath = path + ".tmp";
        var json = JsonSerializer.Serialize(state);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);
    }

    public void ClearJournal(string gameId)
    {
        var path = GetJournalPath(gameId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public void AppendGameLog(string gameId, string message)
    {
        try
        {
            var logPath = Path.Combine(_logsDir, $"{SanitizeFileName(gameId)}.log");
            var line = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            File.AppendAllText(logPath, line);
        }
        catch
        {
            // Best effort
        }
    }

    public string GetGameLogPath(string gameId) =>
        Path.Combine(_logsDir, $"{SanitizeFileName(gameId)}.log");

    public string ExportDiagnosticsBundle(string destinationZipPath)
    {
        if (File.Exists(destinationZipPath))
        {
            File.Delete(destinationZipPath);
        }

        using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(_logsDir, "*.log"))
        {
            archive.CreateEntryFromFile(file, Path.Combine("logs", Path.GetFileName(file)));
        }

        foreach (var file in Directory.EnumerateFiles(_journalDir, "*.json"))
        {
            archive.CreateEntryFromFile(file, Path.Combine("journal", Path.GetFileName(file)));
        }

        return destinationZipPath;
    }

    private string GetJournalPath(string gameId) =>
        Path.Combine(_journalDir, $"{SanitizeFileName(gameId)}.json");

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
    }
}

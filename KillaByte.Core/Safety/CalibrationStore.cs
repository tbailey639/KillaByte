using System.Text.Json;
using KillaByte.Core.Models;

namespace KillaByte.Core.Safety;

public sealed class CalibrationProfile
{
    public Dictionary<WofAlgorithm, double> Multipliers { get; set; } = new()
    {
        [WofAlgorithm.Xpress4K] = 0.88,
        [WofAlgorithm.Xpress8K] = 0.94,
        [WofAlgorithm.Xpress16K] = 0.98,
        [WofAlgorithm.Lzx] = 1.12
    };
}

public sealed class CalibrationStore
{
    private readonly string _path;
    private CalibrationProfile _profile;

    public CalibrationStore(string? baseDir = null)
    {
        var dir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KillaByte");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "calibration.json");
        _profile = Load();
    }

    public double GetMultiplier(WofAlgorithm algo) =>
        _profile.Multipliers.TryGetValue(algo, out var val) ? Math.Clamp(val, 0.5, 1.5) : 1.0;

    public void RecordActualVsProjected(WofAlgorithm algo, long projectedBytes, long actualSavedBytes)
    {
        if (projectedBytes <= 1024 * 1024 || actualSavedBytes < 0)
        {
            return;
        }

        double observedFactor = (double)actualSavedBytes / projectedBytes;
        double current = GetMultiplier(algo);
        // Smooth exponential moving average so one unusual game doesn't skew all estimates
        double updated = Math.Clamp(current * 0.7 + (current * observedFactor) * 0.3, 0.5, 1.5);
        _profile.Multipliers[algo] = updated;
        Save();
    }

    private CalibrationProfile Load()
    {
        if (!File.Exists(_path)) return new CalibrationProfile();
        try
        {
            return JsonSerializer.Deserialize<CalibrationProfile>(File.ReadAllText(_path)) ?? new CalibrationProfile();
        }
        catch
        {
            return new CalibrationProfile();
        }
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_profile, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { }
    }
}

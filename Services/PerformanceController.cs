using System.IO;
using System.Text.Json;

namespace DynamicIslandNative.Services;

public enum PerformanceMode { Potato, Mid, HighEnd }

public sealed class PerformanceController
{
    public static PerformanceController Instance { get; } = new();

    public PerformanceMode Mode { get; private set; } = PerformanceMode.Mid;
    public int AnimationDurationMs => Mode switch { PerformanceMode.Potato => 70, PerformanceMode.HighEnd => 320, _ => 210 };
    public int CursorIdleIntervalMs => Mode switch { PerformanceMode.Potato => 100, PerformanceMode.HighEnd => 33, _ => 66 };
    public int CursorActiveIntervalMs => Mode switch { PerformanceMode.Potato => 33, PerformanceMode.HighEnd => 10, _ => 16 };
    public bool EnableShadows => Mode != PerformanceMode.Potato;

    public event Action? ModeChanged;

    private static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIslandNative", "perf_mode.json");

    public void Init()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            if (doc.RootElement.TryGetProperty("mode", out var m) && Enum.TryParse<PerformanceMode>(m.GetString(), true, out var parsed))
                Mode = parsed;
        }
        catch { }
    }

    public void SetMode(PerformanceMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new { mode = mode.ToString() }));
        }
        catch { }
        ModeChanged?.Invoke();
    }
}

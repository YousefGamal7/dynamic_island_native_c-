using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Win32;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Services;

public sealed class ThemePackageService
{
    public static ThemePackageService Instance { get; } = new();

    private readonly string _themesDir;
    private readonly string _configPath;

    public DynamicIslandThemeModel ActiveTheme { get; private set; } = new();
    public List<DynamicIslandThemeModel> InstalledThemes { get; private set; } = [];

    public event Action? ThemeChanged;

    private ThemePackageService()
    {
        _themesDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "dynamic_island", "themes");
        _configPath = Path.Combine(_themesDir, "theme_config.json");
    }

    public void Init()
    {
        try
        {
            Directory.CreateDirectory(_themesDir);
            EnsureBundledPresets();
            ReloadInstalledThemes();

            if (File.Exists(_configPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_configPath));
                var activePath = doc.RootElement.TryGetProperty("activeThemePath", out var p) ? p.GetString() : null;
                var match = InstalledThemes.FirstOrDefault(t => string.Equals(t.BasePath, activePath, StringComparison.OrdinalIgnoreCase));
                if (match != null) ActiveTheme = match;
            }
        }
        catch { }
    }

    public void ReloadInstalledThemes()
    {
        var list = new List<DynamicIslandThemeModel>();
        if (Directory.Exists(_themesDir))
        {
            foreach (var dir in Directory.GetDirectories(_themesDir))
            {
                var manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                try
                {
                    var model = JsonSerializer.Deserialize<DynamicIslandThemeModel>(File.ReadAllText(manifestPath));
                    if (model != null)
                    {
                        model.BasePath = dir;
                        list.Add(model);
                    }
                }
                catch { }
            }
        }
        InstalledThemes = list;
    }

    public void SetActiveTheme(DynamicIslandThemeModel theme)
    {
        ActiveTheme = theme;
        try
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(new { activeThemePath = theme.BasePath }));
        }
        catch { }
        ThemeChanged?.Invoke();
    }

    public DynamicIslandThemeModel? PickAndImportTheme()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Dynamic Island Theme (.ditheme)",
            Filter = "Dynamic Island Theme (*.ditheme;*.zip)|*.ditheme;*.zip"
        };
        if (dialog.ShowDialog() != true) return null;

        try
        {
            var targetDir = Path.Combine(_themesDir, $"theme_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            Directory.CreateDirectory(targetDir);
            ZipFile.ExtractToDirectory(dialog.FileName, targetDir, overwriteFiles: true);

            var manifestPath = Directory.GetFiles(targetDir, "manifest.json", SearchOption.AllDirectories).FirstOrDefault();
            if (manifestPath == null) return null;

            var model = JsonSerializer.Deserialize<DynamicIslandThemeModel>(File.ReadAllText(manifestPath));
            if (model == null) return null;

            model.BasePath = Path.GetDirectoryName(manifestPath)!;
            ReloadInstalledThemes();
            SetActiveTheme(model);
            return model;
        }
        catch { return null; }
    }

    private void EnsureBundledPresets()
    {
        WritePresetIfMissing("obsidian_minimal", new DynamicIslandThemeModel
        {
            ThemeName = "Obsidian Minimal",
            IslandConfig = new IslandConfig { BackgroundHex = "#09090B", AccentHex = "#5EEAD4", TextHex = "#FFFFFF", BorderRadius = 22 }
        });
        WritePresetIfMissing("cyberpunk_neon", new DynamicIslandThemeModel
        {
            ThemeName = "Cyberpunk Neon",
            IslandConfig = new IslandConfig { BackgroundHex = "#0B0F19", AccentHex = "#06B6D4", TextHex = "#F0FDFA", BorderRadius = 22 }
        });
        WritePresetIfMissing("arasaka", new DynamicIslandThemeModel
        {
            ThemeName = "Arasaka Red",
            IslandConfig = new IslandConfig { BackgroundHex = "#12080A", AccentHex = "#EF4444", TextHex = "#FFF1F2", BorderRadius = 20 }
        });
        WritePresetIfMissing("pure_white", new DynamicIslandThemeModel
        {
            ThemeName = "Pure White",
            AdaptiveColors = new AdaptiveColorsConfig { Enabled = false },
            IslandConfig = new IslandConfig { BackgroundHex = "#F8FAFC", AccentHex = "#0F172A", TextHex = "#0F172A", BorderRadius = 22, Opacity = 0.96 }
        });
    }

    private void WritePresetIfMissing(string folder, DynamicIslandThemeModel model)
    {
        var dir = Path.Combine(_themesDir, folder);
        var manifest = Path.Combine(dir, "manifest.json");
        if (File.Exists(manifest)) return;
        Directory.CreateDirectory(dir);
        File.WriteAllText(manifest, JsonSerializer.Serialize(model, new JsonSerializerOptions { WriteIndented = true }));
    }
}

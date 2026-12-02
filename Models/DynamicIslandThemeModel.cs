using System.Text.Json.Serialization;
using Color = System.Windows.Media.Color;

namespace DynamicIslandNative.Models;

public sealed class AdaptiveColorsConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("mode")] public string Mode { get; set; } = "vibrant";
    [JsonPropertyName("intensity")] public double Intensity { get; set; } = 0.70;
    [JsonPropertyName("autoContrastText")] public bool AutoContrastText { get; set; } = true;
    [JsonPropertyName("fallbackBackgroundColor")] public string FallbackBackgroundHex { get; set; } = "#0A0A0C";
    [JsonPropertyName("fallbackAccentColor")] public string FallbackAccentHex { get; set; } = "#38BDF8";
}

public sealed class IslandConfig
{
    [JsonPropertyName("backgroundColor")] public string BackgroundHex { get; set; } = "#09090B";
    [JsonPropertyName("accentColor")] public string AccentHex { get; set; } = "#5EEAD4";
    [JsonPropertyName("textColor")] public string TextHex { get; set; } = "#FFFFFF";
    [JsonPropertyName("borderRadius")] public double BorderRadius { get; set; } = 22.0;
    [JsonPropertyName("idleHeight")] public double IdleHeight { get; set; } = 38.0;
    [JsonPropertyName("expandedHeight")] public double ExpandedHeight { get; set; } = 300.0;
    [JsonPropertyName("opacity")] public double Opacity { get; set; } = 0.96;
    [JsonPropertyName("backgroundImage")] public string? BackgroundImage { get; set; }
}

public sealed class DynamicIslandThemeModel
{
    [JsonPropertyName("version")] public string Version { get; set; } = "1.0.0";
    [JsonPropertyName("themeName")] public string ThemeName { get; set; } = "Default Midnight Glass";
    [JsonIgnore] public string BasePath { get; set; } = string.Empty;
    [JsonPropertyName("adaptiveColors")] public AdaptiveColorsConfig AdaptiveColors { get; set; } = new();
    [JsonPropertyName("islandConfig")] public IslandConfig IslandConfig { get; set; } = new();

    public static Color ParseHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            var clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6) clean = "FF" + clean;
            if (clean.Length == 8)
            {
                var a = Convert.ToByte(clean[..2], 16);
                var r = Convert.ToByte(clean[2..4], 16);
                var g = Convert.ToByte(clean[4..6], 16);
                var b = Convert.ToByte(clean[6..8], 16);
                return Color.FromArgb(a, r, g, b);
            }
        }
        catch { }
        return fallback;
    }
}

using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;

namespace DynamicIslandNative.Models;

public sealed record MediaState
{
    public string Title { get; init; } = "No Media Playing";
    public string Artist { get; init; } = "Idle";
    public string Album { get; init; } = string.Empty;
    public bool IsPlaying { get; init; }
    public bool HasActiveSession { get; init; }
    public byte[]? ThumbnailBytes { get; init; }
    public BitmapImage? ThumbnailImage { get; init; }
    public double PositionSeconds { get; init; }
    public double DurationSeconds { get; init; } = 180.0;
    public string SourceApp { get; init; } = string.Empty;
    public Color PosterColor { get; init; } = Color.FromRgb(0xA8, 0x55, 0xF7);
    public Color SecondaryPosterColor { get; init; } = Color.FromRgb(0x3B, 0x07, 0x64);

    public bool IsMediaActive =>
        HasActiveSession && !string.IsNullOrWhiteSpace(Title) && Title != "No Media Playing";

    public static MediaState Idle { get; } = new();
}

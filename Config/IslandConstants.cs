using Size = System.Windows.Size;

namespace DynamicIslandNative.Config;

public enum IslandState
{
    Compact,
    MediaCompact,
    Alert,
    Expanded
}

public static class IslandConstants
{
    // Fixed host window bounds to eliminate resize stutter
    public const double FixedWindowWidth = 720;
    public const double FixedWindowHeight = 390;

    // Island capsule dimensions matching the Matte Obsidian HUD Suite
    public static readonly Size CompactSize = new(156, 32);
    public static readonly Size CompactGameSize = new(276, 44);
    public static readonly Size MediaCompactSize = new(288, 46);
    public static readonly Size VolumeHudSize = new(270, 38);
    public static readonly Size AlertSize = new(420, 72);
    public static readonly Size ExpandedSize = new(660, 334);

    // Timings
    public const int ExpandDurationMs = 220;
    public const int ShrinkDurationMs = 210;
    public const int AlertAutoDismissMs = 4000;
    public const int VolumeHudDismissMs = 1600;

    // Top margin from primary screen edge
    public const double TopOffset = 10.0;

    // Loopback IPC server port
    public const int IpcPort = 3030;
}

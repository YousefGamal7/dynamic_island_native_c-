namespace DynamicIslandNative.Models;

public sealed record SystemTelemetry
{
    public int Fps { get; init; } = 144;
    public bool HasRealFps { get; init; }
    public int CpuUsage { get; init; }
    public int CpuTemp { get; init; } = 54;
    public int GpuTemp { get; init; } = 58;
    public int GpuUtil { get; init; } = 24;
    public double VramUsedGb { get; init; } = 2.4;
    public double VramTotalGb { get; init; } = 8.0;
    public bool IsFullscreenGame { get; init; }
    public string ActiveGameName { get; init; } = string.Empty;
    public bool AutoGameOverlay { get; init; } = true;
    public bool MicActive { get; init; }
    public bool CamActive { get; init; }
    public bool IsRecording { get; init; }
    public bool IsBluetoothOn { get; init; } = true;
    public bool HwAccel { get; init; } = true;
    public bool ClickThroughGameMode { get; init; }
    public bool IsArabic { get; init; }
    public bool ShowMiniPillLyrics { get; init; } = true;
    public bool UsePosterOnlyArt { get; init; }
    public string ApprovalSoundPack { get; init; } = "Windows11";
    public bool UseMacNotchMode { get; init; }
    public string BackgroundPhotoPath { get; init; } = string.Empty;
}

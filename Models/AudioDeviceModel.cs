namespace DynamicIslandNative.Models;

public sealed record AudioDeviceModel(
    string Id,
    string Name,
    string Type,
    bool IsDefault = false,
    bool IsConnected = true
);

public sealed record AppAudioSessionModel(
    string Id,
    string Name,
    int ProcessId,
    double Volume,
    bool IsMuted,
    string State,
    string ColorHex
)
{
    public bool IsPlaying => string.Equals(State, "Playing", StringComparison.OrdinalIgnoreCase);
}

public sealed record WifiNetworkModel(
    string Ssid,
    int SignalQuality,
    bool IsSecured,
    bool IsConnected
);

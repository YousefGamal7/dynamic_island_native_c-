namespace DynamicIslandNative.Models;

public sealed record LapItem(
    int LapNum,
    string LapTimeStr,
    long DurationMs,
    bool IsFastest = false,
    bool IsSlowest = false
);

public sealed record TimerState
{
    public int SecondsRemaining { get; init; } = 1500; // 25:00
    public int TotalSeconds { get; init; } = 1500;
    public bool IsRunning { get; init; }
    public string EndsAt { get; init; } = "Ends at --:--";
    public double Progress { get; init; } = 0.208;

    public string TimeStr => $"{SecondsRemaining / 60:D2}:{SecondsRemaining % 60:D2}";
}

public sealed record StopwatchState
{
    public bool IsRunning { get; init; }
    public long ElapsedMs { get; init; }
    public string MainStr { get; init; } = "00:00";
    public string SubStr { get; init; } = ".00";
    public string CurrentLapStr { get; init; } = "Lap 1 · 00:00.00";
    public IReadOnlyList<LapItem> Laps { get; init; } = Array.Empty<LapItem>();
}

using System.Diagnostics;
using System.Windows.Threading;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Services;

public sealed class TimerStopwatchService : IDisposable
{
    private DispatcherTimer? _countdownTimer;
    private DispatcherTimer? _stopwatchTimer;
    private Stopwatch? _sw;
    private long _swBaseMs;
    private long _currentLapStartMs;
    private readonly List<LapItem> _rawLaps = [];

    public TimerState Timer { get; private set; } = new();
    public StopwatchState Stopwatch { get; private set; } = new();
    public bool IsTimerRunning => Timer.IsRunning;
    public bool IsStopwatchRunning => Stopwatch.IsRunning;

    public event Action? StateChanged;

    public TimerStopwatchService()
    {
        Timer = Timer with { EndsAt = CalcEndsAt(Timer.SecondsRemaining) };
    }

    public void TimerPlayPause()
    {
        if (Timer.IsRunning)
        {
            _countdownTimer?.Stop();
            _countdownTimer = null;
            Timer = Timer with { IsRunning = false };
            StateChanged?.Invoke();
            return;
        }

        int rem = Timer.SecondsRemaining > 0 ? Timer.SecondsRemaining : (Timer.TotalSeconds > 0 ? Timer.TotalSeconds : 1500);
        Timer = Timer with { SecondsRemaining = rem, IsRunning = true, EndsAt = CalcEndsAt(rem) };
        StateChanged?.Invoke();

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) =>
        {
            if (Timer.SecondsRemaining > 1)
            {
                int next = Timer.SecondsRemaining - 1;
                Timer = Timer with
                {
                    SecondsRemaining = next,
                    Progress = Math.Clamp(next / 7200.0, 0, 1),
                    EndsAt = CalcEndsAt(next)
                };
            }
            else
            {
                _countdownTimer?.Stop();
                _countdownTimer = null;
                Timer = Timer with { SecondsRemaining = 0, IsRunning = false, EndsAt = "Timer complete", Progress = 0 };
            }
            StateChanged?.Invoke();
        };
        _countdownTimer.Start();
    }

    public void TimerReset()
    {
        _countdownTimer?.Stop();
        _countdownTimer = null;
        int total = Timer.TotalSeconds > 0 ? Timer.TotalSeconds : 1500;
        Timer = Timer with
        {
            SecondsRemaining = total,
            IsRunning = false,
            EndsAt = CalcEndsAt(total),
            Progress = Math.Clamp(total / 7200.0, 0, 1)
        };
        StateChanged?.Invoke();
    }

    public void TimerSetPreset(int minutes)
    {
        int secs = minutes == 1 ? Timer.SecondsRemaining + 60 : minutes * 60;
        int total = minutes == 1 ? Timer.TotalSeconds + 60 : secs;
        TimerSetSeconds(secs, total);
    }

    public void TimerAddSeconds(int deltaSeconds)
    {
        int secs = Math.Max(30, Timer.SecondsRemaining + deltaSeconds);
        int total = Math.Max(secs, Timer.TotalSeconds + deltaSeconds);
        TimerSetSeconds(secs, total);
    }

    public void TimerSetSeconds(int seconds, int? totalOverride = null)
    {
        int secs = Math.Max(30, seconds);
        int total = Math.Max(secs, totalOverride ?? secs);
        Timer = Timer with
        {
            SecondsRemaining = secs,
            TotalSeconds = total,
            EndsAt = CalcEndsAt(secs),
            Progress = total > 0 ? Math.Clamp(secs / (double)total, 0, 1) : 0
        };
        StateChanged?.Invoke();
    }

    public void TimerScrub(double fraction)
    {
        int mins = Math.Clamp((int)Math.Round(fraction * 120.0), 1, 120);
        int secs = mins * 60;
        Timer = Timer with
        {
            SecondsRemaining = secs,
            TotalSeconds = secs,
            EndsAt = CalcEndsAt(secs),
            Progress = Math.Clamp(secs / 7200.0, 0, 1)
        };
        StateChanged?.Invoke();
    }

    public void StopwatchStartStop()
    {
        if (Stopwatch.IsRunning)
        {
            _stopwatchTimer?.Stop();
            _stopwatchTimer = null;
            _swBaseMs = Stopwatch.ElapsedMs;
            _sw?.Stop();
            Stopwatch = Stopwatch with { IsRunning = false };
            StateChanged?.Invoke();
            return;
        }

        _sw = System.Diagnostics.Stopwatch.StartNew();
        Stopwatch = Stopwatch with { IsRunning = true };
        StateChanged?.Invoke();

        _stopwatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _stopwatchTimer.Tick += (_, _) =>
        {
            long elapsed = _swBaseMs + (_sw?.ElapsedMilliseconds ?? 0);
            long lapMs = Math.Max(0, elapsed - _currentLapStartMs);
            Stopwatch = Stopwatch with
            {
                ElapsedMs = elapsed,
                MainStr = $"{(elapsed / 60000) % 60:D2}:{(elapsed / 1000) % 60:D2}",
                SubStr = $".{(elapsed % 1000) / 10:D2}",
                CurrentLapStr = $"Lap {_rawLaps.Count + 1} · {(lapMs / 60000) % 60:D2}:{(lapMs / 1000) % 60:D2}.{(lapMs % 1000) / 10:D2}"
            };
            StateChanged?.Invoke();
        };
        _stopwatchTimer.Start();
    }

    public void StopwatchLapOrReset()
    {
        if (Stopwatch.IsRunning)
        {
            long elapsed = _swBaseMs + (_sw?.ElapsedMilliseconds ?? 0);
            long dur = Math.Max(0, elapsed - _currentLapStartMs);
            string str = $"{(dur / 60000) % 60:D2}:{(dur / 1000) % 60:D2}.{(dur % 1000) / 10:D2}";
            _rawLaps.Add(new LapItem(_rawLaps.Count + 1, str, dur));
            _currentLapStartMs = elapsed;

            long min = _rawLaps.Min(l => l.DurationMs);
            long max = _rawLaps.Max(l => l.DurationMs);
            bool multi = _rawLaps.Count >= 2 && min != max;
            var formatted = _rawLaps.AsEnumerable().Reverse()
                .Select(l => l with { IsFastest = multi && l.DurationMs == min, IsSlowest = multi && l.DurationMs == max })
                .ToList();

            Stopwatch = Stopwatch with { Laps = formatted };
            StateChanged?.Invoke();
        }
        else
        {
            _stopwatchTimer?.Stop();
            _stopwatchTimer = null;
            _sw?.Stop();
            _swBaseMs = 0;
            _currentLapStartMs = 0;
            _rawLaps.Clear();
            Stopwatch = new StopwatchState();
            StateChanged?.Invoke();
        }
    }

    private static string CalcEndsAt(int remainingSecs)
    {
        if (remainingSecs <= 0) return "Timer complete";
        var end = DateTime.Now.AddSeconds(remainingSecs);
        return $"Ends at {end:h:mm tt}";
    }

    public void Dispose()
    {
        _countdownTimer?.Stop();
        _stopwatchTimer?.Stop();
    }
}

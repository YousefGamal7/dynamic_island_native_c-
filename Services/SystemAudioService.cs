using System.Windows.Threading;
using DynamicIslandNative.Models;
using DynamicIslandNative.Native;

namespace DynamicIslandNative.Services;

public sealed class SystemAudioService : IDisposable
{
    private readonly CoreAudioInterop _audio = new();
    private DispatcherTimer? _micTimer;

    public double Volume { get; private set; }
    public bool IsMuted { get; private set; }
    public double MicVolume { get; private set; }
    public bool IsMicMuted { get; private set; }
    public double MicLevel { get; private set; }
    public List<AudioDeviceModel> OutputDevices { get; private set; } = [];
    public List<AudioDeviceModel> InputDevices { get; private set; } = [];
    public List<AppAudioSessionModel> AppSessions { get; private set; } = [];

    public event Action? StateChanged;
    public event Action? DevicesChanged;
    public event Action<double, bool>? HardwareVolumeChanged;

    public SystemAudioService()
    {
        Volume = _audio.GetMasterVolume();
        IsMuted = _audio.IsMuted();
        MicVolume = _audio.GetMicVolume();
        IsMicMuted = _audio.IsMicMuted();

        _audio.OnMasterVolumeChanged += (vol, muted) =>
        {
            if (Math.Abs(Volume - vol) > 0.002 || IsMuted != muted)
            {
                Volume = vol;
                IsMuted = muted;
                HardwareVolumeChanged?.Invoke(vol, muted);
                StateChanged?.Invoke();
            }
        };
    }

    public void SetVolume(double vol)
    {
        Volume = Math.Clamp(vol, 0.0, 1.0);
        if (IsMuted && Volume > 0) IsMuted = false;
        _audio.SetMasterVolume(Volume);
        StateChanged?.Invoke();
    }

    public void ToggleMute()
    {
        IsMuted = !IsMuted;
        _audio.SetMuted(IsMuted);
        StateChanged?.Invoke();
    }

    public void SetMicVolume(double vol)
    {
        MicVolume = Math.Clamp(vol, 0.0, 1.0);
        if (IsMicMuted && MicVolume > 0) IsMicMuted = false;
        _audio.SetMicVolume(MicVolume);
        StateChanged?.Invoke();
    }

    public void ToggleMicMute()
    {
        IsMicMuted = !IsMicMuted;
        _audio.SetMicMuted(IsMicMuted);
        if (IsMicMuted) MicLevel = 0;
        StateChanged?.Invoke();
    }

    public void LoadDevicesAndSessions()
    {
        OutputDevices = _audio.GetAudioDevices(isCapture: false);
        InputDevices = _audio.GetAudioDevices(isCapture: true);
        AppSessions = _audio.GetAppAudioSessions();
        DevicesChanged?.Invoke();
    }

    public void SetDefaultDevice(string deviceId)
    {
        _audio.SetDefaultAudioDevice(deviceId);
        LoadDevicesAndSessions();
    }

    public void SetAppVolume(int pid, double vol)
    {
        _audio.SetAppVolume(pid, vol);
        AppSessions = AppSessions.Select(s => s.ProcessId == pid ? s with { Volume = vol } : s).ToList();
        StateChanged?.Invoke();
    }

    public void ToggleAppMute(int pid)
    {
        var target = AppSessions.FirstOrDefault(s => s.ProcessId == pid);
        if (target == null) return;
        bool next = !target.IsMuted;
        _audio.SetAppMuted(pid, next);
        AppSessions = AppSessions.Select(s => s.ProcessId == pid ? s with { IsMuted = next } : s).ToList();
        StateChanged?.Invoke();
    }

    public void StartMicMonitoring(int intervalMs = 80)
    {
        LoadDevicesAndSessions();
        StopMicMonitoring();
        _micTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        _micTimer.Tick += (_, _) =>
        {
            double lvl = IsMicMuted ? 0.0 : _audio.GetMicPeakLevel();
            if (Math.Abs(MicLevel - lvl) > 0.02)
            {
                MicLevel = lvl;
                StateChanged?.Invoke();
            }
        };
        _micTimer.Start();
    }

    public void StopMicMonitoring()
    {
        _micTimer?.Stop();
        _micTimer = null;
        MicLevel = 0.0;
    }

    public void Dispose()
    {
        StopMicMonitoring();
        _audio.Dispose();
    }
}

using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32;
using DynamicIslandNative.Models;
using DynamicIslandNative.Native;

namespace DynamicIslandNative.Services;

public sealed class SystemTelemetryService : IDisposable
{
    private readonly TelemetryInterop _interop = new();
    private readonly DispatcherTimer _timer;
    private bool _manualGameMode;

    public SystemTelemetry Telemetry { get; private set; } = new();
    public bool IsArabic => Telemetry.IsArabic;
    public bool IsGameModeActive => Telemetry.IsFullscreenGame;

    public event Action? StateChanged;

    public SystemTelemetryService()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _timer.Tick += (_, _) => Refresh();
        LoadSettings();
        Refresh();
        _timer.Start();
    }

    public void Refresh()
    {
        var next = _interop.QueryTelemetry(Telemetry);
        if (_manualGameMode)
            next = next with { IsFullscreenGame = Telemetry.IsFullscreenGame };

        if (next != Telemetry)
        {
            Telemetry = next;
            if (_timer != null)
                _timer.Interval = TimeSpan.FromMilliseconds(IsGameModeActive ? 1000 : 1500);
            StateChanged?.Invoke();
        }
    }

    public void ToggleGameMode()
    {
        _manualGameMode = !_manualGameMode || !Telemetry.IsFullscreenGame;
        bool nextActive = !Telemetry.IsFullscreenGame;
        if (!nextActive) _manualGameMode = false;
        Telemetry = Telemetry with
        {
            IsFullscreenGame = nextActive,
            ActiveGameName = nextActive && string.IsNullOrWhiteSpace(Telemetry.ActiveGameName) ? "Game Mode" : (nextActive ? Telemetry.ActiveGameName : string.Empty)
        };
        _timer.Interval = TimeSpan.FromMilliseconds(IsGameModeActive ? 1000 : 2000);
        StateChanged?.Invoke();
    }

    public void ToggleAutoGameOverlay()
    {
        Telemetry = Telemetry with { AutoGameOverlay = !Telemetry.AutoGameOverlay };
        SaveSettings();
        Refresh();
        StateChanged?.Invoke();
    }

    public void ToggleLanguage()
    {
        Telemetry = Telemetry with { IsArabic = !Telemetry.IsArabic };
        SaveSettings();
        StateChanged?.Invoke();
    }

    public void ToggleClickThrough()
    {
        Telemetry = Telemetry with { ClickThroughGameMode = !Telemetry.ClickThroughGameMode };
        SaveSettings();
        StateChanged?.Invoke();
    }

    public void ToggleHwAccel()
    {
        Telemetry = Telemetry with { HwAccel = !Telemetry.HwAccel };
        SaveSettings();
        StateChanged?.Invoke();
    }

    public void ToggleMiniPillLyrics()
    {
        Telemetry = Telemetry with { ShowMiniPillLyrics = !Telemetry.ShowMiniPillLyrics };
        SaveSettings();
        StateChanged?.Invoke();
    }

    public void SetPosterOnlyArt(bool posterOnly)
    {
        if (Telemetry.UsePosterOnlyArt == posterOnly) return;
        Telemetry = Telemetry with { UsePosterOnlyArt = posterOnly };
        SaveSettings();
        StateChanged?.Invoke();
    }

    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DynamicNotch";

    public bool IsAutoStartEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
                return key?.GetValue(RunValueName) is string val && !string.IsNullOrWhiteSpace(val);
            }
            catch { return false; }
        }
    }

    public void ToggleAutoStart() => SetAutoStart(!IsAutoStartEnabled);

    public void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistryPath);
            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                    key.SetValue(RunValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
        StateChanged?.Invoke();
    }

    public void OpenBluetooth() => TelemetryInterop.OpenBluetoothSettings();
    public void TakeScreenshot() => Win32Interop.TriggerWindowsScreenshot();

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "dynamic_island", "settings_config.json");

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            var r = doc.RootElement;
            Telemetry = Telemetry with
            {
                HwAccel = r.TryGetProperty("hwAccel", out var hw) ? hw.GetBoolean() : Telemetry.HwAccel,
                ClickThroughGameMode = r.TryGetProperty("clickThroughGameMode", out var ct) && ct.GetBoolean(),
                IsArabic = r.TryGetProperty("isArabic", out var ar) && ar.GetBoolean(),
                ShowMiniPillLyrics = !r.TryGetProperty("showMiniPillLyrics", out var ml) || ml.GetBoolean(),
                UsePosterOnlyArt = r.TryGetProperty("usePosterOnlyArt", out var po) && po.GetBoolean(),
                AutoGameOverlay = !r.TryGetProperty("autoGameOverlay", out var ag) || ag.GetBoolean()
            };
        }
        catch { }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var json = JsonSerializer.Serialize(new
            {
                hwAccel = Telemetry.HwAccel,
                clickThroughGameMode = Telemetry.ClickThroughGameMode,
                isArabic = Telemetry.IsArabic,
                showMiniPillLyrics = Telemetry.ShowMiniPillLyrics,
                usePosterOnlyArt = Telemetry.UsePosterOnlyArt,
                autoGameOverlay = Telemetry.AutoGameOverlay
            });
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }

    public void Dispose()
    {
        _timer.Stop();
        _interop.Dispose();
    }
}

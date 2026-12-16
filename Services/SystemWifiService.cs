using System.Windows.Threading;
using DynamicIslandNative.Models;
using DynamicIslandNative.Native;

namespace DynamicIslandNative.Services;

public sealed class SystemWifiService : IDisposable
{
    private readonly WlanApiInterop _wlan = new();
    private readonly DispatcherTimer _pollTimer;

    public bool HasWifiAdapter { get; private set; }
    public bool IsConnected { get; private set; }
    public string Ssid { get; private set; } = "Disconnected";
    public int SignalQuality { get; private set; }
    public List<WifiNetworkModel> AvailableNetworks { get; private set; } = [];

    public event Action? StateChanged;

    public SystemWifiService()
    {
        HasWifiAdapter = _wlan.HasWifiInterface();
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        if (!HasWifiAdapter)
        {
            Ssid = "No Wi-Fi";
            return;
        }

        Refresh();
        _pollTimer.Tick += (_, _) => Refresh();
        _pollTimer.Start();
    }

    public void Refresh()
    {
        if (!HasWifiAdapter) return;
        var (connected, ssid, quality) = _wlan.GetCurrentStatus();
        if (connected != IsConnected || ssid != Ssid || Math.Abs(quality - SignalQuality) >= 3)
        {
            IsConnected = connected;
            Ssid = ssid;
            SignalQuality = quality;
            StateChanged?.Invoke();
        }
    }

    public void ScanNetworks()
    {
        if (!HasWifiAdapter)
        {
            AvailableNetworks = [];
            StateChanged?.Invoke();
            return;
        }
        Refresh();
        AvailableNetworks = _wlan.GetAvailableNetworks(IsConnected ? Ssid : null);
        StateChanged?.Invoke();
    }

    public async Task<bool> ConnectAsync(string ssid)
    {
        bool ok = await WlanApiInterop.ConnectWithNetshAsync(ssid);
        await Task.Delay(800);
        ScanNetworks();
        return ok;
    }

    public void OpenSettings() => WlanApiInterop.OpenWifiSettings();

    public void Dispose()
    {
        _pollTimer.Stop();
        _wlan.Dispose();
    }
}

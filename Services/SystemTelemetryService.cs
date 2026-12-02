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
    public bool IsEtwFpsActive => _interop.IsEtwFpsActive;

    public static bool TryEnableEtwFpsForCurrentUser()
    {
        try
        {
            // Relaunch DynamicIsland.exe itself (a GUI WinExe — ZERO terminal window ever flashes!)
            // with --enable-fps so UAC displays Dynamic Notch's own icon & name instead of cmd/net.exe.
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--enable-fps",
                Verb = "runas",
                UseShellExecute = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit(10000);
            return proc != null && proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Called internally when DynamicIsland.exe is invoked with --enable-fps.
    /// Uses native Windows netapi32.dll directly in memory — zero console/terminal process spawned.
    /// Resolves the localized "Performance Log Users" group name via well-known SID S-1-5-32-559.
    /// </summary>
    public static int AddCurrentUserToPerfLogUsersNative()
    {
        try
        {
            string groupName = "Performance Log Users";
            try
            {
                var sid = new System.Security.Principal.SecurityIdentifier(
                    System.Security.Principal.WellKnownSidType.BuiltinPerformanceLoggingUsersSid, null);
                string translated = sid.Translate(typeof(System.Security.Principal.NTAccount)).Value;
                int slash = translated.IndexOf('\\');
                groupName = slash >= 0 ? translated[(slash + 1)..] : translated;
            }
            catch { }

            string domainUser = $@"{Environment.UserDomainName}\{Environment.UserName}";
            var member = new LOCALGROUP_MEMBERS_INFO_3 { lgrmi3_domainandname = domainUser };
            uint res = NetLocalGroupAddMembers(null, groupName, 3, ref member, 1);
            // 0 = NERR_Success, 1378 = ERROR_MEMBER_IN_ALIAS (already a member)
            return (res == 0 || res == 1378) ? 0 : (int)res;
        }
        catch { return 1; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct LOCALGROUP_MEMBERS_INFO_3
    {
        public string lgrmi3_domainandname;
    }

    [System.Runtime.InteropServices.DllImport("netapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint NetLocalGroupAddMembers(
        string? servername,
        string groupname,
        uint level,
        ref LOCALGROUP_MEMBERS_INFO_3 buf,
        uint totalentries);

    public event Action? StateChanged;

    private int _isRefreshing;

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
        // Run all Win32/Registry/COM/NVML telemetry queries on a background thread so WPF animations never stutter!
        if (Interlocked.CompareExchange(ref _isRefreshing, 1, 0) != 0) return;
        var snapshot = Telemetry;
        bool manualGame = _manualGameMode;

        _ = Task.Run(() =>
        {
            try
            {
                var next = _interop.QueryTelemetry(snapshot);
                if (manualGame)
                    next = next with { IsFullscreenGame = snapshot.IsFullscreenGame };

                if (next != snapshot)
                {
                    Telemetry = next;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (_timer != null)
                            _timer.Interval = TimeSpan.FromMilliseconds(IsGameModeActive ? 1000 : 1500);
                        StateChanged?.Invoke();
                    });
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isRefreshing, 0);
            }
        });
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
                AutoGameOverlay = !r.TryGetProperty("autoGameOverlay", out var ag) || ag.GetBoolean(),
                ApprovalSoundPack = r.TryGetProperty("approvalSoundPack", out var sp) && !string.IsNullOrWhiteSpace(sp.GetString())
                    ? sp.GetString()!
                    : "Windows11",
                UseMacNotchMode = r.TryGetProperty("useMacNotchMode", out var mn) && mn.GetBoolean(),
                BackgroundPhotoPath = r.TryGetProperty("backgroundPhotoPath", out var bp) && !string.IsNullOrWhiteSpace(bp.GetString())
                    ? bp.GetString()!
                    : string.Empty
            };
            if (Enum.TryParse<ApprovalSoundPack>(Telemetry.ApprovalSoundPack, true, out var parsedPack))
                NotchSoundService.ActivePack = parsedPack;
        }
        catch { }
    }

    public void SetApprovalSoundPack(ApprovalSoundPack pack)
    {
        NotchSoundService.ActivePack = pack;
        Telemetry = Telemetry with { ApprovalSoundPack = pack.ToString() };
        SaveSettings();
        StateChanged?.Invoke();
    }

    public void SetMacNotchMode(bool enabled)
    {
        if (Telemetry.UseMacNotchMode == enabled) return;
        Telemetry = Telemetry with { UseMacNotchMode = enabled };
        SaveSettings();
        StateChanged?.Invoke();
    }

    public void SetBackgroundPhoto(string? path)
    {
        string clean = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim();
        Telemetry = Telemetry with { BackgroundPhotoPath = clean };
        SaveSettings();
        StateChanged?.Invoke();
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
                autoGameOverlay = Telemetry.AutoGameOverlay,
                approvalSoundPack = Telemetry.ApprovalSoundPack,
                useMacNotchMode = Telemetry.UseMacNotchMode,
                backgroundPhotoPath = Telemetry.BackgroundPhotoPath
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

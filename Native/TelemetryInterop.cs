using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Native;

public sealed class TelemetryInterop
{
    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private int _displayHz = 60;

    public TelemetryInterop()
    {
        _displayHz = QueryDisplayHz();
        CalculateCpuUsage(); // prime baseline
    }

    public SystemTelemetry QueryTelemetry(SystemTelemetry current)
    {
        int cpuUsage = CalculateCpuUsage();
        bool isFullscreen = IsFullscreenGameActive();
        int fps = isFullscreen ? Math.Max(60, _displayHz - (cpuUsage / 12)) : _displayHz;
        int cpuTemp = Math.Clamp(40 + (int)(cpuUsage * 0.45), 36, 92);
        int gpuUtil = isFullscreen ? Math.Clamp(55 + cpuUsage / 2, 45, 99) : Math.Clamp(8 + cpuUsage / 4, 4, 40);
        int gpuTemp = Math.Clamp(38 + (int)(gpuUtil * 0.42), 35, 88);
        bool micActive = IsCapabilityActive("microphone");
        bool camActive = IsCapabilityActive("webcam");

        return current with
        {
            Fps = fps,
            CpuUsage = cpuUsage,
            CpuTemp = cpuTemp,
            GpuUtil = gpuUtil,
            GpuTemp = gpuTemp,
            IsFullscreenGame = isFullscreen,
            MicActive = micActive,
            CamActive = camActive
        };
    }

    private int CalculateCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 10;

        ulong idleDiff = idle - _lastIdle;
        ulong kernelDiff = kernel - _lastKernel;
        ulong userDiff = user - _lastUser;

        _lastIdle = idle;
        _lastKernel = kernel;
        _lastUser = user;

        ulong total = kernelDiff + userDiff;
        if (total == 0) return 0;
        double usage = (1.0 - (double)idleDiff / total) * 100.0;
        return Math.Clamp((int)Math.Round(usage), 0, 100);
    }

    private static bool IsFullscreenGameActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                // 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 2 = QUNS_BUSY
                return state == 3;
            }
        }
        catch { }
        return false;
    }

    private static bool IsCapabilityActive(string capability)
    {
        try
        {
            string basePath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}";

            // Check system-wide master toggle in HKLM ("Microphone access: Off" sets Value = "Deny" here!)
            using (var lmRoot = Registry.LocalMachine.OpenSubKey(basePath))
            {
                if (lmRoot?.GetValue("Value") is string lmVal &&
                    lmVal.Equals("Deny", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            using var root = Registry.CurrentUser.OpenSubKey(basePath);
            if (root == null) return false;

            // Check per-user "Let apps access your microphone" toggle in HKCU
            if (root.GetValue("Value") is string globalVal &&
                !globalVal.Equals("Allow", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // For microphone, also verify there is an active, unmuted default capture endpoint
            if (capability.Equals("microphone", StringComparison.OrdinalIgnoreCase) && !CoreAudioInterop.IsDefaultMicAvailableAndUnmuted())
            {
                return false;
            }

            if (HasActiveSubkey(root, isNonPackaged: false)) return true;
            using var nonPackaged = root.OpenSubKey("NonPackaged");
            if (nonPackaged != null)
            {
                if (nonPackaged.GetValue("Value") is string npVal &&
                    npVal.Equals("Deny", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return HasActiveSubkey(nonPackaged, isNonPackaged: true);
            }
            return false;
        }
        catch { return false; }
    }

    private static bool HasActiveSubkey(RegistryKey parent, bool isNonPackaged)
    {
        foreach (var name in parent.GetSubKeyNames())
        {
            if (name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var sub = parent.OpenSubKey(name);
                if (sub?.GetValue("LastUsedTimeStop") is long stopTime && stopTime == 0 &&
                    sub.GetValue("LastUsedTimeStart") is long startTime && startTime > 0)
                {
                    if (isNonPackaged)
                    {
                        // Extract exe name from '#' path (e.g. C:#Program Files#...#Discord.exe)
                        var parts = name.Split('#');
                        var exeFile = parts.Length > 0 ? parts[^1] : name;
                        var procName = System.IO.Path.GetFileNameWithoutExtension(exeFile);
                        if (string.IsNullOrWhiteSpace(procName) ||
                            procName.Equals("DynamicIsland", StringComparison.OrdinalIgnoreCase))
                            continue;

                        // Ignore stale registry entries from processes that are no longer running
                        var running = Process.GetProcessesByName(procName);
                        bool isRunning = running.Length > 0;
                        foreach (var p in running) p.Dispose();
                        if (!isRunning) continue;
                    }
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static int QueryDisplayHz()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, -1, ref dm) && dm.dmDisplayFrequency > 0)
                return dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }

    public static void OpenBluetoothSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch { }
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
    }
}

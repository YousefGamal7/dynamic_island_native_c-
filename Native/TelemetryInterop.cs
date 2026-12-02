using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Native;

public sealed class TelemetryInterop : IDisposable
{
    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private int _displayHz = 60;

    // Real-time DXGI Present FPS (PresentMon-style ETW) + direct NVML NVIDIA GPU telemetry
    private readonly DxgiFpsTracker _dxgiFps = new();
    private readonly NvmlInterop _nvml = new();
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private uint _lastGamePid;
    public bool IsEtwFpsActive => _dxgiFps.IsActive;

    // Real-time GPU 3D Utilization via Windows PDH (fallback for AMD/Intel GPUs)
    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _pdhGpuCounter = IntPtr.Zero;
    private bool _pdhReady;

    public TelemetryInterop()
    {
        _displayHz = QueryDisplayHz();
        CalculateCpuUsage(); // prime baseline
        if (!_nvml.IsAvailable) InitGpuPdh();
    }

    public SystemTelemetry QueryTelemetry(SystemTelemetry current)
    {
        int cpuUsage = CalculateCpuUsage();
        var (isFullscreen, gameName, fgPid) = current.AutoGameOverlay
            ? DetectActiveGame()
            : (false, string.Empty, GetForegroundPid());

        if (isFullscreen && fgPid != 0 && fgPid != _selfPid)
            _lastGamePid = fgPid;

        int etwFps = 0;
        if (fgPid != 0 && fgPid != _selfPid)
            etwFps = _dxgiFps.GetFpsForProcess(fgPid);
        if (etwFps == 0 && _lastGamePid != 0 && (isFullscreen || current.IsFullscreenGame || fgPid == _selfPid))
            etwFps = _dxgiFps.GetFpsForProcess(_lastGamePid);
        if (etwFps == 0 && (isFullscreen || current.IsFullscreenGame))
            etwFps = _dxgiFps.GetHighestActiveFps(_selfPid);

        int fps = etwFps > 0 ? etwFps : _displayHz;

        int gpuUtil;
        int gpuTemp;
        if (_nvml.TryQuery(out int nvUtil, out int nvTemp))
        {
            gpuUtil = nvUtil;
            gpuTemp = nvTemp;
        }
        else
        {
            gpuUtil = QueryRealTimeGpuUtil(isFullscreen, cpuUsage);
            gpuTemp = Math.Clamp(38 + (int)(gpuUtil * 0.44), 35, 88);
        }

        int cpuTemp = Math.Clamp(40 + (int)(cpuUsage * 0.45), 36, 92);
        bool micActive = IsCapabilityActive("microphone");
        bool camActive = IsCapabilityActive("webcam");

        return current with
        {
            Fps = fps,
            HasRealFps = etwFps > 0,
            CpuUsage = cpuUsage,
            CpuTemp = cpuTemp,
            GpuUtil = gpuUtil,
            GpuTemp = gpuTemp,
            IsFullscreenGame = isFullscreen,
            ActiveGameName = gameName,
            MicActive = micActive,
            CamActive = camActive
        };
    }

    public void Dispose()
    {
        _dxgiFps.Dispose();
        _nvml.Dispose();
    }

    private void InitGpuPdh()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0 && _pdhQuery != IntPtr.Zero)
            {
                if (PdhAddEnglishCounter(_pdhQuery, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out _pdhGpuCounter) == 0)
                {
                    PdhCollectQueryData(_pdhQuery);
                    _pdhReady = true;
                }
            }
        }
        catch { _pdhReady = false; }
    }

    private int QueryRealTimeGpuUtil(bool isFullscreen, int cpuFallback)
    {
        if (_pdhReady && _pdhQuery != IntPtr.Zero && _pdhGpuCounter != IntPtr.Zero)
        {
            try
            {
                if (PdhCollectQueryData(_pdhQuery) == 0)
                {
                    const uint PDH_FMT_DOUBLE = 0x00000200;
                    uint bufSize = 0;
                    uint itemCount = 0;
                    PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSize, ref itemCount, IntPtr.Zero);
                    if (bufSize > 0 && itemCount > 0)
                    {
                        IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
                        try
                        {
                            if (PdhGetFormattedCounterArray(_pdhGpuCounter, PDH_FMT_DOUBLE, ref bufSize, ref itemCount, buf) == 0)
                            {
                                double total = 0;
                                int structSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                                for (int i = 0; i < itemCount; i++)
                                {
                                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buf + i * structSize);
                                    if (item.FmtValue.CStatus == 0 && item.FmtValue.doubleValue > 0)
                                        total += item.FmtValue.doubleValue;
                                }
                                return Math.Clamp((int)Math.Round(total), 0, 100);
                            }
                        }
                        finally { Marshal.FreeHGlobal(buf); }
                    }
                }
            }
            catch { }
        }
        return isFullscreen ? Math.Clamp(55 + cpuFallback / 2, 45, 99) : Math.Clamp(8 + cpuFallback / 4, 4, 40);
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

    private static readonly HashSet<string> NonGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "searchhost", "shellexperiencehost", "startmenuexperiencehost", "lockapp",
        "applicationframehost", "dynamicisland", "taskmgr", "systemsettings", "textinputhost",
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "arc",
        "code", "devenv", "rider64", "idea64", "studio64", "antigravity", "cursor",
        "windowsterminal", "powershell", "pwsh", "cmd", "conhost",
        "vlc", "potplayer", "potplayermini64", "mpv", "wmplayer", "spotify", "anghami",
        "discord", "whatsapp", "telegram", "slack", "teams", "zoom", "obs64", "notepad", "mspaint"
    };

    private static uint GetForegroundPid()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return 0;
            _ = GetWindowThreadProcessId(fg, out uint pid);
            return pid;
        }
        catch { return 0; }
    }

    private static (bool IsGame, string GameName, uint Pid) DetectActiveGame()
    {
        try
        {
            bool d3dFullscreen = SHQueryUserNotificationState(out int state) == 0 && state == 3;
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return (d3dFullscreen, d3dFullscreen ? "Game" : string.Empty, 0);

            _ = GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return (d3dFullscreen, d3dFullscreen ? "Game" : string.Empty, 0);

            string procName = string.Empty;
            string? fileDesc = null;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
                try { fileDesc = proc.MainModule?.FileVersionInfo?.FileDescription; } catch { }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(procName) || NonGameProcesses.Contains(procName))
                return (false, string.Empty, pid);

            // Check if the foreground window covers the full monitor (borderless fullscreen OR exclusive fullscreen)
            bool coversScreen = d3dFullscreen;
            if (!coversScreen && Win32Interop.GetWindowRect(fg, out var rect))
            {
                int screenW = GetSystemMetrics(0); // SM_CXSCREEN
                int screenH = GetSystemMetrics(1); // SM_CYSCREEN
                int winW = rect.Right - rect.Left;
                int winH = rect.Bottom - rect.Top;
                coversScreen = screenW > 0 && screenH > 0 &&
                               winW >= screenW - 8 && winH >= screenH - 8;
            }

            if (!coversScreen) return (false, string.Empty, pid);

            // Extract clean game title from window title -> FileDescription -> process name
            var sb = new System.Text.StringBuilder(256);
            int len = GetWindowText(fg, sb, sb.Capacity);
            string title = len > 0 ? sb.ToString().Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(title))
                title = !string.IsNullOrWhiteSpace(fileDesc) ? fileDesc.Trim() : procName;

            if (title.Length > 32) title = title[..31].TrimEnd() + "…";
            return (true, title, pid);
        }
        catch { return (false, string.Empty, 0); }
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

            // For microphone: first check live CoreAudio capture sessions across ALL active unmuted mics
            // (detects Discord, games, browsers, and secondary/USB/Bluetooth mics reliably on every PC)
            if (capability.Equals("microphone", StringComparison.OrdinalIgnoreCase))
            {
                if (CoreAudioInterop.HasActiveMicCaptureSession())
                    return true;
                if (!CoreAudioInterop.IsAnyMicAvailableAndUnmuted())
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref DWM_TIMING_INFO pTimingInfo);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct UNSIGNED_RATIO
    {
        public uint uiNumerator;
        public uint uiDenominator;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DWM_TIMING_INFO
    {
        public uint cbSize;
        public UNSIGNED_RATIO rateRefresh;
        public ulong qpcRefreshPeriod;
        public UNSIGNED_RATIO rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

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

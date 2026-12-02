using System.Diagnostics;
using System.Runtime.InteropServices;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Native;

/// <summary>
/// Zero-dependency native Windows CoreAudio COM Interop:
/// - Real-time 0ms Master Volume & Mute via IAudioEndpointVolumeCallback
/// - Output & Input device enumeration + switching
/// - Per-app Audio Mixer via IAudioSessionManager2
/// - Live Mic Peak Meter via IAudioMeterInformation
/// </summary>
public sealed class CoreAudioInterop : IDisposable
{
    private const int eRender = 0;
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const int CLSCTX_ALL = 23;

    private IMMDeviceEnumerator? _enumerator;
    private IAudioEndpointVolume? _renderEndpoint;
    private IAudioEndpointVolume? _captureEndpoint;
    private IAudioMeterInformation? _micMeter;
    private VolumeCallback? _volumeCallback;

    public event Action<double, bool>? OnMasterVolumeChanged;

    public CoreAudioInterop()
    {
        Initialize();
    }

    private void Initialize()
    {
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (_enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out var renderDevice) == 0 && renderDevice != null)
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (renderDevice.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0)
                {
                    _renderEndpoint = (IAudioEndpointVolume)obj;
                    _volumeCallback = new VolumeCallback((vol, muted) => OnMasterVolumeChanged?.Invoke(vol, muted));
                    _renderEndpoint.RegisterControlChangeNotify(_volumeCallback);
                }
                Marshal.ReleaseComObject(renderDevice);
            }

            if (_enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out var captureDevice) == 0 && captureDevice != null)
            {
                var iidVol = typeof(IAudioEndpointVolume).GUID;
                if (captureDevice.Activate(ref iidVol, CLSCTX_ALL, IntPtr.Zero, out var volObj) == 0)
                    _captureEndpoint = (IAudioEndpointVolume)volObj;

                var iidMeter = typeof(IAudioMeterInformation).GUID;
                if (captureDevice.Activate(ref iidMeter, CLSCTX_ALL, IntPtr.Zero, out var meterObj) == 0)
                    _micMeter = (IAudioMeterInformation)meterObj;

                Marshal.ReleaseComObject(captureDevice);
            }
        }
        catch { }
    }

    public double GetMasterVolume()
    {
        try
        {
            if (_renderEndpoint != null && _renderEndpoint.GetMasterVolumeLevelScalar(out float vol) == 0)
                return Math.Clamp(vol, 0.0, 1.0);
        }
        catch { }
        return 0.5;
    }

    public bool SetMasterVolume(double volume)
    {
        try
        {
            var clamped = (float)Math.Clamp(volume, 0.0, 1.0);
            return _renderEndpoint != null && _renderEndpoint.SetMasterVolumeLevelScalar(clamped, IntPtr.Zero) == 0;
        }
        catch { return false; }
    }

    public bool IsMuted()
    {
        try
        {
            if (_renderEndpoint != null && _renderEndpoint.GetMute(out bool muted) == 0)
                return muted;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Returns true if ANY active microphone/capture endpoint on the system is available and unmuted.
    /// (Fixes secondary/USB/Bluetooth/headset mics not reflecting when the default built-in mic is muted or unused.)
    /// </summary>
    public static bool IsAnyMicAvailableAndUnmuted()
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var collection) == 0 && collection != null)
            {
                try
                {
                    collection.GetCount(out uint count);
                    var iidVol = typeof(IAudioEndpointVolume).GUID;
                    for (uint i = 0; i < count; i++)
                    {
                        if (collection.Item(i, out var mic) == 0 && mic != null)
                        {
                            try
                            {
                                bool isMuted = false;
                                if (mic.Activate(ref iidVol, CLSCTX_ALL, IntPtr.Zero, out var volObj) == 0 && volObj is IAudioEndpointVolume vol)
                                {
                                    try
                                    {
                                        if (vol.GetMute(out bool muted) == 0) isMuted = muted;
                                    }
                                    finally { Marshal.ReleaseComObject(vol); }
                                }
                                if (!isMuted) return true;
                            }
                            finally { Marshal.ReleaseComObject(mic); }
                        }
                    }
                    return false;
                }
                finally { Marshal.ReleaseComObject(collection); }
            }
            return false;
        }
        catch { return false; }
        finally
        {
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    public static bool IsDefaultMicAvailableAndUnmuted() => IsAnyMicAvailableAndUnmuted();

    /// <summary>
    /// Checks all active, unmuted capture endpoints via CoreAudio IAudioSessionManager2 for any
    /// currently active recording/voice session (AudioSessionStateActive == 1), excluding Dynamic Notch itself.
    /// This detects Discord, games, browsers, and secondary/USB/Bluetooth mics reliably on every Windows PC.
    /// </summary>
    public static bool HasActiveMicCaptureSession()
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            uint selfPid = (uint)Environment.ProcessId;
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var collection) != 0 || collection == null)
                return false;

            try
            {
                collection.GetCount(out uint count);
                var iidVol = typeof(IAudioEndpointVolume).GUID;
                var iidMgr = typeof(IAudioSessionManager2).GUID;

                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var mic) != 0 || mic == null) continue;
                    try
                    {
                        bool isMuted = false;
                        if (mic.Activate(ref iidVol, CLSCTX_ALL, IntPtr.Zero, out var volObj) == 0 && volObj is IAudioEndpointVolume vol)
                        {
                            try { if (vol.GetMute(out bool m) == 0) isMuted = m; }
                            finally { Marshal.ReleaseComObject(vol); }
                        }
                        if (isMuted) continue;

                        if (mic.Activate(ref iidMgr, CLSCTX_ALL, IntPtr.Zero, out var mgrObj) == 0 && mgrObj is IAudioSessionManager2 mgr)
                        {
                            try
                            {
                                if (mgr.GetSessionEnumerator(out var sessEnum) == 0 && sessEnum != null)
                                {
                                    try
                                    {
                                        sessEnum.GetCount(out int sCount);
                                        for (int s = 0; s < sCount; s++)
                                        {
                                            if (sessEnum.GetSession(s, out var ctl) != 0 || ctl == null) continue;
                                            try
                                            {
                                                if (ctl.GetState(out int state) == 0 && state == 1) // AudioSessionStateActive
                                                {
                                                    if (ctl is IAudioSessionControl2 ctl2 && ctl2.GetProcessId(out uint pid) == 0 && pid == selfPid)
                                                        continue;
                                                    return true;
                                                }
                                            }
                                            finally { Marshal.ReleaseComObject(ctl); }
                                        }
                                    }
                                    finally { Marshal.ReleaseComObject(sessEnum); }
                                }
                            }
                            finally { Marshal.ReleaseComObject(mgr); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(mic); }
                }
            }
            finally { Marshal.ReleaseComObject(collection); }
        }
        catch { }
        finally
        {
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
        return false;
    }

    public bool SetMuted(bool muted)
    {
        try
        {
            return _renderEndpoint != null && _renderEndpoint.SetMute(muted, IntPtr.Zero) == 0;
        }
        catch { return false; }
    }

    private IMMDevice? GetCurrentCaptureDevice()
    {
        if (_enumerator == null) return null;
        const int eCommunications = 2;
        if (_enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out var dev) == 0 && dev != null)
            return dev;
        if (_enumerator.GetDefaultAudioEndpoint(eCapture, eCommunications, out dev) == 0 && dev != null)
            return dev;
        return null;
    }

    public double GetMicVolume()
    {
        try
        {
            var dev = GetCurrentCaptureDevice();
            if (dev != null)
            {
                try
                {
                    var iid = typeof(IAudioEndpointVolume).GUID;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume vol)
                    {
                        try
                        {
                            if (vol.GetMasterVolumeLevelScalar(out float level) == 0)
                                return Math.Clamp(level, 0.0, 1.0);
                        }
                        finally { Marshal.ReleaseComObject(vol); }
                    }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        catch { }
        return 0.72;
    }

    public bool SetMicVolume(double volume)
    {
        try
        {
            var clamped = (float)Math.Clamp(volume, 0.0, 1.0);
            var dev = GetCurrentCaptureDevice();
            if (dev != null)
            {
                try
                {
                    var iid = typeof(IAudioEndpointVolume).GUID;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume vol)
                    {
                        try { return vol.SetMasterVolumeLevelScalar(clamped, IntPtr.Zero) == 0; }
                        finally { Marshal.ReleaseComObject(vol); }
                    }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        catch { }
        return false;
    }

    public bool IsMicMuted()
    {
        try
        {
            var dev = GetCurrentCaptureDevice();
            if (dev != null)
            {
                try
                {
                    var iid = typeof(IAudioEndpointVolume).GUID;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume vol)
                    {
                        try
                        {
                            if (vol.GetMute(out bool muted) == 0) return muted;
                        }
                        finally { Marshal.ReleaseComObject(vol); }
                    }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        catch { }
        return false;
    }

    public bool SetMicMuted(bool muted)
    {
        try
        {
            var dev = GetCurrentCaptureDevice();
            if (dev != null)
            {
                try
                {
                    var iid = typeof(IAudioEndpointVolume).GUID;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0 && obj is IAudioEndpointVolume vol)
                    {
                        try { return vol.SetMute(muted, IntPtr.Zero) == 0; }
                        finally { Marshal.ReleaseComObject(vol); }
                    }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Returns the highest live peak level across all active, unmuted microphone devices
    /// so speaking into any connected mic (headset, USB, Bluetooth, built-in) reflects immediately.
    /// </summary>
    public double GetMicPeakLevel()
    {
        try
        {
            if (_enumerator != null && _enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var collection) == 0 && collection != null)
            {
                try
                {
                    collection.GetCount(out uint count);
                    var iidMeter = typeof(IAudioMeterInformation).GUID;
                    var iidVol = typeof(IAudioEndpointVolume).GUID;
                    double maxPeak = 0.0;

                    for (uint i = 0; i < count; i++)
                    {
                        if (collection.Item(i, out var dev) == 0 && dev != null)
                        {
                            try
                            {
                                bool muted = false;
                                if (dev.Activate(ref iidVol, CLSCTX_ALL, IntPtr.Zero, out var vObj) == 0 && vObj is IAudioEndpointVolume vol)
                                {
                                    try { if (vol.GetMute(out bool m) == 0) muted = m; }
                                    finally { Marshal.ReleaseComObject(vol); }
                                }
                                if (muted) continue;

                                if (dev.Activate(ref iidMeter, CLSCTX_ALL, IntPtr.Zero, out var mObj) == 0 && mObj is IAudioMeterInformation meter)
                                {
                                    try
                                    {
                                        if (meter.GetPeakValue(out float peak) == 0 && peak > maxPeak)
                                            maxPeak = peak;
                                    }
                                    finally { Marshal.ReleaseComObject(meter); }
                                }
                            }
                            finally { Marshal.ReleaseComObject(dev); }
                        }
                    }

                    return Math.Clamp(maxPeak, 0.0, 1.0);
                }
                finally { Marshal.ReleaseComObject(collection); }
            }
        }
        catch { }
        return 0.0;
    }

    public List<AudioDeviceModel> GetAudioDevices(bool isCapture)
    {
        var list = new List<AudioDeviceModel>();
        if (_enumerator == null) return list;

        try
        {
            int flow = isCapture ? eCapture : eRender;
            string defaultId = string.Empty;
            if (_enumerator.GetDefaultAudioEndpoint(flow, eConsole, out var defDev) == 0 && defDev != null)
            {
                defDev.GetId(out defaultId);
                Marshal.ReleaseComObject(defDev);
            }

            if (_enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out var collection) == 0 && collection != null)
            {
                collection.GetCount(out uint count);
                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var dev) == 0 && dev != null)
                    {
                        dev.GetId(out string id);
                        string friendlyName = GetDeviceFriendlyName(dev) ?? (isCapture ? $"Microphone {i + 1}" : $"Speaker {i + 1}");
                        string lower = friendlyName.ToLowerInvariant();
                        string type = isCapture
                            ? (lower.Contains("webcam") || lower.Contains("cam") ? "webcam" : "microphone")
                            : (lower.Contains("headphone") || lower.Contains("headset") || lower.Contains("airpod") ? "headphones"
                                : lower.Contains("hdmi") || lower.Contains("monitor") || lower.Contains("display") ? "monitor" : "speaker");

                        list.Add(new AudioDeviceModel(id, friendlyName, type, id == defaultId));
                        Marshal.ReleaseComObject(dev);
                    }
                }
                Marshal.ReleaseComObject(collection);
            }
        }
        catch { }
        return list;
    }

    public bool SetDefaultAudioDevice(string deviceId)
    {
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClientComObject();
            policy.SetDefaultEndpoint(deviceId, eConsole);
            policy.SetDefaultEndpoint(deviceId, 1); // eMultimedia
            policy.SetDefaultEndpoint(deviceId, 2); // eCommunications
            Marshal.ReleaseComObject(policy);
            return true;
        }
        catch { return false; }
    }

    public List<AppAudioSessionModel> GetAppAudioSessions()
    {
        var list = new List<AppAudioSessionModel>();
        if (_enumerator == null) return list;

        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out var dev) != 0 || dev == null)
                return list;

            var iid = typeof(IAudioSessionManager2).GUID;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0)
            {
                var mgr = (IAudioSessionManager2)obj;
                if (mgr.GetSessionEnumerator(out var enumerator) == 0 && enumerator != null)
                {
                    enumerator.GetCount(out int count);
                    var seenPids = new HashSet<int>();
                    for (int i = 0; i < count; i++)
                    {
                        if (enumerator.GetSession(i, out var ctl) == 0 && ctl != null)
                        {
                            try
                            {
                                var ctl2 = ctl as IAudioSessionControl2;
                                var vol = ctl as ISimpleAudioVolume;
                                if (ctl2 != null && vol != null)
                                {
                                    ctl2.GetProcessId(out uint pid);
                                    if (!seenPids.Add((int)pid)) continue;

                                    ctl.GetState(out int state);
                                    vol.GetMasterVolume(out float level);
                                    vol.GetMute(out bool muted);

                                    string name = pid == 0 ? "System sounds" : GetProcessFriendlyName((int)pid);
                                    string color = PickAppColor(name);
                                    string stateStr = state == 1 ? "Playing" : "Idle";
                                    list.Add(new AppAudioSessionModel(pid.ToString(), name, (int)pid, level, muted, stateStr, color));
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(ctl);
                            }
                        }
                    }
                    Marshal.ReleaseComObject(enumerator);
                }
                Marshal.ReleaseComObject(mgr);
            }
            Marshal.ReleaseComObject(dev);
        }
        catch { }

        return list;
    }

    public bool SetAppVolume(int processId, double volume)
    {
        return MutateAppSession(processId, vol =>
        {
            vol.SetMasterVolume((float)Math.Clamp(volume, 0.0, 1.0), IntPtr.Zero);
        });
    }

    public bool SetAppMuted(int processId, bool muted)
    {
        return MutateAppSession(processId, vol =>
        {
            vol.SetMute(muted, IntPtr.Zero);
        });
    }

    private bool MutateAppSession(int processId, Action<ISimpleAudioVolume> action)
    {
        if (_enumerator == null) return false;
        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out var dev) != 0 || dev == null)
                return false;

            var iid = typeof(IAudioSessionManager2).GUID;
            if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) == 0)
            {
                var mgr = (IAudioSessionManager2)obj;
                if (mgr.GetSessionEnumerator(out var enumerator) == 0 && enumerator != null)
                {
                    enumerator.GetCount(out int count);
                    for (int i = 0; i < count; i++)
                    {
                        if (enumerator.GetSession(i, out var ctl) == 0 && ctl != null)
                        {
                            try
                            {
                                if (ctl is IAudioSessionControl2 ctl2 && ctl is ISimpleAudioVolume vol)
                                {
                                    ctl2.GetProcessId(out uint pid);
                                    if ((int)pid == processId)
                                    {
                                        action(vol);
                                        return true;
                                    }
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(ctl);
                            }
                        }
                    }
                    Marshal.ReleaseComObject(enumerator);
                }
                Marshal.ReleaseComObject(mgr);
            }
            Marshal.ReleaseComObject(dev);
        }
        catch { }
        return false;
    }

    private static string GetProcessFriendlyName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var name = p.ProcessName;
            return char.ToUpperInvariant(name[0]) + name[1..];
        }
        catch { return $"App ({pid})"; }
    }

    private static string PickAppColor(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("spotify")) return "#1DB954";
        if (lower.Contains("discord")) return "#5865F2";
        if (lower.Contains("chrome") || lower.Contains("edge") || lower.Contains("brave")) return "#3B82F6";
        if (lower.Contains("anghami")) return "#8B5CF6";
        if (lower.Contains("system")) return "#374151";
        return "#E54D58";
    }

    private static string? GetDeviceFriendlyName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(0, out var store) == 0 && store != null)
            {
                var key = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
                if (store.GetValue(ref key, out var prop) == 0)
                {
                    string? val = prop.vt == 31 ? Marshal.PtrToStringUni(prop.pwszVal) : null;
                    Marshal.ReleaseComObject(store);
                    return val;
                }
                Marshal.ReleaseComObject(store);
            }
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        try
        {
            if (_renderEndpoint != null && _volumeCallback != null)
                _renderEndpoint.UnregisterControlChangeNotify(_volumeCallback);
        }
        catch { }

        if (_renderEndpoint != null) Marshal.ReleaseComObject(_renderEndpoint);
        if (_captureEndpoint != null) Marshal.ReleaseComObject(_captureEndpoint);
        if (_micMeter != null) Marshal.ReleaseComObject(_micMeter);
        if (_enumerator != null) Marshal.ReleaseComObject(_enumerator);
    }

    // --- COM Interfaces ---

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClientComObject { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pwszVal;
    }

    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIO_VOLUME_NOTIFICATION_DATA
    {
        public Guid guidEventContext;
        public int bMuted;
        public float fMasterVolume;
        public uint nChannels;
        public float afChannelVolumes;
    }

    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr pNotifyData);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class VolumeCallback(Action<double, bool> onChanged) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr pNotifyData)
        {
            try
            {
                if (pNotifyData != IntPtr.Zero)
                {
                    var data = Marshal.PtrToStructure<AUDIO_VOLUME_NOTIFICATION_DATA>(pNotifyData);
                    onChanged(data.fMasterVolume, data.bMuted != 0);
                }
            }
            catch { }
            return 0;
        }
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
    }

    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr SessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr AudioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
    }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int SessionCount);
        [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl Session);
    }

    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
    }

    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
    }

    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, IntPtr EventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr EventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr MixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Native;

public sealed class WlanApiInterop : IDisposable
{
    private IntPtr _handle = IntPtr.Zero;

    public WlanApiInterop()
    {
        try { WlanOpenHandle(2, IntPtr.Zero, out _, out _handle); }
        catch { }
    }

    public bool HasWifiInterface()
    {
        if (_handle == IntPtr.Zero)
        {
            try { WlanOpenHandle(2, IntPtr.Zero, out _, out _handle); }
            catch { return false; }
        }
        if (_handle == IntPtr.Zero) return false;

        IntPtr listPtr = IntPtr.Zero;
        try
        {
            if (WlanEnumInterfaces(_handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                return false;
            return Marshal.ReadInt32(listPtr) > 0;
        }
        catch { return false; }
        finally
        {
            if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
        }
    }

    public (bool IsConnected, string Ssid, int SignalQuality) GetCurrentStatus()
    {
        if (_handle == IntPtr.Zero)
        {
            try { WlanOpenHandle(2, IntPtr.Zero, out _, out _handle); }
            catch { return (false, "Disconnected", 0); }
        }

        if (_handle == IntPtr.Zero) return (false, "Disconnected", 0);

        IntPtr listPtr = IntPtr.Zero;
        try
        {
            if (WlanEnumInterfaces(_handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                return (false, "Disconnected", 0);

            int count = Marshal.ReadInt32(listPtr);
            IntPtr itemPtr = IntPtr.Add(listPtr, 8);
            int itemSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();

            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(itemPtr, i * itemSize));
                if (info.isState == 1) // wlan_interface_state_connected
                {
                    if (WlanQueryInterface(_handle, ref info.InterfaceGuid, 7, IntPtr.Zero, out _, out var dataPtr, out _) == 0 && dataPtr != IntPtr.Zero)
                    {
                        try
                        {
                            var conn = Marshal.PtrToStructure<WLAN_CONNECTION_ATTRIBUTES>(dataPtr);
                            var ssidLen = (int)Math.Min(conn.wlanAssociationAttributes.dot11Ssid.uSSIDLength, 32u);
                            var ssid = Encoding.UTF8.GetString(conn.wlanAssociationAttributes.dot11Ssid.ucSSID, 0, ssidLen);
                            var quality = (int)conn.wlanAssociationAttributes.wlanSignalQuality;
                            return (true, string.IsNullOrWhiteSpace(ssid) ? "Wi-Fi" : ssid, quality);
                        }
                        finally
                        {
                            WlanFreeMemory(dataPtr);
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
        }

        return (false, "Disconnected", 0);
    }

    public List<WifiNetworkModel> GetAvailableNetworks(string? connectedSsid)
    {
        var results = new List<WifiNetworkModel>();
        if (_handle == IntPtr.Zero) return results;

        IntPtr listPtr = IntPtr.Zero;
        try
        {
            if (WlanEnumInterfaces(_handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                return results;

            int count = Marshal.ReadInt32(listPtr);
            if (count <= 0) return results;

            var iface = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(listPtr, 8));
            WlanScan(_handle, ref iface.InterfaceGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (WlanGetAvailableNetworkList(_handle, ref iface.InterfaceGuid, 0, IntPtr.Zero, out var netListPtr) == 0 && netListPtr != IntPtr.Zero)
            {
                try
                {
                    int netCount = Marshal.ReadInt32(netListPtr);
                    IntPtr netItemPtr = IntPtr.Add(netListPtr, 8);
                    int netSize = Marshal.SizeOf<WLAN_AVAILABLE_NETWORK>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < netCount; i++)
                    {
                        var net = Marshal.PtrToStructure<WLAN_AVAILABLE_NETWORK>(IntPtr.Add(netItemPtr, i * netSize));
                        var len = (int)Math.Min(net.dot11Ssid.uSSIDLength, 32u);
                        if (len <= 0) continue;
                        var ssid = Encoding.UTF8.GetString(net.dot11Ssid.ucSSID, 0, len).Trim();
                        if (string.IsNullOrEmpty(ssid) || !seen.Add(ssid)) continue;

                        results.Add(new WifiNetworkModel(
                            ssid,
                            (int)net.wlanSignalQuality,
                            net.bSecurityEnabled != 0,
                            string.Equals(ssid, connectedSsid, StringComparison.OrdinalIgnoreCase)
                        ));
                    }
                }
                finally
                {
                    WlanFreeMemory(netListPtr);
                }
            }
        }
        catch { }
        finally
        {
            if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
        }

        return results.OrderByDescending(n => n.IsConnected).ThenByDescending(n => n.SignalQuality).ToList();
    }

    public static void OpenWifiSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true }); }
        catch { }
    }

    public static async Task<bool> ConnectWithNetshAsync(string ssid)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", $"wlan connect name=\"{ssid}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            try { WlanCloseHandle(_handle, IntPtr.Zero); } catch { }
            _handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strInterfaceDescription;
        public int isState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DOT11_SSID
    {
        public uint uSSIDLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] ucSSID;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WLAN_ASSOCIATION_ATTRIBUTES
    {
        public DOT11_SSID dot11Ssid;
        public int dot11BssType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
        public byte[] dot11Bssid;
        public int dot11PhyType;
        public uint uDot11PhyIndex;
        public uint wlanSignalQuality;
        public uint ulRxRate;
        public uint ulTxRate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_CONNECTION_ATTRIBUTES
    {
        public int isState;
        public int wlanConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strProfileName;
        public WLAN_ASSOCIATION_ATTRIBUTES wlanAssociationAttributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_AVAILABLE_NETWORK
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strProfileName;
        public DOT11_SSID dot11Ssid;
        public int dot11BssType;
        public uint uNumberOfBssids;
        public int bNetworkConnectable;
        public uint wlanNotConnectableReason;
        public uint uNumberOfPhyTypes;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public int[] dot11PhyTypes;
        public int bMorePhyTypes;
        public uint wlanSignalQuality;
        public int bSecurityEnabled;
        public int dot11DefaultAuthAlgorithm;
        public int dot11DefaultCipherAlgorithm;
        public uint dwFlags;
        public uint dwReserved;
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int OpCode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData, out int pWlanOpcodeValueType);
    [DllImport("wlanapi.dll")] private static extern uint WlanGetAvailableNetworkList(IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);
    [DllImport("wlanapi.dll")] private static extern uint WlanScan(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr pMemory);
}

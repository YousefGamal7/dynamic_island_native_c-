using System.Runtime.InteropServices;

namespace DynamicIslandNative.Native;

/// <summary>
/// Zero-dependency direct NVML (nvml.dll) reader for exact NVIDIA GPU temperature & utilization.
/// Works without Admin rights on any PC with NVIDIA drivers installed; silently falls back on AMD/Intel.
/// </summary>
public sealed class NvmlInterop : IDisposable
{
    private IntPtr _device = IntPtr.Zero;
    private bool _initialized;

    public bool IsAvailable => _initialized && _device != IntPtr.Zero;

    public NvmlInterop()
    {
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _device) == 0 && _device != IntPtr.Zero)
                _initialized = true;
        }
        catch { _initialized = false; }
    }

    public bool TryQuery(out int gpuUtil, out int gpuTemp)
    {
        gpuUtil = 0;
        gpuTemp = 0;
        if (!IsAvailable) return false;
        try
        {
            bool ok = false;
            if (nvmlDeviceGetUtilizationRates(_device, out var util) == 0)
            {
                gpuUtil = (int)Math.Clamp(util.gpu, 0u, 100u);
                ok = true;
            }
            if (nvmlDeviceGetTemperature(_device, 0, out uint temp) == 0)
            {
                gpuTemp = (int)Math.Clamp(temp, 20u, 115u);
                ok = true;
            }
            return ok;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        if (!_initialized) return;
        _initialized = false;
        _device = IntPtr.Zero;
        try { nvmlShutdown(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);
}

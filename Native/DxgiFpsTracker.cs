using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DynamicIslandNative.Native;

/// <summary>
/// Zero-dependency native Windows ETW DXGI Present FPS tracker (same mechanism as PresentMon / Xbox Game Bar).
/// Measures true per-process DirectX/DXGI frame rate with zero DLL injection (100% anti-cheat safe).
/// Requires Admin or membership in the Windows "Performance Log Users" group; gracefully no-ops otherwise.
/// </summary>
public sealed class DxgiFpsTracker : IDisposable
{
    private const string SessionName = "DynamicNotchDxgiFpsSession";
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private const ushort EventIdPresentStart = 42;

    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const byte TRACE_LEVEL_INFORMATION = 4;

    private ulong _sessionHandle;
    private ulong _traceHandle = ulong.MaxValue;
    private Thread? _traceThread;
    private EventRecordCallback? _callbackDelegate;
    private volatile bool _disposed;

    // pid -> queue of Stopwatch ticks for frames presented in the last ~1.5s
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<long>> _frameTicks = new();

    public bool IsActive { get; private set; }

    public DxgiFpsTracker()
    {
        TryStart();
    }

    private void TryStart()
    {
        try
        {
            // Stop any stale session from a previous crash
            StopExistingSession();

            int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 512;
            IntPtr propsBuf = Marshal.AllocHGlobal(propsSize);
            try
            {
                ZeroMemory(propsBuf, propsSize);
                var props = new EVENT_TRACE_PROPERTIES
                {
                    Wnode = new WNODE_HEADER
                    {
                        BufferSize = (uint)propsSize,
                        Flags = WNODE_FLAG_TRACED_GUID,
                        ClientContext = 1 // QPC
                    },
                    BufferSize = 64,
                    MinimumBuffers = 4,
                    MaximumBuffers = 16,
                    LogFileMode = EVENT_TRACE_REAL_TIME_MODE,
                    FlushTimer = 1,
                    LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
                };
                Marshal.StructureToPtr(props, propsBuf, false);

                uint status = StartTraceW(out _sessionHandle, SessionName, propsBuf);
                if (status != 0)
                {
                    _sessionHandle = 0;
                    return; // No ETW permission (not Admin / Performance Log Users)
                }

                Guid prov = DxgiProviderGuid;
                status = EnableTraceEx2(_sessionHandle, ref prov, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero);
                if (status != 0)
                {
                    StopSession();
                    return;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(propsBuf);
            }

            _callbackDelegate = OnEventRecord;
            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = SessionName,
                ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                EventRecordCallback = _callbackDelegate
            };

            _traceHandle = OpenTraceW(ref logfile);
            if (_traceHandle == ulong.MaxValue)
            {
                StopSession();
                return;
            }

            IsActive = true;
            _traceThread = new Thread(TraceLoop)
            {
                IsBackground = true,
                Name = "DynamicNotch-ETW-FPS",
                Priority = ThreadPriority.BelowNormal
            };
            _traceThread.Start();
        }
        catch
        {
            IsActive = false;
        }
    }

    private void TraceLoop()
    {
        try
        {
            ulong[] handles = [_traceHandle];
            ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
        finally { IsActive = false; }
    }

    private void OnEventRecord(ref EVENT_RECORD record)
    {
        if (_disposed) return;
        if (record.EventHeader.EventDescriptor.Id != EventIdPresentStart) return;

        uint pid = record.EventHeader.ProcessId;
        if (pid == 0) return;

        long now = Stopwatch.GetTimestamp();
        var q = _frameTicks.GetOrAdd(pid, _ => new ConcurrentQueue<long>());
        q.Enqueue(now);

        // Trim entries older than 1.5s to keep memory tiny
        long cutoff = now - (long)(Stopwatch.Frequency * 1.5);
        while (q.TryPeek(out long oldest) && oldest < cutoff)
            q.TryDequeue(out _);
    }

    /// <summary>
    /// Returns true measured FPS for the given foreground process PID (or 0 if no recent DXGI Presents).
    /// </summary>
    public int GetFpsForProcess(uint pid)
    {
        if (!IsActive || pid == 0) return 0;
        if (!_frameTicks.TryGetValue(pid, out var q)) return 0;

        long now = Stopwatch.GetTimestamp();
        long oneSecAgo = now - Stopwatch.Frequency;

        while (q.TryPeek(out long oldest) && oldest < oneSecAgo)
            q.TryDequeue(out _);

        int count = q.Count;
        return count > 0 ? Math.Clamp(count, 1, 999) : 0;
    }

    private static void StopExistingSession()
    {
        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 512;
        IntPtr propsBuf = Marshal.AllocHGlobal(propsSize);
        try
        {
            ZeroMemory(propsBuf, propsSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)propsSize },
                LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
            };
            Marshal.StructureToPtr(props, propsBuf, false);
            ControlTraceW(0, SessionName, propsBuf, EVENT_TRACE_CONTROL_STOP);
        }
        catch { }
        finally { Marshal.FreeHGlobal(propsBuf); }
    }

    private void StopSession()
    {
        if (_traceHandle != ulong.MaxValue)
        {
            try { CloseTrace(_traceHandle); } catch { }
            _traceHandle = ulong.MaxValue;
        }
        if (_sessionHandle != 0)
        {
            StopExistingSession();
            _sessionHandle = 0;
        }
        IsActive = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSession();
    }

    private static void ZeroMemory(IntPtr ptr, int size)
    {
        for (int i = 0; i < size; i++) Marshal.WriteByte(ptr, i, 0);
    }

    private delegate void EventRecordCallback(ref EVENT_RECORD eventRecord);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public EventRecordCallback? EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong KernelAndUserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public IntPtr BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }
}

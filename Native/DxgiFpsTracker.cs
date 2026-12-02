using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DynamicIslandNative.Native;

/// <summary>
/// Zero-dependency native Windows ETW Present FPS tracker (same mechanism as PresentMon / Xbox Game Bar).
/// Measures true per-process frame rate across DX12/DX11/DX10 (DXGI + MPO), DX9 (D3D9), and Vulkan/OpenGL (DxgKrnl)
/// with zero DLL injection (100% anti-cheat safe).
/// Requires Admin or membership in the Windows "Performance Log Users" group; gracefully no-ops otherwise.
/// </summary>
public sealed class DxgiFpsTracker : IDisposable
{
    private const string SessionName = "DynamicNotchDxgiFpsSession";

    // Microsoft-Windows-DXGI (DX10 / DX11 / DX12 standard & Multiplane Overlay presents)
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private const ushort DxgiEventPresentStart = 42;
    private const ushort DxgiEventPresentMpoStart = 55;
    private const ushort DxgiEventPresentMpo2Start = 64;

    // Microsoft-Windows-D3D9 (DirectX 9 presents)
    private static readonly Guid D3d9ProviderGuid = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private const ushort D3d9EventPresentStart = 1;

    // Microsoft-Windows-DxgKrnl (Kernel Present_Info — covers Vulkan, OpenGL, and fallback DX apps)
    private static readonly Guid DxgKrnlProviderGuid = new("802EC45A-1E99-4B83-9920-87C98277A9D0");
    private const ulong DxgKrnlKeywordPresent = 0x0000000000000040;
    private const ushort DxgKrnlEventPresentInfo = 184;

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
    private long _lastCleanupTick;
    private readonly uint _selfPid = (uint)Environment.ProcessId;

    // pid -> queue of QPC timestamps (same units as Stopwatch.GetTimestamp()) for frames in the last ~3s
    // Kept separate so DXGI/D3D9 games are never double-counted with DxgKrnl Present_Info.
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<long>> _primaryFrameTicks = new();
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<long>> _dxgkrnlFrameTicks = new();

    public bool IsActive { get; private set; }
    public uint LastErrorCode { get; private set; }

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
                        ClientContext = 1 // QPC (matches Stopwatch.GetTimestamp())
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
                    LastErrorCode = status;
                    _sessionHandle = 0;
                    return; // No ETW permission (not Admin / Performance Log Users)
                }

                int enabledCount = 0;

                Guid dxgiProv = DxgiProviderGuid;
                if (EnableTraceEx2(_sessionHandle, ref dxgiProv, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero) == 0)
                    enabledCount++;

                Guid d3d9Prov = D3d9ProviderGuid;
                if (EnableTraceEx2(_sessionHandle, ref d3d9Prov, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero) == 0)
                    enabledCount++;

                Guid dxgkrnlProv = DxgKrnlProviderGuid;
                if (EnableTraceEx2(_sessionHandle, ref dxgkrnlProv, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, DxgKrnlKeywordPresent, 0, 0, IntPtr.Zero) == 0)
                    enabledCount++;

                if (enabledCount == 0)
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
            _lastCleanupTick = Stopwatch.GetTimestamp();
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

        uint pid = record.EventHeader.ProcessId;
        if (pid == 0 || pid == _selfPid) return;

        Guid provider = record.EventHeader.ProviderId;
        ushort eventId = record.EventHeader.EventDescriptor.Id;

        ConcurrentDictionary<uint, ConcurrentQueue<long>>? targetMap = null;
        if (provider == DxgiProviderGuid)
        {
            if (eventId == DxgiEventPresentStart || eventId == DxgiEventPresentMpoStart || eventId == DxgiEventPresentMpo2Start)
                targetMap = _primaryFrameTicks;
        }
        else if (provider == D3d9ProviderGuid)
        {
            if (eventId == D3d9EventPresentStart)
                targetMap = _primaryFrameTicks;
        }
        else if (provider == DxgKrnlProviderGuid)
        {
            // Skip DxgKrnl if this PID is already tracked via DXGI/D3D9 (cuts ETW callback work in half!)
            if (eventId == DxgKrnlEventPresentInfo && !_primaryFrameTicks.ContainsKey(pid))
                targetMap = _dxgkrnlFrameTicks;
        }

        if (targetMap == null) return;

        // Use the actual QPC event timestamp (not delivery time) so 1s ETW flush batching never distorts FPS
        long ts = record.EventHeader.TimeStamp;
        if (ts <= 0) ts = Stopwatch.GetTimestamp();

        var q = targetMap.GetOrAdd(pid, _ => new ConcurrentQueue<long>());
        q.Enqueue(ts);

        // Trim entries older than 3.0s to keep memory tiny while surviving 1s ETW flush intervals
        long cutoff = ts - (Stopwatch.Frequency * 3);
        while (q.TryPeek(out long oldest) && oldest < cutoff)
            q.TryDequeue(out _);
    }

    /// <summary>
    /// Returns true measured FPS for the given process PID (or 0 if no recent Presents).
    /// Prefers DXGI/D3D9 events and falls back to DxgKrnl Present_Info for Vulkan/OpenGL games.
    /// </summary>
    public int GetFpsForProcess(uint pid)
    {
        if (!IsActive || pid == 0) return 0;

        long now = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        MaybePruneStalePids(now, freq);

        if (_primaryFrameTicks.TryGetValue(pid, out var primaryQ))
        {
            int fps = ComputeFps(primaryQ, now, freq);
            if (fps > 0) return fps;
        }

        if (_dxgkrnlFrameTicks.TryGetValue(pid, out var kernelQ))
        {
            int fps = ComputeFps(kernelQ, now, freq);
            if (fps > 0) return fps;
        }

        return 0;
    }

    /// <summary>
    /// Fallback when a game's foreground window PID is a wrapper/launcher or the user clicked the notch overlay:
    /// returns the highest active FPS among currently presenting processes (excluding Dynamic Notch itself).
    /// </summary>
    public int GetHighestActiveFps(uint excludePid = 0)
    {
        if (!IsActive) return 0;

        long now = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        int best = 0;

        foreach (var kv in _primaryFrameTicks)
        {
            if (kv.Key == excludePid) continue;
            int fps = ComputeFps(kv.Value, now, freq);
            if (fps > best) best = fps;
        }

        if (best > 0) return best;

        foreach (var kv in _dxgkrnlFrameTicks)
        {
            if (kv.Key == excludePid) continue;
            int fps = ComputeFps(kv.Value, now, freq);
            if (fps > best) best = fps;
        }

        return best;
    }

    private static int ComputeFps(ConcurrentQueue<long> q, long now, long freq)
    {
        // Trim anything older than 3.0s
        long pruneCutoff = now - (freq * 3);
        while (q.TryPeek(out long oldest) && oldest < pruneCutoff)
            q.TryDequeue(out _);

        // Find the most recent QPC frame timestamp
        long latestTs = 0;
        foreach (long ts in q)
        {
            if (ts > latestTs) latestTs = ts;
        }

        // If no frame arrived within the last 2.5s (survives 1s ETW FlushTimer cleanly), process is idle
        if (latestTs == 0 || (now - latestTs) > (long)(freq * 2.5))
            return 0;

        // Measure frames inside a clean 1.0s QPC window anchored to latestTs
        long windowStart = latestTs - freq;
        int inWindow = 0;
        long earliestInWindow = long.MaxValue;

        foreach (long ts in q)
        {
            if (ts >= windowStart && ts <= latestTs)
            {
                inWindow++;
                if (ts < earliestInWindow) earliestInWindow = ts;
            }
        }

        if (inWindow <= 0) return 0;
        if (inWindow == 1) return 1;

        long span = latestTs - earliestInWindow;
        if (span >= freq / 4) // At least 250ms of frame data for accurate rate calculation
        {
            double fps = (inWindow - 1) * (double)freq / span;
            return Math.Clamp((int)Math.Round(fps), 1, 999);
        }

        return Math.Clamp(inWindow, 1, 999);
    }

    private void MaybePruneStalePids(long now, long freq)
    {
        long last = Interlocked.Read(ref _lastCleanupTick);
        if (now - last < freq * 30) return;
        if (Interlocked.CompareExchange(ref _lastCleanupTick, now, last) != last) return;

        long staleCutoff = now - (freq * 10);
        PruneMap(_primaryFrameTicks, staleCutoff);
        PruneMap(_dxgkrnlFrameTicks, staleCutoff);
    }

    private static void PruneMap(ConcurrentDictionary<uint, ConcurrentQueue<long>> map, long staleCutoff)
    {
        foreach (var kv in map)
        {
            long latest = 0;
            foreach (long ts in kv.Value)
            {
                if (ts > latest) latest = ts;
            }
            if (latest == 0 || latest < staleCutoff)
                map.TryRemove(kv.Key, out _);
        }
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
    private struct ETW_BUFFER_CONTEXT
    {
        public ushort ProcessorIndex;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }
}

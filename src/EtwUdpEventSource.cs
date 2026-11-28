using System;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

// Reads the UDP events of the payload Windows' Microsoft-Windows-Kernel-Network provider writes:
// event 42 = UDP sent over IPv4, 43 = received; 58 and 59 are the same over IPv6.
// Payload: PID (uint32), size (uint32), daddr, saddr, dport (uint16), sport (uint16), ...
// IPv4 addresses take 4 bytes and IPv6 16, both in network byte order.
static class KernelNetworkPayload
{
    public const ushort UdpV4Sent = 42;
    public const ushort UdpV4Received = 43;
    public const ushort UdpV6Sent = 58;
    public const ushort UdpV6Received = 59;

    public static bool IsUdpEvent(ushort id) =>
        id == UdpV4Sent || id == UdpV4Received || id == UdpV6Sent || id == UdpV6Received;

    public static bool TryParse(ushort eventId, byte[] data, int length, out UdpPacketEvent packet)
    {
        packet = default(UdpPacketEvent);
        bool v6 = eventId == UdpV6Sent || eventId == UdpV6Received;
        if (!IsUdpEvent(eventId) || data == null || length > data.Length)
            return false;
        int addressSize = v6 ? 16 : 4;
        if (length < 8 + 2 * addressSize)
            return false;
        bool outgoing = eventId == UdpV4Sent || eventId == UdpV6Sent;
        int remoteOffset = outgoing ? 8 : 8 + addressSize;     // sent: daddr is the remote; received: saddr is
        var address = new byte[addressSize];
        Buffer.BlockCopy(data, remoteOffset, address, 0, addressSize);
        packet.ProcessId = BitConverter.ToInt32(data, 0);
        packet.Bytes = BitConverter.ToInt32(data, 4);
        packet.Outgoing = outgoing;
        packet.Remote = new IPAddress(address);
        return true;
    }
}

// Watches every UDP packet on the PC through Windows' own event tracing (ETW). No driver is involved, but
// it needs admin rights, which the app already runs with. A private real-time session is used, so it
// doesn't clash with other tools' tracing.
sealed class EtwUdpEventSource : IUdpEventSource
{
    public const string SessionName = "DeadlockServerBlocker-LiveRoute";
    static readonly Guid KernelNetworkProvider = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");

    public event Action<UdpPacketEvent> Packet;

    readonly object gate = new object();
    ulong sessionHandle;
    ulong traceHandle = InvalidHandle64;
    Thread thread;
    EventRecordCallback callback;   // a field, so the garbage collector can't free it while Windows calls it
    IntPtr loggerName = IntPtr.Zero;
    [ThreadStatic] static byte[] payload;

    // Set when processing ends unexpectedly, for the log.
    public string StopReason { get; private set; }
    // True if Windows didn't accept the event-ID filter and every network event is delivered instead.
    public bool Unfiltered { get; private set; }

    public bool Running
    {
        get { lock (gate) return thread != null && thread.IsAlive; }
    }

    public bool Start(out string error)
    {
        lock (gate)
        {
            error = null;
            if (thread != null && thread.IsAlive)
                return true;
            // A previous run whose thread ended on its own (Windows stopped the session): close it first.
            TearDown();
            StopReason = null;

            int status = StartSession();
            if (status == ErrorAlreadyExists)
            {
                // Left behind by a crash: stop it and start fresh.
                StopSessionByName();
                status = StartSession();
            }
            if (status != 0)
            {
                error = "Windows wouldn't start network tracing (error " + status + ").";
                return false;
            }

            status = EnableProvider(filtered: true);
            Unfiltered = status != 0;
            if (status != 0)
                status = EnableProvider(filtered: false);
            if (status != 0)
            {
                error = "Windows wouldn't turn on network events (error " + status + ").";
                StopSessionByName();
                return false;
            }

            var logfile = new EVENT_TRACE_LOGFILEW();
            loggerName = Marshal.StringToHGlobalUni(SessionName);
            logfile.LoggerName = loggerName;
            logfile.ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord;
            callback = OnEventRecord;
            logfile.EventRecordCallback = Marshal.GetFunctionPointerForDelegate(callback);
            traceHandle = OpenTrace(ref logfile);
            if (IsInvalid(traceHandle))
            {
                int lastError = Marshal.GetLastWin32Error();
                error = "Windows wouldn't open the network trace (error " + lastError + ").";
                TearDown();
                return false;
            }

            ulong handle = traceHandle;
            thread = new Thread(() => ProcessLoop(handle)) { IsBackground = true, Name = "Live route tracing" };
            thread.Start();
            return true;
        }
    }

    public void Stop()
    {
        lock (gate)
            TearDown();
    }

    public void Dispose() => Stop();

    // Stops the session (ProcessTrace then returns after delivering what's left), closes the trace and
    // waits briefly for the thread. Safe to call when nothing is running.
    void TearDown()
    {
        StopSessionByName();
        if (!IsInvalid(traceHandle))
            CloseTrace(traceHandle);
        traceHandle = InvalidHandle64;
        Thread t = thread;
        thread = null;
        if (t != null && t != Thread.CurrentThread)
            t.Join(3000);
        if (loggerName != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(loggerName);
            loggerName = IntPtr.Zero;
        }
    }

    void ProcessLoop(ulong handle)
    {
        try
        {
            int status = ProcessTrace(new[] { handle }, 1, IntPtr.Zero, IntPtr.Zero);
            if (status != 0 && status != ErrorCancelled)
                StopReason = "network tracing stopped (error " + status + ")";
        }
        catch (Exception ex)
        {
            StopReason = "network tracing stopped: " + ex.Message;
        }
    }

    // Called by Windows on the tracing thread for each event. Must never throw back into Windows.
    void OnEventRecord(IntPtr record)
    {
        try
        {
            ushort id = (ushort)Marshal.ReadInt16(record, EventRecordLayout.EventIdOffset);
            if (!KernelNetworkPayload.IsUdpEvent(id))
                return;
            Guid provider = ReadGuid(record, EventRecordLayout.ProviderIdOffset);
            if (provider != KernelNetworkProvider)
                return;
            int length = (ushort)Marshal.ReadInt16(record, EventRecordLayout.UserDataLengthOffset);
            IntPtr data = Marshal.ReadIntPtr(record, EventRecordLayout.UserDataOffset);
            if (data == IntPtr.Zero || length <= 0)
                return;
            byte[] buffer = payload ?? (payload = new byte[64]);
            int n = Math.Min(length, buffer.Length);
            Marshal.Copy(data, buffer, 0, n);
            UdpPacketEvent packet;
            if (KernelNetworkPayload.TryParse(id, buffer, n, out packet))
                Packet?.Invoke(packet);
        }
        catch (Exception)
        {
            // Dropping one event is better than crashing the tracing thread.
        }
    }

    static Guid ReadGuid(IntPtr basePtr, int offset)
    {
        var bytes = new byte[16];
        Marshal.Copy(IntPtr.Add(basePtr, offset), bytes, 0, 16);
        return new Guid(bytes);
    }

    int StartSession()
    {
        int propertiesSize = Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
        int total = propertiesSize + 2048 + 2048;   // room for the session name and an (unused) file name
        IntPtr buffer = Marshal.AllocHGlobal(total);
        try
        {
            ZeroMemory(buffer, total);
            var properties = new EVENT_TRACE_PROPERTIES();
            properties.Wnode.BufferSize = (uint)total;
            properties.Wnode.Flags = WnodeFlagTracedGuid;
            properties.Wnode.ClientContext = 1;                 // QueryPerformanceCounter timestamps
            properties.Wnode.Guid = Guid.NewGuid();
            properties.BufferSize = 64;                         // KB per buffer
            properties.MinimumBuffers = 4;
            properties.MaximumBuffers = 32;
            properties.LogFileMode = EventTraceRealTimeMode;
            properties.FlushTimer = 1;                          // deliver events at least once a second
            properties.LoggerNameOffset = (uint)propertiesSize;
            Marshal.StructureToPtr(properties, buffer, false);
            ulong handle;
            int status = StartTrace(out handle, SessionName, buffer);
            if (status == 0)
                sessionHandle = handle;
            return status;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // Asks for the four UDP events only, so heavy TCP traffic (downloads, video) doesn't flood the session.
    // The filter needs Windows 8.1 or later; without it, every network event arrives and the rest are skipped here.
    int EnableProvider(bool filtered)
    {
        Guid provider = KernelNetworkProvider;
        if (!filtered)
            return EnableTraceEx2(sessionHandle, ref provider, EventControlCodeEnableProvider, TraceLevelVerbose, ulong.MaxValue, 0, 0, IntPtr.Zero);

        ushort[] ids =
        {
            KernelNetworkPayload.UdpV4Sent, KernelNetworkPayload.UdpV4Received,
            KernelNetworkPayload.UdpV6Sent, KernelNetworkPayload.UdpV6Received,
        };
        int filterSize = 4 + 2 * ids.Length;    // EVENT_FILTER_EVENT_ID: BOOLEAN FilterIn, UCHAR Reserved, USHORT Count, USHORT Events[]
        IntPtr filter = Marshal.AllocHGlobal(filterSize);
        IntPtr descriptor = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(EVENT_FILTER_DESCRIPTOR)));
        IntPtr parameters = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ENABLE_TRACE_PARAMETERS)));
        try
        {
            Marshal.WriteByte(filter, 0, 1);    // FilterIn = TRUE: only these IDs
            Marshal.WriteByte(filter, 1, 0);
            Marshal.WriteInt16(filter, 2, (short)ids.Length);
            for (int i = 0; i < ids.Length; i++)
                Marshal.WriteInt16(filter, 4 + 2 * i, (short)ids[i]);

            Marshal.StructureToPtr(new EVENT_FILTER_DESCRIPTOR
            {
                Ptr = (ulong)filter.ToInt64(),
                Size = (uint)filterSize,
                Type = EventFilterTypeEventId,
            }, descriptor, false);
            Marshal.StructureToPtr(new ENABLE_TRACE_PARAMETERS
            {
                Version = EnableTraceParametersVersion2,
                EnableFilterDesc = descriptor,
                FilterDescCount = 1,
            }, parameters, false);
            return EnableTraceEx2(sessionHandle, ref provider, EventControlCodeEnableProvider, TraceLevelVerbose, ulong.MaxValue, 0, 0, parameters);
        }
        finally
        {
            Marshal.FreeHGlobal(parameters);
            Marshal.FreeHGlobal(descriptor);
            Marshal.FreeHGlobal(filter);
        }
    }

    static void StopSessionByName()
    {
        int size = Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES)) + 2048 + 2048;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            ZeroMemory(buffer, size);
            var properties = new EVENT_TRACE_PROPERTIES();
            properties.Wnode.BufferSize = (uint)size;
            properties.LoggerNameOffset = (uint)Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
            properties.LogFileNameOffset = properties.LoggerNameOffset + 2048;
            Marshal.StructureToPtr(properties, buffer, false);
            ControlTrace(0, SessionName, buffer, EventTraceControlStop);
        }
        catch (Exception)
        {
            // Not running, or never started: nothing to stop.
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    static void ZeroMemory(IntPtr buffer, int size)
    {
        for (int i = 0; i < size; i++)
            Marshal.WriteByte(buffer, i, 0);
    }

    static bool IsInvalid(ulong handle) => handle == InvalidHandle64 || handle == InvalidHandle32;

    // INVALID_PROCESSTRACE_HANDLE is (TRACEHANDLE)INVALID_HANDLE_VALUE: all ones in a 64-bit process,
    // 0x00000000FFFFFFFF in a 32-bit one.
    const ulong InvalidHandle64 = 0xFFFFFFFFFFFFFFFF;
    const ulong InvalidHandle32 = 0x00000000FFFFFFFF;

    const int ErrorAlreadyExists = 183;
    const int ErrorCancelled = 1223;
    const uint WnodeFlagTracedGuid = 0x00020000;
    const uint EventTraceRealTimeMode = 0x00000100;
    const uint EventTraceControlStop = 1;
    const uint EventControlCodeEnableProvider = 1;
    const byte TraceLevelVerbose = 5;
    const uint EventFilterTypeEventId = 0x80000200;
    const uint EnableTraceParametersVersion2 = 2;
    const uint ProcessTraceModeRealTime = 0x00000100;
    const uint ProcessTraceModeEventRecord = 0x10000000;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void EventRecordCallback(IntPtr eventRecord);

    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode)]
    static extern int StartTrace(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    static extern int ControlTrace(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    static extern int EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ulong OpenTrace(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    static extern int ProcessTrace([In] ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    static extern int CloseTrace(ulong traceHandle);
}

// Field offsets inside EVENT_RECORD, read directly instead of marshalling the whole record for every event.
// EVENT_HEADER is 80 bytes: ProviderId at 24, EventDescriptor.Id at 40. Then ETW_BUFFER_CONTEXT (4 bytes),
// ExtendedDataCount at 84, UserDataLength at 86, then the pointers ExtendedData and UserData.
static class EventRecordLayout
{
    public const int ProviderIdOffset = 24;
    public const int EventIdOffset = 40;
    public const int UserDataLengthOffset = 86;
    public static int UserDataOffset => IntPtr.Size == 8 ? 96 : 92;
}

[StructLayout(LayoutKind.Sequential)]
struct WNODE_HEADER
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
struct EVENT_TRACE_PROPERTIES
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

[StructLayout(LayoutKind.Sequential)]
struct EVENT_FILTER_DESCRIPTOR
{
    public ulong Ptr;
    public uint Size;
    public uint Type;
}

[StructLayout(LayoutKind.Sequential)]
struct ENABLE_TRACE_PARAMETERS
{
    public uint Version;
    public uint EnableProperty;
    public uint ControlFlags;
    public Guid SourceId;
    public IntPtr EnableFilterDesc;
    public uint FilterDescCount;
}

[StructLayout(LayoutKind.Sequential)]
struct EVENT_TRACE_HEADER
{
    public ushort Size;
    public ushort FieldTypeFlags;
    public uint Version;
    public uint ThreadId;
    public uint ProcessId;
    public long TimeStamp;
    public Guid Guid;
    public ulong ProcessorTime;
}

[StructLayout(LayoutKind.Sequential)]
struct EVENT_TRACE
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
struct SYSTEMTIME
{
    public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
struct TIME_ZONE_INFORMATION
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
struct TRACE_LOGFILE_HEADER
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
struct EVENT_TRACE_LOGFILEW
{
    public IntPtr LogFileName;
    public IntPtr LoggerName;
    public long CurrentTime;
    public uint BuffersRead;
    public uint ProcessTraceMode;
    public EVENT_TRACE CurrentEvent;
    public TRACE_LOGFILE_HEADER LogfileHeader;
    public IntPtr BufferCallback;
    public uint BufferSize;
    public uint Filled;
    public uint EventsLost;
    public IntPtr EventRecordCallback;
    public uint IsKernelTrace;
    public IntPtr Context;
}

// Expected native sizes, checked by the tests (64-bit) so a layout mistake can't reach Windows unnoticed.
static class EtwLayout
{
    public static int PropertiesSize => Marshal.SizeOf(typeof(EVENT_TRACE_PROPERTIES));
    public static int LogfileSize => Marshal.SizeOf(typeof(EVENT_TRACE_LOGFILEW));
    public static int LogfileHeaderSize => Marshal.SizeOf(typeof(TRACE_LOGFILE_HEADER));
    public static int EventTraceSize => Marshal.SizeOf(typeof(EVENT_TRACE));
    public static int TimeZoneSize => Marshal.SizeOf(typeof(TIME_ZONE_INFORMATION));
    public static int EnableParametersSize => Marshal.SizeOf(typeof(ENABLE_TRACE_PARAMETERS));
    public static int FilterDescriptorSize => Marshal.SizeOf(typeof(EVENT_FILTER_DESCRIPTOR));
    public static int EventRecordCallbackOffset => (int)Marshal.OffsetOf(typeof(EVENT_TRACE_LOGFILEW), "EventRecordCallback");
    public static int ProcessTraceModeOffset => (int)Marshal.OffsetOf(typeof(EVENT_TRACE_LOGFILEW), "ProcessTraceMode");
    public static int LoggerNameOffset => (int)Marshal.OffsetOf(typeof(EVENT_TRACE_PROPERTIES), "LoggerNameOffset");
}

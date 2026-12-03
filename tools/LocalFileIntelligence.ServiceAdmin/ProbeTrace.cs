using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LocalFileIntelligence.ServiceAdmin;

[SupportedOSPlatform("windows")]
internal sealed unsafe class ProbeTrace : IDisposable
{
    private const uint QueryControl = 0;
    private const uint StopControl = 1;
    private const uint RealTime = 0x100;
    private const uint NoPerProcessorBuffering = 0x10000000;
    private const int SessionNameLength = 128;
    private readonly string _name;
    private readonly Guid _attempt;
    private readonly ProbeBuffer _buffer = new();
    private readonly EventCallback _record;
    private nint _loggerName;
    private ulong _session;
    private ulong _consumer = ulong.MaxValue;
    private Task<uint>? _processing;

    internal ProbeTrace(Guid attempt)
    {
        _attempt = attempt;
        _name = Name(attempt);
        _record = Receive;
        SessionBuffer buffer = CreateBuffer(attempt);
        buffer.Properties.LogFileNameOffset = 0; // Real-time only, no ETL file.
        uint status = StartTrace(out ulong session, _name, &buffer);
        Check(status, "INSTALL_ETW_SESSION_FAILED");
        _session = session;
        try
        {
            _loggerName = Marshal.StringToHGlobalUni(_name);
            TraceLog source = new()
            {
                LoggerName = _loggerName,
                Mode = RealTime | 0x00001000 | 0x10000000, // Raw QPC timestamps and EVENT_RECORD callbacks.
                RecordCallback = Marshal.GetFunctionPointerForDelegate(_record),
            };
            _consumer = OpenTrace(ref source);
            if (_consumer == ulong.MaxValue)
            {
                throw new InstallException("INSTALL_ETW_CONSUMER_FAILED", Marshal.GetLastPInvokeError());
            }

            ulong consumer = _consumer;
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _processing = Task.Factory.StartNew(() => RunConsumer(consumer, entered),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!entered.Task.Wait(TimeSpan.FromSeconds(4)))
            {
                throw new InstallException("INSTALL_ETW_CONSUMER_TIMEOUT");
            }

            Guid provider = ProbeProtocol.Provider;
            Check(EnableTraceEx2(_session, in provider, 1, 4, 0, 0, 5000, 0), "INSTALL_ETW_PROVIDER_FAILED");
        }
        catch (Exception error) when (InstallException.IsOperationalFailure(error))
        {
            try
            {
                Dispose();
            }
            catch (Exception cleanup) when (InstallException.IsOperationalFailure(cleanup))
            {
                Program.WriteFailure(cleanup, attempt, cleanup: true);
            }

            throw;
        }
    }

    private uint RunConsumer(ulong consumer, TaskCompletionSource entered)
    {
        entered.SetResult();
        uint status = ProcessTrace(ref consumer, 1, 0, 0);
        GC.KeepAlive(_record);
        return status;
    }

    private static string Name(Guid attempt) => $"LocalFileIntelligence-Preflight-{attempt:D}";

    internal static void RequireAbsent(Guid attempt)
    {
        SessionBuffer buffer = CreateBuffer(attempt);
        uint status = ControlTrace(0, Name(attempt), &buffer, QueryControl);
        if (status != 4201)
        {
            throw new InstallException("INSTALL_ETW_SESSION_NOT_ABSENT", unchecked((int)status));
        }
    }

    internal static void ClearStale(Guid attempt)
    {
        string name = Name(attempt);
        SessionBuffer buffer = CreateBuffer(attempt);
        // Do not seed the identity used to verify a session returned by the query.
        buffer.Properties.Wnode.Guid = Guid.Empty;
        uint status = ControlTrace(0, name, &buffer, QueryControl);
        if (status == 4201) // ERROR_WMI_INSTANCE_NOT_FOUND
        {
            return;
        }

        Check(status, "INSTALL_ETW_QUERY_FAILED");
        if (buffer.Properties.Wnode.Guid != attempt || buffer.Properties.Mode != (RealTime | NoPerProcessorBuffering)
            || buffer.Properties.LogFileNameOffset != 0 && buffer.LogFileName[0] != '\0')
        {
            throw new InstallException("INSTALL_ETW_SESSION_MISMATCH");
        }

        ulong session = buffer.Properties.Wnode.HistoricalContext;
        if (session == 0)
        {
            throw new InstallException("INSTALL_ETW_SESSION_MISMATCH");
        }

        buffer = CreateBuffer(attempt);
        Check(ControlTrace(session, null, &buffer, StopControl), "INSTALL_ETW_STOP_FAILED");
    }

    private static SessionBuffer CreateBuffer(Guid attempt)
    {
        SessionBuffer buffer = default;
        buffer.Properties.Wnode = new()
        {
            BufferSize = (uint)sizeof(SessionBuffer),
            Guid = attempt,
            ClientContext = 1, // QueryPerformanceCounter.
            Flags = 0x20000, // WNODE_FLAG_TRACED_GUID.
        };
        buffer.Properties.Mode = RealTime | NoPerProcessorBuffering;
        buffer.Properties.BufferSize = 4;
        buffer.Properties.MinBuffers = 2;
        buffer.Properties.MaxBuffers = 8;
        buffer.Properties.FlushSeconds = 1;
        buffer.Properties.LoggerNameOffset = (uint)sizeof(TraceProperties);
        buffer.Properties.LogFileNameOffset = (uint)(sizeof(TraceProperties) + SessionNameLength * sizeof(char));
        return buffer;
    }

    private void Receive(EventRecord* record)
    {
        EventHeader header = record->Header;
        if (header.Provider != ProbeProtocol.Provider
            || header.Descriptor.Id is not (ProbeProtocol.InstallationResult or ProbeProtocol.HostFailure))
        {
            return;
        }

        ReadOnlySpan<byte> payload = record->Length <= ProbeProtocol.MaximumPayload && record->Data != 0
            ? new ReadOnlySpan<byte>((void*)record->Data, record->Length) : [];
        _buffer.Record(header.Pid, header.Timestamp, header.Descriptor.Id, header.Descriptor.Version, payload);
    }

    internal void Deliver(ProbeEvidence evidence, uint pid) => _buffer.Deliver(evidence, pid);

    internal void RequireLive()
    {
        if (_processing?.IsCompleted != false)
        {
            throw new InstallException("INSTALL_ETW_CONSUMER_STOPPED");
        }
    }

    internal void Finish()
    {
        StopSession();
        if (_processing is { } processing
            && (!processing.Wait(TimeSpan.FromSeconds(4)) || processing.Result != 0))
        {
            throw new InstallException("INSTALL_ETW_DRAIN_FAILED");
        }
    }

    private void StopSession()
    {
        if (_session == 0)
        {
            return;
        }

        SessionBuffer buffer = CreateBuffer(_attempt);
        Check(ControlTrace(_session, null, &buffer, StopControl), "INSTALL_ETW_STOP_FAILED");
        _session = 0;
        if (buffer.Properties.EventsLost != 0 || buffer.Properties.LogBuffersLost != 0 || buffer.Properties.RealTimeBuffersLost != 0)
        {
            _buffer.NoteLoss();
        }
    }

    public void Dispose()
    {
        try
        {
            StopSession();
        }
        finally
        {
            uint status = 0;
            if (_consumer != ulong.MaxValue)
            {
                status = CloseTrace(_consumer);
                _consumer = ulong.MaxValue;
            }

            if (_processing?.Wait(TimeSpan.FromSeconds(4)) == false)
            {
                throw new InstallException("INSTALL_ETW_CLOSE_TIMEOUT");
            }

            Marshal.FreeHGlobal(_loggerName);
            _loggerName = 0;
            Check(status is 7007 ? 0 : status, "INSTALL_ETW_CLOSE_FAILED");
        }
    }

    private static void Check(uint status, string code)
    {
        if (status != 0)
        {
            throw new InstallException(code, unchecked((int)status));
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventCallback(EventRecord* record);

    [StructLayout(LayoutKind.Sequential)]
    private struct Wnode
    {
        internal uint BufferSize, ProviderId;
        internal ulong HistoricalContext;
        internal long Timestamp;
        internal Guid Guid;
        internal uint ClientContext, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceProperties
    {
        internal Wnode Wnode;
        internal uint BufferSize, MinBuffers, MaxBuffers, MaxFileSize, Mode, FlushSeconds, EnableFlags;
        internal int AgeLimit;
        internal uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
        internal nint LoggerThread;
        internal uint LogFileNameOffset, LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionBuffer
    {
        internal TraceProperties Properties;
        internal fixed char LoggerName[SessionNameLength];
        internal fixed char LogFileName[1024];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventDescriptor
    {
        internal ushort Id;
        internal byte Version, Channel, Level, Opcode;
        internal ushort Task;
        internal ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventHeader
    {
        internal ushort Size, Type, Flags, Property;
        internal uint Thread, Pid;
        internal long Timestamp;
        internal Guid Provider;
        internal EventDescriptor Descriptor;
        internal ulong ProcessorTime;
        internal Guid Activity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventRecord
    {
        internal EventHeader Header;
        internal uint BufferContext;
        internal ushort ExtendedCount, Length;
        internal nint ExtendedData, Data, Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyEvent
    {
        internal ushort Size, Header, EventType, Version;
        internal uint Thread, Process;
        internal long Timestamp;
        internal Guid Guid;
        internal ulong ProcessorTime;
        internal uint InstanceId, ParentInstanceId;
        internal Guid ParentGuid;
        internal nint Data;
        internal uint DataLength, Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceLogHeader
    {
        internal uint BufferSize, Version, ProviderVersion, NumberOfProcessors;
        internal long EndTime;
        internal uint TimerResolution, MaximumFileSize, Mode, BuffersWritten;
        internal Guid LogInstance;
        internal nint LoggerName, LogFileName;
        internal fixed byte TimeZoneInformation[172];
        internal long BootTime, PerfFrequency, StartTime;
        internal uint Reserved, BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceLog
    {
        internal nint LogFileName, LoggerName;
        internal long CurrentTime;
        internal uint BuffersRead, Mode;
        internal LegacyEvent CurrentEvent;
        internal TraceLogHeader LogHeader;
        internal nint BufferCallback;
        internal uint BufferSize, Filled, EventsLost;
        internal nint RecordCallback;
        internal uint IsKernel;
        internal nint Context;
    }

    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint StartTrace(out ulong session, string name, SessionBuffer* properties);

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTrace(ulong session, string? name, SessionBuffer* properties, uint control);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint EnableTraceEx2(ulong session, in Guid provider, uint control, byte level, ulong anyKeyword,
        ulong allKeyword, uint timeoutMilliseconds, nint parameters);

    [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", ExactSpelling = true, SetLastError = true)]
    private static extern ulong OpenTrace(ref TraceLog source);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint ProcessTrace(ref ulong consumer, uint count, nint start, nint end);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint CloseTrace(ulong consumer);
}

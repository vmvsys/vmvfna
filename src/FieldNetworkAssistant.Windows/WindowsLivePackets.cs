using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// The packets of the running packet monitor as they arrive: a real-time event session of this program that listens to
/// the same provider the packet monitor records. It reads only, ends with the capture and needs administrator rights.
/// </summary>
public sealed class WindowsLivePackets : ILivePacketFeed
{
    private static readonly Guid Provider = new("4d4f80d9-c8bd-4d73-bb5b-19c90402c5ac");

    private const string SessionName = "VMVFNA-LivePackets";

    // Offsets and sizes for the 64-bit ABI of EVENT_TRACE_PROPERTIES, EVENT_TRACE_LOGFILEW and EVENT_RECORD.
    private const int PropertiesSize = 120;
    private const int NameBytes = 512;
    private const int LogFileSize = 448;
    private const int LogFileLoggerName = 8;
    private const int LogFileMode = 28;
    private const int LogFileCallback = 424;
    private const int RecordTime = 16;
    private const int RecordProvider = 24;
    private const int RecordId = 40;
    private const int RecordDataLength = 86;
    private const int RecordData = 96;

    private const uint AlreadyExists = 183;
    private const uint StopSession = 1;
    private const uint EnableProvider = 1;
    private const int RealTime = 0x100;
    private const int EventRecords = 0x1000_0000;
    private const int TracedGuid = 0x0002_0000;
    private const ulong InvalidTrace = ulong.MaxValue;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventCallback(IntPtr record);

    private readonly LivePacketQueue _packets = new();
    private readonly IAppLog _log;
    private readonly EventCallback _callback;
    private ulong _session;
    private ulong _trace = InvalidTrace;
    private IntPtr _logFile;
    private IntPtr _loggerName;
    private Thread? _reader;
    private bool _disposed;

    private WindowsLivePackets(IAppLog log)
    {
        _log = log;
        _callback = OnEvent;
    }

    /// <summary>Opens the view, or returns null and logs why; a capture works without it.</summary>
    public static ILivePacketFeed? TryStart(IAppLog log)
    {
        if (!Environment.Is64BitProcess)
        {
            return null;
        }

        var view = new WindowsLivePackets(log);
        try
        {
            if (view.Open() is not { } problem)
            {
                return view;
            }

            log.Warn("The live packet view could not be opened", ("step", problem.Step), ("error", problem.Error));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or ArgumentException or OutOfMemoryException)
        {
            log.Error("The live packet view could not be opened", ex);
        }

        view.Dispose();
        return null;
    }

    public IReadOnlyList<CapturedPacket> Take(int maxPackets, int maxBytes) => _packets.Take(maxPackets, maxBytes);

    private (string Step, uint Error)? Open()
    {
        var properties = Properties();
        try
        {
            var status = StartTraceW(out _session, SessionName, properties);
            if (status == AlreadyExists)
            {
                // Left behind by a helper that was ended; it is ours by its name.
                Stop(0);
                Marshal.FreeHGlobal(properties);
                properties = Properties();
                status = StartTraceW(out _session, SessionName, properties);
            }

            if (status != 0)
            {
                _session = 0;
                return ("start", status);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }

        var provider = Provider;
        var enabled = EnableTraceEx2(_session, in provider, EnableProvider, 5, 0xFFFF_FFFF, 0, 0, IntPtr.Zero);
        if (enabled != 0)
        {
            return ("enable", enabled);
        }

        _loggerName = Marshal.StringToHGlobalUni(SessionName);
        _logFile = Zeroed(LogFileSize);
        Marshal.WriteIntPtr(_logFile, LogFileLoggerName, _loggerName);
        Marshal.WriteInt32(_logFile, LogFileMode, RealTime | EventRecords);
        Marshal.WriteIntPtr(_logFile, LogFileCallback, Marshal.GetFunctionPointerForDelegate(_callback));
        _trace = OpenTraceW(_logFile);
        if (_trace == InvalidTrace)
        {
            return ("open", (uint)Marshal.GetLastWin32Error());
        }

        var trace = _trace;
        _reader = new Thread(() =>
        {
            // Returns when the session is stopped.
            var result = ProcessTrace([trace], 1, IntPtr.Zero, IntPtr.Zero);
            if (result != 0)
            {
                _log.Info("The live packet view ended", ("error", result));
            }
        })
        {
            IsBackground = true,
            Name = SessionName,
        };
        _reader.Start();
        return null;
    }

    private void OnEvent(IntPtr record)
    {
        try
        {
            if ((ushort)Marshal.ReadInt16(record, RecordId) != PacketMonitorEvent.Id || Marshal.PtrToStructure<Guid>(record + RecordProvider) != Provider)
            {
                return;
            }

            var data = new byte[(ushort)Marshal.ReadInt16(record, RecordDataLength)];
            Marshal.Copy(Marshal.ReadIntPtr(record, RecordData), data, 0, data.Length);
            _packets.AddEvent(data, DateTimeOffset.FromFileTime(Marshal.ReadInt64(record, RecordTime)));
        }
        catch (Exception ex)
        {
            // Called by Windows: nothing may be thrown back into it.
            _log.Warn("A live packet could not be read", ("reason", ex.Message));
        }
    }

    private static IntPtr Zeroed(int size)
    {
        var memory = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, memory, size);
        return memory;
    }

    private static IntPtr Properties()
    {
        var properties = Zeroed(PropertiesSize + NameBytes);
        Marshal.WriteInt32(properties, 0, PropertiesSize + NameBytes);
        Marshal.WriteInt32(properties, 40, 2); // Time stamps in system time.
        Marshal.WriteInt32(properties, 44, TracedGuid);
        Marshal.WriteInt32(properties, 48, 128); // Buffer size, KB.
        Marshal.WriteInt32(properties, 52, 8);
        Marshal.WriteInt32(properties, 56, 64);
        Marshal.WriteInt32(properties, 64, RealTime);
        Marshal.WriteInt32(properties, 68, 1); // Delivered at least every second.
        Marshal.WriteInt32(properties, 116, PropertiesSize);
        return properties;
    }

    /// <param name="session">The handle, or 0 to find the session by its name.</param>
    private static void Stop(ulong session)
    {
        var properties = Properties();
        try
        {
            _ = ControlTraceW(session, session == 0 ? SessionName : null, properties, StopSession);
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_session != 0)
        {
            Stop(_session);
        }

        if (_trace != InvalidTrace)
        {
            _ = CloseTrace(_trace);
        }

        // The memory stays while Windows may still use it.
        if (_reader is null || _reader.Join(TimeSpan.FromSeconds(5)))
        {
            Marshal.FreeHGlobal(_logFile);
            Marshal.FreeHGlobal(_loggerName);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint StartTraceW(out ulong session, string name, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTraceW(ulong session, string? name, IntPtr properties, uint control);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint EnableTraceEx2(ulong session, in Guid provider, uint control, byte level, ulong anyKeyword, ulong allKeyword, uint timeout, IntPtr parameters);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern ulong OpenTraceW(IntPtr logFile);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint ProcessTrace([In] ulong[] traces, uint count, IntPtr start, IntPtr end);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint CloseTrace(ulong trace);
}

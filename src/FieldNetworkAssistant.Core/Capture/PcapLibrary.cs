using System.Runtime.InteropServices;
using System.Text;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>
/// The functions of libpcap that are used, taken from a library already installed on the computer. On Windows that is
/// Npcap, which the user installs; it is not part of this program and not delivered with it.
/// </summary>
public sealed unsafe class PcapLibrary
{
    private const int ErrorBufferSize = 512;

    private readonly delegate* unmanaged[Cdecl]<nint> _version;
    private readonly delegate* unmanaged[Cdecl]<nint*, byte*, int> _findDevices;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _freeDevices;
    private readonly delegate* unmanaged[Cdecl]<byte*, int, int, int, byte*, nint> _openLive;
    private readonly delegate* unmanaged[Cdecl]<byte*, byte*, nint> _openOffline;
    private readonly delegate* unmanaged[Cdecl]<int, int, nint> _openDead;
    private readonly delegate* unmanaged[Cdecl]<nint, BpfProgram*, byte*, int, uint, int> _compile;
    private readonly delegate* unmanaged[Cdecl]<nint, BpfProgram*, int> _setFilter;
    private readonly delegate* unmanaged[Cdecl]<BpfProgram*, void> _freeCode;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, nint*, int> _next;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _dataLink;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nint> _dumpOpen;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, void> _dump;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _dumpFlush;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _dumpClose;
    private readonly delegate* unmanaged[Cdecl]<nint, uint*, int> _statistics;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> _lastError;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _close;

    [StructLayout(LayoutKind.Sequential)]
    private struct BpfProgram
    {
        public uint Length;
        public nint Instructions;
    }

    private PcapLibrary(nint library)
    {
        nint Entry(string name) => NativeLibrary.GetExport(library, name);

        // libpcap 1.10 and later: file names and device names are UTF-8, whatever the code page of Windows is.
        if (NativeLibrary.TryGetExport(library, "pcap_init", out var init))
        {
            var error = stackalloc byte[ErrorBufferSize];
            _ = ((delegate* unmanaged[Cdecl]<uint, byte*, int>)init)(1, error);
        }

        _version = (delegate* unmanaged[Cdecl]<nint>)Entry("pcap_lib_version");
        _findDevices = (delegate* unmanaged[Cdecl]<nint*, byte*, int>)Entry("pcap_findalldevs");
        _freeDevices = (delegate* unmanaged[Cdecl]<nint, void>)Entry("pcap_freealldevs");
        _openLive = (delegate* unmanaged[Cdecl]<byte*, int, int, int, byte*, nint>)Entry("pcap_open_live");
        _openOffline = (delegate* unmanaged[Cdecl]<byte*, byte*, nint>)Entry("pcap_open_offline");
        _openDead = (delegate* unmanaged[Cdecl]<int, int, nint>)Entry("pcap_open_dead");
        _compile = (delegate* unmanaged[Cdecl]<nint, BpfProgram*, byte*, int, uint, int>)Entry("pcap_compile");
        _setFilter = (delegate* unmanaged[Cdecl]<nint, BpfProgram*, int>)Entry("pcap_setfilter");
        _freeCode = (delegate* unmanaged[Cdecl]<BpfProgram*, void>)Entry("pcap_freecode");
        _next = (delegate* unmanaged[Cdecl]<nint, nint*, nint*, int>)Entry("pcap_next_ex");
        _dataLink = (delegate* unmanaged[Cdecl]<nint, int>)Entry("pcap_datalink");
        _dumpOpen = (delegate* unmanaged[Cdecl]<nint, byte*, nint>)Entry("pcap_dump_open");
        _dump = (delegate* unmanaged[Cdecl]<nint, nint, nint, void>)Entry("pcap_dump");
        _dumpFlush = (delegate* unmanaged[Cdecl]<nint, int>)Entry("pcap_dump_flush");
        _dumpClose = (delegate* unmanaged[Cdecl]<nint, void>)Entry("pcap_dump_close");
        _statistics = (delegate* unmanaged[Cdecl]<nint, uint*, int>)Entry("pcap_stats");
        _lastError = (delegate* unmanaged[Cdecl]<nint, nint>)Entry("pcap_geterr");
        _close = (delegate* unmanaged[Cdecl]<nint, void>)Entry("pcap_close");
    }

    /// <summary>Npcap where it installs itself, a directory only administrators can write to. Nothing else is searched.</summary>
    public static PcapLibrary? LoadNpcap()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var folder = Path.Combine(Environment.SystemDirectory, "Npcap");
        var main = Path.Combine(folder, "wpcap.dll");
        if (!File.Exists(main))
        {
            return null;
        }

        // The library it depends on lies next to it.
        NativeLibrary.TryLoad(Path.Combine(folder, "Packet.dll"), out _);
        return Load(main);
    }

    /// <summary>A library at a known place; null when it cannot be loaded or lacks a function.</summary>
    public static PcapLibrary? Load(string path)
    {
        if (!NativeLibrary.TryLoad(path, out var library))
        {
            return null;
        }

        try
        {
            return new PcapLibrary(library);
        }
        catch (EntryPointNotFoundException)
        {
            NativeLibrary.Free(library);
            return null;
        }
    }

    public string Version => Marshal.PtrToStringUTF8(_version()) ?? string.Empty;

    /// <summary>The device names the library can open.</summary>
    public IReadOnlyList<string> Devices()
    {
        nint list = 0;
        var error = stackalloc byte[ErrorBufferSize];
        if (_findDevices(&list, error) != 0)
        {
            throw new CaptureException(Text(error));
        }

        var names = new List<string>();
        try
        {
            // pcap_if_t begins with the pointer to the next entry and the name.
            for (var item = list; item != 0; item = Marshal.ReadIntPtr(item))
            {
                names.Add(Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(item, IntPtr.Size)) ?? string.Empty);
            }
        }
        finally
        {
            if (list != 0)
            {
                _freeDevices(list);
            }
        }

        return names;
    }

    public Handle OpenLive(string device, int snapLength, bool promiscuous, int timeoutMilliseconds)
    {
        var error = stackalloc byte[ErrorBufferSize];
        fixed (byte* name = Utf8(device))
        {
            var handle = _openLive(name, snapLength, promiscuous ? 1 : 0, timeoutMilliseconds, error);
            return handle != 0 ? new Handle(this, handle) : throw new CaptureException(Text(error));
        }
    }

    public Handle OpenFile(string path)
    {
        var error = stackalloc byte[ErrorBufferSize];
        fixed (byte* name = Utf8(path))
        {
            var handle = _openOffline(name, error);
            return handle != 0 ? new Handle(this, handle) : throw new CaptureException(Text(error));
        }
    }

    /// <summary>The complaint of the library about a filter expression, or null when it is correct.</summary>
    public string? CheckFilter(string expression)
    {
        using var dead = new Handle(this, _openDead(CaptureFile.Ethernet, 65535));
        return dead.Compile(expression, null);
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + '\0');

    private static string Text(byte* text) => Marshal.PtrToStringUTF8((nint)text) ?? string.Empty;

    /// <summary>An open source of packets, optionally writing them to a file. Used by one thread at a time.</summary>
    public sealed class Handle : IDisposable
    {
        private readonly PcapLibrary _library;
        private nint _handle;
        private nint _dumper;

        internal Handle(PcapLibrary library, nint handle)
        {
            _library = library;
            _handle = handle;
        }

        public int LinkType => _library._dataLink(_handle);

        private string LastError => Marshal.PtrToStringUTF8(_library._lastError(_handle)) ?? string.Empty;

        /// <summary>Compiles a filter and applies it when a handle is given.</summary>
        internal string? Compile(string expression, Handle? target)
        {
            BpfProgram program = default;
            fixed (byte* text = Utf8(expression))
            {
                // The network mask is only needed for "broadcast"; unknown is stated as such.
                if (_library._compile(_handle, &program, text, 1, 0xFFFFFFFF) != 0)
                {
                    return LastError;
                }
            }

            try
            {
                return target is null || _library._setFilter(target._handle, &program) == 0 ? null : target.LastError;
            }
            finally
            {
                _library._freeCode(&program);
            }
        }

        public void SetFilter(string expression)
        {
            if (expression.Length > 0 && Compile(expression, this) is { } problem)
            {
                throw new CaptureException(problem);
            }
        }

        public void WriteTo(string path)
        {
            fixed (byte* name = Utf8(path))
            {
                _dumper = _library._dumpOpen(_handle, name);
            }

            if (_dumper == 0)
            {
                throw new CaptureException(LastError);
            }
        }

        /// <summary>
        /// Reads the next packet and writes it to the file when one is open. Null when none arrived in time;
        /// <paramref name="ended"/> is set at the end of a file.
        /// </summary>
        public CapturedPacket? Next(out bool ended)
        {
            ended = false;
            nint header = 0, data = 0;
            var result = _library._next(_handle, &header, &data);
            if (result == -2)
            {
                ended = true;
                return null;
            }

            if (result < 0)
            {
                throw new CaptureException(LastError);
            }

            if (result == 0)
            {
                return null;
            }

            // struct pcap_pkthdr: a time in seconds and microseconds, whose size differs between systems, then lengths.
            var unix = !OperatingSystem.IsWindows();
            var seconds = unix ? Marshal.ReadInt64(header) : (uint)Marshal.ReadInt32(header);
            var micro = Marshal.ReadInt32(header, unix ? 8 : 4);
            var lengths = unix ? 16 : 8;
            var captured = Marshal.ReadInt32(header, lengths);
            var original = Marshal.ReadInt32(header, lengths + 4);
            if (captured is < 0 or > CaptureFile.MaxPacketBytes)
            {
                throw new CaptureException("The capture library returned an impossible packet length.");
            }

            var bytes = new byte[captured];
            Marshal.Copy(data, bytes, 0, captured);
            if (_dumper != 0)
            {
                _library._dump(_dumper, header, data);
            }

            return new CapturedPacket(DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(micro * 10L), LinkType, original, bytes);
        }

        /// <summary>Packets the driver lost, when it says.</summary>
        public long? Dropped()
        {
            // Room for the longer structure of Windows.
            var values = stackalloc uint[16];
            return _library._statistics(_handle, values) == 0 ? values[1] + (long)values[2] : null;
        }

        public void Dispose()
        {
            if (_dumper != 0)
            {
                _ = _library._dumpFlush(_dumper);
                _library._dumpClose(_dumper);
                _dumper = 0;
            }

            if (_handle != 0)
            {
                _library._close(_handle);
                _handle = 0;
            }
        }
    }
}

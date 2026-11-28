using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Windows.Wireless;

/// <summary>
/// Wi-Fi information through the Native Wifi API. Every item is optional: the component may be absent (Windows
/// Server), the service stopped, the driver may not answer, or Windows may withhold names without Location access.
/// </summary>
public sealed class WindowsWirelessInfoProvider : IWirelessInfoProvider, IDisposable
{
    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceNotActive = 1062;
    private const int BssTypeAny = 3;
    private const int AcmConnectionComplete = 10;
    private const int AcmDisconnected = 21;
    private const int MsmRoamingStart = 5;
    private const int MsmRoamingEnd = 6;

    // Reads that need Location access show the "location in use" indicator, so their answer is reused for a while.
    private static readonly TimeSpan NameCacheLifetime = TimeSpan.FromSeconds(30);

    private readonly IAppLog _log;
    private readonly WirelessHistory _history = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, long> _connections = [];
    private readonly Dictionary<Guid, (DateTime Read, WirelessInfo Info)> _names = [];

    // Kept in a field so the delegate outlives the native registration.
    private readonly WlanNative.NotificationCallback _callback;
    private IntPtr _handle;
    private string? _openFailure;
    private bool _opened;
    private uint _registered;
    private bool _roamingRefused;
    private bool _disposed;
    private EventHandler? _changed;

    public WindowsWirelessInfoProvider(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _callback = OnNotification;
    }

    public event EventHandler? Changed
    {
        add
        {
            lock (_gate)
            {
                _changed += value;
                if (Open())
                {
                    Register(includeRoaming: false);
                }
            }
        }

        remove
        {
            lock (_gate)
            {
                _changed -= value;
            }
        }
    }

    public IReadOnlyList<WirelessEvent> History(string adapterId) => _history.Get(adapterId);

    public long ConnectionCount(string adapterId)
    {
        lock (_gate)
        {
            return Guid.TryParse(adapterId, out var id) ? _connections.GetValueOrDefault(id) : 0;
        }
    }

    public WirelessInfo Query(string adapterId, bool includeNetworkName)
    {
        lock (_gate)
        {
            if (!Open())
            {
                return WirelessInfo.Unavailable(adapterId, _openFailure!);
            }

            try
            {
                var info = Read(adapterId, includeNetworkName);
                _history.Observe(info);
                return info;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                _log.Error("Wi-Fi information from the driver could not be decoded", ex);
                return WirelessInfo.Unavailable(adapterId, L.T("The wireless driver returned data that could not be read."));
            }
        }
    }

    public void Dispose()
    {
        IntPtr handle;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _changed = null;
            handle = _handle;
            _handle = IntPtr.Zero;
        }

        // Outside the lock: unregistering waits for a running callback, which also takes the lock.
        if (handle != IntPtr.Zero)
        {
            WlanNative.WlanRegisterNotification(handle, WlanNative.SourceNone, 0, null, IntPtr.Zero, IntPtr.Zero, out _);
            WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private bool Open()
    {
        if (_disposed)
        {
            _openFailure = L.T("Wi-Fi information is no longer available.");
            return false;
        }

        if (_handle != IntPtr.Zero)
        {
            return true;
        }

        // A missing component never appears while running; a stopped service may be started, so that is retried.
        if (_opened)
        {
            return false;
        }

        try
        {
            var status = WlanNative.WlanOpenHandle(WlanNative.ClientVersion, IntPtr.Zero, out _, out var handle);
            if (status == 0)
            {
                _handle = handle;
                return true;
            }

            _openFailure = status == ErrorServiceNotActive
                ? L.T("The WLAN AutoConfig service is not running, so Windows provides no Wi-Fi information.")
                : L.F("Windows did not open the Wi-Fi interface (error {0}).", status);
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _opened = true;
            _openFailure = L.T("The Windows Wireless LAN component is not installed on this system.");
            _log.Warn("Wi-Fi information is not available", ("reason", ex.Message));
            return false;
        }
    }

    private WirelessInfo Read(string adapterId, bool includeNetworkName)
    {
        var status = WlanNative.WlanEnumInterfaces(_handle, IntPtr.Zero, out var listPointer);
        if (status != 0)
        {
            return WirelessInfo.Unavailable(adapterId, L.F("Windows could not list Wi-Fi interfaces (error {0}).", status));
        }

        byte[] list;
        try
        {
            var count = Math.Clamp(Marshal.ReadInt32(listPointer), 0, 64);
            list = Copy(listPointer, 8 + (count * WlanData.InterfaceEntrySize));
        }
        finally
        {
            WlanNative.WlanFreeMemory(listPointer);
        }

        var entry = Guid.TryParse(adapterId, out var id) ? WlanData.ParseInterfaces(list).FirstOrDefault(i => i.Id == id) : null;
        if (entry is null)
        {
            return WirelessInfo.Unavailable(adapterId, L.T("Windows provides no Wi-Fi information for this adapter (the driver may not support it)."));
        }

        var info = new WirelessInfo
        {
            AdapterId = adapterId,
            IsAvailable = true,
            State = entry.State,
            NameAccess = NetworkNameAccess.NotRequested,
        };

        if (TryQuery(id, WlanNative.OpcodeRadioState, out var radio) == 0)
        {
            info = info with { RadioOn = WlanData.ParseRadioState(radio) };
        }

        if (entry.State != WirelessState.Connected)
        {
            _names.Remove(id);
            return info;
        }

        // The following need no Location access.
        if (TryQuery(id, WlanNative.OpcodeRealtimeConnectionQuality, out var quality) == 0)
        {
            var q = WlanData.ParseQuality(quality);
            info = info with
            {
                SignalPercent = q.SignalPercent,
                ReceiveKbps = q.ReceiveKbps,
                TransmitKbps = q.TransmitKbps,
                Standard = WirelessFormat.Standard(q.PhyType),
                FrequencyMhz = q.FrequencyMhz,
                RssiDbm = q.RssiDbm,
                Channel = q.FrequencyMhz is { } f ? WirelessFormat.Channel(f) : null,
            };
        }

        if (info.RssiDbm is null && TryQuery(id, WlanNative.OpcodeRssi, out var rssi) == 0 && rssi.Length >= 4
            && BitConverter.ToInt32(rssi) is < 0 and > -128 and var dbm)
        {
            info = info with { RssiDbm = dbm };
        }

        if (info.Channel is null && TryQuery(id, WlanNative.OpcodeChannelNumber, out var channel) == 0 && channel.Length >= 4
            && BitConverter.ToInt32(channel) is > 0 and < 256 and var number)
        {
            info = info with { Channel = number };
        }

        return includeNetworkName ? WithNetworkName(id, info) : info;
    }

    private WirelessInfo WithNetworkName(Guid id, WirelessInfo info)
    {
        if (!_roamingRefused)
        {
            Register(includeRoaming: true);
        }

        if (!_names.TryGetValue(id, out var cached) || DateTime.UtcNow - cached.Read > NameCacheLifetime)
        {
            cached = (DateTime.UtcNow, ReadNetworkName(id, info));
            _names[id] = cached;
        }

        var name = cached.Info;
        return info with
        {
            NameAccess = name.NameAccess,
            Ssid = name.Ssid,
            Bssid = name.Bssid,
            Security = name.Security,
            EnterpriseAuthentication = name.EnterpriseAuthentication,
            SignalPercent = info.SignalPercent ?? name.SignalPercent,
            ReceiveKbps = info.ReceiveKbps ?? name.ReceiveKbps,
            TransmitKbps = info.TransmitKbps ?? name.TransmitKbps,
            Standard = info.Standard ?? name.Standard,
            RssiDbm = info.RssiDbm ?? name.RssiDbm,
            FrequencyMhz = info.FrequencyMhz ?? name.FrequencyMhz,
            Channel = info.Channel ?? name.Channel,
        };
    }

    private WirelessInfo ReadNetworkName(Guid id, WirelessInfo info)
    {
        var status = TryQuery(id, WlanNative.OpcodeCurrentConnection, out var data);
        if (status != 0)
        {
            return info with { NameAccess = status == ErrorAccessDenied ? NetworkNameAccess.Denied : NetworkNameAccess.Unavailable };
        }

        var connection = WlanData.ParseConnection(data);
        var result = info with
        {
            NameAccess = NetworkNameAccess.Granted,
            Ssid = connection.Ssid,
            Bssid = connection.Bssid.IsZero ? null : connection.Bssid,
            Security = WirelessFormat.Security(connection.AuthAlgorithm),
            EnterpriseAuthentication = connection.EnterpriseAuthentication,
            SignalPercent = connection.SignalPercent,
            ReceiveKbps = connection.ReceiveKbps,
            TransmitKbps = connection.TransmitKbps,
            Standard = WirelessFormat.Standard(connection.PhyType),
        };

        if (WlanNative.WlanGetNetworkBssList(_handle, in id, IntPtr.Zero, BssTypeAny, 0, IntPtr.Zero, out var pointer) != 0)
        {
            return result;
        }

        try
        {
            var total = Math.Clamp(Marshal.ReadInt32(pointer), 0, 4 * 1024 * 1024);
            var bss = total >= 8
                ? WlanData.ParseBssList(Copy(pointer, total)).FirstOrDefault(b => b.Bssid == connection.Bssid)
                : null;
            return bss is null
                ? result
                : result with
                {
                    RssiDbm = bss.RssiDbm,
                    FrequencyMhz = bss.FrequencyMhz,
                    Channel = WirelessFormat.Channel(bss.FrequencyMhz),
                };
        }
        finally
        {
            WlanNative.WlanFreeMemory(pointer);
        }
    }

    private int TryQuery(Guid id, int opcode, out byte[] data)
    {
        data = [];
        var status = WlanNative.WlanQueryInterface(_handle, in id, opcode, IntPtr.Zero, out var size, out var pointer, IntPtr.Zero);
        if (status != 0)
        {
            return status;
        }

        try
        {
            data = Copy(pointer, (int)Math.Min(size, 64 * 1024));
            return 0;
        }
        finally
        {
            WlanNative.WlanFreeMemory(pointer);
        }
    }

    private static byte[] Copy(IntPtr pointer, int length)
    {
        var data = new byte[length];
        Marshal.Copy(pointer, data, 0, length);
        return data;
    }

    /// <summary>Connection events need no special access; roaming events need the same consent as network names.</summary>
    private void Register(bool includeRoaming)
    {
        var wanted = WlanNative.SourceAcm | (includeRoaming ? WlanNative.SourceMsm : 0);
        if ((_registered & wanted) == wanted)
        {
            return;
        }

        var status = WlanNative.WlanRegisterNotification(_handle, wanted, 0, _callback, IntPtr.Zero, IntPtr.Zero, out _);
        if (status == 0)
        {
            _registered = wanted;
        }
        else if (includeRoaming)
        {
            _roamingRefused = true;
            Register(includeRoaming: false);
        }
        else
        {
            _log.Warn("Wi-Fi notifications are not available", ("error", status));
        }
    }

    private void OnNotification(IntPtr data, IntPtr context)
    {
        // WLAN_NOTIFICATION_DATA: source, code, interface GUID. This runs on a thread owned by Windows.
        var source = (uint)Marshal.ReadInt32(data, 0);
        var code = Marshal.ReadInt32(data, 4);
        var guid = new byte[16];
        Marshal.Copy(data + 8, guid, 0, guid.Length);
        var id = new Guid(guid);

        WirelessEventKind? kind = source switch
        {
            WlanNative.SourceAcm when code == AcmConnectionComplete => WirelessEventKind.Connected,
            WlanNative.SourceAcm when code == AcmDisconnected => WirelessEventKind.Disconnected,
            WlanNative.SourceMsm when code == MsmRoamingStart => WirelessEventKind.RoamingStarted,
            WlanNative.SourceMsm when code == MsmRoamingEnd => WirelessEventKind.RoamingEnded,
            _ => null,
        };
        if (kind is not { } happened)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_gate)
            {
                _names.Remove(id);
                if (happened == WirelessEventKind.Connected)
                {
                    _connections[id] = _connections.GetValueOrDefault(id) + 1;
                }
            }

            _history.Add(id.ToString("B").ToUpperInvariant(), happened);
            _changed?.Invoke(this, EventArgs.Empty);
        });
    }
}

using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Broker;

/// <summary>An address created by this application. Only these may ever be removed by it.</summary>
public sealed record OwnedAddress(
    string AdapterId,
    Ipv4Address Address,
    int PrefixLength,
    long CreationTimestamp,
    DateTimeOffset CreatedUtc);

public enum BrokerStatus
{
    Success,

    /// <summary>Windows duplicate address detection found another host using the address.</summary>
    Conflict,
    AlreadyExists,
    NotOwned,
    AccessDenied,

    /// <summary>The user refused the elevation prompt.</summary>
    ElevationDeclined,
    AdapterUnavailable,

    /// <summary>Refused by the application's own safety rules.</summary>
    Rejected,
    Failed,
}

public sealed record BrokerResult(BrokerStatus Status, string Message = "")
{
    public static readonly BrokerResult Ok = new(BrokerStatus.Success);

    public bool IsSuccess => Status == BrokerStatus.Success;

    /// <summary>Errors that will repeat for every further request and so must stop automatic configuration.</summary>
    public bool IsFatal => Status is BrokerStatus.AccessDenied or BrokerStatus.ElevationDeclined;
}

/// <summary>The only component allowed to change the network configuration.</summary>
public interface IAddressBroker
{
    /// <summary>Makes sure changes can be made (may show the elevation prompt).</summary>
    Task<BrokerResult> PrepareAsync(CancellationToken cancellationToken = default);

    /// <summary>Adds a secondary address and waits for duplicate address detection to pass.</summary>
    Task<BrokerResult> AddAsync(string adapterId, Ipv4Address address, int prefixLength, TimeSpan dadTimeout, CancellationToken cancellationToken = default);

    /// <summary>Removes an address, only if this application created it.</summary>
    Task<BrokerResult> RemoveAsync(string adapterId, Ipv4Address address, CancellationToken cancellationToken = default);

    Task<BrokerResult> RemoveAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Renews the DHCP lease of one interface. Only ever called on the user's explicit request.</summary>
    Task<BrokerResult> RenewDhcpAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new BrokerResult(BrokerStatus.Rejected, Localization.L.T("Renewing the DHCP lease is not available.")));

    /// <summary>
    /// Switches an interface between DHCP and manual IPv4 settings. Only ever called after the user has confirmed
    /// it: it replaces the stored configuration of the interface, including its gateway and DNS servers.
    /// </summary>
    Task<BrokerResult> SetIpv4Async(string adapterId, Ipv4Configuration configuration, CancellationToken cancellationToken = default) =>
        Task.FromResult(new BrokerResult(BrokerStatus.Rejected, Localization.L.T("Changing the IP settings is not available.")));

    /// <summary>
    /// Reads the password of a saved Wi-Fi profile with administrator rights. Only ever called when the user asks to
    /// see it. The password is returned only on success.
    /// </summary>
    Task<(BrokerResult Result, string? Key)> ReadWifiKeyAsync(string adapterId, string profile, CancellationToken cancellationToken = default) =>
        Task.FromResult<(BrokerResult, string?)>((new BrokerResult(BrokerStatus.Rejected, Localization.L.T("Reading saved Wi-Fi passwords is not available.")), null));

    /// <summary>Removes a saved Wi-Fi profile with administrator rights, after the user has confirmed it.</summary>
    Task<BrokerResult> DeleteWifiProfileAsync(string adapterId, string profile, CancellationToken cancellationToken = default) =>
        Task.FromResult(new BrokerResult(BrokerStatus.Rejected, Localization.L.T("Removing saved Wi-Fi profiles is not available.")));

    /// <summary>
    /// Starts, watches or ends a capture with the packet monitor of Windows. Starting is only ever requested by the
    /// user.
    /// </summary>
    Task<(BrokerResult Result, MonitorCaptureState? State)> PacketMonitorAsync(PacketMonitorAction action, MonitorCaptureRequest? request, CancellationToken cancellationToken = default) =>
        Task.FromResult<(BrokerResult, MonitorCaptureState?)>((new BrokerResult(BrokerStatus.Rejected, Localization.L.T("Packet capture is not available.")), null));

    Task<IReadOnlyList<OwnedAddress>> GetOwnedAsync(CancellationToken cancellationToken = default);
}

/// <summary>Thin wrapper over the Windows unicast address table. Methods return Win32 error codes (0 = success).</summary>
public interface IUnicastAddressApi
{
    int Create(ulong interfaceLuid, Ipv4Address address, int prefixLength);

    int Delete(ulong interfaceLuid, Ipv4Address address);

    /// <summary>The live row, or null when the address is not configured on the interface.</summary>
    AdapterAddress? Get(ulong interfaceLuid, Ipv4Address address);
}

public static class Win32Error
{
    public const int Success = 0;
    public const int AccessDenied = 5;
    public const int InvalidParameter = 87;
    public const int NotFound = 1168;
    public const int ObjectAlreadyExists = 5010;
}

public interface IOwnedAddressStore
{
    IReadOnlyList<OwnedAddress> Load();

    void Save(IReadOnlyList<OwnedAddress> addresses);
}

public sealed class OwnedAddressDocument
{
    public int SchemaVersion { get; set; } = 1;

    public List<OwnedAddress> Addresses { get; set; } = [];
}

public sealed class FileOwnedAddressStore : IOwnedAddressStore
{
    private readonly JsonStore<OwnedAddressDocument> _store;

    public FileOwnedAddressStore(string path, IAppLog? log = null) =>
        _store = new JsonStore<OwnedAddressDocument>(path, () => new OwnedAddressDocument(), log);

    public IReadOnlyList<OwnedAddress> Load() => _store.Load().Addresses ?? [];

    public void Save(IReadOnlyList<OwnedAddress> addresses) =>
        _store.Save(new OwnedAddressDocument { Addresses = [.. addresses] });
}

public static class OwnershipRules
{
    private static readonly TimeSpan PendingBefore = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PendingAfter = TimeSpan.FromSeconds(60);

    /// <summary>
    /// True only when the live address is the very object the application created: manually configured, same prefix
    /// and same Windows creation timestamp. An address that was removed and re-created by the user does not match.
    /// </summary>
    public static bool Matches(OwnedAddress owned, string adapterId, AdapterAddress live)
    {
        if (!string.Equals(owned.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase)
            || owned.Address != live.Address
            || owned.PrefixLength != live.PrefixLength
            || live.Origin != AddressOrigin.Manual)
        {
            return false;
        }

        if (owned.CreationTimestamp != 0)
        {
            return owned.CreationTimestamp == live.CreationTimestamp;
        }

        // The process stopped between creating the address and recording its timestamp.
        if (live.CreationTimestamp <= 0)
        {
            return false;
        }

        var created = DateTimeOffset.FromFileTime(live.CreationTimestamp);
        return created >= owned.CreatedUtc - PendingBefore && created <= owned.CreatedUtc + PendingAfter;
    }

    public static bool IsOwned(IEnumerable<OwnedAddress> owned, string adapterId, AdapterAddress live) =>
        owned.Any(o => Matches(o, adapterId, live));
}

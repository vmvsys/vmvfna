using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Net;

/// <summary>What kind of network interface this is from the user's point of view.</summary>
public enum InterfaceCategory
{
    Ethernet,
    UsbEthernet,
    WiFi,

    /// <summary>Software Ethernet adapter of a hypervisor or similar (Hyper-V, VMware, VirtualBox).</summary>
    Virtual,
    Vpn,
    Loopback,
    Other,
}

/// <summary>Pure rules used to tell adapter types apart.</summary>
public static class InterfaceClassifier
{
    // VPN clients often present themselves as ordinary Ethernet adapters, so the description has to be consulted.
    private static readonly string[] VpnMarkers =
    [
        "TAP-", "TAP Adapter", "VPN", "WireGuard", "Wintun", "OpenVPN", "Tailscale", "ZeroTier", "AnyConnect",
        "Secure Client", "Fortinet", "FortiSSL", "PANGP", "Juniper", "Pulse Secure", "Check Point", "SonicWall",
        "Zscaler", "Cloudflare WARP", "NordLynx", "Sophos", "GlobalProtect", "Hamachi",
    ];

    // Software adapters that are not a network segment a field engineer could meaningfully configure.
    private static readonly string[] UnsuitableMarkers =
    [
        "Wi-Fi Direct", "Bluetooth", "Kernel Debug", "WAN Miniport", "Loopback", "Teredo", "6to4", "IP-HTTPS",
    ];

    public static bool LooksLikeVpn(string description) => Contains(description, VpnMarkers);

    public static bool IsUnsuitableVirtual(string description) => Contains(description, UnsuitableMarkers);

    /// <summary>True for a Plug and Play instance on the USB bus (USB dongles and most docking stations).</summary>
    public static bool IsUsbDevice(string? pnpInstanceId) =>
        pnpInstanceId?.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) == true;

    public static InterfaceCategory Classify(AdapterKind kind, bool isPhysical, bool isUsb, string description) => kind switch
    {
        AdapterKind.Loopback => InterfaceCategory.Loopback,
        AdapterKind.Tunnel => InterfaceCategory.Vpn,
        AdapterKind.Wireless when isPhysical => InterfaceCategory.WiFi,
        AdapterKind.Ethernet when isPhysical => isUsb ? InterfaceCategory.UsbEthernet : InterfaceCategory.Ethernet,
        AdapterKind.Ethernet or AdapterKind.Wireless or AdapterKind.Other when LooksLikeVpn(description) => InterfaceCategory.Vpn,
        AdapterKind.Ethernet when !IsUnsuitableVirtual(description) => InterfaceCategory.Virtual,
        _ => InterfaceCategory.Other,
    };

    public static string Describe(InterfaceCategory category) => category switch
    {
        InterfaceCategory.Ethernet => L.T("Ethernet"),
        InterfaceCategory.UsbEthernet => L.T("USB Ethernet"),
        InterfaceCategory.WiFi => "Wi-Fi",
        InterfaceCategory.Virtual => L.T("Virtual"),
        InterfaceCategory.Vpn => L.T("VPN / tunnel"),
        InterfaceCategory.Loopback => L.T("Loopback"),
        _ => L.T("Other"),
    };

    private static bool Contains(string text, string[] markers) =>
        markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Which interfaces the application may add addresses to. Physical wired and wireless adapters always; virtual ones
/// only when the user opted in; VPN, tunnel and loopback interfaces never. Enforced again by the elevated helper.
/// </summary>
public sealed record AdapterPolicy(bool AllowVirtual = false)
{
    public static readonly AdapterPolicy Default = new();

    public bool CanConfigure(AdapterSnapshot adapter) => adapter.Category switch
    {
        InterfaceCategory.Ethernet or InterfaceCategory.UsbEthernet or InterfaceCategory.WiFi => true,
        InterfaceCategory.Virtual => AllowVirtual,
        _ => false,
    };

    /// <summary>Why the interface is not changed, or null when it may be configured.</summary>
    public string? Refusal(AdapterSnapshot adapter) => CanConfigure(adapter)
        ? null
        : adapter.Category == InterfaceCategory.Virtual
            ? L.T("This is a virtual adapter. Enable virtual adapters in Settings to add addresses to it.")
            : L.F("Addresses are never added to this kind of interface ({0}).", InterfaceClassifier.Describe(adapter.Category));
}

public enum SourceProblem
{
    None,
    InterfaceMissing,
    LinkDown,
    NoAddress,
    NotReachable,
}

/// <summary>The local address to send from so that traffic uses the chosen interface.</summary>
public sealed record SourceChoice(Ipv4Address? Source, SourceProblem Problem, string InterfaceName = "", bool OnLink = false)
{
    public string Message => Problem switch
    {
        SourceProblem.None => string.Empty,
        SourceProblem.InterfaceMissing => L.T("The interface is not present or is disabled."),
        SourceProblem.LinkDown => L.F("'{0}' is not connected.", InterfaceName),
        SourceProblem.NoAddress => L.F("'{0}' has no usable IPv4 address.", InterfaceName),
        _ => L.F("The target is not on a network of '{0}' and that interface has no gateway.", InterfaceName),
    };

    /// <summary>
    /// Never relies on the system default route: either the target is directly attached to the interface, or the
    /// interface's own address is used so that its own gateway carries the traffic.
    /// </summary>
    public static SourceChoice For(NetworkSnapshot snapshot, string? adapterId, Ipv4Address target)
    {
        var adapter = snapshot.FindAdapter(adapterId);
        if (adapter is null)
        {
            return new(null, SourceProblem.InterfaceMissing);
        }

        if (!adapter.IsLinkUp)
        {
            return new(null, SourceProblem.LinkDown, adapter.Name);
        }

        var usable = adapter.Addresses.Where(a => a.State is DadState.Preferred or DadState.Deprecated).ToList();
        var onLink = usable.Where(a => a.Subnet.Contains(target)).OrderByDescending(a => a.PrefixLength).FirstOrDefault();
        if (onLink is not null)
        {
            return new(onLink.Address, SourceProblem.None, adapter.Name, OnLink: true);
        }

        var routed = usable.Where(a => !a.IsLinkLocal).OrderBy(a => a.Origin != AddressOrigin.Dhcp).FirstOrDefault();
        if (routed is null)
        {
            return new(null, SourceProblem.NoAddress, adapter.Name);
        }

        return adapter.Gateways.Count > 0
            ? new(routed.Address, SourceProblem.None, adapter.Name)
            : new(null, SourceProblem.NotReachable, adapter.Name);
    }
}

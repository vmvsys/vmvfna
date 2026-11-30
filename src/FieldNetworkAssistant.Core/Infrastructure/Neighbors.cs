using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Infrastructure;

public enum DiscoveryProtocol
{
    Lldp,
    Cdp,
}

/// <summary>What one neighbour protocol says about the far end of a port, in a shape common to LLDP and CDP.</summary>
public sealed record Neighbor(DiscoveryProtocol Protocol, int? LocalIfIndex, LocalPortSource LocalSource)
{
    public string? Name { get; init; }

    public MacAddress? ChassisMac { get; init; }

    public MacAddress? PortMac { get; init; }

    public string? PortId { get; init; }

    public IReadOnlyList<string> Addresses { get; init; } = [];

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public string? Platform { get; init; }

    public bool IsPhone => Capabilities.Contains("telephone");

    public bool IsAccessPoint => Capabilities.Contains("wlan-access-point");

    /// <summary>
    /// A switch or router: further devices are expected behind it. A telephone with its small built-in switch is not
    /// counted.
    /// </summary>
    public bool IsNetworkDevice => !IsPhone
        && Capabilities.Any(c => c is "bridge" or "router" or "switch" or "transparent-bridge" or "source-route-bridge" or "repeater");

    public string DisplayName => Name ?? ChassisMac?.ToString() ?? Addresses.FirstOrDefault() ?? PortId ?? "?";
}

public static class NeighborReading
{
    public static IEnumerable<Neighbor> Neighbors(this SwitchSnapshot snapshot) =>
        snapshot.LldpNeighbors.Select(n => new Neighbor(DiscoveryProtocol.Lldp, n.LocalIfIndex, n.LocalSource)
        {
            Name = n.SystemName,
            ChassisMac = n.ChassisIdSubtype == 4 && MacAddress.TryParse(n.ChassisId, out var chassis) ? chassis : null,
            PortMac = n.PortIdSubtype == 3 && MacAddress.TryParse(n.PortId, out var port) ? port : null,
            PortId = n.PortId,

            // Telephones and some cameras give their address as the chassis identifier.
            Addresses = n.ChassisIdSubtype == 5 && n.ChassisId is not null ? [.. n.ManagementAddresses.Append(n.ChassisId).Distinct()] : n.ManagementAddresses,
            Capabilities = n.Capabilities,
            Platform = n.SystemDescription,
        })
        .Concat(snapshot.CdpNeighbors.Select(n => new Neighbor(DiscoveryProtocol.Cdp, n.LocalIfIndex, LocalPortSource.Matched)
        {
            Name = n.DeviceId,
            PortId = n.PortId,
            Addresses = n.Address is null ? [] : [n.Address],
            Capabilities = n.Capabilities,
            Platform = n.Platform,
        }));

    /// <summary>The collected device a neighbour entry points at, if it is one of them and only one fits.</summary>
    public static SwitchSnapshot? FindDevice(this Neighbor neighbor, IReadOnlyList<SwitchSnapshot> snapshots)
    {
        SwitchSnapshot? Only(Func<SwitchSnapshot, bool> match)
        {
            var found = snapshots.Where(match).Take(2).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        // From the most to the least certain way of recognising a device.
        return (neighbor.ChassisMac is { } mac
                ? Only(s => s.BridgeAddress == mac || (MacAddress.TryParse(s.LldpChassisId, out var own) && own == mac))
                : null)
            ?? Only(s => neighbor.Addresses.Contains(s.Address))
            ?? (neighbor.Name is { Length: > 0 } name ? Only(s => SameName(s.System.Name, name)) : null);
    }

    /// <summary>
    /// "sw1" and "sw1.example.net" name the same device; CDP often appends the domain or a serial number in
    /// parentheses.
    /// </summary>
    public static bool SameName(string? first, string? second)
    {
        static string Short(string name)
        {
            var cut = name.IndexOf('(');
            if (cut > 0)
            {
                name = name[..cut];
            }

            return name.Trim();
        }

        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
        {
            return false;
        }

        var (a, b) = (Short(first), Short(second));
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(b + ".", StringComparison.OrdinalIgnoreCase)
            || b.StartsWith(a + ".", StringComparison.OrdinalIgnoreCase);
    }
}

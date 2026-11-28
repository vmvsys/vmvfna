using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Diagnostics;

/// <summary>One row of the Windows IPv4 route table (MIB_IPFORWARD_ROW2).</summary>
public sealed record RouteRecord
{
    public required Ipv4Subnet Destination { get; init; }

    public Ipv4Address NextHop { get; init; }

    public int InterfaceIndex { get; init; }

    public long RouteMetric { get; init; }

    /// <summary>Metric of the interface; Windows adds it to the route metric. Null when unknown.</summary>
    public long? InterfaceMetric { get; init; }

    /// <summary>NL_ROUTE_PROTOCOL value.</summary>
    public int Protocol { get; init; }

    /// <summary>NL_ROUTE_ORIGIN value.</summary>
    public int Origin { get; init; }

    public bool Loopback { get; init; }
}

public interface IRouteTableProvider
{
    IReadOnlyList<RouteRecord> Read();
}

public enum RouteKind
{
    Default,
    OnLink,
    ViaGateway,
    Host,
    LocalAddress,
    Broadcast,
    Multicast,
}

public sealed record RouteView(RouteRecord Route, RouteKind Kind, string InterfaceName, string? InterfaceId, Ipv4Address? InterfaceAddress)
{
    public long EffectiveMetric => Route.RouteMetric + (Route.InterfaceMetric ?? 0);

    /// <summary>False when the interface of the route has no link.</summary>
    public bool InterfaceConnected { get; init; } = true;

    /// <summary>More than one route leads to exactly this destination.</summary>
    public bool HasAlternatives { get; init; }

    /// <summary>Among several routes to this destination, the one with the lowest total metric.</summary>
    public bool Preferred { get; init; } = true;
}

public static class RouteAnalysis
{
    public static IReadOnlyList<RouteView> Build(IReadOnlyList<RouteRecord> routes, NetworkSnapshot snapshot)
    {
        var views = routes.Select(route =>
        {
            var adapter = snapshot.Adapters.FirstOrDefault(a => a.Index == route.InterfaceIndex);

            // The source Windows would use: an address of the interface in the destination or next hop network.
            var target = route.NextHop != Ipv4Address.Any ? route.NextHop : route.Destination.Network;
            var address = adapter?.Addresses.FirstOrDefault(a => a.Subnet.Contains(target))?.Address
                          ?? adapter?.Addresses.FirstOrDefault(a => !a.IsLinkLocal)?.Address
                          ?? adapter?.Addresses.FirstOrDefault()?.Address;
            return new RouteView(route, Classify(route, adapter), adapter?.Name ?? L.F("interface {0}", route.InterfaceIndex), adapter?.Id, address)
            {
                InterfaceConnected = adapter?.IsLinkUp ?? true,
            };
        }).ToList();

        var groups = views.GroupBy(v => v.Route.Destination).ToDictionary(g => g.Key, g => g.ToList());
        return views
            .Select(v =>
            {
                var same = groups[v.Route.Destination];

                // Routes over a disconnected interface cannot win while a connected one exists.
                var usable = same.Where(s => s.InterfaceConnected).ToList();
                var best = (usable.Count > 0 ? usable : same).Min(s => s.EffectiveMetric);
                return v with
                {
                    HasAlternatives = same.Count > 1,
                    Preferred = same.Count == 1 || (v.EffectiveMetric == best && (usable.Count == 0 || v.InterfaceConnected)),
                };
            })
            .OrderBy(v => v.Route.Destination.Network)
            .ThenBy(v => v.Route.Destination.PrefixLength)
            .ThenBy(v => v.EffectiveMetric)
            .ToList();
    }

    private static RouteKind Classify(RouteRecord route, AdapterSnapshot? adapter)
    {
        var destination = route.Destination;
        if (destination.PrefixLength == 0)
        {
            return RouteKind.Default;
        }

        if (destination.Network.IsMulticast)
        {
            return RouteKind.Multicast;
        }

        if (destination.PrefixLength == 32)
        {
            if (destination.Network.Value == uint.MaxValue
                || adapter?.Addresses.Any(a => a.PrefixLength < 31 && a.Subnet.Broadcast == destination.Network) == true)
            {
                return RouteKind.Broadcast;
            }

            return route.Loopback || adapter?.Addresses.Any(a => a.Address == destination.Network) == true || destination.Network.IsLoopback
                ? RouteKind.LocalAddress
                : RouteKind.Host;
        }

        return route.NextHop == Ipv4Address.Any ? RouteKind.OnLink : RouteKind.ViaGateway;
    }

    public static string Describe(RouteKind kind) => kind switch
    {
        RouteKind.Default => L.T("Default route"),
        RouteKind.OnLink => L.T("On-link network"),
        RouteKind.ViaGateway => L.T("Via gateway"),
        RouteKind.Host => L.T("Host route"),
        RouteKind.LocalAddress => L.T("Own address"),
        RouteKind.Broadcast => L.T("Broadcast"),
        _ => L.T("Multicast"),
    };

    /// <summary>How the route got into the table, from NL_ROUTE_PROTOCOL.</summary>
    public static string DescribeProtocol(int protocol) => protocol switch
    {
        2 => L.T("Local"),
        3 or 10006 or 10007 => L.T("Static"),
        4 => L.T("ICMP redirect"),
        8 => "RIP",
        13 => "OSPF",
        14 => "BGP",
        19 => "DHCP",
        10002 => L.T("Automatic static"),
        _ => L.F("Protocol {0}", protocol),
    };
}

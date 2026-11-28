using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Windows;

/// <summary>The IPv4 route table through GetIpForwardTable2. Read only: nothing here can add or remove routes.</summary>
public sealed class WindowsRouteTable : IRouteTableProvider
{
    public IReadOnlyList<RouteRecord> Read()
    {
        var metrics = new Dictionary<uint, long?>();
        long? InterfaceMetric(uint index)
        {
            if (!metrics.TryGetValue(index, out var metric))
            {
                var row = new Native.IpInterfaceRow { Family = Native.AfInet, InterfaceIndex = index };
                metrics[index] = metric = Native.GetIpInterfaceEntry(ref row) == 0 ? row.Metric : null;
            }

            return metric;
        }

        return Native.ReadTable<Native.ForwardRow>(Native.GetIpForwardTable2(Native.AfInet, out var table), table, "GetIpForwardTable2")
            .Select(r => new RouteRecord
            {
                Destination = new Ipv4Subnet(Native.FromNative(r.Destination), r.PrefixLength),
                NextHop = Native.FromNative(r.NextHop),
                InterfaceIndex = (int)r.InterfaceIndex,
                RouteMetric = r.Metric,
                InterfaceMetric = InterfaceMetric(r.InterfaceIndex),
                Protocol = r.Protocol,
                Origin = r.Origin,
                Loopback = r.Loopback != 0,
            })
            .ToList();
    }
}

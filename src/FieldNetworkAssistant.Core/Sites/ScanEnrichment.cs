using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Topology;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>
/// Adds to a scan what other tools have collected about the same devices, so that later scans can be compared on it.
/// Nothing is asked from the network here.
/// </summary>
public static class ScanEnrichment
{
    public static ScanSnapshot Enrich(this ScanSnapshot scan, Func<Ipv4Address, MacAddress?, DeviceRecord?> known, IReadOnlyList<SwitchSnapshot> switches)
    {
        var lookup = PortMapper.Index(switches);
        var power = new Dictionary<SwitchSnapshot, PoeReport>(ReferenceEqualityComparer.Instance);
        var hosts = scan.Hosts.Select(host =>
        {
            var record = known(host.Address, host.Mac);

            // Facts of a record whose MAC address differs describe another device that had this address.
            if (record is { Mac: { } other } && host.Mac is { } mac && other != mac)
            {
                record = null;
            }

            host = host with
            {
                Model = record?.Onvif?.Model ?? record?.Upnp?.ModelName,
                Firmware = record?.Onvif?.FirmwareVersion,
                Serial = record?.Onvif?.SerialNumber ?? record?.Upnp?.SerialNumber,
                SnmpName = record?.Snmp?.Name,
            };
            if (host.Mac is null || host.IsLocal || switches.Count == 0 || lookup.Find(host.Mac.Value, host.Address).Best is not { } port)
            {
                return host;
            }

            if (!power.TryGetValue(port.Switch, out var report))
            {
                report = power[port.Switch] = PoeDiagnostics.Analyze(port.Switch);
            }

            var supplied = port.IfIndex is null ? null : report.Ports.Where(p => p.IfIndex == port.IfIndex).Take(2).ToList() is [var only] ? only : null;
            return host with
            {
                SwitchName = port.Switch.DisplayName,
                SwitchAddress = port.Switch.Address,
                SwitchPort = port.PortName,
                PortConfidence = port.Confidence,
                Vlans = port.Vlans.Count > 0 ? [.. port.Vlans] : null,
                PoeState = supplied?.State,
                PoeClass = supplied?.Class,
                PoeWatts = supplied?.Consumption.Watts,
            };
        }).ToList();

        if (switches.Count == 0)
        {
            return scan with { Hosts = hosts };
        }

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = switches, UnknownAddresses = false });
        var links = graph.Edges
            .Select(e => (Edge: e, From: graph.Node(e.From)!, To: graph.Node(e.To)!))
            .Where(l => l.From.IsInfrastructure && l.To.IsInfrastructure)
            .Select(l => new SnapshotLink(l.From.Label, l.Edge.FromPort, l.To.Label, l.Edge.ToPort, l.Edge.Class))
            .ToList();
        return scan with { Hosts = hosts, SwitchDataTaken = switches.Min(s => s.CollectedAt), Links = links };
    }
}

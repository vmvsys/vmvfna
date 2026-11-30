using System.Globalization;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Core.Ssdp;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>
/// Turns what a tool found into the common form that is kept and compared. Field names are the English texts; values
/// are what the devices reported, in a form that does not depend on the language.
/// </summary>
public static class ResultMaps
{
    private static ResultField Field(string name, object? value, bool compared = true) =>
        new(name, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, compared);

    private static ResultItem Item(string key, string name, params ResultField?[] fields) =>
        new(key, name, [.. fields.Where(f => f is { Value.Length: > 0 }).Select(f => f!)]);

    private static string Join<T>(IEnumerable<T> values) => string.Join(", ", values);

    public static ToolResult Traceroute(TraceResult trace) => new()
    {
        Tool = ResultTools.Traceroute,
        Subject = trace.Request.Target.ToString(),
        Items = trace.Hops.Select(h => Item(
            "hop " + h.Ttl.ToString(CultureInfo.InvariantCulture),
            h.Ttl.ToString(CultureInfo.InvariantCulture),
            Field("Address", Join(h.Addresses)),
            Field("Name", h.HostName),
            Field("Average, ms", h.Statistics?.Average is { } average ? average.ToString("0.#", CultureInfo.InvariantCulture) : Join(h.Times.Where(t => t is not null)), compared: false),
            Field("Lost", h.Statistics?.Lost ?? h.Lost, compared: false))).ToList(),
    };

    public static ToolResult Onvif(string subject, IEnumerable<(OnvifDevice Device, OnvifDetails? Details)> devices) => new()
    {
        Tool = ResultTools.Onvif,
        Subject = subject,
        Items = devices.Select(d => Item(
            d.Device.Address.ToString(),
            d.Device.Address.ToString(),
            Field("Name", d.Device.Name),
            Field("Hardware", d.Device.Hardware),
            Field("Location", d.Device.Location),
            Field("Service address", d.Device.ServiceUrl),
            Field("Manufacturer", d.Details?.Manufacturer),
            Field("Model", d.Details?.Model),
            Field("Firmware", d.Details?.FirmwareVersion),
            Field("Serial number", d.Details?.SerialNumber))).ToList(),
    };

    public static ToolResult Upnp(string subject, IEnumerable<(SsdpDevice Device, UpnpDescription? Description)> devices) => new()
    {
        Tool = ResultTools.Upnp,
        Subject = subject,
        Items = devices.Select(d => Item(
            d.Device.Key,
            d.Device.Address.ToString(),
            Field("Server", d.Device.Server),
            Field("Description address", d.Device.Location),
            Field("Name", d.Description?.FriendlyName),
            Field("Manufacturer", d.Description?.Manufacturer),
            Field("Model", d.Description?.ModelName),
            Field("Model number", d.Description?.ModelNumber),
            Field("Serial number", d.Description?.SerialNumber))).ToList(),
    };

    public static ToolResult Rtsp(RtspTestResult test)
    {
        var url = RtspUrl.Redact(test.Url);
        var items = test.Steps.Select(s => Item(
            s.Stage.ToString(),
            s.Stage.ToString(),
            Field("Result", s.Outcome),
            Field("Time, ms", s.ElapsedMs, compared: false))).ToList();
        items.AddRange(test.Media.Select((m, i) => Item(
            "media " + i.ToString(CultureInfo.InvariantCulture),
            m.Kind,
            Field("Stream", m.Summary))));
        return new() { Tool = ResultTools.Rtsp, Subject = url, Items = items };
    }

    public static ToolResult SnmpSystem(string address, SnmpSystemInfo system)
    {
        ResultItem? One(string name, object? value, bool compared = true) =>
            value is null ? null : Item(name, name, Field("Value", value, compared));

        return new()
        {
            Tool = ResultTools.Snmp,
            Subject = address,
            Items = new[]
            {
                One("System name", system.Name),
                One("System description", system.Description),
                One("Location", system.Location),
                One("Contact", system.Contact),
                One("Object identifier", system.ObjectId),
                One("Interfaces", system.Interfaces),
                One("Uptime", system.UpTime, compared: false),
            }.Where(i => i is { Fields.Count: > 0 }).Select(i => i!).ToList(),
        };
    }

    /// <summary>Rows of the SNMP browser. Counters and times change by their nature.</summary>
    public static ToolResult SnmpValues(string address, string request, IEnumerable<(string Name, string Oid, string Type, string Value)> rows) => new()
    {
        Tool = ResultTools.Snmp,
        Subject = $"{address} {request}",
        Items = rows.Select(r => Item(
            r.Oid,
            r.Name,
            Field("Value", r.Value, compared: !(r.Type.Contains("Counter", StringComparison.OrdinalIgnoreCase) || r.Type.Contains("TimeTicks", StringComparison.OrdinalIgnoreCase))))).ToList(),
    };

    public static ToolResult Switch(SwitchSnapshot snapshot)
    {
        string Port(int? ifIndex) => snapshot.Interface(ifIndex) is { } found
            ? found.Name ?? found.Description ?? found.Index.ToString(CultureInfo.InvariantCulture)
            : ifIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        var items = new List<ResultItem>
        {
            Item("device", snapshot.DisplayName, Field("System description", snapshot.System.Description), Field("Location", snapshot.System.Location),
                Field("Serial number", Join(snapshot.Entities.Where(e => e.Class == 3 && !string.IsNullOrWhiteSpace(e.Serial)).Select(e => e.Serial))),
                Field("Software", Join(snapshot.Entities.Where(e => e.Class == 3 && !string.IsNullOrWhiteSpace(e.SoftwareRevision)).Select(e => e.SoftwareRevision)))),
        };
        var vlans = snapshot.PortVlans
            .GroupBy(p => snapshot.IfIndexOfBridgePort(p.BridgePort))
            .Where(g => g.Key is not null)
            .ToDictionary(g => g.Key!.Value, g => Join(g.Select(p => p.Vlan).Distinct().Order()));
        items.AddRange(snapshot.Interfaces.Select(i => Item(
            "interface " + (i.Name ?? i.Index.ToString(CultureInfo.InvariantCulture)),
            Port(i.Index),
            Field("Link", i.OperStatus switch { 1 => "up", 2 => "down", null => null, var other => other.ToString() }),
            Field("Speed, Mbit/s", i.SpeedBitsPerSecond is > 0 and var speed ? speed / 1_000_000 : null),
            Field("Description", i.Alias),
            Field("VLAN", vlans.GetValueOrDefault(i.Index)))));

        // Learned and managed entries; the switch's own addresses say nothing about what is connected.
        items.AddRange(snapshot.ForwardingTable
            .Where(e => e.Status is not (2 or FdbEntry.Self))
            .GroupBy(e => (e.Mac, e.Vlan))
            .Select(g => g.First())
            .Select(e => Item(
                $"address {e.Mac} {e.Vlan}",
                e.Mac.ToString(),
                Field("Port", Port(snapshot.IfIndexOfBridgePort(e.BridgePort, e.Vlan))),
                Field("VLAN", e.Vlan))));

        items.AddRange(PoeDiagnostics.Analyze(snapshot).Ports.Select(p => Item(
            $"poe {p.Group}.{p.Port}",
            p.PortName.Length > 0 ? "PoE " + p.PortName : $"PoE {p.Group}.{p.Port}",
            Field("State", p.State),
            Field("Class", p.Class),
            Field("Consumption, W", p.Consumption.Watts, compared: false))));

        items.AddRange(snapshot.LldpNeighbors.Select(n => Item(
            $"lldp {n.LocalIfIndex ?? n.LocalPort} {n.ChassisId} {n.PortId}",
            n.SystemName ?? n.ChassisId ?? "LLDP",
            Field("Local port", Port(n.LocalIfIndex)),
            Field("Remote port", n.PortId),
            Field("Address", Join(n.ManagementAddresses)),
            Field("VLAN", n.PortVlan))));
        items.AddRange(snapshot.CdpNeighbors.Select(n => Item(
            $"cdp {n.LocalIfIndex} {n.DeviceId} {n.PortId}",
            n.DeviceId ?? "CDP",
            Field("Local port", Port(n.LocalIfIndex)),
            Field("Remote port", n.PortId),
            Field("Address", n.Address),
            Field("Software", n.SoftwareVersion))));

        // The same key twice would hide one of them from the comparison.
        return new() { Tool = ResultTools.Switch, Subject = snapshot.Address, Taken = snapshot.CollectedAt, Items = [.. items.DistinctBy(i => i.Key)] };
    }

    public static ToolResult PortSearch(string wanted, IEnumerable<PortCandidate> candidates) => new()
    {
        Tool = ResultTools.PortSearch,
        Subject = wanted,
        Items = candidates.Select(c => Item(
            $"{c.Switch.Address} {c.PortName}",
            $"{c.Switch.DisplayName} {c.PortName}",
            Field("Switch", c.Switch.DisplayName),
            Field("Port", c.PortName),
            Field("VLAN", Join(c.Vlans)),
            Field("Confidence", c.Confidence),
            Field("Addresses on the port", c.AddressesOnPort, compared: false))).ToList(),
    };

    public static ToolResult Neighbours(string interfaceName, IEnumerable<NeighborFrame> heard) => new()
    {
        Tool = ResultTools.Neighbors,
        Subject = interfaceName,
        Items = heard.GroupBy(n => $"{n.Protocol} {n.ChassisId} {n.PortId}").Select(g => g.Last()).Select(n => Item(
            $"{n.Protocol} {n.ChassisId ?? n.SystemName}",
            n.SystemName ?? n.ChassisId ?? n.Protocol,
            Field("Protocol", n.Protocol),
            Field("Remote port", n.PortId),
            Field("VLAN", n.Vlan),
            Field("Voice VLAN", n.VoiceVlan),
            Field("Address", Join(n.Addresses)),
            Field("Platform", n.Platform))).DistinctBy(i => i.Key).ToList(),
    };

    public static ToolResult Wifi(string interfaceName, IEnumerable<WifiAccessPoint> accessPoints) => new()
    {
        Tool = ResultTools.Wifi,
        Subject = interfaceName,
        Items = accessPoints.Select(a => Item(
            $"{a.Bssid} {a.Band}",
            a.Ssid ?? a.Bssid.ToString(),
            Field("Access point", a.Bssid),
            Field("Channel", a.Channel),
            Field("Width, MHz", a.WidthMhz > 0 ? a.WidthMhz : null),
            Field("Security", a.Security),
            Field("Standard", a.Generation),
            Field("Signal, dBm", a.RssiDbm, compared: false))).DistinctBy(i => i.Key).ToList(),
    };

    public static ToolResult Dhcp(DhcpReport report) => new()
    {
        Tool = ResultTools.Dhcp,
        Subject = report.AdapterName,
        Items =
        [
            Item(
                "lease",
                report.AdapterName,
                Field("DHCP", report.DhcpEnabled ? "on" : "off"),
                Field("Address", report.Address is { } address ? $"{address.Address}/{address.PrefixLength}" : null),
                Field("Other addresses", Join(report.OtherAddresses.Select(a => $"{a.Address}/{a.PrefixLength}"))),
                Field("Server", report.Server),
                Field("Gateway", Join(report.Gateways)),
                Field("DNS", Join(report.DnsServers)),
                Field("Domain", report.DomainName),
                Field("Lease obtained", report.LeaseObtained?.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), compared: false),
                Field("Adapter MAC", report.Mac, compared: false)),
        ],
    };

    public static ToolResult Routes(string interfaceName, IEnumerable<(RouteRecord Route, string Interface)> routes) => new()
    {
        Tool = ResultTools.Routes,
        Subject = interfaceName,
        Items = routes.Where(r => !r.Route.Loopback).Select(r => Item(
            $"{r.Route.Destination} {r.Route.NextHop} {r.Interface}",
            r.Route.Destination.ToString(),
            Field("Gateway", r.Route.NextHop),
            Field("Interface", r.Interface),
            Field("Metric", r.Route.RouteMetric, compared: false))).DistinctBy(i => i.Key).ToList(),
    };

    public static ToolResult Monitor(IEnumerable<MonitorStats> stats) => new()
    {
        Tool = ResultTools.Monitor,
        Subject = "monitored devices",
        Items = stats.Where(s => s.Sent > 0).Select(s => Item(
            s.Target.Method == MonitorMethod.Tcp ? $"{s.Target.Address}:{s.Target.Port}" : s.Target.Address.ToString(),
            s.Target.Name.Length > 0 ? $"{s.Target.Name} ({s.Target.Address})" : s.Target.Address.ToString(),
            Field("State", s.State),
            Field("Checks", s.Sent, compared: false),
            Field("Answered", s.Received, compared: false),
            Field("Average, ms", s.Received > 0 ? (s.TotalMs / (double)s.Received).ToString("0.#", CultureInfo.InvariantCulture) : null, compared: false))).DistinctBy(i => i.Key).ToList(),
    };

    public static ToolResult Capture(string interfaceName, string file, long packets, long bytes) => new()
    {
        Tool = ResultTools.Capture,
        Subject = interfaceName,
        Items = [Item(Path.GetFileName(file), Path.GetFileName(file), Field("File", file), Field("Packets", packets), Field("Bytes", bytes))],
    };
}

using System.Globalization;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Topology;

namespace FieldNetworkAssistant.Reports;

/// <summary>The report sections built from switch tables.</summary>
internal static class InfrastructureReport
{
    public static IEnumerable<ReportBlock?> Switches(ReportData data)
    {
        string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

        if (data.Switches.Count > 0)
        {
            yield return new ReportTable(
                [L.T("Name"), L.T("IP address"), L.T("Tables read"), L.T("Interfaces"), L.T("MAC addresses"), L.T("Neighbours")],
                [3, 2.4, 2.8, 1.8, 2, 1.8],
                data.Switches.Select(s => (IReadOnlyList<string>)
                [
                    s.DisplayName, s.Address, ReportBuilder.Time(s.CollectedAt), Count(s.Interfaces.Count),
                    Count(s.ForwardingTable.Select(e => e.Mac).Distinct().Count()), Count(s.Neighbors().Count()),
                ]).ToList());
        }

        var placed = data.Devices.Where(d => d.SwitchPort is not null).OrderBy(d => d.SwitchPort!.SwitchName, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.IpAddress).ToList();
        if (placed.Count > 0)
        {
            yield return new ReportTable(
                [L.T("IP address"), "MAC", L.T("Description"), L.T("Switch"), L.T("Port"), "VLAN", L.T("Confidence"), L.T("Port known as of")],
                [2.3, 2.7, 3, 2.6, 2, 1.2, 2.4, 2.6],
                placed.Select(d => (IReadOnlyList<string>)
                [
                    d.IpAddress.ToString(), d.Mac?.ToString() ?? string.Empty, d.Description.Length > 0 ? d.Description : d.HostName ?? string.Empty,
                    d.SwitchPort!.SwitchName, d.SwitchPort.Port, string.Join(", ", d.SwitchPort.Vlans), Confidence(d.SwitchPort.Confidence),
                    ReportBuilder.Time(d.SwitchPort.Checked),
                ]).ToList(),
                L.T("Switch ports are concluded from the forwarding and neighbour tables read at the stated time."));
        }

        foreach (var snapshot in data.Switches)
        {
            var power = PoeDiagnostics.Analyze(snapshot);
            if (!power.IsAvailable)
            {
                continue;
            }

            var supplies = string.Join("; ", power.Supplies.Select(s => L.F("group {0}: budget {1}, consumption {2}", s.Group, s.Budget, s.Consumption)));
            yield return new ReportText($"PoE - {snapshot.DisplayName}: {supplies}");
            yield return new ReportTable(
                [L.T("Port"), L.T("State"), L.T("Class"), L.T("Allocated"), L.T("Consumption"), L.T("Findings")],
                [2.6, 2.4, 1, 2, 2, 8],
                power.Ports.Where(p => p.State is PoePortState.Delivering or PoePortState.Fault || p.Severity != PoeSeverity.Normal)
                    .Select(p => (IReadOnlyList<string>)
                    [
                        p.PortName, PoeDiagnostics.StateName(p.State), p.Class?.ToString(CultureInfo.InvariantCulture) ?? "-",
                        p.Allocated.ToString(), p.Consumption.ToString(),
                        string.Join(" ", p.Findings),
                    ]).ToList(),
                L.T("Ports delivering power and ports with faults or warnings. The interface of a PoE port is inferred."));
        }
    }

    public static ReportBlock? Topology(ReportData data)
    {
        if (data.Switches.Count == 0)
        {
            return null;
        }

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = data.Switches, Devices = data.Devices, UnknownAddresses = false });
        return graph.Edges.Count == 0 ? null : new ReportTable(
            [L.T("From"), L.T("From port"), L.T("To"), L.T("To port"), L.T("Relationship"), L.T("Source")],
            [3, 2, 3, 2, 2.6, 5],
            graph.Edges.Select(e => (IReadOnlyList<string>)
            [
                graph.Node(e.From)!.Label, e.FromPort ?? string.Empty, graph.Node(e.To)!.Label, e.ToPort ?? string.Empty,
                TopologyGraph.ClassName(e.Class), string.Join("; ", e.Sources),
            ]).OrderBy(r => r[0], StringComparer.OrdinalIgnoreCase).ThenBy(r => r[1], StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static string Confidence(PortConfidence confidence) => confidence switch
    {
        PortConfidence.Confirmed => L.T("confirmed by the device"),
        PortConfidence.High => L.T("high confidence"),
        PortConfidence.Medium => L.T("medium confidence"),
        _ => L.T("low confidence: leads further"),
    };
}

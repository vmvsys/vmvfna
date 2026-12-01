using System.Globalization;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Reports;

/// <summary>Turns collected data into the sections of a report, in the current interface language.</summary>
public sealed class ReportBuilder(FingerprintEngine fingerprint, Func<DeviceCategory, string> categoryName)
{
    public ReportDocument Build(ReportData data, ReportSections chosen)
    {
        data = data.Filter(chosen);
        var sections = new List<ReportSection>();
        void Add(ReportSections flag, string id, string title, IEnumerable<ReportBlock?> blocks)
        {
            var content = chosen.HasFlag(flag) ? blocks.Where(b => b is not null).Select(b => b!).ToList() : [];
            if (content.Count > 0)
            {
                sections.Add(new(id, title, content));
            }
        }

        Add(ReportSections.Site, "site", L.T("Site"), [Site(data)]);
        Add(ReportSections.Interface, "interface", L.T("Network interface"), [Interface(data.Interface)]);
        Add(ReportSections.Dhcp, "dhcp", "DHCP", [Dhcp(data.Dhcp)]);
        Add(ReportSections.Routes, "routes", L.T("Route table"), [Routes(data.Routes)]);
        Add(ReportSections.Traceroute, "traceroute", L.T("Traceroute"), Trace(data.Traceroute));
        Add(ReportSections.ScanSummary, "scan", L.T("Scan summary"), [Scan(data)]);
        Add(ReportSections.Devices, "devices", L.T("Devices"), [Devices(data.Devices, chosen)]);
        Add(ReportSections.Ports, "ports", L.T("Open ports"), [Ports(data.Devices)]);
        Add(ReportSections.Onvif, "onvif", "ONVIF", [Onvif(data.Devices)]);
        Add(ReportSections.Rtsp, "rtsp", "RTSP", Rtsp(data));
        Add(ReportSections.Snmp, "snmp", "SNMP", [Snmp(data.Devices)]);
        Add(ReportSections.Upnp, "upnp", "UPnP", [Upnp(data.Devices)]);
        Add(ReportSections.Wifi, "wifi", L.T("Wi-Fi networks"), Wifi(data.Wifi));
        Add(ReportSections.Fingerprint, "fingerprint", L.T("Device type guesses"), Fingerprints(data.Devices));
        Add(ReportSections.Infrastructure, "infrastructure", L.T("Infrastructure"), InfrastructureReport.Switches(data));
        Add(ReportSections.Topology, "topology", L.T("Topology"), [InfrastructureReport.Topology(data)]);
        Add(ReportSections.Monitoring, "monitoring", L.T("Availability"), [Monitoring(data)]);
        Add(ReportSections.Notes, "notes", L.T("Notes"), Notes(data));

        var header = new List<(string, string)>();
        if (data.SiteName.Length > 0)
        {
            header.Add((L.T("Site"), data.SiteName));
        }

        header.Add((L.T("Created"), Time(data.Generated)));
        header.Add((L.T("Program"), data.ProgramVersion));
        return Redacted(new ReportDocument(L.T("Network diagnostics report"), header, sections, L.T("Page"), L.T("of")));
    }

    private static ReportBlock? Site(ReportData data) => data.SiteName.Length == 0 ? null : new ReportFields(
        Fields((L.T("Name"), data.SiteName), (L.T("Description"), data.SiteDescription), (L.T("Created"), data.SiteCreated is { } c ? Time(c) : string.Empty)));

    private static ReportBlock? Interface(AdapterSnapshot? adapter) => adapter is null ? null : new ReportFields(Fields(
        (L.T("Name"), adapter.Name),
        (L.T("Adapter"), adapter.Description),
        (L.T("Type"), InterfaceClassifier.Describe(adapter.Category)),
        (L.T("State"), adapter.IsLinkUp ? L.T("Connected") : L.T("Not connected")),
        ("MAC", adapter.Mac?.ToString() ?? string.Empty),
        (L.T("IPv4 addresses"), string.Join(", ", adapter.Addresses.Select(a => $"{a.Address}/{a.PrefixLength}"))),
        (L.T("Subnets"), string.Join(", ", adapter.Addresses.Select(a => a.Subnet.ToString()).Distinct())),
        (L.T("Gateway"), string.Join(", ", adapter.Gateways)),
        ("DNS", string.Join(", ", adapter.DnsServers))));

    private static ReportBlock? Dhcp(DhcpReport? dhcp) => dhcp is null ? null : new ReportFields(Fields(
        (L.T("Interface"), dhcp.AdapterName),
        (L.T("DHCP status"), DhcpInspector.Describe(dhcp.Status)),
        (L.T("DHCP enabled"), YesNo(dhcp.DhcpEnabled)),
        (L.T("DHCP server"), dhcp.Server?.ToString() ?? string.Empty),
        (L.T("IPv4 address"), dhcp.Address?.Address.ToString() ?? string.Empty),
        (L.T("Subnet mask"), dhcp.Address?.Subnet.Mask.ToString() ?? string.Empty),
        (L.T("Gateway"), string.Join(", ", dhcp.Gateways)),
        ("DNS", string.Join(", ", dhcp.DnsServers)),
        (L.T("Lease obtained"), dhcp.LeaseObtained is { } o ? Time(o) : string.Empty),
        (L.T("Lease expires"), dhcp.LeaseUnlimited ? L.T("Never (unlimited lease)") : dhcp.LeaseExpires is { } x ? Time(x) : string.Empty),
        (L.T("Lease duration"), dhcp.LeaseUnlimited ? L.T("Unlimited") : dhcp.LeaseDuration is { } d ? Duration(d) : string.Empty),
        ("MAC", dhcp.Mac?.ToString() ?? string.Empty)));

    private static ReportBlock? Routes(IReadOnlyList<RouteView> routes) => routes.Count == 0 ? null : new ReportTable(
        [L.T("Destination"), L.T("Netmask"), L.T("Gateway"), L.T("Interface"), L.T("Interface IP"), L.T("Metric"), L.T("Type")],
        [3.2, 2.6, 2.4, 2.6, 2.4, 1.4, 2.6],
        routes.Select(r => (IReadOnlyList<string>)
        [
            r.Route.Destination.ToString(),
            r.Route.Destination.Mask.ToString(),
            r.Route.NextHop == Ipv4Address.Any ? L.T("On-link") : r.Route.NextHop.ToString(),
            r.InterfaceName,
            r.InterfaceAddress?.ToString() ?? string.Empty,
            r.EffectiveMetric.ToString(CultureInfo.InvariantCulture),
            RouteAnalysis.Describe(r.Kind) + (r.InterfaceConnected ? string.Empty : $" ({L.T("Not connected")})"),
        ]).ToList());

    private static IEnumerable<ReportBlock?> Wifi(IReadOnlyList<WifiHeard> heard)
    {
        if (heard.Count == 0)
        {
            yield break;
        }

        yield return new ReportTable(
            [L.T("Network (SSID)"), L.T("Access point"), L.T("Maker"), L.T("Signal, dBm"), L.T("Channel"), L.T("Width, MHz"), L.T("Standard"), L.T("Security"), L.T("Last heard")],
            [3.2, 3, 2.6, 1.4, 1.6, 1.4, 2.2, 2.6, 2],
            heard.OrderBy(h => h.AccessPoint.Band).ThenByDescending(h => h.AccessPoint.RssiDbm).Select(h =>
            {
                var a = h.AccessPoint;
                return (IReadOnlyList<string>)
                [
                    a.Ssid ?? L.T("(hidden network)"),
                    a.Bssid.ToString(),
                    h.Vendor is { } vendor ? L.T(vendor) : string.Empty,
                    a.RssiDbm.ToString(CultureInfo.InvariantCulture),
                    a.Channel is { } c ? $"{c} ({L.T(WirelessFormat.Band(a.FrequencyMhz) ?? string.Empty)})" : string.Empty,
                    a.WidthMhz.ToString(CultureInfo.InvariantCulture),
                    a.Generation,
                    L.T(a.Security) + (a.Details.Wps ? ", WPS" : string.Empty),
                    Time(h.LastHeard),
                ];
            }).ToList(),
            L.T("Networks heard by this computer at the place of the scan, with the signal of the last time each was heard."));

        var now = heard.Where(h => h.HeardInLastScan).Select(h => h.AccessPoint).ToList();
        var own = ChannelAnalysis.OwnNetwork(now, heard.FirstOrDefault(h => h.IsConnected && h.HeardInLastScan)?.AccessPoint.Bssid);
        var recommendations = new[] { WifiBand.Band2400, WifiBand.Band5, WifiBand.Band6 }
            .Where(band => now.Any(a => a.Band == band))
            .Select(band => (Band: band, Advice: ChannelAnalysis.Advise(band, now, own)))
            .Where(x => x.Advice is not null)
            .Select(x => (L.T(x.Band == WifiBand.Band2400 ? "2.4 GHz" : x.Band == WifiBand.Band5 ? "5 GHz" : "6 GHz"), L.F("channel {0}", x.Advice!.Best.Channel)))
            .ToArray();
        if (recommendations.Length > 0)
        {
            yield return new ReportText(L.T("Recommended channels, estimated from the neighbouring networks heard in the last scan (the connected network is not counted):"));
            yield return new ReportFields(Fields(recommendations));
        }
    }

    private static IEnumerable<ReportBlock?> Trace(TraceResult? trace)
    {
        if (trace is null)
        {
            yield break;
        }

        yield return new ReportFields(Fields(
            (L.T("Destination"), trace.Destination.Length > 0 && trace.Destination != trace.Request.Target.ToString() ? $"{trace.Destination} ({trace.Request.Target})" : trace.Request.Target.ToString()),
            (L.T("Source address"), trace.Request.Source?.ToString() ?? string.Empty),
            (L.T("Started"), Time(trace.Started)),
            (L.T("Result"), Describe(trace.Outcome))));
        if (trace.Hops.Any(h => h.Statistics is not null))
        {
            static string Ms(double? value) => value is { } ms ? Math.Round(ms).ToString(CultureInfo.InvariantCulture) : "*";
            yield return new ReportTable(
                [L.T("Hop"), L.T("Address"), L.T("Host name"), L.T("Probes"), L.T("Loss, %"), L.T("Min, ms"), L.T("Average, ms"), L.T("Max, ms"), L.T("Result")],
                [1, 3, 4, 1.4, 1.4, 1.4, 1.6, 1.4, 3],
                trace.Hops.Select(h =>
                {
                    var s = h.Statistics ?? PathStatistics.Empty;
                    return (IReadOnlyList<string>)
                    [
                        h.Ttl.ToString(CultureInfo.InvariantCulture),
                        string.Join(", ", h.Addresses),
                        h.HostName ?? string.Empty,
                        s.Sent.ToString(CultureInfo.InvariantCulture),
                        s.LossPercent.ToString("0.#", CultureInfo.InvariantCulture),
                        Ms(s.Minimum),
                        Ms(s.Average),
                        Ms(s.Maximum),
                        Describe(h.Status),
                    ];
                }).ToList(),
                L.T("Delays and losses over all samples of the trace. Routers answer probes with low priority, so loss at one hop alone does not mean traffic is lost there."));
            yield break;
        }

        yield return new ReportTable(
            [L.T("Hop"), L.T("Address"), L.T("Host name"), L.T("Response times, ms"), L.T("Result")],
            [1, 3.2, 5, 3, 3.5],
            trace.Hops.Select(h => (IReadOnlyList<string>)
            [
                h.Ttl.ToString(CultureInfo.InvariantCulture),
                string.Join(", ", h.Addresses),
                h.HostName ?? string.Empty,
                string.Join(" / ", h.Times.Select(t => t?.ToString(CultureInfo.InvariantCulture) ?? "*")),
                Describe(h.Status),
            ]).ToList());
    }

    public static string Describe(HopStatus status) => status switch
    {
        HopStatus.Intermediate => L.T("Router answered"),
        HopStatus.Destination => L.T("Destination reached"),
        HopStatus.Unreachable => L.T("Reported unreachable"),
        HopStatus.TimedOut => L.T("No answer (may be filtered)"),
        _ => L.T("Error"),
    };

    public static string Describe(TraceOutcome outcome) => outcome switch
    {
        TraceOutcome.Reached => L.T("The destination answered."),
        TraceOutcome.Unreachable => L.T("A router reported the destination as unreachable."),
        TraceOutcome.HopLimit => L.T("The hop limit was reached without an answer from the destination. This does not prove there is no route: devices may filter ICMP."),
        _ => L.T("The probes could not be sent."),
    };

    private static ReportBlock? Scan(ReportData data)
    {
        if (data.Scan is not { } scan)
        {
            return null;
        }

        return new ReportFields(Fields(
            (L.T("Subnet"), scan.Subnet.ToString()),
            (L.T("Interface"), scan.InterfaceName),
            (L.T("Source address"), scan.Source.ToString()),
            (L.T("Started"), Time(scan.Taken)),
            (L.T("Scan mode"), scan.Mode == ScanMode.Detailed ? L.T("Detailed") : L.T("Fast")),
            (L.T("Addresses checked"), scan.Addresses.ToString(CultureInfo.InvariantCulture)),
            (L.T("Devices detected"), scan.Hosts.Count.ToString(CultureInfo.InvariantCulture)),
            (L.T("Answered ping"), scan.Hosts.Count(h => h.State == HostState.Responded).ToString(CultureInfo.InvariantCulture)),
            (L.T("Seen only by ARP"), scan.Hosts.Count(h => h.State == HostState.ArpOnly).ToString(CultureInfo.InvariantCulture)),
            (L.T("Ports checked"), string.Join(", ", scan.ScannedPorts.Select(p => p.ToString(CultureInfo.InvariantCulture))
                .Concat((scan.ScannedUdpPorts ?? []).Select(p => p.ToString(CultureInfo.InvariantCulture) + "/udp"))))));
    }

    private ReportBlock? Devices(IReadOnlyList<DeviceRecord> devices, ReportSections chosen) => devices.Count == 0 ? null : new ReportTable(
        [L.T("IP address"), "MAC", L.T("Vendor"), L.T("Host name"), L.T("Category"), L.T("Type guess"), L.T("Description"), L.T("Availability"), L.T("Last seen")],
        [2.4, 2.7, 3.2, 2.8, 2.2, 2.6, 3, 2.2, 2.2],
        devices.OrderBy(d => d.IpAddress).Select(d => (IReadOnlyList<string>)
        [
            d.IpAddress.ToString() + (d.IsFavorite ? " *" : string.Empty),
            d.Mac?.ToString() ?? string.Empty,
            d.Vendor is null ? string.Empty : L.T(d.Vendor),
            d.HostName ?? string.Empty,
            d.Category == DeviceCategory.Unknown ? string.Empty : categoryName(d.Category),
            chosen.HasFlag(ReportSections.Fingerprint) && d.Fingerprint is { } f && f.TypeId != FingerprintEngine.Unknown ? $"{fingerprint.CategoryName(f.TypeId)} ({Percent(f.Confidence)})" : string.Empty,
            d.Description,
            d.Availability is { } a ? Describe(a.State) : string.Empty,
            d.LastSeen is { } seen ? Time(seen) : string.Empty,
        ]).ToList(),
        devices.Any(d => d.IsFavorite) ? L.T("* marks a favorite device.") : null);

    private static ReportBlock? Ports(IReadOnlyList<DeviceRecord> devices)
    {
        var rows = devices.OrderBy(d => d.IpAddress)
            .SelectMany(d => d.OpenPorts.Select(p => (Port: p, Protocol: PortProtocol.Tcp))
                .Concat(d.OpenUdpPorts.Select(p => (Port: p, Protocol: PortProtocol.Udp)))
                .Select(open =>
                {
                    var label = open.Port.ToString(CultureInfo.InvariantCulture) + (open.Protocol == PortProtocol.Udp ? "/udp" : string.Empty);
                    return (IReadOnlyList<string>)
                    [
                        d.IpAddress.ToString(),
                        label,
                        PortCatalog.UsualService(open.Port, open.Protocol) is { } service ? L.T(service) : string.Empty,
                        d.Banners.FirstOrDefault(b => b.StartsWith(label + ":", StringComparison.Ordinal)) is { } banner ? banner[(banner.IndexOf(':') + 1)..].Trim() : string.Empty,
                    ];
                }))
            .ToList();
        return rows.Count == 0 ? null : new ReportTable(
            [L.T("IP address"), L.T("Port"), L.T("Usual service"), L.T("Answer of the service")], [2.5, 1.2, 4, 9], rows,
            L.T("Ports found open in the most recent port scan of each device. The service name is the usual one for the port, not an identification."));
    }

    private static ReportBlock? Onvif(IReadOnlyList<DeviceRecord> devices)
    {
        var rows = devices.Where(d => d.Onvif is not null).OrderBy(d => d.IpAddress).Select(d =>
        {
            var o = d.Onvif!;
            return (IReadOnlyList<string>)
            [
                d.IpAddress.ToString(),
                o.Name ?? string.Empty,
                o.Manufacturer ?? string.Empty,
                o.Model ?? o.Hardware ?? string.Empty,
                o.FirmwareVersion ?? (o.DetailsRequireCredentials ? L.T("needs credentials") : string.Empty),
                o.DeviceServiceUrl ?? string.Empty,
                string.Join(", ", o.Types),
            ];
        }).ToList();
        return rows.Count == 0 ? null : new ReportTable(
            [L.T("IP address"), L.T("Name"), L.T("Manufacturer"), L.T("Model"), L.T("Firmware"), L.T("Service address"), L.T("Types")],
            [2.4, 2.6, 2.4, 2.6, 2.2, 4.4, 3], rows,
            L.T("Names and types are reported by the devices themselves."));
    }

    private static IEnumerable<ReportBlock?> Rtsp(ReportData data)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var test in data.RtspTests)
        {
            rows.Add(
            [
                test.Url,
                YesNo(test.TcpConnected),
                YesNo(test.EndpointDetected),
                YesNo(test.OptionsSucceeded),
                test.DescribeSucceeded ? L.T("Yes") : test.AuthenticationRequired && !test.CredentialsAccepted ? L.T("Authentication required") : L.T("No"),
                string.Join("; ", test.Media.Select(m => m.Summary)),
                Video(test.Reception, test.Steps.Any(s => s.Stage is RtspStage.MediaTcp or RtspStage.MediaUdp && s.Outcome != RtspOutcome.Skipped)),
                Time(test.Checked),
            ]);
        }

        // Earlier results remembered with the devices.
        foreach (var device in data.Devices.Where(d => d.Rtsp is not null && data.RtspTests.All(t => t.Url != d.Rtsp!.Url)).OrderBy(d => d.IpAddress))
        {
            var r = device.Rtsp!;
            rows.Add(
            [
                r.Url,
                L.T("Yes"),
                YesNo(r.EndpointDetected),
                YesNo(r.OptionsSucceeded),
                r.DescribeSucceeded ? L.T("Yes") : r.AuthenticationRequired ? L.T("Authentication required") : L.T("No"),
                string.Join("; ", r.Media),
                Video(r.Reception, r.Reception.Count > 0),
                Time(r.Checked),
            ]);
        }

        yield return rows.Count == 0 ? null : new ReportTable(
            [L.T("Address"), "TCP", "RTSP", "OPTIONS", "DESCRIBE", L.T("Stream description"), L.T("Video check"), L.T("Checked")],
            [4.4, 1.1, 1.1, 1.5, 2.2, 3.6, 3.6, 2.2], rows,
            L.T("A successful DESCRIBE shows that the stream is described. The video check counts packets; the picture is not decoded."));
    }

    private static string Video(IReadOnlyList<RtpReception> reception, bool asked) =>
        reception.Count > 0 ? string.Join("; ", reception.Select(r => $"{r.Transport}: {Reception(r)}"))
        : asked ? L.T("No video packets")
        : L.T("Not checked");

    /// <summary>The counts of a video check as one line.</summary>
    public static string Reception(RtpReception reception) =>
        reception.Packets == 0 ? L.T("No video packets")
        : (reception.Codec is { Length: > 0 } codec ? codec + ", " : string.Empty)
          + L.F("{0} packets in {1} s, {2} kbit/s, lost {3}, pictures about {4}",
              reception.Packets,
              reception.Seconds.ToString("0.#", CultureInfo.InvariantCulture),
              Math.Round(reception.KilobitsPerSecond),
              reception.Lost,
              reception.Frames);

    /// <summary>The sysServices bit field as the names of the layers.</summary>
    public static string SnmpLayers(int services)
    {
        var names = new[] { (1, L.T("physical")), (2, L.T("data link")), (4, L.T("network")), (8, L.T("transport")), (64, L.T("application")) };
        var served = string.Join(", ", names.Where(n => (services & n.Item1) != 0).Select(n => n.Item2));
        return served.Length == 0 ? services.ToString(CultureInfo.InvariantCulture) : $"{served} ({services.ToString(CultureInfo.InvariantCulture)})";
    }

    private static ReportBlock? Snmp(IReadOnlyList<DeviceRecord> devices)
    {
        var rows = devices.Where(d => d.Snmp is not null).OrderBy(d => d.IpAddress).Select(d =>
        {
            var s = d.Snmp!;
            return (IReadOnlyList<string>)
            [
                d.IpAddress.ToString(),
                s.Name ?? string.Empty,
                s.Description ?? string.Empty,
                s.Location ?? string.Empty,
                s.Contact ?? string.Empty,
                s.UpTimeSeconds is { } up ? Duration(TimeSpan.FromSeconds(up)) : string.Empty,
                s.Interfaces?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Time(s.Checked),
            ];
        }).ToList();
        return rows.Count == 0 ? null : new ReportTable(
            [L.T("IP address"), L.T("System name"), L.T("System description"), L.T("Location"), L.T("Contact"), L.T("Running time"), L.T("Interfaces"), L.T("Checked")],
            [2.3, 2.3, 5.4, 2.3, 2.2, 1.8, 2.2, 2.7], rows,
            L.T("Values are reported by the devices themselves. The community and passwords are never part of a report."));
    }

    private static ReportBlock? Upnp(IReadOnlyList<DeviceRecord> devices)
    {
        var rows = devices.Where(d => d.Upnp is not null).OrderBy(d => d.IpAddress).Select(d =>
        {
            var u = d.Upnp!;
            return (IReadOnlyList<string>)
            [
                d.IpAddress.ToString(),
                u.FriendlyName ?? string.Empty,
                u.Manufacturer ?? string.Empty,
                string.Join(" ", new[] { u.ModelName, u.ModelNumber }.Where(t => !string.IsNullOrEmpty(t))),
                string.Join(", ", u.DeviceTypes),
                u.Server ?? string.Empty,
                string.Join(" ", u.Locations),
            ];
        }).ToList();
        return rows.Count == 0 ? null : new ReportTable(
            [L.T("IP address"), L.T("Name"), L.T("Manufacturer"), L.T("Model"), L.T("Device types"), L.T("Server"), L.T("Description address")],
            [2.4, 2.8, 2.4, 2.6, 3, 3.2, 4], rows,
            L.T("Names and types are reported by the devices themselves."));
    }

    private IEnumerable<ReportBlock?> Fingerprints(IReadOnlyList<DeviceRecord> devices)
    {
        var rows = devices.Where(d => d.Fingerprint is { TypeId: not FingerprintEngine.Unknown })
            .OrderBy(d => d.IpAddress)
            .Select(d =>
            {
                var f = d.Fingerprint!;
                return (IReadOnlyList<string>)
                [
                    d.IpAddress.ToString(),
                    fingerprint.CategoryName(f.TypeId) + (f.CompetingTypeId is { } other ? $" ({L.F("also possible: {0}", fingerprint.CategoryName(other))})" : string.Empty),
                    Percent(f.Confidence),
                    string.Join("; ", f.Evidence.Where(e => e.Category == f.TypeId).Select(fingerprint.Reason)),
                    Time(f.Determined),
                ];
            })
            .ToList();
        yield return rows.Count == 0 ? null : new ReportTable(
            [L.T("IP address"), L.T("Probable type"), L.T("Confidence"), L.T("Based on"), L.T("Determined")],
            [2.4, 4, 1.8, 8, 2.2], rows,
            L.T("These are guesses from observable signs, not confirmed identifications."));
    }

    private static ReportBlock? Monitoring(ReportData data)
    {
        if (data.Monitoring.Count == 0)
        {
            return null;
        }

        return new ReportTable(
            [L.T("IP address"), L.T("Name"), L.T("Check"), L.T("State"), L.T("Average"), L.T("Loss"), L.T("Uptime"), L.T("Last OK")],
            [2.5, 3, 1.8, 2, 1.8, 2.8, 1.8, 2.4],
            data.Monitoring.Select(m => (IReadOnlyList<string>)
            [
                m.Target.Address.ToString(),
                m.Target.Name,
                m.Target.Method == MonitorMethod.Tcp ? $"TCP {m.Target.Port}" : "ICMP",
                m.State == MonitorState.Unavailable ? L.T("No interface") : m.State == MonitorState.Unknown ? string.Empty : L.T(m.State.ToString()),
                m.AverageMs is { } average ? L.F("{0:0.0} ms", average) : string.Empty,
                m.LossPercent is { } loss ? string.Create(CultureInfo.InvariantCulture, $"{loss:0.0} % ({m.Sent - m.Received}/{m.Sent})") : string.Empty,
                m.UptimePercent is { } uptime ? string.Create(CultureInfo.InvariantCulture, $"{uptime:0.0} %") : string.Empty,
                m.LastSuccess is { } ok ? Time(ok) : string.Empty,
            ]).ToList());
    }

    private static IEnumerable<ReportBlock?> Notes(ReportData data)
    {
        if (data.SiteNotes.Length > 0)
        {
            yield return new ReportText(data.SiteNotes);
        }

        var rows = data.Devices.Where(d => d.Notes.Length > 0).OrderBy(d => d.IpAddress)
            .Select(d => (IReadOnlyList<string>)[d.IpAddress.ToString(), d.Description, d.Notes])
            .ToList();
        yield return rows.Count == 0 ? null : new ReportTable([L.T("IP address"), L.T("Description"), L.T("Notes")], [2.5, 4, 11], rows);
    }

    private static string Describe(HostState state) => state switch
    {
        HostState.Responded => L.T("Answered ping"),
        HostState.ArpOnly => L.T("Seen only by ARP"),
        HostState.NoResponse => L.T("No answer"),
        _ => string.Empty,
    };

    private static List<(string, string)> Fields(params (string Label, string Value)[] items) =>
        items.Where(i => !string.IsNullOrEmpty(i.Value)).ToList();

    private static string YesNo(bool value) => value ? L.T("Yes") : L.T("No");

    private static string Percent(double value) => string.Create(CultureInfo.InvariantCulture, $"{value * 100:0} %");

    public static string Time(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static string Duration(TimeSpan span) =>
        span.TotalDays >= 1 ? L.F("{0} d {1} h", (int)span.TotalDays, span.Hours)
        : span.TotalHours >= 1 ? L.F("{0} h {1} min", (int)span.TotalHours, span.Minutes)
        : L.F("{0} min", (int)span.TotalMinutes);

    /// <summary>The last line of defence: secret values are removed from every text of the report.</summary>
    internal static ReportDocument Redacted(ReportDocument document)
    {
        static string Clean(string text) => RtspUrl.Redact(text);
        return document with
        {
            Header = document.Header.Select(h => (h.Label, Clean(h.Value))).ToList(),
            Sections = document.Sections.Select(s => s with
            {
                Blocks = s.Blocks.Select(block => (ReportBlock)(block switch
                {
                    ReportText t => t with { Text = Clean(t.Text) },
                    ReportFields f => new ReportFields(f.Items.Select(i => (i.Label, Clean(i.Value))).ToList()),
                    ReportTable table => table with { Rows = table.Rows.Select(r => (IReadOnlyList<string>)r.Select(Clean).ToList()).ToList() },
                    _ => block,
                })).ToList(),
            }).ToList(),
        };
    }
}

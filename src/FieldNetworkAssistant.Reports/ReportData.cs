using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Reports;

[Flags]
public enum ReportSections
{
    None = 0,
    Site = 1,
    Interface = 2,
    Dhcp = 4,
    Routes = 8,
    Traceroute = 16,
    ScanSummary = 32,
    Devices = 64,
    Ports = 128,
    Onvif = 256,
    Rtsp = 512,
    Fingerprint = 1024,
    Monitoring = 2048,

    /// <summary>Free text typed by the user. Not included unless chosen, because it may hold anything.</summary>
    Notes = 4096,

    Snmp = 8192,
    Upnp = 16384,
    Wifi = 32768,

    /// <summary>Switches, the ports of devices and power over Ethernet, from the tables read from switches.</summary>
    Infrastructure = 65536,
    Topology = 131072,

    Default = Site | Interface | Dhcp | Routes | Traceroute | ScanSummary | Devices | Ports | Onvif | Rtsp | Fingerprint | Monitoring | Snmp | Upnp | Wifi | Infrastructure | Topology,
}

/// <summary>A Wi-Fi network heard during this session.</summary>
public sealed record WifiHeard(WifiAccessPoint AccessPoint, DateTimeOffset LastHeard, bool HeardInLastScan, string? Vendor, bool IsConnected = false);

/// <summary>Everything a report can show. Collected by the application; credentials are never part of it.</summary>
public sealed record ReportData
{
    public DateTimeOffset Generated { get; init; } = DateTimeOffset.Now;

    public string ProgramVersion { get; init; } = Core.BuildInfo.Display;

    public string SiteName { get; init; } = string.Empty;

    public string SiteDescription { get; init; } = string.Empty;

    public DateTimeOffset? SiteCreated { get; init; }

    public string SiteNotes { get; init; } = string.Empty;

    public AdapterSnapshot? Interface { get; init; }

    public DhcpReport? Dhcp { get; init; }

    public IReadOnlyList<RouteView> Routes { get; init; } = [];

    public TraceResult? Traceroute { get; init; }

    /// <summary>The scan the report is about; null when the device list is reported as it is now.</summary>
    public ScanSnapshot? Scan { get; init; }

    public IReadOnlyList<DeviceRecord> Devices { get; init; } = [];

    public IReadOnlyList<RtspTestResult> RtspTests { get; init; } = [];

    public IReadOnlyList<MonitorStats> Monitoring { get; init; } = [];

    public IReadOnlyList<WifiHeard> Wifi { get; init; } = [];

    /// <summary>The tables read from the switches of the site. They contain no credentials.</summary>
    public IReadOnlyList<SwitchSnapshot> Switches { get; init; } = [];

    /// <summary>The report is limited to the chosen sections: data of the others is dropped, not merely hidden.</summary>
    public ReportData Filter(ReportSections sections)
    {
        bool Has(ReportSections s) => sections.HasFlag(s);
        var devices = Has(ReportSections.Devices) || Has(ReportSections.Ports) || Has(ReportSections.Onvif) || Has(ReportSections.Fingerprint) || Has(ReportSections.Notes)
                      || Has(ReportSections.Snmp) || Has(ReportSections.Upnp) || Has(ReportSections.Infrastructure) || Has(ReportSections.Topology)
            ? Devices
                .Select(d => d with
                {
                    OpenPorts = Has(ReportSections.Ports) || Has(ReportSections.Devices) ? d.OpenPorts : [],
                    OpenUdpPorts = Has(ReportSections.Ports) || Has(ReportSections.Devices) ? d.OpenUdpPorts : [],
                    Banners = Has(ReportSections.Ports) ? d.Banners : [],
                    Onvif = Has(ReportSections.Onvif) ? d.Onvif : null,
                    Rtsp = Has(ReportSections.Rtsp) ? d.Rtsp : null,
                    Snmp = Has(ReportSections.Snmp) ? d.Snmp : null,
                    Upnp = Has(ReportSections.Upnp) ? d.Upnp : null,
                    Fingerprint = Has(ReportSections.Fingerprint) ? d.Fingerprint : null,
                    Notes = Has(ReportSections.Notes) ? d.Notes : string.Empty,
                    SwitchPort = Has(ReportSections.Infrastructure) ? d.SwitchPort : null,
                })
                .ToList()
            : [];
        return this with
        {
            SiteName = Has(ReportSections.Site) ? SiteName : string.Empty,
            SiteDescription = Has(ReportSections.Site) ? SiteDescription : string.Empty,
            SiteCreated = Has(ReportSections.Site) ? SiteCreated : null,
            SiteNotes = Has(ReportSections.Notes) ? SiteNotes : string.Empty,
            Interface = Has(ReportSections.Interface) ? Interface : null,
            Dhcp = Has(ReportSections.Dhcp) ? Dhcp : null,
            Routes = Has(ReportSections.Routes) ? Routes : [],
            Traceroute = Has(ReportSections.Traceroute) ? Traceroute : null,
            Scan = Has(ReportSections.ScanSummary) ? Scan : null,
            Devices = devices,
            RtspTests = Has(ReportSections.Rtsp) ? RtspTests : [],
            Monitoring = Has(ReportSections.Monitoring) ? Monitoring : [],
            Wifi = Has(ReportSections.Wifi) ? Wifi : [],
            Switches = Has(ReportSections.Infrastructure) || Has(ReportSections.Topology) ? Switches : [],
        };
    }
}

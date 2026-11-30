using System.Text;
using System.Text.Json;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Changes the process-wide language, so it does not run next to other tests.</summary>
[Collection(nameof(LanguageCollection))]
public sealed class ReportTests : IDisposable
{
    private const string Secret = "Zx9-secret";

    public void Dispose() => L.Use(false);

    private static readonly FingerprintEngine Engine = new(FingerprintRuleSet.BuiltIn);

    private static ReportBuilder Builder => new(Engine, c => L.T(c.ToString()));

    /// <summary>A report with long values, Cyrillic text, hostile text and secrets in every free-text place.</summary>
    public static ReportData Sample(int devices = 60)
    {
        var adapter = FakeNetwork.WithDhcpLan().Eth;
        var list = Enumerable.Range(1, devices).Select(i =>
        {
            var record = new DeviceRecord
            {
                IpAddress = new Ipv4Address(A("192.168.1.0").Value + (uint)i),
                Mac = new MacAddress(0x4419B6000000UL + (ulong)i),
                Vendor = "Hangzhou Hikvision Digital Technology Co.,Ltd.",
                HostName = i == 1 ? "очень-длинное-имя-узла-без-пробелов-0123456789012345678901234567890123456789.объект.example" : $"cam-{i}",
                Description = i == 2 ? "=HYPERLINK(\"http://example.invalid\")" : $"Камера у въезда № {i} <b>&</b>",
                Notes = i == 3 ? $"вход: password={Secret}" : string.Empty,
                Category = DeviceCategory.Camera,
                IsFavorite = i % 7 == 0,
                OpenPorts = [80, 554],
                Banners = [$"554: RTSP/1.0 200 OK"],
                LastSeen = DateTimeOffset.Now,
                Availability = new AvailabilityFacts(HostState.Responded, 2, DateTimeOffset.Now),
                Onvif = new OnvifFacts { Name = "Камера", Types = ["NetworkVideoTransmitter"], XAddrs = [$"http://192.168.1.{i}:80/onvif/device_service/очень/длинный/путь/к/службе/устройства/без/пробелов/{new string('x', 60)}"], DetailsRequireCredentials = true },
                Rtsp = i == 4 ? new RtspFacts { Url = $"rtsp://admin:{Secret}@192.168.1.4/live?password={Secret}", EndpointDetected = true, Media = ["video: H264 90000 Hz"], Checked = DateTimeOffset.Now } : null,
            };
            record = record with
            {
                Snmp = i == 5 ? new SnmpFacts { Version = "2c", Name = "sw-склад", Description = "Lab switch", UpTimeSeconds = 90_000, Interfaces = 28, Checked = DateTimeOffset.Now } : null,
                Upnp = i == 6 ? new UpnpFacts { FriendlyName = "Lab Gateway", DeviceTypes = ["InternetGatewayDevice"], Locations = [$"http://192.168.1.6/desc.xml?token={Secret}"], Discovered = DateTimeOffset.Now } : null,
            };
            return record with { Fingerprint = Engine.Evaluate(record) };
        }).ToList();

        return new ReportData
        {
            Wifi = WifiBytes.Office()
                .Select((a, i) => new WifiHeard(i == 3 ? a with { Details = a.Details with { Ssid = "=2+2 <b>открытая</b>" } } : a, DateTimeOffset.Now, i != 4, "Hangzhou Hikvision Digital Technology Co.,Ltd."))
                .ToList(),
            SiteName = "Объект 2 — склад «Север»",
            SiteDescription = "Видеонаблюдение и СКУД",
            SiteCreated = DateTimeOffset.Now.AddDays(-3),
            SiteNotes = $"Щит ЩС-1. pwd={Secret}",
            Interface = adapter,
            Dhcp = DhcpInspector.Inspect(adapter, new DhcpLeaseDetails { Obtained = DateTimeOffset.Now.AddHours(-1), Expires = DateTimeOffset.Now.AddHours(23) }, DateTimeOffset.Now),
            Routes = RouteAnalysis.Build([new RouteRecord { Destination = S("0.0.0.0/0"), NextHop = A("192.168.1.1"), InterfaceIndex = 10 }], FakeNetwork.WithDhcpLan().Capture()),
            Traceroute = new TraceResult(
                new TraceRequest { Target = A("10.9.9.9"), Source = A("192.168.1.50") }, TraceOutcome.HopLimit,
                [new TraceHop { Ttl = 1, Status = HopStatus.Intermediate, Addresses = [A("192.168.1.1")], HostName = "router.lan", Times = [1, null, 2] }, new TraceHop { Ttl = 2, Status = HopStatus.TimedOut, Times = [null, null, null] }],
                DateTimeOffset.Now, TimeSpan.FromSeconds(2), "plc.example"),
            Scan = new ScanSnapshot { Taken = DateTimeOffset.Now, Subnet = S("192.168.1.0/24"), InterfaceName = "Ethernet", Source = A("192.168.1.50"), ScannedPorts = [80, 554], Addresses = 254 },
            Devices = list,
            RtspTests = [new RtspTestResult { Url = $"rtsp://192.168.1.5:554/user=admin_password={Secret}_channel=1", Target = A("192.168.1.5"), Port = 554, TcpConnected = true, EndpointDetected = true, AuthenticationRequired = true, Checked = DateTimeOffset.Now }],
            Monitoring = [new MonitorStats { Target = new MonitorTarget(A("192.168.1.1"), "Шлюз"), State = MonitorState.Online, Sent = 100, Received = 99, TotalMs = 150 }],
        };
    }

    [Fact]
    public void A_measured_trace_is_reported_with_its_figures()
    {
        L.Use(false);
        var data = Sample() with
        {
            Traceroute = new TraceResult(
                new TraceRequest { Target = A("10.9.9.9") }, TraceOutcome.Reached,
                [new TraceHop { Ttl = 1, Status = HopStatus.Destination, Addresses = [A("10.9.9.9")], Statistics = new PathStatistics(40, 2, 7, 6.4, 3, 90) }],
                DateTimeOffset.Now, TimeSpan.FromSeconds(100)),
        };

        var table = Assert.IsType<ReportTable>(Builder.Build(data, ReportSections.Traceroute).Sections.Single().Blocks[1]);

        Assert.Equal(["Hop", "Address", "Host name", "Probes", "Loss, %", "Min, ms", "Average, ms", "Max, ms", "Result"], table.Columns);
        Assert.Equal(["1", "10.9.9.9", "", "40", "5", "3", "6", "90", "Destination reached"], table.Rows[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_format_is_produced_in_both_languages_without_secrets(bool russian)
    {
        L.Use(russian);
        var data = Sample();
        var all = ReportSections.Default | ReportSections.Notes;
        var document = Builder.Build(data, all);

        Assert.Equal(16, document.Sections.Count);
        var pdf = PdfExport.Write(document);
        var html = HtmlExport.Write(document, russian ? "ru" : "en");
        var csv = CsvExport.Write(document, ';');
        var json = JsonExport.Write(data, all);

        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.True(pdf.Length > 20_000);
        foreach (var text in new[] { html, json, string.Join('\n', csv.Select(c => c.Content)) })
        {
            Assert.DoesNotContain(Secret, text);
        }

        Assert.Contains(russian ? "Таблица маршрутов" : "Route table", html);
        Assert.Contains("Объект 2", html);
        Assert.Contains("&lt;b&gt;&amp;&lt;/b&gt;", html);
        Assert.DoesNotContain("<b>", html);

        var parsed = JsonDocument.Parse(json).RootElement;
        Assert.Equal("vmvfna-report", parsed.GetProperty("format").GetString());
        Assert.Equal(60, parsed.GetProperty("data").GetProperty("Devices").GetArrayLength());

        var main = csv.Single(c => c.Suffix.Length == 0).Content;
        Assert.Contains("'=HYPERLINK", main);
        Assert.Equal(61, main.TrimEnd().Split("\r\n").Length);
        var bytes = CsvExport.Encode(main);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes.Take(3));
        Assert.Contains("Камера у въезда", Encoding.UTF8.GetString(bytes));

        if (Environment.GetEnvironmentVariable("FNA_SCREENSHOTS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            var name = russian ? "report-ru" : "report-en";
            File.WriteAllBytes(Path.Combine(folder, name + ".pdf"), pdf);
            File.WriteAllText(Path.Combine(folder, name + ".html"), html);
            File.WriteAllText(Path.Combine(folder, name + ".json"), json);
        }
    }

    [Fact]
    public void Only_the_chosen_sections_and_their_data_are_exported()
    {
        var data = Sample(3);
        var chosen = ReportSections.Devices;
        var document = Builder.Build(data, chosen);
        Assert.Equal("devices", Assert.Single(document.Sections).Id);
        var json = JsonExport.Write(data, chosen);
        Assert.DoesNotContain("Щит", json);
        Assert.DoesNotContain("onvif/device_service", json);
        Assert.DoesNotContain("router.lan", json);
        Assert.DoesNotContain("вход:", json);
        var single = Assert.Single(CsvExport.Write(document, ','));
        Assert.Empty(single.Suffix);
    }

    [Fact]
    public void An_empty_report_is_still_valid()
    {
        var document = Builder.Build(new ReportData(), ReportSections.Default);
        Assert.Empty(document.Sections);
        Assert.NotEmpty(PdfExport.Write(document));
        Assert.Empty(CsvExport.Write(document, ';'));
        JsonDocument.Parse(JsonExport.Write(new ReportData(), ReportSections.Default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_scan_comparison_is_exported_in_every_format(bool russian)
    {
        L.Use(russian);
        var host = new SnapshotHost { Address = Ipv4Address.Parse("10.0.0.5"), HostName = "=cmd", SwitchName = "sw", SwitchPort = "Gi1/0/1" };
        var older = new ScanSnapshot { Taken = DateTimeOffset.Now.AddDays(-1), Subnet = Ipv4Subnet.Parse("10.0.0.0/24"), InterfaceName = "Ethernet", Hosts = [host] };
        var newer = older with { Id = Guid.NewGuid(), Taken = DateTimeOffset.Now, Hosts = [host with { SwitchPort = "Gi1/0/2" }, host with { Address = Ipv4Address.Parse("10.0.0.9"), HostName = null }] };
        var comparison = ScanComparer.Compare(older, newer);

        var document = ComparisonExport.Document(comparison, "Объект А", id => id);

        Assert.Equal(["summary", "devices"], document.Sections.Select(s => s.Id));
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(PdfExport.Write(document), 0, 5));
        var main = CsvExport.Write(document, ';').Single(f => f.Suffix.Length == 0).Content;
        Assert.Contains("'=cmd", main);
        Assert.Contains("sw · Gi1/0/2", main);
        using var json = JsonDocument.Parse(ComparisonExport.Json(comparison, "Объект А"));
        Assert.Equal("vmvfna-comparison", json.RootElement.GetProperty("format").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("summary").GetProperty("Added").GetInt32());
        Assert.Equal(1, json.RootElement.GetProperty("summary").GetProperty("Modified").GetInt32());
        Assert.Equal("Объект А", json.RootElement.GetProperty("site").GetString());
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("-cmd|x", "'-cmd|x")]
    [InlineData("-56", "-56")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("plain", "plain")]
    public void CSV_fields_are_quoted_and_cannot_become_formulas(string value, string expected) =>
        Assert.Equal(expected, CsvExport.Field(value, ';'));
}

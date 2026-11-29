using System.Diagnostics;
using System.Net;
using System.Text;
using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Ssdp;

namespace FieldNetworkAssistant.Core.Tests;

public class RtpCounterTests
{
    private static RtpCounter Count(params int[] sequences)
    {
        var counter = new RtpCounter();
        foreach (var sequence in sequences)
        {
            Assert.True(counter.Add(Samples.Rtp(sequence)));
        }

        return counter;
    }

    [Fact]
    public void Counts_packets_losses_and_pictures()
    {
        var counter = new RtpCounter();
        counter.Add(Samples.Rtp(1));
        counter.Add(Samples.Rtp(2, marker: true));
        counter.Add(Samples.Rtp(5, marker: true));

        Assert.Equal((3L, 2L, 2L, 336L), (counter.Packets, counter.Lost, counter.Frames, counter.Bytes));
        Assert.Equal(96, counter.PayloadType);
    }

    [Fact]
    public void Sequence_numbers_wrap_and_late_packets_are_not_losses()
    {
        Assert.Equal(0, Count(65533, 65534, 65535, 0, 1, 2).Lost);
        Assert.Equal(0, Count(10, 12, 11, 13).Lost);
        Assert.Equal(1, Count(65534, 0).Lost);
    }

    [Fact]
    public void A_restarted_stream_is_not_counted_as_loss()
    {
        var counter = Count(100, 101);
        counter.Add(Samples.Rtp(40000, source: 7));
        counter.Add(Samples.Rtp(40002, source: 7));

        Assert.Equal(1, counter.Lost);
    }

    [Fact]
    public void Other_data_is_not_counted()
    {
        var counter = new RtpCounter();

        Assert.False(counter.Add([0x80, 96, 0, 1]));
        Assert.False(counter.Add(new byte[40]));
        Assert.False(counter.Add([0x80, 200, 0, 6, 0, 0, 0, 1, 0, 0, 0, 0]));
        Assert.Equal(0, counter.Packets);
        Assert.Equal(0, counter.Expected);
    }
}

public class VideoArrivalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RtspTestRequest Request(int port, RtspTransports transports = RtspTransports.Tcp, double seconds = 1, DeviceCredential? credential = null)
    {
        Assert.True(RtspUrl.TryParse($"rtsp://127.0.0.1:{port}/stream1", out var url, out var error), error);
        return new RtspTestRequest
        {
            Url = url,
            Target = Ipv4Address.Parse("127.0.0.1"),
            Source = Ipv4Address.Parse("127.0.0.1"),
            Transports = transports,
            MediaDuration = TimeSpan.FromSeconds(seconds),
            Credential = credential,
            Timeout = TimeSpan.FromSeconds(2),
        };
    }

    private static List<string> Methods(FakeStreamingCamera camera) => camera.Server.Requests.Select(r => r.Line.Split(' ')[0]).ToList();

    [Theory]
    [InlineData(RtspTransports.Tcp)]
    [InlineData(RtspTransports.None)]
    public async Task Counts_video_arriving_inside_the_connection(RtspTransports chosen)
    {
        await using var camera = new FakeStreamingCamera();
        var clock = Stopwatch.StartNew();

        var result = await new RtspTester().RunAsync(Request(camera.Port, chosen), cancellationToken: Ct);

        Assert.Equal([RtspStage.Tcp, RtspStage.Options, RtspStage.Describe, RtspStage.Description, RtspStage.MediaTcp], result.Steps.Select(s => s.Stage));
        Assert.Equal(RtspOutcome.Ok, result.Steps.Last().Outcome);
        var reception = Assert.Single(result.Reception);
        Assert.Equal(("TCP", 28L, 2L, "H265"), (reception.Transport, reception.Packets, reception.Lost, reception.Codec));
        Assert.Equal(28 * 112, reception.Bytes);
        Assert.True(reception.Frames > 5);
        Assert.NotNull(reception.FirstPacketMs);
        Assert.InRange(reception.Seconds, 0.9, 3);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 6);
        Assert.Equal(["OPTIONS", "DESCRIBE", "SETUP", "PLAY", "TEARDOWN"], Methods(camera));
        var play = camera.Server.Requests.Single(r => r.Line.StartsWith("PLAY ", StringComparison.Ordinal));
        Assert.Equal("abc123", play.Headers["Session"]);
        Assert.Equal($"PLAY rtsp://127.0.0.1:{camera.Port}/stream1 RTSP/1.0", play.Line);
    }

    [Fact]
    public async Task Counts_video_arriving_over_UDP_and_opens_the_way_to_the_device_only()
    {
        await using var camera = new FakeStreamingCamera();

        var result = await new RtspTester().RunAsync(Request(camera.Port, RtspTransports.Udp), cancellationToken: Ct);

        var reception = Assert.Single(result.Reception);
        Assert.Equal(("UDP", 28L, 2L), (reception.Transport, reception.Packets, reception.Lost));
        Assert.True(camera.Openings >= 1);
        Assert.Equal("TEARDOWN", Methods(camera).Last());
    }

    [Fact]
    public async Task Both_transports_are_checked_one_after_the_other()
    {
        await using var camera = new FakeStreamingCamera();

        var result = await new RtspTester().RunAsync(Request(camera.Port, RtspTransports.Both), cancellationToken: Ct);

        Assert.Equal(["TCP", "UDP"], result.Reception.Select(r => r.Transport));
        Assert.All(result.Reception, r => Assert.Equal(28, r.Packets));
        Assert.Equal(["OPTIONS", "DESCRIBE", "SETUP", "PLAY", "TEARDOWN", "SETUP", "PLAY", "TEARDOWN"], Methods(camera));
    }

    [Theory]
    [InlineData(RtspTransports.Tcp)]
    [InlineData(RtspTransports.Udp)]
    public async Task Silence_is_reported_and_the_session_is_ended(RtspTransports transport)
    {
        await using var camera = new FakeStreamingCamera { Sequences = [] };

        var result = await new RtspTester().RunAsync(Request(camera.Port, transport), cancellationToken: Ct);

        var step = result.Steps.Last();
        Assert.Equal((RtspOutcome.Failed, RtspReason.NoMedia), (step.Outcome, step.Reason));
        Assert.Equal(0, Assert.Single(result.Reception).Packets);
        Assert.True(result.StreamInfoAvailable);
        Assert.Equal("TEARDOWN", Methods(camera).Last());
    }

    [Fact]
    public async Task A_refused_PLAY_is_reported_and_the_session_is_ended()
    {
        await using var camera = new FakeStreamingCamera((line, _) => line.StartsWith("PLAY ", StringComparison.Ordinal) ? FakeRtspServer.Reply(453, "Not Enough Bandwidth") : null) { Sequences = [] };

        var result = await new RtspTester().RunAsync(Request(camera.Port), cancellationToken: Ct);

        Assert.Equal((RtspStage.MediaTcp, 453), (result.Steps.Last().Stage, result.Steps.Last().StatusCode));
        Assert.Empty(result.Reception);
        Assert.Equal("TEARDOWN", Methods(camera).Last());
    }

    [Theory]
    [InlineData("461 Unsupported Transport", RtspReason.TransportRefused)]
    [InlineData("200 OK", RtspReason.NoSession)]
    public async Task Without_a_session_nothing_is_played(string status, RtspReason expected)
    {
        await using var camera = new FakeStreamingCamera((line, _) => line.StartsWith("SETUP ", StringComparison.Ordinal) ? $"RTSP/1.0 {status}\r\n\r\n" : null);

        var result = await new RtspTester().RunAsync(Request(camera.Port), cancellationToken: Ct);

        Assert.Equal(expected, result.Steps.Last().Reason);
        Assert.DoesNotContain("PLAY", Methods(camera));
    }

    [Fact]
    public async Task Cancelling_during_reception_still_ends_the_session()
    {
        await using var camera = new FakeStreamingCamera();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RtspTester().RunAsync(Request(camera.Port, seconds: 25), cancellationToken: stop.Token));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8));
        await WaitForAsync(() => Methods(camera).Contains("TEARDOWN"));
    }

    [Fact]
    public async Task Signs_every_request_of_the_session_and_keeps_the_password_out()
    {
        const string Password = "camera-secret";
        await using var camera = new FakeStreamingCamera((_, headers) =>
            headers.ContainsKey("Authorization") ? null : FakeRtspServer.Reply(401, "Unauthorized", headers: ["WWW-Authenticate: Digest realm=\"cam\", nonce=\"n1\""]));

        var result = await new RtspTester().RunAsync(Request(camera.Port, credential: new DeviceCredential("admin", Password)), cancellationToken: Ct);

        Assert.Equal(28, Assert.Single(result.Reception).Packets);
        var signed = camera.Server.Requests.Where(r => r.Headers.ContainsKey("Authorization")).Select(r => r.Line.Split(' ')[0]).ToList();
        Assert.Contains("PLAY", signed);
        Assert.Contains("TEARDOWN", signed);
        Assert.All(camera.Server.Requests, r => Assert.DoesNotContain(Password, string.Join(' ', r.Headers.Values)));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(condition());
    }
}

public class SsdpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Ipv4Address Loopback = Ipv4Address.Parse("127.0.0.1");

    private static SsdpOptions Options(IPEndPoint destination) => new()
    {
        Source = Loopback,
        Destination = destination,
        Duration = TimeSpan.FromMilliseconds(900),
        RepeatDelay = TimeSpan.FromMilliseconds(200),
    };

    private static SsdpAnswer? Parse(string text) => SsdpDiscovery.Parse(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void The_search_names_the_group_and_asks_for_everything()
    {
        var multicast = Encoding.ASCII.GetString(SsdpDiscovery.BuildSearch(new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900)));
        var direct = Encoding.ASCII.GetString(SsdpDiscovery.BuildSearch(new IPEndPoint(IPAddress.Parse("192.168.1.1"), 1900)));

        Assert.StartsWith("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n", multicast);
        Assert.Contains("\r\nST: ssdp:all\r\n", multicast);
        Assert.EndsWith("\r\n\r\n", multicast);
        Assert.DoesNotContain("MX:", direct);
    }

    [Fact]
    public void Reads_search_answers_and_nothing_else()
    {
        var answer = Parse(Samples.SsdpAnswer())!;

        Assert.Equal("http://127.0.0.1:8080/desc.xml", answer.Location);
        Assert.Equal("Linux/3.4 UPnP/1.0 TestRouter/2.1", answer.Server);
        Assert.Null(Parse("NOTIFY * HTTP/1.1\r\nNTS: ssdp:alive\r\nUSN: uuid:1\r\n\r\n"));
        Assert.Null(Parse("HTTP/1.1 404 Not Found\r\nST: x\r\n\r\n"));
        Assert.Null(Parse("HTTP/1.1 200 OK\r\nSERVER: x\r\n\r\n"));
        Assert.Null(Parse("garbage"));
        Assert.Null(SsdpDiscovery.Parse([]));
        Assert.Null(SsdpDiscovery.Parse(new byte[9000]));
        Assert.Null(Parse(Samples.SsdpAnswer(location: "file:///etc/passwd"))!.Location);
        Assert.Null(Parse(Samples.SsdpAnswer(location: "http://user:pw@127.0.0.1/"))!.Location);
    }

    [Fact]
    public async Task Collects_one_entry_per_description_and_merges_the_answers()
    {
        await using var device = new FakeSsdpResponder(_ =>
        [
            Samples.SsdpAnswer(st: "upnp:rootdevice"),
            Samples.SsdpAnswer(),
            Samples.SsdpAnswer(st: "urn:schemas-upnp-org:device:WANDevice:1"),
            Samples.SsdpAnswer("http://127.0.0.1:9000/printer.xml", "urn:schemas-upnp-org:device:Printer:1"),
            "nonsense",
        ]);

        var summary = await new SsdpDiscovery().SearchAsync(Options(device.EndPoint), cancellationToken: Ct);

        Assert.Equal(2, summary.Devices.Count);
        var gateway = summary.Devices.Single(d => d.Location!.EndsWith("desc.xml", StringComparison.Ordinal));
        Assert.Equal(["InternetGatewayDevice", "WANDevice"], gateway.DeviceTypes.Order());
        Assert.Equal(3, gateway.SearchTargets.Count);
        Assert.Equal(gateway.Location, gateway.DescriptionUrl);
        Assert.True(summary.Ignored >= 1);
        Assert.Equal(2, device.Searches.Count);
    }

    [Fact]
    public void A_description_on_another_host_is_not_offered_for_reading() =>
        Assert.Null(new SsdpDevice { Address = Loopback, Location = "http://192.0.2.9/desc.xml" }.DescriptionUrl);

    [Fact]
    public async Task Stopping_returns_what_was_found()
    {
        await using var device = new FakeSsdpResponder(_ => [Samples.SsdpAnswer()]);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var summary = await new SsdpDiscovery().SearchAsync(Options(device.EndPoint) with { Duration = TimeSpan.FromSeconds(30) }, cancellationToken: stop.Token);

        Assert.True(summary.Cancelled);
        Assert.Single(summary.Devices);
        Assert.True(summary.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Reads_the_root_device_of_a_description()
    {
        await using var web = new FakeHttpServer((_, _, _) => (200, "Content-Type: text/xml\r\n", Samples.UpnpDescription));

        var description = await new UpnpDescriptionClient().GetAsync(Loopback, $"http://127.0.0.1:{web.Port}/desc.xml", Loopback, cancellationToken: Ct);

        Assert.Null(description.Error);
        Assert.Equal(("Lab Gateway", "Example Networks", "GW-100", "rev B", "SN-42"), (description.FriendlyName, description.Manufacturer, description.ModelName, description.ModelNumber, description.SerialNumber));
        Assert.Equal("urn:schemas-upnp-org:device:InternetGatewayDevice:1", description.DeviceType);
        Assert.False(Assert.Single(web.Requests).Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Another_host_redirects_and_hostile_documents_are_refused()
    {
        var client = new UpnpDescriptionClient();
        await using var other = new FakeHttpServer((_, _, _) => (200, string.Empty, Samples.UpnpDescription));
        await using var redirecting = new FakeHttpServer((_, _, _) => (302, $"Location: http://127.0.0.1:{other.Port}/\r\n", string.Empty));
        await using var huge = new FakeHttpServer((_, _, _) => (200, string.Empty, new string('a', 400_000)));

        Assert.NotNull((await client.GetAsync(Ipv4Address.Parse("192.0.2.9"), $"http://127.0.0.1:{other.Port}/", Loopback, cancellationToken: Ct)).Error);
        Assert.NotNull((await client.GetAsync(Loopback, $"http://127.0.0.1:{redirecting.Port}/", Loopback, cancellationToken: Ct)).Error);
        Assert.NotNull((await client.GetAsync(Loopback, $"http://127.0.0.1:{huge.Port}/", Loopback, cancellationToken: Ct)).Error);
        Assert.Empty(other.Requests);
        Assert.NotNull(UpnpDescriptionClient.Parse("<!DOCTYPE root [<!ENTITY a \"b\">]><root><device><friendlyName>&a;</friendlyName></device></root>"u8.ToArray()).Error);
        Assert.NotNull(UpnpDescriptionClient.Parse("<html><device/></html>"u8.ToArray()).Error);
    }
}

public class DiscoveryFactsTests
{
    private static readonly FingerprintEngine Engine = new(FingerprintRuleSet.BuiltIn);

    private static DeviceRecord Device() => new() { IpAddress = Ipv4Address.Parse("192.168.1.2") };

    [Theory]
    [InlineData("Cisco IOS Software, Catalyst L3 Switch Software", "switch")]
    [InlineData("RouterOS RB4011", "router")]
    [InlineData("HP ETHERNET MULTI-ENVIRONMENT, LaserJet 400", "printer")]
    public void The_SNMP_description_supports_a_type_guess(string description, string expected)
    {
        var guess = Engine.Evaluate(Device() with { Snmp = new SnmpFacts { Description = description } });

        Assert.Equal(expected, guess.TypeId);
        Assert.NotEmpty(guess.Evidence);
    }

    [Theory]
    [InlineData("InternetGatewayDevice", "router")]
    [InlineData("Printer", "printer")]
    [InlineData("DigitalSecurityCamera", "camera")]
    public void The_UPnP_device_type_supports_a_type_guess(string type, string expected) =>
        Assert.Equal(expected, Engine.Evaluate(Device() with { Upnp = new UpnpFacts { DeviceTypes = [type] } }).TypeId);

    [Fact]
    public void A_media_server_or_a_switchboard_tells_nothing() =>
        Assert.Equal(FingerprintEngine.Unknown, Engine.Evaluate(Device() with
        {
            Upnp = new UpnpFacts { DeviceTypes = ["MediaServer"] },
            Snmp = new SnmpFacts { Description = "Switchboard controller" },
        }).TypeId);

    [Fact]
    public void New_facts_survive_the_device_file_and_the_search_finds_them()
    {
        using var folder = new TempDirectory();
        var inventory = new DeviceInventory(folder.File("devices.json"));
        inventory.Enrich(Ipv4Address.Parse("192.168.1.2"), null, r => r with
        {
            Snmp = new SnmpFacts { Version = "3", Name = "core-sw", Description = "Switch" },
            Upnp = new UpnpFacts { FriendlyName = "Hall panel", DeviceTypes = ["Basic"] },
            Rtsp = new RtspFacts { Url = "rtsp://192.168.1.2/", Reception = [new RtpReception { Transport = "UDP", Packets = 5, Bytes = 500, Seconds = 2 }] },
        });
        Assert.Null(inventory.Save());

        var loaded = Assert.Single(new DeviceInventory(folder.File("devices.json")).Records);

        Assert.Equal("core-sw", loaded.Snmp!.Name);
        Assert.Equal("Hall panel", loaded.Upnp!.FriendlyName);
        Assert.Equal(2, Assert.Single(loaded.Rtsp!.Reception).KilobitsPerSecond);
        Assert.Single(DeviceInventory.Filter([loaded], "core-sw hall"));
    }
}

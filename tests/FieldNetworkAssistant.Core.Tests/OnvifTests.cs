using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;
using FieldNetworkAssistant.Core.Security;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class WsDiscoveryTests
{
    private static IReadOnlyList<ProbeMatch> Parse(string xml) => WsDiscovery.ParseProbeMatches(Encoding.UTF8.GetBytes(xml));

    [Fact]
    public void The_probe_is_a_WS_Discovery_probe_for_ONVIF_types()
    {
        var probe = XDocument.Parse(WsDiscovery.BuildProbe("uuid:abc", WsDiscovery.OnvifTypes[0]));
        XNamespace d = "http://schemas.xmlsoap.org/ws/2005/04/discovery";
        XNamespace a = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
        Assert.Equal("uuid:abc", probe.Descendants(a + "MessageID").Single().Value);
        Assert.EndsWith("/discovery/Probe", probe.Descendants(a + "Action").Single().Value);
        var types = probe.Descendants(d + "Types").Single();
        Assert.Equal("dn:NetworkVideoTransmitter", types.Value);
        Assert.Equal("http://www.onvif.org/ver10/network/wsdl", types.GetNamespaceOfPrefix("dn")!.NamespaceName);
    }

    [Fact]
    public void Reads_a_probe_match()
    {
        var match = Assert.Single(Parse(Samples.ProbeMatch("uuid:abc")));
        Assert.Equal("uuid:abc", match.RelatesTo);
        Assert.Equal("urn:uuid:11111111-2222-3333-4444-555555555555", match.EndpointReference);
        Assert.Equal(["NetworkVideoTransmitter", "Device"], match.Types);
        Assert.Equal(["http://127.0.0.1:8899/onvif/device_service"], match.XAddrs);
        Assert.Equal("Gate camera", WsDiscovery.ScopeValue(match.Scopes, "name"));
        Assert.Equal("IPC-1", WsDiscovery.ScopeValue(match.Scopes, "hardware"));
        Assert.Null(WsDiscovery.ScopeValue(match.Scopes, "location"));
    }

    [Fact]
    public void Only_web_addresses_are_accepted_as_service_addresses()
    {
        var match = Assert.Single(Parse(Samples.ProbeMatch("x", xaddrs: "file:///c:/secret ftp://1.2.3.4/ https://127.0.0.1/onvif/device_service junk")));
        Assert.Equal(["https://127.0.0.1/onvif/device_service"], match.XAddrs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml at all")]
    [InlineData("<a><b></a>")]
    [InlineData("<Envelope><Body/></Envelope>")]
    [InlineData("<!DOCTYPE x [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;\">]><Envelope><Body><ProbeMatches><ProbeMatch><XAddrs>&b;</XAddrs></ProbeMatch></ProbeMatches></Body></Envelope>")]
    [InlineData("<!DOCTYPE x SYSTEM \"http://192.0.2.1/x.dtd\"><Envelope/>")]
    public void Broken_or_hostile_messages_are_ignored(string text) => Assert.Empty(Parse(text));

    [Fact]
    public void An_oversized_datagram_is_ignored() =>
        Assert.Empty(WsDiscovery.ParseProbeMatches(new byte[WsDiscovery.MaxMessageBytes + 1]));

    [Fact]
    public void A_service_address_is_trusted_only_on_the_device_that_answered()
    {
        Assert.True(OnvifClient.IsOnDevice("http://192.168.1.64/onvif/device_service", A("192.168.1.64")));
        Assert.True(OnvifClient.IsOnDevice("https://192.168.1.64:8443/x", A("192.168.1.64")));
        Assert.False(OnvifClient.IsOnDevice("http://192.168.1.65/onvif", A("192.168.1.64")));
        Assert.False(OnvifClient.IsOnDevice("http://camera.local/onvif", A("192.168.1.64")));
        Assert.False(OnvifClient.IsOnDevice("http://user:pw@192.168.1.64/onvif", A("192.168.1.64")));
        Assert.False(OnvifClient.IsOnDevice("ftp://192.168.1.64/", A("192.168.1.64")));
    }
}

public class OnvifDiscoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DiscoveryOptions Options(IPEndPoint to, int milliseconds = 700) => new()
    {
        Source = A("127.0.0.1"),
        Destination = to,
        Duration = TimeSpan.FromMilliseconds(milliseconds),
        RepeatDelay = TimeSpan.FromMilliseconds(150),
    };

    [Fact]
    public async Task Collects_several_devices_and_merges_repeated_answers()
    {
        await using var responder = new FakeDiscoveryResponder((_, id) =>
        [
            Samples.ProbeMatch(id),
            Samples.ProbeMatch(id),
            Samples.ProbeMatch(id, endpoint: "urn:uuid:SECOND", xaddrs: "http://127.0.0.1:81/onvif", name: "NVR"),
            Samples.ProbeMatch(id, endpoint: "urn:uuid:second", xaddrs: "http://10.0.0.1/onvif", name: "NVR"),
        ]);
        var reported = new List<OnvifDevice>();

        var summary = await new OnvifDiscovery().DiscoverAsync(Options(responder.EndPoint), reported.Add, Ct);

        Assert.Equal(2, summary.Devices.Count);
        var second = summary.Devices.Single(d => d.Name == "NVR");
        Assert.Equal(["http://127.0.0.1:81/onvif", "http://10.0.0.1/onvif"], second.XAddrs);
        Assert.Equal("http://127.0.0.1:81/onvif", second.ServiceUrl);
        Assert.Equal(A("127.0.0.1"), second.Address);
        Assert.Equal(3, reported.Count);
        Assert.True(responder.Probes.Count >= 4, "both probe types, repeated");
        Assert.False(summary.Cancelled);
    }

    [Fact]
    public async Task Ignores_garbage_and_answers_to_somebody_elses_probe()
    {
        await using var responder = new FakeDiscoveryResponder((_, _) =>
        [
            "garbage",
            Samples.ProbeMatch("uuid:not-ours"),
        ]);
        var summary = await new OnvifDiscovery().DiscoverAsync(Options(responder.EndPoint, 500), cancellationToken: Ct);
        Assert.Empty(summary.Devices);
        Assert.True(summary.Ignored > 0);
    }

    [Fact]
    public async Task No_answer_ends_after_the_listening_time()
    {
        await using var responder = new FakeDiscoveryResponder((_, _) => []);
        var summary = await new OnvifDiscovery().DiscoverAsync(Options(responder.EndPoint, 300), cancellationToken: Ct);
        Assert.Empty(summary.Devices);
        Assert.InRange(summary.Elapsed.TotalSeconds, 0.25, 5);
    }

    [Fact]
    public async Task Stopping_returns_what_was_found_so_far()
    {
        await using var responder = new FakeDiscoveryResponder((_, id) => [Samples.ProbeMatch(id)]);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var summary = await new OnvifDiscovery().DiscoverAsync(Options(responder.EndPoint, 60000), _ => stop.Cancel(), stop.Token);
        Assert.True(summary.Cancelled);
        Assert.Single(summary.Devices);
        Assert.True(summary.Elapsed < TimeSpan.FromSeconds(20));
    }
}

public class OnvifClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Soap(string body) => $"""<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:tds="http://www.onvif.org/ver10/device/wsdl" xmlns:tt="http://www.onvif.org/ver10/schema"><s:Body>{body}</s:Body></s:Envelope>""";

    private static string Time => Soap("<tds:GetSystemDateAndTimeResponse><tds:SystemDateAndTime><tt:UTCDateTime><tt:Time><tt:Hour>10</tt:Hour><tt:Minute>20</tt:Minute><tt:Second>30</tt:Second></tt:Time><tt:Date><tt:Year>2020</tt:Year><tt:Month>1</tt:Month><tt:Day>2</tt:Day></tt:Date></tt:UTCDateTime></tds:SystemDateAndTime></tds:GetSystemDateAndTimeResponse>");

    private static string Information => Soap("<tds:GetDeviceInformationResponse><tds:Manufacturer>Acme</tds:Manufacturer><tds:Model>Cam 4</tds:Model><tds:FirmwareVersion>5.5.0</tds:FirmwareVersion><tds:SerialNumber>SN1</tds:SerialNumber><tds:HardwareId>88</tds:HardwareId></tds:GetDeviceInformationResponse>");

    private static string Services => Soap("<tds:GetServicesResponse><tds:Service><tds:Namespace>http://www.onvif.org/ver10/media/wsdl</tds:Namespace><tds:XAddr>http://127.0.0.1/onvif/media</tds:XAddr><tds:Version><tt:Major>2</tt:Major><tt:Minor>60</tt:Minor></tds:Version></tds:Service></tds:GetServicesResponse>");

    private static string Capabilities => Soap("<tds:GetCapabilitiesResponse><tds:Capabilities><tt:Device/><tt:Media/><tt:Extension><tt:Recording/></tt:Extension></tds:Capabilities></tds:GetCapabilitiesResponse>");

    private static string NotAuthorized => Soap("<s:Fault><s:Code><s:Value>s:Sender</s:Value><s:Subcode><s:Value>ter:NotAuthorized</s:Value></s:Subcode></s:Code><s:Reason><s:Text>Sender not Authorized</s:Text></s:Reason></s:Fault>");

    private static FakeHttpServer Camera(Func<string, bool>? authorized = null) => new((_, _, body) =>
    {
        if (body.Contains("GetSystemDateAndTime"))
        {
            return (200, string.Empty, Time);
        }

        if (body.Contains("GetServices"))
        {
            return (200, string.Empty, Services);
        }

        if (authorized is not null && !authorized(body))
        {
            return (400, string.Empty, NotAuthorized);
        }

        return (200, string.Empty, body.Contains("GetDeviceInformation") ? Information : Capabilities);
    });

    private static Task<OnvifDetails> Ask(FakeHttpServer server, DeviceCredential? credential = null) =>
        new OnvifClient().GetDetailsAsync(A("127.0.0.1"), $"http://127.0.0.1:{server.Port}/onvif/device_service", credential, new OnvifClientOptions { Source = A("127.0.0.1") }, Ct);

    [Fact]
    public async Task Reads_details_services_and_capabilities()
    {
        await using var camera = Camera();
        var details = await Ask(camera);
        Assert.Equal(OnvifAccess.Ok, details.Information);
        Assert.Equal(("Acme", "Cam 4", "5.5.0", "SN1", "88"), (details.Manufacturer, details.Model, details.FirmwareVersion, details.SerialNumber, details.HardwareId));
        Assert.Equal(new("http://www.onvif.org/ver10/media/wsdl", "http://127.0.0.1/onvif/media", "2.60"), Assert.Single(details.Services));
        Assert.Equal(["Device", "Media", "Recording"], details.Capabilities);
        Assert.Equal(2020, details.DeviceTime!.Value.Year);
        Assert.Null(details.Error);
        Assert.All(camera.Requests, r => Assert.DoesNotContain("UsernameToken", r.Body));
    }

    [Fact]
    public async Task Without_credentials_protected_details_are_marked_unavailable()
    {
        await using var camera = Camera(_ => false);
        var details = await Ask(camera);
        Assert.Equal(OnvifAccess.NotAuthorized, details.Information);
        Assert.Null(details.Manufacturer);
        Assert.Single(details.Services);
        Assert.Null(details.Error);
    }

    [Fact]
    public async Task Credentials_are_sent_only_as_a_digest_signed_with_the_device_clock()
    {
        var credential = new DeviceCredential("admin", "S3cret&<pw>");
        await using var camera = Camera(body =>
        {
            if (!body.Contains("UsernameToken"))
            {
                return false;
            }

            var xml = XDocument.Parse(body);
            string Value(string name) => xml.Descendants().Single(e => e.Name.LocalName == name).Value;
            Assert.StartsWith("2020-01-02T10:2", Value("Created"));
            return Value("Password") == OnvifClient.Digest(Convert.FromBase64String(Value("Nonce")), Value("Created"), credential.Password);
        });

        var details = await Ask(camera, credential);

        Assert.Equal(OnvifAccess.Ok, details.Information);
        Assert.Equal("Acme", details.Manufacturer);
        Assert.All(camera.Requests, r => Assert.DoesNotContain("S3cret", r.Body + string.Join(' ', r.Headers.Values)));
    }

    [Fact]
    public async Task A_wrong_password_is_tried_once_per_request()
    {
        await using var camera = Camera(_ => false);
        var details = await Ask(camera, new DeviceCredential("admin", "wrong"));
        Assert.Equal(OnvifAccess.NotAuthorized, details.Information);
        Assert.Equal(1, camera.Requests.Count(r => r.Body.Contains("GetDeviceInformation") && r.Body.Contains("UsernameToken")));
    }

    [Fact]
    public async Task An_address_on_another_host_is_never_contacted()
    {
        await using var camera = Camera();
        var details = await new OnvifClient().GetDetailsAsync(A("192.0.2.10"), $"http://127.0.0.1:{camera.Port}/onvif", new DeviceCredential("a", "b"), new OnvifClientOptions(), Ct);
        Assert.NotNull(details.Error);
        Assert.Empty(camera.Requests);
    }

    [Fact]
    public async Task A_silent_or_broken_service_is_an_error_and_redirects_are_not_followed()
    {
        await using var other = Camera();
        await using var redirecting = new FakeHttpServer((_, _, _) => (302, $"Location: http://127.0.0.1:{other.Port}/\r\n", string.Empty));
        var details = await Ask(redirecting);
        Assert.Equal(OnvifAccess.Failed, details.Information);
        Assert.NotNull(details.Error);
        Assert.Empty(other.Requests);

        await using var broken = new FakeHttpServer((_, _, _) => (200, string.Empty, "<html>no</html>"));
        Assert.Equal(OnvifAccess.Failed, (await Ask(broken)).Information);
    }

    [Fact]
    public void The_password_digest_matches_the_published_formula()
    {
        byte[] nonce = [1, 2, 3, 4];
#pragma warning disable CA5350
        var expected = Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes("2026-01-01T00:00:00.000Zpw")]));
#pragma warning restore CA5350
        Assert.Equal(expected, OnvifClient.Digest(nonce, "2026-01-01T00:00:00.000Z", "pw"));
    }
}

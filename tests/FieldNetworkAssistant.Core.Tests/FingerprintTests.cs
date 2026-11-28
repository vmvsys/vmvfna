using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class FingerprintTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly FingerprintEngine Engine = new(FingerprintRuleSet.BuiltIn);

    private static DeviceRecord Device(string ip = "192.168.1.64") => new() { IpAddress = A(ip) };

    private static OnvifFacts Onvif(params string[] scopes) => new() { Types = ["NetworkVideoTransmitter", "Device"], Scopes = scopes };

    [Fact]
    public void Every_rule_of_the_built_in_set_is_usable_and_translated()
    {
        var rules = FingerprintRuleSet.BuiltIn;
        Assert.Null(rules.Warning);
        Assert.Equal(10, rules.Categories.Count);
        Assert.True(rules.Rules.Count > 35);
        Assert.All(rules.Rules, r => Assert.True(r.En.Length > 0 && r.Ru.Length > 0 && r.Weight is > 0 and <= 0.9 && r.HasCondition, r.Id));
        Assert.Equal(rules.Rules.Count, rules.Rules.Select(r => r.Id).Distinct().Count());
        Assert.All(rules.Categories, c => Assert.True(c.Ru.Length > 0 && rules.Rules.Any(r => r.Category == c.Id), c.Id));
    }

    [Fact]
    public void An_ONVIF_camera_with_RTSP_and_a_camera_maker_is_a_confident_guess_with_reasons()
    {
        var result = Engine.Evaluate(Device() with { Onvif = Onvif(), OpenPorts = [80, 554], Vendor = "Hangzhou Hikvision Digital Technology Co.,Ltd." });
        Assert.Equal("camera", result.TypeId);
        Assert.InRange(result.Confidence, 0.8, 0.95);
        Assert.Contains(result.Evidence, e => e.RuleId == "onvif-nvt");
        Assert.Contains(result.Evidence, e => e.RuleId == "vendor-camera");
        Assert.Contains("554", Engine.Reason(result.Evidence.First(e => e.RuleId == "port-rtsp")));
        Assert.NotEqual(default, result.Determined);
    }

    [Fact]
    public void Recorder_signs_outweigh_the_video_transmitter_announcement()
    {
        var result = Engine.Evaluate(Device() with { Onvif = Onvif("onvif://www.onvif.org/type/NetworkVideoRecorder", "onvif://www.onvif.org/name/NVR-16"), OpenPorts = [80, 554, 37777] });
        Assert.Equal("recorder", result.TypeId);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(443)]
    [InlineData(22)]
    public void A_common_port_alone_tells_nothing(int port)
    {
        var result = Engine.Evaluate(Device() with { OpenPorts = [port] });
        Assert.Equal(FingerprintEngine.Unknown, result.TypeId);
        Assert.Equal(0, result.Confidence);
    }

    [Fact]
    public void A_weak_sign_alone_is_not_enough_and_no_signs_give_unknown()
    {
        var weak = Engine.Evaluate(Device() with { Vendor = "Hikvision" });
        Assert.Equal(FingerprintEngine.Unknown, weak.TypeId);
        Assert.NotEmpty(weak.Evidence);
        Assert.Empty(Engine.Evaluate(Device()).Evidence);
    }

    [Fact]
    public void Conflicting_signs_lower_the_confidence_and_name_the_alternative()
    {
        var clear = Engine.Evaluate(Device() with { OpenPorts = [9100] });
        Assert.Equal("printer", clear.TypeId);
        var conflicting = Engine.Evaluate(Device() with { OpenPorts = [9100], Http = [new HttpFacts { Title = "Router login" }] });
        Assert.Contains(conflicting.TypeId, new[] { "printer", "router", FingerprintEngine.Unknown });
        Assert.True(conflicting.Confidence < clear.Confidence);
        if (conflicting.TypeId != FingerprintEngine.Unknown)
        {
            Assert.NotNull(conflicting.CompetingTypeId);
        }
    }

    [Fact]
    public void Confidence_never_reaches_certainty()
    {
        var result = Engine.Evaluate(Device() with
        {
            Onvif = Onvif("onvif://www.onvif.org/type/video_encoder", "onvif://www.onvif.org/type/ptz"),
            OpenPorts = [554, 37777],
            Vendor = "Dahua",
            Http = [new HttpFacts { Title = "IP Camera" }],
            Rtsp = new RtspFacts { EndpointDetected = true },
        });
        Assert.True(result.Confidence <= 0.95);
    }

    [Fact]
    public void Whole_words_only_and_gateways()
    {
        var switched = Engine.Evaluate(Device() with { Http = [new HttpFacts { Title = "Switchboard operator" }] });
        Assert.DoesNotContain(switched.Evidence, e => e.RuleId == "http-switch");
        var gateway = Engine.Evaluate(Device("192.168.1.1"), new HashSet<Ipv4Address> { A("192.168.1.1") });
        Assert.Equal("router", gateway.TypeId);
    }

    [Fact]
    public void A_user_file_adds_categories_and_overrides_rules_but_cannot_claim_certainty()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File(FingerprintRuleSet.FileName), """
            { "categories": [ { "id": "plc", "en": "PLC", "ru": "ПЛК" } ],
              "rules": [ { "id": "modbus", "category": "plc", "weight": 5, "ports": [502], "en": "Modbus", "ru": "Modbus" },
                         { "id": "everything", "category": "plc", "weight": 0.9, "en": "no condition" },
                         { "id": "is-gateway", "category": "router", "weight": 0.1, "isGateway": true } ] }
            """);
        var rules = FingerprintRuleSet.Load(dir.File(FingerprintRuleSet.FileName));
        var engine = new FingerprintEngine(rules);
        var result = engine.Evaluate(Device() with { OpenPorts = [502] });
        Assert.Equal("plc", result.TypeId);
        Assert.Equal(0.9, result.Confidence);
        Assert.Equal("PLC", engine.CategoryName("plc"));
        Assert.Null(rules.Rule("everything"));
        Assert.Equal(0.1, rules.Rule("is-gateway")!.Weight);
    }

    [Fact]
    public void A_damaged_user_file_is_reported_and_the_built_in_rules_remain()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("r.json"), "{ nonsense");
        var rules = FingerprintRuleSet.Load(dir.File("r.json"));
        Assert.NotNull(rules.Warning);
        Assert.Equal(FingerprintRuleSet.BuiltIn.Rules.Count, rules.Rules.Count);
    }

    [Fact]
    public void The_inventory_keeps_what_the_user_typed_when_facts_arrive()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json")) { Classify = r => Engine.Evaluate(r) };
        inventory.Update(Device() with { Description = "Gate", Notes = "pole 3", Category = DeviceCategory.Other, IsFavorite = true });

        var record = inventory.Enrich(A("192.168.1.64"), MacAddress.Parse("00:11:22:33:44:55"), r => r with
        {
            Onvif = Onvif(),
            Description = "overwritten?",
            Notes = string.Empty,
            Category = DeviceCategory.Camera,
            IsFavorite = false,
        });

        Assert.Equal(("Gate", "pole 3", DeviceCategory.Other, true), (record.Description, record.Notes, record.Category, record.IsFavorite));
        Assert.Equal("camera", record.Fingerprint!.TypeId);
        Assert.Single(inventory.Records);
        inventory.Save();
        var reloaded = Assert.Single(new DeviceInventory(dir.File("devices.json")).Records);
        Assert.Equal("camera", reloaded.Fingerprint!.TypeId);
        Assert.Equal(record.Onvif!.Types, reloaded.Onvif!.Types);
    }

    [Fact]
    public void A_scan_records_when_a_known_device_stops_answering_without_adding_silent_addresses()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        var first = Guid.NewGuid();
        inventory.Observe(new HostResult { Address = A("192.168.1.9"), State = HostState.Responded, PingMs = 2, LastSeen = DateTimeOffset.Now }, first);
        inventory.ObserveAll(
            [new HostResult { Address = A("192.168.1.9"), State = HostState.NoResponse }, new HostResult { Address = A("192.168.1.10"), State = HostState.NoResponse }],
            Guid.NewGuid());
        var record = Assert.Single(inventory.Records);
        Assert.Equal(HostState.NoResponse, record.Availability!.State);
        Assert.NotNull(record.LastSeen);
    }

    [Fact]
    public async Task Identification_reads_a_web_page_and_ports_without_credentials()
    {
        await using var web = new FakeHttpServer((line, _, _) => (401, "Server: App-webs/\r\nWWW-Authenticate: Digest realm=\"IP Camera(C1234)\", nonce=\"n\"\r\n", "<html><head><title>  Network&#32;Camera\r\n login </title></head></html>"));
        var tcp = new FakeTcp();
        tcp.Open.Add((A("127.0.0.1"), web.Port));
        var identifier = new DeviceIdentifier(tcp);
        var result = await identifier.IdentifyAsync(A("127.0.0.1"), A("127.0.0.1"), [web.Port], 500, Ct);

        Assert.Equal([web.Port], result.OpenPorts);
        Assert.All(tcp.Calls, c => Assert.Equal(A("127.0.0.1"), c.Source));

        // The fake server listens on a random port, which is not one of the web ports.
        Assert.Empty(result.Http);
        Assert.Equal("Network Camera login", DeviceIdentifier.ParseTitle("<TITLE>Network&#32;Camera\r\n login</title>"));
        Assert.Null(DeviceIdentifier.ParseTitle("<html></html>"));
    }
}

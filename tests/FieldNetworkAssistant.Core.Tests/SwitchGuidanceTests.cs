using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>The texts a device might report here are made up from model names of product pages.</summary>
public class SwitchGuidanceTests
{
    private const string Dahua = "Zhejiang Dahua Technology Co., Ltd.";

    private static SwitchSnapshot Snapshot(string description, SectionState table = SectionState.Collected) => new()
    {
        Address = "10.0.0.3",
        CollectedAt = DateTimeOffset.UnixEpoch,
        System = new SnmpSystemInfo { Description = description },
        Sections = [new SectionResult(CollectionSection.ForwardingTable, table)],
    };

    [Fact]
    public void Dahua_switches_get_the_places_of_their_settings()
    {
        var hints = SwitchGuidance.For(Snapshot("L2 managed switch"), Dahua, answered: true);

        Assert.Contains(hints, h => h.Contains("Advanced > Configuration > Security > SNMP", StringComparison.Ordinal));
        Assert.Contains(hints, h => h.Contains("3DES", StringComparison.Ordinal));
        Assert.True(SwitchGuidance.IsDahua(Snapshot("DH-PFS4226-24ET-240"), null));
        Assert.False(SwitchGuidance.IsDahua(Snapshot("LAB switch"), "Cisco Systems, Inc"));
    }

    [Fact]
    public void Advice_follows_what_went_wrong()
    {
        Assert.Empty(SwitchGuidance.For(Snapshot("LAB switch"), null, answered: true));
        Assert.Contains("SNMP view", Assert.Single(SwitchGuidance.For(Snapshot("LAB switch", SectionState.Empty), null, true)));
        Assert.Contains("enabled", Assert.Single(SwitchGuidance.For(null, null, answered: false)));
    }

    [Fact]
    public void A_Dahua_switch_is_not_taken_for_a_camera()
    {
        var engine = new FingerprintEngine(FingerprintRuleSet.Load(null));
        var record = new DeviceRecord { IpAddress = Ipv4Address.Parse("10.0.0.3"), Vendor = Dahua };
        Assert.NotEqual("switch", engine.Evaluate(record, new HashSet<Ipv4Address>()).TypeId);

        var named = record with { Snmp = new SnmpFacts { Description = "DH-PFS4226-24ET-240" } };

        Assert.Equal("switch", engine.Evaluate(named, new HashSet<Ipv4Address>()).TypeId);
    }
}

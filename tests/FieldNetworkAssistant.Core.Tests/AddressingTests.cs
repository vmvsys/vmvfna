using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class Ipv4AddressTests
{
    [Theory]
    [InlineData("0.0.0.0", 0u)]
    [InlineData("192.168.1.249", 0xC0A801F9u)]
    [InlineData("255.255.255.255", 0xFFFFFFFFu)]
    [InlineData(" 10.0.0.1 ", 0x0A000001u)]
    public void Parses_dotted_quads(string text, uint value) => Assert.Equal(value, A(text).Value);

    [Theory]
    [InlineData("")]
    [InlineData("10.1")]
    [InlineData("10.0.0.256")]
    [InlineData("10.0.0.01")]
    [InlineData("10.0.0.1.2")]
    [InlineData("10.0.0.-1")]
    [InlineData("10.0.0.+1")]
    [InlineData("::1")]
    [InlineData("a.b.c.d")]
    [InlineData("10..0.1")]
    public void Rejects_anything_else(string text) => Assert.False(Ipv4Address.TryParse(text, out _));

    [Fact]
    public void Formats_and_round_trips_through_bytes_and_IPAddress()
    {
        var address = A("172.16.10.249");
        Assert.Equal("172.16.10.249", address.ToString());
        Assert.Equal(new byte[] { 172, 16, 10, 249 }, address.GetBytes());
        Assert.Equal(address, Ipv4Address.FromIPAddress(address.ToIPAddress()));
    }

    [Theory]
    [InlineData("169.254.0.1", true)]
    [InlineData("169.254.255.254", true)]
    [InlineData("169.253.0.1", false)]
    [InlineData("192.168.1.1", false)]
    public void Detects_APIPA(string text, bool expected) => Assert.Equal(expected, A(text).IsLinkLocal);

    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("8.8.8.8", false)]
    public void Detects_private_ranges(string text, bool expected) => Assert.Equal(expected, A(text).IsPrivate);

    [Theory]
    [InlineData("0.1.2.3")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("224.0.0.1")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    public void Special_addresses_are_not_assignable(string text) => Assert.False(A(text).IsAssignableUnicast);
}

public class SubnetTests
{
    [Fact]
    public void Calculates_a_slash_24()
    {
        var subnet = S("172.16.10.77/24");
        Assert.Equal("172.16.10.0/24", subnet.ToString());
        Assert.Equal("255.255.255.0", subnet.Mask.ToString());
        Assert.Equal("172.16.10.255", subnet.Broadcast.ToString());
        Assert.Equal("172.16.10.1", subnet.FirstHost.ToString());
        Assert.Equal("172.16.10.254", subnet.LastHost.ToString());
        Assert.Equal(254, subnet.HostCount);
        var hosts = subnet.Hosts().ToList();
        Assert.Equal(254, hosts.Count);
        Assert.Equal(subnet.FirstHost, hosts[0]);
        Assert.Equal(subnet.LastHost, hosts[^1]);
    }

    [Theory]
    [InlineData("10.1.2.3/8", "10.0.0.0", "10.255.255.255", 16777214)]
    [InlineData("192.168.1.200/25", "192.168.1.128", "192.168.1.255", 126)]
    [InlineData("192.168.1.5/30", "192.168.1.4", "192.168.1.7", 2)]
    [InlineData("192.168.1.5/31", "192.168.1.4", "192.168.1.5", 2)]
    [InlineData("192.168.1.5/32", "192.168.1.5", "192.168.1.5", 1)]
    public void Calculates_other_prefixes(string cidr, string network, string broadcast, long hosts)
    {
        var subnet = S(cidr);
        Assert.Equal(network, subnet.Network.ToString());
        Assert.Equal(broadcast, subnet.Broadcast.ToString());
        Assert.Equal(hosts, subnet.HostCount);
    }

    [Fact]
    public void Containment_and_overlap()
    {
        Assert.True(S("10.0.0.0/8").Contains(A("10.20.30.40")));
        Assert.False(S("10.0.0.0/24").Contains(A("10.0.1.1")));
        Assert.False(S("10.0.0.0/24").ContainsHost(A("10.0.0.255")));
        Assert.True(S("10.0.0.0/8").Overlaps(S("10.5.0.0/16")));
        Assert.True(S("10.5.0.0/16").Overlaps(S("10.0.0.0/8")));
        Assert.False(S("192.168.1.0/25").Overlaps(S("192.168.1.128/25")));
    }

    [Fact]
    public void Highest_address_block_enumerates_without_overflow() =>
        Assert.Equal(2, S("255.255.255.252/30").Hosts().Count());

    [Theory]
    [InlineData("192.168.1.0")]
    [InlineData("192.168.1.0/33")]
    [InlineData("192.168.1.0/-1")]
    [InlineData("192.168.1.0/x")]
    [InlineData("192.168.1.0/24/1")]
    public void Rejects_invalid_cidr(string text) => Assert.False(Ipv4Subnet.TryParse(text, out _));

    [Theory]
    [InlineData("255.255.255.0", true, 24)]
    [InlineData("255.255.240.0", true, 20)]
    [InlineData("0.0.0.0", true, 0)]
    [InlineData("255.0.255.0", false, 16)]
    public void Converts_masks(string mask, bool valid, int prefix)
    {
        Assert.Equal(valid, Ipv4Subnet.TryPrefixFromMask(A(mask), out var length));
        Assert.Equal(prefix, length);
    }
}

public class SubnetProfileTests
{
    [Fact]
    public void Defaults_contain_the_requested_collection_with_host_249()
    {
        var profiles = SubnetProfile.CreateDefaults();
        string[] expected =
        [
            "192.168.0.0/24", "192.168.1.0/24", "192.168.2.0/24", "192.168.10.0/24", "192.168.100.0/24", "192.168.168.0/24",
            "172.16.0.0/24", "172.17.0.0/24", "172.20.0.0/24", "172.30.0.0/24", "10.0.0.0/24", "10.1.1.0/24", "10.10.0.0/24", "10.20.0.0/24",
        ];
        Assert.Equal(expected, profiles.Select(p => p.Subnet.ToString()));
        Assert.All(profiles, p => Assert.Equal(249u, p.PreferredHostOffset));
        Assert.All(profiles, p => Assert.Null(p.Validate()));
    }

    [Theory]
    [InlineData("172.16.10.0", "24", "", "172.16.10.249")]
    [InlineData("172.16.10.5", "/24", "200", "172.16.10.200")]
    [InlineData("172.16.10.0", "24", "172.16.10.7", "172.16.10.7")]
    [InlineData("192.168.5.0", "26", "", "192.168.5.57")]
    [InlineData("10.0.0.0", "16", "", "10.0.0.249")]
    public void Creates_from_user_input(string network, string prefix, string host, string preferred)
    {
        Assert.True(SubnetProfile.TryCreate(network, prefix, host, "d", true, out var profile, out var error), error);
        Assert.Equal(preferred, profile.PreferredAddress.ToString());
    }

    [Theory]
    [InlineData("172.16.10", "24", "")]
    [InlineData("172.16.10.0", "7", "")]
    [InlineData("172.16.10.0", "31", "")]
    [InlineData("172.16.10.0", "abc", "")]
    [InlineData("172.16.10.0", "24", "0")]
    [InlineData("172.16.10.0", "24", "255")]
    [InlineData("172.16.10.0", "24", "172.16.11.5")]
    [InlineData("127.0.0.0", "24", "")]
    [InlineData("169.254.0.0", "16", "")]
    [InlineData("224.0.0.0", "24", "")]
    public void Rejects_invalid_input(string network, string prefix, string host)
    {
        Assert.False(SubnetProfile.TryCreate(network, prefix, host, null, true, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Candidates_start_at_preferred_then_go_up_then_down()
    {
        Assert.True(SubnetProfile.TryCreate("172.16.10.0", "24", "249", null, true, out var profile, out _));
        var candidates = CandidateSelector.Enumerate(profile).Select(a => (int)(a.Value & 255)).ToList();
        Assert.Equal([249, 250, 251, 252, 253, 254, 248, 247], candidates.Take(8));
        Assert.Equal(254, candidates.Count);
        Assert.Equal(254, candidates.Distinct().Count());
        Assert.DoesNotContain(0, candidates);
        Assert.DoesNotContain(255, candidates);
    }
}

public class PortSpecTests
{
    [Fact]
    public void Parses_ports_and_ranges_sorted_and_unique()
    {
        Assert.True(PortSpec.TryParse("443, 80;22 8000-8002,80", out var ports, out _));
        Assert.Equal([22, 80, 443, 8000, 8001, 8002], ports);
    }

    [Fact]
    public void Empty_means_no_ports()
    {
        Assert.True(PortSpec.TryParse("  ", out var ports, out _));
        Assert.Empty(ports);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("80-")]
    [InlineData("-80")]
    [InlineData("90-80")]
    [InlineData("1-2-3")]
    [InlineData("http")]
    [InlineData("1-65535")]
    public void Rejects_invalid_specifications(string text)
    {
        Assert.False(PortSpec.TryParse(text, out var ports, out var error));
        Assert.Empty(ports);
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData(PortProfile.QuickId, new int[0])]
    [InlineData(PortProfile.NetworkId, new[] { 21, 22, 23, 53, 80, 443, 445, 830, 2000, 4786, 7547, 8080, 8291, 8443, 8728, 8729 })]
    [InlineData(PortProfile.VideoId, new[] { 80, 443, 554, 1935, 4520, 7660, 8000, 8080, 8200, 8554, 9000, 34567, 34599, 37777 })]
    public void Built_in_profiles_match_the_requirement(string id, int[] expected)
    {
        var profile = PortProfile.CreateDefaults().Single(p => p.Id == id);
        Assert.True(PortSpec.TryParse(profile.Ports, out var ports, out _));
        Assert.Equal(expected, ports);
    }
}

public class SettingsTests
{
    [Fact]
    public void Persists_profile_edits_across_instances()
    {
        using var dir = new TempDirectory();
        var first = new SettingsService(dir.File("settings.json"));
        Assert.True(SubnetProfile.TryCreate("172.16.10.0", "24", "", "Cameras", true, out var cameras, out _));
        Assert.Null(first.Update(s =>
        {
            s.Profiles.RemoveAll(p => p.Subnet.ToString() == "10.20.0.0/24");
            s.Profiles.Add(cameras);
            s.Scanner.Concurrency = 32;
            var index = s.PortProfiles.FindIndex(p => p.Id == PortProfile.CustomId);
            s.PortProfiles[index] = s.PortProfiles[index] with { Ports = "100-102" };
        }));

        var second = new SettingsService(dir.File("settings.json"));
        Assert.Contains(second.Current.Profiles, p => p == cameras);
        Assert.DoesNotContain(second.Current.Profiles, p => p.Subnet.ToString() == "10.20.0.0/24");
        Assert.Equal(32, second.Current.Scanner.Concurrency);
        Assert.Equal("100-102", second.Current.PortProfiles.Single(p => p.Id == PortProfile.CustomId).Ports);

        second.Reset();
        Assert.Equal(14, second.Current.Profiles.Count);
    }

    [Fact]
    public void Clamps_hand_edited_values_and_restores_built_in_port_profiles()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("settings.json"), """
            { "Scanner": { "Concurrency": 100000, "IcmpTimeoutMs": 0 }, "PortProfiles": [], "Monitoring": { "IntervalSeconds": 0 },
              "Profiles": [ { "Id": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "Subnet": "10.0.0.0/32", "PreferredHostOffset": 1 } ] }
            """);
        var settings = new SettingsService(dir.File("settings.json")).Current;
        Assert.Equal(128, settings.Scanner.Concurrency);
        Assert.Equal(100, settings.Scanner.IcmpTimeoutMs);
        Assert.Equal(1, settings.Monitoring.IntervalSeconds);
        Assert.Empty(settings.Profiles);
        Assert.Equal(5, settings.PortProfiles.Count);
    }

    [Fact]
    public void A_damaged_file_is_kept_aside_and_reported()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("settings.json"), "{ not json");
        var service = new SettingsService(dir.File("settings.json"));
        Assert.NotNull(service.LoadWarning);
        Assert.Equal(14, service.Current.Profiles.Count);
        Assert.Single(Directory.GetFiles(dir.Path, "settings.json.corrupt-*"));
    }

    [Fact]
    public void The_backup_is_used_when_the_main_file_is_damaged()
    {
        using var dir = new TempDirectory();
        var service = new SettingsService(dir.File("settings.json"));
        service.Update(s => s.DhcpWaitSeconds = 33);
        service.Update(s => s.DhcpWaitSeconds = 44);
        File.WriteAllText(dir.File("settings.json"), "garbage");
        Assert.Equal(33, new SettingsService(dir.File("settings.json")).Current.DhcpWaitSeconds);
    }
}

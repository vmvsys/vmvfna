using System.IO.Pipes;
using System.Text;
using System.Xml.Linq;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Tests;

public class WifiProfileTests
{
    private const string Adapter = FakeNetwork.WifiId;
    private const string Password = "pa<ss>&\"word' 42";

    private static WifiJoin Join(string name = "Lab", WifiJoinSecurity security = WifiJoinSecurity.Wpa2Personal, string? password = Password) =>
        new() { Name = name, Ssid = Encoding.UTF8.GetBytes(name), Security = security, Password = password };

    private static XElement Element(XElement root, string name) => root.Descendants().Single(e => e.Name.LocalName == name);

    [Theory]
    [InlineData(WifiJoinSecurity.Open, "open", "none", false)]
    [InlineData(WifiJoinSecurity.EnhancedOpen, "OWE", "AES", false)]
    [InlineData(WifiJoinSecurity.WpaPersonal, "WPAPSK", "AES", true)]
    [InlineData(WifiJoinSecurity.Wpa2Personal, "WPA2PSK", "AES", true)]
    [InlineData(WifiJoinSecurity.Wpa3Personal, "WPA3SAE", "AES", true)]
    [InlineData(WifiJoinSecurity.Wpa3Transition, "WPA3SAE", "AES", true)]
    public void A_profile_is_written_for_each_supported_protection(WifiJoinSecurity security, string authentication, string encryption, bool hasKey)
    {
        var root = XElement.Parse(WifiProfileXml.Build(Join("Сеть <1>", security)));

        Assert.Equal("http://www.microsoft.com/networking/WLAN/profile/v1", root.Name.NamespaceName);
        Assert.Equal(Convert.ToHexString(Encoding.UTF8.GetBytes("Сеть <1>")), Element(root, "hex").Value);
        Assert.Equal((authentication, encryption), (Element(root, "authentication").Value, Element(root, "encryption").Value));
        Assert.Equal("false", Element(root, "nonBroadcast").Value);
        Assert.Equal("manual", Element(root, "connectionMode").Value);
        Assert.Equal(hasKey, root.Descendants().Any(e => e.Name.LocalName == "keyMaterial"));
        if (hasKey)
        {
            Assert.Equal(Password, Element(root, "keyMaterial").Value);
            Assert.Equal("passPhrase", Element(root, "keyType").Value);
        }

        var transition = root.Descendants().SingleOrDefault(e => e.Name.LocalName == "transitionMode");
        Assert.Equal(security == WifiJoinSecurity.Wpa3Transition, transition is not null);
        Assert.Equal(transition is null ? null : "http://www.microsoft.com/networking/WLAN/profile/v4", transition?.Name.NamespaceName);
    }

    [Fact]
    public void Options_of_a_profile_are_written()
    {
        var xml = WifiProfileXml.Build(Join(password: new string('A', 64)) with { Hidden = true, AutoConnect = true, Tkip = true });
        var root = XElement.Parse(xml);
        Assert.Equal(("true", "auto", "TKIP", "networkKey"), (Element(root, "nonBroadcast").Value, Element(root, "connectionMode").Value, Element(root, "encryption").Value, Element(root, "keyType").Value));
    }

    [Theory]
    [InlineData("short", false)]
    [InlineData("exactly8", true)]
    [InlineData("пароль-кириллицей", false)]
    [InlineData("tab\tinside it", false)]
    public void Passwords_are_checked(string password, bool accepted)
    {
        Assert.Equal(accepted, WifiProfileXml.Check(Join(password: password)) is null);
        Assert.NotNull(WifiProfileXml.Check(Join(password: new string('x', 64))));
        Assert.Null(WifiProfileXml.Check(Join(password: new string('x', 63))));
        Assert.NotNull(WifiProfileXml.Check(Join(security: WifiJoinSecurity.Wpa3Personal, password: new string('a', 64))));
        Assert.Null(WifiProfileXml.Check(Join(security: WifiJoinSecurity.Open, password: null)));
        Assert.NotNull(WifiProfileXml.Check(Join(security: WifiJoinSecurity.Unsupported)));
        Assert.NotNull(WifiProfileXml.Check(Join(name: new string('n', 33))));
        Assert.NotNull(WifiProfileXml.Check(Join(name: string.Empty)));
        Assert.Throws<ArgumentException>(() => WifiProfileXml.Build(Join(password: "short")));
    }

    [Fact]
    public void Profiles_are_read_back_and_hostile_text_is_refused()
    {
        var details = WifiProfileXml.Parse(WifiProfileXml.Build(Join("Lab", WifiJoinSecurity.Wpa3Transition)))!;
        Assert.Equal(("Lab", "Lab", "WPA2/WPA3-Personal", false, Password, false), (details.Name, details.Ssid, details.Security, details.AutoConnect, details.Key, details.KeyIsProtected));
        Assert.Null(WifiProfileXml.Parse("not xml"));
        Assert.Null(WifiProfileXml.Parse("<other/>"));
        Assert.Null(WifiProfileXml.Parse("<?xml version=\"1.0\"?><!DOCTYPE WLANProfile [<!ENTITY x \"y\">]><WLANProfile><name>&x;</name></WLANProfile>"));

        // Printing the objects, as a log would, never shows the password.
        foreach (var item in new object[] { Join(), details, new WifiKey(WifiKeyState.Found, Password), new WifiProfileRead(WifiProfileResult.Done, Password), new BrokerProtocol.Response { Secret = Password } })
        {
            Assert.DoesNotContain(Password, item.ToString());
        }
    }

    [Fact]
    public void Access_points_map_to_the_kind_of_profile()
    {
        var office = WifiBytes.Office();
        Assert.Equal(
            [WifiJoinSecurity.Wpa3Transition, WifiJoinSecurity.Wpa3Transition, WifiJoinSecurity.Wpa2Personal, WifiJoinSecurity.Open, WifiJoinSecurity.Unsupported, WifiJoinSecurity.Wpa3Personal],
            office.Select(WifiProfileXml.SecurityFor));
        Assert.Equal(WifiJoinSecurity.Unsupported, WifiProfileXml.SecurityFor(office[3] with { IsAdHoc = true }));
        Assert.Equal(Convert.ToHexString("Guest"u8), office[3].SsidHex);
        Assert.Null(office[4].SsidHex);
        Assert.False(WifiProfileXml.NeedsTkip(office[0]));
        Assert.True(WifiProfileXml.NeedsTkip(office[0] with { Details = office[0].Details with { Ciphers = ["TKIP"] } }));
    }

    [Fact]
    public void The_saved_profile_list_of_Windows_is_decoded()
    {
        var data = new byte[8 + (3 * WlanData.ProfileEntrySize)];
        data[0] = 3;
        string[] names = ["Alpha", "Бета", "Policy"];
        uint[] flags = [0, 2, 1];
        for (var i = 0; i < 3; i++)
        {
            Encoding.Unicode.GetBytes(names[i]).CopyTo(data, 8 + (i * WlanData.ProfileEntrySize));
            BitConverter.GetBytes(flags[i]).CopyTo(data, 8 + (i * WlanData.ProfileEntrySize) + 512);
        }

        Assert.Equal(
            [("Alpha", WifiProfileScope.AllUsers), ("Бета", WifiProfileScope.CurrentUser), ("Policy", WifiProfileScope.GroupPolicy)],
            WlanData.ParseProfileList(data));
        Assert.Throws<InvalidDataException>(() => WlanData.ParseProfileList(data.AsSpan(0, 600)));
    }

    [Fact]
    public async Task A_new_network_is_saved_for_this_user_and_removed_again_when_it_fails()
    {
        var wifi = new FakeWifiScanner();
        var token = TestContext.Current.CancellationToken;

        var joined = await WifiProfiles.JoinAsync(wifi, Adapter, Join(), replace: false, token);
        Assert.True(joined.Connected, joined.Message);
        Assert.Equal(WifiProfileScope.CurrentUser, wifi.Saved["Lab"].Scope);

        wifi.ConnectProblem = "Windows could not connect: wrong password";
        var failed = await WifiProfiles.JoinAsync(wifi, Adapter, Join("Other"), replace: false, token);
        Assert.False(failed.Connected);
        Assert.Contains("wrong password", failed.Message);
        Assert.Contains("removed again", failed.Message);
        Assert.False(wifi.Saved.ContainsKey("Other"));
    }

    [Fact]
    public async Task An_existing_profile_is_replaced_only_on_agreement_and_restored_after_a_failure()
    {
        var wifi = new FakeWifiScanner();
        var token = TestContext.Current.CancellationToken;
        var before = wifi.Saved["Workshop router"];

        var asked = await WifiProfiles.JoinAsync(wifi, Adapter, Join("Workshop router"), replace: false, token);
        Assert.True(asked.ProfileExists);
        Assert.Equal(before, wifi.Saved["Workshop router"]);
        Assert.DoesNotContain(wifi.Actions, a => a.Action is "connect" or "delete");

        wifi.ConnectProblem = "refused";
        var failed = await WifiProfiles.JoinAsync(wifi, Adapter, Join("Workshop router"), replace: true, token);
        Assert.Contains("previous profile was restored", failed.Message);
        // Restored from the description Windows gave out, whose key stays encrypted.
        Assert.Equal(WifiProfileScope.CurrentUser, wifi.Saved["Workshop router"].Scope);
        Assert.Contains("<protected>true</protected>", wifi.Saved["Workshop router"].Xml);
        Assert.DoesNotContain(wifi.Actions, a => a.Action is "delete" or "read-key");

        wifi.ConnectProblem = null;
        var done = await WifiProfiles.JoinAsync(wifi, Adapter, Join("Workshop router"), replace: true, token);
        Assert.True(done.Connected);
        Assert.Equal(Password, WifiProfileXml.Parse(wifi.Saved["Workshop router"].Xml)!.Key);

        // A new password keeps the choice about automatic connection.
        Assert.True((await WifiProfiles.JoinAsync(wifi, Adapter, Join("Auto") with { AutoConnect = true }, replace: false, token)).Connected);
        Assert.True((await WifiProfiles.JoinAsync(wifi, Adapter, Join("Auto", password: "another pass 1"), replace: true, token)).Connected);
        Assert.True(WifiProfileXml.Parse(wifi.Saved["Auto"].Xml)!.AutoConnect);

        wifi.ProtectAllUserProfiles = true;
        var refused = await WifiProfiles.JoinAsync(wifi, Adapter, Join("Site-Office"), replace: true, token);
        Assert.False(refused.Connected);
        Assert.Contains("does not let your account", refused.Message);
    }

    [Fact]
    public async Task A_cancelled_attempt_leaves_no_profile_behind()
    {
        var wifi = new CancellingScanner();
        await Assert.ThrowsAsync<OperationCanceledException>(() => WifiProfiles.JoinAsync(wifi, Adapter, Join(), replace: false, TestContext.Current.CancellationToken));
        Assert.Equal(["save", "delete"], wifi.Calls);
    }

    [Fact]
    public async Task Passwords_are_read_only_as_far_as_Windows_allows()
    {
        var wifi = new FakeWifiScanner();
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("workshop pass 7", (await WifiProfiles.ReadKeyAsync(wifi, Adapter, "Workshop router", token)).Key);
        Assert.Equal(WifiKeyState.NoKey, (await WifiProfiles.ReadKeyAsync(wifi, Adapter, "Guest network", token)).State);
        var all = await WifiProfiles.ReadKeyAsync(wifi, Adapter, "Site-Office", token);
        Assert.Equal((WifiKeyState.NeedsElevation, null), (all.State, all.Key));
        Assert.Equal("office-secret-1", (await WifiProfiles.ReadKeyAsync(wifi.Administrator, Adapter, "Site-Office", token)).Key);
        Assert.Equal(WifiKeyState.Failed, (await WifiProfiles.ReadKeyAsync(wifi, Adapter, "Nothing", token)).State);
    }

    [Fact]
    public async Task The_helper_reads_and_removes_profiles_of_Wi_Fi_adapters_only_and_logs_no_secrets()
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        var wifi = new FakeWifiScanner { ProtectAllUserProfiles = true };
        var log = new MemoryLog();
        var broker = new AddressBroker(network, network, new MemoryOwnedStore(), log, new AddressBrokerOptions { WifiProfiles = wifi.Administrator });
        var token = TestContext.Current.CancellationToken;

        // Through the same protocol the elevated helper speaks.
        var name = "fna-t-" + Guid.NewGuid().ToString("N")[..12];
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(5000, token));
        var serving = new BrokerServer(broker, log).RunAsync(server, token);
        await using (var remote = new RemoteAddressBroker(client))
        {
            var (result, key) = await remote.ReadWifiKeyAsync(Adapter, "Site-Office", token);
            Assert.Equal((BrokerStatus.Success, "office-secret-1"), (result.Status, key));
            var (none, nothing) = await remote.ReadWifiKeyAsync(Adapter, "Guest network", token);
            Assert.Equal((BrokerStatus.Failed, null), (none.Status, nothing));
            Assert.Equal(BrokerStatus.Rejected, (await remote.ReadWifiKeyAsync(FakeNetwork.EthId, "Site-Office", token)).Result.Status);
            Assert.Equal(BrokerStatus.Rejected, (await remote.DeleteWifiProfileAsync(Adapter, string.Empty, token)).Status);
            Assert.True((await remote.DeleteWifiProfileAsync(Adapter, "Site-Office", token)).IsSuccess);
            Assert.False(wifi.Saved.ContainsKey("Site-Office"));
            await remote.ShutdownAsync(cleanup: false, token);
        }

        await serving;
        Assert.NotEmpty(log.Text);
        Assert.DoesNotContain("office-secret-1", log.Text);
        Assert.DoesNotContain("Site-Office", log.Text);

        var without = new AddressBroker(network, network, new MemoryOwnedStore());
        Assert.Equal(BrokerStatus.Rejected, (await without.ReadWifiKeyAsync(Adapter, "Site-Office", token)).Result.Status);
    }

    private sealed class CancellingScanner : IWirelessScanner
    {
        public List<string> Calls { get; } = [];

        public Task<string?> ConnectAsync(string adapterId, string profileName, CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException();

        public Task<WifiProfileResult> SaveProfileAsync(string adapterId, string xml, WifiProfileScope scope, bool overwrite, CancellationToken cancellationToken = default)
        {
            Calls.Add("save");
            return Task.FromResult(WifiProfileResult.Done);
        }

        public Task<WifiProfileResult> DeleteProfileAsync(string adapterId, string name, CancellationToken cancellationToken = default)
        {
            Calls.Add("delete");
            return Task.FromResult(WifiProfileResult.Done);
        }

        public Task<WifiScanResult> ScanAsync(string adapterId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string?> DisconnectAsync(string adapterId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<WifiProfileList> ListProfilesAsync(string adapterId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<WifiProfileRead> ReadProfileAsync(string adapterId, string name, bool withKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

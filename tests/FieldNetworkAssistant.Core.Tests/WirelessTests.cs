using System.Buffers.Binary;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Buffers are laid out as documented for wlanapi.h; no wireless hardware is involved.</summary>
public class WlanDataTests
{
    private static void Int(byte[] data, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);

    private static void Bytes(byte[] data, int offset, params byte[] value) => value.CopyTo(data, offset);

    private static readonly byte[] Bssid = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55];

    [Fact]
    public void Reads_the_interface_list()
    {
        var id = Guid.NewGuid();
        var data = new byte[8 + WlanData.InterfaceEntrySize];
        Int(data, 0, 1);
        id.ToByteArray().CopyTo(data, 8);
        Encoding.Unicode.GetBytes("Intel Wi-Fi 6").CopyTo(data, 24);
        Int(data, 8 + 528, 1);

        var entry = Assert.Single(WlanData.ParseInterfaces(data));

        Assert.Equal((id, "Intel Wi-Fi 6", WirelessState.Connected), (entry.Id, entry.Description, entry.State));
    }

    private static byte[] Connection(string ssid)
    {
        var data = new byte[WlanData.ConnectionSize];
        Int(data, 0, 1);
        var name = Encoding.UTF8.GetBytes(ssid);
        Int(data, 520, name.Length);
        name.CopyTo(data, 524);
        Bytes(data, 560, Bssid);
        Int(data, 568, 10);
        Int(data, 576, 81);
        Int(data, 580, 866700);
        Int(data, 584, 780000);
        Int(data, 588, 1);
        Int(data, 592, 1);
        Int(data, 596, 6);
        return data;
    }

    [Fact]
    public void Reads_connection_attributes()
    {
        var c = WlanData.ParseConnection(Connection("Site\u0007 Wi-Fi"));
        Assert.Equal("Site Wi-Fi", c.Ssid);
        Assert.Equal(MacAddress.FromBytes(Bssid), c.Bssid);
        Assert.Equal((WirelessState.Connected, 10, 81, 866700L, 780000L, true, 6), (c.State, c.PhyType, c.SignalPercent, c.ReceiveKbps, c.TransmitKbps, c.EnterpriseAuthentication, c.AuthAlgorithm));
    }

    [Fact]
    public void A_hidden_network_has_no_name_and_an_oversized_length_is_bounded()
    {
        Assert.Null(WlanData.ParseConnection(Connection(string.Empty)).Ssid);
        var data = Connection("x");
        Int(data, 520, 1000);
        Assert.True(WlanData.ParseConnection(data).Ssid!.Length <= 32);
    }

    [Fact]
    public void Reads_the_access_point_list()
    {
        var data = new byte[8 + (2 * WlanData.BssEntrySize)];
        Int(data, 0, data.Length);
        Int(data, 4, 2);
        var second = 8 + WlanData.BssEntrySize;
        Bytes(data, second + 40, Bssid);
        Int(data, second + 52, 8);
        Int(data, second + 56, -61);
        Int(data, second + 60, 70);
        Int(data, second + 92, 5_180_000);

        var entry = WlanData.ParseBssList(data)[1];

        Assert.Equal((MacAddress.FromBytes(Bssid), 8, -61, 70, 5180), (entry.Bssid, entry.PhyType, entry.RssiDbm, entry.LinkQuality, entry.FrequencyMhz));
    }

    [Theory]
    [InlineData(5180)]
    [InlineData(5_180_000)]
    public void Reads_realtime_quality_in_either_frequency_unit(int rawFrequency)
    {
        var data = new byte[WlanData.QualityHeaderSize + WlanData.QualityLinkSize];
        Int(data, 0, 11);
        Int(data, 4, 90);
        Int(data, 8, 1_200_000);
        Int(data, 12, 900_000);
        Int(data, 20, 1);
        Int(data, 28, rawFrequency);
        Int(data, 36, -48);

        var q = WlanData.ParseQuality(data);

        Assert.Equal((11, 90, 1_200_000L, 900_000L, 5180, -48), (q.PhyType, q.SignalPercent, q.ReceiveKbps, q.TransmitKbps, q.FrequencyMhz, q.RssiDbm));
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, false)]
    [InlineData(2, 1, false)]
    public void Reads_the_radio_state(int software, int hardware, bool on)
    {
        var data = new byte[4 + 12];
        Int(data, 0, 1);
        Int(data, 8, software);
        Int(data, 12, hardware);
        Assert.Equal(on, WlanData.ParseRadioState(data));
    }

    [Fact]
    public void Rejects_truncated_or_implausible_driver_data()
    {
        Assert.Throws<InvalidDataException>(() => WlanData.ParseConnection(new byte[100]));
        Assert.Throws<InvalidDataException>(() => WlanData.ParseQuality(new byte[10]));
        var list = new byte[8 + WlanData.BssEntrySize];
        Int(list, 4, 2);
        Assert.Throws<InvalidDataException>(() => WlanData.ParseBssList(list));
        Int(list, 0, -1);
        Assert.Throws<InvalidDataException>(() => WlanData.ParseInterfaces(list));
    }

    [Theory]
    [InlineData(2412, 1, "2.4 GHz")]
    [InlineData(2472, 13, "2.4 GHz")]
    [InlineData(2484, 14, "2.4 GHz")]
    [InlineData(5180, 36, "5 GHz")]
    [InlineData(5825, 165, "5 GHz")]
    [InlineData(5955, 1, "6 GHz")]
    [InlineData(6115, 33, "6 GHz")]
    [InlineData(900, null, null)]
    public void Converts_frequency_to_channel_and_band(int mhz, int? channel, string? band)
    {
        Assert.Equal(channel, WirelessFormat.Channel(mhz));
        Assert.Equal(band, WirelessFormat.Band(mhz));
    }

    [Fact]
    public void History_derives_roaming_and_network_changes()
    {
        var history = new WirelessHistory();
        WirelessInfo Info(string ssid, byte last) => new() { AdapterId = "a", Ssid = ssid, Bssid = MacAddress.FromBytes([0, 1, 2, 3, 4, last]) };

        history.Observe(Info("A", 1));
        history.Observe(Info("A", 1));
        Assert.Empty(history.Get("a"));
        history.Observe(Info("A", 2));
        history.Observe(new WirelessInfo { AdapterId = "a" });
        history.Observe(Info("B", 3));

        Assert.Equal([WirelessEventKind.NetworkChanged, WirelessEventKind.AccessPointChanged], history.Get("A").Select(e => e.Kind));
        for (var i = 0; i < 50; i++)
        {
            history.Add("a", WirelessEventKind.Connected);
        }

        Assert.Equal(20, history.Get("a").Count);
    }
}

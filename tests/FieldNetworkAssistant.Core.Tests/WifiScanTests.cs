using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;
using static FieldNetworkAssistant.Core.Tests.WifiBytes;

namespace FieldNetworkAssistant.Core.Tests;

public class WifiScanTests
{
    private static WifiAccessPoint Heard(int mhz, params byte[][] elements) => new()
    {
        Bssid = MacAddress.Parse("00:11:22:33:44:55"),
        FrequencyMhz = mhz,
        RssiDbm = -50,
        Privacy = true,
        Details = InformationElements.Parse(elements.SelectMany(e => e).ToArray(), mhz),
    };

    [Fact]
    public void A_Wi_Fi_4_network_with_40_MHz_is_decoded()
    {
        var a = Heard(2412, Ssid("Shop"), Element(3, 1), HtCapabilities(2), HtOperation(1, 1), Rsn([2]), Wps(true, "Maker\u0007", "R1"), BssLoad(300, 255));

        Assert.Equal(("Shop", 1, 40, 2422), (a.Ssid, a.Channel, a.WidthMhz, a.CenterMhz));
        Assert.Equal(("Wi-Fi 4 (n)", "WPA2-Personal", 300), (a.Generation, a.Security, a.MaxRateMbps!.Value));
        Assert.True(a.Details.Wps);
        Assert.True(a.Details.WpsSetupLocked);
        Assert.Equal(("Maker", "R1"), (a.Details.WpsManufacturer, a.Details.WpsModel));
        Assert.Equal((300, 100), (a.Details.Stations, a.Details.ChannelBusyPercent));
        Assert.Equal(["PSK"], a.Details.Authentication);
        Assert.Equal(["CCMP-128"], a.Details.Ciphers);
    }

    [Theory]
    [InlineData(1, 42, 0, 80, 5210)]
    [InlineData(1, 42, 50, 160, 5250)]
    [InlineData(1, 42, 155, 80, 5210)]
    [InlineData(2, 50, 0, 160, 5250)]
    [InlineData(0, 0, 0, 20, 5180)]
    [InlineData(1, 155, 0, 20, 5180)]
    public void Wi_Fi_5_widths_are_read_and_blocks_away_from_the_primary_channel_ignored(int mode, int first, int second, int width, int center)
    {
        var a = Heard(5180, VhtCapabilities(2), VhtOperation(mode, first, second), Rsn([2]));

        Assert.Equal((width, center), (a.WidthMhz, a.CenterMhz));
        Assert.Equal("Wi-Fi 5 (ac)", a.Generation);
    }

    [Fact]
    public void Wi_Fi_6E_and_7_in_the_6_GHz_band_are_decoded()
    {
        var six = Heard(5975, HeCapabilities(4), HeOperation6(5, 3, 7, 15), Rsn([8], [9], 0xC0));
        Assert.Equal((5, WifiBand.Band6, 160, 6025), (six.Channel, six.Band, six.WidthMhz, six.CenterMhz));
        Assert.Equal(("Wi-Fi 6E (ax)", "WPA3-Personal", 4804), (six.Generation, six.Security, six.MaxRateMbps!.Value));
        Assert.True(six.Details.PmfRequired);

        var seven = Heard(5975, HeCapabilities(2), HeOperation6(5, 3, 7, 15), EhtOperation(4, 15, 31), Rsn([8]));
        Assert.Equal(("Wi-Fi 7 (be)", 320, 6105), (seven.Generation, seven.WidthMhz, seven.CenterMhz));
        Assert.Equal(5765, seven.MaxRateMbps);
    }

    [Fact]
    public void Protection_is_named_from_the_announced_suites()
    {
        string Security(bool privacy, params byte[][] elements) => (Heard(2437, elements) with { Privacy = privacy }).Security;

        Assert.Equal("Open (no encryption)", Security(false));
        Assert.Equal("WEP", Security(true));
        Assert.Equal("WPA-Personal", Security(true, Wpa([2])));
        Assert.Equal("WPA/WPA2-Personal", Security(true, Wpa([2]), Rsn([2])));
        Assert.Equal("WPA2/WPA3-Personal", Security(true, Rsn([2, 8])));
        Assert.Equal("WPA3-Personal", Security(true, Rsn([8])));
        Assert.Equal("WPA2-Enterprise", Security(true, Rsn([1])));
        Assert.Equal("WPA3-Enterprise", Security(true, Rsn([5], capabilities: 0xC0)));
        Assert.Equal("WPA3-Enterprise 192-bit", Security(true, Rsn([12], [9], 0xC0)));
        Assert.Equal("WPA-Enterprise", Security(true, Wpa([1])));
        Assert.Equal("Enhanced Open (OWE)", Security(false, Rsn([18])));
        Assert.Equal("Protected (type not recognised)", Security(true, Rsn([200])));
        Assert.True((Heard(2437, Wpa([2]))).IsWeak);
        Assert.False((Heard(2437, Rsn([2]))).IsWeak);
    }

    [Fact]
    public void Damaged_elements_never_stop_the_decoder()
    {
        // An element longer than the data, short bodies and counts that point past the end.
        Assert.Null(InformationElements.Parse([0, 200, 65], 2412).Ssid);
        InformationElements.Parse([45, 1, 0, 61, 1, 0, 192, 1, 1, 255, 1, 36, 255, 0, 48, 8, 1, 0, 0, 15, 172, 4, 255, 255], 2412);
        InformationElements.Parse(Element(221, 0x00, 0x50, 0xF2, 4, 0x10, 0x21, 0xFF, 0xFF, 1), 2412);

        var random = new Random(20261129);
        byte[][] ids = [[0], [3], [11], [45], [48], [61], [127], [191], [192], [221], [255]];
        for (var i = 0; i < 20_000; i++)
        {
            var data = new byte[random.Next(0, 120)];
            random.NextBytes(data);
            if (data.Length > 8)
            {
                // Aim at the elements that are looked into.
                data[0] = ids[random.Next(ids.Length)][0];
                data[1] = (byte)random.Next(0, data.Length - 1);
                if (data[0] == 221)
                {
                    (data[2], data[3], data[4], data[5]) = (0x00, 0x50, 0xF2, (byte)(random.Next(2) == 0 ? 1 : 4));
                }
                else if (data[0] == 255)
                {
                    data[2] = (byte)(random.Next(2) == 0 ? 36 : 106);
                }
            }

            var details = InformationElements.Parse(data, i % 2 == 0 ? 2437 : 5975);
            Assert.InRange(details.WidthMhz, 20, 320);
        }
    }

    [Fact]
    public void The_Windows_lists_are_decoded()
    {
        var heard = Office();
        Assert.Equal(6, heard.Count);
        var first = heard[0];
        Assert.Equal(("Site-Office", "00:11:22:33:44:01", -48, 36, 80), (first.Ssid, first.Bssid.ToString(), first.RssiDbm, first.Channel, first.WidthMhz));
        Assert.Equal((70, 100, 54, "US"), (first.Quality, first.BeaconInterval, first.LegacyMaxMbps, first.Details.Country));
        Assert.True(first.Details is { RadioMeasurement: true, TransitionManagement: true, FastTransition: true, PmfCapable: true, PmfRequired: false });
        Assert.Equal("Open (no encryption)", heard[3].Security);
        Assert.Equal("802.11g", heard[3].Generation);
        Assert.Null(heard[4].Ssid);

        var networks = OfficeNetworks();
        Assert.Equal(("Site-Office", true, true), (networks[0].Ssid, networks[0].IsConnected, networks[0].ProfileName == "Site-Office"));
        Assert.Equal("Guest network", networks[1].ProfileName);
        Assert.Null(networks[2].ProfileName);
    }

    [Fact]
    public void A_name_only_in_the_list_entry_is_used_and_elements_outside_the_data_are_ignored()
    {
        var data = BssList(("Only here", "00:11:22:33:44:55", -50, 2437, 0, []));
        Assert.Equal("Only here", Assert.Single(WlanData.ParseAccessPoints(data)).Ssid);

        // The offset of the elements points far outside the buffer.
        data[8 + 352 + 2] = 0x7F;
        data[8 + 356] = 40;
        Assert.Equal("Only here", Assert.Single(WlanData.ParseAccessPoints(data)).Ssid);

        Assert.Throws<InvalidDataException>(() => WlanData.ParseAccessPoints(data.AsSpan(0, 100)));
        Assert.Throws<InvalidDataException>(() => WlanData.ParseNetworks(NetworkList(("a", "a", 2, 1)).AsSpan(0, 300)));
    }

    [Fact]
    public void The_least_crowded_channel_is_recommended()
    {
        var heard = new[]
        {
            Heard(2412) with { RssiDbm = -40 },
            Heard(2437) with { RssiDbm = -75 },
            Heard(2422) with { RssiDbm = -60 },
        };
        var channels = ChannelAnalysis.Channels(WifiBand.Band2400, heard);

        Assert.Equal(13, channels.Count);
        Assert.Equal((2, -40), (channels[0].Networks, channels[0].StrongestDbm));
        Assert.Equal(0, channels[10].Networks);
        Assert.Equal(11, ChannelAnalysis.Recommend(channels)!.Channel);
        Assert.Equal([1, 6, 11], channels.Where(c => c.Recommendable).Select(c => c.Channel));

        // An 80 MHz block disturbs all four channels it covers.
        var wide = ChannelAnalysis.Channels(WifiBand.Band5, [Heard(5180, VhtOperation(1, 42, 0))]);
        Assert.Equal([36, 40, 44, 48], wide.Where(c => c.Networks > 0).Select(c => c.Channel));

        // Among equally free channels those without radar detection come first.
        var free = ChannelAnalysis.Recommend(wide)!;
        Assert.False(free.IsDfs);
        Assert.Equal(149, free.Channel);
        Assert.True(wide.Single(c => c.Channel == 100).IsDfs);
        Assert.Equal(15, ChannelAnalysis.Channels(WifiBand.Band6, []).Count);
    }

    private static WifiAccessPoint At(ulong address, int mhz, int rssi, string name, params byte[][] more) =>
        Heard(mhz, [Ssid(name), .. more]) with { Bssid = new MacAddress(address), RssiDbm = rssi };

    [Fact]
    public void The_own_network_is_not_counted_against_its_channel()
    {
        var mine = At(0x001122334401, 2412, -35, "Mine", BssLoad(5, 200));
        var heard = new[]
        {
            mine,
            At(0x021122334402, 2412, -36, "Mine-guest"),      // a second name of the same radio
            At(0x00AABBCCDDEE, 5180, -50, "Mine"),            // the same network on another band
            At(0x0000AA000001, 2437, -60, "Neighbour"),
            At(0x0000AA000002, 2462, -55, "Neighbour 2"),
        };
        var own = ChannelAnalysis.OwnNetwork(heard, mine.Bssid);
        Assert.Equal(3, own.Count);

        var advice = ChannelAnalysis.Advise(WifiBand.Band2400, heard, own, mine.Bssid)!;
        Assert.Equal((1, ChannelQuality.Clean, 0), (advice.Best.Channel, advice.Best.Quality, advice.Best.Networks));
        Assert.Equal(1, advice.Current!.Channel);
        Assert.True(advice.KeepCurrent);

        // Counted as a neighbour, the own network would make its channel the worst.
        var counted = ChannelAnalysis.Advise(WifiBand.Band2400, heard, [])!;
        Assert.NotEqual(1, counted.Best.Channel);
        Assert.Null(counted.Current);

        // Chosen by name instead of by the connection.
        Assert.Equal(2, ChannelAnalysis.OwnNetwork(heard, null, "Mine").Count);

        // A neighbour takes the own channel over: another one is proposed.
        var crowded = heard.Append(At(0x0000AA000003, 2412, -45, "Loud")).ToList();
        var move = ChannelAnalysis.Advise(WifiBand.Band2400, crowded, ChannelAnalysis.OwnNetwork(crowded, mine.Bssid), mine.Bssid)!;
        Assert.False(move.KeepCurrent);
        Assert.NotEqual(1, move.Best.Channel);
        Assert.Equal(ChannelQuality.Busy, move.Current!.Quality);
    }

    [Fact]
    public void Strength_overlap_and_airtime_decide_how_disturbed_a_channel_is()
    {
        double Score(int channel, params WifiAccessPoint[] heard) => ChannelAnalysis.Channels(WifiBand.Band2400, heard).Single(c => c.Channel == channel).Score;

        // Nothing at -90 dBm, fully at -50 dBm.
        Assert.Equal(0, Score(6, At(1, 2437, -90, "a")));
        Assert.Equal(0.5, Score(6, At(1, 2437, -70, "a")));
        Assert.Equal(1, Score(6, At(1, 2437, -30, "a")));

        // Partial overlap disturbs more than sharing the channel.
        Assert.True(Score(6, At(1, 2432, -70, "a")) > Score(6, At(1, 2437, -70, "a")));

        // Busy airtime of a neighbour on the channel counts.
        Assert.Equal(1, Score(6, At(1, 2437, -70, "a", BssLoad(3, 255))));
    }

    [Fact]
    public void In_5_GHz_a_channel_with_a_clean_wide_block_is_preferred()
    {
        var channels = ChannelAnalysis.Channels(WifiBand.Band5, [At(1, 5180, -60, "a")]);

        // 40 is free itself but shares the 80 MHz block with the neighbour on 36.
        Assert.Equal(40, channels.Single(c => c.Channel == 44).CleanWidthMhz);
        Assert.Equal(20, channels.Single(c => c.Channel == 40).CleanWidthMhz);
        Assert.Equal(80, channels.Single(c => c.Channel == 149).CleanWidthMhz);
        Assert.Equal(20, channels.Single(c => c.Channel == 165).CleanWidthMhz);
        var best = ChannelAnalysis.Recommend(channels)!;
        Assert.Equal((149, 80, false), (best.Channel, best.CleanWidthMhz, best.IsDfs));
        Assert.Equal(80, ChannelAnalysis.Recommend(ChannelAnalysis.Channels(WifiBand.Band6, []))!.CleanWidthMhz);
    }

    [Fact]
    public void The_survey_keeps_history_names_and_missing_networks()
    {
        var survey = new WifiSurvey();
        var time = DateTimeOffset.UnixEpoch;
        WifiScanResult Result(params WifiAccessPoint[] heard) => new() { AdapterId = "a", Time = time = time.AddSeconds(5), AccessPoints = heard };

        var named = Heard(2437, Ssid("Hidden office"));
        var other = Heard(5180) with { Bssid = MacAddress.Parse("00:11:22:33:44:66"), RssiDbm = -70 };
        survey.Add(Result(named, other, other));
        survey.Add(Result(named with { RssiDbm = -60, Details = BeaconDetails.Empty }));
        survey.Add(new WifiScanResult { AdapterId = "a", Problem = "busy" });
        survey.Add(new WifiScanResult { AdapterId = "a", LocationDenied = true });

        Assert.Equal((2, 2), (survey.Scans, survey.Entries.Count));
        var kept = survey.Entries.Single(e => e.Latest.Bssid == named.Bssid);
        Assert.Equal(("Hidden office", -60, true), (kept.Latest.Ssid, kept.Latest.RssiDbm, kept.HeardNow));
        Assert.Equal((-50, -60), (kept.Strongest, kept.Weakest));
        var gone = survey.Entries.Single(e => e.Latest.Bssid == other.Bssid);
        Assert.False(gone.HeardNow);
        Assert.Equal([-70, null], gone.History.Select(s => s.RssiDbm));

        for (var i = 0; i < WifiSurvey.Capacity + 5; i++)
        {
            survey.Add(Result(named));
        }

        Assert.Equal(WifiSurvey.Capacity, kept.History.Count);
        survey.Clear();
        Assert.Empty(survey.Entries);
        Assert.Null(survey.Last);
    }
}

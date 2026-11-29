using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Wireless;

/// <summary>The signal of an access point in one scan; null when it was not heard.</summary>
public readonly record struct SignalSample(DateTimeOffset Time, int? RssiDbm);

public sealed class SurveyEntry(WifiAccessPoint first, DateTimeOffset time)
{
    private readonly List<SignalSample> _history = [];

    /// <summary>The most recent description of the access point.</summary>
    public WifiAccessPoint Latest { get; internal set; } = first;

    public DateTimeOffset FirstSeen { get; } = time;

    public DateTimeOffset LastSeen { get; internal set; } = time;

    public bool HeardNow { get; internal set; } = true;

    public IReadOnlyList<SignalSample> History => _history;

    public int? Strongest => _history.Max(s => s.RssiDbm);

    public int? Weakest => _history.Min(s => s.RssiDbm);

    internal void Add(SignalSample sample)
    {
        _history.Add(sample);
        if (_history.Count > WifiSurvey.Capacity)
        {
            _history.RemoveRange(0, _history.Count - WifiSurvey.Capacity);
        }
    }
}

/// <summary>What successive scans have heard, kept in memory only.</summary>
public sealed class WifiSurvey
{
    /// <summary>Samples kept per access point: an hour at one scan every five seconds.</summary>
    public const int Capacity = 720;

    private const int MaxEntries = 2048;

    private readonly Dictionary<(MacAddress, int), SurveyEntry> _entries = [];

    public IReadOnlyCollection<SurveyEntry> Entries => _entries.Values;

    public int Scans { get; private set; }

    public WifiScanResult? Last { get; private set; }

    /// <summary>An access point is identified by its address and band: some radios reuse one address on two bands.</summary>
    public static (MacAddress, int) Key(WifiAccessPoint accessPoint) => (accessPoint.Bssid, (int)accessPoint.Band);

    public void Add(WifiScanResult result)
    {
        // A failed scan says nothing about which access points are there.
        if (!result.Succeeded)
        {
            return;
        }

        Scans++;
        Last = result;
        var heard = new HashSet<(MacAddress, int)>();
        foreach (var accessPoint in result.AccessPoints)
        {
            var key = Key(accessPoint);
            if (!heard.Add(key))
            {
                continue;
            }

            if (!_entries.TryGetValue(key, out var entry))
            {
                if (_entries.Count >= MaxEntries)
                {
                    continue;
                }

                _entries[key] = entry = new SurveyEntry(accessPoint, result.Time);
            }
            else
            {
                // A name learned once stays: hidden networks reveal it only in some answers.
                entry.Latest = accessPoint.Ssid is null && entry.Latest.Ssid is { } name
                    ? accessPoint with { Details = accessPoint.Details with { Ssid = name } }
                    : accessPoint;
                entry.LastSeen = result.Time;
                entry.HeardNow = true;
            }

            entry.Add(new SignalSample(result.Time, accessPoint.RssiDbm));
        }

        foreach (var (key, entry) in _entries)
        {
            if (!heard.Contains(key))
            {
                entry.HeardNow = false;
                entry.Add(new SignalSample(result.Time, null));
            }
        }
    }

    public void Clear()
    {
        _entries.Clear();
        Scans = 0;
        Last = null;
    }
}

public enum ChannelQuality
{
    /// <summary>No neighbour that matters.</summary>
    Clean,
    Good,
    Busy,
}

/// <summary>How disturbed a channel is by other networks, judged by what their access points announce.</summary>
/// <param name="Networks">Neighbouring access points whose block overlaps the channel.</param>
/// <param name="CleanWidthMhz">The widest standard block around the channel that is clean as a whole.</param>
public sealed record ChannelLoad(
    int Channel,
    int FrequencyMhz,
    bool IsDfs,
    bool Recommendable,
    int Networks,
    int? StrongestDbm,
    double Score,
    ChannelQuality Quality,
    int CleanWidthMhz = 20);

/// <summary>The advice for one band.</summary>
/// <param name="AnyHeard">Whether anything at all, own network included, was heard in the band.</param>
/// <param name="Current">The channel of the user's own network in this band, as it looks without that network.</param>
/// <param name="KeepCurrent">The own channel is practically as good as the best one.</param>
public sealed record ChannelAdvice(WifiBand Band, bool AnyHeard, ChannelLoad Best, ChannelLoad? Current, bool KeepCurrent);

/// <summary>
/// Chooses channels the way site survey tools do, from the beacons heard at this place:
/// <list type="bullet">
/// <item>the user's own network is left out, or its channel would always look the worst;</item>
/// <item>a neighbour counts by its strength, from nothing at -90 dBm to fully at -50 dBm (the scale Cisco uses for
/// interference);</item>
/// <item>a neighbour on the same primary channel takes turns with us, one that overlaps partly only disturbs, so it
/// counts more;</item>
/// <item>airtime a neighbour on the channel reports as busy adds to it, fully from 30 percent;</item>
/// <item>in 2.4 GHz only channels 1, 6 and 11 are proposed.</item>
/// </list>
/// It does not measure noise from other equipment or what clients elsewhere hear.
/// </summary>
public static class ChannelAnalysis
{
    private const double CleanBelow = 0.15;
    private const double BusyFrom = 0.8;

    /// <summary>A difference in score too small to be worth changing the channel for.</summary>
    private const double Indifferent = 0.2;

    private static readonly int[] Channels2400 = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
    private static readonly int[] Channels5 = [36, 40, 44, 48, 52, 56, 60, 64, 100, 104, 108, 112, 116, 120, 124, 128, 132, 136, 140, 144, 149, 153, 157, 161, 165];

    /// <summary>The preferred scanning channels, where 6 GHz access points are normally placed.</summary>
    private static readonly int[] Channels6 = [5, 21, 37, 53, 69, 85, 101, 117, 133, 149, 165, 181, 197, 213, 229];

    /// <summary>
    /// The access points that belong to the user's network: those with its name, and further names sent by the radio
    /// the computer is connected to (their addresses differ only in the last byte and the "local" bit).
    /// </summary>
    public static IReadOnlyList<WifiAccessPoint> OwnNetwork(IReadOnlyCollection<WifiAccessPoint> heard, MacAddress? connected, string? name = null)
    {
        var radio = heard.FirstOrDefault(a => a.Bssid == connected);
        name ??= radio?.Ssid;
        const ulong SameRadio = 0xFDFF_FFFF_FF00;
        return heard.Where(a =>
                (name is not null && a.Ssid == name)
                || (radio is not null && a.FrequencyMhz == radio.FrequencyMhz && (a.Bssid.Value & SameRadio) == (radio.Bssid.Value & SameRadio)))
            .ToList();
    }

    /// <param name="neighbours">The access points to count; leave the own network out.</param>
    public static IReadOnlyList<ChannelLoad> Channels(WifiBand band, IEnumerable<WifiAccessPoint> neighbours)
    {
        var channels = band switch
        {
            WifiBand.Band2400 => Channels2400,
            WifiBand.Band5 => Channels5,
            WifiBand.Band6 => Channels6,
            _ => [],
        };
        var heard = neighbours.Where(a => a.Band == band).ToList();
        return channels.Select(channel => Load(band, channel, heard)).ToList();
    }

    /// <summary>
    /// The least disturbed channel that may be proposed. Among equals: a wider clean block, then no radar detection
    /// (DFS), then the lower number.
    /// </summary>
    public static ChannelLoad? Recommend(IReadOnlyList<ChannelLoad> channels) => channels
        .Where(c => c.Recommendable)
        .OrderBy(c => Math.Round(c.Score, 1))
        .ThenByDescending(c => c.CleanWidthMhz)
        .ThenBy(c => c.IsDfs)
        .ThenBy(c => c.Channel)
        .FirstOrDefault();

    /// <param name="heard">Everything heard, the own network included.</param>
    /// <param name="own">The access points of the own network, from <see cref="OwnNetwork"/>.</param>
    /// <param name="connected">The access point in use, whose channel is the current one.</param>
    public static ChannelAdvice? Advise(WifiBand band, IReadOnlyCollection<WifiAccessPoint> heard, IReadOnlyCollection<WifiAccessPoint> own, MacAddress? connected = null)
    {
        var neighbours = heard.Except(own).Where(a => a.Band == band).ToList();
        var channels = Channels(band, neighbours);
        if (Recommend(channels) is not { } best)
        {
            return null;
        }

        var mine = own.Where(a => a.Band == band).OrderByDescending(a => a.Bssid == connected).ThenByDescending(a => a.RssiDbm).FirstOrDefault();
        var current = mine?.Channel is { } number ? Load(band, number, neighbours) : null;
        return new ChannelAdvice(
            band,
            heard.Any(a => a.Band == band),
            best,
            current,
            current is not null && current.Score <= best.Score + Indifferent);
    }

    private static int Frequency(WifiBand band, int channel) => band switch
    {
        WifiBand.Band2400 => 2407 + (channel * 5),
        WifiBand.Band5 => 5000 + (channel * 5),
        _ => 5950 + (channel * 5),
    };

    private static ChannelLoad Load(WifiBand band, int channel, IReadOnlyList<WifiAccessPoint> neighbours)
    {
        var frequency = Frequency(band, channel);
        var overlapping = neighbours.Select(a => (AccessPoint: a, Share: Overlap(a, frequency))).Where(x => x.Share > 0).ToList();
        var score = Score(band, channel, neighbours);
        return new ChannelLoad(
            channel,
            frequency,
            IsDfs: band == WifiBand.Band5 && channel is >= 52 and <= 144,
            // In 2.4 GHz only 1, 6 and 11 do not disturb each other.
            Recommendable: band != WifiBand.Band2400 || channel is 1 or 6 or 11,
            overlapping.Count,
            overlapping.Count == 0 ? null : overlapping.Max(x => x.AccessPoint.RssiDbm),
            Math.Round(score, 2),
            score < CleanBelow ? ChannelQuality.Clean : score < BusyFrom ? ChannelQuality.Good : ChannelQuality.Busy,
            CleanWidth(band, channel, neighbours));
    }

    private static double Score(WifiBand band, int channel, IReadOnlyList<WifiAccessPoint> neighbours)
    {
        var frequency = Frequency(band, channel);
        var total = 0.0;
        var airtime = 0.0;
        foreach (var neighbour in neighbours)
        {
            var share = Overlap(neighbour, frequency);
            if (share <= 0)
            {
                continue;
            }

            var strength = Math.Clamp((neighbour.RssiDbm + 90) / 40.0, 0, 1);
            var sameChannel = neighbour.Channel == channel;
            total += share * strength * (sameChannel ? 1 : band == WifiBand.Band2400 ? 2 : 1.5);
            if (sameChannel && strength > 0 && neighbour.Details.ChannelBusyPercent is { } busy)
            {
                airtime = Math.Max(airtime, Math.Clamp(busy / 30.0, 0, 1) * 0.5);
            }
        }

        return total + airtime;
    }

    /// <summary>80, 40 or 20 MHz: the standard blocks of 5 and 6 GHz around a channel that are clean throughout.</summary>
    private static int CleanWidth(WifiBand band, int channel, IReadOnlyList<WifiAccessPoint> neighbours)
    {
        if (band == WifiBand.Band2400 || (band == WifiBand.Band5 && channel == 165))
        {
            return 20;
        }

        // Blocks start at fixed channels: 36, 52, 100, 116, 132, 149 in 5 GHz, every sixteenth from 1 in 6 GHz.
        var first = band == WifiBand.Band6 ? 1 : channel >= 149 ? 149 : channel >= 100 ? 100 : 36;
        foreach (var width in new[] { 80, 40 })
        {
            var count = width / 20;
            var start = first + ((channel - first) / (count * 4) * (count * 4));
            if (Enumerable.Range(0, count).All(i => Score(band, start + (i * 4), neighbours) < CleanBelow))
            {
                return width;
            }
        }

        return 20;
    }

    /// <summary>The share of a 20 MHz channel that the block of an access point covers.</summary>
    private static double Overlap(WifiAccessPoint accessPoint, int channelMhz)
    {
        var half = accessPoint.WidthMhz / 2.0;
        var low = Math.Max(accessPoint.CenterMhz - half, channelMhz - 10);
        var high = Math.Min(accessPoint.CenterMhz + half, channelMhz + 10);
        return Math.Max(0, high - low) / 20;
    }
}

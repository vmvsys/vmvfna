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

/// <summary>How crowded a channel is, judged by what the access points announce.</summary>
public sealed record ChannelLoad(int Channel, int FrequencyMhz, bool IsDfs, bool Recommendable, int Networks, int? StrongestDbm, double Score);

/// <summary>
/// An estimate from the beacons heard at this place: how many networks overlap a channel and how strong they are.
/// It does not measure traffic, non Wi-Fi interference, or what clients elsewhere hear.
/// </summary>
public static class ChannelAnalysis
{
    private static readonly int[] Channels2400 = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13];
    private static readonly int[] Channels5 = [36, 40, 44, 48, 52, 56, 60, 64, 100, 104, 108, 112, 116, 120, 124, 128, 132, 136, 140, 144, 149, 153, 157, 161, 165];

    /// <summary>The preferred scanning channels, where 6 GHz access points are normally placed.</summary>
    private static readonly int[] Channels6 = [5, 21, 37, 53, 69, 85, 101, 117, 133, 149, 165, 181, 197, 213, 229];

    public static IReadOnlyList<ChannelLoad> Channels(WifiBand band, IEnumerable<WifiAccessPoint> accessPoints)
    {
        var (channels, baseMhz) = band switch
        {
            WifiBand.Band2400 => (Channels2400, 2407),
            WifiBand.Band5 => (Channels5, 5000),
            WifiBand.Band6 => (Channels6, 5950),
            _ => ([], 0),
        };
        var heard = accessPoints.Where(a => a.Band == band).ToList();
        return channels.Select(channel =>
        {
            var frequency = baseMhz + (channel * 5);
            var overlapping = heard
                .Select(a => (Share: Overlap(a, frequency), a.RssiDbm))
                .Where(x => x.Share > 0)
                .ToList();
            return new ChannelLoad(
                channel,
                frequency,
                IsDfs: band == WifiBand.Band5 && channel is >= 52 and <= 144,
                // In 2.4 GHz only 1, 6 and 11 do not disturb each other.
                Recommendable: band != WifiBand.Band2400 || channel is 1 or 6 or 11,
                overlapping.Count,
                overlapping.Count == 0 ? null : overlapping.Max(x => x.RssiDbm),
                Math.Round(overlapping.Sum(x => x.Share * Weight(x.RssiDbm)), 1));
        }).ToList();
    }

    /// <summary>The least loaded recommendable channel; among equals one without radar detection (DFS).</summary>
    public static ChannelLoad? Recommend(IReadOnlyList<ChannelLoad> channels) => channels
        .Where(c => c.Recommendable)
        .OrderBy(c => c.Score)
        .ThenBy(c => c.IsDfs)
        .ThenBy(c => c.Channel)
        .FirstOrDefault();

    /// <summary>The share of a 20 MHz channel that the block of an access point covers.</summary>
    private static double Overlap(WifiAccessPoint accessPoint, int channelMhz)
    {
        var half = accessPoint.WidthMhz / 2.0;
        var low = Math.Max(accessPoint.CenterMhz - half, channelMhz - 10);
        var high = Math.Min(accessPoint.CenterMhz + half, channelMhz + 10);
        return Math.Max(0, high - low) / 20;
    }

    /// <summary>1 for a barely audible network, about 6 for one next to the computer.</summary>
    private static double Weight(int rssiDbm) => Math.Clamp((rssiDbm + 100) / 10.0, 0.5, 8);
}

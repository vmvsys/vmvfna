using System.Globalization;

namespace FieldNetworkAssistant.Core.Rtsp;

public sealed record SdpFormat(int PayloadType, string Codec, int? ClockRate, int? Channels, string? Parameters);

public sealed record SdpMedia
{
    /// <summary>"video", "audio", "application"...</summary>
    public required string Kind { get; init; }

    public int Port { get; init; }

    public string Protocol { get; init; } = string.Empty;

    public IReadOnlyList<SdpFormat> Formats { get; init; } = [];

    public string? Control { get; init; }

    /// <summary>"sendonly" and similar, when stated.</summary>
    public string? Direction { get; init; }

    public string? FrameRate { get; init; }

    public string? Dimensions { get; init; }

    /// <summary>For example "video: H264 90000 Hz".</summary>
    public string Summary
    {
        get
        {
            var codecs = Formats.Select(f => f.Codec
                + (f.ClockRate is { } rate ? string.Create(CultureInfo.InvariantCulture, $" {rate} Hz") : string.Empty)
                + (f.Channels is > 1 ? string.Create(CultureInfo.InvariantCulture, $" x{f.Channels}") : string.Empty));
            var size = Dimensions is null ? string.Empty : $", {Dimensions}";
            var rateText = FrameRate is null ? string.Empty : $", {FrameRate} fps";
            return $"{Kind}: {string.Join(", ", codecs)}{size}{rateText}";
        }
    }
}

public sealed record SdpDescription(string? SessionName, string? SessionControl, IReadOnlyList<SdpMedia> Media);

/// <summary>The parts of a session description (RFC 8866) that tell what a stream contains.</summary>
public static class SdpParser
{
    private const int MaxMedia = 16;

    // Static payload types of the RTP audio/video profile (RFC 3551) that cameras still use without rtpmap.
    private static readonly Dictionary<int, (string Codec, int Clock)> Static = new()
    {
        [0] = ("PCMU", 8000), [3] = ("GSM", 8000), [4] = ("G723", 8000), [8] = ("PCMA", 8000), [9] = ("G722", 8000),
        [14] = ("MPA", 90000), [26] = ("JPEG", 90000), [31] = ("H261", 90000), [32] = ("MPV", 90000), [33] = ("MP2T", 90000), [34] = ("H263", 90000),
    };

    /// <summary>Returns null when the text is not a session description.</summary>
    public static SdpDescription? Parse(string? text)
    {
        var lines = (text ?? string.Empty).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length >= 2 && l[1] == '=').ToList();
        if (lines.Count == 0 || !lines[0].StartsWith("v=", StringComparison.Ordinal))
        {
            return null;
        }

        string? name = null;
        string? sessionControl = null;
        var media = new List<SdpMedia>();
        var maps = new Dictionary<int, (string Codec, int? Clock, int? Channels)>();
        var parameters = new Dictionary<int, string>();
        var payloads = new List<int>();
        SdpMedia? current = null;

        void Finish()
        {
            if (current is null || media.Count >= MaxMedia)
            {
                return;
            }

            var formats = payloads.Select(p =>
            {
                var (codec, clock, channels) = maps.TryGetValue(p, out var map) ? map
                    : Static.TryGetValue(p, out var known) ? (known.Codec, known.Clock, null)
                    : (string.Create(CultureInfo.InvariantCulture, $"payload {p}"), null, null);
                return new SdpFormat(p, codec, clock, channels, parameters.GetValueOrDefault(p));
            }).ToList();
            media.Add(current with { Formats = formats });
        }

        foreach (var line in lines)
        {
            var value = Clean(line[2..]);
            switch (line[0])
            {
                case 's':
                    name = value is "-" or "" ? null : value;
                    break;
                case 'm':
                    Finish();
                    maps.Clear();
                    parameters.Clear();
                    payloads.Clear();
                    var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3)
                    {
                        current = null;
                        break;
                    }

                    payloads.AddRange(parts.Skip(3).Select(p => Number(p) ?? -1).Where(p => p is >= 0 and < 128).Take(16));
                    current = new SdpMedia { Kind = parts[0], Port = Number(parts[1].Split('/')[0]) ?? 0, Protocol = parts[2] };
                    break;
                case 'a':
                    var colon = value.IndexOf(':');
                    var attribute = colon < 0 ? value : value[..colon];
                    var body = colon < 0 ? string.Empty : value[(colon + 1)..].Trim();
                    switch (attribute)
                    {
                        case "control" when current is null:
                            sessionControl = body;
                            break;
                        case "control":
                            current = current with { Control = body };
                            break;
                        case "rtpmap" when current is not null:
                            var map = body.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                            if (map.Length == 2 && Number(map[0]) is { } type)
                            {
                                var encoding = map[1].Split('/');
                                maps[type] = (encoding[0], encoding.Length > 1 ? Number(encoding[1]) : null, encoding.Length > 2 ? Number(encoding[2]) : null);
                            }

                            break;
                        case "fmtp" when current is not null:
                            var fmtp = body.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                            if (fmtp.Length == 2 && Number(fmtp[0]) is { } payload)
                            {
                                parameters[payload] = fmtp[1];
                            }

                            break;
                        case "framerate" when current is not null:
                            current = current with { FrameRate = body };
                            break;
                        case "x-dimensions" when current is not null:
                            current = current with { Dimensions = body.Replace(',', 'x') };
                            break;
                        case "sendonly" or "recvonly" or "sendrecv" or "inactive" when current is not null:
                            current = current with { Direction = attribute };
                            break;
                    }

                    break;
            }
        }

        Finish();
        return new SdpDescription(name, sessionControl, media);
    }

    private static int? Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string Clean(string text) =>
        new string(text.Where(c => !char.IsControl(c)).Take(1024).ToArray()).Trim();
}

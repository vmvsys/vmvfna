using System.Globalization;
using System.Text;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Capture;

public enum CaptureProtocol
{
    Any,
    Arp,
    Icmp,
    Tcp,
    Udp,
}

/// <summary>What the user asked to record, and the limits that end the recording by themselves.</summary>
public sealed record CaptureRequest
{
    public const int MaxSeconds = 3600;
    public const int MaxMegabytes = 1024;
    public const int MaxPacketCount = 1_000_000;

    /// <summary>The identifier Windows gives the adapter ("{GUID}").</summary>
    public required string AdapterId { get; init; }

    public string AdapterName { get; init; } = string.Empty;

    public MacAddress? AdapterMac { get; init; }

    /// <summary>Where the capture file is written.</summary>
    public required string OutputPath { get; init; }

    /// <summary>A filter in the language of libpcap, for capture methods that accept it. Replaces the simple filter.</summary>
    public string Bpf { get; init; } = string.Empty;

    public CaptureProtocol Protocol { get; init; }

    public Ipv4Address? Host { get; init; }

    public int? Port { get; init; }

    public int? Vlan { get; init; }

    /// <summary>Only LLDP and CDP announcements.</summary>
    public bool NeighborsOnly { get; init; }

    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromSeconds(60);

    public int MaxPackets { get; init; } = 100_000;

    public int MaxFileMegabytes { get; init; } = 100;

    /// <summary>Bytes kept of each packet; 0 keeps all of it.</summary>
    public int SnapLength { get; init; }

    public bool Promiscuous { get; init; } = true;

    public string? Problem() =>
        string.IsNullOrWhiteSpace(AdapterId) ? L.T("Choose a network interface.")
        : string.IsNullOrWhiteSpace(OutputPath) ? L.T("Choose where to save the capture.")
        : MaxDuration < TimeSpan.FromSeconds(1) || MaxDuration > TimeSpan.FromSeconds(MaxSeconds) ? L.F("The duration limit is from 1 to {0} seconds.", MaxSeconds)
        : MaxPackets is < 1 or > MaxPacketCount ? L.F("The packet limit is from 1 to {0}.", MaxPacketCount)
        : MaxFileMegabytes is < 1 or > MaxMegabytes ? L.F("The file size limit is from 1 to {0} MB.", MaxMegabytes)
        : SnapLength is not (0 or (>= 64 and <= 65535)) ? L.T("Keep either whole packets (0) or 64 to 65535 bytes of each.")
        : Port is < 1 or > 65535 ? L.T("The port must be a number from 1 to 65535.")
        : Vlan is < 1 or > 4094 ? L.T("A VLAN number is from 1 to 4094.")
        : Port is not null && Protocol is CaptureProtocol.Arp or CaptureProtocol.Icmp ? L.T("ARP and ICMP have no ports.")
        : Bpf.Length > 2000 || Bpf.Any(char.IsControl) ? L.T("The filter expression is too long or has control characters.")
        : null;

    /// <summary>The libpcap expression that stands for this request.</summary>
    public string Expression()
    {
        if (NeighborsOnly)
        {
            return "ether proto 0x88cc or ether dst 01:00:0c:cc:cc:cc";
        }

        if (!string.IsNullOrWhiteSpace(Bpf))
        {
            return Bpf.Trim();
        }

        var parts = new List<string>();
        if (Protocol != CaptureProtocol.Any)
        {
            parts.Add(Protocol.ToString().ToLowerInvariant());
        }

        if (Host is { } host)
        {
            parts.Add("host " + host);
        }

        if (Port is { } port)
        {
            parts.Add("port " + port.ToString(CultureInfo.InvariantCulture));
        }

        var text = string.Join(" and ", parts);

        // "vlan" shifts the offsets of everything after it, so it comes first.
        return Vlan is { } vlan ? $"vlan {vlan.ToString(CultureInfo.InvariantCulture)}{(text.Length > 0 ? " and " + text : string.Empty)}" : text;
    }
}

public enum CaptureStop
{
    Running,
    User,
    Duration,
    Packets,
    Size,
    Error,
}

/// <param name="Packets">Null when the method cannot count while it records.</param>
/// <param name="Dropped">Packets the capture method reports as lost.</param>
/// <param name="NoLiveView">The method should show packets while they arrive but cannot on this computer.</param>
public sealed record CaptureStatus(CaptureStop Stop, TimeSpan Elapsed, long? Packets = null, long? Bytes = null, long? Dropped = null, string? Problem = null, bool NoLiveView = false)
{
    public bool IsRunning => Stop == CaptureStop.Running;

    public static string Describe(CaptureStop stop) => stop switch
    {
        CaptureStop.Running => L.T("Capturing"),
        CaptureStop.User => L.T("Stopped"),
        CaptureStop.Duration => L.T("Stopped: the duration limit was reached"),
        CaptureStop.Packets => L.T("Stopped: the packet limit was reached"),
        CaptureStop.Size => L.T("Stopped: the file size limit was reached"),
        _ => L.T("Stopped by an error"),
    };
}

/// <param name="Hint">What to do when the method cannot be used.</param>
public sealed record CaptureAvailability(bool IsAvailable, string Detail, string? Hint = null);

/// <summary>A recording in progress. Disposing it stops the recording.</summary>
public interface ICaptureRun : IAsyncDisposable
{
    CaptureStatus Status { get; }

    /// <summary>The packets that arrived since the last call; empty where there is no live view.</summary>
    IReadOnlyList<CapturedPacket> TakeNew();

    /// <summary>Stops and completes the capture file.</summary>
    Task<CaptureStatus> StopAsync();
}

/// <summary>A way of recording packets. Nothing is recorded until <see cref="StartAsync"/> is called.</summary>
public interface ICaptureBackend
{
    string Id { get; }

    string Name { get; }

    /// <summary>The packets given while recording are the complete capture; otherwise the file is read afterwards.</summary>
    bool IsLive { get; }

    /// <summary>Free filter expressions are accepted; otherwise only protocol, address, port and VLAN.</summary>
    bool SupportsExpressions { get; }

    /// <summary>Starting asks for administrator rights.</summary>
    bool NeedsElevation { get; }

    /// <summary>The extension of the files it writes, with the dot.</summary>
    string FileExtension { get; }

    Task<CaptureAvailability> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Why the filter of a request cannot be used, or null.</summary>
    string? ValidateFilter(CaptureRequest request);

    /// <exception cref="CaptureException">The recording could not be started.</exception>
    Task<ICaptureRun> StartAsync(CaptureRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A problem to show to the user as it is.</summary>
public sealed class CaptureException(string message) : Exception(message);

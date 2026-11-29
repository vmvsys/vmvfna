using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;

namespace FieldNetworkAssistant.Core.Ssdp;

/// <summary>One answer to a search. Everything in it is what the device says about itself.</summary>
public sealed record SsdpAnswer(string? Location, string? Server, string? SearchTarget, string? Usn);

/// <summary>A service announcement of a device: all answers from one address with one description address.</summary>
public sealed record SsdpDevice
{
    /// <summary>Address the answers came from.</summary>
    public required Ipv4Address Address { get; init; }

    public string? Location { get; init; }

    public string? Server { get; init; }

    public IReadOnlyList<string> SearchTargets { get; init; } = [];

    public IReadOnlyList<string> Usns { get; init; } = [];

    public DateTimeOffset Discovered { get; init; }

    public string Key => $"{Address}|{Location}";

    /// <summary>
    /// The description address, only when it is plain HTTP(S) on the address that answered. Others are shown but
    /// never contacted.
    /// </summary>
    public string? DescriptionUrl => Location is { } location && OnvifClient.IsOnDevice(location, Address) ? location : null;

    /// <summary>Short names such as "InternetGatewayDevice" from the announced device types.</summary>
    public IReadOnlyList<string> DeviceTypes => SearchTargets.Select(TypeName).Where(t => t is not null).Select(t => t!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>"urn:schemas-upnp-org:device:Printer:1" becomes "Printer"; null for other texts.</summary>
    public static string? TypeName(string? urn)
    {
        const string Marker = ":device:";
        var start = urn?.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) ?? -1;
        if (start < 0)
        {
            return null;
        }

        var name = urn![(start + Marker.Length)..].Split(':')[0];
        return name.Length is > 0 and <= 128 ? name : null;
    }
}

public sealed record SsdpOptions
{
    public const string MulticastAddress = "239.255.255.250";
    public const int Port = 1900;

    /// <summary>Address of the chosen interface; the search leaves through it.</summary>
    public required Ipv4Address Source { get; init; }

    /// <summary>The multicast group, or one device for a directed search.</summary>
    public IPEndPoint Destination { get; init; } = new(IPAddress.Parse(MulticastAddress), Port);

    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>UDP may lose a datagram, so the search is repeated.</summary>
    public int Repeats { get; init; } = 2;

    public TimeSpan RepeatDelay { get; init; } = TimeSpan.FromMilliseconds(500);
}

public sealed record SsdpSummary(IReadOnlyList<SsdpDevice> Devices, int Datagrams, int Ignored, TimeSpan Elapsed, bool Cancelled);

/// <summary>
/// Searches the local segment for UPnP devices with SSDP. Only answers to this search are collected: nothing listens
/// for announcements, and no firewall rule is created.
/// </summary>
public sealed class SsdpDiscovery(IAppLog? log = null)
{
    private const int MaxDevices = 1024;
    private const int MaxDatagrams = 20000;
    private const int MaxDatagramBytes = 8 * 1024;
    private const int MaxListed = 64;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public static byte[] BuildSearch(IPEndPoint destination)
    {
        var multicast = IsMulticast(destination);
        var text = new StringBuilder("M-SEARCH * HTTP/1.1\r\n")
            .Append("HOST: ").Append(destination).Append("\r\n")
            .Append("MAN: \"ssdp:discover\"\r\n");
        if (multicast)
        {
            // Devices spread their answers over this many seconds; a search sent to one device carries no MX.
            text.Append("MX: 2\r\n");
        }

        return Encoding.ASCII.GetBytes(text.Append("ST: ssdp:all\r\nUSER-AGENT: ").Append(BuildInfo.ProductName).Append("\r\n\r\n").ToString());
    }

    /// <summary>Reads a search answer; null for anything else, including announcements and other protocols.</summary>
    public static SsdpAnswer? Parse(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length is 0 or > MaxDatagramBytes)
        {
            return null;
        }

        var lines = Encoding.UTF8.GetString(datagram).Split('\n').Select(l => l.TrimEnd('\r')).Take(100).ToList();
        var status = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (status.Length < 2 || !status[0].StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase) || status[1] != "200")
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).TakeWhile(l => l.Length > 0))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers.TryAdd(line[..colon].Trim(), Clean(line[(colon + 1)..]));
            }
        }

        string? Value(string name) => headers.GetValueOrDefault(name) is { Length: > 0 } v ? v : null;
        var location = Value("LOCATION");
        if (location is not null && !(Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0))
        {
            location = null;
        }

        var answer = new SsdpAnswer(location, Value("SERVER"), Value("ST"), Value("USN"));
        return answer.SearchTarget is null && answer.Usn is null ? null : answer;
    }

    /// <summary>
    /// Sends the search and collects answers for the given time. Cancelling stops early and returns what was found.
    /// </summary>
    /// <param name="onDevice">Called for each new entry and again when later answers add information.</param>
    public async Task<SsdpSummary> SearchAsync(SsdpOptions options, Action<SsdpDevice>? onDevice = null, CancellationToken cancellationToken = default)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.ReceiveBufferSize = 1 << 20;
        socket.Bind(new IPEndPoint(options.Source.ToIPAddress(), 0));
        if (IsMulticast(options.Destination))
        {
            // A time to live of one keeps the search inside the local segment.
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, options.Source.GetBytes());
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
        }

        var devices = new Dictionary<string, SsdpDevice>(StringComparer.Ordinal);
        var clock = Stopwatch.StartNew();
        var datagrams = 0;
        var ignored = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Duration);
        var sending = SendAsync(socket, options, deadline.Token);
        var buffer = new byte[MaxDatagramBytes + 1];
        try
        {
            while (datagrams < MaxDatagrams)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), deadline.Token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    // Windows reports an ICMP "port unreachable" or an oversized datagram here; keep listening.
                    ignored++;
                    continue;
                }

                datagrams++;
                if (Parse(buffer.AsSpan(0, received.ReceivedBytes)) is not { } answer)
                {
                    ignored++;
                    continue;
                }

                var found = new SsdpDevice
                {
                    Address = Ipv4Address.FromIPAddress(((IPEndPoint)received.RemoteEndPoint).Address),
                    Location = answer.Location,
                    Server = answer.Server,
                    SearchTargets = answer.SearchTarget is null ? [] : [answer.SearchTarget],
                    Usns = answer.Usn is null ? [] : [answer.Usn],
                    Discovered = DateTimeOffset.Now,
                };
                if (devices.TryGetValue(found.Key, out var known))
                {
                    var merged = known with
                    {
                        Server = known.Server ?? found.Server,
                        SearchTargets = known.SearchTargets.Union(found.SearchTargets, StringComparer.OrdinalIgnoreCase).Take(MaxListed).ToList(),
                        Usns = known.Usns.Union(found.Usns, StringComparer.OrdinalIgnoreCase).Take(MaxListed).ToList(),
                    };
                    devices[found.Key] = merged;
                    if (merged.SearchTargets.Count != known.SearchTargets.Count || merged.Server != known.Server)
                    {
                        onDevice?.Invoke(merged);
                    }
                }
                else if (devices.Count < MaxDevices)
                {
                    devices[found.Key] = found;
                    onDevice?.Invoke(found);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The listening time ended, or the user pressed Stop.
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            await sending.ConfigureAwait(false);
        }

        _log.Info("SSDP search finished", ("source", options.Source), ("entries", devices.Count), ("datagrams", datagrams));
        return new SsdpSummary(devices.Values.OrderBy(d => d.Address).ThenBy(d => d.Location, StringComparer.Ordinal).ToList(), datagrams, ignored, clock.Elapsed, cancellationToken.IsCancellationRequested);
    }

    private async Task SendAsync(Socket socket, SsdpOptions options, CancellationToken cancellationToken)
    {
        var search = BuildSearch(options.Destination);
        try
        {
            for (var repeat = 0; repeat < Math.Max(1, options.Repeats); repeat++)
            {
                await socket.SendToAsync(search, SocketFlags.None, options.Destination, cancellationToken).ConfigureAwait(false);
                await Task.Delay(options.RepeatDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        catch (SocketException ex)
        {
            _log.Warn("An SSDP search could not be sent", ("source", options.Source), ("error", ex.SocketErrorCode));
            throw;
        }
    }

    private static bool IsMulticast(IPEndPoint endPoint) => endPoint.Address.GetAddressBytes()[0] is >= 224 and <= 239;

    private static string Clean(string text) => new string(text.Where(c => !char.IsControl(c)).Take(1024).ToArray()).Trim();
}

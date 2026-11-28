using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Onvif;

/// <summary>A device found by discovery. Everything except the responder address is self-reported.</summary>
public sealed record OnvifDevice
{
    /// <summary>Address the answer came from.</summary>
    public required Ipv4Address Address { get; init; }

    public string EndpointReference { get; init; } = string.Empty;

    public IReadOnlyList<string> XAddrs { get; init; } = [];

    public IReadOnlyList<string> Types { get; init; } = [];

    public IReadOnlyList<string> Scopes { get; init; } = [];

    public string? Name => WsDiscovery.ScopeValue(Scopes, "name");

    public string? Hardware => WsDiscovery.ScopeValue(Scopes, "hardware");

    public string? Location => WsDiscovery.ScopeValue(Scopes, "location");

    /// <summary>
    /// The device service on the address that answered. URLs that point somewhere else are listed but never contacted.
    /// </summary>
    public string? ServiceUrl => XAddrs.FirstOrDefault(x => OnvifClient.IsOnDevice(x, Address));

    public DateTimeOffset Discovered { get; init; }

    /// <summary>Stable identity used to recognise repeated answers.</summary>
    public string Key => EndpointReference.Length > 0
        ? EndpointReference.ToLowerInvariant()
        : $"{Address}|{(XAddrs.Count > 0 ? XAddrs[0] : string.Empty)}";

    public OnvifDevice Merge(OnvifDevice other) => this with
    {
        // Prefer the address on which the device offers a service we are able to use.
        Address = ServiceUrl is null && other.ServiceUrl is not null ? other.Address : Address,
        XAddrs = XAddrs.Union(other.XAddrs, StringComparer.OrdinalIgnoreCase).ToList(),
        Types = Types.Union(other.Types, StringComparer.Ordinal).ToList(),
        Scopes = Scopes.Union(other.Scopes, StringComparer.Ordinal).ToList(),
    };
}

public sealed record DiscoveryOptions
{
    /// <summary>Address of the chosen interface; the probe leaves through it.</summary>
    public required Ipv4Address Source { get; init; }

    /// <summary>Where probes are sent: the multicast group, or one device for a directed probe.</summary>
    public IPEndPoint Destination { get; init; } = new(IPAddress.Parse(WsDiscovery.MulticastAddress), WsDiscovery.Port);

    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>UDP may lose a datagram, so each probe is repeated.</summary>
    public int Repeats { get; init; } = 2;

    public TimeSpan RepeatDelay { get; init; } = TimeSpan.FromMilliseconds(500);
}

public sealed record DiscoverySummary(IReadOnlyList<OnvifDevice> Devices, int Datagrams, int Ignored, TimeSpan Elapsed, bool Cancelled);

public sealed class OnvifDiscovery(IAppLog? log = null)
{
    private const int MaxDevices = 1024;
    private const int MaxDatagrams = 20000;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>
    /// Sends probes and collects answers for the given time. Cancelling stops early and returns what was found.
    /// </summary>
    /// <param name="onDevice">Called for each new device and again when later answers add information.</param>
    public async Task<DiscoverySummary> DiscoverAsync(DiscoveryOptions options, Action<OnvifDevice>? onDevice = null, CancellationToken cancellationToken = default)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.ReceiveBufferSize = 1 << 20;
        socket.Bind(new IPEndPoint(options.Source.ToIPAddress(), 0));
        var multicast = options.Destination.Address.GetAddressBytes()[0] is >= 224 and <= 239;
        if (multicast)
        {
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, options.Source.GetBytes());
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
        }

        var probes = WsDiscovery.OnvifTypes
            .Select(t => (Id: $"uuid:{Guid.NewGuid()}", Type: t))
            .Select(p => (p.Id, Bytes: Encoding.UTF8.GetBytes(WsDiscovery.BuildProbe(p.Id, p.Type))))
            .ToList();
        var ids = probes.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var devices = new Dictionary<string, OnvifDevice>(StringComparer.Ordinal);
        var clock = Stopwatch.StartNew();
        var datagrams = 0;
        var ignored = 0;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Duration);
        var sending = SendAsync(socket, probes.Select(p => p.Bytes).ToList(), options, deadline.Token);
        var buffer = new byte[WsDiscovery.MaxMessageBytes + 1];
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
                var from = Ipv4Address.FromIPAddress(((IPEndPoint)received.RemoteEndPoint).Address);
                var matches = WsDiscovery.ParseProbeMatches(buffer.AsSpan(0, received.ReceivedBytes))
                    .Where(m => m.RelatesTo is null || ids.Contains(m.RelatesTo))
                    .ToList();
                if (matches.Count == 0)
                {
                    ignored++;
                    continue;
                }

                foreach (var match in matches)
                {
                    var found = new OnvifDevice
                    {
                        Address = from,
                        EndpointReference = match.EndpointReference,
                        XAddrs = match.XAddrs,
                        Types = match.Types,
                        Scopes = match.Scopes,
                        Discovered = DateTimeOffset.Now,
                    };
                    if (devices.TryGetValue(found.Key, out var known))
                    {
                        var merged = known.Merge(found);
                        var changed = merged.Address != known.Address || merged.XAddrs.Count != known.XAddrs.Count
                                      || merged.Types.Count != known.Types.Count || merged.Scopes.Count != known.Scopes.Count;
                        devices[found.Key] = merged;
                        if (changed)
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

        _log.Info("ONVIF discovery finished", ("source", options.Source), ("devices", devices.Count), ("datagrams", datagrams));
        return new DiscoverySummary(devices.Values.OrderBy(d => d.Address).ToList(), datagrams, ignored, clock.Elapsed, cancellationToken.IsCancellationRequested);
    }

    private async Task SendAsync(Socket socket, IReadOnlyList<byte[]> probes, DiscoveryOptions options, CancellationToken cancellationToken)
    {
        try
        {
            for (var repeat = 0; repeat < Math.Max(1, options.Repeats); repeat++)
            {
                foreach (var probe in probes)
                {
                    await socket.SendToAsync(probe, SocketFlags.None, options.Destination, cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(options.RepeatDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        catch (SocketException ex)
        {
            _log.Warn("An ONVIF probe could not be sent", ("source", options.Source), ("error", ex.SocketErrorCode));
            throw;
        }
    }
}

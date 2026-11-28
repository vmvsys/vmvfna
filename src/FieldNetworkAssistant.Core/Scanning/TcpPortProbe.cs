using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Scanning;

public static class ServiceCatalog
{
    private static readonly Dictionary<int, string> Names = new()
    {
        [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP", [53] = "DNS", [80] = "HTTP", [81] = "HTTP (alternate)",
        [110] = "POP3", [135] = "MS RPC", [139] = "NetBIOS", [143] = "IMAP", [161] = "SNMP (normally UDP)", [443] = "HTTPS",
        [445] = "SMB", [502] = "Modbus TCP", [515] = "LPD", [554] = "RTSP", [631] = "IPP", [1883] = "MQTT", [3389] = "RDP",
        [3702] = "WS-Discovery (normally UDP)", [4370] = "Access control terminal", [5000] = "HTTP / SDK", [5060] = "SIP",
        [8000] = "Camera SDK / HTTP", [8080] = "HTTP proxy / alternate", [8443] = "HTTPS (alternate)", [8554] = "RTSP (alternate)",
        [9100] = "Raw printing", [34567] = "DVR service", [37777] = "Dahua DVR/NVR service", [47808] = "BACnet (normally UDP)",
    };

    /// <summary>The service conventionally found on a port. This is a hint, not an identification.</summary>
    public static string? UsualService(int port) => Names.GetValueOrDefault(port);
}

/// <summary>TCP connect scan. A port is reported open only after the handshake has completed.</summary>
public sealed class TcpPortProbe : ITcpPortProbe
{
    private const int BannerTimeoutMs = 900;
    private const int SioTcpInitialRto = unchecked((int)0x98000011);

    public async Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, bool identify, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        try
        {
            LimitSynRetries(socket);
            if (source is { } from)
            {
                socket.Bind(new IPEndPoint(from.ToIPAddress(), 0));
            }

            await socket.ConnectAsync(new IPEndPoint(target.ToIPAddress(), port), timeout.Token).ConfigureAwait(false);
            var connected = elapsed.ElapsedMilliseconds;
            var banner = identify ? await ReadBannerAsync(socket, target, port, cancellationToken).ConfigureAwait(false) : null;
            return new PortResult(port, PortStatus.Open, connected, ServiceCatalog.UsualService(port), banner);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PortResult(port, PortStatus.TimedOut, elapsed.ElapsedMilliseconds, ServiceCatalog.UsualService(port), Error: "No answer within the timeout");
        }
        catch (SocketException ex)
        {
            var status = ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => PortStatus.Closed,
                SocketError.TimedOut => PortStatus.TimedOut,
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown => PortStatus.Unreachable,
                _ => PortStatus.Error,
            };
            return new PortResult(port, status, elapsed.ElapsedMilliseconds, ServiceCatalog.UsualService(port), Error: ex.SocketErrorCode.ToString());
        }
    }

    /// <summary>
    /// By default Windows repeats the SYN after a refusal, so a closed port takes about two seconds to report. One
    /// retransmission keeps tolerance for a lost packet while letting refusals arrive well inside the timeout.
    /// </summary>
    private static void LimitSynRetries(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // TCP_INITIAL_RTO_PARAMETERS { USHORT Rtt = unspecified; UCHAR MaxSynRetransmissions = 1; }
        byte[] parameters = [0xFF, 0xFF, 1, 0];
        try
        {
            socket.IOControl(SioTcpInitialRto, parameters, null);
        }
        catch (SocketException)
        {
            // Optional tuning only; the scan stays correct with Windows defaults.
        }
    }

    private static async Task<string?> ReadBannerAsync(Socket socket, Ipv4Address target, int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(BannerTimeoutMs);
        try
        {
            await using var network = new NetworkStream(socket, ownsSocket: false);
            switch (port)
            {
                case 21 or 22 or 23 or 25:
                    var greeting = await ReadSomeAsync(network, timeout.Token).ConfigureAwait(false);
                    return Clean(FirstLine(greeting));

                case 80 or 81 or 8000 or 8008 or 8080 or 8081 or 8888:
                    return await HttpHeadAsync(network, target, "HTTP", timeout.Token).ConfigureAwait(false);

                case 443 or 8443:
                    // Identification only: nothing sensitive is sent, so self-signed device certificates are accepted.
                    await using (var tls = new SslStream(network, leaveInnerStreamOpen: true, (_, _, _, _) => true))
                    {
                        await tls.AuthenticateAsClientAsync(
                            new SslClientAuthenticationOptions { TargetHost = target.ToString() },
                            timeout.Token).ConfigureAwait(false);
                        var subject = tls.RemoteCertificate?.Subject;
                        var http = await HttpHeadAsync(tls, target, "HTTPS", timeout.Token).ConfigureAwait(false);
                        return Clean(string.Join("; ", new[] { http, subject is null ? null : $"certificate {subject}" }.Where(s => s is not null)));
                    }

                case 554 or 8554:
                    var request = Encoding.ASCII.GetBytes($"OPTIONS rtsp://{target}:{port} RTSP/1.0\r\nCSeq: 1\r\n\r\n");
                    await network.WriteAsync(request, timeout.Token).ConfigureAwait(false);
                    var reply = await ReadSomeAsync(network, timeout.Token).ConfigureAwait(false);
                    return reply.StartsWith("RTSP/", StringComparison.Ordinal) ? Clean(Describe(reply)) : null;

                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            // The port is open; the service just did not identify itself.
            return null;
        }
    }

    private static async Task<string?> HttpHeadAsync(Stream stream, Ipv4Address target, string label, CancellationToken cancellationToken)
    {
        var request = Encoding.ASCII.GetBytes($"HEAD / HTTP/1.1\r\nHost: {target}\r\nUser-Agent: FieldNetworkAssistant\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        var reply = await ReadSomeAsync(stream, cancellationToken).ConfigureAwait(false);
        return reply.StartsWith("HTTP/", StringComparison.Ordinal) ? Clean($"{label}: {Describe(reply)}") : null;
    }

    private static string Describe(string reply)
    {
        var status = FirstLine(reply);
        var server = reply.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("Server:", StringComparison.OrdinalIgnoreCase));
        return server is null ? status : $"{status}, {server}";
    }

    private static async Task<string> ReadSomeAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (buffer.AsSpan(0, total).Contains((byte)'\n'))
            {
                break;
            }
        }

        return Encoding.Latin1.GetString(buffer, 0, total);
    }

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    /// <summary>Banners come from unknown devices: keep printable ASCII only and bound the length.</summary>
    public static string? Clean(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var clean = new string(text.Where(c => c is >= ' ' and <= '~').Take(160).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }
}

public sealed class DnsHostNameResolver : IHostNameResolver
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public async Task<string?> ResolveAsync(Ipv4Address address, CancellationToken cancellationToken = default)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(address.ToString(), AddressFamily.InterNetwork, cancellationToken)
                .WaitAsync(Timeout, cancellationToken)
                .ConfigureAwait(false);
            return entry.HostName == address.ToString() ? null : TcpPortProbe.Clean(entry.HostName);
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException)
        {
            // No reverse record is the normal case on isolated device networks.
            return null;
        }
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Scanning;

public interface IUdpPortProbe
{
    Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default);
}

/// <summary>
/// Asks a UDP port the harmless question of the service that is customary there: a name or time query, a discovery
/// request. UDP has no handshake, so a port is reported open only when something came back, closed only when the
/// device refused it, and otherwise "no answer", which an open port that ignores the question and a filtered one
/// give alike. Nothing is configured, no password or community is sent and nothing is logged in to.
/// </summary>
public sealed class UdpPortProbe : IUdpPortProbe
{
    private const int Tftp = 69;
    private const int Ssdp = 1900;
    private const int WsDiscovery = 3702;

    public async Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        var service = PortCatalog.UsualService(port, PortProtocol.Udp);
        PortResult Result(PortStatus status, string? error = null) => new(port, status, elapsed.ElapsedMilliseconds, service, Error: error);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(source?.ToIPAddress() ?? IPAddress.Any, 0));
            var destination = new IPEndPoint(target.ToIPAddress(), port);

            // These answer from another port than the one asked. Elsewhere a connected socket also learns of refusals.
            var connected = port is not (Tftp or Ssdp or WsDiscovery);
            if (connected)
            {
                await socket.ConnectAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            var question = Question(port, target);
            var buffer = new byte[4096];

            // Asked twice, because a datagram may be lost.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (connected)
                {
                    await socket.SendAsync(question, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await socket.SendToAsync(question, SocketFlags.None, destination, cancellationToken).ConfigureAwait(false);
                }

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(Math.Max(50, timeoutMs / 2));
                try
                {
                    while (true)
                    {
                        var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), limit.Token).ConfigureAwait(false);
                        if (((IPEndPoint)received.RemoteEndPoint).Address.Equals(destination.Address))
                        {
                            var answer = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                            return Result(PortStatus.Open) with { Banner = Describe(port, answer), EngineId = port == SnmpRequestOptions.DefaultPort ? Engine(answer) : null };
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // No answer to this attempt.
                }
            }

            return Result(PortStatus.TimedOut, "No answer within the timeout");
        }
        catch (SocketException ex)
        {
            // An ICMP "port unreachable" arrives as one of the first two.
            var status = ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused or SocketError.ConnectionReset => PortStatus.Closed,
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown => PortStatus.Unreachable,
                _ => PortStatus.Error,
            };
            return Result(status, ex.SocketErrorCode.ToString());
        }
    }

    /// <summary>The datagram sent to a port; an empty one where no harmless question is known.</summary>
    internal static byte[] Question(int port, Ipv4Address target) => port switch
    {
        // DNS: the name servers of the root.
        53 => [.. Random(2), 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 1],

        // TFTP: a file that does not exist, to be answered with an error.
        Tftp => [0, 1, .. "vmvfna-check\0octet\0"u8],

        // NTP version 3, client.
        123 => [0x1B, .. new byte[47]],

        // NetBIOS: node status of the name "*".
        137 => [.. Random(2), 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0x20, .. "CKAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"u8, 0, 0, 0x21, 0, 1],

        // SNMPv3: who are you. Carries no user name.
        161 => SnmpProbe(),

        // IPMI: ASF presence ping.
        623 => [0x06, 0x00, 0xFF, 0x06, 0x00, 0x00, 0x11, 0xBE, 0x80, 0x00, 0x00, 0x00],

        // SQL Server Browser: list the instances.
        1434 => [0x03],

        Ssdp => Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: {target}:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: ssdp:all\r\n\r\n"),

        // STUN binding request.
        3478 => [0x00, 0x01, 0x00, 0x00, 0x21, 0x12, 0xA4, 0x42, .. Random(12)],

        // KNXnet/IP description request, answered to where it came from.
        3671 => [0x06, 0x10, 0x02, 0x03, 0x00, 0x0E, 0x08, 0x01, 0, 0, 0, 0, 0, 0],

        WsDiscovery => Encoding.UTF8.GetBytes(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><e:Envelope xmlns:e=\"http://www.w3.org/2003/05/soap-envelope\" "
            + "xmlns:w=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" xmlns:d=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\">"
            + $"<e:Header><w:MessageID>uuid:{Guid.NewGuid()}</w:MessageID><w:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>"
            + "<w:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action></e:Header><e:Body><d:Probe/></e:Body></e:Envelope>"),

        // mDNS: the list of offered services, with a unicast answer asked for.
        5353 => [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 9, .. "_services"u8, 7, .. "_dns-sd"u8, 4, .. "_udp"u8, 5, .. "local"u8, 0, 0, 12, 0x80, 1],

        // SIP OPTIONS.
        5060 => Encoding.ASCII.GetBytes(
            $"OPTIONS sip:{target} SIP/2.0\r\nVia: SIP/2.0/UDP invalid;branch=z9hG4bK{Convert.ToHexString(Random(8))};rport\r\nMax-Forwards: 70\r\n"
            + $"From: <sip:check@invalid>;tag={Convert.ToHexString(Random(4))}\r\nTo: <sip:{target}>\r\nCall-ID: {Convert.ToHexString(Random(12))}\r\n"
            + "CSeq: 1 OPTIONS\r\nContent-Length: 0\r\n\r\n"),

        // CoAP: GET /.well-known/core.
        5683 => [0x40, 0x01, .. Random(2), 0xBB, .. ".well-known"u8, 0x04, .. "core"u8],

        // Ubiquiti discovery.
        10001 => [0x01, 0x00, 0x00, 0x00],

        // Hikvision SADP inquiry.
        37020 => Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"utf-8\"?><Probe><Uuid>{Guid.NewGuid().ToString().ToUpperInvariant()}</Uuid><Types>inquiry</Types></Probe>"),

        // BACnet/IP: who is there.
        47808 => [0x81, 0x0A, 0x00, 0x08, 0x01, 0x00, 0x10, 0x08],

        // MikroTik neighbour discovery.
        5678 => [0, 0, 0, 0],

        _ => [],
    };

    private static byte[] Random(int count) => RandomNumberGenerator.GetBytes(count);

    private static byte[] SnmpProbe()
    {
        var id = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        return new SnmpV3Message { MessageId = id, Flags = SnmpV3Message.ReportableFlag, Data = SnmpV3Message.ScopedData([], [], SnmpPdu.Get(id, [])) }.Encode();
    }

    private static string? Engine(byte[] answer)
    {
        try
        {
            return SnmpV3Message.Parse(answer) is { EngineId.Length: >= 5 and <= 32 } message ? Convert.ToHexString(message.EngineId) : null;
        }
        catch (SnmpFormatException)
        {
            return null;
        }
    }

    /// <summary>What the answer tells, where it is plain to read.</summary>
    private static string? Describe(int port, byte[] answer)
    {
        if (port is Ssdp or 5060)
        {
            var lines = Encoding.Latin1.GetString(answer).Split('\n').Select(l => l.Trim()).ToList();
            var server = lines.FirstOrDefault(l => l.StartsWith("Server:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase));
            return TcpPortProbe.Clean(server is null ? lines[0] : $"{lines[0]}, {server}");
        }

        if (port == 123 && answer.Length >= 48)
        {
            return $"NTP version {(answer[0] >> 3) & 7}, stratum {answer[1]}";
        }

        if (port == Tftp && answer.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(answer) is 3 or 5)
        {
            return "TFTP answers";
        }

        return null;
    }
}

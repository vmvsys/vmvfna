using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>A device on the loopback interface that answers RTSP the way the test says.</summary>
public sealed class FakeRtspServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Func<string, IReadOnlyDictionary<string, string>, string?> _answer;

    /// <param name="answer">
    /// Gets the request line and headers; returns the response without CSeq (it is added), null to stay silent, or a
    /// text starting with "RAW:" to send as it is.
    /// </param>
    public FakeRtspServer(Func<string, IReadOnlyDictionary<string, string>, string?> answer)
    {
        _answer = answer;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    public ConcurrentQueue<(string Line, IReadOnlyDictionary<string, string> Headers)> Requests { get; } = new();

    /// <summary>Sends stream data around an answer: first argument true before it, false after it.</summary>
    public Func<bool, string, IReadOnlyDictionary<string, string>, Stream, CancellationToken, Task>? Media { get; set; }

    public static string Reply(int code, string reason = "OK", string? body = null, params string[] headers)
    {
        var text = new StringBuilder($"RTSP/1.0 {code} {reason}\r\n");
        foreach (var header in headers)
        {
            text.Append(header).Append("\r\n");
        }

        if (body is not null)
        {
            text.Append("Content-Length: ").Append(Encoding.UTF8.GetByteCount(body)).Append("\r\n");
        }

        return text.Append("\r\n").Append(body).ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                clients.Add(ServeAsync(client));
            }
        }
        // InvalidOperationException: stopped before the first connection was awaited.
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Stopped.
        }

        await Task.WhenAll(clients);
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                {
                    var colon = header.IndexOf(':');
                    headers[header[..colon]] = header[(colon + 1)..].Trim();
                }

                Requests.Enqueue((line, headers));
                var answer = _answer(line, headers);
                if (answer is null)
                {
                    continue;
                }

                if (answer.StartsWith("RAW:", StringComparison.Ordinal))
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(answer[4..]), _stop.Token);
                    return;
                }

                var end = answer.IndexOf("\r\n", StringComparison.Ordinal) + 2;
                var withSequence = answer.Insert(end, $"CSeq: {headers.GetValueOrDefault("CSeq")}\r\n");
                if (Media is { } before)
                {
                    await before(true, line, headers, stream, _stop.Token);
                }

                await stream.WriteAsync(Encoding.UTF8.GetBytes(withSequence), _stop.Token);
                if (Media is { } after)
                {
                    await after(false, line, headers, stream, _stop.Token);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
        {
            // The client closed the connection or the test ended.
        }
    }
}

/// <summary>Answers WS-Discovery probes sent to a loopback port.</summary>
public sealed class FakeDiscoveryResponder : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    /// <param name="answers">Gets the probe and its message identifier; returns the datagrams to send back.</param>
    public FakeDiscoveryResponder(Func<string, string, IEnumerable<string>> answers)
    {
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    var received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    var probe = Encoding.UTF8.GetString(buffer, 0, received.ReceivedBytes);
                    Probes.Enqueue(probe);
                    var id = System.Text.RegularExpressions.Regex.Match(probe, "MessageID>([^<]+)<").Groups[1].Value;
                    foreach (var answer in answers(probe, id))
                    {
                        await _socket.SendToAsync(Encoding.UTF8.GetBytes(answer), SocketFlags.None, received.RemoteEndPoint, _stop.Token);
                    }
                }
            }
            // InvalidOperationException: stopped before the first connection was awaited.
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped.
            }
        });
    }

    public IPEndPoint EndPoint { get; }

    public ConcurrentQueue<string> Probes { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _socket.Dispose();
        await _loop;
        _stop.Dispose();
    }
}

/// <summary>A very small HTTP server for device services and web pages.</summary>
public sealed class FakeHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeHttpServer(Func<string, IReadOnlyDictionary<string, string>, string, (int Status, string Headers, string Body)> answer)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var stream = client.GetStream();
                    var received = new MemoryStream();
                    var buffer = new byte[8192];
                    string text;
                    int headerEnd;
                    while (true)
                    {
                        var count = await stream.ReadAsync(buffer, _stop.Token);
                        if (count == 0)
                        {
                            break;
                        }

                        received.Write(buffer, 0, count);
                        text = Encoding.UTF8.GetString(received.ToArray());
                        headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd < 0)
                        {
                            continue;
                        }

                        var lines = text[..headerEnd].Split("\r\n");
                        var headers = lines.Skip(1).ToDictionary(l => l[..l.IndexOf(':')], l => l[(l.IndexOf(':') + 1)..].Trim(), StringComparer.OrdinalIgnoreCase);
                        var body = text[(headerEnd + 4)..];
                        if (headers.TryGetValue("Content-Length", out var length) && Encoding.UTF8.GetByteCount(body) < int.Parse(length))
                        {
                            continue;
                        }

                        Requests.Enqueue((lines[0], headers, body));
                        var (status, extra, content) = answer(lines[0], headers, body);
                        var response = $"HTTP/1.1 {status} X\r\n{extra}Content-Length: {Encoding.UTF8.GetByteCount(content)}\r\nConnection: close\r\n\r\n{content}";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(response), _stop.Token);
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                // Stopped.
            }
        });
    }

    public int Port { get; }

    public ConcurrentQueue<(string Line, IReadOnlyDictionary<string, string> Headers, string Body)> Requests { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}

/// <summary>Messages as devices send them.</summary>
public static class Samples
{
    /// <summary>An RTP packet of payload type 96 with 100 bytes of content.</summary>
    public static byte[] Rtp(int sequence, bool marker = false, uint source = 0x1234)
    {
        var packet = new byte[112];
        packet[0] = 0x80;
        packet[1] = (byte)(96 | (marker ? 0x80 : 0));
        packet[2] = (byte)(sequence >> 8);
        packet[3] = (byte)sequence;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), source);
        return packet;
    }

    public static string SsdpAnswer(string location = "http://127.0.0.1:8080/desc.xml", string st = "urn:schemas-upnp-org:device:InternetGatewayDevice:1", string server = "Linux/3.4 UPnP/1.0 TestRouter/2.1") =>
        $"HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nEXT:\r\nLOCATION: {location}\r\nSERVER: {server}\r\nST: {st}\r\nUSN: uuid:1234::{st}\r\n\r\n";

    public const string UpnpDescription = """
        <?xml version="1.0"?>
        <root xmlns="urn:schemas-upnp-org:device-1-0">
          <specVersion><major>1</major><minor>0</minor></specVersion>
          <device>
            <deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>
            <friendlyName>Lab Gateway</friendlyName>
            <manufacturer>Example Networks</manufacturer>
            <modelName>GW-100</modelName>
            <modelNumber>rev B</modelNumber>
            <serialNumber>SN-42</serialNumber>
            <UDN>uuid:1234</UDN>
            <presentationURL>http://192.168.1.1/</presentationURL>
            <deviceList><device><friendlyName>Embedded</friendlyName><manufacturer>Other</manufacturer></device></deviceList>
          </device>
        </root>
        """;

    public static string ProbeMatch(string relatesTo, string endpoint = "urn:uuid:11111111-2222-3333-4444-555555555555", string xaddrs = "http://127.0.0.1:8899/onvif/device_service", string name = "Gate%20camera") => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <SOAP-ENV:Envelope xmlns:SOAP-ENV="http://www.w3.org/2003/05/soap-envelope" xmlns:wsa="http://schemas.xmlsoap.org/ws/2004/08/addressing"
            xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:dn="http://www.onvif.org/ver10/network/wsdl" xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
          <SOAP-ENV:Header><wsa:MessageID>urn:uuid:99</wsa:MessageID><wsa:RelatesTo>{relatesTo}</wsa:RelatesTo></SOAP-ENV:Header>
          <SOAP-ENV:Body><d:ProbeMatches><d:ProbeMatch>
            <wsa:EndpointReference><wsa:Address>{endpoint}</wsa:Address></wsa:EndpointReference>
            <d:Types>dn:NetworkVideoTransmitter tds:Device</d:Types>
            <d:Scopes>onvif://www.onvif.org/name/{name} onvif://www.onvif.org/hardware/IPC-1 onvif://www.onvif.org/type/video_encoder</d:Scopes>
            <d:XAddrs>{xaddrs}</d:XAddrs>
            <d:MetadataVersion>1</d:MetadataVersion>
          </d:ProbeMatch></d:ProbeMatches></SOAP-ENV:Body>
        </SOAP-ENV:Envelope>
        """;

    public const string Sdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=Media Presentation\r\na=control:*\r\n"
        + "m=video 0 RTP/AVP 96\r\na=rtpmap:96 H265/90000\r\na=fmtp:96 profile-id=1\r\na=control:trackID=1\r\na=x-dimensions:2560,1440\r\na=framerate:25\r\n"
        + "m=audio 0 RTP/AVP 8 97\r\na=rtpmap:97 MPEG4-GENERIC/16000/2\r\na=control:trackID=2\r\n";
}

/// <summary>
/// An SNMP agent on the loopback interface. It uses the program's own encoding, so it tests behaviour; agreement
/// with other implementations is tested separately.
/// </summary>
public sealed class FakeSnmpAgent : IAsyncDisposable
{
    public const string Community = "lab-community";
    public const string UserName = "engineer";
    public const string AuthPassword = "authentication-secret";
    public const string PrivPassword = "privacy-secret";

    private static readonly byte[] EngineId = [0x80, 0, 0x1F, 0x88, 4, 1, 2, 3, 4];

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _authenticated;

    public FakeSnmpAgent()
    {
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        _loop = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public SnmpAuthProtocol Auth { get; set; } = SnmpAuthProtocol.Sha256;

    public SnmpPrivProtocol Priv { get; set; } = SnmpPrivProtocol.Aes128;

    public SnmpAgentBehaviour Behaviour { get; set; }

    public ConcurrentQueue<byte[]> Requests { get; } = new();

    public Dictionary<string, (byte Tag, byte[] Content)> Values { get; } = new()
    {
        [SnmpSystemReader.Description] = (BerTag.OctetString, Encoding.UTF8.GetBytes("Lab Catalyst Switch Software,\r\nVersion 15.2")),
        [SnmpSystemReader.ObjectId] = (BerTag.ObjectIdentifier, [0x2B, 6, 1, 4, 1, 9, 1, 0x84, 0x58]),
        [SnmpSystemReader.UpTime] = (BerTag.TimeTicks, [0x00, 0xFF, 0xFF, 0xFF, 0xFF]),
        [SnmpSystemReader.Name] = (BerTag.OctetString, Encoding.UTF8.GetBytes("sw-lab-1")),
        [SnmpSystemReader.Location] = (BerTag.OctetString, Encoding.UTF8.GetBytes("Стойка 2")),
        [SnmpSystemReader.Services] = (BerTag.Integer, [2]),
        [SnmpSystemReader.InterfaceCount] = (BerTag.Integer, [28]),
    };

    public static SnmpCredential CommunityCredential => new() { Community = Community };

    public SnmpCredential UserCredential(string? authPassword = null) => new()
    {
        Version = SnmpVersion.V3,
        UserName = UserName,
        Auth = Auth,
        AuthPassword = authPassword ?? AuthPassword,
        Priv = Priv,
        PrivPassword = PrivPassword,
    };

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _socket.Dispose();
        await _loop;
        _stop.Dispose();
    }

    private async Task ServeAsync()
    {
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                var received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                var request = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                Requests.Enqueue(request);
                if (Answer(request) is { } answer)
                {
                    await _socket.SendToAsync(answer, SocketFlags.None, received.RemoteEndPoint, _stop.Token);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Stopped.
        }
    }

    /// <summary>Further trees, answered for "community@name" and for the SNMPv3 context of that name.</summary>
    public Dictionary<string, Dictionary<string, (byte Tag, byte[] Content)>> Contexts { get; } = [];

    /// <summary>Request types received, in order.</summary>
    public ConcurrentQueue<byte> PduTypes { get; } = new();

    private SnmpPdu Reply(SnmpPdu request, Dictionary<string, (byte Tag, byte[] Content)> values, bool version1 = false)
    {
        PduTypes.Enqueue(request.Type);
        SnmpPdu Failed(int status, int index) => new(BerTag.Response, request.RequestId, status, index, request.Bindings);
        if (Behaviour == SnmpAgentBehaviour.ErrorStatus)
        {
            return Failed(5, 0);
        }

        if (Behaviour == SnmpAgentBehaviour.BigBulkRefused && request.Type == BerTag.GetBulkRequest && request.ErrorIndex > 5)
        {
            return Failed(1, 0);
        }

        var ordered = values.Keys.Order(Comparer<string>.Create(Oid.Compare)).ToList();
        SnmpVarBind Next(string oid)
        {
            if (Behaviour == SnmpAgentBehaviour.NotIncreasing)
            {
                return new(oid, BerTag.Integer, [1]);
            }

            var key = ordered.FirstOrDefault(k => Oid.Compare(k, oid) > 0);
            return key is null ? new(oid, BerTag.EndOfMibView, []) : new(key, values[key].Tag, values[key].Content);
        }

        var result = new List<SnmpVarBind>();
        for (var i = 0; i < request.Bindings.Count; i++)
        {
            var oid = request.Bindings[i].Oid;
            if (request.Type == BerTag.GetBulkRequest)
            {
                var current = oid;
                for (var n = 0; n < Math.Max(1, request.ErrorIndex); n++)
                {
                    var next = Next(current);
                    result.Add(next);
                    if (next.Tag == BerTag.EndOfMibView || Behaviour == SnmpAgentBehaviour.NotIncreasing)
                    {
                        break;
                    }

                    current = next.Oid;
                }
            }
            else if (request.Type == BerTag.GetNextRequest)
            {
                var next = Next(oid);
                if (version1 && next.Tag == BerTag.EndOfMibView)
                {
                    return Failed(2, i + 1);
                }

                result.Add(next);
            }
            else if (values.TryGetValue(oid, out var value))
            {
                result.Add(new(oid, value.Tag, value.Content));
            }
            else if (version1)
            {
                return Failed(2, i + 1);
            }
            else
            {
                result.Add(new(oid, BerTag.NoSuchObject, []));
            }
        }

        return new(BerTag.Response, request.RequestId, 0, 0, result);
    }

    private byte[]? Answer(byte[] raw)
    {
        if (Behaviour == SnmpAgentBehaviour.Silent)
        {
            return null;
        }

        if (Behaviour == SnmpAgentBehaviour.Garbage)
        {
            return [0x30, 0x84, 0xFF, 0xFF, 0xFF, 0xFF, 1, 2, 3];
        }

        // The version number follows the outer sequence.
        var outer = new BerReader(raw).Enter();
        if (outer.Integer() != 3)
        {
            var message = SnmpCommunityMessage.Parse(raw);
            var parts = Encoding.UTF8.GetString(message.Community).Split('@', 2);
            if (parts[0] != Community)
            {
                return null;
            }

            var tree = parts.Length == 1 ? Values : Contexts.GetValueOrDefault(parts[1]) ?? [];
            return (message with { Pdu = Reply(message.Pdu, tree, message.Version == SnmpCommunityMessage.Version1) }).Encode();
        }

        var request = SnmpV3Message.Parse(raw);
        if (request.EngineId.Length == 0)
        {
            return Report(request, 4);
        }

        if (Encoding.UTF8.GetString(request.UserName) != UserName)
        {
            return Report(request, 3);
        }

        var authKey = Auth == SnmpAuthProtocol.None ? null : SnmpSecurity.LocalizeKey(Auth, AuthPassword, EngineId);
        var privKey = Priv == SnmpPrivProtocol.None ? null : SnmpSecurity.PrivacyKey(Auth, Priv, PrivPassword, EngineId);
        if (authKey is not null && !request.Verify(raw, Auth, authKey))
        {
            return Report(request, 5);
        }

        var boots = 7;
        var time = 1000;
        if (Behaviour == SnmpAgentBehaviour.ClockMoved && Interlocked.Increment(ref _authenticated) == 1)
        {
            return Report(request, 2, authKey, boots + 1, 50, Auth);
        }

        var scoped = request.IsEncrypted
            ? SnmpSecurity.Decrypt(Priv, privKey!, request.Boots, request.Time, request.PrivParameters, request.Data)
            : request.Data;
        var reader = new BerReader(scoped).Enter();
        reader.Octets();
        var context = Encoding.UTF8.GetString(reader.Octets());
        var contextTree = context.Length == 0 ? Values : Contexts.GetValueOrDefault(context) ?? [];
        var data = SnmpV3Message.ScopedData(EngineId, Encoding.UTF8.GetBytes(context), Reply(SnmpV3Message.ReadScopedData(scoped), contextTree));
        var unsigned = Behaviour == SnmpAgentBehaviour.UnsignedResponse;
        byte[] salt = [];
        byte flags = 0;
        if (!unsigned && authKey is not null)
        {
            flags |= SnmpV3Message.AuthFlag;
        }

        if (!unsigned && privKey is not null)
        {
            flags |= SnmpV3Message.PrivFlag;
            (data, salt) = SnmpSecurity.Encrypt(Priv, privKey, boots, time, 99, data);
        }

        return new SnmpV3Message
        {
            MessageId = request.MessageId,
            Flags = flags,
            EngineId = EngineId,
            Boots = boots,
            Time = time,
            UserName = request.UserName,
            PrivParameters = salt,
            Data = data,
        }.Encode(Auth, authKey);
    }

    private static byte[] Report(SnmpV3Message request, int statistic, byte[]? signingKey = null, int boots = 7, int time = 1000, SnmpAuthProtocol protocol = SnmpAuthProtocol.None)
    {
        var pdu = new SnmpPdu(BerTag.Report, 0, 0, 0, [new($"1.3.6.1.6.3.15.1.1.{statistic}.0", BerTag.Counter32, [1])]);
        return new SnmpV3Message
        {
            MessageId = request.MessageId,
            Flags = signingKey is null ? (byte)0 : SnmpV3Message.AuthFlag,
            EngineId = EngineId,
            Boots = boots,
            Time = time,
            UserName = request.UserName,
            Data = SnmpV3Message.ScopedData(EngineId, [], pdu),
        }.Encode(protocol, signingKey);
    }
}

public enum SnmpAgentBehaviour
{
    Normal,
    Silent,
    Garbage,
    ErrorStatus,

    /// <summary>The first signed request is answered with "not in time window".</summary>
    ClockMoved,

    /// <summary>Data is returned without a signature.</summary>
    UnsignedResponse,

    /// <summary>GETBULK with more than five repetitions is answered with "tooBig".</summary>
    BigBulkRefused,

    /// <summary>GETNEXT and GETBULK return the same object again, as some faulty agents do.</summary>
    NotIncreasing,
}

/// <summary>A camera that streams: RTP packets over the RTSP connection or over UDP, as SETUP asked.</summary>
public sealed class FakeStreamingCamera : IAsyncDisposable
{
    private readonly Socket _udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private int _clientPort;
    private bool _interleaved;

    public FakeStreamingCamera(Func<string, IReadOnlyDictionary<string, string>, string?>? gate = null)
    {
        _udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        UdpPort = ((IPEndPoint)_udp.LocalEndPoint!).Port;
        Server = new FakeRtspServer((line, headers) =>
        {
            if (gate?.Invoke(line, headers) is { } other)
            {
                return other;
            }

            switch (line.Split(' ')[0])
            {
                case "DESCRIBE":
                    return FakeRtspServer.Reply(200, body: Samples.Sdp, headers: ["Content-Type: application/sdp"]);
                case "SETUP":
                    _interleaved = headers["Transport"].Contains("TCP", StringComparison.Ordinal);
                    if (!_interleaved)
                    {
                        _clientPort = int.Parse(System.Text.RegularExpressions.Regex.Match(headers["Transport"], @"client_port=(\d+)").Groups[1].Value);
                    }

                    return FakeRtspServer.Reply(200, headers:
                    [
                        "Session: abc123;timeout=60",
                        _interleaved ? "Transport: RTP/AVP/TCP;unicast;interleaved=2-3" : $"Transport: RTP/AVP;unicast;client_port={_clientPort}-{_clientPort + 1};server_port={UdpPort}-{UdpPort + 1}",
                    ]);
                default:
                    return FakeRtspServer.Reply(200);
            }
        })
        {
            Media = SendAsync,
        };
    }

    public FakeRtspServer Server { get; }

    public int Port => Server.Port;

    public int UdpPort { get; }

    /// <summary>Sequence numbers of the packets to send; empty means the camera stays silent.</summary>
    public IReadOnlyList<int> Sequences { get; set; } = Enumerable.Range(1000, 30).Where(n => n is not (1004 or 1005)).ToList();

    /// <summary>Datagrams the program sent to open the firewall.</summary>
    public int Openings { get; private set; }

    private async Task SendAsync(bool before, string line, IReadOnlyDictionary<string, string> headers, Stream stream, CancellationToken cancellationToken)
    {
        if (!line.StartsWith("PLAY ", StringComparison.Ordinal))
        {
            return;
        }

        if (_interleaved)
        {
            // Some cameras start sending before they answer PLAY.
            var packets = before ? Sequences.Take(3) : Sequences.Skip(3);
            foreach (var sequence in packets)
            {
                await WriteAsync(stream, 2, Samples.Rtp(sequence, marker: sequence % 3 == 0), cancellationToken);
            }

            if (!before)
            {
                // A control packet on its own channel must not be counted.
                await WriteAsync(stream, 3, [0x80, 200, 0, 6, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0], cancellationToken);
            }
        }
        else if (!before)
        {
            var buffer = new byte[64];
            while (_udp.Poll(200_000, SelectMode.SelectRead))
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                _udp.ReceiveFrom(buffer, ref from);
                Openings++;
            }

            foreach (var sequence in Sequences)
            {
                await _udp.SendToAsync(Samples.Rtp(sequence, marker: sequence % 3 == 0), SocketFlags.None, new IPEndPoint(IPAddress.Loopback, _clientPort), cancellationToken);
            }
        }
    }

    private static async Task WriteAsync(Stream stream, byte channel, byte[] data, CancellationToken cancellationToken)
    {
        byte[] frame = [(byte)'$', channel, (byte)(data.Length >> 8), (byte)data.Length, .. data];
        await stream.WriteAsync(frame, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        _udp.Dispose();
    }
}

/// <summary>Answers SSDP searches sent to a loopback port.</summary>
public sealed class FakeSsdpResponder : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    /// <param name="answers">Gets the search; returns the datagrams to send back.</param>
    public FakeSsdpResponder(Func<string, IEnumerable<string>> answers)
    {
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    var received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    var search = Encoding.UTF8.GetString(buffer, 0, received.ReceivedBytes);
                    Searches.Enqueue(search);
                    foreach (var answer in answers(search))
                    {
                        await _socket.SendToAsync(Encoding.UTF8.GetBytes(answer), SocketFlags.None, received.RemoteEndPoint, _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped.
            }
        });
    }

    public IPEndPoint EndPoint { get; }

    public ConcurrentQueue<string> Searches { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _socket.Dispose();
        await _loop;
        _stop.Dispose();
    }
}

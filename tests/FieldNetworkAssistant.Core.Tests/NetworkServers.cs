using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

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
                await stream.WriteAsync(Encoding.UTF8.GetBytes(withSequence), _stop.Token);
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

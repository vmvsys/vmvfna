using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Rtsp;

public sealed class RtspProtocolException(string message) : Exception(message);

public sealed record RtspResponse(int StatusCode, string Reason, IReadOnlyList<(string Name, string Value)> Headers, string Body)
{
    public string? Header(string name) => Headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    public IEnumerable<string> All(string name) => Headers.Where(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value);
}

/// <summary>Takes one block of data sent inside the RTSP connection ("interleaved", RFC 2326 section 10.12).</summary>
public delegate void RtspDataHandler(byte channel, ReadOnlySpan<byte> data);

/// <summary>One TCP connection speaking RTSP 1.0. Responses are bounded: the other side is an unknown device.</summary>
public sealed class RtspConnection : IAsyncDisposable
{
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 256 * 1024;

    private readonly NetworkStream _stream;
    private readonly byte[] _buffer = new byte[4096];
    private int _offset;
    private int _count;
    private int _sequence;
    private byte[]? _frame;

    private RtspConnection(Socket socket) => _stream = new NetworkStream(socket, ownsSocket: true);

    public static async Task<RtspConnection> OpenAsync(Ipv4Address target, int port, Ipv4Address? source, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // So that a refusal is reported as a refusal well inside the time limit.
            Scanning.TcpPortProbe.LimitSynRetries(socket);
            if (source is { } from)
            {
                socket.Bind(new IPEndPoint(from.ToIPAddress(), 0));
            }

            await socket.ConnectAsync(new IPEndPoint(target.ToIPAddress(), port), cancellationToken).ConfigureAwait(false);
            return new RtspConnection(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Set while a stream is played over this connection; without it, data between answers is not expected.
    /// </summary>
    public RtspDataHandler? OnData { get; set; }

    /// <summary>Hands incoming stream data to <see cref="OnData"/> until cancelled or the connection fails.</summary>
    public async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await TryReadDataAsync(cancellationToken).ConfigureAwait(false))
            {
                // A message from the device between the data, which needs no reaction.
                await ReadAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<RtspResponse> SendAsync(string method, string url, IEnumerable<(string Name, string Value)> headers, CancellationToken cancellationToken)
    {
        var sequence = ++_sequence;
        var request = new StringBuilder()
            .Append(method).Append(' ').Append(url).Append(" RTSP/1.0\r\n")
            .Append("CSeq: ").Append(sequence.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
            .Append("User-Agent: ").Append(BuildInfo.ProductName).Append("\r\n");
        foreach (var (name, value) in headers)
        {
            if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new ArgumentException("A header value must be a single line.", nameof(headers));
            }

            request.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        request.Append("\r\n");
        await _stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToString()), cancellationToken).ConfigureAwait(false);

        while (true)
        {
            var response = await ReadAsync(cancellationToken).ConfigureAwait(false);

            // A late answer to an earlier request is skipped.
            if (!int.TryParse(response.Header("CSeq"), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var answered)
                || answered == sequence)
            {
                return response;
            }
        }
    }

    public ValueTask DisposeAsync() => _stream.DisposeAsync();

    /// <summary>Reads one "$ channel length data" block if that is what comes next.</summary>
    private async Task<bool> TryReadDataAsync(CancellationToken cancellationToken)
    {
        if (OnData is not { } handler)
        {
            return false;
        }

        if (_offset == _count)
        {
            await FillAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_buffer[_offset] != (byte)'$')
        {
            return false;
        }

        var header = new byte[4];
        await CopyAsync(header, header.Length, cancellationToken).ConfigureAwait(false);
        var length = (header[2] << 8) | header[3];
        _frame ??= new byte[ushort.MaxValue];
        await CopyAsync(_frame, length, cancellationToken).ConfigureAwait(false);
        handler(header[1], _frame.AsSpan(0, length));
        return true;
    }

    private async Task CopyAsync(byte[] target, int length, CancellationToken cancellationToken)
    {
        var copied = 0;
        while (copied < length)
        {
            if (_offset == _count)
            {
                await FillAsync(cancellationToken).ConfigureAwait(false);
            }

            var take = Math.Min(length - copied, _count - _offset);
            Array.Copy(_buffer, _offset, target, copied, take);
            _offset += take;
            copied += take;
        }
    }

    private async Task<RtspResponse> ReadAsync(CancellationToken cancellationToken)
    {
        while (await TryReadDataAsync(cancellationToken).ConfigureAwait(false))
        {
            // Stream data that arrived before the answer.
        }

        var head = new MemoryStream();
        var lines = new List<string>();
        while (true)
        {
            var line = await ReadLineAsync(head, cancellationToken).ConfigureAwait(false);
            if (line.Length == 0)
            {
                if (lines.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (lines.Count == 0 && !line.StartsWith("RTSP/", StringComparison.Ordinal))
            {
                throw new RtspProtocolException("The answer is not RTSP.");
            }

            lines.Add(line);
        }

        var status = lines[0].Split(' ', 3);
        if (status.Length < 2 || !int.TryParse(status[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code is < 100 or > 599)
        {
            throw new RtspProtocolException("The status line is malformed.");
        }

        var headers = lines.Skip(1)
            .Select(l => (Colon: l.IndexOf(':'), Line: l))
            .Where(l => l.Colon > 0)
            .Select(l => (l.Line[..l.Colon].Trim(), l.Line[(l.Colon + 1)..].Trim()))
            .Take(100)
            .ToList();
        var response = new RtspResponse(code, status.Length > 2 ? status[2].Trim() : string.Empty, headers, string.Empty);

        var lengthText = response.Header("Content-Length");
        if (lengthText is null)
        {
            return response;
        }

        if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length > MaxBodyBytes)
        {
            throw new RtspProtocolException("The content length is invalid or too large.");
        }

        var body = new byte[length];
        await CopyAsync(body, length, cancellationToken).ConfigureAwait(false);
        return response with { Body = Encoding.UTF8.GetString(body) };
    }

    private async Task<string> ReadLineAsync(MemoryStream head, CancellationToken cancellationToken)
    {
        var line = new MemoryStream();
        while (true)
        {
            if (_offset == _count)
            {
                await FillAsync(cancellationToken).ConfigureAwait(false);
            }

            var b = _buffer[_offset++];
            head.WriteByte(b);
            if (head.Length > MaxHeaderBytes)
            {
                throw new RtspProtocolException("The headers are too long.");
            }

            if (b == '\n')
            {
                return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
            }

            line.WriteByte(b);

            // Something that is clearly not RTSP (a web server, SSH) need not send a line break at all.
            if (head.Length == 5 && !head.ToArray().AsSpan().SequenceEqual("RTSP/"u8) && head.ToArray()[0] is not ((byte)'\r' or (byte)'R'))
            {
                throw new RtspProtocolException("The answer is not RTSP.");
            }
        }
    }

    private async Task FillAsync(CancellationToken cancellationToken)
    {
        _offset = 0;
        _count = await _stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
        if (_count == 0)
        {
            throw new RtspProtocolException("The connection was closed before the answer was complete.");
        }
    }
}

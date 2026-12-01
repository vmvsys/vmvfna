using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Fingerprinting;

public sealed record IdentificationResult(IReadOnlyList<int> OpenPorts, IReadOnlyList<HttpFacts> Http, IReadOnlyList<string> Banners, RtspFacts? Rtsp)
{
    /// <summary>UDP ports that answered.</summary>
    public IReadOnlyList<int> OpenUdpPorts { get; init; } = [];

    /// <summary>The SNMPv3 agent that answered, if one did.</summary>
    public SnmpEngine? Snmp { get; init; }
}

/// <summary>
/// Gentle active identification of one device, on request: the ports of the catalog over TCP and UDP, the start page
/// of its web server and an RTSP OPTIONS. No credentials, no guessing, no probing for weaknesses.
/// </summary>
public sealed partial class DeviceIdentifier(ITcpPortProbe tcp, IAppLog? log = null, IUdpPortProbe? udp = null)
{
    private const int MostPorts = 512;
    private const int AtOnce = 16;

    private static readonly int[] PlainWeb = [80, 81, 8000, 8008, 8080, 8081, 8880, 8888];
    private static readonly int[] SecureWeb = [443, 8443, 5001, 9443];

    private const int MaxPageBytes = 64 * 1024;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public async Task<IdentificationResult> IdentifyAsync(
        Ipv4Address target,
        Ipv4Address? source,
        IEnumerable<int>? knownOpenPorts,
        int timeoutMs,
        CancellationToken cancellationToken = default,
        IEnumerable<int>? knownOpenUdpPorts = null)
    {
        var wanted = PortCatalog.Ports(PortProtocol.Tcp).Union(knownOpenPorts ?? []).Take(MostPorts).ToList();
        var results = new List<PortResult>();
        var datagrams = AskUdpAsync(target, source, knownOpenUdpPorts, timeoutMs, cancellationToken);
        await Parallel.ForEachAsync(
            wanted,
            new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = cancellationToken },
            async (port, token) =>
            {
                var result = await tcp.ProbeAsync(target, port, source, timeoutMs, identify: true, token).ConfigureAwait(false);
                lock (results)
                {
                    results.Add(result);
                }
            }).ConfigureAwait(false);

        var open = results.Where(r => r.Status == PortStatus.Open).OrderBy(r => r.Port).ToList();
        var http = new List<HttpFacts>();
        foreach (var port in open.Select(p => p.Port).Where(p => PlainWeb.Contains(p) || SecureWeb.Contains(p)).Take(4))
        {
            if (await ReadPageAsync(target, port, SecureWeb.Contains(port), source, timeoutMs, cancellationToken).ConfigureAwait(false) is { } page)
            {
                http.Add(page);
            }
        }

        var banners = open.Where(r => r.Banner is not null).Select(r => $"{r.Port}: {r.Banner}").ToList();
        var rtspBanner = open.FirstOrDefault(r => r.Port is 554 or 8554 && r.Banner?.StartsWith("RTSP/", StringComparison.Ordinal) == true);
        var rtsp = rtspBanner is null ? null : new RtspFacts
        {
            Port = rtspBanner.Port,
            Url = RtspUrl.Compose(target.ToString(), rtspBanner.Port, null),
            EndpointDetected = true,
            OptionsSucceeded = rtspBanner.Banner!.Contains(" 200 ", StringComparison.Ordinal),
            AuthenticationRequired = rtspBanner.Banner.Contains(" 401 ", StringComparison.Ordinal),
            Checked = DateTimeOffset.Now,
        };
        var answered = await datagrams.ConfigureAwait(false);
        banners.AddRange(answered.Where(r => r.Banner is not null).Select(r => $"{r.Port}/udp: {r.Banner}"));
        return new IdentificationResult(open.Select(r => r.Port).ToList(), http, banners, rtsp)
        {
            OpenUdpPorts = answered.Select(r => r.Port).ToList(),
            Snmp = answered.FirstOrDefault(r => r.EngineId is not null) is { } agent ? new SnmpEngine(agent.EngineId!) : null,
        };
    }

    /// <summary>The UDP ports that answer.</summary>
    private async Task<IReadOnlyList<PortResult>> AskUdpAsync(Ipv4Address target, Ipv4Address? source, IEnumerable<int>? known, int timeoutMs, CancellationToken cancellationToken)
    {
        var answered = new List<PortResult>();
        if (udp is not null)
        {
            await Parallel.ForEachAsync(
                PortCatalog.Ports(PortProtocol.Udp).Union(known ?? []).Take(MostPorts),
                new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = cancellationToken },
                async (port, token) =>
                {
                    var result = await udp.ProbeAsync(target, port, source, timeoutMs, token).ConfigureAwait(false);
                    if (result.Status == PortStatus.Open)
                    {
                        lock (answered)
                        {
                            answered.Add(result);
                        }
                    }
                }).ConfigureAwait(false);
        }

        return [.. answered.OrderBy(r => r.Port)];
    }

    /// <summary>The record with the new observations added; earlier ports are kept.</summary>
    public static DeviceRecord Apply(DeviceRecord record, IdentificationResult result) => record with
    {
        OpenPorts = record.OpenPorts.Union(result.OpenPorts).Order().ToList(),
        OpenUdpPorts = record.OpenUdpPorts.Union(result.OpenUdpPorts).Order().ToList(),
        Http = result.Http.Count > 0 ? result.Http : record.Http,
        Banners = result.Banners.Count > 0 ? result.Banners : record.Banners,

        // A full RTSP test says more than the single OPTIONS made here.
        Rtsp = record.Rtsp?.DescribeSucceeded == true ? record.Rtsp : result.Rtsp ?? record.Rtsp,
        SnmpAgent = result.Snmp is { } engine ? new SnmpAgentFacts { EngineId = engine.Id, Checked = DateTimeOffset.Now } : record.SnmpAgent,
        LastScan = DateTimeOffset.Now,
    };

    private async Task<HttpFacts?> ReadPageAsync(Ipv4Address target, int port, bool secure, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(2000, timeoutMs));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    if (source is { } from)
                    {
                        socket.Bind(new IPEndPoint(from.ToIPAddress(), 0));
                    }

                    await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

        // Only reading a start page for identification: device certificates are self-signed.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var client = new HttpClient(handler) { Timeout = timeout };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{(secure ? "https" : "http")}://{target}:{port}/");
            request.Headers.TryAddWithoutValidation("User-Agent", BuildInfo.ProductName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var challenge = response.Headers.TryGetValues("WWW-Authenticate", out var values) ? values.Select(AuthChallenge.Parse).FirstOrDefault(c => c?.Realm is not null) : null;
            var server = response.Headers.TryGetValues("Server", out var servers) ? string.Join(' ', servers) : null;

            var buffer = new byte[MaxPageBytes];
            var read = 0;
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                int count;
                while (read < buffer.Length && (count = await body.ReadAsync(buffer.AsMemory(read), limit.Token).ConfigureAwait(false)) > 0)
                {
                    read += count;
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // A page that stops half way still has told its headers and perhaps its title.
            }

            return new HttpFacts
            {
                Port = port,
                Secure = secure,
                StatusCode = (int)response.StatusCode,
                Server = Short(server),
                Title = ParseTitle(Encoding.UTF8.GetString(buffer, 0, read)),
                Realm = Short(challenge?.Realm),
                Checked = DateTimeOffset.Now,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _log.Info("A web page could not be read", ("address", target), ("port", port), ("reason", ex.Message));
            return null;
        }
    }

    public static string? ParseTitle(string html)
    {
        var match = TitleElement().Match(html);
        return match.Success ? Short(WebUtility.HtmlDecode(match.Groups[1].Value)) : null;
    }

    private static string? Short(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var clean = string.Join(' ', new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? null : clean.Length <= 120 ? clean : clean[..120];
    }

    [GeneratedRegex(@"<title[^>]{0,200}>([^<]{0,500})</title>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex TitleElement();
}

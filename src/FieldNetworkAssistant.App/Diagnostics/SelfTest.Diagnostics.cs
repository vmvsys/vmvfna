using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FieldNetworkAssistant.App.Localization;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Core.Ssdp;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.Diagnostics;

public sealed partial class SelfTest
{
    private async Task DiagnosticsAsync(AppServices services, AdapterSnapshot original, IReadOnlyList<AdapterAddress> added)
    {
        var environment = services.Platform.Environment;
        var current = environment.Capture().FindAdapter(original.Id)!;
        var primary = original.Addresses.First(a => a.Origin == AddressOrigin.Dhcp);

        // DHCP inspector
        var lease = services.Platform.DhcpInfo.Read(current);
        var dhcp = DhcpInspector.Inspect(current, lease, DateTimeOffset.Now, await services.Platform.Broker.GetOwnedAsync());
        _report.Line(string.Empty);
        _report.Line($"DHCP: {dhcp.Status} server={dhcp.Server} obtained={dhcp.LeaseObtained:O} expires={dhcp.LeaseExpires:O} unlimited={dhcp.LeaseUnlimited} T1={dhcp.Renewal:O} T2={dhcp.Rebinding:O} suffix={dhcp.DomainName}");
        _report.Check(
            "The DHCP inspector reports the leased address and server",
            dhcp.Status == DhcpStatus.Bound && dhcp.Address?.Address == primary.Address && dhcp.Server is { } server && current.DhcpServers.Contains(server),
            $"{dhcp.Status}, {dhcp.Address?.Address}, server {dhcp.Server}");
        _report.Check(
            "The lease times are read and plausible",
            dhcp.LeaseObtained <= DateTimeOffset.Now.AddMinutes(2)
            && (dhcp.LeaseUnlimited ? dhcp.LeaseExpires is null : dhcp.LeaseExpires > DateTimeOffset.Now && dhcp.LeaseDuration > TimeSpan.FromMinutes(1)),
            dhcp.LeaseUnlimited ? $"{dhcp.LeaseObtained}, unlimited lease" : $"{dhcp.LeaseObtained} - {dhcp.LeaseExpires}");

        // Route table
        var routes = RouteAnalysis.Build(services.Platform.Routes.Read(), environment.Capture());
        _report.Line($"Routes: {routes.Count}");
        foreach (var route in routes.Take(30))
        {
            _report.Line($"  {route.Route.Destination} via {route.Route.NextHop} {route.InterfaceName} {route.InterfaceAddress} metric {route.Route.RouteMetric}+{route.Route.InterfaceMetric} {route.Kind} protocol {route.Route.Protocol}");
        }

        _report.Check(
            "The route table shows the default route through the DHCP gateway",
            routes.Any(r => r.Kind == RouteKind.Default && r.InterfaceId == original.Id && original.Gateways.Contains(r.Route.NextHop) && r.Route.InterfaceMetric is not null),
            string.Join("; ", routes.Where(r => r.Kind == RouteKind.Default).Select(r => $"{r.Route.NextHop} on {r.InterfaceName}")));
        _report.Check(
            "Added subnets appear as on-link routes",
            added.All(a => routes.Any(r => r.Route.Destination == a.Subnet && r.Kind == RouteKind.OnLink && r.InterfaceId == original.Id)),
            string.Join(", ", added.Select(a => a.Subnet.ToString())));

        // Traceroute
        var own = await services.Traceroute.RunAsync(new TraceRequest { Target = added[0].Address, Source = added[0].Address, MaxHops = 3, ResolveNames = false });
        _report.Check("Traceroute reaches an address of this computer in one hop", own.Outcome == TraceOutcome.Reached && own.Hops.Count == 1, $"{own.Outcome}, {own.Hops.Count} hop(s)");
        var outside = await services.Traceroute.RunAsync(new TraceRequest { Target = Ipv4Address.Parse("1.1.1.1"), Source = primary.Address, MaxHops = 6, TimeoutMs = 700, ResolveNames = false });
        foreach (var hop in outside.Hops)
        {
            _report.Line($"  hop {hop.Ttl}: {hop.Status} {string.Join(',', hop.Addresses)} {string.Join('/', hop.Times.Select(t => t?.ToString() ?? "*"))} {hop.Error}");
        }

        _report.Check("Traceroute to the internet sends probes with a hop limit (routers may stay silent)", outside.Outcome != TraceOutcome.Failed && outside.Hops.Count > 0, outside.Outcome.ToString());

        // Traceroute and ping together: rounds of simultaneous probes.
        var near = new PathSession(new TraceRequest { Target = added[0].Address, Source = added[0].Address, MaxHops = 5, ResolveNames = false });
        var far = new PathSession(new TraceRequest { Target = Ipv4Address.Parse("1.1.1.1"), Source = primary.Address, MaxHops = 8, TimeoutMs = 700, ResolveNames = false });
        for (var round = 0; round < 3; round++)
        {
            near.Apply(await services.PathMonitor.ProbeRoundAsync(near), DateTimeOffset.Now);
            far.Apply(await services.PathMonitor.ProbeRoundAsync(far), DateTimeOffset.Now);
        }

        var measured = near.Hops.Count == 1 ? near.Hops[0].Statistics() : PathStatistics.Empty;
        _report.Check("The path monitor measures an own address over several rounds", near.Outcome == TraceOutcome.Reached && measured is { Sent: 3, Lost: 0 }, $"{near.Outcome}, {measured}");
        foreach (var hop in far.Hops)
        {
            _report.Line($"  path hop {hop.Ttl}: {hop.Address} {hop.Statistics()}");
        }

        _report.Check(
            "The path monitor probes all hops at once on this Windows",
            far.Rounds == 3 && far.Hops.Count > 0 && far.Hops.All(h => h.Status != HopStatus.Error && h.Statistics().Sent > 0),
            $"{far.Outcome}, {far.Hops.Count} hop(s)");

        // ONVIF discovery: there is normally no camera here, so only the exchange itself is checked.
        var discovery = await services.Discovery.DiscoverAsync(new DiscoveryOptions { Source = primary.Address, Duration = TimeSpan.FromSeconds(3) });
        _report.Check("ONVIF discovery sends its probes and finishes", !discovery.Cancelled, $"{discovery.Devices.Count} device(s), {discovery.Datagrams} datagram(s) in {discovery.Elapsed.TotalSeconds:0.0} s");

        // RTSP against a closed port and against a listener that speaks it.
        RtspUrl.TryParse($"rtsp://{added[0].Address}:9/", out var closed, out _);
        var refused = await services.Rtsp.RunAsync(new RtspTestRequest { Url = closed, Target = added[0].Address, Source = added[0].Address, Timeout = TimeSpan.FromSeconds(4) });
        _report.Check("RTSP reports a closed port as no connection", !refused.TcpConnected && !refused.EndpointDetected, refused.Steps[0].Reason.ToString());
        await RtspLoopAsync(services, added[0].Address);
        await VideoLoopAsync(services, added[0].Address);

        // SSDP: as with ONVIF, only the exchange itself can be checked here.
        var search = await services.Ssdp.SearchAsync(new SsdpOptions { Source = primary.Address, Duration = TimeSpan.FromSeconds(3) });
        _report.Check("SSDP search sends its request and finishes", !search.Cancelled, $"{search.Devices.Count} entr(ies), {search.Datagrams} datagram(s) in {search.Elapsed.TotalSeconds:0.0} s");

        await SnmpAsync(services, added[0].Address);

        // Type guess for the DHCP gateway from what is known about it.
        var gateway = services.Inventory.Records.FirstOrDefault(r => original.Gateways.Contains(r.IpAddress))
                      ?? new Core.Inventory.DeviceRecord { IpAddress = original.Gateways.FirstOrDefault() };
        var guess = services.Fingerprint.Evaluate(gateway, original.Gateways.ToHashSet());
        _report.Check("The default gateway is recognised as a router, with its reason", guess.TypeId == "router" && guess.Evidence.Any(e => e.RuleId == "is-gateway"), $"{guess.TypeId} {guess.Confidence}");

        Reports(services, current, dhcp, routes, outside);
        Sites(services);
        Credentials(services);
        SnmpProfileStorage(services);
        await CaptureAsync(services, current, primary.Address);
    }

    /// <summary>A minimal RTSP answer over the real network stack, bound to an added address.</summary>
    private async Task RtspLoopAsync(AppServices services, Ipv4Address address)
    {
        var listener = new TcpListener(address.ToIPAddress(), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            while (await reader.ReadLineAsync() is { Length: > 0 } line)
            {
                var sequence = "1";
                while (await reader.ReadLineAsync() is { Length: > 0 } header)
                {
                    if (header.StartsWith("CSeq:", StringComparison.OrdinalIgnoreCase))
                    {
                        sequence = header[5..].Trim();
                    }
                }

                const string Sdp = "v=0\r\ns=test\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\n";
                var body = line.StartsWith("DESCRIBE", StringComparison.Ordinal) ? Sdp : string.Empty;
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: {sequence}\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
            }
        });
        try
        {
            RtspUrl.TryParse($"rtsp://{address}:{port}/test", out var url, out _);
            var result = await services.Rtsp.RunAsync(new RtspTestRequest { Url = url, Target = address, Source = address, Transports = RtspTransports.None, Timeout = TimeSpan.FromSeconds(5) });
            _report.Check("RTSP stages succeed against a responder on this computer", result is { OptionsSucceeded: true, StreamInfoAvailable: true }, string.Join(", ", result.Steps.Select(s => $"{s.Stage}={s.Outcome}")));
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>The video check over both transports against a sender on this computer.</summary>
    private async Task VideoLoopAsync(AppServices services, Ipv4Address address)
    {
        const int Packets = 20;
        var listener = new TcpListener(address.ToIPAddress(), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(address.ToIPAddress(), 0));
        var serverPort = ((IPEndPoint)sender.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        static byte[] Packet(int sequence)
        {
            var packet = new byte[200];
            packet[0] = 0x80;
            packet[1] = 96;
            packet[3] = (byte)sequence;
            return packet;
        }

        async Task<string?> ReadAsync(StreamReader reader)
        {
            try
            {
                return await reader.ReadLineAsync(stop.Token);
            }
            catch (IOException)
            {
                return null;
            }
        }

        async Task ServeAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var clientPort = 0;

                // A client that closes abruptly must not end the responder: the next transport connects again.
                while (client.Connected && await ReadAsync(reader) is { Length: > 0 } line)
                {
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } header && header.IndexOf(':') is > 0 and var colon)
                    {
                        headers[header[..colon]] = header[(colon + 1)..].Trim();
                    }

                    var method = line.Split(' ')[0];
                    var extra = string.Empty;
                    var body = string.Empty;
                    if (method == "DESCRIBE")
                    {
                        body = "v=0\r\ns=test\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\n";
                    }
                    else if (method == "SETUP")
                    {
                        var transport = headers.GetValueOrDefault("Transport") ?? string.Empty;
                        var match = System.Text.RegularExpressions.Regex.Match(transport, @"client_port=(\d+)");
                        clientPort = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                        extra = "Session: selftest\r\n" + (clientPort == 0
                            ? "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n"
                            : $"Transport: RTP/AVP;unicast;client_port={clientPort}-{clientPort + 1};server_port={serverPort}-{serverPort + 1}\r\n");
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: {headers.GetValueOrDefault("CSeq")}\r\n{extra}Content-Length: {body.Length}\r\n\r\n{body}"), stop.Token);
                    if (method != "PLAY")
                    {
                        continue;
                    }

                    for (var sequence = 1; sequence <= Packets; sequence++)
                    {
                        var packet = Packet(sequence);
                        if (clientPort == 0)
                        {
                            await stream.WriteAsync((byte[])[(byte)'$', 0, 0, (byte)packet.Length, .. packet], stop.Token);
                        }
                        else
                        {
                            await sender.SendToAsync(packet, SocketFlags.None, new IPEndPoint(address.ToIPAddress(), clientPort), stop.Token);
                        }
                    }
                }
            }
        }

        var serving = Task.Run(ServeAsync);
        try
        {
            RtspUrl.TryParse($"rtsp://{address}:{port}/video", out var url, out _);
            var result = await services.Rtsp.RunAsync(new RtspTestRequest
            {
                Url = url,
                Target = address,
                Source = address,
                Transports = RtspTransports.Both,
                MediaDuration = TimeSpan.FromSeconds(1),
                Timeout = TimeSpan.FromSeconds(5),
            });
            _report.Check(
                "The video check counts packets over TCP and UDP",
                result.Reception.Count == 2 && result.Reception.All(r => r.Packets == Packets && r.Lost == 0),
                string.Join("; ", result.Reception.Select(r => $"{r.Transport} {r.Packets} packets")) + " " + string.Join(", ", result.Steps.Select(s => $"{s.Stage}={s.Outcome}/{s.Reason}")));
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            try
            {
                await serving;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Stopped.
            }
        }
    }

    private async Task SnmpAsync(AppServices services, Ipv4Address address)
    {
        // RFC 3414, appendix A.3, and one round of each cipher with the cryptography of this Windows.
        var engine = new byte[12];
        engine[11] = 2;
        try
        {
            var key = SnmpSecurity.LocalizeKey(SnmpAuthProtocol.Sha1, "maplesyrup", engine);
            var data = Enumerable.Range(0, 37).Select(i => (byte)i).ToArray();
            var rounds = new[] { SnmpPrivProtocol.Des, SnmpPrivProtocol.Aes128 }.All(protocol =>
            {
                var (encrypted, salt) = SnmpSecurity.Encrypt(protocol, key, 1, 2, 3, data);
                return !encrypted.Take(data.Length).SequenceEqual(data) && SnmpSecurity.Decrypt(protocol, key, 1, 2, salt, encrypted).Take(data.Length).SequenceEqual(data);
            });
            _report.Check(
                "SNMPv3 key derivation and encryption work on this Windows",
                Convert.ToHexString(key) == "6695FEBC9288E36282235FC7151F128497B38F3F" && rounds,
                Convert.ToHexString(key));
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            _report.Check("SNMPv3 key derivation and encryption work on this Windows", false, ex.Message);
        }

        // Nothing listens for SNMP on this port.
        var silent = await services.Snmp.ReadSystemAsync(
            new SnmpRequestOptions { Target = address, Source = address, Port = 9, Timeout = TimeSpan.FromSeconds(1) },
            new SnmpCredential { Community = "selftest" });
        _report.Check("SNMP reports a device that does not answer", silent.Failure is SnmpFailure.PortUnreachable or SnmpFailure.NoAnswer, silent.Failure.ToString());
    }

    private void Reports(AppServices services, AdapterSnapshot adapter, DhcpReport dhcp, IReadOnlyList<RouteView> routes, TraceResult trace)
    {
        var data = new ReportData
        {
            SiteName = "Self-test - самопроверка",
            Interface = adapter,
            Dhcp = dhcp,
            Routes = routes,
            Traceroute = trace,
            Devices = services.Inventory.Records,
            Monitoring = services.Monitor.Stats,
        };
        var builder = new ReportBuilder(services.Fingerprint, Translate.Category);
        try
        {
            var document = builder.Build(data, ReportSections.Default);
            var pdf = PdfExport.Write(document);
            File.WriteAllBytes(Path.Combine(directory, "sample-report.pdf"), pdf);
            var html = HtmlExport.Write(document, "en");
            File.WriteAllText(Path.Combine(directory, "sample-report.html"), html);
            var csv = CsvExport.Write(document, ',');
            File.WriteAllBytes(Path.Combine(directory, "sample-report.csv"), CsvExport.Encode(csv.First(f => f.Suffix.Length == 0).Content));
            var json = JsonExport.Write(data, ReportSections.Default);
            File.WriteAllText(Path.Combine(directory, "sample-report.json"), json);
            using var parsed = JsonDocument.Parse(json);
            _report.Check(
                "PDF, HTML, CSV and JSON reports are written from live data",
                pdf.Length > 20_000 && html.Contains(adapter.Name, StringComparison.Ordinal) && csv.Count >= 3,
                $"PDF {pdf.Length} bytes, {document.Sections.Count} sections");
        }
        catch (Exception ex)
        {
            _report.Check("PDF, HTML, CSV and JSON reports are written from live data", false, ex.ToString());
        }
    }

    private void Sites(AppServices services)
    {
        var devices = services.Inventory.Records.Count;
        var (saved, savedError) = services.Sites.SaveAs("Self-test saved", []);
        var (empty, error) = services.Sites.Create("Self-test empty", string.Empty, copyCurrentSettings: false);
        var left = empty is not null && services.Sites.Open(empty.Id) is null && services.Inventory.Records.Count == 0;
        var back = saved is not null && services.Sites.Open(saved.Id) is null && services.Inventory.Records.Count == devices;
        var guest = services.Sites.OpenGuest() is null && services.Sites.IsGuest && services.Inventory.Records.Count == 0;
        var reopened = saved is not null && services.Sites.Open(saved.Id) is null && services.Inventory.Records.Count == devices;
        var removed = empty is not null && services.Sites.Delete(empty.Id) is null;
        _report.Check(
            "A profile can be saved, left, opened again and deleted, and the guest profile starts empty",
            left && back && guest && reopened && removed, savedError ?? error ?? $"{devices} device(s) kept");
    }

    private void SnmpProfileStorage(AppServices services)
    {
        var profile = new SnmpProfile { Name = "Self-test", Version = SnmpVersion.V3, UserName = "selftest", Auth = SnmpAuthProtocol.Sha256, Priv = SnmpPrivProtocol.Aes128 };
        var secret = new SnmpCredential
        {
            Version = SnmpVersion.V3, UserName = "selftest", Auth = SnmpAuthProtocol.Sha256, AuthPassword = "selftest-auth-1", Priv = SnmpPrivProtocol.Aes128, PrivPassword = "selftest-priv-1",
        };
        var saved = services.SnmpProfiles.Save(profile, secret);
        var read = services.SnmpProfiles.All.FirstOrDefault(p => p.Id == profile.Id) is { } stored ? services.SnmpProfiles.Credential(stored) : null;
        var removed = services.SnmpProfiles.Remove(profile.Id);
        _report.Check(
            "An SNMP profile keeps its secrets in the Windows Credential Manager and removes them",
            saved is null && read?.AuthPassword == secret.AuthPassword && removed is null && services.SnmpProfiles.Credential(profile) is null,
            saved ?? removed ?? string.Empty);
    }

    /// <summary>The whole path a user takes: the program, the elevated helper, the packet monitor of Windows.</summary>
    private async Task CaptureAsync(AppServices services, AdapterSnapshot adapter, Ipv4Address source)
    {
        const string Name = "Packets are captured with the Windows packet monitor and read back";
        var backend = services.CaptureBackends.First(b => b.Id == PktmonBackend.BackendId);
        var availability = await backend.CheckAsync();
        if (!availability.IsAvailable)
        {
            _report.Check(Name, false, availability.Detail);
            return;
        }

        var path = Path.Combine(directory, "selftest-capture" + backend.FileExtension);
        try
        {
            await using var run = await backend.StartAsync(new CaptureRequest
            {
                AdapterId = adapter.Id,
                AdapterName = adapter.Name,
                OutputPath = path,
                Protocol = CaptureProtocol.Udp,
                Port = 53,
                MaxDuration = TimeSpan.FromSeconds(60),
                MaxFileMegabytes = 8,
            });
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                socket.Bind(new IPEndPoint(source.ToIPAddress(), 0));

                // A query for the root servers; whether an answer comes back does not matter.
                byte[] query = [0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 1];
                for (var i = 0; i < 5; i++)
                {
                    await socket.SendToAsync(query, SocketFlags.None, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53));
                    await Task.Delay(300);
                }
            }

            // The events arrive within about a second.
            var live = new List<DecodedPacket>();
            for (var i = 0; i < 20 && !live.Any(p => p.DestinationPort == 53); i++)
            {
                await Task.Delay(250);
                live.AddRange(run.TakeNew().Select(p => PacketDecoder.Decode(p, live.Count + 1)));
            }

            _report.Check("Packets appear while the capture is running", live.Any(p => p.DestinationPort == 53),
                $"{live.Count} packet(s){(run.Status.NoLiveView ? ", no live view" : string.Empty)}");

            var status = await run.StopAsync();
            var packets = File.Exists(path) ? CaptureFile.Read(path).Packets.Select((p, i) => PacketDecoder.Decode(p, i + 1)).ToList() : [];
            _report.Check(Name, status.Problem is null && packets.Any(p => p.DestinationPort == 53), $"{CaptureStatus.Describe(status.Stop)}, {packets.Count} packet(s) {status.Problem}");
        }
        catch (Exception ex) when (ex is CaptureException or CaptureFormatException or IOException or SocketException)
        {
            _report.Check(Name, false, ex.Message);
        }
        finally
        {
            // Captured traffic is not part of a report that is sent to support.
            File.Delete(path);
        }
    }

    private void Credentials(AppServices services)
    {
        const string Key = "selftest:credential";
        var store = services.Platform.Credentials;
        try
        {
            var saved = store.Save(Key, new DeviceCredential("selftest", "пароль-Test-1"));
            var read = store.Read(Key);
            store.Delete(Key);
            _report.Check(
                "A password can be stored in the Windows Credential Manager and removed",
                saved && read is { UserName: "selftest", Password: "пароль-Test-1" } && store.Read(Key) is null);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _report.Check("A password can be stored in the Windows Credential Manager and removed", false, ex.Message);
        }
    }
}

using System.Net;
using System.Net.Sockets;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Windows.Elevation;

namespace FieldNetworkAssistant.Windows.Tests;

/// <summary>The packet monitor of this Windows, driven the way the elevated helper drives it.</summary>
public class PacketCaptureTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void RequireMonitor()
    {
        Require.NetworkChanges();
        Assert.SkipUnless(Elevation.Elevation.IsElevated, "Requires administrator rights.");
        Assert.SkipUnless(WindowsPacketMonitor.IsAvailable, "This Windows has no pktmon.");
    }

    private AdapterSnapshot Connected()
    {
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var adapter = environment.Capture().Adapters.FirstOrDefault(a => a.IsLinkUp && a.Gateways.Count > 0 && a.Addresses.Count > 0);
        Assert.SkipUnless(adapter is not null, "No connected interface with a gateway.");
        output.WriteLine($"{adapter!.Name} {adapter.Id} {adapter.Addresses[0].Address}");
        return adapter;
    }

    private async Task SendAsync(Ipv4Address source, string destination)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(source.ToIPAddress(), 0));

        // A query for the root servers; whether an answer comes back does not matter.
        byte[] query = [0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 1];
        for (var i = 0; i < 5; i++)
        {
            await socket.SendToAsync(query, SocketFlags.None, new IPEndPoint(IPAddress.Parse(destination), 53), Ct);
            await Task.Delay(300, Ct);
        }
    }

    [Fact]
    public async Task Packets_of_one_interface_are_recorded_through_the_filter_and_read_back()
    {
        RequireMonitor();
        var adapter = Connected();
        await using var controller = WindowsPacketMonitor.Create(Elevation.Elevation.CurrentUserSid, new OutputLog(output));
        const string Server = "8.8.8.8";

        var (started, _) = await controller.PerformAsync(PacketMonitorAction.Start,
            new MonitorCaptureRequest { AdapterId = adapter.Id, Protocol = CaptureProtocol.Udp, Host = Server, Port = 53, Seconds = 60, Megabytes = 8 }, Ct);
        output.WriteLine(started.Message);
        Assert.True(started.IsSuccess, started.Message);
        await SendAsync(adapter.Addresses[0].Address, Server);
        var (stopped, state) = await controller.PerformAsync(PacketMonitorAction.Stop, null, Ct);

        Assert.True(stopped.IsSuccess, stopped.Message);
        var content = CaptureFile.Read(state!.File!, cancellationToken: Ct);
        var packets = content.Packets.Select((p, i) => PacketDecoder.Decode(p, i + 1)).ToList();
        foreach (var packet in packets.Take(40))
        {
            output.WriteLine($"{packet.Time:HH:mm:ss.ffffff} {packet.Source} > {packet.Destination} {packet.Protocol} {packet.Info}");
        }

        output.WriteLine($"{packets.Count} packets for 5 queries");
        Assert.Contains(packets, p => p.DestinationIp == Server && p.DestinationPort == 53);
        Assert.All(packets, p => Assert.True(p.SourceIp == Server || p.DestinationIp == Server, p.Info));
        Assert.InRange(packets[0].Time, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));

        await controller.PerformAsync(PacketMonitorAction.Discard, null, Ct);
        Assert.False(File.Exists(state.File));
        Assert.DoesNotContain("VMVFNA", (await WindowsPacketMonitor.RunAsync(["filter", "list"], Ct)).Output);
    }

    [Fact]
    public async Task Filters_of_another_tool_stop_a_capture_before_anything_changes()
    {
        RequireMonitor();
        var adapter = Connected();
        await using var controller = WindowsPacketMonitor.Create(Elevation.Elevation.CurrentUserSid, new OutputLog(output));
        var added = await WindowsPacketMonitor.RunAsync(["filter", "add", "SomeoneElse", "-t", "ICMP"], Ct);
        Assert.Equal(0, added.ExitCode);
        try
        {
            var (result, _) = await controller.PerformAsync(PacketMonitorAction.Start, new MonitorCaptureRequest { AdapterId = adapter.Id }, Ct);

            Assert.False(result.IsSuccess);
            Assert.Contains("SomeoneElse", (await WindowsPacketMonitor.RunAsync(["filter", "list"], Ct)).Output);
        }
        finally
        {
            await WindowsPacketMonitor.RunAsync(["filter", "remove"], Ct);
        }
    }

    [Fact]
    public async Task The_filters_for_neighbour_announcements_are_accepted()
    {
        RequireMonitor();
        var adapter = Connected();
        await using var controller = WindowsPacketMonitor.Create(Elevation.Elevation.CurrentUserSid, new OutputLog(output));

        var (started, _) = await controller.PerformAsync(PacketMonitorAction.Start, new MonitorCaptureRequest { AdapterId = adapter.Id, NeighborsOnly = true, Seconds = 2 }, Ct);
        Assert.True(started.IsSuccess, started.Message);

        // The helper ends it at the time limit by itself.
        MonitorCaptureState? state = null;
        for (var i = 0; i < 100 && state?.Stop != CaptureStop.Duration; i++)
        {
            await Task.Delay(500, Ct);
            state = (await controller.PerformAsync(PacketMonitorAction.Status, null, Ct)).State;
        }

        Assert.Equal(CaptureStop.Duration, state?.Stop);
        Assert.True(File.Exists(state!.File));
        await controller.PerformAsync(PacketMonitorAction.Discard, null, Ct);
    }
}

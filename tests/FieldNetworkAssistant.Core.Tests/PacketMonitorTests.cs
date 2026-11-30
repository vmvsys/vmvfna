using System.IO.Pipelines;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Capture;
using static FieldNetworkAssistant.Core.Tests.PacketFixtures;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>
/// The packet monitor of Windows is simulated here. The texts it prints are copied from a run on Windows Server 2025
/// (build 26100); the real program is exercised by the Windows tests.
/// </summary>
public sealed class PacketMonitorTests : IDisposable
{
    private const string Adapter = "{721CF23D-9B48-4223-93FA-72263C208639}";
    private const string NotRunning = "\nPacket Monitor is not running.\n";
    private const string NoFilters = "Packet Filters:\n    None\n";

    private const string OwnFilters = """
        Packet Filters:
             # Name        MAC Address       EtherType Protocol Port
             - ----        -----------       --------- -------- ----
             1 VMVFNA-DNS                              UDP        53
             2 VMVFNA-LLDP                   LLDP
        """;

    private const string ForeignFilters = """
        Packet Filters:
             # Name        MAC Address       EtherType Protocol Port
             - ----        -----------       --------- -------- ----
             1 MyPing                                  ICMP
        """;

    private const string Components = """
        [
            { "Group":"nat", "Components":[
                { "Name":"vEthernet (nat)", "Type":"Host vNic", "Id":37, "Properties":[ { "Name":"ifIndex", "Value":12 } ] } ] },
            { "Group":"Mellanox", "Components":[
                { "Name":"Mellanox ConnectX-5 Ex Virtual Adapter", "Type":"Miniport", "Id":3, "Properties":[
                    { "Name":"MAC Address", "Value":"7C-ED-8D-85-94-90" },
                    { "Name":"ifGuid", "Value":"{721CF23D-9B48-4223-93FA-72263C208639}" },
                    { "Name":"ifIndex", "Value":5 } ] } ] }
        ]
        """;

    private readonly TempDirectory _dir = new();
    private readonly List<string> _commands = [];
    private string _status = NotRunning;
    private string _filters = NoFilters;
    private int _startExit;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Folder => _dir.File("captures");

    public void Dispose() => _dir.Dispose();

    private Task<(int, string)> Run(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var line = string.Join(' ', arguments);
        _commands.Add(line);
        if (arguments[0] == "etl2pcap")
        {
            File.WriteAllBytes(arguments[3], PcapNgFile([Packet(Arp(1, "10.0.0.5", "10.0.0.1"))]));
        }
        else if (arguments[0] == "start" && _startExit == 0)
        {
            File.WriteAllBytes(arguments[Array.IndexOf(arguments.ToArray(), "--file-name") + 1], new byte[3000]);
        }

        return Task.FromResult(line switch
        {
            "status" => (0, _status),
            "filter list" => (0, _filters),
            "list --json" => (0, Components),
            _ when arguments[0] == "start" => (_startExit, _startExit == 0 ? "Logger Parameters:" : "Packet Monitor is already started."),
            _ => (0, "ok"),
        });
    }

    private PacketMonitorController Controller() => new(Run, Folder);

    private static MonitorCaptureRequest Request() => new() { AdapterId = Adapter, Seconds = 60, Megabytes = 16 };

    [Fact]
    public async Task A_capture_uses_the_component_of_the_interface_and_cleans_up()
    {
        await using var controller = Controller();

        var (started, running) = await controller.PerformAsync(PacketMonitorAction.Start, Request() with { Protocol = CaptureProtocol.Udp, Port = 53, Host = "10.0.0.1" }, Ct);

        Assert.True(started.IsSuccess, started.Message);
        Assert.Equal(CaptureStop.Running, running!.Stop);
        Assert.Equal(3000, running.Bytes);
        Assert.Contains("filter add VMVFNA -t UDP -i 10.0.0.1 -p 53", _commands);
        Assert.Contains(_commands, c => c.StartsWith("start --capture --comp 3 --pkt-size 0 --file-name ", StringComparison.Ordinal) && c.EndsWith(".etl --file-size 16", StringComparison.Ordinal));

        var (stopped, finished) = await controller.PerformAsync(PacketMonitorAction.Stop, null, Ct);

        Assert.True(stopped.IsSuccess, stopped.Message);
        Assert.Equal(CaptureStop.User, finished!.Stop);
        Assert.True(File.Exists(finished.File));
        Assert.Equal(["stop", "filter remove"], _commands.SkipWhile(c => c != "stop").Take(2));
        Assert.Empty(Directory.GetFiles(Folder, "*.etl"));

        await controller.PerformAsync(PacketMonitorAction.Discard, null, Ct);
        Assert.Empty(Directory.GetFiles(Folder));
        Assert.Null((await controller.PerformAsync(PacketMonitorAction.Status, null, Ct)).State);
    }

    [Fact]
    public async Task Without_a_filter_no_filter_is_set_or_removed()
    {
        await using var controller = Controller();

        await controller.PerformAsync(PacketMonitorAction.Start, Request(), Ct);
        await controller.PerformAsync(PacketMonitorAction.Stop, null, Ct);

        Assert.DoesNotContain(_commands, c => c.StartsWith("filter add", StringComparison.Ordinal) || c == "filter remove");
    }

    [Fact]
    public async Task Neighbour_announcements_need_two_filters()
    {
        await using var controller = Controller();

        await controller.PerformAsync(PacketMonitorAction.Start, Request() with { NeighborsOnly = true }, Ct);

        Assert.Equal(["filter add VMVFNA-LLDP -d 0x88cc", "filter add VMVFNA-CDP -m 01-00-0C-CC-CC-CC"],
            _commands.Where(c => c.StartsWith("filter add", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_capture_of_another_tool_is_left_alone()
    {
        _status = "Collected Data:\n    Packet counters\nLogger Parameters:\n    Logger name:        PktMon\n    Log file:           C:\\other.etl\n";
        await using var controller = Controller();

        var (result, _) = await controller.PerformAsync(PacketMonitorAction.Start, Request(), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(["status"], _commands);
    }

    [Fact]
    public async Task Filters_of_another_tool_are_left_alone_and_own_leftovers_are_removed()
    {
        _filters = ForeignFilters;
        await using var controller = Controller();
        var (refused, _) = await controller.PerformAsync(PacketMonitorAction.Start, Request(), Ct);
        Assert.False(refused.IsSuccess);
        Assert.Contains("pktmon filter remove", refused.Message);
        Assert.DoesNotContain("filter remove", _commands);

        _filters = OwnFilters;
        _commands.Clear();
        var (accepted, _) = await controller.PerformAsync(PacketMonitorAction.Start, Request(), Ct);
        Assert.True(accepted.IsSuccess, accepted.Message);
        Assert.Contains("filter remove", _commands);
    }

    [Fact]
    public async Task A_capture_left_behind_by_this_program_is_stopped_first()
    {
        _status = $"Logger name:        PktMon\nLog file:           {Folder}{Path.DirectorySeparatorChar}capture-old.etl\n";
        await using var controller = Controller();

        var (result, _) = await controller.PerformAsync(PacketMonitorAction.Start, Request(), Ct);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(["status", "stop"], _commands.Take(2));
    }

    [Fact]
    public async Task A_failed_start_removes_the_filters_it_added()
    {
        _startExit = 5023;
        await using var controller = Controller();

        var (result, state) = await controller.PerformAsync(PacketMonitorAction.Start, Request() with { Protocol = CaptureProtocol.Icmp }, Ct);

        Assert.False(result.IsSuccess);
        Assert.Null(state);
        Assert.Contains("already started", result.Message);
        Assert.Equal("filter remove", _commands[^1]);
    }

    [Fact]
    public async Task The_duration_limit_stops_the_capture_by_itself()
    {
        await using var controller = Controller();
        await controller.PerformAsync(PacketMonitorAction.Start, Request() with { Seconds = 1 }, Ct);

        MonitorCaptureState? state = null;
        for (var i = 0; i < 100 && state?.Stop != CaptureStop.Duration; i++)
        {
            await Task.Delay(100, Ct);
            state = (await controller.PerformAsync(PacketMonitorAction.Status, null, Ct)).State;
        }

        Assert.Equal(CaptureStop.Duration, state!.Stop);
        Assert.Contains("stop", _commands);
    }

    [Fact]
    public async Task Ending_the_helper_ends_the_capture()
    {
        var controller = Controller();
        await controller.PerformAsync(PacketMonitorAction.Start, Request(), Ct);

        await controller.DisposeAsync();

        Assert.Contains("stop", _commands);
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Theory]
    [InlineData("721CF23D", null, null, null, 60)]
    [InlineData(Adapter, "10.0.0.1 --comp all", null, null, 60)]
    [InlineData(Adapter, null, 0, null, 60)]
    [InlineData(Adapter, null, null, 5000, 60)]
    [InlineData(Adapter, null, null, null, 100000)]
    public async Task Values_that_are_not_what_they_claim_are_refused(string adapter, string? host, int? port, int? vlan, int seconds)
    {
        await using var controller = Controller();

        var (result, _) = await controller.PerformAsync(PacketMonitorAction.Start,
            new MonitorCaptureRequest { AdapterId = adapter, Host = host, Port = port, Vlan = vlan, Seconds = seconds }, Ct);

        Assert.False(result.IsSuccess);
        Assert.Empty(_commands);
    }

    [Fact]
    public async Task An_unknown_interface_is_reported()
    {
        await using var controller = Controller();

        var (result, _) = await controller.PerformAsync(PacketMonitorAction.Start, Request() with { AdapterId = "{00000000-0000-0000-0000-000000000001}" }, Ct);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(_commands, c => c.StartsWith("start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_capture_runs_through_the_helper_protocol_and_the_file_is_copied_out()
    {
        await using var controller = Controller();
        var (client, server) = Pipes();
        var serving = new BrokerServer(new MonitoringBroker(controller)).RunAsync(server, Ct);
        await using var remote = new RemoteAddressBroker(client);
        var backend = new PktmonBackend(remote, () => true);
        var output = _dir.File("out.pcapng");

        await using (var run = await backend.StartAsync(new CaptureRequest { AdapterId = Adapter, OutputPath = output, Protocol = CaptureProtocol.Arp }, Ct))
        {
            Assert.True(run.Status.IsRunning);
            var status = await run.StopAsync();

            Assert.Equal(CaptureStop.User, status.Stop);
            Assert.Null(status.Problem);
            Assert.Equal(new FileInfo(output).Length, status.Bytes);
        }

        Assert.Single(CaptureFile.Read(output, cancellationToken: Ct).Packets);
        Assert.Empty(Directory.GetFiles(Folder));
        Assert.Contains("filter add VMVFNA -d ARP", _commands);
        Assert.NotNull(backend.ValidateFilter(new CaptureRequest { AdapterId = Adapter, OutputPath = output, Bpf = "tcp" }));
        await remote.ShutdownAsync(false, Ct);
        await serving;
    }

    private static (Stream Client, Stream Server) Pipes()
    {
        var up = new Pipe();
        var down = new Pipe();
        return (new Duplex(down.Reader.AsStream(), up.Writer.AsStream()), new Duplex(up.Reader.AsStream(), down.Writer.AsStream()));
    }

    private sealed class Duplex(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => output.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => output.WriteAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                input.Dispose();
                output.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class MonitoringBroker(PacketMonitorController controller) : IAddressBroker
    {
        public Task<BrokerResult> PrepareAsync(CancellationToken cancellationToken = default) => Task.FromResult(BrokerResult.Ok);

        public Task<BrokerResult> AddAsync(string adapterId, Core.Net.Ipv4Address address, int prefixLength, TimeSpan dadTimeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<BrokerResult> RemoveAsync(string adapterId, Core.Net.Ipv4Address address, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<BrokerResult> RemoveAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(BrokerResult.Ok);

        public Task<IReadOnlyList<OwnedAddress>> GetOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OwnedAddress>>([]);

        public Task<(BrokerResult Result, MonitorCaptureState? State)> PacketMonitorAsync(PacketMonitorAction action, MonitorCaptureRequest? request, CancellationToken cancellationToken = default) =>
            controller.PerformAsync(action, request, cancellationToken);
    }
}

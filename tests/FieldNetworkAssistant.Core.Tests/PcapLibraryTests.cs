using FieldNetworkAssistant.Core.Capture;
using static FieldNetworkAssistant.Core.Tests.PacketFixtures;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>
/// The calls into libpcap, with the library of this system and a file as the source of packets: capturing from an
/// interface needs rights that tests do not have. The functions are the same ones Npcap offers on Windows.
/// </summary>
public sealed class PcapLibraryTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static PcapLibrary Library()
    {
        string[] names = OperatingSystem.IsMacOS() ? ["/usr/lib/libpcap.A.dylib"] : OperatingSystem.IsLinux() ? ["libpcap.so.1", "libpcap.so.0.8"] : [];
        var library = names.Select(PcapLibrary.Load).FirstOrDefault(l => l is not null) ?? PcapLibrary.LoadNpcap();
        Assert.SkipWhen(library is null, "No libpcap on this system.");
        return library!;
    }

    private string Source(int count)
    {
        var path = _dir.File("source.pcap");
        var packets = Enumerable.Range(0, count).SelectMany(i => new[]
        {
            Packet(Arp(1, "10.0.0.5", "10.0.0.20"), i * 2),
            Packet(Udp("10.0.0.5", 1000, "10.0.0.20", 2000, [1, 2, 3, 4]), (i * 2) + 1),
        });
        File.WriteAllBytes(path, PcapFile(packets));
        return path;
    }

    private async Task<(CaptureStatus Status, IReadOnlyList<CapturedPacket> Seen, string Output)> Run(CaptureRequest request, int sourcePairs)
    {
        var library = Library();
        var source = Source(sourcePairs);
        var backend = new NpcapBackend(() => library) { Open = (l, _) => l.OpenFile(source) };
        await using var run = await backend.StartAsync(request, Ct);
        for (var i = 0; i < 200 && run.Status.IsRunning; i++)
        {
            await Task.Delay(10, Ct);
        }

        var status = await run.StopAsync();
        return (status, run.TakeNew(), request.OutputPath);
    }

    private CaptureRequest Request() => new() { AdapterId = "{test}", OutputPath = _dir.File("захват.pcap") };

    [Fact]
    public void Filter_expressions_are_checked_by_the_library()
    {
        var library = Library();

        Assert.NotEmpty(library.Version);
        Assert.Null(library.CheckFilter("tcp port 554 and host 10.0.0.5"));
        Assert.Null(library.CheckFilter((Request() with { NeighborsOnly = true }).Expression()));
        Assert.NotNull(library.CheckFilter("tcp port and and"));
        var backend = new NpcapBackend(() => library);
        Assert.Null(backend.ValidateFilter(Request() with { Vlan = 10, Protocol = CaptureProtocol.Udp, Port = 2000 }));
        Assert.NotNull(backend.ValidateFilter(Request() with { Bpf = "nonsense expression" }));
    }

    [Fact]
    public async Task Packets_are_filtered_shown_and_written_by_the_library()
    {
        var (status, seen, output) = await Run(Request() with { Protocol = CaptureProtocol.Udp }, 20);

        Assert.Null(status.Problem);
        Assert.Equal(20, status.Packets);
        Assert.Equal(20, seen.Count);
        var written = CaptureFile.Read(output, cancellationToken: Ct);
        Assert.False(written.Truncated);
        Assert.Equal(20, written.Packets.Count);
        Assert.Equal(seen[3].Data, written.Packets[3].Data);
        Assert.Equal(seen[3].Time, written.Packets[3].Time);
        Assert.All(seen, p => Assert.Equal("UDP", PacketDecoder.Decode(p, 1).Protocol));
        Assert.Equal(new FileInfo(output).Length, status.Bytes);
    }

    [Fact]
    public async Task The_packet_limit_ends_a_capture()
    {
        var (status, _, output) = await Run(Request() with { MaxPackets = 7 }, 50);

        Assert.Equal(CaptureStop.Packets, status.Stop);
        Assert.Equal(7, CaptureFile.Read(output, cancellationToken: Ct).Packets.Count);
    }

    [Fact]
    public async Task The_size_limit_ends_a_capture()
    {
        var (status, _, output) = await Run(Request() with { MaxFileMegabytes = 1 }, 20_000);

        Assert.Equal(CaptureStop.Size, status.Stop);
        Assert.InRange(new FileInfo(output).Length, 1024 * 1024, (1024 * 1024) + 200);
    }

    [Fact]
    public async Task A_wrong_expression_or_a_missing_library_is_reported()
    {
        var library = Library();
        var backend = new NpcapBackend(() => library) { Open = (l, _) => l.OpenFile(Source(1)) };
        await Assert.ThrowsAsync<CaptureException>(() => backend.StartAsync(Request() with { Bpf = "!!!" }, Ct));
        Assert.False(File.Exists(Request().OutputPath));

        var missing = new NpcapBackend(() => null);
        var check = await missing.CheckAsync(Ct);
        Assert.False(check.IsAvailable);
        Assert.Contains("npcap.com", check.Hint);
        await Assert.ThrowsAsync<CaptureException>(() => missing.StartAsync(Request(), Ct));
        Assert.Null(PcapLibrary.Load(_dir.File("no-such-library.dll")));
    }
}

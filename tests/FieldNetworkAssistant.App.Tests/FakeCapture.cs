using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Tests;

namespace FieldNetworkAssistant.App.Tests;

/// <summary>A capture method that hands out prepared packets instead of listening to a network.</summary>
internal sealed class FakeCapture(string id, bool live) : ICaptureBackend
{
    public List<CaptureRequest> Started { get; } = [];

    public CaptureAvailability Availability { get; set; } = new(true, "1.0");

    /// <summary>What "arrives" once a capture runs.</summary>
    public List<byte[]> Packets { get; } =
    [
        PacketFixtures.Arp(1, "192.168.1.60", "192.168.1.1"),
        PacketFixtures.DhcpOffer(),
        PacketFixtures.Lldp(),
        PacketFixtures.Cdp(),
    ];

    public string Id => id;

    public string Name => live ? "Npcap" : "pktmon";

    public bool IsLive => live;

    public bool SupportsExpressions => live;

    public bool NeedsElevation => !live;

    public string FileExtension => live ? ".pcap" : ".pcapng";

    public Task<CaptureAvailability> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(Availability);

    public string? ValidateFilter(CaptureRequest request) => request.Bpf == "wrong" ? "syntax error" : null;

    public Task<ICaptureRun> StartAsync(CaptureRequest request, CancellationToken cancellationToken = default)
    {
        Started.Add(request);
        var packets = Packets.Select((data, i) => PacketFixtures.Packet(data, i * 10)).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(request.OutputPath)!);
        File.WriteAllBytes(request.OutputPath, PacketFixtures.PcapFile(packets));
        return Task.FromResult<ICaptureRun>(new Run(live ? packets : [], request));
    }

    private sealed class Run(List<CapturedPacket> packets, CaptureRequest request) : ICaptureRun
    {
        private readonly DateTime _start = DateTime.UtcNow;
        private CaptureStop _stop = CaptureStop.Running;
        private bool _taken;

        public CaptureStatus Status
        {
            get
            {
                var elapsed = DateTime.UtcNow - _start;
                if (_stop == CaptureStop.Running && elapsed >= request.MaxDuration)
                {
                    _stop = CaptureStop.Duration;
                }

                return new CaptureStatus(_stop, elapsed, packets.Count > 0 ? packets.Count : null, 400);
            }
        }

        public IReadOnlyList<CapturedPacket> TakeNew()
        {
            if (_taken)
            {
                return [];
            }

            _taken = true;
            return packets;
        }

        public Task<CaptureStatus> StopAsync()
        {
            if (_stop == CaptureStop.Running)
            {
                _stop = CaptureStop.User;
            }

            return Task.FromResult(Status);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

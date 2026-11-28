using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// ARP through SendARP and the IPv4 neighbor table. No packet capture driver is needed and the neighbor cache is
/// never flushed.
/// </summary>
public sealed class WindowsArpService : IArpService, IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly IAppLog _log;
    private readonly int _workers;
    private readonly Lock _gate = new();
    private int _started;

    /// <param name="workers">SendARP blocks for seconds on silent addresses, so it runs on dedicated threads.</param>
    public WindowsArpService(IAppLog? log = null, int workers = 64)
    {
        _log = log ?? NullLog.Instance;
        _workers = workers;
    }

    public Task<MacAddress?> ResolveAsync(Ipv4Address target, Ipv4Address source, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<MacAddress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnsureWorkers();
        _work.Add(
            () =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                try
                {
                    var mac = new byte[8];
                    var length = mac.Length;
                    var status = Native.SendARP(Native.ToNative(target), Native.ToNative(source), mac, ref length);
                    MacAddress? result = status == 0 && length == 6 ? MacAddress.FromBytes(mac.AsSpan(0, 6)) : null;
                    completion.TrySetResult(result is { IsZero: false } ? result : null);
                }
                catch (Exception ex)
                {
                    _log.Error("SendARP failed", ex, ("target", target));
                    completion.TrySetException(ex);
                }
            },
            cancellationToken);
        return completion.Task.WaitAsync(cancellationToken);
    }

    public IReadOnlyList<NeighborEntry> GetNeighbors(int interfaceIndex) =>
        Native.ReadTable<Native.NeighborRow>(Native.GetIpNetTable2(Native.AfInet, out var table), table, "GetIpNetTable2")
            .Where(r => r.InterfaceIndex == interfaceIndex)
            .Select(ToEntry)
            .ToList();

    public NeighborEntry? GetNeighbor(int interfaceIndex, Ipv4Address address)
    {
        var row = new Native.NeighborRow
        {
            Family = Native.AfInet,
            Address = Native.ToNative(address),
            InterfaceIndex = (uint)interfaceIndex,
        };
        return Native.GetIpNetEntry2(ref row) == 0 ? ToEntry(row) : null;
    }

    public void Dispose() => _work.CompleteAdding();

    private static NeighborEntry ToEntry(Native.NeighborRow row)
    {
        MacAddress? mac = null;
        if (row.PhysicalAddressLength == 6)
        {
            Span<byte> bytes = stackalloc byte[8];
            MemoryMarshal.Write(bytes, in row.PhysicalAddress);
            mac = MacAddress.FromBytes(bytes[..6]);
        }

        return new NeighborEntry(Native.FromNative(row.Address), mac, (NeighborState)row.State);
    }

    private void EnsureWorkers()
    {
        if (Volatile.Read(ref _started) != 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_started != 0)
            {
                return;
            }

            for (var i = 0; i < _workers; i++)
            {
                new Thread(
                    () =>
                    {
                        foreach (var action in _work.GetConsumingEnumerable())
                        {
                            action();
                        }
                    },
                    maxStackSize: 256 * 1024)
                {
                    IsBackground = true,
                    Name = $"arp-{i}",
                }.Start();
            }

            Volatile.Write(ref _started, 1);
        }
    }
}

using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

// The picture of the last visit: the saved scan of the open profile is shown again, and the next scan is compared
// with it.
public sealed partial class ScannerViewModel
{
    private Ipv4Subnet? _restored;

    public void Restore(ScanSnapshot snapshot)
    {
        if (IsScanning || snapshot.Subnet.PrefixLength < SubnetScanner.MinPrefixLength || snapshot.Subnet.PrefixLength > 30)
        {
            return;
        }

        SubnetText = snapshot.Subnet.ToString();
        _followSuggestions = false;
        Prepare(snapshot.Subnet);
        foreach (var address in snapshot.Subnet.Hosts())
        {
            _results[address] = new HostResult { Address = address, State = HostState.NoResponse };
        }

        foreach (var host in snapshot.Hosts.Where(h => snapshot.Subnet.ContainsHost(h.Address)))
        {
            _results[host.Address] = new HostResult
            {
                Address = host.Address,
                State = host.State,
                Mac = host.Mac,
                Vendor = host.Vendor,
                HostName = host.HostName,
                PingMs = host.PingMs,
                Arp = host.State == HostState.ArpOnly ? ArpEvidence.Fresh : ArpEvidence.None,
                IsLocal = host.IsLocal,
                Ports = host.OpenPorts.Select(p => new PortResult(p, PortStatus.Open, 0)).ToList(),
                UdpPorts = (host.OpenUdpPorts ?? []).Select(p => new PortResult(p, PortStatus.Open, 0)).ToList(),
                PortsScanned = snapshot.ScannedPorts.Count > 0 || snapshot.ScannedUdpPorts is { Count: > 0 },
                LastSeen = snapshot.Taken,
            };
        }

        // The computer's own address is not a device of the site; it may well be another one today.
        _watch.Baseline(_results.Values.Where(r => !r.IsLocal));
        _restored = snapshot.Subnet;
        var (taken, interfaceName, found) = (snapshot.Taken, snapshot.InterfaceName, _results.Values.Count(r => r.IsPresent));
        AddLog(new ScanLogRow(DateTimeOffset.Now, () => L.F("Saved scan of {0} on '{1}': {2} device(s). Scan again to see what changed since then.", ReportBuilder.Time(taken), interfaceName, found)));
        ShowBlock();
        UpdateCounts();
        SetProgress(() => L.F("Showing the saved scan of {0}.", ReportBuilder.Time(taken)));
    }
}

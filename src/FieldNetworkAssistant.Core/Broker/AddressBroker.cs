using FieldNetworkAssistant.Core.Capture;
using System.Diagnostics;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Broker;

public sealed record AddressBrokerOptions
{
    /// <summary>The packet monitor of Windows; absent where there is none.</summary>
    public PacketMonitorController? PacketMonitor { get; init; }

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    public AdapterPolicy Policy { get; init; } = AdapterPolicy.Default;

    public IDhcpRenewer? Dhcp { get; init; }

    public IIpConfigurator? Configurator { get; init; }

    /// <summary>Saved Wi-Fi profiles, for the requests that need administrator rights.</summary>
    public IWifiProfileStore? WifiProfiles { get; init; }

    /// <summary>How long to wait for Windows to show new IP settings.</summary>
    public TimeSpan ApplyTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Performs the privileged changes and keeps the ownership registry. All safety rules are enforced here, because this
/// code runs in the elevated process and must not trust its caller.
/// </summary>
public sealed class AddressBroker : IAddressBroker
{
    private readonly INetworkEnvironment _environment;
    private readonly IUnicastAddressApi _api;
    private readonly IOwnedAddressStore _store;
    private readonly IAppLog _log;
    private readonly AddressBrokerOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile AdapterPolicy _policy;

    public AddressBroker(INetworkEnvironment environment, IUnicastAddressApi api, IOwnedAddressStore store, IAppLog? log = null, AddressBrokerOptions? options = null)
    {
        _environment = environment;
        _api = api;
        _store = store;
        _log = log ?? NullLog.Instance;
        _options = options ?? new AddressBrokerOptions();
        _policy = _options.Policy;
    }

    /// <summary>Which interfaces may receive addresses. Removal of owned addresses is always allowed.</summary>
    public AdapterPolicy Policy
    {
        get => _policy;
        set => _policy = value;
    }

    public Task<BrokerResult> PrepareAsync(CancellationToken cancellationToken = default) => Task.FromResult(BrokerResult.Ok);

    public async Task<IReadOnlyList<OwnedAddress>> GetOwnedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _store.Load();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrokerResult> AddAsync(string adapterId, Ipv4Address address, int prefixLength, TimeSpan dadTimeout, CancellationToken cancellationToken = default)
    {
        if (prefixLength is < SubnetProfile.MinPrefixLength or > SubnetProfile.MaxPrefixLength)
        {
            return new(BrokerStatus.Rejected, L.F("Prefix length /{0} is not allowed.", prefixLength));
        }

        if (!address.IsAssignableUnicast || !new Ipv4Subnet(address, prefixLength).ContainsHost(address))
        {
            return new(BrokerStatus.Rejected, L.F("{0}/{1} is not a usable host address.", address, prefixLength));
        }

        dadTimeout = TimeSpan.FromSeconds(Math.Clamp(dadTimeout.TotalSeconds, 0.5, 30));
        AdapterSnapshot adapter;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = _environment.Capture();
            var found = snapshot.FindAdapter(adapterId);
            if (found is null)
            {
                return new(BrokerStatus.AdapterUnavailable, L.T("The network adapter is not present."));
            }

            adapter = found;
            if (_policy.Refusal(adapter) is { } refusal)
            {
                return new(BrokerStatus.Rejected, L.F("'{0}' was not modified. {1}", adapter.Name, refusal));
            }

            if (!adapter.IsLinkUp)
            {
                return new(BrokerStatus.AdapterUnavailable, L.F("'{0}' has no link.", adapter.Name));
            }

            var holder = snapshot.Adapters.FirstOrDefault(a => a.Addresses.Any(x => x.Address == address));
            if (holder is not null)
            {
                return new(BrokerStatus.AlreadyExists, L.F("{0} is already configured on '{1}'.", address, holder.Name));
            }

            // Record the intent first: if the process dies right after the API call the address can still be recovered.
            var pending = new OwnedAddress(adapter.Id, address, prefixLength, 0, DateTimeOffset.UtcNow);
            try
            {
                var entries = Prune(_store.Load(), snapshot);
                entries.Add(pending);
                _store.Save(entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Error("Ownership registry is not writable", ex);
                return new(BrokerStatus.Failed, L.F("The address was not added because it could not be recorded: {0}", ex.Message));
            }

            var code = _api.Create(adapter.Luid, address, prefixLength);
            if (code != Win32Error.Success)
            {
                Forget(adapter.Id, address);
                _log.Warn("CreateUnicastIpAddressEntry failed", ("adapter", adapter.Name), ("address", address), ("error", code));
                return code switch
                {
                    Win32Error.AccessDenied => new(BrokerStatus.AccessDenied, L.T("Windows denied the change. Administrator rights are required.")),
                    Win32Error.ObjectAlreadyExists => new(BrokerStatus.AlreadyExists, L.F("{0} already exists on '{1}'.", address, adapter.Name)),
                    _ => new(BrokerStatus.Failed, L.F("Windows could not add {0}/{1}: error {2}.", address, prefixLength, code)),
                };
            }

            var live = _api.Get(adapter.Luid, address);
            if (live is not null)
            {
                var entries = _store.Load().Where(e => !SameAddress(e, adapter.Id, address)).ToList();
                entries.Add(pending with { CreationTimestamp = live.CreationTimestamp });
                _store.Save(entries);
            }
        }
        finally
        {
            _gate.Release();
        }

        BrokerResult result;
        try
        {
            result = await WaitForDadAsync(adapter, address, dadTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RemoveAsync(adapter.Id, address, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (result.IsSuccess)
        {
            result = await VerifyDhcpPreservedAsync(adapter, address).ConfigureAwait(false);
        }

        if (result.IsSuccess)
        {
            _log.Info("Secondary address added", ("adapter", adapter.Name), ("address", $"{address}/{prefixLength}"));
        }
        else
        {
            await RemoveAsync(adapter.Id, address, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>The monitor checks every value itself and refuses to disturb a capture it did not start.</summary>
    public Task<(BrokerResult Result, MonitorCaptureState? State)> PacketMonitorAsync(PacketMonitorAction action, MonitorCaptureRequest? request, CancellationToken cancellationToken = default) =>
        _options.PacketMonitor is { } monitor
            ? monitor.PerformAsync(action, request, cancellationToken)
            : Task.FromResult<(BrokerResult, MonitorCaptureState?)>((new BrokerResult(BrokerStatus.Rejected, L.T("Packet capture is not available.")), null));

    public async Task<BrokerResult> RenewDhcpAsync(string adapterId, CancellationToken cancellationToken = default)
    {
        if (_options.Dhcp is not { } dhcp)
        {
            return new(BrokerStatus.Rejected, L.T("Renewing the DHCP lease is not available."));
        }

        var adapter = _environment.Capture().FindAdapter(adapterId);
        if (adapter is null)
        {
            return new(BrokerStatus.AdapterUnavailable, L.T("The network adapter is not present."));
        }

        if (_policy.Refusal(adapter) is { } refusal)
        {
            return new(BrokerStatus.Rejected, L.F("'{0}' was not modified. {1}", adapter.Name, refusal));
        }

        if (!adapter.DhcpEnabled)
        {
            return new(BrokerStatus.Rejected, L.F("'{0}' does not use DHCP; nothing was changed.", adapter.Name));
        }

        if (!adapter.IsLinkUp)
        {
            return new(BrokerStatus.AdapterUnavailable, L.F("'{0}' has no link.", adapter.Name));
        }

        _log.Info("DHCP renewal requested by the user", ("adapter", adapter.Name));
        var code = await Task.Run(() => dhcp.Renew(adapter), cancellationToken).ConfigureAwait(false);
        if (code == Win32Error.Success)
        {
            return new(BrokerStatus.Success, L.F("The DHCP lease of '{0}' was renewed.", adapter.Name));
        }

        _log.Warn("DHCP renewal failed", ("adapter", adapter.Name), ("error", code));
        return code == Win32Error.AccessDenied
            ? new(BrokerStatus.AccessDenied, L.T("Windows denied the change. Administrator rights are required."))
            : new(BrokerStatus.Failed, L.F("Windows could not renew the lease of '{0}': error {1}.", adapter.Name, code));
    }

    public async Task<BrokerResult> SetIpv4Async(string adapterId, Ipv4Configuration configuration, CancellationToken cancellationToken = default)
    {
        if (_options.Configurator is not { } configurator)
        {
            return new(BrokerStatus.Rejected, L.T("Changing the IP settings is not available."));
        }

        if (configuration.Validate() is { } problem)
        {
            return new(BrokerStatus.Rejected, problem);
        }

        AdapterSnapshot adapter;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = _environment.Capture();
            var found = snapshot.FindAdapter(adapterId);
            if (found is null)
            {
                return new(BrokerStatus.AdapterUnavailable, L.T("The network adapter is not present."));
            }

            adapter = found;
            if (_policy.Refusal(adapter) is { } refusal)
            {
                return new(BrokerStatus.Rejected, L.F("'{0}' was not modified. {1}", adapter.Name, refusal));
            }

            if (!configuration.Dhcp
                && snapshot.Adapters.FirstOrDefault(a => a.Id != adapter.Id && a.Addresses.Any(x => x.Address == configuration.Address)) is { } holder)
            {
                return new(BrokerStatus.AlreadyExists, L.F("{0} is already configured on '{1}'.", configuration.Address, holder.Name));
            }
        }
        finally
        {
            _gate.Release();
        }

        // Changing the stored configuration replaces the addresses of the interface; ours go first, in an orderly way.
        foreach (var own in (await GetOwnedAsync(cancellationToken).ConfigureAwait(false)).Where(o => o.AdapterId.Equals(adapter.Id, StringComparison.OrdinalIgnoreCase)))
        {
            var removed = await RemoveAsync(own.AdapterId, own.Address, cancellationToken).ConfigureAwait(false);
            if (!removed.IsSuccess && removed.Status != BrokerStatus.NotOwned)
            {
                return removed;
            }
        }

        _log.Info("IP settings change requested by the user", ("adapter", adapter.Name), ("dhcp", configuration.Dhcp),
            ("address", configuration.Dhcp ? null : $"{configuration.Address}/{configuration.PrefixLength}"), ("gateway", configuration.Gateway), ("dns", string.Join(' ', configuration.DnsServers)));
        var (code, detail) = await configurator.ApplyAsync(adapter, configuration, cancellationToken).ConfigureAwait(false);
        if (code != Win32Error.Success)
        {
            _log.Warn("Windows did not apply the IP settings", ("adapter", adapter.Name), ("error", code), ("detail", detail));
            return code == Win32Error.AccessDenied
                ? new(BrokerStatus.AccessDenied, L.T("Windows denied the change. Administrator rights are required."))
                : new(BrokerStatus.Failed, L.F("Windows could not change the settings of '{0}' (error {1}). {2}", adapter.Name, code, detail));
        }

        return await ConfirmAsync(adapter, configuration, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(BrokerResult Result, string? Key)> ReadWifiKeyAsync(string adapterId, string profile, CancellationToken cancellationToken = default)
    {
        var (store, adapter, refusal) = WifiRequest(adapterId, profile, L.T("Reading saved Wi-Fi passwords is not available."));
        if (refusal is not null)
        {
            return (refusal, null);
        }

        // The fact is recorded; neither the network name nor the password is.
        _log.Info("A saved Wi-Fi password was requested by the user", ("adapter", adapter!.Name));
        var key = await WifiProfiles.ReadKeyAsync(store!, adapter.Id, profile, cancellationToken).ConfigureAwait(false);
        return key.State switch
        {
            WifiKeyState.Found => (BrokerResult.Ok, key.Key),
            WifiKeyState.NoKey => (new(BrokerStatus.Failed, L.T("This network has no shared password.")), null),
            WifiKeyState.NeedsElevation => (new(BrokerStatus.AccessDenied, L.T("Windows did not reveal the password, even with administrator rights.")), null),
            _ => (new(BrokerStatus.Failed, key.Message ?? L.T("Windows did not return the saved profile.")), null),
        };
    }

    public async Task<BrokerResult> DeleteWifiProfileAsync(string adapterId, string profile, CancellationToken cancellationToken = default)
    {
        var (store, adapter, refusal) = WifiRequest(adapterId, profile, L.T("Removing saved Wi-Fi profiles is not available."));
        if (refusal is not null)
        {
            return refusal;
        }

        _log.Info("Removal of a saved Wi-Fi profile requested by the user", ("adapter", adapter!.Name));
        var result = await store!.DeleteProfileAsync(adapter.Id, profile, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            WifiProfileStatus.Done => BrokerResult.Ok,
            WifiProfileStatus.AccessDenied => new(BrokerStatus.AccessDenied, L.T("Windows denied the change. Administrator rights are required.")),
            _ => new(BrokerStatus.Failed, result.Message ?? L.T("Windows did not remove the profile.")),
        };
    }

    private (IWifiProfileStore? Store, AdapterSnapshot? Adapter, BrokerResult? Refusal) WifiRequest(string adapterId, string profile, string unavailable)
    {
        if (_options.WifiProfiles is not { } store)
        {
            return (null, null, new(BrokerStatus.Rejected, unavailable));
        }

        if (string.IsNullOrEmpty(profile) || profile.Length > 255)
        {
            return (null, null, new(BrokerStatus.Rejected, L.T("Invalid adapter or profile.")));
        }

        var adapter = _environment.Capture().FindAdapter(adapterId);
        return adapter is null ? (null, null, new(BrokerStatus.AdapterUnavailable, L.T("The network adapter is not present.")))
            : adapter.Kind != AdapterKind.Wireless ? (null, null, new(BrokerStatus.Rejected, L.T("Invalid adapter or profile.")))
            : (store, adapter, null);
    }

    /// <summary>Reports success only when Windows shows what was asked for.</summary>
    private async Task<BrokerResult> ConfirmAsync(AdapterSnapshot adapter, Ipv4Configuration wanted, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var now = _environment.Capture().FindAdapter(adapter.Id);
            if (now is not null && now.DhcpEnabled == wanted.Dhcp)
            {
                if (wanted.Dhcp)
                {
                    return new(BrokerStatus.Success, L.F("'{0}' now gets its settings from DHCP.", adapter.Name));
                }

                var address = now.Addresses.FirstOrDefault(a => a.Address == wanted.Address);
                if (address is { State: DadState.Duplicate })
                {
                    return new(BrokerStatus.Conflict, L.F("The settings are stored, but another device already uses {0}.", wanted.Address));
                }

                // Without a cable Windows keeps the address in a tentative state; the settings are stored all the same.
                if (address is not null && (address.State is DadState.Preferred or DadState.Deprecated || !now.IsLinkUp))
                {
                    return new(BrokerStatus.Success, L.F("'{0}' now uses {1}/{2}.", adapter.Name, wanted.Address, wanted.PrefixLength));
                }
            }

            if (deadline.Elapsed > _options.ApplyTimeout)
            {
                return new(BrokerStatus.Failed, L.F("Windows accepted the change, but '{0}' does not show the new settings yet. Check the interface.", adapter.Name));
            }

            await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<BrokerResult> RemoveAsync(string adapterId, Ipv4Address address, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = _environment.Capture();
            var entry = _store.Load().LastOrDefault(e => SameAddress(e, adapterId, address));
            return entry is null
                ? new(BrokerStatus.NotOwned, L.F("{0} was not added by this application; it was left untouched.", address))
                : RemoveEntry(entry, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Ownership registry is not accessible", ex);
            return new(BrokerStatus.Failed, L.F("The ownership registry is not accessible: {0}", ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrokerResult> RemoveAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = _environment.Capture();
            var failures = new List<BrokerResult>();
            foreach (var entry in _store.Load().ToList())
            {
                var result = RemoveEntry(entry, snapshot);

                // "NotOwned" means someone else re-created the address, which is a correct reason to leave it.
                if (!result.IsSuccess && result.Status != BrokerStatus.NotOwned)
                {
                    failures.Add(result);
                }
            }

            return failures.Count == 0
                ? BrokerResult.Ok
                : new(failures[0].Status, string.Join(" ", failures.Select(f => f.Message)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Ownership registry is not accessible", ex);
            return new(BrokerStatus.Failed, L.F("The ownership registry is not accessible: {0}", ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    private BrokerResult RemoveEntry(OwnedAddress entry, NetworkSnapshot snapshot)
    {
        var adapter = snapshot.FindAdapter(entry.AdapterId);
        if (adapter is null)
        {
            // Addresses created this way live only as long as the adapter object does. The record is kept anyway: an
            // adapter can be missing from a single reading, and forgetting the address then would orphan it. A record
            // that no longer matches anything is harmless and is dropped once the adapter is seen without it.
            return new(BrokerStatus.Success, L.F("Adapter is gone; {0} no longer exists.", entry.Address));
        }

        var live = _api.Get(adapter.Luid, entry.Address);
        if (live is null)
        {
            Forget(entry.AdapterId, entry.Address);
            return BrokerResult.Ok;
        }

        if (!OwnershipRules.Matches(entry, adapter.Id, live))
        {
            Forget(entry.AdapterId, entry.Address);
            _log.Warn("Address no longer matches the ownership record; left in place", ("adapter", adapter.Name), ("address", entry.Address));
            return new(BrokerStatus.NotOwned, L.F("{0} was re-configured outside the application; it was left in place.", entry.Address));
        }

        var code = _api.Delete(adapter.Luid, entry.Address);
        if (code is Win32Error.Success or Win32Error.NotFound)
        {
            Forget(entry.AdapterId, entry.Address);
            _log.Info("Secondary address removed", ("adapter", adapter.Name), ("address", entry.Address));
            return BrokerResult.Ok;
        }

        _log.Warn("DeleteUnicastIpAddressEntry failed", ("adapter", adapter.Name), ("address", entry.Address), ("error", code));
        return code == Win32Error.AccessDenied
            ? new(BrokerStatus.AccessDenied, L.T("Windows denied the change. Administrator rights are required."))
            : new(BrokerStatus.Failed, L.F("Windows could not remove {0}: error {1}.", entry.Address, code));
    }

    private async Task<BrokerResult> WaitForDadAsync(AdapterSnapshot adapter, Ipv4Address address, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var live = _api.Get(adapter.Luid, address);
            if (live is null)
            {
                return new(BrokerStatus.Failed, L.F("{0} disappeared while it was being configured.", address));
            }

            if (live.State is DadState.Preferred or DadState.Deprecated)
            {
                return BrokerResult.Ok;
            }

            if (live.State == DadState.Duplicate)
            {
                _log.Warn("Address conflict detected", ("adapter", adapter.Name), ("address", address));
                return new(BrokerStatus.Conflict, L.F("{0} is already used by another device.", address));
            }

            if (elapsed.Elapsed > timeout)
            {
                return new(BrokerStatus.Failed, L.F("Windows did not finish checking {0} in {1:0} s (is the link down?).", address, timeout.TotalSeconds));
            }

            await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Safety net: if adding the address turned DHCP off, undo the change.</summary>
    private Task<BrokerResult> VerifyDhcpPreservedAsync(AdapterSnapshot before, Ipv4Address added)
    {
        var after = _environment.Capture().FindAdapter(before.Id);
        if (after is null)
        {
            return Task.FromResult(new BrokerResult(BrokerStatus.AdapterUnavailable, L.T("The adapter disappeared.")));
        }

        if (before.DhcpEnabled && !after.DhcpEnabled)
        {
            _log.Error("DHCP was disabled after adding an address; rolling back", null, ("adapter", before.Name), ("address", added));
            return Task.FromResult(new BrokerResult(BrokerStatus.Failed, L.F("Windows reports DHCP as disabled after adding {0}. The address was removed.", added)));
        }

        if (!before.Gateways.SequenceEqual(after.Gateways) || !before.DnsServers.SequenceEqual(after.DnsServers))
        {
            _log.Warn(
                L.T("Gateway or DNS changed while an address was being added (usually a DHCP renewal)"),
                ("adapter", before.Name),
                ("gatewayBefore", string.Join(' ', before.Gateways)),
                ("gatewayAfter", string.Join(' ', after.Gateways)),
                ("dnsBefore", string.Join(' ', before.DnsServers)),
                ("dnsAfter", string.Join(' ', after.DnsServers)));
        }

        return Task.FromResult(BrokerResult.Ok);
    }

    /// <summary>Drops records for addresses that no longer exist on adapters that are present.</summary>
    private static List<OwnedAddress> Prune(IReadOnlyList<OwnedAddress> entries, NetworkSnapshot snapshot) =>
        entries.Where(e =>
        {
            var adapter = snapshot.FindAdapter(e.AdapterId);
            return adapter is null || adapter.Addresses.Any(a => OwnershipRules.Matches(e, adapter.Id, a));
        }).ToList();

    private void Forget(string adapterId, Ipv4Address address) =>
        _store.Save(_store.Load().Where(e => !SameAddress(e, adapterId, address)).ToList());

    private static bool SameAddress(OwnedAddress entry, string adapterId, Ipv4Address address) =>
        entry.Address == address && string.Equals(entry.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase);
}

using System.Collections.Concurrent;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Configuration;

public sealed record ConfigurationStatus
{
    public bool Running { get; init; }

    /// <summary>Changes are being applied right now.</summary>
    public bool Busy { get; init; }

    public string? AdapterId { get; init; }

    public LinkState Link { get; init; } = LinkState.AdapterMissing;

    public IReadOnlyList<ProfileStatus> Profiles { get; init; } = [];

    public string Message { get; init; } = L.T("Automatic configuration is stopped.");

    /// <summary>Set when something failed; shown to the user until the next successful start.</summary>
    public string? Error { get; init; }
}

public sealed record AutoConfigurationOptions
{
    /// <summary>Quiet period after a change notification, so one reconfiguration is handled once.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>Safety net in case a notification is missed, and the clock for the DHCP wait.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    public int ParallelAdditions { get; init; } = 4;

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>Keeps the selected adapter present in all selected subnets while running.</summary>
public sealed class AutoConfigurationService : IAsyncDisposable
{
    private readonly INetworkEnvironment _environment;
    private readonly IAddressBroker _broker;
    private readonly IArpService _arp;
    private readonly SettingsService _settings;
    private readonly IAppLog _log;
    private readonly AutoConfigurationOptions _options;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _reconciling = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ConcurrentDictionary<SubnetProfile, string> _failures = new();

    private CancellationTokenSource? _stop;
    private Task? _loop;
    private string? _adapterId;
    private DateTimeOffset? _linkUpSince;

    // Windows removes the APIPA address as soon as a manual one exists, so "DHCP gave up" has to be remembered.
    private bool _dhcpGaveUp;

    // Identity of the network the added addresses were checked on; each part is null until it is known.
    private string? _gateways;
    private string? _leasedSubnets;
    private string? _ssid;
    private long? _connectionCount;
    private string _networkKey = string.Empty;

    private readonly IWirelessInfoProvider _wireless;

    public AutoConfigurationService(INetworkEnvironment environment, IAddressBroker broker, IArpService arp, SettingsService settings, IAppLog? log = null, AutoConfigurationOptions? options = null, IWirelessInfoProvider? wireless = null)
    {
        _wireless = wireless ?? NoWirelessInfo.Instance;
        _environment = environment;
        _broker = broker;
        _arp = arp;
        _settings = settings;
        _log = log ?? NullLog.Instance;
        _options = options ?? new AutoConfigurationOptions();
        _environment.Changed += OnChanged;
        _settings.Changed += OnChanged;
        _wireless.Changed += OnChanged;
    }

    /// <summary>Raised on a background thread.</summary>
    public event EventHandler<ConfigurationStatus>? StatusChanged;

    public ConfigurationStatus Status { get; private set; } = new();

    public bool IsRunning => _loop is { IsCompleted: false };

    public async Task<BrokerResult> StartAsync(string adapterId, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopLoopAsync().ConfigureAwait(false);
            _failures.Clear();
            _linkUpSince = null;
            _dhcpGaveUp = false;
            _networkKey = string.Empty;
            ForgetNetwork();

            Publish(new ConfigurationStatus { AdapterId = adapterId, Busy = true, Message = L.T("Requesting permission to change IP addresses...") });
            var prepared = await _broker.PrepareAsync(cancellationToken).ConfigureAwait(false);
            if (!prepared.IsSuccess)
            {
                Publish(new ConfigurationStatus { AdapterId = adapterId, Error = prepared.Message });
                return prepared;
            }

            _adapterId = adapterId;

            // A cable that was already connected when the user pressed Start has had its chance to get a lease.
            var adapter = _environment.Capture().FindAdapter(adapterId);
            if (adapter is { IsLinkUp: true })
            {
                _linkUpSince = _options.Time.GetUtcNow();
            }

            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
            _log.Info("Automatic configuration started", ("adapter", adapter?.Name ?? adapterId));
            return BrokerResult.Ok;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task<BrokerResult> StopAsync(bool removeAddresses, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopLoopAsync().ConfigureAwait(false);
            var result = BrokerResult.Ok;
            if (removeAddresses && (await _broker.GetOwnedAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                Publish(Status with { Running = false, Busy = true, Message = L.T("Removing added addresses...") });
                result = await _broker.RemoveAllAsync(cancellationToken).ConfigureAwait(false);
            }

            Publish(new ConfigurationStatus
            {
                AdapterId = _adapterId,
                Error = result.IsSuccess ? null : result.Message,
                Message = removeAddresses && result.IsSuccess
                    ? L.T("Automatic configuration is stopped. Added addresses were removed.")
                    : L.T("Automatic configuration is stopped."),
            });
            _log.Info("Automatic configuration stopped", ("removeAddresses", removeAddresses), ("result", result.Status));
            return result;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Forgets earlier failures and evaluates again.</summary>
    public void Retry()
    {
        _failures.Clear();
        Signal();
    }

    public async ValueTask DisposeAsync()
    {
        _environment.Changed -= OnChanged;
        _settings.Changed -= OnChanged;
        _wireless.Changed -= OnChanged;
        await StopLoopAsync().ConfigureAwait(false);
    }

    private void OnChanged(object? sender, EventArgs e) => Signal();

    private void Signal()
    {
        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending.
        }
    }

    private async Task StopLoopAsync()
    {
        if (_stop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        _stop.Dispose();
        _stop = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                string? fatal = null;
                try
                {
                    fatal = await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Top of the background loop: show the error and try again on the next change.
                    _log.Error("Automatic configuration pass failed", ex);
                    Publish(Status with { Running = true, Busy = false, Error = L.F("Configuration check failed: {0}", ex.Message) });
                }

                if (fatal is not null)
                {
                    Publish(Status with { Running = false, Busy = false, Error = fatal, Message = L.T("Automatic configuration is stopped.") });
                    return;
                }

                if (await _signal.WaitAsync(_options.PollInterval, cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(_options.Debounce, cancellationToken).ConfigureAwait(false);
                    _signal.Wait(0, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user.
        }
    }

    /// <summary>One evaluate-and-apply pass. Returns a message when automatic configuration cannot continue.</summary>
    private async Task<string?> ReconcileAsync(CancellationToken cancellationToken)
    {
        await _reconciling.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var adapterId = _adapterId!;
            var plan = await EvaluateAsync(adapterId, cancellationToken).ConfigureAwait(false);
            string? error = null;
            if (plan.Removals.Count > 0 || plan.Additions.Count > 0)
            {
                Publish(ToStatus(plan, adapterId, busy: true, null));

                foreach (var removal in plan.Removals)
                {
                    _log.Info("Removing address", ("address", removal.Address.Address), ("reason", removal.Reason));
                    var result = await _broker.RemoveAsync(removal.Address.AdapterId, removal.Address.Address, cancellationToken).ConfigureAwait(false);
                    if (result.IsFatal)
                    {
                        return result.Message;
                    }

                    if (!result.IsSuccess && result.Status != BrokerStatus.NotOwned)
                    {
                        error = result.Message;
                    }
                }

                string? fatal = null;
                using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                try
                {
                    await Parallel.ForEachAsync(
                        plan.Additions,
                        new ParallelOptions { MaxDegreeOfParallelism = _options.ParallelAdditions, CancellationToken = abort.Token },
                        async (profile, token) =>
                        {
                            var message = await ApplyProfileAsync(adapterId, profile, token).ConfigureAwait(false);
                            if (message is not null)
                            {
                                fatal = message;
                                await abort.CancelAsync().ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (fatal is not null && !cancellationToken.IsCancellationRequested)
                {
                    // Remaining additions were abandoned because of the fatal error.
                }

                if (fatal is not null)
                {
                    return fatal;
                }

                plan = await EvaluateAsync(adapterId, cancellationToken).ConfigureAwait(false);
                if (plan.Removals.Count > 0 || plan.Additions.Count > 0)
                {
                    Signal();
                }
            }

            Publish(ToStatus(plan, adapterId, busy: false, error));
            return null;
        }
        finally
        {
            _reconciling.Release();
        }
    }

    private async Task<Plan> EvaluateAsync(string adapterId, CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        var snapshot = _environment.Capture();
        var owned = await _broker.GetOwnedAsync(cancellationToken).ConfigureAwait(false);
        var adapter = snapshot.FindAdapter(adapterId);
        var now = _options.Time.GetUtcNow();

        if (adapter is { IsLinkUp: true })
        {
            _linkUpSince ??= now;
        }
        else
        {
            _linkUpSince = null;
            _dhcpGaveUp = false;
            ForgetNetwork();
        }

        // A different network (new link, lease or gateway) invalidates earlier failures.
        var key = adapter is null || !adapter.IsLinkUp
            ? "down"
            : string.Join(
                ' ',
                adapter.Addresses.Where(a => a.Origin == AddressOrigin.Dhcp).Select(a => $"{a.Address}/{a.PrefixLength}")
                    .Concat(adapter.Gateways.Select(g => g.ToString())));
        if (key != _networkKey)
        {
            _networkKey = key;
            _failures.Clear();
        }

        var dhcpWait = TimeSpan.FromSeconds(settings.DhcpWaitSeconds);
        var linkUpFor = _linkUpSince is { } since ? now - since : TimeSpan.Zero;
        var plan = ConfigurationPlanner.Create(new PlanInput
        {
            Snapshot = snapshot,
            AdapterId = adapterId,
            Profiles = settings.Profiles,
            Owned = owned,
            Failures = _failures,
            LinkUpFor = _dhcpGaveUp && linkUpFor < dhcpWait ? dhcpWait : linkUpFor,
            DhcpWait = dhcpWait,
            Policy = new AdapterPolicy(settings.AllowVirtualAdapters),
            NetworkChanged = DetectNetworkChange(adapter, settings),
        });

        if (plan.Link == LinkState.Apipa)
        {
            _dhcpGaveUp = true;
        }
        else if (plan.Link == LinkState.DhcpReady)
        {
            _dhcpGaveUp = false;
        }

        return plan;
    }

    private void ForgetNetwork()
    {
        _gateways = null;
        _leasedSubnets = null;
        _ssid = null;
        _connectionCount = null;
    }

    /// <summary>
    /// True once when the link stayed up but the network behind it is a different one: another gateway or DHCP subnet,
    /// or, on Wi-Fi, another network name or a new connection.
    /// </summary>
    private bool DetectNetworkChange(AdapterSnapshot? adapter, AppSettings settings)
    {
        if (adapter is not { IsLinkUp: true })
        {
            return false;
        }

        // The gateway and the lease are compared separately: one may become known a moment after the other.
        var changed = Differs(ref _gateways, adapter.Gateways.Select(g => g.ToString()));
        changed |= Differs(ref _leasedSubnets, adapter.Addresses.Where(x => x.Origin == AddressOrigin.Dhcp && !x.IsLinkLocal).Select(x => x.Subnet.ToString()));

        if (adapter.Category == InterfaceCategory.WiFi)
        {
            var (count, ssid) = ReadWireless(adapter.Id, settings.ReadWirelessNetworkName);
            if (count is { } current)
            {
                changed |= _connectionCount is { } previous && previous != current;
                _connectionCount = current;
            }

            if (ssid is not null)
            {
                changed |= _ssid is not null && _ssid != ssid;
                _ssid = ssid;
            }
        }

        if (changed)
        {
            _log.Info("The adapter is on a different network", ("adapter", adapter.Name));
            _failures.Clear();
        }

        return changed;
    }

    /// <summary>
    /// Remembers a part of the network identity. An empty value means "not known now" (for example while a lease is
    /// renewed), not a different network.
    /// </summary>
    private static bool Differs(ref string? remembered, IEnumerable<string> values)
    {
        var current = string.Join(' ', values.Order(StringComparer.Ordinal));
        if (current.Length == 0)
        {
            return false;
        }

        var differs = remembered is not null && remembered != current;
        remembered = current;
        return differs;
    }

    /// <summary>Wi-Fi details only refine change detection; address configuration must work without them.</summary>
    private (long? Connections, string? Ssid) ReadWireless(string adapterId, bool includeName)
    {
        try
        {
            var count = _wireless.ConnectionCount(adapterId);
            var ssid = includeName ? _wireless.Query(adapterId, includeNetworkName: true).Ssid : null;
            return (count, ssid);
        }
        catch (Exception ex)
        {
            // Wireless drivers differ; any failure here is reported and otherwise ignored.
            _log.Error("Wi-Fi information could not be read", ex);
            return (null, null);
        }
    }

    /// <summary>Tries candidate addresses until one passes conflict detection. Returns a message only for fatal errors.</summary>
    private async Task<string?> ApplyProfileAsync(string adapterId, SubnetProfile profile, CancellationToken cancellationToken)
    {
        var options = _settings.Current.ConflictDetection;
        var snapshot = _environment.Capture();
        var adapter = snapshot.FindAdapter(adapterId);
        if (adapter is not { IsLinkUp: true })
        {
            return null;
        }

        var neighbors = options.CheckNeighborCache
            ? _arp.GetNeighbors(adapter.Index).Where(n => n.IndicatesPresence).Select(n => n.Address).ToHashSet()
            : [];
        var reserved = snapshot.Adapters.SelectMany(a => a.Gateways.Concat(a.DnsServers)).ToHashSet();

        var attempts = 0;
        var inUse = 0;
        foreach (var candidate in CandidateSelector.Enumerate(profile))
        {
            if (attempts >= options.MaxCandidates)
            {
                break;
            }

            if (reserved.Contains(candidate))
            {
                continue;
            }

            attempts++;
            if (neighbors.Contains(candidate))
            {
                inUse++;
                _log.Info("Candidate skipped: present in the ARP cache", ("address", candidate));
                continue;
            }

            var result = await _broker.AddAsync(adapterId, candidate, profile.Subnet.PrefixLength, TimeSpan.FromSeconds(options.DadTimeoutSeconds), cancellationToken).ConfigureAwait(false);
            switch (result.Status)
            {
                case BrokerStatus.Success:
                    return null;
                case BrokerStatus.Conflict or BrokerStatus.AlreadyExists:
                    inUse++;
                    continue;
                case BrokerStatus.AccessDenied or BrokerStatus.ElevationDeclined:
                    return result.Message;
                case BrokerStatus.AdapterUnavailable:
                    return null;
                default:
                    _failures[profile] = result.Message;
                    return null;
            }
        }

        _failures[profile] = L.F("No free address found (candidates in use: {0} of {1})", inUse, attempts);
        _log.Warn("No free address in subnet", ("subnet", profile.Subnet), ("tried", attempts));
        return null;
    }

    private static ConfigurationStatus ToStatus(Plan plan, string adapterId, bool busy, string? error)
    {
        var active = plan.Profiles.Count(p => p.State == ProfileState.Active);
        var problems = plan.Profiles.Count(p => p.State is ProfileState.Failed or ProfileState.Blocked);
        var message = busy
            ? L.T("Applying configuration...")
            : plan.Link switch
            {
                LinkState.Disconnected or LinkState.AdapterMissing or LinkState.NotEligible or LinkState.WaitingForDhcp =>
                    L.F("{0}. Monitoring the adapter.", DhcpStateEvaluator.Describe(plan.Link)),
                _ => L.F("{0}. Additional addresses active: {1}.", DhcpStateEvaluator.Describe(plan.Link), active)
                     + (problems > 0 ? " " + L.F("Subnets not applied: {0}.", problems) : string.Empty),
            };

        return new ConfigurationStatus
        {
            Running = true,
            Busy = busy,
            AdapterId = adapterId,
            Link = plan.Link,
            Profiles = plan.Profiles,
            Message = message,
            Error = error,
        };
    }

    private void Publish(ConfigurationStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, status);
    }
}

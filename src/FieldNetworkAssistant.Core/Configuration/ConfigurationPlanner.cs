using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Configuration;

public enum LinkState
{
    AdapterMissing,
    NotEligible,
    Disconnected,
    WaitingForDhcp,
    DhcpReady,

    /// <summary>DHCP is enabled but Windows fell back to a 169.254.x.x address.</summary>
    Apipa,
    NoDhcpLease,
    StaticAddress,
    StaticUnconfigured,
}

public static class DhcpStateEvaluator
{
    /// <param name="adapter">Adapter, or null when it is not present.</param>
    /// <param name="baseAddresses">Addresses that were not added by the application.</param>
    /// <param name="linkUpFor">How long the link has been up.</param>
    /// <param name="dhcpWait">How long DHCP is given before the network is treated as having no DHCP server.</param>
    public static LinkState Evaluate(AdapterSnapshot? adapter, IReadOnlyCollection<AdapterAddress> baseAddresses, TimeSpan linkUpFor, TimeSpan dhcpWait, AdapterPolicy? policy = null)
    {
        if (adapter is null)
        {
            return LinkState.AdapterMissing;
        }

        if (!(policy ?? AdapterPolicy.Default).CanConfigure(adapter))
        {
            return LinkState.NotEligible;
        }

        if (!adapter.IsLinkUp)
        {
            return LinkState.Disconnected;
        }

        var usable = baseAddresses.Where(a => a.State is DadState.Preferred or DadState.Deprecated).ToList();
        if (!adapter.DhcpEnabled)
        {
            return usable.Any(a => !a.IsLinkLocal) ? LinkState.StaticAddress : LinkState.StaticUnconfigured;
        }

        if (usable.Any(a => a.Origin == AddressOrigin.Dhcp && !a.IsLinkLocal))
        {
            return LinkState.DhcpReady;
        }

        // Windows assigns APIPA only after DHCP discovery has already failed once.
        if (usable.Any(a => a.IsLinkLocal))
        {
            return LinkState.Apipa;
        }

        return linkUpFor < dhcpWait ? LinkState.WaitingForDhcp : LinkState.NoDhcpLease;
    }

    public static string Describe(LinkState state) => state switch
    {
        LinkState.AdapterMissing => L.T("Adapter not present or disabled"),
        LinkState.NotEligible => L.T("This interface is not configured by the application"),
        LinkState.Disconnected => L.T("Not connected"),
        LinkState.WaitingForDhcp => L.T("Waiting for DHCP"),
        LinkState.DhcpReady => L.T("DHCP address obtained"),
        LinkState.Apipa => L.T("No DHCP server (APIPA address)"),
        LinkState.NoDhcpLease => L.T("No DHCP lease received"),
        LinkState.StaticAddress => L.T("Static configuration"),
        LinkState.StaticUnconfigured => L.T("Static configuration without address"),
        _ => state.ToString(),
    };
}

public enum ProfileState
{
    Disabled,
    Waiting,
    Pending,
    Active,
    Covered,
    Blocked,
    Failed,
}

public sealed record ProfileStatus(Guid ProfileId, ProfileState State, Ipv4Address? Address = null, string Detail = "");

public enum RemovalReason
{
    LinkDown,
    AdapterDeselected,
    ProfileDisabled,
    Redundant,
    Conflict,
    Blocked,

    /// <summary>The interface moved to a different network; addresses are re-added with a new conflict check.</summary>
    NetworkChanged,
}

public sealed record RemovalAction(OwnedAddress Address, RemovalReason Reason);

public sealed record PlanInput
{
    public required NetworkSnapshot Snapshot { get; init; }

    public required string AdapterId { get; init; }

    public required IReadOnlyList<SubnetProfile> Profiles { get; init; }

    public IReadOnlyList<OwnedAddress> Owned { get; init; } = [];

    /// <summary>Profiles that could not be applied and must not be retried until something changes.</summary>
    public IReadOnlyDictionary<SubnetProfile, string> Failures { get; init; } = new Dictionary<SubnetProfile, string>();

    public TimeSpan LinkUpFor { get; init; }

    public TimeSpan DhcpWait { get; init; } = TimeSpan.FromSeconds(20);

    public AdapterPolicy Policy { get; init; } = AdapterPolicy.Default;

    /// <summary>The interface is on another network than when the addresses were added.</summary>
    public bool NetworkChanged { get; init; }
}

public sealed record Plan(
    LinkState Link,
    IReadOnlyList<RemovalAction> Removals,
    IReadOnlyList<SubnetProfile> Additions,
    IReadOnlyList<ProfileStatus> Profiles);

/// <summary>Pure decision logic: compares what is wanted with what exists and says what to change.</summary>
public static class ConfigurationPlanner
{
    public static Plan Create(PlanInput input)
    {
        var adapter = input.Snapshot.FindAdapter(input.AdapterId);
        var removals = new List<RemovalAction>();

        // Owned addresses that are live right now, per adapter.
        var live = input.Snapshot.Adapters
            .SelectMany(a => a.Addresses.Select(x => (Adapter: a, Address: x, Owned: input.Owned.FirstOrDefault(o => OwnershipRules.Matches(o, a.Id, x)))))
            .Where(t => t.Owned is not null)
            .ToList();

        foreach (var item in live.Where(t => t.Adapter.Id != adapter?.Id))
        {
            removals.Add(new(item.Owned!, RemovalReason.AdapterDeselected));
        }

        var ownedHere = live.Where(t => t.Adapter.Id == adapter?.Id).ToList();
        var baseAddresses = adapter?.Addresses.Where(a => ownedHere.All(o => o.Address != a)).ToList() ?? [];
        var link = DhcpStateEvaluator.Evaluate(adapter, baseAddresses, input.LinkUpFor, input.DhcpWait, input.Policy);
        var statuses = new Dictionary<Guid, ProfileStatus>();
        var additions = new List<SubnetProfile>();

        if (link == LinkState.Disconnected)
        {
            // Removed now and re-applied after reconnection, so conflict detection runs on whatever network is next.
            removals.AddRange(ownedHere.Select(o => new RemovalAction(o.Owned!, RemovalReason.LinkDown)));
        }

        if (adapter is null || link is LinkState.AdapterMissing or LinkState.NotEligible or LinkState.Disconnected)
        {
            foreach (var profile in input.Profiles)
            {
                statuses[profile.Id] = profile.Enabled
                    ? new(profile.Id, ProfileState.Waiting, null, DhcpStateEvaluator.Describe(link))
                    : new(profile.Id, ProfileState.Disabled);
            }

            return new(link, removals, additions, Order(input.Profiles, statuses));
        }

        if (input.NetworkChanged && ownedHere.Count > 0)
        {
            // Everything is removed first; the following pass adds the subnets again on the new network.
            removals.AddRange(ownedHere.Select(o => new RemovalAction(o.Owned!, RemovalReason.NetworkChanged)));
            foreach (var profile in input.Profiles)
            {
                statuses[profile.Id] = profile.Enabled
                    ? new(profile.Id, ProfileState.Pending, null, L.T("Network changed; checking again"))
                    : new(profile.Id, ProfileState.Disabled);
            }

            return new(link, removals, additions, Order(input.Profiles, statuses));
        }

        var routable = baseAddresses.Where(a => !a.IsLinkLocal).ToList();

        // Subnets that are, or are about to be, provided by an address of ours.
        var provided = new List<Ipv4Subnet>();

        foreach (var item in ownedHere)
        {
            var owned = item.Owned!;
            var subnet = new Ipv4Subnet(owned.Address, owned.PrefixLength);
            var profile = input.Profiles.FirstOrDefault(p => p.Enabled && p.Subnet == subnet && !statuses.ContainsKey(p.Id));
            if (profile is null)
            {
                var reason = input.Profiles.Any(p => p.Enabled && p.Subnet == subnet) ? RemovalReason.Redundant : RemovalReason.ProfileDisabled;
                removals.Add(new(owned, reason));
            }
            else if (item.Address.State == DadState.Duplicate)
            {
                removals.Add(new(owned, RemovalReason.Conflict));
            }
            else if (link != LinkState.WaitingForDhcp && routable.Any(a => a.Subnet.Overlaps(subnet)))
            {
                removals.Add(new(owned, RemovalReason.Redundant));
            }
            else if (FindBlocker(profile.Subnet, adapter, input.Snapshot) is not null)
            {
                removals.Add(new(owned, RemovalReason.Blocked));
            }
            else
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Active, owned.Address);
                provided.Add(subnet);
            }
        }

        foreach (var profile in input.Profiles)
        {
            if (statuses.ContainsKey(profile.Id))
            {
                continue;
            }

            if (!profile.Enabled)
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Disabled);
                continue;
            }

            if (link == LinkState.WaitingForDhcp)
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Waiting, null, L.T("Waiting for DHCP"));
                continue;
            }

            var covering = routable.FirstOrDefault(a => a.Subnet.Overlaps(profile.Subnet));
            if (covering is not null)
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Covered, covering.Address, L.F("Adapter already has {0}/{1}", covering.Address, covering.PrefixLength));
            }
            else if (provided.Any(s => s.Overlaps(profile.Subnet)))
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Covered, null, L.T("Overlaps another selected subnet"));
            }
            else if (FindBlocker(profile.Subnet, adapter, input.Snapshot) is { } blocker)
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Blocked, null, blocker);
            }
            else if (input.Failures.TryGetValue(profile, out var failure))
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Failed, null, failure);
            }
            else
            {
                statuses[profile.Id] = new(profile.Id, ProfileState.Pending, null, L.T("Checking address"));
                additions.Add(profile);
                provided.Add(profile.Subnet);
            }
        }

        return new(link, removals, additions, Order(input.Profiles, statuses));
    }

    /// <summary>
    /// Returns why adding the subnet on-link would change how traffic unrelated to it is routed, or null if it is safe.
    /// </summary>
    public static string? FindBlocker(Ipv4Subnet subnet, AdapterSnapshot selected, NetworkSnapshot snapshot)
    {
        foreach (var other in snapshot.Adapters.Where(a => a.Id != selected.Id && a.IsUp && a.Kind != AdapterKind.Loopback))
        {
            var clash = other.Addresses.FirstOrDefault(a => !a.IsLinkLocal && a.Subnet.Overlaps(subnet));
            if (clash is not null)
            {
                return L.F("Overlaps '{0}' ({1})", other.Name, clash.Subnet);
            }
        }

        foreach (var route in snapshot.Routes)
        {
            // Default routes (including the two /1 halves some VPNs use), host routes of multicast etc. are irrelevant.
            if (route.Destination.PrefixLength <= 1 || !route.Destination.Network.IsAssignableUnicast || !route.Destination.Overlaps(subnet))
            {
                continue;
            }

            var owner = snapshot.Adapters.FirstOrDefault(a => a.Index == route.InterfaceIndex);
            if (owner?.Kind == AdapterKind.Loopback)
            {
                continue;
            }

            if (route.InterfaceIndex != selected.Index)
            {
                return L.F("A route to {0} uses '{1}'", route.Destination, owner?.Name ?? L.F("interface {0}", route.InterfaceIndex));
            }

            if (route.NextHop != Ipv4Address.Any)
            {
                return L.F("A route to {0} via {1} already exists", route.Destination, route.NextHop);
            }
        }

        foreach (var adapter in snapshot.Adapters.Where(a => a.IsUp))
        {
            foreach (var (servers, what) in new[] { (adapter.Gateways, "Contains the gateway {0} of '{1}'; adding it would redirect that traffic"), (adapter.DnsServers, "Contains the DNS server {0} of '{1}'; adding it would redirect that traffic"), (adapter.DhcpServers, "Contains the DHCP server {0} of '{1}'; adding it would redirect that traffic") })
            {
                foreach (var server in servers)
                {
                    if (server != Ipv4Address.Any && subnet.Contains(server))
                    {
                        return L.F(what, server, adapter.Name);
                    }
                }
            }
        }

        return null;
    }

    private static List<ProfileStatus> Order(IReadOnlyList<SubnetProfile> profiles, Dictionary<Guid, ProfileStatus> statuses) =>
        profiles.Select(p => statuses[p.Id]).ToList();
}

public static class CandidateSelector
{
    /// <summary>Preferred host first, then upwards to the end of the subnet, then downwards from the preferred host.</summary>
    public static IEnumerable<Ipv4Address> Enumerate(SubnetProfile profile)
    {
        var first = profile.Subnet.FirstHost.Value;
        var last = profile.Subnet.LastHost.Value;
        var preferred = Math.Clamp(profile.PreferredAddress.Value, first, last);

        for (var value = preferred; value <= last; value++)
        {
            yield return new Ipv4Address(value);
        }

        for (var value = preferred - 1; value >= first; value--)
        {
            yield return new Ipv4Address(value);
        }
    }
}

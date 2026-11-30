using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.App.ViewModels;

// The part of the page that keeps the network setup of a profile and brings it back.
public sealed partial class NetworkViewModel
{
    /// <summary>Notes in the open profile what the user has just done with the network.</summary>
    private void RememberNetwork(Func<SiteNetworkState, SiteNetworkState> change, AdapterSnapshot? adapter = null)
    {
        var current = _services.Sites.Active.Settings.Network;
        var id = adapter?.Id ?? SelectedAdapter?.Id ?? current.AdapterId;
        var name = adapter?.Name ?? SelectedAdapter?.Name ?? current.AdapterName;

        // Manual settings belong to the interface they were given to.
        if (current.Static is not null && current.AdapterId != id)
        {
            current = current with { Static = null };
        }

        var changed = change(current) with { AdapterId = id, AdapterName = name };
        if (changed != _services.Sites.Active.Settings.Network)
        {
            Fail(_services.Sites.SaveNetworkState(changed));
        }
    }

    /// <summary>
    /// Brings back the network setup saved with the profile that was just opened. The user sees what will be changed
    /// and agrees first; nothing happens otherwise.
    /// </summary>
    /// <param name="previous">The setup of the profile that was open before, to undo manual settings it had given.</param>
    /// <returns>Whether anything was applied.</returns>
    public async Task<bool> ApplyProfileAsync(SiteNetworkState saved, SiteNetworkState previous)
    {
        await RefreshAsync();
        var choice = Adapters.FirstOrDefault(a => a.Id == saved.AdapterId)
                     ?? Adapters.FirstOrDefault(a => saved.AdapterName.Length > 0 && a.Name == saved.AdapterName);
        var substituted = choice is null && saved.AdapterName.Length > 0;
        choice ??= SelectedAdapter;

        // Manual settings that came with the previous profile would stay behind on an interface this one expects to
        // take its address from DHCP.
        var back = previous.Static is not null && Snapshot.FindAdapter(previous.AdapterId) is { DhcpEnabled: false } left
                   && (saved.Static is null || saved.AdapterId != previous.AdapterId)
            ? left
            : null;
        if (saved.IsEmpty && back is null)
        {
            if (choice is not null && saved.AdapterId is not null)
            {
                SelectedAdapter = choice;
            }

            return false;
        }

        var adapter = Snapshot.FindAdapter(choice?.Id);
        if (adapter is null || (saved.IsEmpty is false && !choice!.Eligible))
        {
            Fail(L.F("The network settings of the profile were not applied: the interface '{0}' cannot be configured on this computer.", saved.AdapterName));
            return false;
        }

        var lines = new List<string>();
        if (substituted)
        {
            lines.Add(L.F("The profile was saved with the interface '{0}', which is not here. '{1}' will be used.", saved.AdapterName, adapter.Name));
        }

        if (back is not null)
        {
            lines.Add(L.F("'{0}' goes back to DHCP: the manual settings of the previous profile are removed.", back.Name));
        }

        if (saved.Static is { } manual)
        {
            lines.Add(L.F(
                "'{0}' will use the address {1}/{2}, gateway {3} and DNS {4}.",
                adapter.Name,
                manual.Address,
                manual.PrefixLength,
                manual.Gateway?.ToString() ?? L.T("None"),
                manual.DnsServers.Count == 0 ? L.T("None") : string.Join(", ", manual.DnsServers)));
        }

        var subnets = _services.Settings.Current.Profiles.Where(p => p.Enabled).Select(p => p.Subnet.ToString()).ToList();
        if (saved.AutoConfigure && subnets.Count > 0)
        {
            lines.Add(L.F("Additional addresses will be added to '{0}' for the subnets: {1}.", adapter.Name, string.Join(", ", subnets)));
        }

        if (lines.Count == 0)
        {
            SelectedAdapter = choice;
            return false;
        }

        lines.Add(string.Empty);
        lines.Add(L.T("Administrator rights are needed. Connections through the interface can be interrupted for a moment."));
        if (!await _ui.ConfirmAsync(L.T("Apply the network settings of the profile"), string.Join(Environment.NewLine, lines), L.T("Apply")))
        {
            SelectedAdapter = choice;
            Info(L.T("The network was not changed. The profile keeps its network settings."));
            return false;
        }

        if (back is not null && !await ApplyAsync(back, Ipv4Configuration.Automatic))
        {
            return false;
        }

        SelectedAdapter = choice;
        if (saved.Static is { } wanted)
        {
            // Checked again by the process that applies them.
            if (!await ApplyAsync(adapter, wanted))
            {
                return false;
            }
        }

        if (saved.AutoConfigure && subnets.Count > 0)
        {
            await RefreshAsync();
            if (!CanStart || !await StartCoreAsync())
            {
                return false;
            }
        }

        Info(L.T("The network settings of the profile are applied."));
        return true;
    }
}

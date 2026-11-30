using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.App.ViewModels;

// Opening, saving and leaving profiles: everything the program shows belongs to the open one.
public sealed partial class MainViewModel
{
    private bool _switching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private string _profileSummary = string.Empty;

    private IReadOnlyList<MonitorEntry> Monitors => Monitor.Entries();

    private string? AdapterName => Network.SelectedAdapter?.Name;

    public bool HasUnsavedChanges => _services.Sites.HasChanges(Monitors);

    /// <summary>The name of the open profile, with a mark while it has changes that are not saved.</summary>
    /// <summary>The program is closing: the working copy must not be looked at any more.</summary>
    public void StopWatching() => _profileTimer.Stop();

    public void UpdateProfileSummary()
    {
        if (_services.DataReplaced)
        {
            return;
        }

        var name = SiteManager.DisplayName(_services.Sites.Active);
        ProfileSummary = HasUnsavedChanges ? L.F("Profile: {0} (not saved)", name) : L.F("Profile: {0}", name);
        if (CurrentPage == Sites)
        {
            Sites.ShowCurrent();
        }
    }

    /// <summary>Saves the open profile; the guest profile is saved under a name the user types.</summary>
    public async Task<bool> SaveProfileAsync()
    {
        if (_services.Sites.IsGuest)
        {
            return await SaveProfileAsAsync();
        }

        RecordNetwork();
        if (_services.Sites.Save(Monitors, AdapterName) is { } error)
        {
            Sites.Report(error);
            return false;
        }

        UpdateProfileSummary();
        Sites.Done(L.F("Profile '{0}' saved.", SiteManager.DisplayName(_services.Sites.Active)));
        return true;
    }

    public async Task<bool> SaveProfileAsAsync(string? suggested = null)
    {
        var name = await _ui.PromptAsync(
            L.T("Save as a profile"),
            L.T("Name of the profile, for example the customer or the site:"),
            L.T("Save"),
            suggested ?? string.Empty);
        if (name is null)
        {
            return false;
        }

        RecordNetwork();
        var previous = _services.Sites.Active.Id;
        var (site, error) = _services.Sites.SaveAs(name, Monitors, AdapterName);
        if (error is null)
        {
            error = _services.SnmpProfiles.CopySecrets(previous, site!.Id);
        }

        Sites.Reload();
        UpdateProfileSummary();
        if (error is not null)
        {
            Sites.Report(error);
            return false;
        }

        Sites.Done(L.F("Profile '{0}' saved.", site!.Name));
        return true;
    }

    /// <summary>
    /// Asks what to do with changes before they would be lost. False when the user cancelled or saving failed.
    /// </summary>
    public async Task<bool> ResolveChangesAsync(string title)
    {
        if (!HasUnsavedChanges)
        {
            return true;
        }

        var guest = _services.Sites.IsGuest;
        var name = SiteManager.DisplayName(_services.Sites.Active);
        var answer = await _ui.AskAsync(
            title,
            guest
                ? L.T("The guest profile holds data that has not been saved: settings, devices, results, notes or files. Save it as a profile? Without saving it is deleted.")
                : L.F("Profile '{0}' has changes. Update the profile with them? Without updating it stays as it was last saved. Notes and files are already saved.", name),
            guest ? L.T("Save as a profile") : L.T("Update the profile"),
            guest ? L.T("Do not save") : L.T("Do not update"));
        return answer switch
        {
            DialogAnswer.Yes => await SaveProfileAsync(),
            DialogAnswer.No => true,
            _ => false,
        };
    }

    /// <summary>Opens a saved profile: its settings and data replace what is shown, then its network settings are offered.</summary>
    public async Task OpenProfileAsync(string id)
    {
        if (_switching || _services.Sites.Find(id) is null)
        {
            return;
        }

        _switching = true;
        try
        {
            var previous = _services.Sites.Active.Settings.Network;
            if (!await LeaveProfileAsync())
            {
                return;
            }

            var error = _services.Sites.Open(id);
            if (_services.Sites.Active.Id != id)
            {
                Sites.Report(error);
                return;
            }

            SiteChanged();
            Sites.Done(L.F("Profile '{0}' is open.", SiteManager.DisplayName(_services.Sites.Active)));
            if (error is not null)
            {
                Sites.Report(error);
            }

            await Network.ApplyProfileAsync(_services.Sites.Active.Settings.Network, previous);
            Settle();
        }
        finally
        {
            _switching = false;
        }
    }

    /// <summary>Starts over with an empty guest profile.</summary>
    public async Task OpenGuestAsync()
    {
        if (_switching)
        {
            return;
        }

        _switching = true;
        try
        {
            var previous = _services.Sites.Active.Settings.Network;
            if (!await LeaveProfileAsync())
            {
                return;
            }

            var error = _services.Sites.OpenGuest();
            SiteChanged();
            Sites.Done(L.T("A new guest profile is open."));
            if (error is not null)
            {
                Sites.Report(error);
            }

            await Network.ApplyProfileAsync(_services.Sites.Active.Settings.Network, previous);
            Settle();
        }
        finally
        {
            _switching = false;
        }
    }

    /// <summary>Settles the open profile and stops what is running on its behalf.</summary>
    private async Task<bool> LeaveProfileAsync()
    {
        if ((Network.IsRunning || Monitor.IsRunning) && !await _ui.ConfirmAsync(
                L.T("Switch profile"),
                L.T("Automatic configuration or monitoring is running. Switching stops it and removes the IP addresses the program added. Continue?"),
                L.T("Continue")))
        {
            return false;
        }

        await FinishToolsAsync();
        if (!await ResolveChangesAsync(L.T("Switch profile")))
        {
            return false;
        }

        if (!await StopActivitiesAsync())
        {
            Sites.Report(L.T("The added addresses could not be removed; the profile was not switched."));
            return false;
        }

        return true;
    }

    private bool ToolsRunning =>
        Scanner.IsScanning || Traceroute.IsRunning || Onvif.IsRunning || Upnp.IsRunning || Rtsp.IsRunning || Snmp.IsRunning
        || Wifi.IsScanning || Capture.IsRunning || Infrastructure.Switches.IsRunning || Infrastructure.Neighbors.IsRunning;

    /// <summary>
    /// Ends the tools that are running and waits for them, so that what they found goes to the profile they ran for.
    /// Automatic network configuration is not touched.
    /// </summary>
    public async Task FinishToolsAsync()
    {
        Monitor.KeepResults();
        CancelOperations();
        await Capture.EndAsync();
        await Infrastructure.Neighbors.EndAsync();
        var waited = Stopwatch.StartNew();
        while (ToolsRunning && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }
    }

    /// <summary>What the program itself adjusted while opening a profile is not a change made by the user.</summary>
    private void Settle()
    {
        _services.Sites.MarkClean(Monitors);
        Sites.Reload();
        UpdateProfileSummary();
    }

    /// <summary>
    /// Lease and routes of the chosen interface as they are when the profile is saved, so that every visit leaves them
    /// behind. Reading them changes nothing.
    /// </summary>
    private void RecordNetwork()
    {
        try
        {
            var snapshot = _services.Platform.Environment.Capture();
            if (snapshot.FindAdapter(Network.SelectedAdapter?.Id) is not { IsLinkUp: true } adapter)
            {
                return;
            }

            var lease = adapter.DhcpEnabled ? _services.Platform.DhcpInfo.Read(adapter) : null;
            _services.KeepResult(ResultMaps.Dhcp(DhcpInspector.Inspect(adapter, lease, DateTimeOffset.Now, [])));
            var routes = RouteAnalysis.Build(_services.Platform.Routes.Read(), snapshot)
                .Where(r => r.Route.InterfaceIndex == adapter.Index)
                .Select(r => (r.Route, r.InterfaceName));
            _services.KeepResult(ResultMaps.Routes(adapter.Name, routes));
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _services.Log.Error("The network state could not be recorded", ex);
        }
    }

    [RelayCommand]
    private Task SaveCurrentProfileAsync() => SaveProfileAsync();

    /// <summary>What the open profile has kept from the tools of the page shown; null when nothing.</summary>
    [ObservableProperty]
    private string? _pageResults;

    private string[] ToolsOf(PageViewModel page) =>
        page == Traceroute ? [ResultTools.Traceroute]
        : page == Onvif ? [ResultTools.Onvif]
        : page == Upnp ? [ResultTools.Upnp]
        : page == Rtsp ? [ResultTools.Rtsp]
        : page == Snmp ? [ResultTools.Snmp]
        : page == Infrastructure ? [ResultTools.Switch, ResultTools.PortSearch, ResultTools.Neighbors]
        : page == Wifi ? [ResultTools.Wifi]
        : page == Dhcp ? [ResultTools.Dhcp]
        : page == Routes ? [ResultTools.Routes]
        : page == Monitor ? [ResultTools.Monitor]
        : page == Capture ? [ResultTools.Capture]
        : [];

    private void RefreshPageResults()
    {
        var tools = ToolsOf(CurrentPage);
        if (tools.Length == 0)
        {
            PageResults = null;
            return;
        }

        var history = _services.Results;
        var entry = history.Series(tools).Select(series => ResultEntry.Of(history, series)).FirstOrDefault(e => e is not null);
        PageResults = entry is null ? null : L.F("Kept in this profile - {0}, {1}", entry.SubjectText, entry.Summary);
    }

    [RelayCommand]
    private void ShowPageResults()
    {
        var tools = ToolsOf(CurrentPage);
        CurrentPage = Sites;
        Sites.ShowResults(tools);
    }
}

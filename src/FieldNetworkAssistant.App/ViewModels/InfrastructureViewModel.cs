using CommunityToolkit.Mvvm.ComponentModel;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>Switches and what is read from them: tables, the port of a device, power, neighbours and access profiles.</summary>
public sealed partial class InfrastructureViewModel : PageViewModel
{
    public const int SwitchesTab = 0;
    public const int FindTab = 1;
    public const int PoeTab = 2;
    public const int NeighborsTab = 3;
    public const int ProfilesTab = 4;

    private readonly AppServices _services;

    [ObservableProperty]
    private int _tab;

    public InfrastructureViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        Profiles = new ProfilesViewModel(services, ui);
        Switches = new SwitchesViewModel(services, ui, network);
        Finder = new PortFinderViewModel(services, network);
        Poe = new PoeViewModel(services, ui);
        Neighbors = new NeighborListenViewModel(services, network);
        Profiles.ProfilesChanged += (_, _) => Switches.Reload();
        Switches.DataChanged += (_, _) =>
        {
            Finder.Reload();
            Poe.Reload();
            DataChanged?.Invoke(this, EventArgs.Empty);
        };
        Finder.SwitchChosen += (_, address) => ShowSwitch(address);
    }

    /// <summary>The switch data changed, which the topology is built from.</summary>
    public event EventHandler? DataChanged;

    public override string Title => L.T("Infrastructure");

    public override string Icon => "M3,8H21V16H3Z M5,11V13H7V11Z M9,11V13H11V11Z M13,11V13H15V11Z M17,11V13H19V11Z M11,3H13V8H11Z M11,16H13V21H11Z";

    public SwitchesViewModel Switches { get; }

    public PortFinderViewModel Finder { get; }

    public PoeViewModel Poe { get; }

    public NeighborListenViewModel Neighbors { get; }

    public ProfilesViewModel Profiles { get; }

    public override void Activate()
    {
        // After the view has been created, which may have cleared the selection of its table.
        Avalonia.Threading.Dispatcher.UIThread.Post(Switches.Highlight, Avalonia.Threading.DispatcherPriority.Background);
        if (Tab == NeighborsTab)
        {
            _ = Neighbors.Method.CheckAsync();
        }
    }

    partial void OnTabChanged(int value) => Activate();

    public override void Relocalize()
    {
        base.Relocalize();
        Profiles.Relocalize();
        Switches.Relocalize();
        Finder.Relocalize();
        Poe.Relocalize();
        Neighbors.Relocalize();
    }

    public void ShowSwitch(string address)
    {
        Switches.Select(address);
        Tab = SwitchesTab;
    }

    public void FindPort(MacAddress? mac, Ipv4Address address)
    {
        Finder.Find(mac, address);
        Tab = FindTab;
    }

    /// <summary>Replaces what belongs to the previous site.</summary>
    public void SiteChanged()
    {
        Cancel();
        Neighbors.Clear();
        Profiles.New();
        Profiles.Reload();
        Switches.Reload();
        Finder.Clear();
        Poe.Reload();
    }

    public void Cancel()
    {
        Switches.Cancel();
        Neighbors.Stop();
    }
}

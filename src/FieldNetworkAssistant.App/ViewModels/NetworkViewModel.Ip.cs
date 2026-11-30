using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>
/// The DHCP switch of the selected interface. Nothing changes before the user confirms what will happen.
/// </summary>
public sealed partial class NetworkViewModel
{
    /// <summary>The form for manual settings is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDhcpChecked))]
    [NotifyPropertyChangedFor(nameof(CanEditStatic))]
    private bool _isEditingIp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditStatic))]
    [NotifyCanExecuteChangedFor(nameof(ToggleDhcpCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStaticCommand))]
    private bool _isApplyingIp;

    /// <summary>The selected interface is one whose settings the program may change.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditStatic))]
    [NotifyCanExecuteChangedFor(nameof(ToggleDhcpCommand))]
    private bool _canChangeIp;

    [ObservableProperty]
    private string _staticAddress = string.Empty;

    [ObservableProperty]
    private string _staticMask = string.Empty;

    [ObservableProperty]
    private string _staticGateway = string.Empty;

    [ObservableProperty]
    private string _staticDns1 = string.Empty;

    [ObservableProperty]
    private string _staticDns2 = string.Empty;

    private bool _dhcpEnabled;
    private string? _editedAdapterId;

    /// <summary>What the check box shows: unchecked as soon as the user is typing manual settings.</summary>
    public bool IsDhcpChecked => !IsEditingIp && _dhcpEnabled;

    /// <summary>The settings of a static interface can be changed.</summary>
    public bool CanEditStatic => CanChangeIp && !IsEditingIp && !IsApplyingIp && !_dhcpEnabled;

    private bool CanToggle => CanChangeIp && !IsApplyingIp;

    private AdapterSnapshot? Selected => Snapshot.FindAdapter(SelectedAdapter?.Id);

    private void ShowIpSwitch(AdapterSnapshot? adapter)
    {
        _dhcpEnabled = adapter?.DhcpEnabled == true;
        CanChangeIp = adapter is not null && Policy.Refusal(adapter) is null;
        if (IsEditingIp && (adapter?.Id != _editedAdapterId || !CanChangeIp))
        {
            IsEditingIp = false;
        }

        OnPropertyChanged(nameof(IsDhcpChecked));
        OnPropertyChanged(nameof(CanEditStatic));
    }

    /// <summary>The user clicked the check box.</summary>
    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task ToggleDhcpAsync()
    {
        Fail(null);
        if (IsEditingIp)
        {
            // Checked again before applying anything: keep what Windows has.
            IsEditingIp = false;
        }
        else if (_dhcpEnabled)
        {
            OpenEditor();
        }
        else if (Selected is { } adapter)
        {
            await EnableDhcpAsync(adapter);
        }

        // The box has already changed on screen; show what is true.
        OnPropertyChanged(nameof(IsDhcpChecked));
    }

    /// <summary>Opens the form to change the settings of a static interface.</summary>
    [RelayCommand]
    private void EditStatic()
    {
        Fail(null);
        OpenEditor();
    }

    [RelayCommand]
    private void CancelStatic()
    {
        IsEditingIp = false;
        Fail(null);
    }

    /// <summary>Fills the form with what the interface uses now, or what it used the last time it was static.</summary>
    private void OpenEditor()
    {
        if (Selected is not { } adapter)
        {
            return;
        }

        _editedAdapterId = adapter.Id;
        var current = adapter.Addresses.Where(a => !a.IsLinkLocal).OrderBy(a => a.Origin != (adapter.DhcpEnabled ? AddressOrigin.Dhcp : AddressOrigin.Manual)).FirstOrDefault();
        if (current is not null)
        {
            StaticAddress = current.Address.ToString();
            StaticMask = current.Subnet.Mask.ToString();
            StaticGateway = adapter.Gateways.Count > 0 ? adapter.Gateways[0].ToString() : string.Empty;
            StaticDns1 = adapter.DnsServers.Count > 0 ? adapter.DnsServers[0].ToString() : string.Empty;
            StaticDns2 = adapter.DnsServers.Count > 1 ? adapter.DnsServers[1].ToString() : string.Empty;
        }
        else if (_services.Settings.Current.LastStatic.GetValueOrDefault(adapter.Id) is { } last)
        {
            StaticAddress = last.Address;
            StaticMask = last.Mask;
            StaticGateway = last.Gateway;
            StaticDns1 = last.Dns1;
            StaticDns2 = last.Dns2;
        }
        else
        {
            StaticAddress = StaticGateway = StaticDns1 = StaticDns2 = string.Empty;
            StaticMask = "255.255.255.0";
        }

        IsEditingIp = true;
    }

    /// <summary>Accepts "255.255.255.0", "24" and "/24".</summary>
    public static int? ParsePrefix(string text)
    {
        text = text.Trim().TrimStart('/');
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            return length is >= 0 and <= 32 ? length : null;
        }

        return Ipv4Address.TryParse(text, out var mask) && Ipv4Subnet.TryPrefixFromMask(mask, out var prefix) ? prefix : null;
    }

    private (Ipv4Configuration? Configuration, string? Problem) ReadEditor()
    {
        if (!Ipv4Address.TryParse(StaticAddress.Trim(), out var address))
        {
            return (null, L.T("Enter a valid IPv4 host address."));
        }

        if (ParsePrefix(StaticMask) is not { } prefix)
        {
            return (null, L.T("Enter a subnet mask such as 255.255.255.0 or a prefix length such as 24."));
        }

        Ipv4Address? gateway = null;
        if (StaticGateway.Trim().Length > 0)
        {
            if (!Ipv4Address.TryParse(StaticGateway.Trim(), out var parsed))
            {
                return (null, L.T("Enter a valid gateway address or leave the field empty."));
            }

            gateway = parsed;
        }

        var servers = new List<Ipv4Address>();
        foreach (var text in new[] { StaticDns1, StaticDns2 }.Select(t => t.Trim()).Where(t => t.Length > 0))
        {
            if (!Ipv4Address.TryParse(text, out var server))
            {
                return (null, L.F("{0} is not a usable DNS server address.", text));
            }

            servers.Add(server);
        }

        var configuration = new Ipv4Configuration { Address = address, PrefixLength = prefix, Gateway = gateway, DnsServers = servers };
        return configuration.Validate() is { } problem ? (null, problem) : (configuration, null);
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task ApplyStaticAsync()
    {
        Fail(null);
        if (Selected is not { } adapter || adapter.Id != _editedAdapterId)
        {
            return;
        }

        var (configuration, problem) = ReadEditor();
        if (configuration is null)
        {
            Fail(problem);
            return;
        }

        var message = L.F(
            "'{0}' will use the address {1}/{2}, gateway {3} and DNS {4}.",
            adapter.Name,
            configuration.Address,
            configuration.PrefixLength,
            configuration.Gateway?.ToString() ?? L.T("None"),
            configuration.DnsServers.Count == 0 ? L.T("None") : string.Join(", ", configuration.DnsServers));
        if (adapter.DhcpEnabled)
        {
            message += " " + L.T("DHCP will be switched off.");
        }

        if (await ConfirmIpChangeAsync(L.T("Apply static settings"), message, L.T("Apply")))
        {
            _services.Settings.Update(s => s.LastStatic[adapter.Id] = new StaticSettings(StaticAddress.Trim(), StaticMask.Trim(), StaticGateway.Trim(), StaticDns1.Trim(), StaticDns2.Trim()));
            if (await ApplyAsync(adapter, configuration))
            {
                IsEditingIp = false;
                RememberNetwork(state => state with { Static = configuration }, adapter);
            }
        }
    }

    private async Task EnableDhcpAsync(AdapterSnapshot adapter)
    {
        var current = string.Join(", ", adapter.Addresses.Where(a => a.Origin == AddressOrigin.Manual).Select(a => $"{a.Address}/{a.PrefixLength}"));
        var message = L.F("'{0}' will get its address, gateway and DNS servers from a DHCP server. Without such a server it will have no usable address.", adapter.Name);
        if (current.Length > 0)
        {
            message += " " + L.F("These static addresses will be removed: {0}.", current);
        }

        if (await ConfirmIpChangeAsync(L.T("Switch DHCP on"), message, L.T("Switch on")))
        {
            // Kept so that the form can offer these settings again.
            if (adapter.Addresses.FirstOrDefault(a => a.Origin == AddressOrigin.Manual && !a.IsLinkLocal) is { } kept)
            {
                _services.Settings.Update(s => s.LastStatic[adapter.Id] = new StaticSettings(
                    kept.Address.ToString(),
                    kept.Subnet.Mask.ToString(),
                    adapter.Gateways.Count > 0 ? adapter.Gateways[0].ToString() : string.Empty,
                    adapter.DnsServers.Count > 0 ? adapter.DnsServers[0].ToString() : string.Empty,
                    adapter.DnsServers.Count > 1 ? adapter.DnsServers[1].ToString() : string.Empty));
            }

            if (await ApplyAsync(adapter, Ipv4Configuration.Automatic))
            {
                RememberNetwork(state => state with { Static = null }, adapter);
            }
        }
    }

    private Task<bool> ConfirmIpChangeAsync(string title, string message, string confirm)
    {
        message += Environment.NewLine + Environment.NewLine
            + L.T("Windows stores this setting, as when it is changed in the Windows network settings. Connections through this interface are interrupted for a moment, and remote access over it can be lost. Administrator rights are needed.");
        if (IsRunning && _services.Configuration.Status.AdapterId == SelectedAdapter?.Id)
        {
            message += Environment.NewLine + L.T("Automatic configuration will be stopped first and the added addresses removed.");
        }

        return _ui.ConfirmAsync(title, message, confirm);
    }

    private async Task<bool> ApplyAsync(AdapterSnapshot adapter, Ipv4Configuration configuration)
    {
        IsApplyingIp = true;
        try
        {
            if (IsRunning && _services.Configuration.Status.AdapterId == adapter.Id)
            {
                await StopCoreAsync();
                RememberNetwork(state => state with { AutoConfigure = false }, adapter);
                if (IsRunning || ConfigurationError is not null)
                {
                    return false;
                }
            }

            Info(L.T("Applying the settings..."));
            var result = await Task.Run(() => _services.Platform.Broker.SetIpv4Async(adapter.Id, configuration));
            if (result.IsSuccess)
            {
                Info(result.Message);
            }
            else
            {
                Fail(result.Message);
            }

            await RefreshAsync();
            return result.IsSuccess;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _services.Log.Error("The IP settings could not be changed", ex);
            Fail(L.F("The settings could not be changed: {0}", ex.Message));
            return false;
        }
        finally
        {
            IsApplyingIp = false;
        }
    }
}

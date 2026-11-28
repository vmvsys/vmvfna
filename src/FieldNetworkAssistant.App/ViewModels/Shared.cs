using Avalonia.Threading;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>A name and a value, shown as one line of a detail list.</summary>
public sealed record Field(string Label, string Value);

internal static class Interfaces
{
    /// <summary>
    /// The address to send from through the interface selected in the program, or a message explaining why nothing
    /// can be sent.
    /// </summary>
    public static (SourceChoice Choice, string? Problem) SourceFor(AppServices services, NetworkViewModel network, Ipv4Address target)
    {
        var choice = SourceChoice.For(services.Platform.Environment.Capture(), network.SelectedAdapter?.Id, target);
        return (choice, choice.Problem == SourceProblem.None ? null : choice.Message);
    }

    /// <summary>The first usable address of the selected interface, preferring the one from DHCP.</summary>
    public static (Ipv4Address? Address, string? Problem) PrimaryAddress(AdapterSnapshot? adapter)
    {
        if (adapter is null)
        {
            return (null, L.T("Select a network adapter that is present and enabled."));
        }

        if (!adapter.IsLinkUp)
        {
            return (null, L.F("'{0}' is not connected.", adapter.Name));
        }

        var address = adapter.Addresses
            .Where(a => a.State is DadState.Preferred or DadState.Deprecated)
            .OrderBy(a => a.IsLinkLocal)
            .ThenBy(a => a.Origin != AddressOrigin.Dhcp)
            .FirstOrDefault();
        return address is null ? (null, L.F("'{0}' has no usable IPv4 address.", adapter.Name)) : (address.Address, null);
    }
}

/// <summary>User name and password fields shared by the pages that can sign in to a device.</summary>
public sealed partial class CredentialInput(ICredentialStore store) : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private string? _selected;
    private string? _belongsTo;
    private string _userName = string.Empty;
    private string _password = string.Empty;
    private bool _remember;

    public string UserName
    {
        get => _userName;
        set => SetProperty(ref _userName, value);
    }

    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    /// <summary>Keep the credential in the protected storage of Windows after a successful request.</summary>
    public bool Remember
    {
        get => _remember;
        set => SetProperty(ref _remember, value);
    }

    public bool CanRemember => store.IsAvailable;

    public DeviceCredential? Value => UserName.Trim().Length == 0 ? null : new DeviceCredential(UserName.Trim(), Password);

    /// <summary>
    /// Fills in what was remembered for this device, and removes a password that belongs to another one: it must not
    /// travel to a different address by accident.
    /// </summary>
    /// <param name="keepUnused">
    /// Keep a password that was typed but not yet used or stored, because the address may still be being typed. When a
    /// device is picked from a list, it is removed.
    /// </param>
    public void SelectDevice(string? key, bool keepUnused = false)
    {
        if (key == _selected)
        {
            return;
        }

        var changedDevice = _selected is not null;
        _selected = key;
        var saved = key is null ? null : store.Read(key);
        if (saved is not null)
        {
            (UserName, Password, Remember) = (saved.UserName, saved.Password, true);
            _belongsTo = key;
        }
        else if ((_belongsTo is not null && _belongsTo != key) || (!keepUnused && changedDevice))
        {
            (UserName, Password, Remember) = (string.Empty, string.Empty, false);
            _belongsTo = null;
        }
    }

    /// <summary>The typed password is being sent to this device, so it belongs to it from now on.</summary>
    public void Use(string key)
    {
        if (Value is not null)
        {
            _belongsTo = key;
        }
    }

    /// <summary>Stores or removes the remembered credential. Returns a message when storing failed.</summary>
    public string? Apply(string key, bool accepted)
    {
        try
        {
            if (!Remember)
            {
                store.Delete(key);
                return null;
            }

            return accepted && Value is { } value && !store.Save(key, value)
                ? L.T("The password could not be stored by Windows.")
                : null;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }
    }
}

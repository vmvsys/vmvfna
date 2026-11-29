using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>A saved network as the table shows it.</summary>
public sealed record WifiProfileRow(WifiProfile Profile)
{
    public string Name => Profile.Name;

    public string Security => Profile.Security is { } security ? L.T(security) : "-";

    public string Automatic => Profile.AutoConnect switch { true => L.T("Yes"), false => L.T("No"), _ => "-" };

    public string Owner => Profile.Scope switch
    {
        WifiProfileScope.CurrentUser => L.T("This account"),
        WifiProfileScope.GroupPolicy => L.T("Organisation policy"),
        _ => L.T("All users"),
    };
}

/// <summary>
/// Saving a new network with its password, and the networks Windows has saved: showing a password and removing a
/// profile. Each happens only on request and after confirmation; passwords are not kept, logged or reported.
/// </summary>
public sealed partial class WifiViewModel
{
    [ObservableProperty]
    private int _tab;

    // --- A new network, or a new password for a saved one -------------------------------------------------------

    /// <summary>The name of a network that does not announce it, typed by the user.</summary>
    [ObservableProperty]
    private string _networkName = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private bool _showTyped;

    [ObservableProperty]
    private bool _autoConnect;

    [ObservableProperty]
    private bool _isJoinFormShown;

    [ObservableProperty]
    private bool _needsName;

    [ObservableProperty]
    private bool _needsPassword;

    [ObservableProperty]
    private bool _canChangePassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseAutoConnect))]
    private bool _isChangingPassword;

    [ObservableProperty]
    private string? _joinNote;

    // --- Saved networks -----------------------------------------------------------------------------------------

    [ObservableProperty]
    private IReadOnlyList<WifiProfileRow> _profiles = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileSelection))]
    [NotifyCanExecuteChangedFor(nameof(ShowKeyCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectProfileCommand))]
    private WifiProfileRow? _selectedProfile;

    /// <summary>The password on screen, only after the user asked for it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKeyShown))]
    [NotifyCanExecuteChangedFor(nameof(CopyKeyCommand))]
    private string? _shownKey;

    [ObservableProperty]
    private string _profilesStatus = string.Empty;

    private IReadOnlyList<WifiProfile>? _saved;
    private string? _savedFor;

    public bool IsKeyShown => ShownKey is not null;

    /// <summary>A saved network keeps its choice when only the password changes.</summary>
    public bool CanChooseAutoConnect => !IsChangingPassword;

    public bool HasProfileSelection => SelectedProfile is not null;

    partial void OnTabChanged(int value)
    {
        HidePassword();
        if (value == SavedTab && _saved is null)
        {
            LoadProfilesCommand.Execute(null);
        }
    }

    partial void OnSelectedProfileChanged(WifiProfileRow? value) => HidePassword();

    /// <summary>Takes a password off the screen; used whenever the user looks at something else.</summary>
    public void HidePassword() => ShownKey = null;

    /// <summary>Offers to save the selected network when Windows can be told everything about it here.</summary>
    private void ShowJoinForm()
    {
        var row = Selected;
        if (row?.Key != _formFor)
        {
            _formFor = row?.Key;
            NetworkName = Password = string.Empty;
            ShowTyped = AutoConnect = IsChangingPassword = false;
        }

        if (row is null || row.IsConnected && !IsChangingPassword)
        {
            IsJoinFormShown = CanChangePassword = false;
            JoinNote = null;
            return;
        }

        var accessPoint = row.AccessPoint;
        var security = WifiProfileXml.SecurityFor(accessPoint);
        var saved = NetworkOf(accessPoint)?.ProfileName is not null;
        CanChangePassword = saved && WifiProfileXml.NeedsPassword(security);
        IsChangingPassword &= CanChangePassword;
        IsJoinFormShown = security != WifiJoinSecurity.Unsupported && (!saved || IsChangingPassword);
        NeedsName = accessPoint.Ssid is null;
        NeedsPassword = WifiProfileXml.NeedsPassword(security);
        JoinNote = saved ? null
            : security == WifiJoinSecurity.Unsupported ? L.T("Networks with sign-in by user name or certificate, WEP and ad hoc networks are added with the Windows Wi-Fi settings.")
            : !NeedsPassword ? L.T("This network needs no password.")
            : null;
    }

    [RelayCommand]
    private void ChangePassword()
    {
        IsChangingPassword = !IsChangingPassword;
        Password = string.Empty;
        ShowJoinForm();
    }

    [RelayCommand]
    private async Task JoinAsync()
    {
        if (IsChangingConnection || SelectedAdapter is not { } adapter || Selected is not { } row)
        {
            return;
        }

        var accessPoint = row.AccessPoint;
        var hidden = accessPoint.Ssid is null;
        var ssid = hidden ? NetworkName : accessPoint.Ssid!;

        // A saved profile may be called differently from its network; a new password goes into that profile.
        var saved = NetworkOf(accessPoint)?.ProfileName;
        var name = saved ?? ssid;
        var join = new WifiJoin
        {
            Name = name,
            // The bytes heard over the air; a typed name is sent as UTF-8.
            Ssid = !hidden && accessPoint.SsidHex is { } hex ? Convert.FromHexString(hex) : Encoding.UTF8.GetBytes(ssid),
            Security = WifiProfileXml.SecurityFor(accessPoint),
            Password = Password,
            Tkip = WifiProfileXml.NeedsTkip(accessPoint),
            AutoConnect = AutoConnect,
            Hidden = hidden,
        };
        Fail(null);
        if (WifiProfileXml.Check(join) is { } problem)
        {
            Fail(problem);
            return;
        }

        var replace = saved is not null;
        var message = replace
            ? L.F("The saved profile '{0}' will be replaced, and '{1}' will connect with it. Whether it connects automatically stays as before; other special settings of the profile are not kept. If the connection fails, the previous profile is put back.", join.Name, adapter.Name)
            : L.F("Windows will save the network '{0}' for your account, and '{1}' will connect to it. If the connection fails, the new profile is removed again.", join.Name, adapter.Name);
        message += " " + L.T("An existing Wi-Fi connection of this adapter is ended.");
        if (!NeedsPassword)
        {
            message += " " + L.T("The network is not protected by a password: check that it is the one you mean.");
        }

        if (!await _ui.ConfirmAsync(L.T("Save and connect"), message, L.T("Connect")))
        {
            return;
        }

        var result = new WifiJoinResult(false);
        await ChangeConnectionAsync(
            adapter,
            async () =>
            {
                result = await WifiProfiles.JoinAsync(_services.Platform.WifiScanner, adapter.Id, join, replace);
                if (result.ProfileExists
                    && await _ui.ConfirmAsync(L.T("Replace the saved network"), L.F("Windows already has a profile '{0}'. Replace it with this one?", join.Name), L.T("Replace")))
                {
                    result = await WifiProfiles.JoinAsync(_services.Platform.WifiScanner, adapter.Id, join, replace: true);
                }

                return result.Connected ? null : result.Message ?? L.T("Nothing was changed.");
            },
            L.F("Connecting to '{0}'...", join.Name),
            L.F("Connected to '{0}'.", join.Name));

        // The password does not stay in the field.
        Password = string.Empty;
        if (result.Connected)
        {
            IsChangingPassword = false;
        }

        ShowJoinForm();
    }

    private bool CanUseProfile => !IsChangingConnection && SelectedProfile is not null;

    private bool CanDeleteProfile => CanUseProfile && SelectedProfile!.Profile.Scope != WifiProfileScope.GroupPolicy;

    [RelayCommand]
    private async Task LoadProfilesAsync()
    {
        if (SelectedAdapter is { } adapter)
        {
            Fail(null);
            await ReadProfilesAsync(adapter);
        }
    }

    /// <summary>Reads the list again if it has been shown before.</summary>
    private Task ReloadProfilesAsync(AdapterChoice adapter) => _saved is null ? Task.CompletedTask : ReadProfilesAsync(adapter);

    private async Task ReadProfilesAsync(AdapterChoice adapter)
    {
        var list = await _services.Platform.WifiScanner.ListProfilesAsync(adapter.Id);
        if (SelectedAdapter?.Id != adapter.Id)
        {
            return;
        }

        if (list.Problem is { } problem)
        {
            Fail(problem);
        }

        _saved = list.Profiles;
        _savedFor = adapter.Id;
        ShowProfiles();
    }

    private void ShowProfiles()
    {
        var selected = SelectedProfile?.Name;
        var shown = ShownKey;
        Profiles = (_saved ?? []).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(p => new WifiProfileRow(p)).ToList();
        SelectedProfile = Profiles.FirstOrDefault(p => p.Name == selected);
        ShownKey = SelectedProfile is null ? null : shown;
        ProfilesStatus = _saved is null ? string.Empty : L.F("Saved networks of this adapter: {0}.", _saved.Count);
    }

    private void ForgetProfiles()
    {
        HidePassword();
        _saved = null;
        _savedFor = null;
        ShowProfiles();
        if (Tab == SavedTab && SelectedAdapter is not null)
        {
            LoadProfilesCommand.Execute(null);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseProfile))]
    private async Task ShowKeyAsync()
    {
        if (SelectedAdapter is not { } adapter || SelectedProfile is not { } row)
        {
            return;
        }

        Fail(null);
        HidePassword();
        if (!await _ui.ConfirmAsync(L.T("Show the password"), L.F("The password of '{0}' will be shown on this screen, where others may see it. The program does not store or log it.", row.Name), L.T("Show")))
        {
            return;
        }

        var key = await WifiProfiles.ReadKeyAsync(_services.Platform.WifiScanner, adapter.Id, row.Name);
        switch (key.State)
        {
            case WifiKeyState.Found:
                Show(row, key.Key);
                break;
            case WifiKeyState.NoKey:
                Info(L.T("This network has no shared password."));
                break;
            case WifiKeyState.NeedsElevation:
                if (!await _ui.ConfirmAsync(L.T("Administrator rights needed"), L.T("Windows reveals this password only to an administrator. Windows will now ask for permission to run the helper of this program."), L.T("Continue")))
                {
                    return;
                }

                var (result, secret) = await Task.Run(() => _services.Platform.Broker.ReadWifiKeyAsync(adapter.Id, row.Name));
                if (result.IsSuccess)
                {
                    Show(row, secret);
                }
                else
                {
                    Fail(result.Message);
                }

                break;
            default:
                Fail(key.Message);
                break;
        }
    }

    // Only if the user is still looking at the network it belongs to.
    private void Show(WifiProfileRow row, string? key)
    {
        if (Tab == SavedTab && SelectedProfile?.Name == row.Name)
        {
            ShownKey = key;
        }
    }

    [RelayCommand(CanExecute = nameof(IsKeyShown))]
    private async Task CopyKeyAsync()
    {
        if (ShownKey is { } key)
        {
            await _ui.SetClipboardAsync(key);
            Info(L.T("The password was copied. Other programs can read the clipboard."));
        }
    }

    [RelayCommand]
    private void HideKey() => HidePassword();

    [RelayCommand(CanExecute = nameof(CanDeleteProfile))]
    private async Task DeleteProfileAsync()
    {
        if (SelectedAdapter is not { } adapter || SelectedProfile is not { } row)
        {
            return;
        }

        Fail(null);
        HidePassword();
        var message = L.F("Windows will forget the network '{0}' and its password. To use it again, the password must be entered again. A connection that uses this profile is ended.", row.Name);
        if (row.Profile.Scope == WifiProfileScope.AllUsers)
        {
            message += " " + L.T("This profile is shared by all users of the computer.");
        }

        if (!await _ui.ConfirmAsync(L.T("Remove the saved network"), message, L.T("Remove")))
        {
            return;
        }

        await ChangeConnectionAsync(
            adapter,
            async () =>
            {
                var result = await _services.Platform.WifiScanner.DeleteProfileAsync(adapter.Id, row.Name);
                if (result.Status != WifiProfileStatus.AccessDenied)
                {
                    return result.IsDone ? null : result.Message ?? L.T("Windows did not remove the profile.");
                }

                if (!await _ui.ConfirmAsync(L.T("Administrator rights needed"), L.T("Windows removes this profile only for an administrator. Windows will now ask for permission to run the helper of this program."), L.T("Continue")))
                {
                    return L.T("Nothing was changed.");
                }

                var elevated = await Task.Run(() => _services.Platform.Broker.DeleteWifiProfileAsync(adapter.Id, row.Name));
                return elevated.IsSuccess ? null : elevated.Message;
            },
            L.T("Removing the saved network..."),
            L.F("The network '{0}' was removed.", row.Name));
    }

    [RelayCommand(CanExecute = nameof(CanUseProfile))]
    private async Task ConnectProfileAsync()
    {
        if (SelectedAdapter is { } adapter && SelectedProfile is { } row)
        {
            HidePassword();
            await ConnectWithAsync(adapter, row.Name);
        }
    }
}

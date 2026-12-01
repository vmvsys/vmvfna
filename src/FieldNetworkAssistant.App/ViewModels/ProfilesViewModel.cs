using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record SnmpProfileRow(string Id, string Name, string Version, string UserName, string Secrets);

/// <summary>
/// The SNMP credential profiles of the active site. Secrets are typed here and handed to the protected storage; they
/// are never shown again.
/// </summary>
public sealed partial class ProfilesViewModel : PanelViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private string? _editing;
    private bool _loading;

    [ObservableProperty]
    private IReadOnlyList<SnmpProfileRow> _rows = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    private SnmpProfileRow? _selectedRow;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<SnmpVersion>> _versions = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCommunity))]
    [NotifyPropertyChangedFor(nameof(IsUser))]
    private Choice<SnmpVersion>? _version;

    [ObservableProperty]
    private string _community = string.Empty;

    [ObservableProperty]
    private string _userName = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<SnmpAuthProtocol>> _authChoices = [];

    [ObservableProperty]
    private Choice<SnmpAuthProtocol>? _auth;

    [ObservableProperty]
    private string _authPassword = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<SnmpPrivProtocol>> _privChoices = [];

    [ObservableProperty]
    private Choice<SnmpPrivProtocol>? _priv;

    [ObservableProperty]
    private string _privPassword = string.Empty;

    [ObservableProperty]
    private string _contextName = string.Empty;

    [ObservableProperty]
    private decimal? _port = SnmpRequestOptions.DefaultPort;

    [ObservableProperty]
    private decimal? _timeoutMilliseconds = 2000;

    [ObservableProperty]
    private decimal? _retries = 1;

    [ObservableProperty]
    private bool _keep;

    /// <summary>Shown in the secret fields of a saved profile: leaving them empty keeps what is stored.</summary>
    [ObservableProperty]
    private string _secretHint = string.Empty;

    public ProfilesViewModel(AppServices services, IUserInterface ui)
    {
        _services = services;
        _ui = ui;
        _keep = services.SnmpProfiles.CanStoreSecrets;
        Localize();
        Reload();
    }

    /// <summary>The list of profiles changed.</summary>
    public event EventHandler? ProfilesChanged;

    public bool CanKeep => _services.SnmpProfiles.CanStoreSecrets;

    public bool IsCommunity => Version?.Value != SnmpVersion.V3;

    public bool IsUser => !IsCommunity;

    public override void Relocalize()
    {
        base.Relocalize();
        Localize();
        Reload();
    }

    private void Localize()
    {
        var version = Version?.Value ?? SnmpVersion.V3;
        var auth = Auth?.Value ?? SnmpAuthProtocol.Sha256;
        var priv = Priv?.Value ?? SnmpPrivProtocol.Aes128;
        Versions = [new(SnmpVersion.V1, "v1"), new(SnmpVersion.V2c, "v2c"), new(SnmpVersion.V3, "v3")];
        AuthChoices = SnmpText.AuthChoices();
        PrivChoices = SnmpText.PrivChoices();
        Version = Versions.First(c => c.Value == version);
        Auth = AuthChoices.First(c => c.Value == auth);
        Priv = PrivChoices.First(c => c.Value == priv);
        SecretHint = _editing is null ? string.Empty : L.T("Unchanged");
    }

    /// <summary>Reads the profiles of the active site again.</summary>
    public void Reload()
    {
        var selected = SelectedRow?.Id;
        var profiles = _services.SnmpProfiles;
        Rows = profiles.All.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SnmpProfileRow(p.Id, p.Name, SnmpText.Version(p.Version), p.Version == SnmpVersion.V3 ? p.UserName : string.Empty,
                profiles.Credential(p) is null ? L.T("Not stored on this computer") : profiles.IsStored(p) ? L.T("Stored in Windows") : L.T("Until the program closes")))
            .ToList();
        _loading = true;
        SelectedRow = Rows.FirstOrDefault(r => r.Id == selected);
        _loading = false;
        if (selected is not null && SelectedRow is null)
        {
            New();
        }
    }

    partial void OnSelectedRowChanged(SnmpProfileRow? value)
    {
        if (_loading || value is null || _services.SnmpProfiles.Find(value.Id) is not { } profile)
        {
            return;
        }

        Fail(null);
        _editing = profile.Id;
        Name = profile.Name;
        Version = Versions.First(c => c.Value == profile.Version);
        UserName = profile.UserName;
        Auth = AuthChoices.First(c => c.Value == profile.Auth);
        Priv = PrivChoices.First(c => c.Value == profile.Priv);
        ContextName = profile.ContextName;
        (Port, TimeoutMilliseconds, Retries) = (profile.Port, profile.TimeoutMilliseconds, profile.Retries);
        ForgetSecrets();
        Keep = _services.SnmpProfiles.Credential(profile) is null ? CanKeep : _services.SnmpProfiles.IsStored(profile);
        SecretHint = L.T("Unchanged");
    }

    private void ForgetSecrets() => (Community, AuthPassword, PrivPassword) = (string.Empty, string.Empty, string.Empty);

    [RelayCommand]
    public void New()
    {
        _editing = null;
        _loading = true;
        SelectedRow = null;
        _loading = false;
        (Name, UserName, ContextName) = (string.Empty, string.Empty, string.Empty);
        (Port, TimeoutMilliseconds, Retries) = (SnmpRequestOptions.DefaultPort, 2000, 1);
        Keep = CanKeep;
        SecretHint = string.Empty;
        ForgetSecrets();
        Fail(null);
    }

    [RelayCommand]
    private void Save()
    {
        var version = Version?.Value ?? SnmpVersion.V3;
        var auth = Auth?.Value ?? SnmpAuthProtocol.None;
        var priv = auth == SnmpAuthProtocol.None ? SnmpPrivProtocol.None : Priv?.Value ?? SnmpPrivProtocol.None;
        var existing = _services.SnmpProfiles.Find(_editing);
        var profile = (existing ?? new SnmpProfile()) with
        {
            Name = Name,
            Version = version,
            UserName = version == SnmpVersion.V3 ? UserName.Trim() : string.Empty,
            Auth = version == SnmpVersion.V3 ? auth : SnmpAuthProtocol.None,
            Priv = version == SnmpVersion.V3 ? priv : SnmpPrivProtocol.None,
            ContextName = version == SnmpVersion.V3 ? ContextName.Trim() : string.Empty,
            Port = (int)(Port ?? SnmpRequestOptions.DefaultPort),
            TimeoutMilliseconds = (int)(TimeoutMilliseconds ?? 2000),
            Retries = (int)(Retries ?? 1),
        };

        if (version == SnmpVersion.V3 && profile.UserName.Length == 0)
        {
            Fail(L.T("Enter the SNMPv3 user name (up to 32 characters)."));
            return;
        }

        var typed = Community.Length > 0 || AuthPassword.Length > 0 || PrivPassword.Length > 0;
        var known = existing is null ? null : _services.SnmpProfiles.Credential(existing);

        // Without new secrets the stored ones stay, as long as the kind of access did not change and they stay where
        // they are.
        var keepsKnown = !typed && known is not null && (existing!.Version == SnmpVersion.V3) == (version == SnmpVersion.V3)
            && existing.Auth == profile.Auth && existing.Priv == profile.Priv && _services.SnmpProfiles.IsStored(existing) == Keep;

        // Fields left empty are filled from what is known; a privacy password nobody ever typed is the same as the
        // authentication password.
        var authPassword = profile.Auth == SnmpAuthProtocol.None ? string.Empty : AuthPassword.Length > 0 ? AuthPassword : known?.AuthPassword ?? string.Empty;
        var privPassword = PrivPassword.Length > 0 ? PrivPassword : known?.PrivPassword is { Length: > 0 } kept ? kept : authPassword;
        var secret = keepsKnown ? null : new SnmpCredential
        {
            Version = version,
            Community = Community.Length > 0 ? Community : known?.Community ?? string.Empty,
            UserName = profile.UserName,
            Auth = profile.Auth,
            AuthPassword = authPassword,
            Priv = profile.Priv,
            PrivPassword = profile.Priv == SnmpPrivProtocol.None ? string.Empty : privPassword,
            ContextName = profile.ContextName,
        };

        if (_services.SnmpProfiles.Save(profile, secret, Keep) is { } error)
        {
            Fail(error);
            return;
        }

        _editing = profile.Id;
        ForgetSecrets();
        Reload();
        SelectedRow = Rows.FirstOrDefault(r => r.Id == profile.Id);
        Info(L.T("Profile saved."));
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool CanDelete => SelectedRow is not null;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (SelectedRow is not { } row || !await _ui.ConfirmAsync(L.T("Delete profile"), L.F("Delete the profile '{0}' and its stored secrets?", row.Name), L.T("Delete")))
        {
            return;
        }

        var error = _services.SnmpProfiles.Remove(row.Id);
        New();
        Reload();
        Fail(error);
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }
}

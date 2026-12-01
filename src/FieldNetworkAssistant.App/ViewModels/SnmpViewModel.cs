using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>
/// The SNMP secrets typed by the user. They belong to one device: choosing another one removes them. Kept in the
/// protected storage of Windows only on request.
/// </summary>
public sealed partial class SnmpInput(ICredentialStore store) : ObservableObject
{
    private string? _selected;
    private string? _belongsTo;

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
    private bool _remember;

    public bool CanRemember => store.IsAvailable;

    public bool IsCommunity => Version?.Value != SnmpVersion.V3;

    public bool IsUser => !IsCommunity;

    public void Localize()
    {
        var version = Version?.Value ?? SnmpVersion.V2c;
        var auth = Auth?.Value ?? SnmpAuthProtocol.Sha1;
        var priv = Priv?.Value ?? SnmpPrivProtocol.Aes128;
        Versions = [new(SnmpVersion.V1, "v1"), new(SnmpVersion.V2c, "v2c"), new(SnmpVersion.V3, "v3")];
        AuthChoices = SnmpText.AuthChoices();
        PrivChoices = SnmpText.PrivChoices();
        Version = Versions.First(c => c.Value == version);
        Auth = AuthChoices.First(c => c.Value == auth);
        Priv = PrivChoices.First(c => c.Value == priv);
    }

    /// <summary>What will be sent. Only the fields of the chosen version and level are included.</summary>
    public SnmpCredential Credential()
    {
        if (IsCommunity)
        {
            return new SnmpCredential { Version = Version?.Value ?? SnmpVersion.V2c, Community = Community };
        }

        var auth = Auth?.Value ?? SnmpAuthProtocol.None;
        var priv = Priv?.Value ?? SnmpPrivProtocol.None;

        // Without authentication there is no encryption either.
        if (auth == SnmpAuthProtocol.None)
        {
            priv = SnmpPrivProtocol.None;
        }

        // Many devices use one password for both, so an empty privacy password stands for the same one.
        return new SnmpCredential
        {
            Version = SnmpVersion.V3,
            UserName = UserName.Trim(),
            Auth = auth,
            AuthPassword = auth == SnmpAuthProtocol.None ? string.Empty : AuthPassword,
            Priv = priv,
            PrivPassword = priv == SnmpPrivProtocol.None ? string.Empty : PrivPassword.Length > 0 ? PrivPassword : AuthPassword,
        };
    }

    private bool HasSecret => Community.Length > 0 || AuthPassword.Length > 0 || PrivPassword.Length > 0;

    /// <summary>Fills in what was remembered for this device and removes secrets that belong to another one.</summary>
    /// <param name="keepUnused">Keep what was typed but not yet used, because the address may still be being typed.</param>
    public void SelectDevice(string? key, bool keepUnused = false)
    {
        if (key == _selected)
        {
            return;
        }

        var changedDevice = _selected is not null;
        _selected = key;
        var saved = key is null ? null : store.Read(key);
        if (saved is not null && Load(saved))
        {
            _belongsTo = key;
        }
        else if ((_belongsTo is not null && _belongsTo != key) || (!keepUnused && changedDevice))
        {
            Forget();
        }
    }

    /// <summary>What was typed is being sent to this device, so it belongs to it from now on.</summary>
    public void Use(string key)
    {
        if (HasSecret || UserName.Length > 0)
        {
            _belongsTo = key;
        }
    }

    public void Forget()
    {
        (Community, UserName, AuthPassword, PrivPassword, Remember) = (string.Empty, string.Empty, string.Empty, string.Empty, false);
        _belongsTo = null;
    }

    /// <summary>Stores or removes the remembered secrets. Returns a message when that failed.</summary>
    public string? Apply(string key, SnmpCredential sent, bool accepted)
    {
        try
        {
            if (!Remember)
            {
                store.Delete(key);
                return null;
            }

            if (!accepted)
            {
                return null;
            }

            return store.Save(key, SnmpSecrets.Encode(sent)) ? null : L.T("The password could not be stored by Windows.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }
    }

    private bool Load(DeviceCredential saved)
    {
        if (SnmpSecrets.Decode(saved) is not { } stored
            || AuthChoices.FirstOrDefault(c => c.Value == stored.Auth) is not { } authChoice
            || PrivChoices.FirstOrDefault(c => c.Value == stored.Priv) is not { } privChoice)
        {
            return false;
        }

        Version = Versions.First(c => c.Value == stored.Version);
        if (stored.Version == SnmpVersion.V3)
        {
            (Auth, Priv) = (authChoice, privChoice);
        }

        (Community, UserName, AuthPassword, PrivPassword, Remember) = (stored.Community, stored.UserName, stored.AuthPassword, stored.PrivPassword, true);
        return true;
    }
}

/// <summary>Reads values of one device over SNMP, on request. Nothing on the device is changed.</summary>
public sealed partial class SnmpViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private CancellationTokenSource? _stop;
    private Func<string>? _summaryText;
    private (Ipv4Address Address, SnmpFacts Facts)? _result;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private decimal? _port = SnmpRequestOptions.DefaultPort;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QueryCommand))]
    [NotifyCanExecuteChangedFor(nameof(DetectCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private IReadOnlyList<Field> _facts = [];

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _profiles = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTyped))]
    private Choice<string>? _profile;

    [ObservableProperty]
    private decimal? _timeoutMilliseconds = 2000;

    [ObservableProperty]
    private decimal? _retries = 1;

    private bool _choosing;

    public SnmpViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        Input = new SnmpInput(services.Platform.Credentials);
        Input.Localize();
        Browser = new SnmpBrowserViewModel(services, ui);
        LoadProfiles();
        SetSummary(Prompt);
    }

    /// <summary>The operation and the values it returns.</summary>
    public SnmpBrowserViewModel Browser { get; }

    /// <summary>The access details are typed on this page rather than taken from a profile.</summary>
    public bool IsTyped => string.IsNullOrEmpty(Profile?.Value);

    public override void Activate() => LoadProfiles();

    private void LoadProfiles()
    {
        var chosen = Profile?.Value ?? string.Empty;
        _choosing = true;
        Profiles =
        [
            new(string.Empty, L.T("Typed below")),
            .. _services.SnmpProfiles.All.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => new Choice<string>(p.Id, $"{p.Name} ({SnmpText.Version(p.Version)})")),
        ];
        Profile = Profiles.FirstOrDefault(p => p.Value == chosen) ?? Profiles[0];
        _choosing = false;
    }

    partial void OnProfileChanged(Choice<string>? value)
    {
        if (!_choosing && _services.SnmpProfiles.Find(value?.Value) is { } profile)
        {
            (Port, TimeoutMilliseconds, Retries) = (profile.Port, profile.TimeoutMilliseconds, profile.Retries);
        }
    }

    public override string Title => "SNMP";

    public override string Icon => "M4,4H20V9H4Z M6,5.5V7.5H8V5.5Z M4,15H20V20H4Z M6,16.5V18.5H8V16.5Z M11,10H13V14H11Z";

    public NetworkViewModel Network => _network;

    public SnmpInput Input { get; }

    public SnmpFacts? Result => _result?.Facts;

    private bool CanQuery => !IsRunning;

    private static Func<string> Prompt => () => L.T("Enter the address of a device and the access details, then press Query.");

    public override void Relocalize()
    {
        base.Relocalize();
        Browser.Relocalize();
        LoadProfiles();
        Input.Localize();
        Summary = _summaryText?.Invoke() ?? string.Empty;
        ShowFacts();
    }

    /// <summary>Prepares a query of a device chosen elsewhere in the program.</summary>
    /// <param name="version3">An SNMPv3 agent is known to answer there.</param>
    public void Prepare(Ipv4Address address, bool version3 = false)
    {
        if (IsRunning)
        {
            return;
        }

        Host = address.ToString();

        // Unless secrets for this device say otherwise.
        if (version3 && IsTyped && Input.Community.Length == 0)
        {
            Input.Version = Input.Versions.First(c => c.Value == SnmpVersion.V3);
        }

        _result = null;
        Facts = [];
        SetSummary(Prompt);
    }

    partial void OnHostChanged(string value) => SelectDevice();

    partial void OnPortChanged(decimal? value) => SelectDevice();

    private string? Key() => Ipv4Address.TryParse(Host.Trim(), out var address)
        ? $"snmp:{address}:{(int)(Port ?? SnmpRequestOptions.DefaultPort)}"
        : null;

    private void SelectDevice()
    {
        if (Key() is { } key)
        {
            Input.SelectDevice(key, keepUnused: true);
        }
    }

    private bool TryTarget(out Ipv4Address target)
    {
        if (Ipv4Address.TryParse(Host.Trim(), out target) && (target.IsAssignableUnicast || target.IsLoopback))
        {
            return true;
        }

        Fail(L.T("Enter a valid IPv4 host address."));
        return false;
    }

    private SnmpRequestOptions Request(Ipv4Address target, Ipv4Address? source) => new()
    {
        Target = target,
        Port = (int)(Port ?? SnmpRequestOptions.DefaultPort),
        Source = source,
        Timeout = TimeSpan.FromMilliseconds((double)Math.Clamp(TimeoutMilliseconds ?? 2000, 200, 30_000)),
        Retries = (int)Math.Clamp(Retries ?? 1, 0, 5),
    };

    /// <summary>
    /// Finds the authentication and encryption of an SNMPv3 user: the variants are tried against this device with the
    /// user name and passwords typed here. Then the device is read as usual.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanQuery))]
    private async Task DetectAsync()
    {
        Fail(null);
        if (!TryTarget(out var target))
        {
            return;
        }

        var (user, authPassword, privPassword) = (Input.UserName.Trim(), Input.AuthPassword, Input.PrivPassword);
        var open = authPassword.Length == 0;
        var typed = new SnmpCredential
        {
            Version = SnmpVersion.V3,
            UserName = user,
            Auth = open ? SnmpAuthProtocol.None : SnmpAuthProtocol.Sha1,
            AuthPassword = authPassword,
            Priv = open ? SnmpPrivProtocol.None : SnmpPrivProtocol.Aes128,
            PrivPassword = privPassword.Length > 0 ? privPassword : authPassword,
        };
        if (typed.Problem() is { } problem)
        {
            Fail(problem);
            return;
        }

        var (choice, refusal) = Interfaces.SourceFor(_services, _network, target);
        if (refusal is not null)
        {
            Fail(refusal);
            return;
        }

        var request = Request(target, choice.Source);
        var key = Key()!;
        Input.Use(key);
        IsRunning = true;
        Browser.Clear();
        _result = null;
        Facts = [];
        SnmpDetection? found = null;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        try
        {
            SetSummary(() => L.T("Asking whether an SNMPv3 agent answers..."));
            var progress = new Progress<(SnmpAuthProtocol Auth, SnmpPrivProtocol Priv)>(tried =>
            {
                if (IsRunning)
                {
                    SetSummary(() => L.F("Trying authentication {0}, encryption {1}...", SnmpText.Auth(tried.Auth), SnmpText.Priv(tried.Priv)));
                }
            });
            found = await Task.Run(() => _services.Snmp.DetectAsync(request, user, authPassword, privPassword, progress, stop.Token), stop.Token);
        }
        catch (OperationCanceledException)
        {
            SetSummary(() => L.T("Query cancelled."));
        }
        finally
        {
            _stop = null;
            IsRunning = false;
        }

        // The device may have been changed, or the page cleared, in the meantime.
        if (found is null || key != Key() || Input.UserName.Trim() != user)
        {
            return;
        }

        if (found.Credential is not { } works)
        {
            var result = found;
            SetSummary(() => SnmpText.Explain(result));
            return;
        }

        Input.Auth = Input.AuthChoices.First(c => c.Value == works.Auth);
        Input.Priv = Input.PrivChoices.First(c => c.Value == works.Priv);
        await QueryAsync();
        if (!IsError)
        {
            Info(found.Unencrypted
                ? L.F("Found: authentication {0}. The device answers this user without encryption and no encryption variant worked; if it should encrypt, check the privacy password.", SnmpText.Auth(works.Auth))
                : L.F("Found and filled in: authentication {0}, encryption {1}.", SnmpText.Auth(works.Auth), SnmpText.Priv(works.Priv)));
        }
    }

    [RelayCommand(CanExecute = nameof(CanQuery))]
    private async Task QueryAsync()
    {
        Fail(null);
        if (!TryTarget(out var target))
        {
            return;
        }

        var saved = _services.SnmpProfiles.Find(Profile?.Value);
        if (!IsTyped && saved is null)
        {
            Fail(L.T("The chosen profile no longer exists."));
            LoadProfiles();
            return;
        }

        var credential = saved is null ? Input.Credential() : _services.SnmpProfiles.Credential(saved);
        if (credential is null)
        {
            Fail(L.F("The secrets of the profile '{0}' are not available; enter them on the profiles tab.", saved!.Name));
            return;
        }

        if (credential.Problem() is { } problem)
        {
            Fail(problem);
            return;
        }

        IReadOnlyList<string> oids = [];
        if (Browser.NeedsObjects)
        {
            (oids, var wrong) = Browser.Parse();
            if (wrong is not null)
            {
                Fail(wrong);
                return;
            }
        }

        var (choice, refusal) = Interfaces.SourceFor(_services, _network, target);
        if (refusal is not null)
        {
            Fail(refusal);
            return;
        }

        var port = (int)(Port ?? SnmpRequestOptions.DefaultPort);
        var key = Key()!;
        if (saved is null)
        {
            Input.Use(key);
        }

        var request = Request(target, choice.Source);
        IsRunning = true;
        Browser.Clear();
        _result = null;
        Facts = [];
        using var stop = new CancellationTokenSource();
        _stop = stop;
        try
        {
            SetSummary(() => L.T("Querying..."));
            if (Browser.NeedsObjects)
            {
                var progress = new Progress<int>(count =>
                {
                    if (IsRunning)
                    {
                        SetSummary(() => L.F("Reading: {0} values", count));
                    }
                });
                var (failure, detail, text) = await Browser.RunAsync(request, credential, oids, progress, stop.Token);
                var community = credential.Version != SnmpVersion.V3;
                if (failure == SnmpFailure.None)
                {
                    SetSummary(text);
                }
                else
                {
                    var some = Browser.Rows.Count > 0;
                    SetSummary(() => some ? SnmpText.Explain(failure, community, detail) + " " + text() : SnmpText.Explain(failure, community, detail));
                }

                if (failure == SnmpFailure.None)
                {
                    _services.KeepResult(Core.Sites.ResultMaps.SnmpValues(
                        target.ToString(),
                        string.Join(" ", oids.Take(3)),
                        Browser.Rows.Select(r => (r.Name, r.Oid, r.Type, r.Value))));
                }

                Remember(key, saved is null, credential, failure == SnmpFailure.None);
                return;
            }

            // Deriving the keys of SNMPv3 takes a moment; it must not stop the interface.
            var result = await Task.Run(() => _services.Snmp.ReadSystemAsync(request, credential, stop.Token), stop.Token);
            if (result.System is { } system)
            {
                var facts = new SnmpFacts
                {
                    Version = credential.Version switch { SnmpVersion.V3 => "3", SnmpVersion.V1 => "1", _ => "2c" },
                    Port = port,
                    Description = system.Description,
                    ObjectId = system.ObjectId,
                    Name = system.Name,
                    Location = system.Location,
                    Contact = system.Contact,
                    UpTimeSeconds = system.UpTime is { } up ? (long)up.TotalSeconds : null,
                    Services = system.Services,
                    Interfaces = system.Interfaces,
                    Checked = DateTimeOffset.Now,
                };
                _result = (target, facts);
                ShowFacts();
                _services.KeepResult(Core.Sites.ResultMaps.SnmpSystem(target.ToString(), system));
                var empty = system.IsEmpty;
                SetSummary(() => empty ? L.T("The device answered but gave no system information.") : L.T("The device answered."));
                if (_services.Inventory.Find(target, null) is not null)
                {
                    Store(target, facts);
                }
            }
            else
            {
                var failure = result.Failure;
                var detail = result.Detail;
                var community = credential.Version != SnmpVersion.V3;
                SetSummary(() => SnmpText.Explain(failure, community, detail));
            }

            Remember(key, saved is null, credential, result.System is not null);
        }
        catch (OperationCanceledException)
        {
            SetSummary(() => L.T("Query cancelled."));
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
        {
            // Windows in FIPS mode refuses the older algorithms.
            _services.Log.Error("The SNMP request could not be protected", ex);
            SetSummary(() => L.T("Query failed."));
            Fail(L.F("Windows refused the chosen algorithm: {0}", ex.Message));
        }
        finally
        {
            _stop = null;
            IsRunning = false;
        }
    }

    /// <summary>Stores typed secrets when the user asked for it and the device accepted them.</summary>
    private void Remember(string key, bool typed, SnmpCredential sent, bool accepted)
    {
        if (typed && Input.Apply(key, sent, accepted) is { } storing)
        {
            Fail(storing);
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Cancel() => _stop?.Cancel();

    private void ShowFacts()
    {
        if (_result is not var (address, facts))
        {
            return;
        }

        var none = L.T("Not reported");
        Facts =
        [
            new(L.T("IP address"), address.ToString()),
            new(L.T("SNMP version"), "v" + facts.Version),
            new(L.T("System name"), facts.Name ?? none),
            new(L.T("System description"), facts.Description ?? none),
            new(L.T("Location"), facts.Location ?? none),
            new(L.T("Contact"), facts.Contact ?? none),
            new(L.T("Running time"), facts.UpTimeSeconds is { } up ? ReportBuilder.Duration(TimeSpan.FromSeconds(up)) : none),
            new(L.T("Object identifier"), facts.ObjectId ?? none),
            new(L.T("Interfaces"), facts.Interfaces?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? none),
            new(L.T("Layers served"), facts.Services is { } services ? ReportBuilder.SnmpLayers(services) : none),
        ];
    }

    private void Store(Ipv4Address address, SnmpFacts facts)
    {
        _services.Inventory.Enrich(address, null, record => record with { Snmp = facts });
        if (_services.Inventory.Save() is { } error)
        {
            Fail(error);
        }
    }

    [RelayCommand]
    private void AddToInventory()
    {
        if (_result is var (address, facts))
        {
            Store(address, facts);
            Info(L.T("The result is saved with the device."));
        }
        else
        {
            Info(L.T("Query a device first."));
        }
    }

    public void Clear()
    {
        _stop?.Cancel();
        Input.Forget();
        Browser.Clear();
        Profile = null;
        LoadProfiles();
        Host = string.Empty;
        _result = null;
        Facts = [];
        SetSummary(Prompt);
    }

    private void SetSummary(Func<string> text)
    {
        _summaryText = text;
        Summary = text();
    }
}

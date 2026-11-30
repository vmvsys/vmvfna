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
    private const char Separator = '\u001f';
    private const string CommunityOwner = "community";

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
        AuthChoices =
        [
            new(SnmpAuthProtocol.None, L.T("None")),
            new(SnmpAuthProtocol.Md5, "MD5"),
            new(SnmpAuthProtocol.Sha1, "SHA-1"),
            new(SnmpAuthProtocol.Sha256, "SHA-256"),
            new(SnmpAuthProtocol.Sha384, "SHA-384"),
            new(SnmpAuthProtocol.Sha512, "SHA-512"),
        ];
        PrivChoices =
        [
            new(SnmpPrivProtocol.None, L.T("None")),
            new(SnmpPrivProtocol.Des, "DES"),
            new(SnmpPrivProtocol.Aes128, "AES-128"),
            new(SnmpPrivProtocol.Aes192, "AES-192"),
            new(SnmpPrivProtocol.Aes256, "AES-256"),
            new(SnmpPrivProtocol.Aes192Cisco, "AES-192 (Cisco)"),
            new(SnmpPrivProtocol.Aes256Cisco, "AES-256 (Cisco)"),
        ];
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

        return new SnmpCredential
        {
            Version = SnmpVersion.V3,
            UserName = UserName.Trim(),
            Auth = auth,
            AuthPassword = auth == SnmpAuthProtocol.None ? string.Empty : AuthPassword,
            Priv = priv,
            PrivPassword = priv == SnmpPrivProtocol.None ? string.Empty : PrivPassword,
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

            var value = sent.Version != SnmpVersion.V3
                ? new DeviceCredential(CommunityOwner, string.Join(Separator, sent.Version == SnmpVersion.V1 ? "1" : "2c", sent.Community))
                : new DeviceCredential(sent.UserName, string.Join(Separator, "3", sent.Auth, sent.Priv, sent.AuthPassword, sent.PrivPassword));
            return store.Save(key, value) ? null : L.T("The password could not be stored by Windows.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }
    }

    private bool Load(DeviceCredential saved)
    {
        var parts = saved.Password.Split(Separator);
        if (parts is ["1" or "2c", var community])
        {
            Version = Versions.First(c => c.Value == (parts[0] == "1" ? SnmpVersion.V1 : SnmpVersion.V2c));
            (Community, UserName, AuthPassword, PrivPassword, Remember) = (community, string.Empty, string.Empty, string.Empty, true);
            return true;
        }

        if (parts is ["3", var auth, var priv, var authPassword, var privPassword]
            && Enum.TryParse<SnmpAuthProtocol>(auth, out var a) && Enum.TryParse<SnmpPrivProtocol>(priv, out var p)
            && AuthChoices.FirstOrDefault(c => c.Value == a) is { } authChoice && PrivChoices.FirstOrDefault(c => c.Value == p) is { } privChoice)
        {
            Version = Versions.First(c => c.Value == SnmpVersion.V3);
            (Auth, Priv) = (authChoice, privChoice);
            (Community, UserName, AuthPassword, PrivPassword, Remember) = (string.Empty, saved.UserName, authPassword, privPassword, true);
            return true;
        }

        return false;
    }
}

/// <summary>Reads the system description of one device over SNMP, on request. Nothing on the device is changed.</summary>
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
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private IReadOnlyList<Field> _facts = [];

    [ObservableProperty]
    private string _summary = string.Empty;

    public SnmpViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        Input = new SnmpInput(services.Platform.Credentials);
        Input.Localize();
        SetSummary(Prompt);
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
        Input.Localize();
        Summary = _summaryText?.Invoke() ?? string.Empty;
        ShowFacts();
    }

    /// <summary>Prepares a query of a device chosen elsewhere in the program.</summary>
    public void Prepare(Ipv4Address address)
    {
        if (IsRunning)
        {
            return;
        }

        Host = address.ToString();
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

    [RelayCommand(CanExecute = nameof(CanQuery))]
    private async Task QueryAsync()
    {
        Fail(null);
        if (!Ipv4Address.TryParse(Host.Trim(), out var target) || !(target.IsAssignableUnicast || target.IsLoopback))
        {
            Fail(L.T("Enter a valid IPv4 host address."));
            return;
        }

        var credential = Input.Credential();
        if (credential.Problem() is { } problem)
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

        var port = (int)(Port ?? SnmpRequestOptions.DefaultPort);
        var key = Key()!;
        Input.Use(key);
        IsRunning = true;
        _result = null;
        Facts = [];
        using var stop = new CancellationTokenSource();
        _stop = stop;
        try
        {
            SetSummary(() => L.T("Querying..."));
            var request = new SnmpRequestOptions { Target = target, Port = port, Source = choice.Source };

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
                SetSummary(() => Explain(failure, community, detail));
            }

            if (Input.Apply(key, credential, result.System is not null) is { } storing)
            {
                Fail(storing);
            }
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

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Cancel() => _stop?.Cancel();

    private static string Explain(SnmpFailure failure, bool community, string detail) => failure switch
    {
        SnmpFailure.NoAnswer when community => L.T("No answer. The address may be wrong, SNMP may be off or filtered, or the community is not accepted: devices stay silent in that case."),
        SnmpFailure.NoAnswer => L.T("No answer. The address may be wrong, or SNMP is off or filtered."),
        SnmpFailure.PortUnreachable => L.T("The device reports that nothing listens on this UDP port."),
        SnmpFailure.UnknownUser => L.T("The device does not know this user name."),
        SnmpFailure.WrongAuthentication => L.T("Authentication failed: check the password and the protocol. It was tried once."),
        SnmpFailure.DecryptionFailed => L.T("The device could not decrypt the request: check the privacy password and protocol."),
        SnmpFailure.SecurityLevelRefused => L.T("The device does not allow this level of authentication and encryption for the user."),
        SnmpFailure.NotInTimeWindow => L.T("The device rejected the time stamp of the request."),
        SnmpFailure.Refused => L.F("The device refused the request. {0}", detail),
        SnmpFailure.InvalidResponse => L.T("The answer is not valid SNMP."),
        SnmpFailure.Untrusted => L.T("The answer was not signed or encrypted as required, so it was not used."),
        _ => L.F("The request could not be sent: {0}", detail),
    };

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
